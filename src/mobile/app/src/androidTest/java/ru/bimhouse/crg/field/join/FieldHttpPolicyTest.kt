package ru.bimhouse.crg.field.join

import android.security.NetworkSecurityPolicy
import androidx.test.ext.junit.runners.AndroidJUnit4
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertThrows
import org.junit.Test
import org.junit.runner.RunWith
import java.io.IOException
import java.net.InetAddress
import java.net.Proxy
import java.net.ServerSocket
import java.net.SocketTimeoutException
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit

@RunWith(AndroidJUnit4::class)
class FieldHttpPolicyTest {
    @Test
    fun plainHttpIsAvailableOnlyThroughTheFieldClientForTheInvitedHostAndPort() {
        val policy = NetworkSecurityPolicy.getInstance()
        assertFalse(policy.isCleartextTrafficPermitted)
        assertFalse(policy.isCleartextTrafficPermitted("127.0.0.1"))
        assertFalse(policy.isCleartextTrafficPermitted("example.invalid"))
        val worker = Executors.newSingleThreadExecutor()
        val loopback = InetAddress.getByName("127.0.0.1")
        try {
            ServerSocket(0, 1, loopback).use { allowed ->
                ServerSocket(0, 1, loopback).use { ignored ->
                    allowed.soTimeout = 5_000
                    val origin = FieldOrigin.parse("http://127.0.0.1:${allowed.localPort}")
                    val otherPort = FieldOrigin.parse("http://127.0.0.1:${ignored.localPort}")
                    val otherHost = FieldOrigin.parse("http://localhost:${allowed.localPort}")
                    val infoRequest = worker.submit<String> {
                        allowed.accept().use { connection ->
                            connection.soTimeout = 5_000
                            val input = connection.getInputStream().bufferedReader(Charsets.US_ASCII)
                            val request = input.readLine()
                            while (input.readLine().isNotEmpty()) { /* Discard the remaining headers. */ }
                            connection.getOutputStream().write(
                                "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n2\r\n{}\r\n0\r\n\r\n"
                                    .toByteArray(Charsets.US_ASCII),
                            )
                            request
                        }
                    }
                    val client = FieldClient(Transport.HTTP, cleartextOrigin = origin)
                    assertThrows(IOException::class.java) {
                        origin.endpoint(INFO_PATH).toURL().openConnection(Proxy.NO_PROXY).apply {
                            connectTimeout = 1_000
                            readTimeout = 1_000
                        }.getInputStream().close()
                    }
                    assertThrows(IOException::class.java) { client.discover(otherHost) }
                    assertThrows(IOException::class.java) { client.discover(otherPort) }
                    assertEquals("{}", client.discover(origin).second.decodeToString())
                    assertEquals("GET /api/field/info HTTP/1.1", infoRequest.get(5, TimeUnit.SECONDS))

                    val joinRequest = worker.submit<Pair<String, String>> {
                        allowed.accept().use { connection ->
                            connection.soTimeout = 5_000
                            val input = connection.getInputStream().bufferedReader(Charsets.US_ASCII)
                            val request = input.readLine()
                            while (input.readLine().isNotEmpty()) { /* Discard the remaining headers. */ }
                            val sentCode = buildString { repeat(4) { append(input.read().toChar()) } }
                            connection.getOutputStream().write(
                                "HTTP/1.1 307 Temporary Redirect\r\nLocation: ${otherPort.endpoint(JOIN_PATH)}\r\nContent-Length: 0\r\n\r\n"
                                    .toByteArray(Charsets.US_ASCII),
                            )
                            request to sentCode
                        }
                    }
                    assertThrows(IOException::class.java) { client.post(origin, JOIN_PATH, "code".encodeToByteArray()) }
                    assertEquals("POST /api/field/join HTTP/1.1" to "code", joinRequest.get(5, TimeUnit.SECONDS))
                    ignored.soTimeout = 250
                    assertThrows(SocketTimeoutException::class.java) { ignored.accept().close() }
                }
            }
        } finally {
            worker.shutdownNow()
        }
    }
}
