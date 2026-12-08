package ru.bimhouse.crg.field.entry

import android.content.Context
import android.content.pm.PackageManager
import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.assertTextContains
import androidx.compose.ui.test.hasText
import androidx.compose.ui.test.junit4.createEmptyComposeRule
import androidx.compose.ui.test.onAllNodesWithTag
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import androidx.compose.ui.test.performScrollTo
import androidx.compose.ui.test.performTextReplacement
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

    @Test
    fun backgroundInspectionReusesVerifiedInfoAndSeparatesMissingReleaseFromTransientFailure() = withFixture(ready = true) { fixture, binding ->
        runBlocking {
            val source = FieldApkUpdate(context)
            val target = FieldApkTarget(binding, null)
            assertNull(source.inspect(target, fixture.info().copy(androidReleaseVersionCode = null)).apk)
            assertNull(source.inspect(target, fixture.info().copy(androidReleaseVersionCode = fixture.installed)).apk)
            assertEquals(0, fixture.metadataRequests.get())
            val available = source.inspect(target, fixture.info())
            assertEquals(fixture.release, available.apk?.versionCode)
            assertEquals(0, fixture.infoRequests.get())
            assertEquals(1, fixture.metadataRequests.get())
            // The UI can reuse the candidate for the identical verified build.
            assertEquals(available, source.inspect(target))
            assertEquals(1, fixture.infoRequests.get())
            assertEquals(1, fixture.metadataRequests.get())

            fixture.metadataReply.set(404)
            assertNull(source.inspect(target, fixture.info(), fresh = true).apk)
            fixture.metadataReply.set(429)
            val limited = runCatching { source.inspect(target, fixture.info(), fresh = true) }.exceptionOrNull()
            assertEquals(429, (limited as? ru.bimhouse.crg.field.join.FieldHttpFailure)?.status)
        }
    }

    @Test
    fun workManagerPublishesThreeKindsAfterAuthorizedReads() = withFixture(ready = true) { fixture, binding ->
        val notifications = FieldNotifications(context)
        org.junit.Assume.assumeTrue(notifications.allowed())
        val owner = requireNotNull(binding.reportOwner)
        val manager = androidx.work.WorkManager.getInstance(context)
        val schedule = FieldExchangeSchedule(context, officeNetworkOnly = true)
        val tray = context.getSystemService(android.app.NotificationManager::class.java)
        val active = { tray.activeNotifications.filter { it.tag?.startsWith("field-work/") == true } }
        fun tick(): Long {
            val begin = android.os.SystemClock.elapsedRealtime()
            val name = "${owner.databaseName()}/exchange"
            fun work() = manager.getWorkInfosForUniqueWork(name).get(5, TimeUnit.SECONDS)
            val previous = work().map { it.id }.toSet()
            schedule.request(owner, afterLocalWrite = true)
            runBlocking {
                kotlinx.coroutines.withTimeout(25_000) {
                    while (work().none { it.id !in previous && it.state == androidx.work.WorkInfo.State.SUCCEEDED })
                        kotlinx.coroutines.delay(100)
                }
            }
            return android.os.SystemClock.elapsedRealtime() - begin
        }
        try {
            // The first complete Today and report reads establish a quiet baseline.
            tick()
            assertEquals(listOf("field-updates"), active().map { it.notification.channelId })
            assertEquals(1, fixture.infoRequests.get())
            assertEquals(1, fixture.todayRequests.get())
            runBlocking {
                withHistoryDatabase(context, owner) { db -> FieldAssignmentStore(db).request("2026-01-03") }
            }
            fixture.returnEvent.set(2)
            fixture.newAssignment.set(true)
            tick()
            val signals = active().associateBy { it.notification.channelId }
            val channels = setOf("field-returns", "field-assignments", "field-updates")
            assertEquals(channels, signals.keys)
            assertEquals(2, fixture.todayRequests.get())
            assertEquals(1, fixture.historyRequests.get())
            runBlocking {
                withHistoryDatabase(context, owner) { db -> assertEquals("2026-01-03", db.assignmentDao().state()?.scope) }
            }
            val twoSitesWithHistoryMs = tick()
            android.util.Log.i("Mob42Test", "Today: two sites with cached history, worker completed in $twoSitesWithHistoryMs ms")
            assertEquals(signals.mapValues { it.value.tag }, active().associate { it.notification.channelId to it.tag })

            fixture.todayReply.set(429)
            fixture.returnEvent.set(3)
            tick()
            val retried = active().associateBy { it.notification.channelId }
            assertEquals(channels, retried.keys)
            assertEquals(signals.getValue("field-assignments").tag, retried.getValue("field-assignments").tag)
            org.junit.Assert.assertNotEquals(signals.getValue("field-returns").tag, retried.getValue("field-returns").tag)
            fixture.todayReply.set(200)
            val update = signals.getValue("field-updates").notification.contentIntent
            update.send()
            await("Скачать обновление")
            compose.waitUntil(10_000) { compose.onAllNodes(hasText("Связь")).fetchSemanticsNodes().size >= 2 }
            compose.onNodeWithText("Скачать обновление").performScrollTo().assertIsDisplayed()
            compose.onNodeWithText("Загрузим APK", substring = true).assertDoesNotExist()

            retried.getValue("field-returns").notification.contentIntent.send()
            await("Уточнить объём")
            val assignmentIntent = signals.getValue("field-assignments").notification.contentIntent
            if (compose.onAllNodesWithTag("report-panel").fetchSemanticsNodes().isNotEmpty()) {
                compose.onNodeWithText("Отчёты").performClick()
            }
            val hours = compose.onNodeWithTag("report-hours")
            hours.performScrollTo().performTextReplacement(",")
            assignmentIntent.send()
            compose.waitForIdle()
            hours.assertTextContains(",")
            hours.performTextReplacement("6")
            await("Мои задания")

            retried.getValue("field-returns").notification.contentIntent.send()
            await("Уточнить объём")
            compose.onNodeWithText("Выбрать работу").performScrollTo().performClick()
            await("Выберите работу")
            assignmentIntent.send()
            compose.onNodeWithText("Выберите работу").assertIsDisplayed()
            compose.onNodeWithText("К отчёту").performScrollTo().performClick()
            await("Мои задания")
            compose.onNodeWithText("Мои задания").assertIsDisplayed()
            InstrumentationRegistry.getInstrumentation().uiAutomation.performGlobalAction(
                android.accessibilityservice.AccessibilityService.GLOBAL_ACTION_HOME)
        } finally {
            notifications.cancel(binding.compatibilityIdentity())
        }
    }

    @Test
    fun profileAsksAndroidOnlyAfterTapAndOffersSettingsAfterDenial() = withFixture(ready = true) { _, _ ->
        org.junit.Assume.assumeTrue(android.os.Build.VERSION.SDK_INT >= 33 && !FieldNotifications(context).allowed())
        val prefs = context.getSharedPreferences("field-notification-settings", Context.MODE_PRIVATE)
        org.junit.Assume.assumeFalse(prefs.getBoolean("asked", false))
        val system = InstrumentationRegistry.getInstrumentation().uiAutomation
        val accessibility = system.serviceInfo
        accessibility.flags = accessibility.flags or android.accessibilityservice.AccessibilityServiceInfo.FLAG_REPORT_VIEW_IDS
        system.serviceInfo = accessibility
        fun denyButton() = system.rootInActiveWindow?.let { root ->
            root.findAccessibilityNodeInfosByViewId("${root.packageName}:id/permission_deny_button").firstOrNull()
        }
        ActivityScenario.launch(EntryActivity::class.java).use {
            await("Мои отчёты")
            assertNull(denyButton())
            compose.onNodeWithText("Профиль").performClick()
            await("Включить уведомления")
            assertNull(denyButton())
            compose.onNodeWithText("Включить уведомления").performScrollTo().performClick()
            compose.waitUntil(10_000) { denyButton() != null }
            org.junit.Assert.assertTrue(denyButton()?.performAction(android.view.accessibility.AccessibilityNodeInfo.ACTION_CLICK) == true)
            await("Настройки Android")
            compose.onNodeWithText("Уведомления запрещены в Android").assertIsDisplayed()
            compose.onNodeWithText("Настройки Android").performScrollTo().performClick()
            compose.waitUntil(10_000) { system.rootInActiveWindow?.packageName?.toString() == "com.android.settings" }
            system.performGlobalAction(android.accessibilityservice.AccessibilityService.GLOBAL_ACTION_BACK)
        }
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
    val infoRequests = AtomicInteger()
    val metadataRequests = AtomicInteger()
    val metadataReply = AtomicInteger(200)
    val todayRequests = AtomicInteger()
    val historyRequests = AtomicInteger()
    val todayReply = AtomicInteger(200)
    val returnEvent = AtomicInteger(1)
    val newAssignment = AtomicBoolean()
    private val workSite = UUID.randomUUID().toString()
    private val secondSite = UUID.randomUUID().toString()
    private val workReport = UUID.randomUUID().toString()
    private val assignment = UUID.randomUUID().toString()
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
        androidReleaseVersionCode = release, instanceId = instance, dailyAssignmentEntry = true)

    fun binding(ready: Boolean) = FieldBinding("http://127.0.0.1:${server.localPort}", Transport.HTTP, null, info().organizationName,
        FieldCredentials(UUID.randomUUID().toString(), UUID.randomUUID().toString(), "fixture-access", "fixture-refresh",
            Instant.now().plusSeconds(1800).toString(), instance), "Europe/Moscow".takeIf { ready })

    private fun serve(socket: Socket) {
        socket.soTimeout = 2_000
        val reader = socket.getInputStream().bufferedReader(Charsets.US_ASCII)
        val line = reader.readLine().orEmpty()
        while (!reader.readLine().isNullOrEmpty()) { /* Consume request headers. */ }
        when (line.substringBeforeLast(' ')) {
            "GET /api/field/info" -> {
                infoRequests.incrementAndGet()
                respond(socket, "200 OK", fieldSyncJson.encodeToString(FieldInfo.serializer(), info()))
            }
            "GET /m/android-release.json" -> {
                metadataRequests.incrementAndGet()
                if (delayNextMetadata.compareAndSet(true, false)) {
                    oldMetadataStarted.countDown()
                    releaseOldMetadata.await(25, TimeUnit.SECONDS)
                    try { respond(socket, "404 Not Found") } finally { oldMetadataFinished.countDown() }
                } else when (metadataReply.get()) {
                    404 -> respond(socket, "404 Not Found")
                    429 -> respond(socket, "429 Too Many Requests")
                    else -> respond(socket, "200 OK", metadata)
                }
            }
            "HEAD $apkPath" -> respond(socket, "200 OK", contentType = "application/vnd.android.package-archive")
            "GET /api/field/v1/reports?since=0&limit=50",
            "GET /api/field/v1/reports?since=1&limit=50",
            "GET /api/field/v1/reports?since=2&limit=50",
            "GET /api/field/v1/reports?since=3&limit=50" -> {
                val since = line.substringAfter("since=").substringBefore("&").toInt()
                val event = returnEvent.get()
                val report = """{"id":"$workReport","seq":$event,"version":"$event","status":"returned",
                    "date":"2026-12-07","shift":"day","constructionId":"$workSite",
                    "lastReturn":{"eventSeq":$event,"comment":"Уточнить объём","returnedAt":"2026-12-07T10:00:00Z"}}"""
                val items = if (event > since) report else ""
                respond(socket, "200 OK", """{"items":[$items],"deleted":[],"cursor":$event,"more":false,
                    "supportsReturnHistory":true,"supportsReturnEventSeq":true}""")
            }
            "GET /api/field/v1/daily-assignments" -> {
                todayRequests.incrementAndGet()
                if (todayReply.get() != 200) {
                    respond(socket, "${todayReply.get()} Unavailable")
                    return
                }
                val now = Instant.now()
                val day = now.atZone(java.time.ZoneId.of("Europe/Moscow")).toLocalDate()
                val work = if (newAssignment.get()) """{"dailyAssignmentId":"$assignment","workTypeId":"$assignment",
                    "unitId":"$assignment","name":"Работа","state":"assigned","canTransfer":true,"assignmentProof":"test"}""" else ""
                val east = now.atZone(java.time.ZoneId.of("Asia/Vladivostok")).toLocalDate()
                respond(socket, "200 OK", """{"snapshotAt":"$now","items":[{"constructionId":"$workSite",
                    "name":"Стройка","date":"$day","timeZoneId":"Europe/Moscow","items":[$work]},
                    {"constructionId":"$secondSite","name":"Восток","date":"$east",
                    "timeZoneId":"Asia/Vladivostok","items":[]}]}""")
            }
            "GET /api/field/v1/daily-assignments?date=2026-01-03" -> {
                historyRequests.incrementAndGet()
                respond(socket, "200 OK", """{"snapshotAt":"${Instant.now()}","items":[]}""")
            }
            "PUT /api/field/v1/device/observation" ->
                respond(socket, "200 OK", """{"lastContactAt":"${Instant.now()}"}""")
            else -> {
                if (line.startsWith("GET /api/field/v1/references/"))
                    respond(socket, "200 OK", """{"items":[],"state":"ready","replace":true,"more":false,"cursor":"1"}""")
                else respond(socket, "404 Not Found")
            }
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
