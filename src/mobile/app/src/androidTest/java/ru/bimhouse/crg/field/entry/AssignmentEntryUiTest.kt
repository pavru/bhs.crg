package ru.bimhouse.crg.field.entry

import androidx.compose.ui.test.hasTestTag
import androidx.compose.ui.test.hasText
import androidx.compose.ui.test.junit4.createEmptyComposeRule
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import androidx.compose.ui.test.performScrollTo
import androidx.compose.ui.test.performTextInput
import androidx.test.core.app.ActivityScenario
import androidx.test.platform.app.InstrumentationRegistry
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.put
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Rule
import org.junit.Test
import ru.bimhouse.crg.field.join.FieldBinding
import ru.bimhouse.crg.field.join.FieldBindingStore
import ru.bimhouse.crg.field.join.FieldCredentials
import ru.bimhouse.crg.field.join.Transport
import java.time.Instant
import java.time.ZoneId
import java.util.UUID

class AssignmentEntryUiTest {
    private val context = InstrumentationRegistry.getInstrumentation().targetContext

    @get:Rule
    val compose = createEmptyComposeRule()

    @Test
    fun assignmentTabOpensTheSameLineAndHidesTheSnapshotAfterRevocation() = exercise(extra = false)

    @Test
    fun extraAssignmentEditsInsideItsCardAndOpensTheWholeReport() = exercise(extra = true)

    @Test
    fun extraAssignmentOffersTheNightShiftWithOnlyADayReport() = exercise(extra = true, onlyDayReport = true)

    private fun exercise(extra: Boolean, onlyDayReport: Boolean = false) {
        val now = Instant.now()
        val zone = ZoneId.of("Asia/Vladivostok")
        val date = now.atZone(zone).toLocalDate()
        val selectedShift = if (onlyDayReport) Shift.NIGHT else Shift.DAY
        val id = UUID.randomUUID()
        val device = UUID.randomUUID().toString()
        val credentials = FieldCredentials(device, UUID.randomUUID().toString(), "fixture", "fixture",
            now.plusSeconds(1800).toString(), UUID.randomUUID().toString())
        val binding = FieldBinding("https://127.0.0.1:1", Transport.SYSTEM, null, "Фикстура MOB-41", credentials, zone.id)
        val owner = requireNotNull(binding.reportOwner)
        val bindings = FieldBindingStore(context)
        val previous = bindings.load()
        val row = FieldAssignmentWork(dailyAssignmentId = UUID.randomUUID().toString(), workTypeId = UUID.randomUUID().toString(),
            unitId = UUID.randomUUID().toString(), name = "Прокладка кабеля из задания", unitName = "м",
            plannedVolume = JsonPrimitive(80), state = "assigned", canTransfer = true, assignmentProof = "fixture-proof",
            isExtra = extra)
        val site = FieldAssignmentSite(id.toString(), "Тестовая стройка MOB-41", date.toString(), zone.id, listOf(row),
            restricted = extra)
        // Сохраняем соединение, пока открыта Activity, для межэкземплярных уведомлений Room.
        val db = OfflineDatabase.open(context, owner)
        fun write(block: suspend () -> Unit) = runBlocking { block() }
        try {
            bindings.save(binding)
            write {
                val store = OfflineReportStore(db)
                for (shift in if (onlyDayReport) listOf(Shift.DAY) else Shift.entries) {
                    store.create(UUID.randomUUID(), ReportInput(ReportPlacement(zone, id, zone), date, shift),
                        LocalAction(UUID.randomUUID(), now), extraScope = extra, assignmentSiteName = site.name.takeIf { extra })
                }
                val refs = FieldSyncStore(db)
                if (!extra) refs.applyReferencePage(ReferenceScope("sites", date).key, null, FieldReferencePage(listOf(buildJsonObject {
                    put("id", id.toString())
                    put("name", site.name)
                    put("timeZoneId", zone.id)
                }), "ready", replace = true, more = false, cursor = "sites-fixture"))
                if (!extra) refs.applyReferencePage(ReferenceScope("sections", date).key, null, FieldReferencePage(listOf(buildJsonObject {
                    put("id", UUID.randomUUID().toString())
                    put("constructionId", id.toString())
                    put("name", "Корпус")
                }), "ready", replace = true, more = false, cursor = "sections-fixture"))
                db.assignmentDao().saveState(FieldAssignmentSyncState(scope = ASSIGNMENT_TODAY, capable = true, sequence = 1))
                db.assignmentDao().saveSnapshot(CachedAssignmentSnapshot(ASSIGNMENT_TODAY, 1,
                    fieldSyncJson.encodeToString(FieldAssignmentSnapshot(now.toString(), listOf(site)))))
            }
            ActivityScenario.launch(EntryActivity::class.java).use {
                see("Задания")
                compose.onNodeWithText("Задания").performClick()
                see("Дневной объём 80 м")
                compose.onNodeWithText("В отчёт").performScrollTo().performClick()
                see("Выберите смену")
                val shiftLabel = if (selectedShift == Shift.NIGHT) "Ночная смена" else "Дневная смена"
                compose.onNodeWithText(shiftLabel).performClick()
                compose.waitUntil(10_000) { compose.onAllNodes(hasTestTag("line-volume")).fetchSemanticsNodes().isNotEmpty() }
                see("По стройке в целом")
                if (extra) {
                    see("Весь отчёт")
                    compose.onNodeWithTag("report-hours").performScrollTo().performTextInput("8")
                }
                compose.onNodeWithTag("line-volume").performScrollTo().performTextInput("65")
                compose.onNodeWithTag("line-next").performScrollTo().performClick()
                compose.onNodeWithTag("line-save").performScrollTo().performClick()
                see("65")
                write {
                    val reports = OfflineReportStore(db).reports()
                    val saved = reports.single { it.report.shift == selectedShift }.lines.single()
                    assertEquals(row.dailyAssignmentId, saved.dailyAssignmentId)
                    assertNull(saved.sectionId)
                    if (onlyDayReport) assertEquals(emptyList<WorkLine>(), reports.single { it.report.shift == Shift.DAY }.lines)
                }
                if (extra) {
                    compose.onNodeWithText("Весь отчёт").performScrollTo().performClick()
                    see("К выданным заданиям")
                    compose.onNodeWithText("К выданным заданиям").performScrollTo().performClick()
                } else compose.onNodeWithText("Мои задания").performScrollTo().performClick()
                see("Открыть строку")
                write {
                    db.assignmentDao().saveSnapshot(CachedAssignmentSnapshot(ASSIGNMENT_TODAY, 2,
                        fieldSyncJson.encodeToString(FieldAssignmentSnapshot(now.toString(), emptyList()))))
                }
                see("Заданий на эту дату нет")
                write {
                    val state = requireNotNull(db.assignmentDao().state())
                    db.assignmentDao().saveState(state.copy(blockedDeviceId = device))
                }
                see("Доступ к заданиям закрыт.")
            }
        } finally {
            FieldExchangeSchedule(context).stop(owner)
            db.close()
            if (previous == null) bindings.disconnect() else bindings.save(previous)
            context.deleteDatabase(owner.databaseName())
        }
    }

    private fun see(text: String) {
        compose.waitUntil(10_000) { compose.onAllNodes(hasText(text, substring = true)).fetchSemanticsNodes().isNotEmpty() }
    }
}
