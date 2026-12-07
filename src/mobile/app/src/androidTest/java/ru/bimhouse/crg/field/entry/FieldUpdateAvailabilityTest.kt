package ru.bimhouse.crg.field.entry

import android.content.Context
import android.content.pm.PackageManager
import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.hasText
import androidx.compose.ui.test.junit4.createEmptyComposeRule
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import androidx.compose.ui.test.performScrollTo
import androidx.test.core.app.ActivityScenario
import androidx.test.platform.app.InstrumentationRegistry
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Rule
import org.junit.Test
import ru.bimhouse.crg.field.join.ExchangeCompatibility
import ru.bimhouse.crg.field.join.FieldBinding
import ru.bimhouse.crg.field.join.FieldBindingStore
import ru.bimhouse.crg.field.join.FieldCredentials
import ru.bimhouse.crg.field.join.FieldInfo
import ru.bimhouse.crg.field.join.Transport
import java.io.IOException
import java.net.InetAddress
import java.net.ServerSocket
import java.net.Socket
import java.security.MessageDigest
import java.time.Instant
import java.util.UUID
import java.util.concurrent.CountDownLatch
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger

class FieldUpdateAvailabilityTest {
    private val context = InstrumentationRegistry.getInstrumentation().targetContext

    @get:Rule val compose = createEmptyComposeRule()

    @Test
    fun newerExchangePauseRefreshesTheApkWhileTheOldCheckIsStillPending() = withFixture(ready = true) { fixture, binding ->
        val gate = FieldCompatibilityGate.forBinding(context, binding, fixture.installed)
        runBlocking { gate.check { fixture.info() } }
        fixture.delayNextMetadata.set(true)

        ActivityScenario.launch(EntryActivity::class.java).use {
            compose.waitUntil(20_000) { fixture.oldMetadataStarted.count == 0L }
            fixture.minimum.set(fixture.release)
            compose.waitUntil(15_000) {
                runBlocking { gate.check { fixture.info() } }
                gate.status.value.state == ExchangeCompatibility.BELOW_MINIMUM
            }
            await("Скачать обновление")
            compose.onNodeWithText("Для отправки нужно обновление").performScrollTo().assertIsDisplayed()

            fixture.releaseOldMetadata.countDown()
            compose.waitUntil(10_000) { fixture.oldMetadataFinished.count == 0L }
            compose.onNodeWithText("Для отправки нужно обновление").performScrollTo().assertIsDisplayed()
            compose.onNodeWithText("Скачать обновление").performScrollTo().assertIsDisplayed()
        }
    }

    @Test
    fun savedBindingWithoutCompanyZoneCanOfferAnUpdate() = withFixture(ready = false) { _, binding ->
        ActivityScenario.launch(EntryActivity::class.java).use {
            await("Скачать обновление")
            compose.onNodeWithText("Подключение сохранено. Для завершения нужен часовой пояс компании.").assertIsDisplayed()
            compose.onNodeWithText("Обмен продолжается", substring = true).assertDoesNotExist()
            compose.onNodeWithText("Скачать обновление").performScrollTo().performClick()
            compose.onNodeWithText("Загрузим APK с сервера компании. Для установки Android запросит подтверждение.")
                .assertIsDisplayed()
            compose.onNodeWithText("Отмена").performClick()
        }
        val saved = FieldBindingStore(context).load()
        assertEquals(binding.credentials.deviceId, saved?.credentials?.deviceId)
        assertNull(saved?.companyZoneId)
    }

    private fun await(text: String) = compose.waitUntil(20_000) {
        compose.onAllNodes(hasText(text)).fetchSemanticsNodes().isNotEmpty()
    }

    private fun withFixture(ready: Boolean, test: (UpdateFixture, FieldBinding) -> Unit) {
        val bindings = FieldBindingStore(context)
        val previous = bindings.load()
        UpdateFixture(context).use { fixture ->
            val binding = fixture.binding(ready)
            val owner = requireNotNull(binding.reportOwner)
            try {
                bindings.save(binding)
                test(fixture, binding)
            } finally {
                FieldExchangeSchedule(context).stop(owner)
                if (previous == null) bindings.disconnect() else bindings.save(previous)
                context.deleteDatabase(owner.databaseName())
            }
        }
    }
}

private class UpdateFixture(context: Context) : AutoCloseable {
    val installed = context.installedFieldVersion()
    val release = installed + 1
    val minimum = AtomicInteger(1)
    val delayNextMetadata = AtomicBoolean()
    val oldMetadataStarted = CountDownLatch(1)
    val releaseOldMetadata = CountDownLatch(1)
    val oldMetadataFinished = CountDownLatch(1)
    private val instance = UUID.randomUUID().toString()
    private val digest = "a".repeat(64)
    private val apkPath = "/m/apk/$digest/bhs-crg-field.apk"
    private val versionName = "${release / 1_000_000}.${release / 1_000 % 1_000}.${release % 1_000}"

    @Suppress("DEPRECATION")
    private val signer = MessageDigest.getInstance("SHA-256").digest(
        context.packageManager.getPackageInfo(context.packageName, PackageManager.GET_SIGNATURES)
            .signatures!!.single().toByteArray(),
    ).joinToString("") { "%02x".format(it) }
    private val metadata = """
        {"versionCode":$release,"versionName":"$versionName","applicationId":"${context.packageName}",
        "minSdk":26,"protocolVersions":[1],"signerSha256":"$signer","sha256":"$digest","apkPath":"$apkPath"}
    """.trimIndent()

    private val executor = Executors.newCachedThreadPool()
    private val server = ServerSocket(0, 10, InetAddress.getByName("127.0.0.1"))

    init {
        executor.submit {
            while (!server.isClosed) {
                val socket = try { server.accept() } catch (_: IOException) { break }
                executor.submit { socket.use(::serve) }
            }
        }
    }

    fun info() = FieldInfo("Тестовая компания", protocolVersions = listOf(1), minimumSenderVersionCode = minimum.get(),
        androidReleaseVersionCode = release, instanceId = instance)

    fun binding(ready: Boolean) = FieldBinding("http://127.0.0.1:${server.localPort}", Transport.HTTP, null, info().organizationName,
        FieldCredentials(UUID.randomUUID().toString(), UUID.randomUUID().toString(), "fixture-access", "fixture-refresh",
            Instant.now().plusSeconds(1800).toString(), instance), "Europe/Moscow".takeIf { ready })

    private fun serve(socket: Socket) {
        socket.soTimeout = 2_000
        val reader = socket.getInputStream().bufferedReader(Charsets.US_ASCII)
        val line = reader.readLine().orEmpty()
        while (!reader.readLine().isNullOrEmpty()) { /* Consume request headers. */ }
        when (line.substringBeforeLast(' ')) {
            "GET /api/field/info" -> respond(socket, "200 OK", fieldSyncJson.encodeToString(FieldInfo.serializer(), info()))
            "GET /m/android-release.json" -> {
                if (delayNextMetadata.compareAndSet(true, false)) {
                    oldMetadataStarted.countDown()
                    releaseOldMetadata.await(25, TimeUnit.SECONDS)
                    try { respond(socket, "404 Not Found") } finally { oldMetadataFinished.countDown() }
                } else respond(socket, "200 OK", metadata)
            }
            "HEAD $apkPath" -> respond(socket, "200 OK", contentType = "application/vnd.android.package-archive")
            else -> respond(socket, "404 Not Found")
        }
    }

    private fun respond(socket: Socket, status: String, body: String = "", contentType: String = "application/json") {
        val bytes = body.encodeToByteArray()
        socket.getOutputStream().apply {
            write("HTTP/1.1 $status\r\nContent-Type: $contentType\r\nContent-Length: ${bytes.size}\r\nConnection: close\r\n\r\n"
                .encodeToByteArray())
            write(bytes)
        }
    }

    override fun close() {
        releaseOldMetadata.countDown()
        server.close()
        executor.shutdownNow()
    }
}
