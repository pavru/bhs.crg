package ru.bimhouse.crg.field.entry

import android.content.Context
import androidx.room.withTransaction
import androidx.test.platform.app.InstrumentationRegistry
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.put
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.time.Instant
import java.time.LocalDate
import java.time.ZoneId
import java.util.UUID

class FieldReturnHistoryTest {
    private val context = InstrumentationRegistry.getInstrumentation().targetContext
    private val owner = ReportOwner("return-history-test", UUID.randomUUID())
    private val zone = ZoneId.of("Asia/Vladivostok")
    private val profile = FieldSession(owner, "Поле", "Монтажник", ZoneId.of("UTC"),
        emptyList(), emptyList(), emptyList())
    private val target = UUID.randomUUID()

    @After
    fun cleanUp() { context.deleteDatabase(owner.databaseName()) }

    @Test
    fun freshReleaseReplaysHistoryAfterCompletedAndInterruptedTraversal() = runBlocking {
        withHistoryDatabase(context, owner) { db ->
            val store = FieldSyncStore(db)
            apply(store, page(12, body(12, "submitted", history("Первый возврат"))))
            assertTrue(requireNotNull(store.reportFeed()).historyComplete)
            OfflineReportStore(db).reconcileReports(profile)
            assertEquals("Первый возврат", db.dao().report(target.toString())?.returnNote)

            val local = UUID.randomUUID()
            OfflineReportStore(db).create(local, ReportInput(ReportPlacement(zone, unlistedSiteName = "Локальный"),
                LocalDate.parse("2026-11-16")), LocalAction(UUID.randomUUID(), Instant.parse("2026-11-16T13:00:00Z")))
            apply(store, page(22, body(22, "submitted"), supports = false))
            assertFalse(requireNotNull(store.reportFeed()).historyComplete)
            apply(store, page(22)) // Новая поддержка на пустой инкрементальной странице.
            apply(store, page(9, more = true))
            assertEquals(22L, store.reportFeed()?.cursor)
        }
        withHistoryDatabase(context, owner) { db ->
            val store = FieldSyncStore(db)
            assertEquals(9L, store.reportFeed()?.historyCursor)
            apply(store, page(23, supports = false)) // Нельзя продвинуть обычный курсор ответом обхода.
            assertNull(store.reportFeed()?.historyCursor)
            assertEquals(22L, store.reportFeed()?.cursor)
            apply(store, page(22))
            assertEquals(0L, store.reportFeed()?.requestCursor)
            apply(store, page(22, body(22, "submitted", history("Второй возврат"))))
            val completed = requireNotNull(store.reportFeed())
            assertTrue(completed.historyComplete)
            apply(store, page(22))
            assertEquals(completed, store.reportFeed())
            val reports = OfflineReportStore(db)
            reports.reconcileReports(profile)
            assertEquals(1, reports.pendingActions().size)
            val saved = requireNotNull(reports.report(target)).report
            assertEquals("Второй возврат", saved.returnNote)
            assertEquals("2026-11-16T14:01:00.123456Z", saved.returnedAt)
            assertEquals(zone.id, saved.windowZoneId)
        }
    }

    @Test
    fun staleWriteAndDeletionCannotEraseAnAuthoritativePair() = runBlocking {
        withHistoryDatabase(context, owner) { db ->
            val store = FieldSyncStore(db)
            val newest = body(5, "accepted", history("Последний возврат"))
            apply(store, page(5, newest))
            val delivery = FieldDeliveryStore(db)
            delivery.acknowledge(delivery.state(target.toString()),
                FieldOutboxRequest(1, "PUT", "/reports/$target", JsonObject(emptyMap()), "3"),
                body(4, "returned", history("Предыдущий возврат")))
            assertEquals("5", delivery.state(target.toString()).version)
            db.withTransaction {
                val cache = ReportFeedCache(db.syncDao())
                cache.save(body(5, "accepted")) // Старый ответ v1 той же версии.
                cache.delete(FieldReportDeletion(target.toString(), 4))
            }
            assertEquals(newest, store.fieldReport(target.toString()))

            val other = UUID.randomUUID()
            apply(store, page(6, body(6, "submitted", JsonNull, other)))
            OfflineReportStore(db).reconcileReports(profile)
            assertNull(db.dao().report(other.toString())?.returnNote)
            assertEquals("Последний возврат", db.dao().report(target.toString())?.returnNote)
            db.withTransaction {
                val cache = ReportFeedCache(db.syncDao())
                cache.delete(FieldReportDeletion(target.toString(), 7))
                cache.save(newest)
            }
            assertNull(store.fieldReport(target.toString()))
        }
    }

    @Test
    fun bindingKeepsTheReturnOnTheResolvedTargetOnly() = runBlocking {
        withHistoryDatabase(context, owner) { db ->
            val reports = OfflineReportStore(db)
            val source = UUID.randomUUID()
            val created = reports.create(source, ReportInput(ReportPlacement(zone, unlistedSiteName = "Объект"),
                LocalDate.parse("2026-11-16")), LocalAction(UUID.randomUUID(), Instant.parse("2026-11-16T13:00:00Z")))
            db.dao().acknowledge(created.report.id, Long.MAX_VALUE)
            val alias = binding(source, seq = 5, targetVersion = "4")
            val store = FieldSyncStore(db)
            apply(store, page(6, alias, body(6, "submitted", history("Комментарий целевого отчёта"))))
            reports.reconcileReports(profile)
            assertEquals(source.toString(), reports.reports().single().report.id)
            assertEquals("Комментарий целевого отчёта", reports.report(source)?.report?.returnNote)
            assertNull(reports.report(target))
            assertFalse(requireNotNull(store.fieldReport(source.toString())).containsKey("lastReturn"))
            assertEquals(target.toString(), db.deliveryDao().state(source.toString())?.remoteId)
        }
    }

    @Test
    fun queuedBoundEditUsesCurrentTargetVersionFromHistoryPageBeforeTargetBodyArrives() = runBlocking {
        val source = UUID.randomUUID()
        val now = Instant.parse("2026-11-16T13:00:00Z")
        val input = ReportInput(ReportPlacement(zone, unlistedSiteName = "Объект"), LocalDate.parse("2026-11-16"))
        withHistoryDatabase(context, owner) { db ->
            val reports = OfflineReportStore(db)
            val created = reports.create(source, input, LocalAction(UUID.randomUUID(), now))
            db.dao().acknowledge(source.toString(), Long.MAX_VALUE)
            reports.edit(source, created.report.revision, input.copy(hours = "9"), LocalAction(UUID.randomUUID(), now))

            val store = FieldSyncStore(db)
            apply(store, page(12, body(12, "returned"), supports = false))
            apply(store, page(12)) // Сервер поддерживает историю, лента начинает обход с нуля.
            apply(store, page(11, binding(source, seq = 11, targetVersion = "13"), more = true))
            assertEquals("12", store.fieldReport(target.toString())?.fieldText("version"))
            // Обмен прервался до страницы с телом цели версии 13.
        }
        withHistoryDatabase(context, owner) { db ->
            val delivery = FieldDeliveryStore(db)
            FieldOutbox(delivery, { error("Запрос чтения не ожидается") }) { request ->
                assertEquals("$FIELD_REPORTS/$target", request.path)
                assertEquals(source.toString(), request.body.fieldText("boundSourceId"))
                assertEquals("13", request.version)
                body(14, "returned").toString().encodeToByteArray()
            }.deliver()
            assertTrue(delivery.pending().isEmpty())
        }
    }

    private fun binding(source: UUID, seq: Long, targetVersion: String) = buildJsonObject {
        put("id", source.toString())
        put("seq", seq)
        put("status", "bound")
        put("binding", buildJsonObject {
            put("sourceId", source.toString())
            put("reportId", target.toString())
            put("constructionId", target.toString())
            put("version", targetVersion)
        })
    }

    private suspend fun apply(store: FieldSyncStore, page: FieldReportPage) {
        assertTrue(store.applyReportPage(store.openReportFeed("same-device"), page))
    }

    private fun page(cursor: Long, vararg reports: JsonObject, supports: Boolean = true, more: Boolean = false) =
        FieldReportPage(reports.toList(), emptyList(), cursor, more, supports)

    private fun history(comment: String) = buildJsonObject {
        put("comment", comment)
        put("returnedAt", "2026-11-17T00:01:00.123456+10:00")
    }

    private fun body(seq: Long, status: String, history: JsonElement? = null, id: UUID = target) =
        buildJsonObject {
            put("id", id.toString())
            put("constructionId", id.toString())
            put("date", "2026-11-16")
            put("shift", "day")
            put("timeZoneId", zone.id)
            put("status", status)
            put("seq", seq)
            put("version", seq.toString())
            history?.let { put("lastReturn", it) }
        }
}

internal suspend fun withHistoryDatabase(context: Context, owner: ReportOwner, block: suspend (OfflineDatabase) -> Unit) {
    val db = OfflineDatabase.open(context, owner)
    try {
        block(db)
    } finally {
        db.close()
    }
}
