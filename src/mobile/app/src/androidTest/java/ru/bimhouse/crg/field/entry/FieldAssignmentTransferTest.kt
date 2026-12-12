package ru.bimhouse.crg.field.entry

import androidx.test.platform.app.InstrumentationRegistry
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.async
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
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
    fun localMidnightPreservesOlderTodayWorkAndDoesNotRestoreWithdrawnWork() = runBlocking {
        try {
            val moscow = site.copy(constructionId = UUID.randomUUID().toString(), name = "Москва", timeZoneId = "Europe/Moscow")
            val before = Instant.parse("2026-12-07T13:45:00Z")
            val after = Instant.parse("2026-12-07T14:15:00Z")
            withDatabase { db, _ ->
                val cache = FieldAssignmentStore(db)
                suspend fun receive(at: Instant, vararg groups: FieldAssignmentSite) = cache.receive("device") {
                    fieldSyncJson.encodeToString(FieldAssignmentSnapshot(at.toString(), groups.toList())).encodeToByteArray()
                }
                cache.capability(true)
                cache.request(site.date)
                receive(before.minusSeconds(1200), site)
                cache.request(ASSIGNMENT_TODAY)
                receive(before, site, moscow)
                receive(before.plusSeconds(60), moscow)
                receive(after, moscow.copy(items = emptyList()))
            }
            withDatabase { db, _ ->
                val previous = assignmentDisplay(db.assignmentDao().snapshots(), site.date, after, zone)
                assertTrue(previous.loaded)
                assertFalse(previous.sites.any { it.constructionId == site.constructionId })
                // Москва пока осталась в том же дне, поэтому для неё действует новый пустой список работ.
                assertTrue(previous.sites.single { it.constructionId == moscow.constructionId }.items.isEmpty())
            }
        } finally {
            context.deleteDatabase(owner.databaseName())
        }
    }

    @Test
    fun previouslyLoadedTodayCanBeOpenedByDateAfterAnotherRefresh() = runBlocking {
        try {
            val before = Instant.parse("2026-12-07T13:45:00Z")
            val after = Instant.parse("2026-12-07T14:15:00Z")
            val tomorrow = site.copy(date = "2026-12-08", items = emptyList())
            withDatabase { db, _ ->
                val cache = FieldAssignmentStore(db)
                cache.capability(true)
                cache.request(ASSIGNMENT_TODAY)
                cache.receive("device") { fieldSyncJson.encodeToString(FieldAssignmentSnapshot(before.toString(), listOf(site))).encodeToByteArray() }
                cache.receive("device") { fieldSyncJson.encodeToString(FieldAssignmentSnapshot(after.toString(), listOf(tomorrow))).encodeToByteArray() }
            }
            withDatabase { db, _ ->
                val previous = assignmentDisplay(db.assignmentDao().snapshots(), site.date, after, zone)
                assertEquals(listOf(site), previous.sites)
                assertEquals(listOf(tomorrow), assignmentDisplay(db.assignmentDao().snapshots(), ASSIGNMENT_TODAY, after, zone).sites)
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

    @Test
    fun aRemoteDateChangeDetachesTheBlankRowAndAllowsRecoveringItForItsOriginalDate() = runBlocking {
        try {
            withDatabase { db, store ->
                val initial = store.prepareAssignment(site, work, zone, Shift.NIGHT, action())
                val row = requireNotNull(initial.line)
                val id = initial.report.report.id
                val queue = FieldDeliveryStore(db)
                FieldOutbox(queue, { error("Нет запроса чтения.") }) { reply(id, 1) }.deliver()
                store.reconcileReports(profile)
                val nextDate = site.copy(date = "2026-12-08")
                ReportFeedCache(db.syncDao()).save(fieldSyncJson.decodeFromString(reply(id, 2, date = nextDate.date).decodeToString()))
                store.reconcileReports(profile)
                assertEquals(nextDate.date, store.reports().single().report.date)
                assertTrue(store.assignmentDrafts().isEmpty())
                assertTrue(runCatching { store.saveAssignment(id, row.copy(volume = "65"), action()) }.isFailure)
                assertTrue(queue.pending().isEmpty())

                val forNextDay = store.prepareAssignment(nextDate, work, zone, Shift.NIGHT, action())
                assertEquals(id, forNextDay.report.report.id)
                assertTrue(forNextDay.line?.id != row.id)
                val repaired = store.prepareAssignment(site, work, zone, Shift.NIGHT, action())
                assertEquals(site.date, repaired.report.report.date)
                assertEquals(row.id, repaired.line?.id)
                assertTrue(repaired.report.report.id != id)
                assertNull(repaired.line?.volume)
                assertEquals(2, store.assignmentDrafts().size)
            }
        } finally {
            context.deleteDatabase(owner.databaseName())
        }
    }

    @Test
    fun managerConflictReusesLinkedLineAndRemapsEditsAndPhotosAcrossAcknowledgement() = runBlocking {
        try {
            withDatabase { db, store ->
                val local = store.prepareAssignment(site, work, zone, Shift.NIGHT, action())
                val id = local.report.report.id
                val manager = UUID.randomUUID().toString()
                val serverLineId = UUID.randomUUID().toString()
                val otherLineId = UUID.randomUUID().toString()
                val photoId = UUID.randomUUID().toString()
                val line = requireNotNull(local.line).copy(volume = "65", photos = listOf(WorkPhotoDeclaration(photoId, null)))
                store.saveAssignment(id, line, action())
                db.photoDao().add(QueuedPhoto(photoId, id, line.id))
                val queue = FieldDeliveryStore(db)
                FieldOutbox(queue, { error("Нет запроса чтения.") }, assignmentEntry = true) {
                    throw FieldHttpFailure(409, "manager-report-conflict",
                        buildJsonObject { put("existingId", manager) }.toString().encodeToByteArray())
                }.deliver()
                val refused = requireNotNull(queue.state(id).request())
                queue.confirmManagerEdit(id, manager)
                // Уже сохранённый 409 от старого алгоритма сопоставления тоже можно отработать.
                queue.save(queue.state(id).copy(refusal = "report-conflict",
                    inFlightJson = fieldSyncJson.encodeToString(refused.copy(path = "$FIELD_ASSIGNMENT_REPORTS/$manager", method = "PUT"))))
                var server = managerReply(manager, 8, line.copy(id = serverLineId), otherLineId)
                val outbox = FieldOutbox(queue, { server }, assignmentEntry = true) { request ->
                    assertEquals("$FIELD_REPORTS/$manager", request.path)
                    val lines = request.body.getValue("lines").jsonArray.map { it.jsonObject }
                    assertEquals(setOf(serverLineId, otherLineId), lines.mapNotNull { it.fieldText("id") }.toSet())
                    val sent = lines.single { it.fieldText("id") == serverLineId }
                    assertNull(sent.fieldText("assignmentProof"))
                    if (request.version == "8") {
                        assertEquals("65", sent.fieldText("volume"))
                        val localEdit = requireNotNull(store.report(UUID.fromString(id)))
                        store.edit(UUID.fromString(id), localEdit.report.revision,
                            localEdit.input().copy(lines = listOf(line.copy(volume = "66"))), action())
                        server = managerReply(manager, 9, line.copy(id = serverLineId), otherLineId)
                    } else {
                        assertEquals("9", request.version)
                        assertEquals("66", sent.fieldText("volume"))
                        server = managerReply(manager, 10, line.copy(id = serverLineId), otherLineId)
                    }
                    server
                }
                outbox.deliver()
                assertEquals(serverLineId, queue.pending().single().snapshot().lines.single().id)
                assertEquals(serverLineId, db.photoDao().awaiting(photoId)?.lineId)
                outbox.deliver()
                assertTrue(queue.pending().isEmpty())
                assertEquals(manager, queue.state(id).remoteId)
            }
        } finally {
            context.deleteDatabase(owner.databaseName())
        }
    }

    @Test
    fun extraFactKeepsItsSiteAndProofWhenTheServerLosesExtraCapability() = runBlocking {
        try {
            val extra = work.copy(scheduleWorkId = null, dailyAssignmentId = UUID.randomUUID().toString(), isExtra = true)
            val another = extra.copy(dailyAssignmentId = UUID.randomUUID().toString(), name = "Монтаж лотка")
            val restricted = site.copy(restricted = true, items = listOf(extra, another))
            val at = Instant.parse("2026-12-07T04:30:00Z")
            fun snapshot(items: List<FieldAssignmentSite>) =
                fieldSyncJson.encodeToString(FieldAssignmentSnapshot(at.toString(), items)).encodeToByteArray()
            val id = withDatabase { db, store ->
                val cache = FieldAssignmentStore(db)
                cache.capability(true)
                cache.request(site.date)
                cache.receive("device") { snapshot(listOf(restricted)) }
                assertEquals(site.name, assignmentDisplay(db.assignmentDao().snapshots(), site.date, at, zone).sites.single().name)
                assertFalse(profile.sites.any { it.id.toString() == site.constructionId })
                val first = store.prepareAssignment(restricted, extra, zone, Shift.NIGHT, action())
                val reportId = first.report.report.id
                val outbox = FieldDeliveryStore(db)
                FieldOutbox(outbox, { error("Не ожидаем чтение") }, assignmentEntry = true, extraSiteAssignments = true) {
                    error("Пустая строка ещё не отправляется")
                }.deliver()
                store.saveAssignment(reportId, requireNotNull(first.line).copy(volume = "65"), action())
                val second = store.prepareAssignment(restricted, another, zone, Shift.NIGHT, action())
                assertEquals(reportId, second.report.report.id)
                store.saveAssignment(reportId, requireNotNull(second.line).copy(volume = "12"), action())
                cache.receive("device") { snapshot(emptyList()) }
                assertTrue(assignmentDisplay(db.assignmentDao().snapshots(), site.date, at, zone).sites.isEmpty())
                FieldOutbox(outbox, { error("Не ожидаем чтение") }, assignmentEntry = true) {
                    error("Старый сервер не должен получить разовый факт")
                }.deliver()
                val saved = outbox.state(reportId)
                assertEquals("assignment-entry-unavailable", saved.refusal)
                assertEquals(FIELD_EXTRA_ASSIGNMENT_REPORTS, saved.request()?.path)
                assertEquals("0", saved.request()?.version)
                reportId
            }
            withDatabase { db, store ->
                val local = requireNotNull(store.report(UUID.fromString(id)))
                assertEquals(site.name, local.report.assignmentSiteName)
                assertEquals(listOf("65", "12"), local.lines.map { it.volume })
                val queue = FieldDeliveryStore(db)
                val original = queue.state(id).request()
                FieldOutbox(queue, { error("Не ожидаем чтение") }, assignmentEntry = true, extraSiteAssignments = true) { request ->
                    assertEquals(original, request)
                    val value = fieldSyncJson.decodeFromString<JsonObject>(reply(id, 1).decodeToString())
                    val accepted = local.lines.map { line -> buildJsonObject {
                        put("id", line.id)
                        put("workTypeId", line.workTypeId)
                        put("unitId", line.unitId)
                        put("volume", line.volume)
                        put("assignment", buildJsonObject {
                            put("dailyAssignmentId", line.dailyAssignmentId)
                            put("isExtra", true)
                        })
                    } }
                    JsonObject(value + ("lines" to JsonArray(accepted))).toString().encodeToByteArray()
                }.deliver()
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
        place: String = site.constructionId, date: String = site.date): ByteArray = buildJsonObject {
        put("id", id)
        put("version", seq.toString())
        put("seq", seq)
        put("constructionId", place)
        put("date", date)
        put("shift", if (place == site.constructionId) "night" else "day")
        put("status", "draft")
        put("lines", JsonArray(listOfNotNull(line?.let {
            buildJsonObject {
                put("id", it.id)
                put("workTypeId", it.workTypeId)
                put("unitId", it.unitId)
                put("volume", it.volume)
                put("photos", JsonArray(it.photos.map { photo -> buildJsonObject { put("id", photo.id) } }))
                if (withLink) put("assignment", buildJsonObject {
                    put("dailyAssignmentId", UUID.randomUUID().toString())
                    put("scheduleWorkId", work.scheduleWorkId)
                })
            }
        })))
    }.toString().encodeToByteArray()

    private fun managerReply(id: String, seq: Int, linked: WorkLine, otherId: String): ByteArray {
        val report = fieldSyncJson.decodeFromString<JsonObject>(reply(id, seq, linked, withLink = true).decodeToString())
        val other = buildJsonObject {
            put("id", otherId)
            put("volume", 80)
            put("workTypeId", UUID.randomUUID().toString())
            put("unitId", work.unitId)
        }
        return JsonObject(report + ("lines" to JsonArray(report.getValue("lines").jsonArray + other))).toString().encodeToByteArray()
    }
}
