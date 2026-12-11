package ru.bimhouse.crg.field.entry

import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.put
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import org.junit.After
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import ru.bimhouse.crg.field.join.FieldHttpFailure
import java.io.IOException
import java.time.Instant
import java.time.ZoneId
import java.util.UUID

@RunWith(AndroidJUnit4::class)
class AcceptedRepairStoreTest {
    private val context = InstrumentationRegistry.getInstrumentation().targetContext
    private val owner = ReportOwner("work66-tests", UUID.randomUUID())
    private val reportId = UUID.randomUUID()
    private val site = UUID.randomUUID()
    private val kind = UUID.randomUUID().toString()
    private val unit = UUID.randomUUID().toString()
    private val removed = UUID.randomUUID().toString()
    private val kept = UUID.randomUUID().toString()
    private val addedByOffice = UUID.randomUUID().toString()
    private val photo = UUID.randomUUID().toString()
    private val profile = FieldSession(owner, "Field", "Монтажник", ZoneId.of("UTC"), emptyList(), emptyList(), emptyList())

    @After
    fun cleanup() { context.deleteDatabase(owner.databaseName()) }

    @Test
    fun queuedRepairSurvivesReopenAndKeepsPreparedRequestAfterLostResponse() = runBlocking {
        seed()
        val action = LocalAction(UUID.randomUUID(), Instant.parse("2026-12-09T08:03:00Z"))
        var prepared: FieldOutboxRequest? = null
        open { store, db ->
            val start = requireNotNull(store.report(reportId))
            store.repairAccepted(start.copy(lines = start.lines.filterNot { it.id == removed }), action)
            assertFalse(db.photoDao().hasPending())
            val delivery = FieldDeliveryStore(db)
            val lost = runCatching { FieldOutbox(delivery, { error("Unexpected read") }) {
                prepared = it
                throw IOException("Ответ потерян")
            }.deliver() }.exceptionOrNull()
            assertTrue(lost is IOException)
            assertEquals(action.id.toString(), prepared?.body?.fieldText("changeId"))
            assertEquals(action.deviceTime.toString(), prepared?.body?.fieldText("deviceTime"))
        }
        open { store, db ->
            val pending = store.pendingActions().single().snapshot()
            assertEquals(setOf(removed, kept), pending.repairBase!!.map { it.id }.toSet())
            assertEquals(ReportStatus.ACCEPTED, store.report(reportId)?.report?.status)
            FieldOutbox(FieldDeliveryStore(db), { error("Unexpected read") }) {
                assertEquals(prepared, it)
                assertFalse(it.body["lines"]!!.jsonArray.map { row -> row.jsonObject }.any { row -> row.fieldText("id") == removed })
                reply(2, "submitted", listOf(kept)).toString().encodeToByteArray()
            }.deliver()
            store.reconcileReports(profile)
            assertEquals(ReportStatus.SUBMITTED, store.report(reportId)?.report?.status)
            assertTrue(store.pendingActions().isEmpty())
        }
    }

    @Test
    fun staleRepairRequiresChoiceAndNeverRestoresDeletedLine() = runBlocking {
        seed()
        open { store, db ->
            val start = requireNotNull(store.report(reportId))
            store.repairAccepted(start.copy(lines = start.lines.filterNot { it.id == removed }), action())
            val fresh = reply(2, "accepted", listOf(removed, kept, addedByOffice)).toString().encodeToByteArray()
            val outbox = FieldOutbox(FieldDeliveryStore(db), { fresh }) { throw FieldHttpFailure(409, "version-conflict") }
            outbox.deliver()
            val comparison = requireNotNull(store.repairReview(reportId.toString(), profile))
            assertEquals(listOf(kept, addedByOffice), comparison.merged.map { it.id })
            assertEquals(listOf(kept), store.report(reportId)?.lines?.map { it.id })
            val retry = action()
            store.confirmRepairReview(comparison, profile, retry)
            FieldOutbox(FieldDeliveryStore(db), { error("Unexpected read") }) {
                assertEquals("2", it.version)
                assertEquals(retry.id.toString(), it.body.fieldText("changeId"))
                assertEquals(listOf(kept, addedByOffice), it.body["lines"]!!.jsonArray.map { row -> row.jsonObject }.map { row -> row.fieldText("id") })
                reply(3, "submitted", listOf(kept, addedByOffice)).toString().encodeToByteArray()
            }.deliver()
            store.reconcileReports(profile)
            assertEquals(ReportStatus.SUBMITTED, store.report(reportId)?.report?.status)
        }
    }

    @Test
    fun periodClosedRefusalKeepsInputAndDoesNotRetry() = runBlocking {
        seed()
        open { store, db ->
            val initial = requireNotNull(store.report(reportId))
            store.repairAccepted(initial.copy(lines = initial.lines.filterNot { it.id == removed }), action())
            val delivery = FieldDeliveryStore(db)
            FieldOutbox(delivery, { error("Unexpected read") }) { throw FieldHttpFailure(409, "period-closed") }.deliver()
            FieldOutbox(delivery, { error("Unexpected read") }) { error("Closed repair was retried") }.deliver()
            assertEquals("period-closed", delivery.state(reportId.toString()).refusal)
            assertEquals(listOf(kept), store.pendingActions().single().snapshot().lines.map { it.id })
            assertEquals(ReportStatus.ACCEPTED, store.report(reportId)?.report?.status)
        }
    }

    private suspend fun seed() = open { store, db ->
        FieldDeliveryStore(db).refreshRepairSource(reply(1, "accepted", listOf(removed, kept)))
        store.reconcileReports(profile)
        db.photoDao().add(QueuedPhoto(photo, reportId.toString(), removed))
    }

    private fun reply(version: Int, status: String, ids: List<String>) = buildJsonObject {
        put("id", reportId.toString()); put("constructionId", site.toString())
        put("date", "2026-12-09"); put("shift", "day"); put("hours", 8)
        put("status", status); put("seq", version); put("version", version.toString())
        put("lines", JsonArray(ids.map { id -> buildJsonObject {
            put("id", id); put("workTypeId", kind); put("unitId", unit); put("volume", 10)
            if (id == removed) put("photos", JsonArray(listOf(buildJsonObject { put("id", photo); put("state", "pending") })))
        } }))
    }

    private fun action() = LocalAction(UUID.randomUUID(), Instant.parse("2026-12-09T09:00:00Z"))

    private suspend fun open(block: suspend (OfflineReportStore, OfflineDatabase) -> Unit) {
        val db = OfflineDatabase.open(context, owner)
        OfflineReportStore(db).use { block(it, db) }
    }
}
