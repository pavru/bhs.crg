package ru.bimhouse.crg.field.join

import android.content.ContextWrapper
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Test
import org.junit.runner.RunWith
import java.io.File
import java.nio.file.Files
import java.util.UUID

@RunWith(AndroidJUnit4::class)
class FieldBindingStoreTest {
    @Test
    fun pendingBindingSurvivesReopenAndCanBeRemovedOnItsOwn() {
        val application = InstrumentationRegistry.getInstrumentation().targetContext
        val directory = Files.createTempDirectory(application.cacheDir.toPath(), "mob07-binding").toFile()
        val sandbox = object : ContextWrapper(application) {
            override fun getNoBackupFilesDir(): File = directory
        }
        val unrelatedLocalData = File(directory, "local-report").apply { writeText("Report stays here") }
        val credentials = FieldCredentials(
            UUID.randomUUID().toString(), UUID.randomUUID().toString(),
            "test-access-token", "test-refresh-token", "2026-11-30T10:00:00Z",
        )
        val binding = FieldBinding("https://field.example", Transport.SYSTEM, null, "Монтаж", credentials)
        try {
            assertNull(FieldBindingStore(sandbox).load())
            FieldBindingStore(sandbox).save(binding)
            val reopened = requireNotNull(FieldBindingStore(sandbox).load())
            assertEquals(binding.address, reopened.address)
            assertEquals(binding.organizationName, reopened.organizationName)
            assertEquals(credentials.refreshToken, reopened.credentials.refreshToken)
            assertNull(reopened.companyZoneId)
            val onDisk = directory.resolve("field-binding.v1").readBytes().decodeToString()
            assertFalse(onDisk.contains(credentials.accessToken))
            assertFalse(onDisk.contains(credentials.refreshToken))

            FieldBindingStore(sandbox).disconnect()
            assertNull(FieldBindingStore(sandbox).load())
            assertEquals("Report stays here", unrelatedLocalData.readText())
        } finally {
            directory.deleteRecursively()
        }
    }
}
