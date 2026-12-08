package ru.bimhouse.crg.field.entry

import android.content.Context
import android.os.SystemClock
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import android.content.pm.PackageInfo
import android.content.pm.PackageManager
import android.os.Build
import androidx.core.content.FileProvider
import androidx.core.content.pm.PackageInfoCompat
import kotlinx.serialization.Serializable
import ru.bimhouse.crg.field.join.FIELD_PROTOCOLS
import ru.bimhouse.crg.field.join.FieldBinding
import ru.bimhouse.crg.field.join.FieldClient
import ru.bimhouse.crg.field.join.FieldConnection
import ru.bimhouse.crg.field.join.FieldInfo
import ru.bimhouse.crg.field.join.FieldOrigin
import ru.bimhouse.crg.field.join.FieldTransportRejected
import ru.bimhouse.crg.field.join.PendingJoin
import ru.bimhouse.crg.field.join.Transport
import ru.bimhouse.crg.field.join.compatibility
import java.io.File
import java.io.IOException
import java.security.MessageDigest

class FieldApkProvider : FileProvider()

@Serializable
internal data class FieldApk(
    val versionCode: Int,
    val versionName: String,
    val applicationId: String,
    val minSdk: Int,
    val protocolVersions: List<Int>,
    val signerSha256: String,
    val sha256: String,
    val apkPath: String,
) {
    fun fits(info: FieldInfo, installed: Int, packageId: String, signer: String, sdk: Int, queued: Set<Int>): Boolean {
        return info.androidReleaseVersionCode == versionCode && versionCode in 1..2_100_000_000 &&
            versionCode > installed && versionCode >= info.minimumSenderVersionCode &&
            codeOf(versionName) == versionCode && applicationId == packageId && minSdk in 1..sdk &&
            protocolVersions.isNotEmpty() && protocolVersions.all { it > 0 } &&
            protocolVersions.any { it in info.protocolVersions } &&
            queued.all { it in protocolVersions && it in info.protocolVersions } &&
            sha256.matches(apkDigest) && signerSha256 == signer && signer.matches(apkDigest) &&
            apkPath == "/m/apk/$sha256/bhs-crg-field.apk"
    }

    private fun codeOf(version: String): Int? {
        val parts = version.split('.')
        if (parts.size != 3 || parts.any { !it.matches(versionComponent) }) return null
        val (major, minor, patch) = parts.map(String::toInt)
        if (minor >= 1_000 || patch >= 1_000) return null
        return (major * 1_000_000L + minor * 1_000 + patch).takeIf { it in 1..2_100_000_000 }?.toInt()
    }

}

private val apkDigest = Regex("[0-9a-f]{64}")
private val versionComponent = Regex("0|[1-9][0-9]{0,3}")

internal class FieldApkTarget(val binding: FieldBinding?, val pending: PendingJoin?) {
    private val inspected = pending?.server
    val key: Any = binding?.compatibilityIdentity() ?: requireNotNull(pending)
    val origin = binding?.let { FieldOrigin.parse(it.address) } ?: requireNotNull(inspected).origin
    val transport = binding?.transport ?: requireNotNull(inspected).transport
    private val fingerprint = binding?.keyFingerprint ?: inspected?.keyFingerprint
    val instance = if (binding != null) binding.credentials.instanceId else requireNotNull(inspected).info.instanceId
    val client = FieldClient(transport, fingerprint, origin.takeIf { transport == Transport.HTTP })
}

internal data class FieldApkCheck(val info: FieldInfo, val apk: FieldApk?)

internal class FieldApkUpdate(private val context: Context) {
    private val connection = FieldConnection(context)
    private val packages = context.packageManager
    val installed = context.installedFieldVersion()
    val directory: File get() = File(context.cacheDir, "field-updates")

    suspend fun inspect(
        target: FieldApkTarget,
        verifiedInfo: FieldInfo? = null,
        fresh: Boolean = false,
    ): FieldApkCheck {
        checkContext(target)
        val info = verifiedInfo ?: fieldSyncJson.decodeFromString<FieldInfo>(target.client.info(target.origin).decodeToString())
        if (!info.instanceId.equals(target.instance, ignoreCase = true) || target.instance == null) {
            throw FieldTransportRejected("Сервер не подтвердил идентификатор экземпляра.")
        }
        info.compatibility(installed)
        val apk = if (info.androidReleaseVersionCode != null && info.androidReleaseVersionCode > installed) {
            // Сбой раздачи не меняет известную совместимость API.
            try {
                val queued = queuedProtocols(target.binding)
                val signer = packages.getPackageInfo(context.packageName, signingFlag()).signer()
                if (signer == null) null else candidate(target, info, queued, signer, fresh)
            } catch (error: IOException) {
                // In the worker an uncertain probe must not invalidate an already posted release.
                if (verifiedInfo != null) throw error
                null
            } catch (_: IllegalArgumentException) {
                null
            }
        } else null
        checkContext(target)
        return FieldApkCheck(info, apk)
    }

    private suspend fun candidate(
        target: FieldApkTarget,
        info: FieldInfo,
        queued: Set<Int>,
        signer: String,
        fresh: Boolean,
    ): FieldApk? {
        val key = ApkInspection(target.key, info, queued, installed, signer)
        val slot = synchronized(inspections) {
            inspections.getOrPut(key, ::ApkInspectionSlot).also {
                if (inspections.size > 16) inspections.remove(inspections.keys.first())
            }
        }
        return slot.lock.withLock {
            val now = SystemClock.elapsedRealtime()
            slot.latest?.takeIf { !fresh && now - it.checkedAt < 2_000 }?.let { return@withLock it.apk }
            val metadata = target.client.apkMetadata(target.origin)
                ?.let { fieldSyncJson.decodeFromString<FieldApk>(it.decodeToString()) }
            val apk = metadata?.takeIf {
                it.fits(info, installed, context.packageName, signer, Build.VERSION.SDK_INT, queued) &&
                    target.client.apkAvailable(target.origin, it.apkPath)
            }
            slot.latest = ApkInspectionResult(SystemClock.elapsedRealtime(), apk)
            apk
        }
    }

    private data class ApkInspection(val target: Any, val info: FieldInfo, val queued: Set<Int>, val installed: Int, val signer: String)
    private data class ApkInspectionResult(val checkedAt: Long, val apk: FieldApk?)
    private class ApkInspectionSlot {
        val lock = Mutex()
        var latest: ApkInspectionResult? = null
    }

    private companion object {
        val inspections = LinkedHashMap<ApkInspection, ApkInspectionSlot>(16, 0.75f, true)
    }

    suspend fun download(target: FieldApkTarget, apk: FieldApk): File {
        if (inspect(target, fresh = true).apk != apk) throw IOException("Подходящий APK изменился. Проверьте обновление снова.")
        check(directory.isDirectory || directory.mkdirs())
        val file = File.createTempFile("update-", ".apk", directory)
        try {
            target.client.downloadApk(target.origin, apk.apkPath, file)
            validateFile(apk, file)
            return file
        } catch (error: Exception) {
            file.delete()
            throw error
        }
    }

    suspend fun verifyForInstaller(target: FieldApkTarget, apk: FieldApk, file: File) {
        if (inspect(target, fresh = true).apk != apk) throw IOException("APK больше не подтверждён для этого экземпляра.")
        validateFile(apk, file)
        checkContext(target)
    }

    private suspend fun checkContext(target: FieldApkTarget) {
        val active = connection.load()
        val matches = if (target.binding == null) active == null else active?.compatibilityIdentity() == target.key
        if (!matches) throw FieldTransportRejected("Подключение изменилось. Проверьте обновление снова.")
    }

    private suspend fun queuedProtocols(binding: FieldBinding?): Set<Int> {
        val owner = binding?.reportOwner ?: return emptySet()
        val db = OfflineDatabase.open(context, owner)
        try {
            return if (db.dao().pending().isNotEmpty() || db.photoDao().hasPending()) FIELD_PROTOCOLS else emptySet()
        } finally {
            db.close()
        }
    }

    private fun validateFile(apk: FieldApk, file: File) {
        val hash = MessageDigest.getInstance("SHA-256")
        file.inputStream().use { input ->
            val buffer = ByteArray(8192)
            while (true) {
                val length = input.read(buffer)
                if (length < 0) break
                hash.update(buffer, 0, length)
            }
        }
        if (hash.digest().hex() != apk.sha256) throw IOException("Контрольная сумма APK не совпала.")
        val parsed = packages.getPackageArchiveInfo(file.absolutePath, signingFlag())
            ?: throw IOException("Android не распознал APK.")
        if (parsed.packageName != apk.applicationId || parsed.versionName != apk.versionName ||
            PackageInfoCompat.getLongVersionCode(parsed) != apk.versionCode.toLong() ||
            parsed.applicationInfo?.minSdkVersion != apk.minSdk || parsed.signer() != apk.signerSha256
        ) throw IOException("Пакет, версия или подпись APK не совпали.")
    }
}

@Suppress("DEPRECATION")
private fun signingFlag(): Int = if (Build.VERSION.SDK_INT >= 28) PackageManager.GET_SIGNING_CERTIFICATES
    else PackageManager.GET_SIGNATURES

@Suppress("DEPRECATION")
private fun PackageInfo.signer(): String? {
    val certificates = if (Build.VERSION.SDK_INT >= 28) signingInfo?.apkContentsSigners else signatures
    return certificates?.singleOrNull()?.toByteArray()?.let {
        MessageDigest.getInstance("SHA-256").digest(it).hex()
    }
}

private fun ByteArray.hex() = joinToString("") { "%02x".format(it) }
