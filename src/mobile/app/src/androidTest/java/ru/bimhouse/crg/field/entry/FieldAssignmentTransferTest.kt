package ru.bimhouse.crg.field.entry

import androidx.test.platform.app.InstrumentationRegistry
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.async
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.put
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import ru.bimhouse.crg.field.join.FieldHttpFailure
import java.io.IOException
import java.time.Instant
import java.time.LocalDate
import java.time.ZoneId
import java.util.UUID

class FieldAssignmentTransferTest {
    private val context = InstrumentationRegistry.getInstrumentation().targetContext
    private val owner = ReportOwner("MOB-41-test", UUID.randomUUID())
    private val zone = ZoneId.of("Asia/Vladivostok")
    private val work = FieldAssignmentWork(
        scheduleWorkId = UUID.randomUUID().toString(), workTypeId = UUID.randomUUID().toString(),
        unitId = UUID.randomUUID().toString(), name = "Прокладка кабеля", state = "assigned",
        canTransfer = true, assignmentProof = "test-proof",
    )
    private val site = FieldAssignmentSite(UUID.randomUUID().toString(), "Стройка", "2026-12-07", zone.id, listOf(work))
    private val profile = FieldSession(owner, "БХС", "Монтажник", zone, emptyList(), emptyList(), emptyList())

    @Test
    fun failedAndLateRefreshesDoNotReplaceNewerFullSnapshots() = runBlocking {
        try {
            withDatabase { db, _ ->
                val cache = FieldAssignmentStore(db)
                val dao = db.assignmentDao()
                val at = Instant.parse("2026-12-07T04:30:00Z")
                fun snapshot(groups: List<FieldAssignmentSite>) =
                    fieldSyncJson.encodeToString(FieldAssignmentSnapshot(at.toString(), groups)).encodeToByteArray()
                cache.capability(true)
                cache.request(site.date)
                cache.receive("device") { snapshot(listOf(site)) }
                cache.receive("device") { throw FieldHttpFailure(429, null) }
                assertEquals(listOf(site), assignmentDisplay(dao.snapshots(), site.date, at, zone).sites)
                coroutineScope {
                    val started = CompletableDeferred<Unit>()
                    val release = CompletableDeferred<Unit>()
                    val late = async {
                        cache.receive("device") {
                            started.complete(Unit)
                            release.await()
                            snapshot(listOf(site))
                        }
                    }
                    started.await()
                    cache.receive("device") { snapshot(emptyList()) }
                    release.complete(Unit)
                    late.await()
                }
                val current = assignmentDisplay(dao.snapshots(), site.date, at, zone)
                assertTrue(current.loaded)
                assertTrue(current.sites.isEmpty())
                cache.receive("device") { throw FieldHttpFailure(403, "device-revoked") }
                assertEquals("device", dao.state()?.blockedDeviceId)
                assertTrue(assignmentDisplay(dao.snapshots(), site.date, at, zone).loaded)
            }
        } finally {
            context.deleteDatabase(owner.databaseName())
        }
    }

    @Test
    fun emptyFactSurvivesCreateExchangeAndRestartThenSendsOneLinkedUpdate() = runBlocking {
        try {
            val chosen = withDatabase { db, store ->
                val (first, repeat) = coroutineScope {
                    val a = async { store.prepareAssignment(site, work, zone, Shift.NIGHT, action()) }
                    val b = async { store.prepareAssignment(site, work, zone, Shift.NIGHT, action()) }
                    a.await() to b.await()
                }
                assertEquals(first.line?.id, repeat.line?.id)
                assertNull(first.line?.volume)
                val id = first.report.report.id
                val queue = FieldDeliveryStore(db)
                FieldOutbox(queue, { error("Отчёт ещё не записан.") }) { request ->
                    assertEquals(FIELD_REPORTS, request.path)
                    assertEquals(JsonArray(emptyList()), request.body["lines"])
                    reply(id, 1)
                }.deliver()
                store.reconcileReports(profile)
                assertEquals(emptyList<WorkLine>(), store.reports().single().lines)
                val latest = store.reports().single()
                store.edit(UUID.fromString(id), latest.report.revision, latest.input().copy(hours = "8"), action())
                FieldOutbox(queue, { error("Нет запроса чтения.") }) { request ->
                    assertEquals("$FIELD_REPORTS/$id", request.path)
                    assertEquals(JsonArray(emptyList()), request.body["lines"])
                    reply(id, 2)
                }.deliver()
                store.reconcileReports(profile)
                assertNull(store.assignmentDrafts().getValue(id).single().volume)
                first
            }
            withDatabase { db, store ->
                val target = store.prepareAssignment(site, work, zone, Shift.NIGHT, action())
                val unfinished = requireNotNull(target.line)
                assertEquals(chosen.line?.id, unfinished.id)
                assertNull(unfinished.volume)
                val id = target.report.report.id
                val line = unfinished.copy(volume = "65")
                store.saveAssignment(id, line, action())
                val ordinary = store.create(UUID.randomUUID(),
                    ReportInput(ReportPlacement(zone, UUID.randomUUID(), zone), LocalDate.parse(site.date)), action())
                val queue = FieldDeliveryStore(db)
                FieldOutbox(queue, { error("Нет запроса чтения.") }, assignmentEntry = true) { request ->
                    if (request.path == "$FIELD_ASSIGNMENT_REPORTS/$id") throw FieldHttpFailure(404, null)
                    assertEquals(FIELD_REPORTS, request.path)
                    reply(ordinary.report.id, 3, place = ordinary.report.constructionId!!)
                }.deliver()
                val retained = queue.state(id)
                assertEquals("assignment-entry-unavailable", retained.refusal)
                assertEquals("$FIELD_ASSIGNMENT_REPORTS/$id", retained.request()?.path)
                assertEquals("2", retained.request()?.version)
                assertEquals(listOf(id), queue.pending().map { it.reportId })
                assertEquals("65", store.reports().single { it.report.id == id }.lines.single().volume)
            }
            withDatabase { db, store ->
                val queue = FieldDeliveryStore(db)
                val id = chosen.report.report.id
                val retained = queue.state(id).request()
                FieldOutbox(queue, { error("Нет запроса чтения.") }, assignmentEntry = false) { error("Нет записи на старом API.") }.deliver()
                assertEquals(retained, queue.state(id).request())
                val local = store.reports().single { it.report.id == id }.lines.single()
                FieldOutbox(queue, { error("Нет запроса чтения.") }, assignmentEntry = true) { request ->
                    assertEquals(retained, request)
                    reply(id, 4, local, withLink = false)
                }.deliver()
                assertEquals("assignment-link-unconfirmed", queue.state(id).refusal)
                FieldOutbox(queue, { error("Нет запроса чтения.") }, assignmentEntry = true) { request ->
                    assertEquals(retained, request)
                    reply(id, 4, local, withLink = true)
                }.deliver()
                store.reconcileReports(profile)
                assertTrue(queue.pending().isEmpty())
                assertTrue(store.assignmentDrafts().isEmpty())
                val restored = store.prepareAssignment(site, work, zone, Shift.NIGHT, action())
                assertFalse(restored.pending)
                assertEquals(chosen.line?.id, restored.line?.id)
                assertEquals("65", restored.line?.volume)
                assertNull(restored.line?.assignmentProof)
            }
        } finally {
            context.deleteDatabase(owner.databaseName())
        }
    }

    @Test
    fun acknowledgedOrdinaryCreateIsFollowedByVersionedLinkWhenItsFirstReplyWasLost() = runBlocking {
        try {
            withDatabase { db, store ->
                val draft = store.prepareAssignment(site, work, zone, Shift.NIGHT, action())
                val id = draft.report.report.id
                val queue = FieldDeliveryStore(db)
                try {
                    FieldOutbox(queue, { error("Нет запроса чтения.") }, assignmentEntry = true) { request ->
                        assertEquals(FIELD_REPORTS, request.path)
                        throw IOException("Ответ первого создания потерян.")
                    }.deliver()
                    error("Ожидалась потеря ответа.")
                } catch (_: IOException) {
                    assertEquals(FIELD_REPORTS, queue.state(id).request()?.path)
                }
                val line = requireNotNull(draft.line).copy(volume = "65")
                val oldCreate = queue.state(id).request()
                store.saveAssignment(id, line, action())
                val calls = mutableListOf<FieldOutboxRequest>()
                FieldOutbox(queue, { error("Нет запроса чтения.") }, assignmentEntry = true) { request ->
                    calls += request
                    if (calls.size == 1) reply(id, 1) else reply(id, 2, line, withLink = true)
                }.deliver()
                assertEquals(oldCreate, calls[0])
                assertEquals("PUT", calls[1].method)
                assertEquals("$FIELD_ASSIGNMENT_REPORTS/$id", calls[1].path)
                assertEquals("1", calls[1].version)
                assertTrue(queue.pending().isEmpty())
            }
        } finally {
            context.deleteDatabase(owner.databaseName())
        }
    }

    private suspend fun <T> withDatabase(block: suspend (OfflineDatabase, OfflineReportStore) -> T): T {
        val db = OfflineDatabase.open(context, owner)
        try {
            return block(db, OfflineReportStore(db))
        } finally {
            db.close()
        }
    }

    private fun action() = LocalAction(UUID.randomUUID(), Instant.parse("2026-12-07T04:30:00Z"))

    private fun reply(id: String, seq: Int, line: WorkLine? = null, withLink: Boolean = false,
        place: String = site.constructionId): ByteArray = buildJsonObject {
        put("id", id)
        put("version", seq.toString())
        put("seq", seq)
        put("constructionId", place)
        put("date", site.date)
        put("shift", if (place == site.constructionId) "night" else "day")
        put("status", "draft")
        put("lines", JsonArray(listOfNotNull(line?.let {
            buildJsonObject {
                put("id", it.id)
                put("workTypeId", it.workTypeId)
                put("unitId", it.unitId)
                put("volume", 65)
                if (withLink) put("assignment", buildJsonObject {
                    put("dailyAssignmentId", UUID.randomUUID().toString())
                    put("scheduleWorkId", work.scheduleWorkId)
                })
            }
        })))
    }.toString().encodeToByteArray()
}
