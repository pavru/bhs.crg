package ru.bimhouse.crg.field.entry

import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import ru.bimhouse.crg.field.join.FieldInfo

class FieldApkTest {
    private val sha = "a".repeat(64)
    private val signer = "b".repeat(64)
    private val packageId = "biz.bimhouse.crg.fieldapp"
    private val apk = FieldApk(3001000, "3.1.0", packageId, 26, listOf(1), signer, sha,
        "/m/apk/$sha/bhs-crg-field.apk")
    private val info = FieldInfo("Тест", protocolVersions = listOf(1), minimumSenderVersionCode = 1,
        androidReleaseVersionCode = 3001000)

    @Test
    fun onlyACompatibleNewerArtifactForTheSamePackageAndCertificateIsOffered() {
        fun FieldApk.fits(checked: FieldInfo = info) = fits(checked, 3000000, packageId, signer, 26, setOf(1))
        assertTrue(apk.fits())
        assertFalse(apk.fits(info.copy(androidReleaseVersionCode = null)))
        assertFalse(apk.fits(info.copy(androidReleaseVersionCode = 3002000)))
        assertFalse(apk.fits(info.copy(minimumSenderVersionCode = 3002000)))
        assertFalse(apk.copy(minSdk = 27).fits())
        assertFalse(apk.copy(applicationId = "another.package").fits())
        assertFalse(apk.copy(signerSha256 = sha).fits())
        assertFalse(apk.copy(apkPath = "https://example.test/m/apk/$sha/bhs-crg-field.apk").fits())
        assertFalse(apk.copy(versionName = "3.0.0").fits())
        assertFalse(apk.fits(info, apk.versionCode, packageId, signer, 26, setOf(1)))
    }

    @Test
    fun aV2OnlyReleaseCannotStrandAStoredV1Operation() {
        val newerServer = info.copy(protocolVersions = listOf(1, 2))
        val v2Only = apk.copy(protocolVersions = listOf(2))
        assertFalse(v2Only.fits(newerServer, 3000000, packageId, signer, 36, setOf(1)))
        assertTrue(v2Only.fits(newerServer, 3000000, packageId, signer, 36, emptySet()))
        assertTrue(apk.copy(protocolVersions = listOf(1, 2)).fits(newerServer, 3000000, packageId, signer, 36, setOf(1)))
    }
}
