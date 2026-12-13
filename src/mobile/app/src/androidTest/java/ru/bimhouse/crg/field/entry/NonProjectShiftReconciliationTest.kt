package ru.bimhouse.crg.field.entry

import androidx.test.platform.app.InstrumentationRegistry
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.put
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.time.Instant
import java.time.LocalDate
import java.time.ZoneId
import java.util.UUID

class NonProjectShiftReconciliationTest {
    private val context = InstrumentationRegistry.getInstrumentation().targetContext
    private val owner = ReportOwner("work65-shift-feed", UUID.randomUUID())
    private val db = OfflineDatabase.open(context, owner)
    private val store = OfflineReportStore(db)
    private val cache = ReportFeedCache(db.syncDao())
    private val zone = ZoneId.of("Asia/Vladivostok")
    private val profile = FieldSession(owner, "Work", "", zone, emptyList(), emptyList(), emptyList())
    private val day = LocalDate.parse("2026-12-13")
    private val dayId = UUID.randomUUID()
    private val nightId = UUID.randomUUID()

    @After
    fun closeStore() {
        store.close()
        context.deleteDatabase(owner.databaseName())
    }

    private fun report(id: UUID, shift: Shift, seq: Int, hours: Int) = buildJsonObject {
        put("id", id.toString())
        put("date", day.toString())
        put("shift", shift.name.lowercase())
        put("isNonProject", true)
        put("status", "draft")
        put("seq", seq)
        put("version", seq.toString())
        put("hours", hours)
        put("windowEndsAt", SubmissionWindow.endsAt(zone, day, shift).toString())
        put("lines", JsonArray(listOf(buildJsonObject {
            put("id", id.toString())
            put("description", "Склад")
        })))
    }

    private suspend fun initialReports() {
        cache.save(report(dayId, Shift.DAY, 1, 2))
        cache.save(report(nightId, Shift.NIGHT, 2, 5))
        store.reconcileReports(profile)
    }

    private suspend fun receiveSwap() {
        // Лента возвращает последние снимки, промежуточный свободный ключ не приходит.
        cache.save(report(nightId, Shift.DAY, 4, 6))
        cache.save(report(dayId, Shift.NIGHT, 5, 3))
        store.reconcileReports(profile)
    }

    @Test
    fun appliesBothServerKeysAndKeepsReportIdsWithoutDuplicates() = runBlocking {
        initialReports()
        receiveSwap()
        assertShift(Shift.NIGHT, dayId, "3", "5")
        assertShift(Shift.DAY, nightId, "6", "4")
        assertEquals(2, store.reports().size)
        assertTrue(store.pendingActions().isEmpty())
        val result = store.reports()
        store.reconcileReports(profile)
        assertEquals(result, store.reports())
    }

    @Test
    fun keepsKeysWhileOneReportHasUnfinishedInputThenAppliesSwap() = runBlocking {
        initialReports()
        val draft = NonProjectDraft(day.toString(), Shift.DAY, "4", emptyList())
        store.persistNonProjectDraft(draft)
        receiveSwap()
        assertShift(Shift.DAY, dayId, "2", "1")
        assertShift(Shift.NIGHT, nightId, "5", "2")
        assertEquals(listOf(draft), store.nonProjectDrafts())
        store.discardNonProjectDraft(draft.key, profile)
        assertShift(Shift.NIGHT, dayId, "3", "5")
        assertShift(Shift.DAY, nightId, "6", "4")
    }

    @Test
    fun doesNotReleaseKeyUsedByQueuedReport() = runBlocking {
        initialReports()
        val draft = requireNotNull(store.report(dayId))
        val action = LocalAction(UUID.randomUUID(), Instant.parse("2026-12-13T04:30:00Z"))
        store.edit(dayId, draft.report.revision, draft.input().copy(hours = "4"), action)
        val pending = store.pendingActions()
        receiveSwap()
        assertShift(Shift.DAY, dayId, "4", "1")
        assertShift(Shift.NIGHT, nightId, "5", "2")
        assertEquals(pending, store.pendingActions())
    }

    private suspend fun assertShift(shift: Shift, id: UUID, hours: String, version: String) {
        val saved = requireNotNull(store.nonProjectReport(day.toString(), shift))
        assertEquals(id.toString(), saved.report.id)
        assertEquals(shift, saved.report.shift)
        assertEquals(hours, saved.report.hours)
        assertEquals(id.toString(), saved.lines.single().id)
        assertEquals(SubmissionWindow.endsAt(zone, day, shift).toString(), saved.report.windowEndsAt)
        assertEquals(version, FieldDeliveryStore(db).state(saved.report.id).version)
    }
}
