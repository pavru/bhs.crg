package ru.bimhouse.crg.field.entry

import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.put
import org.junit.Assert.*
import org.junit.Test

class FieldNoticeStateTest {
    @Test
    fun returnIsIdentifiedByJournalEventAndMustStillBeActive() {
        val baseline = FieldNoticeState().report(report(3, "returned")).copy(reportBaseline = true)
        assertNull(baseline.returns.getValue("report").notice)
        val returned = baseline.report(report(7, "returned"))
        val notice = returned.returns.getValue("report")
        assertTrue(notice.pending)
        assertNotNull(notice.notice)
        assertEquals(notice, returned.report(report(7, "returned")).returns.getValue("report"))
        val submitted = returned.report(report(7, "submitted"))
        assertNull(submitted.returns.getValue("report").notice)
        assertNull(submitted.report(report(7, "returned")).returns.getValue("report").notice)
        assertNotEquals(notice.notice, submitted.report(report(11, "returned")).returns.getValue("report").notice)
    }

    @Test
    fun assignmentBatchUsesWorkIdentityAndSiteLocalDate() {
        val original = work("schedule")
        val reserved = work("reserved").copy(canTransfer = false)
        val north = site("north", "Europe/Moscow", "2026-12-07", original, reserved)
        val east = site("east", "Asia/Vladivostok", "2026-12-07", original)
        val first = FieldNoticeState().assignments(
            FieldAssignmentSnapshot("2026-12-07T13:50:00Z", listOf(north, east)))
        assertNull(first.assignmentNotice)

        val edited = original.copy(dailyAssignmentId = "materialized", assignmentProof = "renewed")
        val sameDay = first.assignments(FieldAssignmentSnapshot("2026-12-07T13:52:00Z",
            listOf(north.copy(items = listOf(edited, reserved.copy(canTransfer = true))), east)))
        assertNull(sameDay.assignmentNotice)

        val empty = sameDay.assignments(FieldAssignmentSnapshot("2026-12-07T13:55:00Z", emptyList()))
        val next = empty.assignments(FieldAssignmentSnapshot("2026-12-07T14:10:00Z",
            listOf(north, east.copy(date = "2026-12-08", items = listOf(original, work("another"))))))
        assertTrue(next.assignmentPending)
        assertEquals(setOf("2026-12-08"), next.activeAssignments.map { it.date }.toSet())
        assertEquals(2, next.activeAssignments.size)
        val refreshed = next.assignments(FieldAssignmentSnapshot("2026-12-07T14:12:00Z",
            listOf(east.copy(date = "2026-12-08", items = listOf(original)))))
        assertEquals(next.assignmentNotice, refreshed.assignmentNotice)
        assertEquals(1, refreshed.activeAssignments.size)
        assertNull(refreshed.assignments(FieldAssignmentSnapshot("2026-12-07T14:14:00Z", emptyList())).assignmentNotice)
    }

    @Test
    fun changingSiteZoneOnTheSameDateKeepsHistoryAndRefreshesTheActiveExpiry() {
        val now = "2026-12-07T10:00:00Z"
        val firstSite = site("site", "Europe/Moscow", "2026-12-07", work("one"))
        val baseline = FieldNoticeState().assignments(FieldAssignmentSnapshot(now, listOf(firstSite)))
        val original = baseline.assignments(
            FieldAssignmentSnapshot(now, listOf(firstSite.copy(items = firstSite.items + work("two")))))
        val shown = original.copy(assignmentPending = false)
        val newZone = firstSite.copy(timeZoneId = "Asia/Yekaterinburg", items = firstSite.items + work("two"))

        val refreshed = shown.assignments(FieldAssignmentSnapshot(now, listOf(newZone)))
        assertEquals(shown.assignmentNotice, refreshed.assignmentNotice)
        assertFalse(refreshed.assignmentPending)
        assertEquals(2, refreshed.seenAssignments.size)
        assertEquals(newZone.timeZoneId, refreshed.activeAssignments.single().zone)
        assertEquals(java.time.Instant.parse("2026-12-07T19:00:00Z"), refreshed.activeAssignments.single().expiresAt())
        val baselineInNewZone = baseline.assignments(FieldAssignmentSnapshot(now, listOf(newZone.copy(items = firstSite.items))))
        assertNull(baselineInNewZone.assignmentNotice)
    }

    @Test
    fun releaseIsUniqueAcrossPauseRollbackAndReappearance() {
        val first = FieldNoticeState().update(18)
        assertTrue(first.updatePending)
        val token = first.updateNotice?.token
        val shown = first.copy(updatePending = false, shownVersions = setOf(18))
        val required = shown.update(18, required = true)
        assertEquals(token, required.updateNotice?.token)
        assertTrue(required.updateNotice?.requiredUpdate == true)
        assertFalse(required.updatePending)
        assertNull(required.update(null).update(18).updateNotice)
        assertTrue(required.update(19).updatePending)
    }

    private fun report(event: Long, status: String) = buildJsonObject {
        put("id", "report")
        put("status", status)
        put("lastReturn", buildJsonObject { put("eventSeq", event) })
    }

    private fun work(id: String) = FieldAssignmentWork(
        scheduleWorkId = id, workTypeId = "work", unitId = "m", name = "Кабель",
        state = "assigned", canTransfer = true, assignmentProof = "signature",
    )

    private fun site(id: String, zone: String, day: String, vararg work: FieldAssignmentWork) =
        FieldAssignmentSite(id, id, day, zone, work.toList())
}
