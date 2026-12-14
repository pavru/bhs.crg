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
import androidx.test.core.app.ActivityScenario
import androidx.test.platform.app.InstrumentationRegistry
import kotlinx.coroutines.delay
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.After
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

    private fun restoresOriginalWorkAfterDirectoryChange(saved: Boolean) {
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
            compose.onNodeWithText("Справочник").performScrollTo().performClick()
            compose.onNode(hasText("Проверка изоляции") and hasClickAction()).performScrollTo().performClick()
            compose.onNodeWithText("Объём (необязательно) · линия").assertExists()
            compose.onNode(hasText("Объём (необязательно) · линия") and hasText("12")).assertDoesNotExist()
            compose.onNodeWithText(detached).assertExists()
            compose.onNodeWithText("Справочник").performScrollTo().performClick()
            compose.onNode(hasText("Маркировка линий") and hasClickAction()).performScrollTo().performClick()
            compose.onNodeWithText("Объём (необязательно) · м").assertExists()
            compose.onNodeWithText(detached).assertDoesNotExist()
            compose.onNodeWithText("Сохранить").performScrollTo().performClick()
            compose.waitUntil(5_000) {
                compose.onAllNodes(hasText("На телефоне · в очереди доставки")).fetchSemanticsNodes().isNotEmpty()
            }
        }
        runBlocking {
            withHistoryDatabase(context, owner) { db ->
                val report = db.dao().reports().single { it.nonProjectKey == key }
                val line = db.dao().lines(report.id).single().value
                org.junit.Assert.assertEquals(issuedLine.copy(volume = null), line)
            }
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
