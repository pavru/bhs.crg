package ru.bimhouse.crg.field.join

import android.app.Application
import android.os.Bundle
import android.os.Parcel
import androidx.lifecycle.SavedStateHandle
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeout
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith
import java.io.File
import java.net.InetAddress
import java.net.ServerSocket
import java.nio.file.Files
import java.util.UUID
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit

@RunWith(AndroidJUnit4::class)
class JoinRestoreTest {
    @Test
    fun restoredInvitationChecksCompanyAgainAndCanBeDeclinedWithoutPosting() = runBlocking {
        val target = InstrumentationRegistry.getInstrumentation().targetContext
        val directory = Files.createTempDirectory(target.cacheDir.toPath(), "mob07-restore").toFile()
        val app = object : Application() {
            init { attachBaseContext(target) }
            override fun getNoBackupFilesDir(): File = directory
        }
        val worker = Executors.newSingleThreadExecutor()
        try {
            ServerSocket(0, 2, InetAddress.getByName("127.0.0.1")).use { server ->
                server.soTimeout = 10_000
                val responses = worker.submit<List<String>> {
                    List(2) { index -> respondWithCompany(server, "Компания ${index + 1}") }
                }
                val invitation = Invitation.fromFields("http://127.0.0.1:${server.localPort}", "one-time-test-invite", "http")
                val saved = SavedStateHandle()
                val first = withContext(Dispatchers.Main) {
                    JoinModel(app, saved).also { it.invitationReceived(invitation.encode()) }
                }
                awaitCompany(first, "Компания 1")
                val restoredState = withContext(Dispatchers.Main) { copySavedState(saved, invitation.invitationCode) }
                val restored = withContext(Dispatchers.Main) { JoinModel(app, restoredState) }
                awaitCompany(restored, "Компания 2")
                assertEquals(List(2) { "GET /api/field/info HTTP/1.1" }, responses.get(5, TimeUnit.SECONDS))

                withContext(Dispatchers.Main) {
                    assertTrue(restored.requested)
                    restored.goBack()
                    assertTrue(restoredState.keys().isEmpty())
                }
                assertFalse(directory.resolve("field-binding.v1").exists())
            }
        } finally {
            worker.shutdownNow()
            directory.deleteRecursively()
        }
    }

    private suspend fun awaitCompany(model: JoinModel, name: String) = withContext(Dispatchers.Main) {
        withTimeout(10_000) {
            while (model.busy || model.pending?.server?.info?.organizationName != name) delay(20)
        }
    }

    private fun copySavedState(handle: SavedStateHandle, secret: String): SavedStateHandle {
        val parcel = Parcel.obtain()
        val key = handle.keys().single()
        try {
            parcel.writeBundle(requireNotNull(handle.get<Bundle>(key)))
            assertFalse(parcel.marshall().decodeToString().contains(secret))
            parcel.setDataPosition(0)
            return SavedStateHandle(mapOf(key to requireNotNull(parcel.readBundle())))
        } finally {
            parcel.recycle()
        }
    }

    private fun respondWithCompany(server: ServerSocket, name: String): String = server.accept().use { connection ->
        connection.soTimeout = 5_000
        val request = connection.getInputStream().bufferedReader(Charsets.US_ASCII)
        val line = request.readLine()
        while (request.readLine().isNotEmpty()) { /* Discard the remaining headers. */ }
        val response = """{"organizationName":"$name","protocolVersions":[1],"minimumSenderVersionCode":1,"instanceId":"${UUID.randomUUID()}"}"""
            .encodeToByteArray()
        connection.getOutputStream().apply {
            write("HTTP/1.1 200 OK\r\nContent-Length: ${response.size}\r\nConnection: close\r\n\r\n".encodeToByteArray())
            write(response)
            flush()
        }
        line
    }
}
