package ru.bimhouse.crg.field.entry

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
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith
import ru.bimhouse.crg.field.join.FieldHttpFailure
import java.io.IOException
import java.time.Instant
import java.time.LocalDate
import java.time.ZoneId
import java.util.UUID

@RunWith(AndroidJUnit4::class)
class NonProjectConflictTest {
    private val context = InstrumentationRegistry.getInstrumentation().targetContext
    private val owner = ReportOwner("work65-conflict", UUID.randomUUID())
    private val db = OfflineDatabase.open(context, owner)
    private val store = OfflineReportStore(db)
    private val delivery = FieldDeliveryStore(db)
    private val zone = ZoneId.of("Asia/Vladivostok")
    private val profile = FieldSession(owner, "Work", "", zone, emptyList(), emptyList(), emptyList())
    private val day = LocalDate.parse("2026-12-13")
    private val id = UUID.randomUUID()
    private val path = "$FIELD_NON_PROJECT_REPORTS/$id"
    private val a = work("Склад")
    private val b = work("С телефона")
    private val c = work("Из веба")
    private val input = ReportInput(ReportPlacement(zone, nonProject = true), day, hours = "2", lines = listOf(a))

    @After
    fun cleanUp() {
        store.close()
        context.deleteDatabase(owner.databaseName())
    }

    private fun work(name: String) = WorkLine(UUID.randomUUID().toString(), customName = name)
    private fun action() = LocalAction(UUID.randomUUID(), Instant.parse("2026-12-13T04:30:00Z"))

    private fun report(version: Int, lines: List<WorkLine>, status: String = "draft", target: UUID = id) =
        buildJsonObject {
            put("id", target.toString())
            put("date", day.toString())
            put("shift", "day")
            put("isNonProject", true)
            put("status", status)
            put("hours", 2)
            put("seq", version)
            put("version", version.toString())
            put("lines", JsonArray(lines.map { line ->
                buildJsonObject {
                    put("id", line.id)
                    put("description", line.customName)
                    line.dailyAssignmentId?.let { put("dailyAssignmentId", it) }
                }
            }))
        }

    private fun JsonObject.bytes() = toString().encodeToByteArray()
    private fun FieldOutboxRequest.names() =
        body.getValue("lines").jsonArray.map { it.jsonObject.fieldText("description") }.toSet()

    private suspend fun send(latest: JsonObject? = null, reply: (FieldOutboxRequest) -> JsonObject) {
        FieldOutbox(delivery, get = { url ->
            val current = requireNotNull(latest)
            assertEquals("$FIELD_NON_PROJECT_REPORTS/${current.fieldText("id")}", url)
            current.bytes()
        }, nonProjectReports = true, send = { reply(it).bytes() }).deliver()
    }

    @Test
    fun keepsDetachedAndTransferredRowsInQueuedEdit() = runBlocking {
        checkTransferredRows(unfinished = false)
    }

    @Test
    fun keepsDetachedAndTransferredRowsInUnfinishedForm() = runBlocking {
        checkTransferredRows(unfinished = true)
    }

    private suspend fun checkTransferredRows(unfinished: Boolean) {
        val linked = a.copy(dailyAssignmentId = UUID.randomUUID().toString())
        delivery.refreshRepairSource(report(1, listOf(linked)))
        store.reconcileReports(profile)
        val local = requireNotNull(store.report(id))
        val changed = NonProjectDraft(day.toString(), Shift.DAY, "3", listOf(linked))
            .changeLine(linked.copy(customName = "Самостоятельная работа"))
        val transferred = linked.copy(id = b.id, assignmentProof = "proof")
        val draft = changed.copy(lines = changed.lines + transferred)
        store.edit(id, local.report.revision,
            input.copy(hours = "3", lines = if (unfinished) listOf(linked) else draft.lines), action())
        if (unfinished) store.persistNonProjectDraft(draft)
        val office = buildJsonObject {
            report(2, listOf(linked)).forEach { (key, value) -> put(key, value) }
            put("hours", 4)
        }
        send(office) { throw FieldHttpFailure(409, "version-conflict") }
        val review = requireNotNull(store.repairReview(id.toString(), profile))
        store.confirmRepairReview(review, profile, action(), takeLocalHours = true)
        val queued = store.pendingActions().single().snapshot().lines
        if (unfinished) {
            assertEquals(listOf(linked), queued)
            assertEquals(draft, store.nonProjectDrafts().single())
        } else {
            assertEquals(draft.lines, queued)
            assertEquals(draft.lines, requireNotNull(store.report(id)).lines)
        }
    }

    @Test
    fun restoresOfficeHoursWhenLocalDraftClearedThemBeforeWebSubmission() = runBlocking {
        delivery.refreshRepairSource(report(1, listOf(a)))
        store.reconcileReports(profile)
        store.edit(id, requireNotNull(store.report(id)).report.revision, input.copy(hours = null), action())
        send(report(2, listOf(a), "submitted")) { throw FieldHttpFailure(409, "version-conflict") }
        val review = requireNotNull(store.repairReview(id.toString(), profile))
        assertTrue(review.chooseHours)
        assertEquals("2", review.hours)
        assertNull(review.requiredLineError(review.merged, profile))
        store.confirmRepairReview(review, profile, action())
        assertEquals("2", store.pendingActions().single().snapshot().report.hours)
    }

    @Test
    fun entersMissingHoursAfterAutomaticSubmission() = runBlocking {
        fun withoutHours(version: Int, status: String) = JsonObject(report(version, listOf(a), status) - "hours")
        delivery.refreshRepairSource(withoutHours(1, "draft"))
        store.reconcileReports(profile)
        store.edit(id, requireNotNull(store.report(id)).report.revision,
            input.copy(hours = null, lines = listOf(a, b)), action())
        send(withoutHours(2, "submitted")) { throw FieldHttpFailure(409, "version-conflict") }
        val review = requireNotNull(store.repairReview(id.toString(), profile))
        assertTrue(review.needsHoursInput)
        assertTrue(runCatching { store.confirmRepairReview(review, profile, action(), enteredHours = "25") }.isFailure)
        store.confirmRepairReview(review, profile, action(), enteredHours = "2,5")
        val saved = store.pendingActions().single().snapshot()
        assertEquals("2.5", saved.report.hours)
        assertEquals(listOf(a, b), saved.lines)
    }

    private suspend fun interruptAfterSave(): LocalAction {
        val submit = action()
        val draft = store.create(id, input, action())
        store.submit(id, draft.report.revision, submit)
        val interrupted = runCatching {
            send { request ->
                if (request.method == "POST") throw IOException("Связь потеряна перед подачей")
                report(1, listOf(a))
            }
        }
        assertTrue(interrupted.exceptionOrNull() is IOException)
        assertEquals(ReportAction.SUBMIT, store.pendingActions().single().action)
        return submit
    }

    @Test
    fun keepsOfficeAdditionWhenSavingUnfinishedInputAfterReview() = runBlocking {
        delivery.refreshRepairSource(report(1, listOf(a)))
        store.reconcileReports(profile)
        val local = requireNotNull(store.report(id))
        val changed = a.copy(customName = "Факт со склада")
        store.edit(id, local.report.revision, input.copy(lines = listOf(changed)), action())
        val draft = NonProjectDraft(day.toString(), Shift.DAY, "2", listOf(changed, b))
        store.persistNonProjectDraft(draft)
        val night = NonProjectDraft(day.toString(), Shift.NIGHT, "1,", emptyList())
        store.persistNonProjectDraft(night)
        val office = buildJsonObject {
            report(2, listOf(a, c)).forEach { (key, value) -> put(key, value) }
            put("hours", 4)
        }
        send(office) { throw FieldHttpFailure(409, "version-conflict") }
        val review = requireNotNull(store.repairReview(id.toString(), profile))
        assertEquals(draft, review.unfinished)
        val resumed = requireNotNull(store.confirmRepairReview(review, profile, action()))
        assertEquals(setOf(changed, b, c), resumed.lines.toSet())
        assertEquals("4", resumed.hours)
        assertEquals(setOf(night, resumed), store.nonProjectDrafts().toSet())
        send { request ->
            assertEquals("2", request.version)
            assertEquals(setOf(changed.customName, c.customName), request.names())
            assertEquals("4", request.body.fieldText("hours"))
            buildJsonObject {
                report(3, listOf(changed, c)).forEach { (key, value) -> put(key, value) }
                put("hours", 4)
            }
        }
        store.reconcileReports(profile)
        val restored = store.nonProjectDrafts().single { it.key == draft.key }
        store.finishNonProjectDraft(restored.key) {
            val current = requireNotNull(store.report(id))
            store.edit(id, current.report.revision, input.copy(lines = restored.lines, hours = restored.hours), action())
        }
        send { request ->
            assertEquals("3", request.version)
            assertEquals(setOf(changed.customName, b.customName, c.customName), request.names())
            assertEquals("4", request.body.fieldText("hours"))
            report(4, restored.lines)
        }
        assertTrue(store.pendingActions().isEmpty())
    }

    @Test
    fun refusesStaleReviewAndPreservesIncompleteFormSeparately() = runBlocking {
        delivery.refreshRepairSource(report(1, listOf(a)))
        store.reconcileReports(profile)
        val current = requireNotNull(store.report(id))
        store.edit(id, current.report.revision, input.copy(hours = "3"), action())
        send(report(2, listOf(a, c))) { throw FieldHttpFailure(409, "version-conflict") }
        val stale = requireNotNull(store.repairReview(id.toString(), profile))
        val partial = NonProjectDraft(day.toString(), Shift.DAY, "1,", listOf(a, b.copy(customName = "")))
        store.persistNonProjectDraft(partial)
        val before = store.pendingActions()
        assertTrue(runCatching { store.confirmRepairReview(stale, profile, action()) }.isFailure)
        assertEquals(before, store.pendingActions())
        val review = requireNotNull(store.repairReview(id.toString(), profile))
        val resumed = requireNotNull(store.confirmRepairReview(review, profile, action()))
        assertEquals("1,", resumed.hours)
        assertEquals(setOf(a, c, b.copy(customName = "")), resumed.lines.toSet())
        val queued = store.pendingActions().single().snapshot()
        assertEquals("3", queued.report.hours)
        assertEquals(listOf(a, c), queued.lines)
    }

    @Test
    fun restoresUnchangedHoursWhenEditAndSubmitConflictWithClearedHours() = runBlocking {
        delivery.refreshRepairSource(report(1, listOf(a)))
        store.reconcileReports(profile)
        val original = requireNotNull(store.report(id))
        val changed = a.copy(customName = "Работа в цехе")
        val edited = store.edit(id, original.report.revision, input.copy(lines = listOf(changed)), action())
        val submit = action()
        store.submit(id, edited.report.revision, submit)
        send(JsonObject(report(2, listOf(a)) - "hours")) { throw FieldHttpFailure(409, "version-conflict") }
        val review = requireNotNull(store.repairReview(id.toString(), profile))
        assertTrue(review.chooseHours)
        assertNotNull(review.requiredLineError(review.merged, profile))
        store.confirmRepairReview(review, profile, action(), takeLocalHours = true)
        verifyRestoredSubmission(submit, changed, "2")
    }

    @Test
    fun restoresUnchangedLineWhenEditAndSubmitConflictWithDeletedWork() = runBlocking {
        delivery.refreshRepairSource(report(1, listOf(a)))
        store.reconcileReports(profile)
        val original = requireNotNull(store.report(id))
        val edited = store.edit(id, original.report.revision, input.copy(hours = "3"), action())
        val submit = action()
        store.submit(id, edited.report.revision, submit)
        send(report(2, emptyList())) { throw FieldHttpFailure(409, "version-conflict") }
        val review = requireNotNull(store.repairReview(id.toString(), profile))
        assertNotNull(review.requiredLineError(review.merged, profile))
        val restore = review.lineChoices.single { it.lineId == a.id && it.field == RepairLineField.ROW }
        store.confirmRepairReview(review, profile, action(), selected = setOf(restore))
        verifyRestoredSubmission(submit, a, "3")
    }

    private suspend fun verifyRestoredSubmission(submit: LocalAction, line: WorkLine, hours: String) {
        val sent = mutableListOf<String>()
        send { request ->
            sent += request.method
            if (request.method == "PUT") {
                assertEquals("2", request.version)
                assertEquals(setOf(line.customName), request.names())
                assertEquals(hours, request.body.fieldText("hours"))
                report(3, listOf(line))
            } else {
                assertEquals(submit.id.toString(), request.body.fieldText("changeId"))
                assertEquals("3", request.version)
                report(4, listOf(line), "submitted")
            }
        }
        assertEquals(listOf("PUT", "POST"), sent)
        assertTrue(store.pendingActions().isEmpty())
    }

    @Test
    fun restoresPhoneHoursAndWorkBeforeRetryingOnlyPendingSubmit() = runBlocking {
        val submit = interruptAfterSave()
        val empty = JsonObject(report(2, emptyList()) - "hours")
        send(empty) { throw FieldHttpFailure(409, "version-conflict") }
        val review = requireNotNull(store.repairReview(id.toString(), profile))
        assertTrue(review.chooseHours)
        assertNotNull(review.requiredLineError(review.merged, profile))
        assertNotNull(review.requiredLineError(review.merged, profile, review.localHours))
        val restore = setOf(review.lineChoices.single { it.lineId == a.id })
        assertNull(review.requiredLineError(applyRepairLineChoices(review, restore), profile, review.localHours))

        val correction = action()
        store.confirmRepairReview(review, profile, correction, restore, takeLocalHours = true)
        val pending = store.pendingActions()
        assertEquals(listOf(ReportAction.EDIT, ReportAction.SUBMIT), pending.map { it.action })
        assertEquals(submit.id.toString(), pending.last().actionId)
        assertEquals(submit.deviceTime.toString(), pending.last().deviceTime)
        val sent = mutableListOf<String>()
        send { request ->
            sent += request.method
            if (request.method == "PUT") {
                assertEquals("2", request.version)
                assertEquals(correction.id.toString(), request.body.fieldText("changeId"))
                assertEquals("2", request.body.fieldText("hours"))
                assertEquals(setOf(a.customName), request.names())
                report(3, listOf(a))
            } else {
                assertEquals("3", request.version)
                assertEquals(submit.id.toString(), request.body.fieldText("changeId"))
                report(4, listOf(a), "submitted")
            }
        }
        assertEquals(listOf("PUT", "POST"), sent)
        assertTrue(store.pendingActions().isEmpty())
    }

    @Test
    fun keepingCompleteOfficeDraftRetriesOnlyTheOriginalSubmission() = runBlocking {
        val submit = interruptAfterSave()
        send(report(2, listOf(c))) { throw FieldHttpFailure(409, "version-conflict") }
        val review = requireNotNull(store.repairReview(id.toString(), profile))
        store.confirmRepairReview(review, profile, action())
        val pending = store.pendingActions().single()
        assertEquals(ReportAction.SUBMIT, pending.action)
        assertEquals(listOf(c), pending.snapshot().lines)
        send { request ->
            assertEquals("POST", request.method)
            assertEquals("2", request.version)
            assertEquals(submit.id.toString(), request.body.fieldText("changeId"))
            report(3, listOf(c), "submitted")
        }
        assertTrue(store.pendingActions().isEmpty())
    }

    @Test
    fun lostCreateResponseDoesNotAuthorizeOverwriteOfLaterWebEdit() = runBlocking {
        val create = action()
        val local = store.create(id, input, create)
        assertTrue(runCatching { send { throw IOException("Потерян ответ") } }.exceptionOrNull() is IOException)
        store.edit(id, local.report.revision, input.copy(lines = listOf(a, b)), action())
        val web = report(2, listOf(a, c))
        var sent = 0
        send(web) { request ->
            if (++sent == 1) {
                assertEquals(create.id.toString(), request.body.fieldText("changeId"))
                assertEquals(setOf(a.customName), request.names())
                buildJsonObject {
                    web.forEach { (key, value) -> put(key, value) }
                    put("replayed", true)
                    put("appliedVersion", "1")
                }
            } else {
                assertEquals("1", request.version)
                throw FieldHttpFailure(409, "version-conflict")
            }
        }
        assertEquals(2, sent)
        val review = requireNotNull(store.repairReview(id.toString(), profile))
        val keepMine = review.lineChoices.filter { it.lineId == b.id }.toSet()
        store.confirmRepairReview(review, profile, action(), keepMine)
        send { request ->
            assertEquals("2", request.version)
            assertEquals(setOf(a.customName, b.customName, c.customName), request.names())
            report(3, listOf(a, b, c))
        }
        assertTrue(store.pendingActions().isEmpty())
    }

    @Test
    fun resolvesCollisionUsingOfficeIdAndKeepsOriginalSubmit() = runBlocking {
        val remote = UUID.randomUUID()
        val submit = action()
        val draft = store.create(id, input, action())
        store.submit(id, draft.report.revision, submit)
        send(report(1, listOf(c), target = remote)) {
            val details = buildJsonObject { put("existingId", remote.toString()) }
            throw FieldHttpFailure(409, "report-key-taken", details.bytes())
        }
        val review = requireNotNull(store.repairReview(id.toString(), profile))
        val keepMine = review.lineChoices.filter { it.lineId == a.id }.toSet()
        store.confirmRepairReview(review, profile, action(), keepMine)
        val sent = mutableListOf<String>()
        send { request ->
            sent += request.path
            if (request.method == "PUT") {
                assertEquals("1", request.version)
                assertEquals(setOf(a.customName, c.customName), request.names())
                report(2, listOf(c, a), target = remote)
            } else {
                assertEquals(submit.id.toString(), request.body.fieldText("changeId"))
                assertEquals("2", request.version)
                report(3, listOf(c, a), "submitted", remote)
            }
        }
        val officePath = "$FIELD_NON_PROJECT_REPORTS/$remote"
        assertEquals(listOf(officePath, "$officePath/submit"), sent)
        assertTrue(store.pendingActions().isEmpty())
        store.reconcileReports(profile)
        val result = store.reports().single()
        assertEquals(ReportStatus.SUBMITTED, result.report.status)
        assertEquals(2, result.lines.size)
        assertEquals(remote.toString(), delivery.state(result.report.id).remoteId)
    }

    @Test
    fun canCompareReturnedReportSavedWithoutSubmitting() = runBlocking {
        delivery.refreshRepairSource(report(1, listOf(a), "returned"))
        store.reconcileReports(profile)
        val prior = requireNotNull(store.report(id))
        store.edit(id, prior.report.revision, input.copy(lines = listOf(a, b)), action())
        send(report(2, listOf(a, c), "returned")) { throw FieldHttpFailure(409, "version-conflict") }
        val review = requireNotNull(store.repairReview(id.toString(), profile))
        store.confirmRepairReview(review, profile, action())
        send { request ->
            assertEquals("2", request.version)
            assertEquals(setOf(a.customName, b.customName, c.customName), request.names())
            report(3, listOf(a, b, c), "returned")
        }
        assertTrue(store.pendingActions().isEmpty())
    }

    @Test
    fun canCorrectRejectedAcceptedRepairAndRetainTheAcceptedBase() = runBlocking {
        delivery.refreshRepairSource(report(1, listOf(a), "accepted"))
        store.reconcileReports(profile)
        val accepted = requireNotNull(store.report(id))
        val added = WorkLine(UUID.randomUUID().toString(), workTypeId = UUID.randomUUID().toString(),
            unitId = UUID.randomUUID().toString(), volume = "1")
        val first = store.repairAccepted(accepted.copy(report = accepted.report.copy(hours = "3"),
            lines = listOf(a, added)), action())
        assertTrue(runCatching { store.repairAccepted(first, action()) }.isFailure)
        assertTrue(runCatching { send { throw IOException("Связь потеряна") } }.exceptionOrNull() is IOException)
        assertFalse(delivery.state(id.toString()).canCorrectRejection)
        assertTrue(runCatching { store.repairAccepted(first, action()) }.isFailure)

        send { throw FieldHttpFailure(400, "invalid-request") }
        val refusal = delivery.state(id.toString())
        assertTrue(refusal.canCorrectRejection)
        assertEquals(ReportStatus.ACCEPTED, requireNotNull(store.report(id)).report.status)
        val second = store.repairAccepted(first.copy(lines = listOf(a, b)), action())
        assertEquals(accepted.lines, second.repairBase)
        assertEquals("2", second.repairBaseHeader?.hours)
        send { throw FieldHttpFailure(400, "assignment-link-invalid") }
        assertTrue(delivery.state(id.toString()).canCorrectRejection)

        val correction = action()
        store.repairAccepted(second.copy(lines = listOf(a, c)), correction)
        val sent = mutableListOf<FieldOutboxRequest>()
        send { request ->
            sent += request
            report(2, listOf(a, c), "submitted")
        }
        val request = sent.single()
        assertEquals(path, request.path)
        assertEquals("1", request.version)
        assertEquals(correction.id.toString(), request.body.fieldText("changeId"))
        assertEquals(setOf(a.customName, c.customName), request.names())
        assertEquals("3", request.body.fieldText("hours"))
        assertTrue(store.pendingActions().isEmpty())
        assertNull(delivery.state(id.toString()).refusal)
        store.reconcileReports(profile)
        assertEquals(ReportStatus.SUBMITTED, requireNotNull(store.report(id)).report.status)
    }

    @Test
    fun rejectedAcceptedRepairStillComparesConcurrentChanges() = runBlocking {
        delivery.refreshRepairSource(report(1, listOf(a), "accepted"))
        store.reconcileReports(profile)
        val original = requireNotNull(store.report(id))
        val refused = store.repairAccepted(original.copy(lines = listOf(a, work("Ошибка"))), action())
        send { throw FieldHttpFailure(400, "invalid-request") }
        store.repairAccepted(refused.copy(lines = listOf(a, b)), action())
        send(report(2, listOf(a, c), "submitted")) { throw FieldHttpFailure(409, "version-conflict") }
        assertFalse(delivery.state(id.toString()).canCorrectRejection)
        val review = requireNotNull(store.repairReview(id.toString(), profile))
        assertEquals(setOf(a, b, c), review.merged.toSet())
        store.confirmRepairReview(review, profile, action())
        send { request ->
            assertEquals("2", request.version)
            assertEquals(setOf(a.customName, b.customName, c.customName), request.names())
            report(3, listOf(a, b, c), "submitted")
        }
        assertTrue(store.pendingActions().isEmpty())
    }

    @Test
    fun validatesCatalogVolumeAgainstWorkLimit() {
        val line = WorkLine(UUID.randomUUID().toString(), workTypeId = "work", unitId = "pcs")
        assertNull(listOf(line.copy(volume = "99999999999999")).nonProjectLineError())
        assertNotNull(listOf(line.copy(volume = "100000000000000")).nonProjectLineError())
    }

    @Test
    fun correctsRejectedCreateBeforeOriginalSubmission() = runBlocking {
        val created = store.create(id, input, action())
        val submit = action()
        val submitted = store.submit(id, created.report.revision, submit)
        send { throw FieldHttpFailure(400, "invalid-request") }
        val correction = action()
        store.edit(id, submitted.report.revision, input.copy(lines = listOf(b)), correction)
        val sent = mutableListOf<String>()
        send { request ->
            sent += request.path
            if (request.method == "PUT") {
                assertEquals(correction.id.toString(), request.body.fieldText("changeId"))
                assertEquals("0", request.version)
                assertEquals(setOf(b.customName), request.names())
                report(1, listOf(b))
            } else {
                assertEquals(submit.id.toString(), request.body.fieldText("changeId"))
                assertEquals("1", request.version)
                report(2, listOf(b), "submitted")
            }
        }
        assertEquals(listOf(path, "$path/submit"), sent)
        assertTrue(store.pendingActions().isEmpty())
    }
}
