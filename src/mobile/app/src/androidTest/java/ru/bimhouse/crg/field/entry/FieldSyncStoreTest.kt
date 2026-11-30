package ru.bimhouse.crg.field.entry

import androidx.test.platform.app.InstrumentationRegistry
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.put
import java.io.IOException
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.util.UUID

class FieldSyncStoreTest {
    private val context = InstrumentationRegistry.getInstrumentation().targetContext

    @Test
    fun unfinishedReplacementSurvivesReopeningAndPublishesAllPagesTogether() = runBlocking {
        val owner = ReportOwner("sync-store-test", UUID.randomUUID())
        val scope = "sites/2026-11-30"
        try {
            withDatabase(owner) { db ->
                val store = FieldSyncStore(db)
                store.applyReferencePage(scope, null, referencePage("old", "a", replace = true))
                store.applyReferencePage(scope, "a", referencePage("new-1", "b", replace = true, more = true))
                assertEquals(listOf(row("old")), store.reference(scope)?.items)
            }
            withDatabase(owner) { db ->
                val store = FieldSyncStore(db)
                assertEquals("b", store.referenceCursor(scope))
                assertFalse(store.applyReferencePage(scope, "a", referencePage("new-1", "b", replace = true, more = true)))
                store.applyReferencePage(scope, "b", referencePage("new-2", "c"))
                assertEquals(listOf(row("new-1"), row("new-2")), store.reference(scope)?.items)
                assertNull(store.referenceCursor("sites/2026-12-01"))
                assertNull(store.reportFeed())
            }
        } finally {
            context.deleteDatabase(owner.databaseName())
        }
    }

    @Test
    fun invalidPageRollsBackAndFeedDeletionPreservesLocalDraft() = runBlocking {
        val owner = ReportOwner("sync-store-test", UUID.randomUUID())
        val id = UUID.randomUUID()
        try {
            withDatabase(owner) { db ->
                val reports = OfflineReportStore(db)
                reports.create(id, ReportInput(
                    ReportPlacement(java.time.ZoneId.of("Asia/Vladivostok"), unlistedSiteName = "Объект"),
                    java.time.LocalDate.parse("2026-11-30"),
                ), LocalAction(UUID.randomUUID(), java.time.Instant.parse("2026-11-30T04:00:00Z")))
                val store = FieldSyncStore(db)
                val previous = row(id.toString())
                val initial = store.openReportFeed("device")
                store.applyReportPage(initial, FieldReportPage(listOf(previous), emptyList(), 5, true))
                val checkpoint = requireNotNull(store.reportFeed())
                val malformed = buildJsonObject { put("status", "draft") }
                val failure = runCatching {
                    store.applyReportPage(checkpoint, FieldReportPage(listOf(row("new"), malformed), emptyList(), 6, false))
                }
                assertNotNull(failure.exceptionOrNull())
                assertEquals(5L, store.reportFeed()?.cursor)
                assertNull(store.fieldReport("new"))
                val page = FieldReportPage(listOf(row("new")), listOf(FieldReportDeletion(id.toString())), 6, false)
                store.applyReportPage(checkpoint, page)
                assertFalse(store.applyReportPage(checkpoint, page))
                assertEquals(6L, store.reportFeed()?.cursor)
                assertEquals(row("new"), store.fieldReport("new"))
                assertNull(store.fieldReport(id.toString()))
                assertNotNull(reports.report(id))
                assertEquals(1, reports.pendingActions().size)
            }
        } finally {
            context.deleteDatabase(owner.databaseName())
        }
    }

    @Test
    fun replacementRewindsOnlyReportCursorAndRejectsPreviousDevicePage() = runBlocking {
        val owner = ReportOwner("sync-replacement-test", UUID.randomUUID())
        try {
            withDatabase(owner) { db ->
                val store = FieldSyncStore(db)
                store.applyReferencePage("sites", null, referencePage("site", "reference", replace = true))
                val initial = store.openReportFeed("old")
                val replacement = store.openReportFeed("new")
                assertEquals(0L, replacement.cursor)
                assertFalse(store.applyReportPage(initial, FieldReportPage(listOf(row("old")), emptyList(), 5, false)))
                assertTrue(store.applyReportPage(replacement, FieldReportPage(listOf(row("recovered")), emptyList(), 4, false)))
            }
            withDatabase(owner) { db ->
                val store = FieldSyncStore(db)
                assertEquals(4L, store.openReportFeed("new").cursor)
                assertEquals("reference", store.referenceCursor("sites"))
                assertEquals(row("recovered"), store.fieldReport("recovered"))
                assertNull(store.fieldReport("old"))
            }
        } finally {
            context.deleteDatabase(owner.databaseName())
        }
    }

    @Test
    fun lostServerResponseRetriesTheFrozenRequestAfterReopening() = runBlocking {
        val owner = ReportOwner("outbox-replay-test", UUID.randomUUID())
        val id = UUID.randomUUID()
        val input = ReportInput(
            ReportPlacement(java.time.ZoneId.of("Asia/Vladivostok"), unlistedSiteName = "Объект"),
            java.time.LocalDate.parse("2026-11-30"),
        )
        val instant = java.time.Instant.parse("2026-11-30T04:00:00Z")
        val recorded = mutableSetOf<String>()
        lateinit var firstAttempt: FieldOutboxRequest
        try {
            withDatabase(owner) { db ->
                OfflineReportStore(db).create(id, input, LocalAction(UUID.randomUUID(), instant))
                val outbox = FieldOutbox(FieldDeliveryStore(db), { error("GET is not expected") }) { request ->
                    firstAttempt = request
                    recorded += requireNotNull(request.body.fieldText("id"))
                    throw IOException("Ответ оборвался после записи")
                }
                assertNotNull(runCatching { outbox.deliver() }.exceptionOrNull())
            }
            withDatabase(owner) { db ->
                val delivery = FieldDeliveryStore(db)
                val outbox = FieldOutbox(delivery, { error("GET is not expected") }) { request ->
                    assertEquals(firstAttempt, request)
                    recorded += requireNotNull(request.body.fieldText("id"))
                    buildJsonObject { put("id", id.toString()); put("version", "31") }.toString().encodeToByteArray()
                }
                outbox.deliver()
                assertEquals(setOf(id.toString()), recorded)
                assertEquals("31", delivery.state(id.toString()).version)
                assertEquals(0, delivery.pending().size)
                assertNotNull(OfflineReportStore(db).report(id))
            }
        } finally {
            context.deleteDatabase(owner.databaseName())
        }
    }

    private fun row(id: String) = buildJsonObject { put("id", id) }

    private suspend fun withDatabase(owner: ReportOwner, block: suspend (OfflineDatabase) -> Unit) {
        val db = OfflineDatabase.open(context, owner)
        try {
            block(db)
        } finally {
            db.close()
        }
    }

    private fun referencePage(id: String, cursor: String, replace: Boolean = false, more: Boolean = false) =
        FieldReferencePage(listOf(row(id)), state = "ok", replace = replace, more = more, cursor = cursor)
}
