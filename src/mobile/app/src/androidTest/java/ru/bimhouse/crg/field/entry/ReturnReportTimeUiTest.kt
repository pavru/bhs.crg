package ru.bimhouse.crg.field.entry

import androidx.compose.ui.semantics.SemanticsActions
import androidx.compose.ui.text.AnnotatedString
import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.hasTestTag
import androidx.compose.ui.test.hasText
import androidx.compose.ui.test.junit4.createEmptyComposeRule
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import androidx.compose.ui.test.performScrollTo
import androidx.compose.ui.test.performSemanticsAction
import androidx.room.withTransaction
import androidx.test.core.app.ActivityScenario
import androidx.test.platform.app.InstrumentationRegistry
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.json.addJsonObject
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.put
import kotlinx.serialization.json.putJsonArray
import org.junit.Assert.assertEquals
import org.junit.Rule
import org.junit.Test
import java.util.UUID

class ReturnReportTimeUiTest {
    private val context = InstrumentationRegistry.getInstrumentation().targetContext
    private val reportId = UUID(0x2238, 1)
    private val lineId = UUID(0x2238, 2).toString()
    private val photoIds = listOf(UUID(0x2238, 3).toString(), UUID(0x2238, 4).toString())
    private val comment = "Уточните часы смены."
    private val serverTime = "2026-12-05T00:40:35.172697+00:00"

    @get:Rule
    val compose = createEmptyComposeRule()

    @Test
    fun serverReturnTimeSurvivesLocalResubmissionAndReopening() {
        val phase = InstrumentationRegistry.getArguments().getString("mob12Phase")
        try {
            if (phase != "resume") {
                seedReturnedReport()
                openReport {
                    compose.onNodeWithText("Комментарий к возврату").assertIsDisplayed()
                    compose.onNodeWithTag("report-hours").performScrollTo()
                        .performSemanticsAction(SemanticsActions.SetText) { it(AnnotatedString("9")) }
                    compose.waitUntil(10_000) {
                        runBlocking {
                            OfflineReportStore.open(context, EntryBootstrap.owner).use { store ->
                                store.report(reportId)?.report?.hours == "9"
                            }
                        }
                    }
                    compose.onNodeWithTag("submit-report").performScrollTo().performClick()
                    verifyComment("Был возврат 05.12")
                }
            }
            openReport {
                verifyComment("Был возврат 05.12")
                compose.onNodeWithText("Отчёт ожидает доставки.").performScrollTo().assertIsDisplayed()
                compose.onNodeWithText("9 ч за смену").performScrollTo().assertIsDisplayed()
            }
            verifySavedReport()
        } finally {
            if (phase != "stage") removeFixture()
        }
    }

    @Test
    fun historyShowsTheReportDateOrKeepsTheCommentWhenDateIsUnreadable() {
        val examples = listOf(
            Triple("2026-12-05T00:40:35.172697Z", "Asia/Vladivostok", "Был возврат 05.12"),
            Triple("2026-12-05T00:40:35+00:00", "Asia/Vladivostok", "Был возврат 05.12"),
            Triple("2026-12-05T10:40:35.172697+10:00", "Pacific/Honolulu", "Был возврат 04.12"),
            Triple(null, "Asia/Vladivostok", "Был возврат"),
            Triple("", "Asia/Vladivostok", "Был возврат"),
            Triple("повреждённая дата", "Asia/Vladivostok", "Был возврат"),
        )
        try {
            seedReturnedReport()
            for ((timestamp, zone, title) in examples) {
                runBlocking {
                    withFixtureDatabase { db ->
                        val dao = db.dao()
                        val stored = requireNotNull(dao.report(reportId.toString()))
                        dao.update(stored.copy(status = ReportStatus.SUBMITTED, returnedAt = timestamp, windowZoneId = zone))
                    }
                }
                openReport { verifyComment(title) }
            }
        } finally {
            removeFixture()
        }
    }

    private fun openReport(check: () -> Unit) {
        ActivityScenario.launch(EntryActivity::class.java).use {
            val row = "report-row-$reportId"
            compose.waitUntil(10_000) { compose.onAllNodes(hasTestTag(row)).fetchSemanticsNodes().isNotEmpty() }
            compose.onNodeWithTag(row).performScrollTo().performClick()
            check()
        }
    }

    private fun verifyComment(title: String) {
        compose.waitUntil(10_000) { compose.onAllNodes(hasText(title)).fetchSemanticsNodes().isNotEmpty() }
        compose.onNodeWithText(title).performScrollTo().assertIsDisplayed()
        compose.onNodeWithTag("return-comment-toggle").performScrollTo().performClick()
        compose.onNodeWithText("Свернуть").assertIsDisplayed()
        compose.onNodeWithText(comment).assertIsDisplayed()
    }

    private fun seedReturnedReport() = runBlocking {
        removeFixture()
        val profile = requireNotNull(EntryBootstrap.load(context))
        val work = profile.works.first { !it.requiresPlace && !it.requiresMaterial }
        val site = profile.sites.single()
        val body = buildJsonObject {
            put("id", reportId.toString())
            put("status", "returned")
            put("date", "2026-11-30")
            put("shift", "night")
            put("constructionId", site.id.toString())
            put("hours", "8")
            put("updatedAt", serverTime)
            put("returnComment", comment)
            putJsonArray("lines") {
                addJsonObject {
                    put("id", lineId)
                    put("workTypeId", work.id)
                    put("unitId", work.unitId)
                    put("sectionId", site.sections.first().id)
                    put("volume", "2")
                    putJsonArray("photos") {
                        photoIds.forEach { id ->
                            addJsonObject {
                                put("id", id)
                                put("originalName", "$id.jpg")
                                put("state", "stored")
                            }
                        }
                    }
                }
            }
        }
        val local = requireNotNull(body.toLocalReport(profile, previous = null, sourceLineIds = emptyMap()))
        withFixtureDatabase { db ->
            db.withTransaction {
                db.dao().insert(local.report)
                db.dao().insertLines(listOf(ReportLineRecord(local.report.id, 0, local.lines.single())))
            }
        }
    }

    private fun verifySavedReport() = runBlocking {
        OfflineReportStore.open(context, EntryBootstrap.owner).use { store ->
            val local = requireNotNull(store.report(reportId))
            assertEquals(ReportStatus.SUBMITTED, local.report.status)
            assertEquals("9", local.report.hours)
            assertEquals(comment, local.report.returnNote)
            assertEquals(serverTime, local.report.returnedAt)
            assertEquals(lineId, local.lines.single().id)
            assertEquals(photoIds, local.lines.single().photos.map { it.id })
            val submit = store.pendingActions().single { it.reportId == local.report.id && it.action == ReportAction.SUBMIT }
            assertEquals(local, submit.snapshot())
        }
    }

    private fun removeFixture() = runBlocking {
        withFixtureDatabase { db ->
            db.withTransaction {
                val id = reportId.toString()
                db.dao().acknowledge(id, Long.MAX_VALUE)
                db.dao().deleteAcknowledged(id)
                db.dao().deleteReport(id)
            }
        }
    }

    private suspend fun withFixtureDatabase(block: suspend (OfflineDatabase) -> Unit) {
        val db = OfflineDatabase.open(context, EntryBootstrap.owner)
        try {
            block(db)
        } finally {
            db.close()
        }
    }
}
