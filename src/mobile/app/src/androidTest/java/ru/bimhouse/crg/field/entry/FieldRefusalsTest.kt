package ru.bimhouse.crg.field.entry

import androidx.test.platform.app.InstrumentationRegistry
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.put
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import ru.bimhouse.crg.field.join.FieldHttpFailure
import ru.bimhouse.crg.field.join.FieldInfo
import java.io.IOException
import java.time.Instant
import java.time.LocalDate
import java.time.ZoneId
import java.util.UUID
import javax.net.ssl.SSLHandshakeException

class FieldRefusalsTest {
    @Test
    fun allMob21RefusalsPreserveTheSavedDraftAndStableAction() = runBlocking {
        val responses = mapOf(
            "offline" to IOException("Network unavailable"),
            "server-unavailable" to IOException("Connection refused"),
            "server-identity" to SSLHandshakeException("Changed server key"),
            "device-revoked" to FieldHttpFailure(403, "device-revoked"),
            "client-outdated" to FieldHttpFailure(409, "client-outdated"),
            "period-closed" to FieldHttpFailure(409, "period-closed", buildJsonObject {
                put("closedThrough", "2026-09-30")
            }.toString().encodeToByteArray()),
            "manager-report-conflict" to FieldHttpFailure(409, "manager-report-conflict", buildJsonObject {
                put("existingId", UUID.randomUUID().toString())
            }.toString().encodeToByteArray()),
        )
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        for ((reason, failure) in responses) {
            val owner = ReportOwner("refusal-test", UUID.randomUUID())
            val id = UUID.randomUUID()
            val action = LocalAction(UUID.randomUUID(), Instant.parse("2026-09-17T04:00:00Z"))
            val db = OfflineDatabase.open(context, owner)
            try {
                val store = OfflineReportStore(db)
                val draft = store.create(id, ReportInput(
                    ReportPlacement(ZoneId.of("Europe/Moscow"), constructionId = UUID.randomUUID()),
                    LocalDate.parse("2026-09-17"), hours = "8", note = "Сохранённый черновик",
                ), action)
                val delivery = FieldDeliveryStore(db)
                val compatibility = FieldCompatibilityGate(20, persist = { true })
                compatibility.check { FieldInfo("Тест", protocolVersions = listOf(1), minimumSenderVersionCode = 20) }
                val outbox = FieldOutbox(delivery, { error("No GET is expected") }) {
                    compatibility.write({ true }) { throw failure }
                }
                val result = runCatching { outbox.deliver() }
                val state = delivery.state(id.toString())
                if (reason == "client-outdated") {
                    assertTrue(compatibility.status.value.awaitingProof)
                    assertNull(state.refusal)
                    assertEquals(reason, (result.exceptionOrNull() as FieldHttpFailure).reason)
                } else if (failure is FieldHttpFailure) {
                    assertEquals(reason, state.refusal)
                } else {
                    assertNotNull(result.exceptionOrNull())
                }
                assertEquals(action.id.toString(), delivery.pending().single().actionId)
                assertEquals(action.id.toString(), state.request()?.body?.fieldText("changeId"))
                assertEquals(draft, store.report(id))
            } finally {
                db.close()
                context.deleteDatabase(owner.databaseName())
            }
        }
    }
}
