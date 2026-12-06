package ru.bimhouse.crg.field.entry

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.time.Instant
import java.time.ZoneId

class AssignmentDisplayTest {
    private val moscowZone = ZoneId.of("Europe/Moscow")
    private val at = Instant.parse("2026-12-06T17:00:00Z")
    private val east = FieldAssignmentSite("east", "Владивосток", "2026-12-07", "Asia/Vladivostok", emptyList())
    private val west = FieldAssignmentSite("west", "Москва", "2026-12-06", "Europe/Moscow", emptyList())

    @Test
    fun localDatesKeepTheirOwnZoneAndKnownDaysRemainSelectable() {
        val today = snapshot(ASSIGNMENT_TODAY, 1, east, west)
        assertEquals(listOf(east, west), assignmentDisplay(listOf(today), ASSIGNMENT_TODAY, at, moscowZone).sites)
        assertEquals(listOf(east), assignmentDisplay(listOf(today), east.date, at, moscowZone).sites)
        val next = at.plusSeconds(5 * 3600)
        val afterMidnight = assignmentDisplay(listOf(today), ASSIGNMENT_TODAY, next, moscowZone)
        assertEquals(listOf(east), afterMidnight.sites)
        assertEquals(listOf(west.copy(date = "2026-12-07")), afterMidnight.missingSites)
        assertFalse(assignmentDisplay(listOf(today), "2026-12-09", next, moscowZone).loaded)
    }

    @Test
    fun latestCompleteDateRemovesGroupsFromOverlappingTodaySnapshot() {
        val older = snapshot(ASSIGNMENT_TODAY, 1, east, west)
        val empty = snapshot(east.date, 2)
        val display = assignmentDisplay(listOf(empty, older), east.date, at, moscowZone)
        assertTrue(display.loaded)
        assertTrue(display.sites.isEmpty())
        assertEquals(listOf(west), assignmentDisplay(listOf(older, empty), ASSIGNMENT_TODAY, at, moscowZone).sites)
        val newerToday = snapshot(ASSIGNMENT_TODAY, 3, east, west)
        assertEquals(listOf(east), assignmentDisplay(listOf(empty, newerToday), east.date, at, moscowZone).sites)
    }

    private fun snapshot(scope: String, sequence: Long, vararg sites: FieldAssignmentSite) =
        CachedAssignmentSnapshot(scope, sequence, fieldSyncJson.encodeToString(FieldAssignmentSnapshot(at.toString(), sites.toList())))
}
