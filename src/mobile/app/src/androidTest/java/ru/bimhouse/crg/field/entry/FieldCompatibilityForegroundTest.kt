package ru.bimhouse.crg.field.entry

import androidx.compose.ui.test.hasText
import androidx.compose.ui.test.junit4.createEmptyComposeRule
import androidx.lifecycle.Lifecycle
import androidx.test.core.app.ActivityScenario
import androidx.test.platform.app.InstrumentationRegistry
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Rule
import org.junit.Test
import ru.bimhouse.crg.field.join.FieldBinding
import ru.bimhouse.crg.field.join.FieldBindingStore
import ru.bimhouse.crg.field.join.FieldCredentials
import ru.bimhouse.crg.field.join.Transport
import java.io.IOException
import java.net.InetAddress
import java.net.ServerSocket
import java.time.Instant
import java.time.LocalDate
import java.time.ZoneId
import java.util.UUID
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicInteger

class FieldCompatibilityForegroundTest {
    @get:Rule val compose = createEmptyComposeRule()

    @Test
    fun returningToAConnectedAppRechecksAnUpgradedServerWithoutLosingAQueuedReport() {
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        val bindings = FieldBindingStore(context)
        val previous = bindings.load()
        val now = Instant.now()
        val zone = ZoneId.of("Europe/Moscow")
        val reportId = UUID.randomUUID()
        val change = LocalAction(UUID.randomUUID(), now)
        val instance = UUID.randomUUID().toString()
        val credentials = FieldCredentials(UUID.randomUUID().toString(), UUID.randomUUID().toString(),
            "fixture-access", "fixture-refresh", now.plusSeconds(1800).toString(), instance)
        val minimum = AtomicInteger(1)
        val checked = AtomicInteger()
        val worker = Executors.newSingleThreadExecutor()
        ServerSocket(0, 10, InetAddress.getByName("127.0.0.1")).use { api ->
            val binding = FieldBinding("http://127.0.0.1:${api.localPort}", Transport.HTTP, null, "Полигон совместимости",
                credentials, zone.id)
            val owner = requireNotNull(binding.reportOwner)
            worker.submit {
                while (!api.isClosed) {
                    try {
                        api.accept().use { socket ->
                            socket.soTimeout = 2_000
                            val request = socket.getInputStream().bufferedReader(Charsets.US_ASCII)
                            val line = request.readLine().orEmpty()
                            while (!request.readLine().isNullOrEmpty()) { /* Consume request headers. */ }
                            val info = line.startsWith("GET /api/field/info ")
                            val code = if (info) "200 OK" else "404 Not Found"
                            val body = if (info) """
                                {"organizationName":"Полигон совместимости","instanceId":"$instance",
                                "protocolVersions":[1],"minimumSenderVersionCode":${minimum.get()},
                                "dailyAssignmentEntry":true}
                            """.trimIndent() else """{"reason":"fixture-unavailable"}"""
                            val bytes = body.encodeToByteArray()
                            socket.getOutputStream().apply {
                                write("HTTP/1.1 $code\r\nContent-Type: application/json\r\nContent-Length: ${bytes.size}\r\nConnection: close\r\n\r\n"
                                    .encodeToByteArray())
                                write(bytes)
                            }
                            if (info) checked.incrementAndGet()
                        }
                    } catch (_: IOException) {
                        if (api.isClosed) break
                    }
                }
            }
            try {
                bindings.save(binding)
                runBlocking {
                    OfflineReportStore.open(context, owner).use { store ->
                        store.create(reportId, ReportInput(ReportPlacement(zone, constructionId = UUID.randomUUID()),
                            LocalDate.now(zone), hours = "8", note = "Остаётся на устройстве"), change)
                    }
                }
                ActivityScenario.launch(EntryActivity::class.java).use { scenario ->
                    compose.waitUntil(20_000) {
                        checked.get() > 0 && compose.onAllNodes(hasText("Мои отчёты")).fetchSemanticsNodes().isNotEmpty()
                    }
                    scenario.moveToState(Lifecycle.State.CREATED)
                    minimum.set(2_100_000_000)
                    scenario.moveToState(Lifecycle.State.RESUMED)
                    compose.waitUntil(20_000) {
                        compose.onAllNodes(hasText("Для отправки нужно обновление")).fetchSemanticsNodes().isNotEmpty()
                    }
                }
                runBlocking {
                    OfflineReportStore.open(context, owner).use { store ->
                        assertEquals(change.id.toString(), store.pendingActions().single().actionId)
                        assertEquals("Остаётся на устройстве", store.report(reportId)?.report?.note)
                    }
                }
                assertEquals(credentials.deviceId, bindings.load()?.credentials?.deviceId)
            } finally {
                api.close()
                worker.shutdownNow()
                FieldExchangeSchedule(context).stop(owner)
                if (previous == null) bindings.disconnect() else bindings.save(previous)
                context.deleteDatabase(owner.databaseName())
            }
        }
    }
}
