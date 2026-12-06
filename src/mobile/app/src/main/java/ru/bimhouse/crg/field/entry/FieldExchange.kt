package ru.bimhouse.crg.field.entry

import android.content.Context
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import android.os.Build
import androidx.core.content.pm.PackageInfoCompat
import androidx.work.Constraints
import androidx.work.CoroutineWorker
import androidx.work.ExistingPeriodicWorkPolicy
import androidx.work.ExistingWorkPolicy
import androidx.work.NetworkType
import androidx.work.OneTimeWorkRequestBuilder
import androidx.work.PeriodicWorkRequestBuilder
import androidx.work.WorkManager
import androidx.work.WorkerParameters
import androidx.work.workDataOf
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import kotlinx.serialization.SerializationException
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.put
import ru.bimhouse.crg.field.join.FieldBinding
import ru.bimhouse.crg.field.join.FieldClient
import ru.bimhouse.crg.field.join.FieldConnection
import ru.bimhouse.crg.field.join.FieldHttpFailure
import ru.bimhouse.crg.field.join.FieldInfo
import ru.bimhouse.crg.field.join.FieldKeyMismatch
import ru.bimhouse.crg.field.join.FieldOrigin
import ru.bimhouse.crg.field.join.FieldTransportRejected
import ru.bimhouse.crg.field.join.Transport
import java.io.File
import java.io.IOException
import java.time.Instant
import java.util.concurrent.TimeUnit
import javax.net.ssl.SSLPeerUnverifiedException

internal class FieldExchangeSchedule(context: Context, officeNetworkOnly: Boolean = false) {
    private val manager = WorkManager.getInstance(context)
    private val connected = fieldNetworkConstraints(Build.VERSION.SDK_INT, officeNetworkOnly)

    fun start(owner: ReportOwner) {
        val key = owner.databaseName()
        manager.enqueueUniquePeriodicWork("$key/periodic", ExistingPeriodicWorkPolicy.UPDATE,
            PeriodicWorkRequestBuilder<FieldPeriodicExchange>(30, TimeUnit.MINUTES)
                .setInputData(workDataOf(OWNER_KEY to key))
                .setConstraints(connected)
                .build(),
        )
        request(key, ExistingWorkPolicy.KEEP)
    }

    fun request(owner: ReportOwner, afterLocalWrite: Boolean = false) =
        request(owner.databaseName(), if (afterLocalWrite) ExistingWorkPolicy.APPEND_OR_REPLACE else ExistingWorkPolicy.KEEP)

    fun request(key: String, policy: ExistingWorkPolicy) {
        manager.enqueueUniqueWork("$key/exchange", policy,
            OneTimeWorkRequestBuilder<FieldExchangeWorker>()
                .setInputData(workDataOf(OWNER_KEY to key))
                .setConstraints(connected)
                .build(),
        )
    }

    fun stop(owner: ReportOwner) {
        val key = owner.databaseName()
        manager.cancelUniqueWork("$key/periodic")
        manager.cancelUniqueWork("$key/exchange")
        manager.cancelUniqueWork("$key/photos")
    }

    fun requestPhotos(owner: ReportOwner) {
        val key = owner.databaseName()
        manager.enqueueUniqueWork("$key/photos", ExistingWorkPolicy.APPEND_OR_REPLACE,
            OneTimeWorkRequestBuilder<FieldPhotoWorker>()
                .setInputData(workDataOf(OWNER_KEY to key))
                .setConstraints(connected)
                .build(),
        )
    }
}

internal const val OWNER_KEY = "ownerDatabase"

internal fun fieldNetworkConstraints(sdk: Int, officeNetworkOnly: Boolean): Constraints = Constraints.Builder().apply {
    if (sdk >= 28) {
        val officeOrInternet = NetworkRequest.Builder()
            .removeCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN)
            .build()
        setRequiredNetworkRequest(officeOrInternet, NetworkType.CONNECTED)
    } else {
        // На Android 8 CONNECTED требует подтверждённый интернет, которого может не быть в офисной Wi-Fi.
        setRequiredNetworkType(if (officeNetworkOnly) NetworkType.NOT_ROAMING else NetworkType.CONNECTED)
    }
}.build()

class FieldPeriodicExchange(context: Context, params: WorkerParameters) : CoroutineWorker(context, params) {
    override suspend fun doWork(): Result {
        val key = inputData.getString(OWNER_KEY) ?: return Result.failure()
        val binding = FieldConnection(applicationContext).load() ?: return Result.success()
        if (binding.reportOwner?.databaseName() == key) {
            FieldExchangeSchedule(applicationContext, binding.usesOfficeNetwork).request(key, ExistingWorkPolicy.KEEP)
        }
        return Result.success()
    }
}

internal val FieldBinding.usesOfficeNetwork: Boolean get() = officeNetworkOnly || transport == Transport.HTTP

class FieldExchangeWorker(context: Context, params: WorkerParameters) : CoroutineWorker(context, params) {
    override suspend fun doWork(): Result = withContext(Dispatchers.IO) {
        val connection = FieldConnection(applicationContext)
        val binding = connection.load() ?: return@withContext Result.success()
        val owner = binding.reportOwner ?: return@withContext Result.success()
        if (owner.databaseName() != inputData.getString(OWNER_KEY) || binding.companyZoneId == null) {
            return@withContext Result.success()
        }
        val db = OfflineDatabase.open(applicationContext, owner)
        try {
            val delivery = FieldDeliveryStore(db)
            val versionCode = PackageInfoCompat.getLongVersionCode(
                applicationContext.packageManager.getPackageInfo(applicationContext.packageName, 0),
            ).toInt()
            val server = FieldExchangeServer(connection, binding, versionCode)
            val reader = FieldReferenceSync(FieldSyncStore(db), server::get)
            val now = Instant.now()
            val network = applicationContext.getSystemService(ConnectivityManager::class.java)
            if (network.activeNetwork == null) {
                delivery.observe(delivery.snapshot(now.toString(), delivery.exchange()?.lastContactAt, "offline"))
                return@withContext Result.retry()
            }
            try {
                server.verifyInstance()
                val assignments = FieldAssignmentStore(db)
                assignments.capability(server.dailyAssignmentEntry)
                assignments.receive(binding.credentials.deviceId, server::get)
                try {
                    FieldOutbox(delivery, server::get, server.dailyAssignmentEntry) { request ->
                        server.exchange(request.path, request.method, request.body, request.version)
                    }.deliver()
                    reader.receiveReports(binding.credentials.deviceId)
                } finally {
                    if (db.photoDao().hasPending())
                        FieldExchangeSchedule(applicationContext, binding.usesOfficeNetwork).requestPhotos(owner)
                }
                val limits = try {
                    server.get("$FIELD_REPORTS/photo-limits")
                } catch (error: FieldHttpFailure) {
                    if (error.status != 404) throw error
                    null
                }
                if (limits != null) db.photoDao().saveLimits(fieldSyncJson.decodeFromString(limits.decodeToString()))
                reader.receiveDirectory(now, binding.credentials.deviceId)
                val snapshot = delivery.snapshot(Instant.now().toString(), null, null)
                val response = server.exchange("/api/field/v1/device/observation", "PUT", buildJsonObject {
                    put("apkVersionCode", versionCode)
                    put("pendingReports", snapshot.reportCount)
                    put("oldestPendingDate", snapshot.oldestDate)
                    put("observedAt", snapshot.observedAt)
                })
                val observed = fieldSyncJson.decodeFromString<JsonObject>(response.decodeToString())
                delivery.observe(snapshot.copy(lastContactAt = observed.fieldText("lastContactAt")))
                reader.completeDirectory()
                Result.success()
            } catch (error: IOException) {
                if (error is FieldHttpFailure && error.status == 429) return@withContext Result.retry()
                val reason = when {
                    generateSequence<Throwable>(error) { it.cause }.any { it is FieldKeyMismatch || it is SSLPeerUnverifiedException } ||
                        error is FieldTransportRejected -> "server-identity"
                    error is FieldHttpFailure && (error.reason == "device-revoked" || error.status == 401) -> "device-revoked"
                    server.officeNetworkOnly -> "office-network"
                    else -> "server-unavailable"
                }
                delivery.observe(delivery.snapshot(Instant.now().toString(), delivery.exchange()?.lastContactAt, reason))
                if (reason in setOf("server-unavailable", "office-network") && runAttemptCount < 5) Result.retry()
                else Result.success()
            } catch (_: SerializationException) {
                delivery.observe(delivery.snapshot(Instant.now().toString(), delivery.exchange()?.lastContactAt, "invalid-response"))
                Result.success()
            }
        } finally {
            db.close()
        }
    }
}

internal class FieldExchangeServer(
    private val connection: FieldConnection,
    private var binding: FieldBinding,
    private val versionCode: Int,
) {
    private val origin = FieldOrigin.parse(binding.address)
    private val client = FieldClient(binding.transport, binding.keyFingerprint, origin.takeIf { binding.transport == Transport.HTTP })
    private val originalDevice = binding.credentials.deviceId
    var officeNetworkOnly = binding.officeNetworkOnly
        private set
    var dailyAssignmentEntry = false
        private set

    suspend fun verifyInstance() {
        val (verifiedOrigin, body) = client.discover(origin)
        val info = fieldSyncJson.decodeFromString<FieldInfo>(body.decodeToString())
        if (verifiedOrigin != origin || !info.instanceId.equals(binding.credentials.instanceId, ignoreCase = true)) {
            throw FieldTransportRejected("Сервер не подтвердил идентификатор экземпляра.")
        }
        officeNetworkOnly = info.officeNetworkOnly
        dailyAssignmentEntry = info.dailyAssignmentEntry
        connection.recordOfficeNetwork(binding, officeNetworkOnly)
    }

    suspend fun get(path: String): ByteArray = exchange(path, "GET", null)

    suspend fun upload(path: String, file: File): ByteArray = exchange(path, "PUT", null, file = file)

    suspend fun exchange(path: String, method: String, body: JsonObject?, version: String? = null, file: File? = null): ByteArray {
        val active = connection.load()
        if (active?.credentials?.deviceId != originalDevice || active.reportOwner != binding.reportOwner ||
            active.address != binding.address
        ) throw FieldHttpFailure(403, "device-revoked")
        binding = active
        val bytes = body?.toString()?.encodeToByteArray()
        fun request() = client.exchange(origin, path, binding.credentials.accessToken, method, bytes, version, versionCode, file)
        return try {
            request()
        } catch (error: FieldHttpFailure) {
            if (error.status != 401) throw error
            binding = connection.renewAfterRejection(binding)
            request()
        }
    }
}
