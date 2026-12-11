package ru.bimhouse.crg.field.entry

import android.content.pm.ActivityInfo
import android.provider.Settings
import androidx.compose.ui.test.SemanticsMatcher
import androidx.compose.ui.test.assert
import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.hasContentDescription
import androidx.compose.ui.test.hasTestTag
import androidx.compose.ui.test.hasText
import androidx.compose.ui.test.junit4.createEmptyComposeRule
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import androidx.compose.ui.test.performScrollTo
import androidx.compose.ui.test.performTextInput
import androidx.compose.ui.test.performTextReplacement
import androidx.test.core.app.ActivityScenario
import androidx.test.platform.app.InstrumentationRegistry
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.put
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import java.util.UUID

class OfflineEntryUiTest {
    private val context = InstrumentationRegistry.getInstrumentation().targetContext
    private val arguments = InstrumentationRegistry.getArguments()

    @get:Rule
    val compose = createEmptyComposeRule()

    @Test
    fun offlineReturnAndUnlistedEntryWithTapCounts() {
        if (arguments.getString("afterProcessRestart") == "true") {
            afterProcessRestartReadsRoomInAirplaneMode()
            return
        }
        if (arguments.getString("requireAirplane") == "true") assertAirplane()
        context.deleteDatabase(EntryBootstrap.owner.databaseName())
        ActivityScenario.launch(EntryActivity::class.java).use { scenario ->
            awaitTag("continue-night")
            compose.onNodeWithTag("continue-night").performScrollTo().performClick()
            if (arguments.getString("requireAirplane") == "true") {
                compose.onNodeWithTag("connection-state").assert(hasText("Нет связи"))
            }
            tapTag("return-comment-toggle")
            see("Свернуть")
            tap("Изменить · Прокладка кабеля")
            compose.onNodeWithTag("line-variant").assert(hasText("Вариант вида работы · В лотке"))
            input("line-place", "5 этаж, оси 2–4")
            scenario.onActivity { it.requestedOrientation = ActivityInfo.SCREEN_ORIENTATION_LANDSCAPE }
            awaitTag("report-panel")
            compose.onNodeWithTag("line-place").assert(hasText("5 этаж, оси 2–4"))
            tapTag("line-next")
            tap("Указать бригаду")
            tap("Марина Белова")
            tapTag("line-save")
            awaitText("Подать снова")
            tapTag("submit-report")
            awaitText("Отчёт ожидает доставки.")
            seeSubmitted()
            compose.onAllNodes(hasContentDescription("На телефоне"), useUnmergedTree = true)
                .fetchSemanticsNodes().let { assertTrue(it.isNotEmpty()) }
            tap("Изменить · Прокладка кабеля")
            compose.onNodeWithTag("line-volume").performScrollTo().performTextReplacement("43")
            tapTag("line-next")
            tapTag("line-save")
            awaitText("43 м")
            tap("Новый отчёт")
            compose.onNodeWithTag("select-Стройка").performClick()
            compose.onNodeWithText("Объекта нет в списке").performClick()
            input("unlisted-name", "Подстанция на Седанке", scroll = false)
            compose.onNodeWithText("Открыть отчёт").performClick()
            awaitText("Выбрать работу")
            val counts = compareEntryTaps()
            println("MOB-06 taps: concrete=${counts.first}, arbitrary=${counts.second}")
            assertEquals(6 to 8, counts)
            input("report-hours", "2")
            tapTag("submit-report")
            awaitText("Отчёт ожидает доставки.")
        }
        verifyRoom()
    }

    @Test
    fun serverReturnHistoryRemainsInTheExistingCardAfterReopening() {
        val owner = EntryBootstrap.owner
        val id = UUID(0x2142, 3).toString()
        val comment = "Проверьте объём по второй оси."
        context.deleteDatabase(owner.databaseName())
        val profile = runBlocking { requireNotNull(EntryBootstrap.load(context)) }
        fun sync(seq: Long, status: String, withReturn: Boolean = true, closed: Boolean = false) = runBlocking {
            withHistoryDatabase(context, owner) { db ->
                val original = requireNotNull(db.dao().report(id))
                val report = buildJsonObject {
                    put("id", id)
                    put("constructionId", original.constructionId)
                    put("date", original.date)
                    put("shift", "night")
                    put("status", status)
                    put("seq", seq)
                    put("version", seq.toString())
                    put("periodClosed", closed)
                    put("lines", JsonArray(listOf(buildJsonObject {
                        put("id", UUID(0x2142, 4).toString())
                        put("workTypeId", UUID(0x2142, 32).toString())
                        put("unitId", UUID(0x2142, 41).toString())
                        put("volume", 42)
                    })))
                    put("lastReturn", if (withReturn) buildJsonObject {
                        put("comment", comment)
                        put("returnedAt", "2026-11-16T14:01:00.123456+00:00")
                    } else JsonNull)
                }
                val feed = FieldSyncStore(db)
                feed.applyReportPage(feed.openReportFeed("phone"), FieldReportPage(
                    listOf(report), emptyList(), seq, more = false, supportsReturnHistory = true,
                ))
                OfflineReportStore(db).reconcileReports(profile)
            }
        }
        fun openReport(check: () -> Unit) {
            ActivityScenario.launch(EntryActivity::class.java).use {
                tapTag("report-row-$id")
                check()
            }
        }
        try {
            sync(1, "returned")
            openReport { see("Комментарий к возврату") }
            sync(2, "submitted")
            repeat(2) {
                openReport {
                    seeSubmitted()
                    see("Был возврат 17.11")
                    tapTag("return-comment-toggle")
                    see(comment)
                    see("Свернуть")
                }
            }
            sync(3, "accepted")
            openReport {
                see("Был возврат 17.11")
                tapTag("return-comment-toggle")
                see(comment)
            }
            sync(4, "accepted", withReturn = false, closed = true)
            openReport {
                see("Работы")
                see("Период закрыт. Обычная правка недоступна.")
                compose.onNodeWithTag("return-comment-toggle").assertDoesNotExist()
                compose.onNodeWithTag("start-accepted-repair").assertDoesNotExist()
            }
            sync(5, "accepted", withReturn = false)
            openReport {
                tapTag("start-accepted-repair")
                see("После доставки изменения вернут этот отчёт в приёмку. Стройка, дата и смена не меняются.")
                tap("Добавить работу")
                compose.onNodeWithText("Своя работа").assertDoesNotExist()
                tap("К отчёту")
                tap("Выйти из правки")
                tapTag("start-accepted-repair")
                tapTag("remove-line-${UUID(0x2142, 4)}")
                compose.onNodeWithText("Удалить", substring = false).performClick()
                tapTag("save-accepted-repair")
                awaitText("Исправление сохранено на телефоне. Ожидает отправки.")
                see("Принят")
            }
        } finally {
            context.deleteDatabase(owner.databaseName())
        }
    }

    @Test
    fun submittedCardReviewsQueuedEditAndKeepsTheOfflineSubmission() {
        val owner = EntryBootstrap.owner
        val id = UUID(0x2142, 3)
        context.deleteDatabase(owner.databaseName())
        try {
            runBlocking {
                requireNotNull(EntryBootstrap.load(context))
                withHistoryDatabase(context, owner) { db ->
                    val store = OfflineReportStore(db)
                    val delivery = FieldDeliveryStore(db)
                    val initial = requireNotNull(store.report(id))
                    delivery.save(delivery.state(id.toString()).copy(version = "1"))
                    val kept = initial.lines.last().copy(materials = listOf(WorkMaterial(UUID(0x2142, 201).toString(), null)))
                    val edited = store.edit(id, initial.report.revision, initial.input().copy(lines = listOf(kept)),
                        LocalAction(UUID.randomUUID(), java.time.Instant.now()))
                    val submitted = store.submit(id, edited.report.revision,
                        LocalAction(UUID(0x2142, 200), java.time.Instant.now()))
                    val fresh = buildJsonObject {
                        put("id", id.toString()); put("constructionId", submitted.report.constructionId)
                        put("date", submitted.report.date); put("shift", submitted.report.shift.name.lowercase())
                        put("status", "returned"); put("seq", 2); put("version", "2")
                        put("lines", JsonArray(submitted.lines.map { row -> buildJsonObject {
                            put("id", row.id); put("workTypeId", row.workTypeId); put("volume", row.volume); put("unitId", row.unitId)
                            put("location", row.location)
                            put("materials", JsonArray(row.materials.map { material -> buildJsonObject {
                                put("nomenclatureId", material.nomenclatureId)
                                put("note", material.note)
                            } }))
                        } }))
                    }
                    FieldOutbox(delivery, { fresh.toString().encodeToByteArray() }) {
                        throw ru.bimhouse.crg.field.join.FieldHttpFailure(409, "version-conflict")
                    }.deliver()
                }
            }
            ActivityScenario.launch(EntryActivity::class.java).use {
                tapTag("report-row-$id")
                tap("Перечитать и сравнить")
                awaitText("Сверка исправления")
                awaitText("Подача отчёта сохранена в очереди.")
                compose.onNodeWithText("Сохранить этот состав").performClick()
                compose.waitUntil(10_000) {
                    compose.onAllNodes(hasText("Сверка исправления")).fetchSemanticsNodes().isEmpty()
                }
            }
            runBlocking {
                withHistoryDatabase(context, owner) { db ->
                    val state = FieldDeliveryStore(db).state(id.toString())
                    assertEquals("2", state.version)
                    assertEquals(null, state.refusal)
                    val queue = db.dao().pending().filter { it.reportId == id.toString() }
                    assertEquals(listOf(ReportAction.EDIT, ReportAction.SUBMIT), queue.map { it.action })
                    assertEquals(1, queue.first().snapshot().lines.size)
                    assertEquals(UUID(0x2142, 200).toString(), queue.last().actionId)
                }
            }
        } finally {
            context.deleteDatabase(owner.databaseName())
        }
    }

    @Test
    fun savedLineIsEditedInPlaceAndNewLineRequiresAnExplicitLevel() {
        val owner = EntryBootstrap.owner
        val id = UUID(0x2142, 3)
        context.deleteDatabase(owner.databaseName())
        try {
            ActivityScenario.launch(EntryActivity::class.java).use {
                awaitTag("report-list")
                tapTag("report-row-$id")
                tap("Изменить · Прокладка кабеля")
                tap("Заменить вид работы")
                tap("Все работы")
                tap("Маркировка линий")
                compose.onNodeWithTag("line-volume").assert(hasText(""))
                input("line-volume", "3")
                tapTag("line-next")
                tapTag("line-save")
                awaitText("3 шт.")

                tapTag("remove-line-${UUID(0x2142, 5)}")
                compose.onNodeWithText("Отмена").performClick()
                see("Монтаж кабельного лотка")
                tapTag("remove-line-${UUID(0x2142, 5)}")
                compose.onNodeWithText("Удалить", substring = false).performClick()
                awaitText("Выбрать работу")
                tap("Выбрать работу")
                tap("Маркировка линий")
                input("line-volume", "5")
                tapTag("line-next")
                awaitText("Заполните поля: Раздел стройки.")
                tapTag("line-section")
                compose.onNodeWithText("По стройке в целом", substring = false).performClick()
                tapTag("line-next")
                tapTag("line-save")
                awaitText("5 шт.")
            }
            runBlocking {
                OfflineReportStore.open(context, owner).use { store ->
                    val saved = requireNotNull(store.report(id))
                    assertEquals(ReportStatus.RETURNED, saved.report.status)
                    assertEquals(listOf("3", "5"), saved.lines.map { it.volume })
                    assertEquals(UUID(0x2142, 10).toString(), saved.lines.first().sectionId)
                    assertEquals(null, saved.lines.last().sectionId)
                }
            }
        } finally {
            context.deleteDatabase(owner.databaseName())
        }
    }

    private fun afterProcessRestartReadsRoomInAirplaneMode() {
        assertAirplane()
        ActivityScenario.launch(EntryActivity::class.java).use {
            awaitTag("report-list")
            tapTag("report-row-${UUID(0x2142, 3)}")
            compose.onNodeWithTag("connection-state").assert(hasText("Нет связи"))
            awaitText("Отчёт ожидает доставки.")
            seeSubmitted()
        }
        verifyRoom()
    }

    private fun compareEntryTaps(): Pair<Int, Int> {
        var taps = 0
        fun press(text: String) { tap(text); taps++ }
        fun field(tag: String, text: String) { input(tag, text); taps++ }
        fun dropdown(text: String) { compose.onNodeWithText(text).performClick(); taps++ }

        press("Выбрать работу")
        press("Все работы")
        press("Маркировка линий")
        field("line-volume", "4")
        press("Далее")
        press("Сохранить работу")
        awaitText("Выбрать работу")
        val concrete = taps

        taps = 0
        press("Выбрать работу")
        press("Своя работа")
        field("custom-work-name", "Обход кабельной трассы")
        tapTag("line-unit")
        taps++
        dropdown("шт.")
        field("line-volume", "2")
        press("Далее")
        press("Сохранить работу")
        awaitText("Выбрать работу")
        return concrete to taps
    }

    private fun verifyRoom() = runBlocking {
        OfflineReportStore.open(context, EntryBootstrap.owner).use { store ->
            val returned = requireNotNull(store.report(UUID(0x2142, 3)))
            assertEquals(ReportStatus.SUBMITTED, returned.report.status)
            assertEquals(Shift.NIGHT, returned.report.shift)
            assertEquals("8", returned.report.hours)
            assertTrue(returned.report.returnNote.orEmpty().contains("Уточните этаж"))
            val repaired = returned.lines.first()
            assertEquals(UUID(0x2142, 4).toString(), repaired.id)
            assertEquals(UUID(0x2142, 50).toString(), repaired.variantId)
            assertEquals("43", repaired.volume)
            assertEquals("5 этаж, оси 2–4", repaired.location)
            assertEquals(listOf(UUID(0x2142, 20).toString()), repaired.participants)
            val unlisted = store.reports().single { it.report.unlistedSiteName == "Подстанция на Седанке" }
            assertEquals(ReportStatus.SUBMITTED, unlisted.report.status)
            assertEquals(Shift.DAY, unlisted.report.shift)
            assertEquals("Asia/Vladivostok", unlisted.report.windowZoneId)
            assertEquals(2, unlisted.lines.size)
            assertTrue(unlisted.lines.any { it.customName == "Обход кабельной трассы" && it.volume == "2" })
            assertEquals(setOf(returned.report.id, unlisted.report.id),
                store.pendingActions().filter { it.action == ReportAction.SUBMIT }.map { it.reportId }.toSet())
        }
    }

    private fun assertAirplane() {
        assertEquals(1, Settings.Global.getInt(context.contentResolver, Settings.Global.AIRPLANE_MODE_ON, 0))
    }
    private fun input(tag: String, value: String, scroll: Boolean = true) {
        val field = compose.onNodeWithTag(tag)
        if (scroll) field.performScrollTo()
        field.performClick().performTextInput(value)
    }
    private fun tapTag(tag: String) {
        awaitTag(tag)
        compose.onNodeWithTag(tag).performScrollTo().performClick()
    }
    private fun tap(text: String) {
        awaitText(text)
        compose.onNodeWithText(text).performScrollTo().performClick()
    }
    private fun see(text: String) { compose.onNodeWithText(text).performScrollTo().assertIsDisplayed() }
    private fun seeSubmitted() { compose.onNodeWithTag("life-status").performScrollTo().assert(hasText("Подан")) }
    private fun awaitText(text: String) = awaitNodes(hasText(text))
    private fun awaitTag(tag: String) = awaitNodes(hasTestTag(tag))

    private fun awaitNodes(matcher: SemanticsMatcher) {
        compose.waitUntil(10_000) {
            try {
                compose.onAllNodes(matcher).fetchSemanticsNodes().isNotEmpty()
            } catch (error: IllegalStateException) {
                // При смене окна или клавиатуры новое дерево ещё может не присоединиться.
                if (!error.message.orEmpty().contains("No compose hierarchies")) throw error
                false
            }
        }
    }
}
