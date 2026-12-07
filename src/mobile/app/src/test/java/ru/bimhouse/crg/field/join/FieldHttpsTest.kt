package ru.bimhouse.crg.field.join

import com.sun.net.httpserver.HttpExchange
import com.sun.net.httpserver.HttpServer
import com.sun.net.httpserver.HttpsConfigurator
import com.sun.net.httpserver.HttpsServer
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Assert.assertThrows
import org.junit.Test
import java.io.IOException
import java.net.InetSocketAddress
import java.nio.file.Files
import java.nio.file.Path
import java.security.KeyStore
import java.security.MessageDigest
import java.util.Base64
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger
import javax.net.ssl.KeyManagerFactory
import javax.net.ssl.HttpsURLConnection
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLHandshakeException
import javax.net.ssl.SSLSocketFactory
import javax.net.ssl.TrustManagerFactory

class FieldHttpsTest {
    @Test
    fun onlyTheCorrectPublicKeyTrustsTheInternalCertificate() = withServer { fixture ->
        val hits = AtomicInteger()
        fixture.server.createContext(INFO_PATH) {
            hits.incrementAndGet()
            it.reply(200, """{"organizationName":"Northern Power"}""")
        }

        assertThrows(SSLHandshakeException::class.java) { FieldClient(Transport.SYSTEM).discover(fixture.origin) }
        val wrongPin = "sha256/" + Base64.getEncoder().encodeToString(ByteArray(32))
        assertThrows(SSLHandshakeException::class.java) { FieldClient(Transport.PINNED, wrongPin).discover(fixture.origin) }
        assertEquals(0, hits.get())

        val (origin, body) = FieldClient(Transport.PINNED, fixture.pin).discover(fixture.origin)
        assertEquals(fixture.origin, origin)
        assertEquals("""{"organizationName":"Northern Power"}""", body.decodeToString())
        assertEquals(1, hits.get())
    }

    @Test
    fun postSendsItsBodyOnlyToTheConfirmedOriginEvenAfterRedirects() = withServer { source ->
        withServer { foreign ->
            val leaked = AtomicInteger()
            foreign.server.createContext(JOIN_PATH) {
                leaked.incrementAndGet()
                it.reply(200, "{}")
            }
            val cleartext = HttpServer.create(InetSocketAddress("127.0.0.1", 0), 0)
            cleartext.createContext(JOIN_PATH) {
                leaked.incrementAndGet()
                it.reply(200, "{}")
            }
            cleartext.start()
            try {
                val requests = AtomicInteger()
                val targets = listOf(
                    foreign.origin.endpoint(JOIN_PATH).toString(),
                    "https://localhost:${foreign.server.address.port}$JOIN_PATH",
                    "http://127.0.0.1:${cleartext.address.port}$JOIN_PATH",
                )
                source.server.createContext(JOIN_PATH) {
                    val call = requests.getAndIncrement()
                    val received = it.requestBody.use { body -> body.readBytes().decodeToString() }
                    if (received != "test-invitation") {
                        it.reply(400, "{}")
                    } else if (call < targets.size) {
                        it.responseHeaders.set("Location", targets[call])
                        it.reply(307)
                    } else {
                        it.reply(200, """{"accepted":true}""")
                    }
                }
                val client = FieldClient(Transport.PINNED, source.pin)
                val body = "test-invitation".encodeToByteArray()
                repeat(targets.size) {
                    assertThrows(IOException::class.java) { client.post(source.origin, JOIN_PATH, body) }
                }
                assertEquals("""{"accepted":true}""", client.post(source.origin, JOIN_PATH, body).decodeToString())
                assertEquals(targets.size + 1, requests.get())
                assertEquals(0, leaked.get())
            } finally {
                cleartext.stop(0)
            }
        }
    }

    @Test
    fun inspectionReadsNameAndLogoBeforeSendingTheInvitation() = withServer { fixture ->
        val paths = mutableListOf<String>()
        fixture.server.createContext("/api/field/") { request ->
            val path = request.requestURI.toString()
            synchronized(paths) { paths.add(path) }
            val body = request.requestBody.use { it.readBytes().decodeToString() }
            when {
                path == INFO_PATH && request.requestMethod == "GET" && body.isEmpty() ->
                    request.reply(200, instanceInfo(logo = LOGO_PATH))
                path == LOGO_PATH && request.requestMethod == "GET" && body.isEmpty() -> {
                    request.responseHeaders.set("Content-Type", "image/svg+xml")
                    request.reply(200, "test-logo")
                }
                path == JOIN_PATH && request.requestMethod == "POST" && body == """{"invitationCode":"Code_123"}""" ->
                    request.reply(200, credentials())
                else -> request.reply(400)
            }
        }
        val invitation = Invitation.fromFields(fixture.origin.address, "Code_123", "https-pinned", fixture.pin)
        val pending = runBlocking { PendingJoin.inspect(invitation) }
        assertEquals("Монтаж", pending.server.info.organizationName)
        assertEquals("test-logo", pending.server.logo?.bytes?.decodeToString())
        assertEquals(listOf(INFO_PATH, LOGO_PATH), synchronized(paths) { paths.toList() })
        val credentials = runBlocking { pending.accept() }
        assertEquals("test-r", credentials.refreshToken)
        assertEquals(listOf(INFO_PATH, LOGO_PATH, INFO_PATH, JOIN_PATH), synchronized(paths) { paths.toList() })
    }

    @Test
    fun unsupportedProtocolLeavesTheInvitationUnconsumed() = withServer { fixture ->
        val joins = AtomicInteger()
        fixture.server.createContext(INFO_PATH) {
            it.reply(200, instanceInfo().replace("[1]", "[2]"))
        }
        fixture.server.createContext(JOIN_PATH) {
            joins.incrementAndGet()
            it.reply(200, credentials())
        }
        val invitation = Invitation.fromFields(fixture.origin.address, "Code_123", "https-pinned", fixture.pin)
        val pending = runBlocking { PendingJoin.inspect(invitation) }
        assertThrows(FieldIncompatible::class.java) { runBlocking { pending.accept() } }
        assertEquals(0, joins.get())
    }

    @Test
    fun apkDownloadDoesNotFollowRedirectsOrAcceptHtmlEvenOnAnExplicitOfficeAddress() {
        val received = AtomicInteger()
        val field = HttpServer.create(InetSocketAddress("127.0.0.1", 0), 0)
        val hash = "b".repeat(64)
        val path = "/m/apk/$hash/bhs-crg-field.apk"
        val type = java.util.concurrent.atomic.AtomicReference("text/html")
        val destination = Files.createTempFile("field-apk-", ".apk").toFile()
        field.createContext(path) {
            if (it.requestHeaders.getFirst("Authorization") != null || it.requestURI.rawQuery != null) {
                it.reply(400)
            } else if (type.get() == "redirect") {
                it.responseHeaders.set("Location", "/elsewhere")
                it.reply(302)
            } else {
                it.responseHeaders.set("Content-Type", type.get())
                it.reply(200, "apk-bytes".takeUnless { _ -> it.requestMethod == "HEAD" })
            }
        }
        field.createContext("/elsewhere") {
            received.incrementAndGet()
            it.reply(200, "never")
        }
        field.start()
        try {
            val origin = FieldOrigin.parse("http://127.0.0.1:${field.address.port}")
            val client = FieldClient(Transport.HTTP, cleartextOrigin = origin)
            assertFalse(client.apkAvailable(origin, path))
            assertThrows(IOException::class.java) { client.downloadApk(origin, path, destination) }
            type.set(APK_MIME)
            assertTrue(client.apkAvailable(origin, path))
            client.downloadApk(origin, path, destination)
            assertEquals("apk-bytes", destination.readText())
            type.set("redirect")
            assertFalse(client.apkAvailable(origin, path))
            assertThrows(IOException::class.java) { client.downloadApk(origin, path, destination) }
            assertEquals(0, received.get())
        } finally {
            field.stop(0)
            destination.delete()
        }
    }

    @Test
    fun upgradesOnPublicDiscoveryAndSendsTheCodeDirectlyViaHttps() = withServer { fixture ->
        val clearRequests = mutableListOf<String>()
        val cleartext = HttpServer.create(InetSocketAddress("127.0.0.1", 0), 0)
        cleartext.createContext("/") {
            synchronized(clearRequests) { clearRequests.add(it.requestMethod + " " + it.requestURI) }
            it.responseHeaders.set("Location", fixture.origin.endpoint(INFO_PATH).toString())
            it.reply(308)
        }
        val joinBody = java.util.concurrent.CompletableFuture<String>()
        fixture.server.createContext(INFO_PATH) {
            it.reply(200, instanceInfo())
        }
        fixture.server.createContext(JOIN_PATH) {
            joinBody.complete(it.requestBody.use { body -> body.readBytes().decodeToString() })
            it.reply(200, credentials())
        }
        val defaultFactory = HttpsURLConnection.getDefaultSSLSocketFactory()
        cleartext.start()
        HttpsURLConnection.setDefaultSSLSocketFactory(fixture.trustedTestFactory)
        try {
            val invitation = Invitation.fromFields("http://127.0.0.1:${cleartext.address.port}", "Code_123", "http")
            val pending = runBlocking { PendingJoin.inspect(invitation) }
            assertEquals(fixture.origin, pending.server.origin)
            assertEquals(Transport.SYSTEM, pending.server.transport)
            runBlocking { pending.accept() }
            assertEquals("""{"invitationCode":"Code_123"}""", joinBody.getNow(null))
            assertEquals(listOf("GET $INFO_PATH"), synchronized(clearRequests) { clearRequests.toList() })
        } finally {
            HttpsURLConnection.setDefaultSSLSocketFactory(defaultFactory)
            cleartext.stop(0)
        }
    }

    @Test
    fun legacyIdentityIsRejectedBeforeJoinAndMismatchCannotAuthorizeItsQueue() = withServer { fixture ->
        val info = java.util.concurrent.atomic.AtomicReference(instanceInfo(instance = null))
        val joined = AtomicInteger()
        fixture.server.createContext(INFO_PATH) { it.reply(200, info.get()) }
        fixture.server.createContext(JOIN_PATH) {
            joined.incrementAndGet()
            it.reply(200, credentials("7ee125ea-baa2-49eb-86ba-ccf4ede125bd"))
        }
        val invitation = Invitation.fromFields(fixture.origin.address, "Code_123", "https-pinned", fixture.pin)
        assertThrows(FieldTransportRejected::class.java) { runBlocking { PendingJoin.inspect(invitation) } }
        assertEquals(0, joined.get())
        info.set(instanceInfo())
        val inspected = runBlocking { PendingJoin.inspect(invitation) }
        assertThrows(FieldTransportRejected::class.java) { runBlocking { inspected.accept() } }
        assertEquals(1, joined.get())
    }

    private fun instanceInfo(instance: String? = testInstance, logo: String? = null): String =
        """{"organizationName":"Монтаж","logoUrl":${logo?.let { "\"$it\"" }},"protocolVersions":[1],"minimumSenderVersionCode":1""" +
            (instance?.let { ""","instanceId":"$it"""" } ?: "") + "}"

    private fun credentials(instance: String = testInstance): String =
        """{"instanceId":"$instance","deviceId":"47deda09-5a19-4fb5-9877-6a755ec73761","employeeId":"dfb5d9a1-2f3f-4f22-8b1d-e12d4ebbf819","accessToken":"test-a","refreshToken":"test-r","expiresAt":"2026-11-30T10:00:00Z"}"""

    private fun withServer(test: (Fixture) -> Unit) {
        val keyManagers = KeyManagerFactory.getInstance(KeyManagerFactory.getDefaultAlgorithm())
        keyManagers.init(keys, testPassword.toCharArray())
        val tls = SSLContext.getInstance("TLS").apply { init(keyManagers.keyManagers, null, null) }
        val trustManagers = TrustManagerFactory.getInstance(TrustManagerFactory.getDefaultAlgorithm())
        trustManagers.init(keys)
        val clientTls = SSLContext.getInstance("TLS").apply { init(null, trustManagers.trustManagers, null) }
        val certificate = keys.getCertificate("mob07-loopback")
        val hash = MessageDigest.getInstance("SHA-256").digest(certificate.publicKey.encoded)
        val pin = "sha256/" + Base64.getEncoder().encodeToString(hash)
        val server = HttpsServer.create(InetSocketAddress("127.0.0.1", 0), 0)
        server.httpsConfigurator = HttpsConfigurator(tls)
        server.start()
        try {
            test(Fixture(server, FieldOrigin.parse("https://127.0.0.1:${server.address.port}"), pin, clientTls.socketFactory))
        } finally {
            server.stop(0)
        }
    }

    private fun HttpExchange.reply(status: Int, text: String? = null) = use {
        val bytes = text?.encodeToByteArray()
        sendResponseHeaders(status, bytes?.size?.toLong() ?: -1)
        if (bytes != null) responseBody.write(bytes)
    }

    private data class Fixture(
        val server: HttpsServer,
        val origin: FieldOrigin,
        val pin: String,
        val trustedTestFactory: SSLSocketFactory,
    )

    private companion object {
        const val testInstance = "5299dfae-3fe8-4f3a-8a61-ae2a821bbfc2"
        const val testPassword = "bhs-test-only"
        val keys by lazy {
            val directory = Files.createTempDirectory("mob07-loopback")
            val keyStoreFile = directory.resolve("loopback.p12")
            val logFile = directory.resolve("keytool.log")
            val keytool = Path.of(System.getProperty("java.home"), "bin", "keytool")
            val windowsTool = keytool.resolveSibling("keytool.exe")
            val executable = if (Files.exists(windowsTool)) windowsTool else keytool
            try {
                val process = ProcessBuilder(
                    executable.toString(), "-genkeypair", "-keyalg", "EC", "-groupname", "secp256r1",
                    "-alias", "mob07-loopback", "-validity", "7", "-dname", "CN=localhost",
                    "-ext", "SAN=dns:localhost,ip:127.0.0.1", "-storetype", "PKCS12",
                    "-keystore", keyStoreFile.toString(), "-storepass", testPassword,
                ).redirectErrorStream(true).redirectOutput(logFile.toFile()).start()
                if (!process.waitFor(30, TimeUnit.SECONDS)) {
                    process.destroyForcibly().waitFor()
                    error("Не удалось выпустить тестовый сертификат за 30 секунд.")
                }
                check(process.exitValue() == 0) { "keytool не выпустил тестовый сертификат." }
                KeyStore.getInstance("PKCS12").apply {
                    Files.newInputStream(keyStoreFile).use { load(it, testPassword.toCharArray()) }
                }
            } finally {
                Files.deleteIfExists(keyStoreFile)
                Files.deleteIfExists(logFile)
                Files.delete(directory)
            }
        }
    }
}
