package ru.bimhouse.crg.field.entry

import androidx.test.platform.app.InstrumentationRegistry
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.put
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import ru.bimhouse.crg.field.join.FieldHttpFailure
import java.io.IOException
import java.time.Instant
import java.time.LocalDate
import java.time.ZoneId
import java.util.UUID

class FieldDeliveryRegressionTest {
    @Test
    fun correctedSnapshotReplacesDefinitivelyRejectedRequest() = runBlocking {
        withDatabase { db ->
            val reports = OfflineReportStore(db)
            val delivery = FieldDeliveryStore(db)
            val id = UUID.randomUUID()
            val draft = input().copy(hours = "8.123")
            val saved = reports.create(id, draft, action())
            val requests = mutableListOf<FieldOutboxRequest>()
            val outbox = FieldOutbox(delivery, { error("No read required") }) { request ->
                requests += request
                if (request.body.fieldText("hours") == "8.123") throw FieldHttpFailure(400, "invalid-request")
                reply(id.toString(), "1")
            }
            outbox.deliver()
            val rejected = requests.single()
            assertEquals("invalid-request", delivery.state(id.toString()).refusal)
            outbox.deliver()
            assertEquals(listOf(rejected), requests)
            val correction = action()
            reports.edit(id, saved.report.revision, draft.copy(hours = "8.12"), correction)
            outbox.deliver()
            assertEquals("8.12", requests.last().body.fieldText("hours"))
            assertEquals(correction.id.toString(), requests.last().body.fieldText("changeId"))
            assertNotEquals(rejected.body, requests.last().body)
            assertEquals(id.toString(), requests.last().body.fieldText("id"))
            assertTrue(delivery.pending().isEmpty())
        }
    }

    @Test
    fun oneManagerConfirmationSurvivesAcknowledgedEditAndInterruptedSubmit() = runBlocking {
        withDatabase { db ->
            val local = UUID.randomUUID()
            val manager = UUID.randomUUID().toString()
            val reports = OfflineReportStore(db)
            val draft = reports.create(local, input(), action())
            reports.submit(local, draft.report.revision, action())
            val delivery = FieldDeliveryStore(db)
            FieldOutbox(delivery, { error("No read required") }) {
                throw FieldHttpFailure(409, "manager-report-conflict",
                    buildJsonObject { put("existingId", manager) }.toString().encodeToByteArray())
            }.deliver()
            delivery.confirmManagerEdit(local.toString(), manager)
            var submit: FieldOutboxRequest? = null
            val sending = FieldOutbox(delivery, { reply(manager, "7") }) { request ->
                assertEquals("true", request.body.fieldText("confirmManagerEdit"))
                when (request.method) {
                    "PUT" -> {
                        assertEquals("7", request.version)
                        reply(manager, "8")
                    }
                    else -> {
                        assertEquals("$FIELD_REPORTS/$manager/submit", request.path)
                        assertEquals("8", request.version)
                        submit = request
                        throw IOException("Ответ подачи потерян")
                    }
                }
            }
            assertTrue(runCatching { sending.deliver() }.exceptionOrNull() is IOException)
            assertEquals(manager, delivery.state(local.toString()).confirmedManagerId)
            FieldOutbox(delivery, { error("Повтор не должен читать отчёт") }) { request ->
                assertEquals(submit, request)
                assertEquals("true", request.body.fieldText("confirmManagerEdit"))
                reply(manager, "9")
            }.deliver()
            assertTrue(delivery.pending().isEmpty())
            assertNull(delivery.state(local.toString()).confirmedManagerId)
        }
    }

    @Test
    fun queuedEditAfterSubmittingADuplicateKeepsOfficeRowsAndOwnDeletion() = runBlocking {
        withDatabase { db ->
            val local = UUID.randomUUID()
            val manager = UUID.randomUUID().toString()
            val officeRow = UUID.randomUUID().toString()
            val keep = WorkLine(UUID.randomUUID().toString(), workTypeId = UUID.randomUUID().toString(), volume = "1")
            val drop = keep.copy(id = UUID.randomUUID().toString())
            val reports = OfflineReportStore(db)
            val input = input().copy(lines = listOf(keep, drop))
            val draft = reports.create(local, input, action())
            val submitted = reports.submit(local, draft.report.revision, action())
            reports.edit(local, submitted.report.revision, input.copy(lines = listOf(keep.copy(volume = "2"))), action())
            val delivery = FieldDeliveryStore(db)
            FieldOutbox(delivery, { error("Unexpected read") }) {
                throw FieldHttpFailure(409, "manager-report-conflict",
                    buildJsonObject { put("existingId", manager) }.toString().encodeToByteArray())
            }.deliver()
            delivery.confirmManagerEdit(local.toString(), manager)
            var version = 7
            var lines = JsonArray(listOf(buildJsonObject { put("id", officeRow); put("workTypeId", keep.workTypeId) }))
            fun server() = buildJsonObject {
                put("id", manager); put("seq", version); put("version", version.toString()); put("lines", lines)
            }.toString().encodeToByteArray()
            FieldOutbox(delivery, { server() }) { request ->
                assertEquals(version.toString(), request.version)
                assertEquals("true", request.body.fieldText("confirmManagerEdit"))
                when (version) {
                    7, 9 -> {
                        assertEquals("$FIELD_REPORTS/$manager", request.path)
                        lines = request.body.getValue("lines").jsonArray
                        val ids = lines.map { it.jsonObject.fieldText("id") }.toSet()
                        assertEquals(if (version == 7) setOf(officeRow, keep.id, drop.id) else setOf(officeRow, keep.id), ids)
                        if (version == 9) assertEquals("2", lines.single { it.jsonObject.fieldText("id") == keep.id }.jsonObject.fieldText("volume"))
                    }
                    8 -> assertEquals("$FIELD_REPORTS/$manager/submit", request.path)
                    else -> error("Unexpected request")
                }
                version++
                server()
            }.deliver()
            assertEquals(10, version)
            assertTrue(delivery.pending().isEmpty())
        }
    }

    @Test
    fun refusalPreparingOneReportDoesNotStopOtherAllowedDeliveries() = runBlocking {
        withDatabase { db ->
            val blocked = UUID.randomUUID()
            val allowed = UUID.randomUUID()
            val manager = UUID.randomUUID().toString()
            val reports = OfflineReportStore(db)
            val delivery = FieldDeliveryStore(db)
            reports.create(blocked, input(), action())
            FieldOutbox(delivery, { error("No read required") }) {
                throw FieldHttpFailure(409, "manager-report-conflict",
                    buildJsonObject { put("existingId", manager) }.toString().encodeToByteArray())
            }.deliver()
            delivery.confirmManagerEdit(blocked.toString(), manager)
            reports.create(allowed, input(), action())

            FieldOutbox(delivery, { throw FieldHttpFailure(403, "device-revoked") }) { request ->
                assertEquals(allowed.toString(), request.body.fieldText("id"))
                reply(allowed.toString(), "1")
            }.deliver()
            assertEquals("device-revoked", delivery.state(blocked.toString()).refusal)
            assertEquals(blocked.toString(), delivery.pending().single().reportId)
        }
    }

    private fun input() = ReportInput(
        ReportPlacement(ZoneId.of("Europe/Moscow"), constructionId = UUID.randomUUID()),
        LocalDate.parse("2026-11-30"), hours = "8",
    )

    private fun action() = LocalAction(UUID.randomUUID(), Instant.parse("2026-11-30T04:00:00Z"))

    private fun reply(id: String, version: String) = buildJsonObject {
        put("id", id)
        put("version", version)
    }.toString().encodeToByteArray()

    private suspend fun withDatabase(test: suspend (OfflineDatabase) -> Unit) {
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        val owner = ReportOwner("delivery-regression", UUID.randomUUID())
        val db = OfflineDatabase.open(context, owner)
        try { test(db) } finally {
            db.close()
            context.deleteDatabase(owner.databaseName())
        }
    }
}
