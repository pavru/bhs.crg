package ru.bimhouse.crg.field.entry

import android.database.sqlite.SQLiteConstraintException
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.put
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith
import ru.bimhouse.crg.field.join.FieldHttpFailure
import java.time.Instant
import java.time.LocalDate
import java.time.ZoneId
import java.util.UUID

@RunWith(AndroidJUnit4::class)
class NonProjectOfflineTest {
    private val context = InstrumentationRegistry.getInstrumentation().targetContext
    private val owner = ReportOwner("nonproject-test", UUID.randomUUID())
    private val day = LocalDate.parse("2026-12-13")
    private val zone = ZoneId.of("Asia/Vladivostok")
    private val time = Instant.parse("2026-12-13T04:30:00Z")

    @After
    fun cleanUp() {
        context.deleteDatabase(owner.databaseName())
    }

    @Test
    fun keepsDaysAndProofsOfflineAcrossRestartAndRefreshesTodayAndSelection() = runBlocking {
        val yesterday = day.minusDays(1).toString()
        val legacy = day.minusDays(2).toString()
        fun body(date: String, active: Boolean) = fieldSyncJson.encodeToString(NonProjectAssignmentSnapshot(date,
            listOf(NonProjectAssignment(date, "Склад", canTransfer = active, assignmentProof = "proof".takeIf { active }))))
        val requests = mutableListOf<String>()
        suspend fun refresh(sync: NonProjectSync, today: String, active: Boolean) {
            sync.receive(true, "device", { path ->
                if (path.startsWith(FIELD_NON_PROJECT_REPORTS))
                    fieldSyncJson.encodeToString(FieldReportPage(emptyList(), emptyList(), 0, false)).encodeToByteArray()
                else {
                    val date = path.substringAfter("?date=", today)
                    requests += date
                    body(date, active).encodeToByteArray()
                }
            }, { true })
        }
        val first = OfflineDatabase.open(context, owner)
        OfflineReportStore(first).use {
            first.syncDao().saveReferenceState(ReferenceSyncState("nonproject-assignments", legacy, true, "device", body(legacy, true)))
            val sync = NonProjectSync(first)
            refresh(sync, day.toString(), true)
            sync.request(yesterday)
            refresh(sync, day.toString(), true)
        }
        val reopened = OfflineDatabase.open(context, owner)
        OfflineReportStore(reopened).use {
            val sync = NonProjectSync(reopened)
            val offline = sync.snapshots()
            assertEquals(setOf(legacy, yesterday, day.toString()), offline.keys)
            assertTrue(offline.values.all { it.items.single().assignmentProof == "proof" })
            requests.clear()
            val tomorrow = day.plusDays(1).toString()
            refresh(sync, tomorrow, false)
            assertEquals(listOf(tomorrow, yesterday), requests)
            assertFalse(sync.snapshots().getValue(yesterday).items.single().canTransfer)
            assertEquals("proof", sync.snapshots().getValue(day.toString()).items.single().assignmentProof)
        }
    }

    @Test
    fun restoresTheSameDraftAndSeparateShiftAfterReopen() = runBlocking {
        val id = UUID.randomUUID()
        val night = UUID.randomUUID()
        val action = LocalAction(UUID.randomUUID(), time)
        val project = ReportPlacement(zone, constructionId = UUID.randomUUID(), siteZone = zone)
        val placement = ReportPlacement(zone, nonProject = true)
        val line = WorkLine(UUID.randomUUID().toString(), customName = "Подготовить стеллажи")
        val input = ReportInput(placement, day, hours = "2", lines = listOf(line))

        OfflineReportStore.open(context, owner).use { store ->
            store.create(UUID.randomUUID(), ReportInput(project, day), LocalAction(UUID.randomUUID(), time))
            store.create(id, input, action)
            store.create(night, input.copy(shift = Shift.NIGHT), LocalAction(UUID.randomUUID(), time))
            val repeat = runCatching { store.create(UUID.randomUUID(), input, LocalAction(UUID.randomUUID(), time)) }
            assertTrue(repeat.exceptionOrNull() is SQLiteConstraintException)
        }

        OfflineReportStore.open(context, owner).use { store ->
            val saved = requireNotNull(store.nonProjectReport(day.toString(), Shift.DAY))
            assertEquals(id.toString(), saved.report.id)
            assertEquals(night.toString(), store.nonProjectReport(day.toString(), Shift.NIGHT)?.report?.id)
            assertNull(saved.report.constructionId)
            assertEquals(listOf(line), saved.lines)
            assertEquals("2", saved.report.hours)
            assertEquals(action.id.toString(), store.pendingActions().single { it.reportId == id.toString() }.actionId)
        }
    }

    @Test
    fun restoresUnfinishedEditsAndClearsOnlyTheCommittedShift() = runBlocking {
        val linked = WorkLine(UUID.randomUUID().toString(), customName = "Склад",
            dailyAssignmentId = UUID.randomUUID().toString(), assignmentProof = "proof")
        val original = NonProjectDraft(day.toString(), Shift.DAY, "2", listOf(linked), repair = true)
        val edited = original.changeLine(linked.copy(customName = "Инвентаризация"))
        val night = NonProjectDraft(day.toString(), Shift.NIGHT, "1,", emptyList())

        OfflineReportStore.open(context, owner).use { store ->
            store.persistNonProjectDraft(edited)
            store.persistNonProjectDraft(night)
            assertTrue(store.pendingActions().isEmpty())
        }
        OfflineReportStore.open(context, owner).use { store ->
            val restored = store.nonProjectDrafts().associateBy { it.shift }
            assertEquals(edited, restored[Shift.DAY])
            assertEquals(night, restored[Shift.NIGHT])
            assertEquals(setOf(linked.id), restored[Shift.DAY]?.detachedLineIds)
            assertNull(restored[Shift.DAY]?.lines?.single()?.dailyAssignmentId)

            assertTrue(runCatching { store.finishNonProjectDraft(edited.key) { error("Запись не сохранилась") } }.isFailure)
            assertEquals(listOf(edited, night), store.nonProjectDrafts())

            val remoteId = UUID.randomUUID().toString()
            val remote = buildJsonObject {
                put("id", remoteId); put("isNonProject", true); put("status", "draft")
                put("date", day.toString()); put("shift", "day"); put("version", "1")
            }
            val cache = OfflineDatabase.open(context, owner)
            try {
                ReportFeedCache(cache.syncDao()).save(remote)
            } finally {
                cache.close()
            }
            store.reconcileReports(FieldSession(owner, "Work", "", zone, emptyList(), emptyList(), emptyList()))
            assertNull(store.nonProjectReport(day.toString(), Shift.DAY))
            assertEquals(remote, store.remoteReport(remoteId))

            val id = UUID.randomUUID()
            store.finishNonProjectDraft(edited.key) {
                val input = ReportInput(ReportPlacement(zone, nonProject = true), day, hours = edited.hours, lines = edited.lines)
                store.create(id, input, LocalAction(UUID.randomUUID(), time))
            }
            assertEquals(listOf(night), store.nonProjectDrafts())
            assertEquals(id.toString(), store.pendingActions().single().reportId)
        }
    }

    @Test
    fun discardingDraftRestoresReportFromFeedAndKeepsTheOtherShift() = runBlocking {
        val blank = NonProjectDraft(day.toString(), Shift.DAY, "", emptyList())
        val night = NonProjectDraft(day.toString(), Shift.NIGHT, "1", emptyList())
        val id = UUID.randomUUID().toString()
        val remote = buildJsonObject {
            put("id", id)
            put("isNonProject", true)
            put("status", "draft")
            put("date", day.toString())
            put("shift", "day")
            put("version", "1")
        }
        val db = OfflineDatabase.open(context, owner)
        OfflineReportStore(db).use { store ->
            store.persistNonProjectDraft(blank)
            store.persistNonProjectDraft(night)
            FieldDeliveryStore(db).refreshRepairSource(remote)
            val profile = FieldSession(owner, "Work", "", zone, emptyList(), emptyList(), emptyList())
            store.reconcileReports(profile)
            assertNull(store.nonProjectReport(day.toString(), Shift.DAY))

            store.discardNonProjectDraft(blank.key, profile)
            assertEquals(id, store.nonProjectReport(day.toString(), Shift.DAY)?.report?.id)
            assertEquals(listOf(night), store.nonProjectDrafts())
            assertTrue(store.pendingActions().isEmpty())
        }
    }

    @Test
    fun comparesAcceptedReportAfterConflictAndDeliversPastedVolume() = runBlocking {
        val id = UUID.randomUUID()
        val lineId = UUID.randomUUID().toString()
        val work = EntryWork(UUID.randomUUID().toString(), "Склад", UUID.randomUUID().toString(), requiresPlace = true)
        val profile = FieldSession(owner, "Work", "", zone, emptyList(), listOf(work), emptyList())
        fun report(version: Int, status: String, volume: Double, note: String) = buildJsonObject {
            put("id", id.toString())
            put("isNonProject", true)
            put("status", status)
            put("date", day.toString())
            put("shift", "day")
            put("version", version.toString())
            put("seq", version)
            put("periodClosed", false)
            put("hours", 2)
            put("note", note)
            put("lines", JsonArray(listOf(buildJsonObject {
                put("id", lineId)
                put("workTypeId", work.id)
                put("unitId", work.unitId)
                put("volume", volume)
            })))
        }
        val db = OfflineDatabase.open(context, owner)
        OfflineReportStore(db).use { store ->
            val delivery = FieldDeliveryStore(db)
            delivery.refreshRepairSource(report(1, "accepted", 1.0, "Прежний комментарий"))
            store.reconcileReports(profile)
            val accepted = requireNotNull(store.report(id))
            val mine = accepted.lines.single().copy(volume = " 2,5 ")
            val edit = LocalAction(UUID.randomUUID(), time)
            store.repairAccepted(accepted.copy(lines = listOf(mine)), edit)

            val path = "$FIELD_NON_PROJECT_REPORTS/$id"
            val latest = report(2, "submitted", 1.0, "Комментарий из веба")
            FieldOutbox(delivery, get = { url ->
                assertEquals(path, url)
                latest.toString().encodeToByteArray()
            }, nonProjectReports = true, send = { request ->
                assertEquals(path, request.path)
                assertEquals("1", request.version)
                assertEquals("2.5", request.body.nonProjectVolume())
                throw FieldHttpFailure(409, "version-conflict")
            }).deliver()
            assertEquals(edit.id.toString(), store.pendingActions().single().actionId)

            val review = requireNotNull(store.repairReview(id.toString(), profile))
            assertEquals("2", review.version)
            assertEquals(mine.volume, review.merged.single().volume)
            assertEquals("Комментарий из веба", review.remoteNote)
            assertNull(review.requiredLineError(review.merged, profile))
            val confirmed = LocalAction(UUID.randomUUID(), time.plusSeconds(5))
            store.confirmRepairReview(review, profile, confirmed)

            FieldOutbox(delivery, get = { error("Запись не требует чтения: $it") },
                nonProjectReports = true, send = { request ->
                    assertEquals("2", request.version)
                    assertEquals(confirmed.id.toString(), request.body.fieldText("changeId"))
                    assertEquals("2.5", request.body.nonProjectVolume())
                    assertEquals("Комментарий из веба", request.body.fieldText("note"))
                    report(3, "submitted", 2.5, "Комментарий из веба").toString().encodeToByteArray()
                }).deliver()
            assertTrue(store.pendingActions().isEmpty())
            assertNull(delivery.state(id.toString()).refusal)
        }
    }

    @Test
    fun keepsPreparedRouteAndOperationWhenSupportTemporarilyDisappears() = runBlocking {
        val id = UUID.randomUUID()
        val action = LocalAction(UUID.randomUUID(), time)
        val line = WorkLine(UUID.randomUUID().toString(), customName = "Склад",
            dailyAssignmentId = UUID.randomUUID().toString(), assignmentProof = "cached-proof")
        val input = ReportInput(ReportPlacement(zone, nonProject = true), day, hours = "2", lines = listOf(line))
        OfflineReportStore.open(context, owner).use { store -> store.create(id, input, action) }
        val db = OfflineDatabase.open(context, owner)
        try {
            val delivery = FieldDeliveryStore(db)
            val sent = mutableListOf<FieldOutboxRequest>()
            val get: suspend (String) -> ByteArray = { error("Не нужен обычный отчёт: $it") }
            val send: suspend (FieldOutboxRequest) -> ByteArray = { request ->
                sent += request
                buildJsonObject {
                    put("id", id.toString()); put("version", "1"); put("seq", 1); put("isNonProject", true)
                }.toString().encodeToByteArray()
            }
            FieldOutbox(delivery, get, nonProjectReports = false, send = send).deliver()
            val rejected = delivery.state(id.toString())
            assertEquals("nonproject-unavailable", rejected.refusal)
            assertTrue(sent.isEmpty())
            val queued = requireNotNull(rejected.request())
            assertEquals("$FIELD_NON_PROJECT_REPORTS/$id", queued.path)
            assertEquals("0", queued.version)
            assertEquals(action.id.toString(), queued.body.fieldText("changeId"))
            assertTrue(queued.body.toString().contains("cached-proof"))
            FieldOutbox(delivery, get, nonProjectReports = true, send = send).deliver()
            assertEquals(queued, sent.single())
            assertFalse(delivery.pending().any { it.reportId == id.toString() })
        } finally {
            db.close()
        }
    }
}

private fun JsonObject.nonProjectVolume(): String? =
    getValue("lines").jsonArray.single().jsonObject.fieldText("volume")
