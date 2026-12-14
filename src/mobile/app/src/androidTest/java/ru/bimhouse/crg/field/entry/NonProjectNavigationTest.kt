package ru.bimhouse.crg.field.entry

import android.content.pm.ActivityInfo
import androidx.compose.ui.test.assert
import androidx.compose.ui.test.hasClickAction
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
import kotlinx.coroutines.delay
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.put
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import java.time.LocalDate
import java.time.ZoneId
import java.util.UUID

class NonProjectNavigationTest {
    private val context = InstrumentationRegistry.getInstrumentation().targetContext
    private val owner = EntryBootstrap.owner
    private val zone = ZoneId.of("Asia/Vladivostok")
    private val day = LocalDate.now(zone).minusDays(3)

    @get:Rule val compose = createEmptyComposeRule()

    @After
    fun cleanUp() {
        context.deleteDatabase(owner.databaseName())
    }

    private fun awaitTag(tag: String) {
        compose.waitUntil(15_000) { compose.onAllNodes(hasTestTag(tag)).fetchSemanticsNodes().isNotEmpty() }
    }

    private fun awaitRequestedDate() = runBlocking {
        withHistoryDatabase(context, owner) { db ->
            withTimeout(5_000) {
                while (db.syncDao().referenceState("nonproject-requested-date")?.cursor != day.toString()) delay(50)
            }
        }
    }

    @Test
    fun opensReturnedNightFromListAndNeverUsesSitePanelInLandscape() {
        context.deleteDatabase(owner.databaseName())
        // Занимаем id демонстрационной смены, чтобы при запуске был ровно один отчёт.
        val id = UUID(0x2142, 3).toString()
        val comment = "Проверьте время в мастерской"
        runBlocking {
            withHistoryDatabase(context, owner) { db ->
                val row = ReportRecord(id, null, null, zone.id, null, zone.id, day.toString(), Shift.NIGHT,
                    SubmissionWindow.endsAt(zone, day, Shift.NIGHT).toString(), "2", null, ReportStatus.RETURNED,
                    null, 1, returnNote = comment, nonProjectKey = nonProjectKey(day.toString(), Shift.NIGHT))
                db.dao().insert(row)
                db.dao().insertLines(listOf(ReportLineRecord(id, 0,
                    WorkLine(UUID.randomUUID().toString(), customName = "Подготовка инструмента"))))
                NonProjectSync(db).request(day.minusDays(1).toString())
            }
        }
        ActivityScenario.launch(EntryActivity::class.java).use { scenario ->
            scenario.onActivity { it.requestedOrientation = ActivityInfo.SCREEN_ORIENTATION_LANDSCAPE }
            awaitTag("report-panel")
            val tag = "report-row-$id"
            awaitTag(tag)
            compose.onNodeWithText("На доработке").assertExists()
            compose.onNodeWithText("Объекта нет в списке").assertDoesNotExist()
            compose.onNodeWithText("Откройте отчёт").assertExists()
            compose.onNodeWithTag(tag).assert(hasText("Вне проекта") and hasText("Возвращён"))
                .performScrollTo().performClick()
            compose.onNodeWithText(comment).assertExists()
            compose.onNode(hasText("Подготовка инструмента") and hasText("Описание работы")).assertExists()
            awaitRequestedDate()
            compose.onNodeWithText("Отчёты").performClick()
            awaitTag("report-panel")
            compose.onNodeWithText("Объекта нет в списке").assertDoesNotExist()
            compose.onNodeWithText("Откройте отчёт").assertExists()
        }
    }

    @Test
    fun acceptedReportExposesUnfinishedHoursOnlyAfterExplicitRepair() {
        context.deleteDatabase(owner.databaseName())
        val id = UUID(0x2142, 3).toString()
        val key = nonProjectKey(day.toString(), Shift.DAY)
        runBlocking {
            withHistoryDatabase(context, owner) { db ->
                val row = ReportRecord(id, null, null, zone.id, null, zone.id, day.toString(), Shift.DAY,
                    SubmissionWindow.endsAt(zone, day, Shift.DAY).toString(), "2", null, ReportStatus.ACCEPTED,
                    null, 1, nonProjectKey = key)
                db.dao().insert(row)
                val line = WorkLine(UUID.randomUUID().toString(), customName = "Склад")
                db.dao().insertLines(listOf(ReportLineRecord(id, 0, line)))
                NonProjectSync(db).changeDraft(key, NonProjectDraft(day.toString(), Shift.DAY, "3", listOf(line)))
            }
        }
        ActivityScenario.launch(EntryActivity::class.java).use {
            awaitTag("report-row-$id")
            compose.onNodeWithTag("report-row-$id").performScrollTo().performClick()
            compose.onNodeWithText("Часы за смену · 2").assertExists()
            compose.onNodeWithText("Сохранить").assertDoesNotExist()
            compose.onNodeWithText("Исправить отчёт").performScrollTo().performClick()
            compose.onNodeWithText("Сохранение изменений вернёт отчёт в приёмку.").assertExists()
            compose.onNode(hasText("Часы за смену") and hasText("3")).assertExists()
        }
    }

    @Test
    fun changingAnUnsentLineAndReturningToItsWorkRestoresTheIssuedUnitAndLink() =
        restoresOriginalWorkAfterDirectoryChange(saved = false)

    @Test
    fun changingASavedLineAndReturningToItsWorkPreservesTheHistoricalUnit() =
        restoresOriginalWorkAfterDirectoryChange(saved = true)

    @Test
    fun coalescedOfflineEditsSendTheHistoricalUnitAndKeepTheLink() =
        restoresOriginalWorkAfterDirectoryChange(saved = true, separateSaves = true)

    @Test
    fun coalescedOfflineCreationSendsTheIssuedUnitAndProof() =
        restoresOriginalWorkAfterDirectoryChange(saved = false, separateSaves = true)

    private fun restoresOriginalWorkAfterDirectoryChange(saved: Boolean, separateSaves: Boolean = false) {
        context.deleteDatabase(owner.databaseName())
        val key = nonProjectKey(day.toString(), Shift.DAY)
        val savedId = UUID(0x2142, 3).toString()
        val assignment = NonProjectAssignment(UUID.randomUUID().toString(), "Выданная маркировка",
            workTypeId = UUID(0x2142, 32).toString(), unitId = UUID(0x2142, 40).toString(),
            canTransfer = true, assignmentProof = "issued")
        val issuedLine = WorkLine(UUID.randomUUID().toString(), workTypeId = assignment.workTypeId,
            unitId = assignment.unitId, volume = "12", dailyAssignmentId = assignment.id,
            assignmentProof = assignment.assignmentProof, assignmentName = assignment.name)
        runBlocking {
            withHistoryDatabase(context, owner) { db ->
                val date = day.toString()
                if (saved) {
                    val report = ReportRecord(savedId, null, null, zone.id, null, zone.id, date, Shift.DAY,
                        SubmissionWindow.endsAt(zone, day, Shift.DAY).toString(), "2", null, ReportStatus.DRAFT,
                        null, 1, nonProjectKey = key)
                    db.dao().insert(report)
                    db.dao().insertLines(listOf(ReportLineRecord(report.id, 0, issuedLine)))
                    db.deliveryDao().save(FieldDeliveryState(report.id, version = "1"))
                } else {
                    NonProjectSync(db).changeDraft(key, NonProjectDraft(date, Shift.DAY, "2", listOf(issuedLine)))
                }
                db.syncDao().saveReferenceState(ReferenceSyncState("nonproject-assignments", date, true, "device",
                    fieldSyncJson.encodeToString(NonProjectAssignmentSnapshot(date, listOf(assignment)))))
            }
        }
        ActivityScenario.launch(EntryActivity::class.java).use {
            if (saved) {
                val tag = "report-row-$savedId"
                awaitTag(tag)
                compose.onNodeWithTag(tag).performScrollTo().performClick()
            } else {
                awaitTag("report-list")
                compose.onNodeWithText("Внепроектные отчёты").performScrollTo().performClick()
            }
            val oldVolume = hasText("Объём (необязательно) · м") and hasText("12")
            compose.onNode(oldVolume).assertExists()
            compose.onNodeWithText("Справочник").performScrollTo().performClick()
            // В демонстрационном справочнике этот же вид уже измеряется в штуках.
            compose.onNode(hasText("Маркировка линий") and hasClickAction()).performScrollTo().performClick()
            compose.onNode(oldVolume).assertExists()
            val detached = "После сохранения изменённая работа будет записана без связи с заданием."
            compose.onNodeWithText(detached).assertDoesNotExist()
            if (separateSaves && !saved) saveReport()
            compose.onNodeWithText("Справочник").performScrollTo().performClick()
            compose.onNode(hasText("Проверка изоляции") and hasClickAction()).performScrollTo().performClick()
            compose.onNodeWithText("Объём (необязательно) · линия").assertExists()
            compose.onNode(hasText("Объём (необязательно) · линия") and hasText("12")).assertDoesNotExist()
            compose.onNodeWithText(detached).assertExists()
            if (separateSaves) {
                saveReport()
                compose.onNodeWithText(detached).assertDoesNotExist()
                compose.onNodeWithText("Отчёты").performClick()
                val reportId = runBlocking {
                    OfflineReportStore.open(context, owner).use { store ->
                        requireNotNull(store.nonProjectReport(day.toString(), Shift.DAY)).report.id
                    }
                }
                val tag = "report-row-$reportId"
                awaitTag(tag)
                compose.onNodeWithTag(tag).performScrollTo().performClick()
                compose.onNodeWithText("Объём (необязательно) · линия").assertExists()
            }
            compose.onNodeWithText("Справочник").performScrollTo().performClick()
            compose.onNode(hasText("Маркировка линий") and hasClickAction()).performScrollTo().performClick()
            compose.onNodeWithText("Объём (необязательно) · м").assertExists()
            compose.onNodeWithText(detached).assertDoesNotExist()
            saveReport()
        }
        runBlocking {
            withHistoryDatabase(context, owner) { db ->
                val report = db.dao().reports().single { it.nonProjectKey == key }
                val line = db.dao().lines(report.id).single().value
                assertEquals(issuedLine.copy(volume = null), line)
                if (separateSaves) {
                    val delivery = FieldDeliveryStore(db)
                    val outstanding = delivery.pending().filter { it.reportId == report.id }
                    val changes = if (saved) listOf(ReportAction.EDIT, ReportAction.EDIT)
                        else listOf(ReportAction.CREATE, ReportAction.EDIT, ReportAction.EDIT)
                    assertEquals(changes, outstanding.map { it.action })
                    val intermediate = outstanding[outstanding.lastIndex - 1].snapshot().lines.single()
                    assertEquals(null, intermediate.dailyAssignmentId)
                    if (saved) {
                        val first = outstanding.first()
                        val state = delivery.state(report.id)
                        val prepared = requireNotNull(nonProjectRequest(state, first, first, first.snapshot()))
                        val inFlight = state.copy(inFlightJson = fieldSyncJson.encodeToString(prepared))
                        val inFlightBase = nonProjectEditBase(outstanding, inFlight)
                        val rejectedBase = nonProjectEditBase(outstanding, inFlight.copy(refusal = "invalid-request"))
                        assertEquals(intermediate, inFlightBase.line(line.id, listOf(line)))
                        assertEquals(issuedLine, rejectedBase.line(line.id, listOf(line)))
                    }
                    val sent = mutableListOf<FieldOutboxRequest>()
                    FieldOutbox(delivery, get = { error(it) }, nonProjectReports = true, send = { request ->
                        sent += request
                        buildJsonObject {
                            put("id", report.id)
                            put("version", "2")
                            put("seq", 2)
                            put("isNonProject", true)
                        }.toString().encodeToByteArray()
                    }).deliver()
                    val request = sent.single()
                    assertEquals("$FIELD_NON_PROJECT_REPORTS/${report.id}", request.path)
                    assertEquals("PUT", request.method)
                    assertEquals(if (saved) "1" else "0", request.version)
                    val deliveredLine = request.body.getValue("lines").jsonArray.single().jsonObject
                    assertEquals(issuedLine.id, deliveredLine.fieldText("id"))
                    assertEquals(issuedLine.unitId, deliveredLine.fieldText("unitId"))
                    assertEquals(issuedLine.dailyAssignmentId, deliveredLine.fieldText("dailyAssignmentId"))
                    assertEquals(issuedLine.assignmentProof, deliveredLine.fieldText("assignmentProof"))
                    assertTrue(delivery.pending().none { it.reportId == report.id })
                }
            }
        }
    }

    @Test
    fun keepsVolumeUntilTheInstallerChoosesTheCorrectUnitAfterDeliveryChangesTheBase() =
        deliveryChangesTheBase(linked = false)

    @Test
    fun detachesAnUnconfirmedCancelledAssignmentWithoutLosingVolume() =
        deliveryChangesTheBase(linked = true)

    private fun deliveryChangesTheBase(linked: Boolean) {
        context.deleteDatabase(owner.databaseName())
        val id = UUID(0x2142, 3).toString()
        val key = nonProjectKey(day.toString(), Shift.DAY)
        val oldUnit = UUID(0x2142, 40).toString()
        val newUnit = UUID(0x2142, 41).toString()
        val original = WorkLine(UUID.randomUUID().toString(), workTypeId = UUID(0x2142, 32).toString(),
            unitId = if (linked) newUnit else oldUnit, dailyAssignmentId = UUID.randomUUID().toString().takeIf { linked })
        val originalVolume = if (linked) "Объём (необязательно) · шт." else "Объём (необязательно) · м"
        runBlocking {
            withHistoryDatabase(context, owner) { db ->
                db.dao().insert(ReportRecord(id, null, null, zone.id, null, zone.id, day.toString(), Shift.DAY,
                    SubmissionWindow.endsAt(zone, day, Shift.DAY).toString(), "2", null, ReportStatus.DRAFT,
                    null, 1, nonProjectKey = key))
                db.dao().insertLines(listOf(ReportLineRecord(id, 0, original)))
                db.deliveryDao().save(FieldDeliveryState(id, version = "1"))
                val taskId = original.dailyAssignmentId
                if (taskId != null) {
                    val task = NonProjectAssignment(taskId, "Маркировка линий", original.workTypeId, original.unitId, canTransfer = false)
                    db.syncDao().saveReferenceState(ReferenceSyncState("nonproject-assignments", day.toString(), true,
                        "device", fieldSyncJson.encodeToString(NonProjectAssignmentSnapshot(day.toString(), listOf(task)))))
                }
            }
        }
        fun pick(work: String) {
            compose.onNodeWithText("Справочник").performScrollTo().performClick()
            compose.onNode(hasText(work) and hasClickAction()).performScrollTo().performClick()
        }
        fun openReport() {
            awaitTag("report-row-$id")
            compose.onNodeWithTag("report-row-$id").performScrollTo().performClick()
        }
        ActivityScenario.launch(EntryActivity::class.java).use {
            openReport()
            pick("Проверка изоляции")
            saveReport()
            pick("Маркировка линий")
            compose.onNodeWithText(originalVolume).performScrollTo().performTextInput("12")
            runBlocking {
                withHistoryDatabase(context, owner) { db ->
                    val delivery = FieldDeliveryStore(db)
                    FieldOutbox(delivery, get = { error(it) }, nonProjectReports = true, send = { request ->
                        assertEquals(UUID(0x2142, 33).toString(),
                            request.body.getValue("lines").jsonArray.single().jsonObject.fieldText("workTypeId"))
                        buildJsonObject {
                            put("id", id)
                            put("version", "2")
                            put("seq", 2)
                            put("isNonProject", true)
                        }.toString().encodeToByteArray()
                    }).deliver()
                }
            }
            compose.onNodeWithText("Сохранить").performScrollTo().performClick()
            compose.waitUntil(5_000) {
                val error = if (linked) "Уберите связь, чтобы сохранить работу и объём" else "Выберите актуальную единицу"
                compose.onAllNodes(hasText(error, substring = true)).fetchSemanticsNodes().isNotEmpty()
            }
            compose.onNode(hasText(originalVolume) and hasText("12")).assertExists()
            compose.onNodeWithText("Отчёты").performClick()
            openReport()
            if (linked) {
                val detach = "Убрать связь с заданием"
                compose.waitUntil(5_000) { compose.onAllNodes(hasText(detach)).fetchSemanticsNodes().isNotEmpty() }
                compose.onNodeWithText(detach).performScrollTo().performClick()
                compose.onNode(hasText(originalVolume) and hasText("12")).assertExists()
            } else {
                pick("Маркировка линий")
                compose.onNodeWithText("Объём (необязательно) · шт.").assertExists()
                compose.onNode(hasText("Объём (необязательно) · шт.") and hasText("12")).assertDoesNotExist()
            }
            saveReport()
        }
        runBlocking {
            withHistoryDatabase(context, owner) { db ->
                assertEquals("2", db.deliveryDao().state(id)?.version)
                val expected = original.withoutAssignment().copy(unitId = newUnit, volume = "12".takeIf { linked })
                assertEquals(expected, db.dao().pending().single().snapshot().lines.single())
            }
        }
    }

    private fun saveReport() {
        compose.onNodeWithText("Сохранить").performScrollTo().performClick()
        compose.waitUntil(5_000) {
            compose.onAllNodes(hasText("На телефоне · в очереди доставки")).fetchSemanticsNodes().isNotEmpty() &&
                compose.onAllNodes(hasText("Отменить ввод")).fetchSemanticsNodes().isEmpty()
        }
    }

    @Test
    fun requestsDateOfRestoredDraftInsteadOfLastCalendarSelection() {
        context.deleteDatabase(owner.databaseName())
        runBlocking {
            withHistoryDatabase(context, owner) { db ->
                val sync = NonProjectSync(db)
                val draft = NonProjectDraft(day.toString(), Shift.NIGHT, "2", listOf(
                    WorkLine(UUID.randomUUID().toString(), customName = "Ремонт инструмента")))
                sync.changeDraft(draft.key, draft)
                val other = day.minusDays(1).toString()
                sync.request(other)
                db.syncDao().saveReferenceState(ReferenceSyncState("nonproject-assignments", other, true, "device",
                    fieldSyncJson.encodeToString(NonProjectAssignmentSnapshot(other, emptyList()))))
            }
        }
        ActivityScenario.launch(EntryActivity::class.java).use {
            awaitTag("report-list")
            compose.onNodeWithText("Внепроектные отчёты").performScrollTo().performClick()
            compose.onNodeWithText("Начало смены · ${shortDate(day.toString())}").assertExists()
            awaitRequestedDate()
        }
    }
}
