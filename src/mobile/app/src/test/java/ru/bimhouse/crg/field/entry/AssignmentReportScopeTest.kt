package ru.bimhouse.crg.field.entry

import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.put
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Assert.assertNull
import org.junit.Test
import java.time.ZoneId
import java.util.UUID

class AssignmentReportScopeTest {
    private val zone = ZoneId.of("Asia/Vladivostok")
    private val site = UUID.randomUUID()
    private val session = FieldSession(ReportOwner("review", UUID.randomUUID()), "БХС", "", zone,
        listOf(EntrySite(site, "Стройка", zone, listOf(EntryChoice("section", "Корпус")), emptySet(), emptyList())),
        emptyList(), emptyList())
    private val report = ReportRecord("report", site.toString(), null, zone.id, zone.id, zone.id, "2026-12-07",
        Shift.DAY, "2026-12-07T14:00:00Z", "8", null, ReportStatus.DRAFT, null, 1)
    private val linked = WorkLine("line", workTypeId = "kind", unitId = "unit", volume = "65",
        dailyAssignmentId = "assignment", assignmentScheduleWorkId = "schedule")

    @Test
    fun keepsWholeConstructionAssignmentWithoutRelaxingManualWorkValidation() {
        val site = requireNotNull(session.siteForReport(report))
        val manual = LineEditor(linked.withoutAssignment())
        assertTrue(manual.missingLevel(site))
        assertFalse(manual.missingLevel(site.copy(sections = emptyList())))
        assertFalse(manual.copy(levelChosen = true).missingLevel(site))
        assertFalse(LineEditor(linked, levelChosen = true).missingLevel(site))
        assertEquals(emptyList<String>(), session.missing(linked.withoutAssignment()))
        assertEquals(listOf("Объём"), session.missing(linked.copy(volume = null)))
    }

    @Test
    fun replacingWorkKeepsCompatibleFieldsAndRequiresNewVariantAndAmount() {
        val old = linked.copy(variantId = "old", comment = "Оси", photos = listOf(WorkPhotoDeclaration("p", null)))
        val replaced = old.withWork(EntryWork("new", "Светильник", "pcs", listOf(EntryChoice("new-option", "Накладной"))))
        assertEquals(old.id, replaced.id)
        assertEquals(old.photos, replaced.photos)
        assertEquals(old.comment, replaced.comment)
        assertEquals("pcs", replaced.unitId)
        assertNull(replaced.volume)
        assertNull(replaced.variantId)
        assertFalse(old.sameAssignmentDetails(replaced))
    }

    @Test
    fun legacyResponsesKeepLinksOnlyWhenReportConstructionAndDateMatch() {
        val previous = LocalReport(report, listOf(linked))
        assertEquals(linked.assignmentIdentity(), readLegacy(previous).assignmentIdentity())
        assertNull(readLegacy(previous, date = "2026-12-08").assignmentIdentity())
        assertNull(readLegacy(previous, construction = UUID.randomUUID().toString()).assignmentIdentity())
    }

    private fun readLegacy(previous: LocalReport, date: String = report.date, construction: String = site.toString()): WorkLine =
        requireNotNull(buildJsonObject {
            put("id", report.id)
            put("constructionId", construction)
            put("date", date)
            put("shift", "day")
            put("status", "draft")
            put("lines", JsonArray(listOf(buildJsonObject {
                put("id", linked.id)
                put("workTypeId", linked.workTypeId)
                put("unitId", linked.unitId)
                put("volume", linked.volume)
            })))
        }.toLocalReport(session, previous, emptyMap())).lines.single()
}
