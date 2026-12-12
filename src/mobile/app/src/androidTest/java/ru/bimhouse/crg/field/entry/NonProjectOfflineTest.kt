package ru.bimhouse.crg.field.entry

import android.database.sqlite.SQLiteConstraintException
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.put
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith
import java.time.Instant
import java.time.LocalDate
import java.time.ZoneId
import java.util.UUID

@RunWith(AndroidJUnit4::class)
class NonProjectOfflineTest {
    private val context = InstrumentationRegistry.getInstrumentation().targetContext
    private val owner = ReportOwner("nonproject-test", UUID.randomUUID())
    private val day = LocalDate.parse("2026-12-13")
    private val zone = ZoneId.of("Asia/Vladivostok")
    private val time = Instant.parse("2026-12-13T04:30:00Z")

    @After
    fun cleanUp() {
        context.deleteDatabase(owner.databaseName())
    }

    @Test
    fun restoresTheSameDraftAndSeparateShiftAfterReopen() = runBlocking {
        val id = UUID.randomUUID()
        val night = UUID.randomUUID()
        val action = LocalAction(UUID.randomUUID(), time)
        val project = ReportPlacement(zone, constructionId = UUID.randomUUID(), siteZone = zone)
        val placement = ReportPlacement(zone, nonProject = true)
        val line = WorkLine(UUID.randomUUID().toString(), customName = "Подготовить стеллажи")
        val input = ReportInput(placement, day, hours = "2", lines = listOf(line))

        OfflineReportStore.open(context, owner).use { store ->
            store.create(UUID.randomUUID(), ReportInput(project, day), LocalAction(UUID.randomUUID(), time))
            store.create(id, input, action)
            store.create(night, input.copy(shift = Shift.NIGHT), LocalAction(UUID.randomUUID(), time))
            val repeat = runCatching { store.create(UUID.randomUUID(), input, LocalAction(UUID.randomUUID(), time)) }
            assertTrue(repeat.exceptionOrNull() is SQLiteConstraintException)
        }

        OfflineReportStore.open(context, owner).use { store ->
            val saved = requireNotNull(store.nonProjectReport(day.toString(), Shift.DAY))
            assertEquals(id.toString(), saved.report.id)
            assertEquals(night.toString(), store.nonProjectReport(day.toString(), Shift.NIGHT)?.report?.id)
            assertNull(saved.report.constructionId)
            assertEquals(listOf(line), saved.lines)
            assertEquals("2", saved.report.hours)
            assertEquals(action.id.toString(), store.pendingActions().single { it.reportId == id.toString() }.actionId)
        }
    }

    @Test
    fun keepsPreparedRouteAndOperationWhenSupportTemporarilyDisappears() = runBlocking {
        val id = UUID.randomUUID()
        val action = LocalAction(UUID.randomUUID(), time)
        val line = WorkLine(UUID.randomUUID().toString(), customName = "Склад",
            dailyAssignmentId = UUID.randomUUID().toString(), assignmentProof = "cached-proof")
        val input = ReportInput(ReportPlacement(zone, nonProject = true), day, hours = "2", lines = listOf(line))
        OfflineReportStore.open(context, owner).use { store -> store.create(id, input, action) }
        val db = OfflineDatabase.open(context, owner)
        try {
            val delivery = FieldDeliveryStore(db)
            val sent = mutableListOf<FieldOutboxRequest>()
            val get: suspend (String) -> ByteArray = { error("Не нужен обычный отчёт: $it") }
            val send: suspend (FieldOutboxRequest) -> ByteArray = { request ->
                sent += request
                buildJsonObject {
                    put("id", id.toString()); put("version", "1"); put("seq", 1); put("isNonProject", true)
                }.toString().encodeToByteArray()
            }
            FieldOutbox(delivery, get, nonProjectReports = false, send = send).deliver()
            val rejected = delivery.state(id.toString())
            assertEquals("nonproject-unavailable", rejected.refusal)
            assertTrue(sent.isEmpty())
            val queued = requireNotNull(rejected.request())
            assertEquals("$FIELD_NON_PROJECT_REPORTS/$id", queued.path)
            assertEquals("0", queued.version)
            assertEquals(action.id.toString(), queued.body.fieldText("changeId"))
            assertTrue(queued.body.toString().contains("cached-proof"))
            FieldOutbox(delivery, get, nonProjectReports = true, send = send).deliver()
            assertEquals(queued, sent.single())
            assertFalse(delivery.pending().any { it.reportId == id.toString() })
        } finally {
            db.close()
        }
    }
}
