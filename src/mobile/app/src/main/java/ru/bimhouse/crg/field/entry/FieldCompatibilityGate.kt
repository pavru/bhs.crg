package ru.bimhouse.crg.field.entry

import android.content.Context
import androidx.core.content.pm.PackageInfoCompat
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.serialization.Serializable
import ru.bimhouse.crg.field.join.ExchangeCompatibility
import ru.bimhouse.crg.field.join.FieldBinding
import ru.bimhouse.crg.field.join.FieldHttpFailure
import ru.bimhouse.crg.field.join.FieldIncompatible
import ru.bimhouse.crg.field.join.FieldInfo
import ru.bimhouse.crg.field.join.compatibility
import java.io.IOException
import java.security.MessageDigest
import java.time.Clock
import java.time.Duration
import java.time.Instant
import java.util.concurrent.ConcurrentHashMap

internal fun Context.installedFieldVersion(): Int =
    PackageInfoCompat.getLongVersionCode(packageManager.getPackageInfo(packageName, 0)).toInt()

internal fun FieldBinding.compatibilityIdentity(): String =
    listOf(address, transport.wireValue, keyFingerprint.orEmpty(), credentials.instanceId.orEmpty(),
        credentials.employeeId, credentials.deviceId).joinToString("\n")

@Serializable
internal data class FieldCompatibilityStatus(
    val state: ExchangeCompatibility? = null,
    val confirmedAt: Long? = null,
    val androidReleaseVersionCode: Int? = null,
    val awaitingProof: Boolean = false,
    val nextAttemptAt: Long = 0,
    val failures: Int = 0,
)

internal class FieldCompatibilityGate(
    private val installed: Int,
    saved: FieldCompatibilityStatus = FieldCompatibilityStatus(),
    private val persist: (FieldCompatibilityStatus) -> Boolean,
    private val clock: Clock = Clock.systemUTC(),
) {
    private val updates = MutableStateFlow(saved)
    val status: StateFlow<FieldCompatibilityStatus> get() = updates
    private val verify = Mutex()
    private val lock = Any()
    private var revision = 0L
    private var probeInFlight = false
    private var eligible = false
    private var lastInfo: FieldInfo? = null
    private var lastCheck = Instant.MIN
    val needsRecoveryRetry: Boolean get() = synchronized(lock) {
        updates.value.let { it.awaitingProof && it.state == ExchangeCompatibility.COMPATIBLE &&
            (!eligible || clock.millis() < it.nextAttemptAt) }
    }

    suspend fun check(fetch: suspend () -> FieldInfo): FieldInfo = verify.withLock {
        val now = clock.instant()
        val start = synchronized(lock) {
            val current = updates.value
            val needsFreshProof = current.awaitingProof && !eligible && now.toEpochMilli() >= current.nextAttemptAt
            lastInfo?.takeIf { !needsFreshProof && Duration.between(lastCheck, now) in Duration.ZERO..Duration.ofSeconds(2) }
                ?.let { return@withLock it }
            revision
        }
        val (info, state) = try {
            val fresh = fetch()
            fresh to fresh.compatibility(installed)
        } catch (error: Exception) {
            synchronized(lock) {
                if (start == revision) {
                    eligible = false
                    lastInfo = null
                }
            }
            throw error
        }
        synchronized(lock) {
            if (start == revision) {
                lastInfo = info
                lastCheck = clock.instant()
                val current = updates.value
                // Запись, начатая до нового подтверждения паузы, может подтвердить только свою операцию.
                if (state != ExchangeCompatibility.COMPATIBLE && state != current.state) revision++
                eligible = state == ExchangeCompatibility.COMPATIBLE &&
                    (!current.awaitingProof || lastCheck.toEpochMilli() >= current.nextAttemptAt)
                save(updates.value.copy(state = state, confirmedAt = lastCheck.toEpochMilli(),
                    androidReleaseVersionCode = info.androidReleaseVersionCode))
            }
        }
        info
    }

    suspend fun write(confirm: (ByteArray) -> Boolean, request: suspend () -> ByteArray): ByteArray {
        val (start, probe) = synchronized(lock) {
            val current = updates.value
            val state = current.state
            if (state != ExchangeCompatibility.COMPATIBLE) {
                throw state?.let(::FieldIncompatible) ?: IOException("Совместимость ещё не подтверждена.")
            }
            if (current.awaitingProof) {
                if (!eligible || probeInFlight || clock.millis() < current.nextAttemptAt) {
                    throw FieldIncompatible(ExchangeCompatibility.COMPATIBLE)
                }
                // Сохраняем задержку до запроса, чтобы рестарт процесса не запускал тот же повтор сразу.
                save(current.copy(nextAttemptAt = retryAt(current.failures)))
                probeInFlight = true
            }
            revision to current.awaitingProof
        }
        var confirmed = false
        var outdated = false
        try {
            return request().also { if (probe) confirmed = confirm(it) }
        } catch (error: FieldHttpFailure) {
            outdated = error.status == 409 && error.reason == "client-outdated"
            confirmed = probe && error.isAfterVersionGate()
            throw error
        } finally {
            synchronized(lock) {
                if (probe) probeInFlight = false
                val current = updates.value
                when {
                    outdated && (start == revision || !current.awaitingProof) -> {
                        revision++
                        eligible = false
                        lastInfo = null
                        val attempts = if (probe) current.failures + 1 else 0
                        save(current.copy(awaitingProof = true, confirmedAt = clock.millis(),
                            failures = attempts, nextAttemptAt = if (probe) retryAt(attempts) else 0))
                    }
                    probe && start == revision && confirmed -> {
                        revision++
                        save(current.copy(awaitingProof = false, nextAttemptAt = 0, failures = 0))
                    }
                    probe && start == revision -> {
                        eligible = false
                        lastInfo = null
                        val attempts = current.failures + 1
                        save(current.copy(failures = attempts, nextAttemptAt = retryAt(attempts)))
                    }
                }
            }
        }
    }

    private fun save(status: FieldCompatibilityStatus) {
        if (status == updates.value) return
        updates.value = status
        if (!persist(status)) {
            eligible = false
            lastInfo = null
            throw IOException("Не удалось сохранить результат проверки совместимости.")
        }
    }

    private fun retryAt(failures: Int): Long = clock.instant().plusSeconds(15L shl failures.coerceIn(0, 6)).toEpochMilli()

    companion object {
        private val instances = ConcurrentHashMap<String, FieldCompatibilityGate>()

        fun forBinding(context: Context, binding: FieldBinding, installed: Int): FieldCompatibilityGate {
            val digest = MessageDigest.getInstance("SHA-256")
                .digest(binding.compatibilityIdentity().encodeToByteArray())
                .joinToString("") { "%02x".format(it) }
            val key = "$installed:$digest"
            return instances.computeIfAbsent(key) {
                val preferences = context.getSharedPreferences("field-compatibility", Context.MODE_PRIVATE)
                val saved = preferences.getString(key, null)?.let {
                    runCatching { fieldSyncJson.decodeFromString<FieldCompatibilityStatus>(it) }.getOrNull()
                } ?: FieldCompatibilityStatus()
                FieldCompatibilityGate(installed, saved, persist = { status ->
                    preferences.edit().putString(key, fieldSyncJson.encodeToString(status)).commit()
                })
            }
        }
    }
}

private fun FieldHttpFailure.isAfterVersionGate() = when (status) {
    400 -> reason == "assignment-link-invalid"
    404 -> reason == "report-not-found"
    409 -> reason in setOf("period-closed", "version-conflict", "report-status", "report-conflict",
        "report-key-taken", "manager-report-conflict")
    410 -> reason == "photo-removed"
    422 -> reason == "required-missing"
    else -> false
}
