package ru.bimhouse.crg.field.entry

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
import ru.bimhouse.crg.field.join.FieldHttpFailure
import java.time.Instant
import java.time.LocalDate
import java.time.ZoneId
import java.util.UUID

class NonProjectRecoveryTest {
    private val context = InstrumentationRegistry.getInstrumentation().targetContext
    private val owner = ReportOwner("work65-recovery", UUID.randomUUID())
    private val db = OfflineDatabase.open(context, owner)
    private val store = OfflineReportStore(db)
    private val delivery = FieldDeliveryStore(db)
    private val zone = ZoneId.of("Asia/Vladivostok")
    private val profile = FieldSession(owner, "Work", "", zone, emptyList(), emptyList(), emptyList())
    private val day = LocalDate.parse("2026-12-13")
    private val id = UUID.randomUUID()
    private val line = WorkLine(UUID.randomUUID().toString(), customName = "Склад")
    private val input = ReportInput(ReportPlacement(zone, nonProject = true), day, hours = "2", lines = listOf(line))

    @After
    fun cleanUp() {
        store.close()
        context.deleteDatabase(owner.databaseName())
    }

    private fun action() = LocalAction(UUID.randomUUID(), Instant.parse("2026-12-13T04:30:00Z"))

    private fun report(target: UUID, version: Int, status: String, empty: Boolean = false) = buildJsonObject {
        put("id", target.toString())
        put("date", day.toString())
        put("shift", "day")
        put("isNonProject", true)
        put("status", status)
        if (!empty) put("hours", 2)
        if (status != "draft") put("submittedAt", "2026-12-13T04:00:00Z")
        put("seq", version)
        put("version", version.toString())
        put("lines", JsonArray(if (empty) emptyList() else listOf(buildJsonObject {
            put("id", line.id)
            put("description", line.customName)
        })))
    }

    private fun JsonObject.bytes() = toString().encodeToByteArray()

    @Test
    fun restoresWebAssignmentProofAfterOfficeDeletesEditedLine() = runBlocking {
        restoreWebAssignment(proofBeforeEdit = false)
    }

    @Test
    fun keepsProofSavedOfflineWhenAssignmentIsCancelledBeforeReview() = runBlocking {
        restoreWebAssignment(proofBeforeEdit = true)
    }

    @Test
    fun keepsCancelledAssignmentProofAcrossTwoConsecutiveReviews() = runBlocking {
        restoreWebAssignment(proofBeforeEdit = true, twoConflicts = true)
    }

    @Test
    fun restoresCancelledAssignmentFactWithoutAnUnconfirmedLinkAfterReview() = runBlocking {
        restoreWebAssignment(proofBeforeEdit = false, cancelledWithoutProof = true)
    }

    private suspend fun restoreWebAssignment(
        proofBeforeEdit: Boolean, twoConflicts: Boolean = false, cancelledWithoutProof: Boolean = false,
    ) {
        val task = NonProjectAssignment(UUID.randomUUID().toString(), "Кабель", "cable", "m", true, "day-proof")
        val rowId = UUID.randomUUID().toString()
        val path = "$FIELD_NON_PROJECT_REPORTS/$id"
        fun office(version: Int, volume: Int, linked: Boolean = true): JsonObject = buildJsonObject {
            val base = report(id, version, "draft")
            base.forEach { (key, value) -> put(key, value) }
            put("lines", JsonArray(base.getValue("lines").jsonArray + buildJsonObject {
                put("id", rowId)
                put("workTypeId", task.workTypeId)
                put("unitId", task.unitId)
                if (linked) put("dailyAssignmentId", task.id)
                put("volume", volume)
            }))
        }
        val sync = NonProjectSync(db)
        suspend fun receive(active: Boolean) {
            val assignment = if (active) task else task.copy(canTransfer = false, assignmentProof = null)
            sync.receive(true, "device", { url ->
                if (url.startsWith(FIELD_NON_PROJECT_REPORTS))
                    fieldSyncJson.encodeToString(FieldReportPage(emptyList(), emptyList(), 0, false)).encodeToByteArray()
                else fieldSyncJson.encodeToString(NonProjectAssignmentSnapshot(day.toString(), listOf(assignment)))
                    .encodeToByteArray()
            }, { true })
        }

        delivery.refreshRepairSource(office(1, 1))
        store.reconcileReports(profile)
        val downloaded = requireNotNull(store.report(id))
        val row = downloaded.lines.single { it.id == rowId }
        assertNull(row.assignmentProof)
        if (proofBeforeEdit || cancelledWithoutProof) receive(active = proofBeforeEdit)
        val edited = store.edit(id, downloaded.report.revision, input.copy(lines = listOf(line, row.copy(volume = "3"))), action())
        if (proofBeforeEdit) {
            assertEquals("day-proof", edited.lines.single { it.id == rowId }.assignmentProof)
            receive(active = false)
        }
        suspend fun conflict(seen: String, latest: JsonObject) {
            FieldOutbox(delivery, get = { assertEquals(path, it); latest.bytes() }, nonProjectReports = true, send = {
                assertEquals(seen, it.version)
                throw FieldHttpFailure(409, "version-conflict")
            }).deliver()
        }
        val officeHours = if (twoConflicts) 4 else 2
        fun changedHours(body: JsonObject) = buildJsonObject {
            body.forEach { (key, value) -> put(key, value) }
            put("hours", officeHours)
        }
        if (twoConflicts) {
            conflict("1", changedHours(office(2, 1)))
            val first = requireNotNull(store.repairReview(id.toString(), profile))
            assertTrue(first.lineChoices.isEmpty())
            store.confirmRepairReview(first, profile, action())
            val queued = store.pendingActions().single().snapshot()
            assertEquals("4", queued.report.hours)
            assertEquals("day-proof", queued.lines.single { it.id == rowId }.assignmentProof)
        }
        val officeVersion = if (twoConflicts) 3 else 2
        conflict((officeVersion - 1).toString(), changedHours(report(id, officeVersion, "draft")))
        if (!proofBeforeEdit && !cancelledWithoutProof) receive(active = true)
        val review = requireNotNull(store.repairReview(id.toString(), profile))
        val restore = review.lineChoices.single { it.lineId == rowId }
        val correction = action()
        if (cancelledWithoutProof) {
            val before = store.pendingActions()
            val error = runCatching { store.confirmRepairReview(review, profile, correction, selected = setOf(restore)) }.exceptionOrNull()
            assertTrue(error?.message.orEmpty().contains("Связь с заданием больше не подтверждена"))
            assertEquals(before, store.pendingActions())
            assertEquals("version-conflict", delivery.state(id.toString()).refusal)
        }
        val fixes = NonProjectReviewFixes(detach = setOf(rowId).takeIf { cancelledWithoutProof }.orEmpty())
        store.confirmRepairReview(review, profile, correction, selected = setOf(restore), fixes = fixes)
        val restored = store.pendingActions().single().snapshot().lines.single { it.id == rowId }
        val expectedProof = "day-proof".takeUnless { cancelledWithoutProof }
        assertEquals(expectedProof, restored.assignmentProof)
        assertEquals("3", restored.volume)

        // Отмена и перезапуск после выбора не должны менять уже записанную операцию.
        receive(active = false)
        store.close()
        val reopened = OfflineDatabase.open(context, owner)
        OfflineReportStore(reopened).use { fresh ->
            val calls = mutableListOf<String>()
            FieldOutbox(FieldDeliveryStore(reopened), get = { error(it) }, nonProjectReports = true, send = { request ->
                calls += request.path
                assertEquals(officeVersion.toString(), request.version)
                assertEquals(officeHours.toString(), request.body.fieldText("hours"))
                assertEquals(correction.id.toString(), request.body.fieldText("changeId"))
                val sent = request.body.getValue("lines").jsonArray.map { it.jsonObject }
                assertEquals(2, sent.size)
                assertNull(sent.single { it.fieldText("id") == line.id }.fieldText("assignmentProof"))
                val linked = sent.single { it.fieldText("id") == rowId }
                assertEquals(task.id.takeUnless { cancelledWithoutProof }, linked.fieldText("dailyAssignmentId"))
                assertEquals("3", linked.fieldText("volume"))
                assertEquals(expectedProof, linked.fieldText("assignmentProof"))
                changedHours(office(officeVersion + 1, 3, linked = !cancelledWithoutProof)).bytes()
            }).deliver()
            assertEquals(listOf(path), calls)
            assertTrue(fresh.pendingActions().isEmpty())
            fresh.reconcileReports(profile)
            assertEquals(expectedProof, fresh.report(id)?.lines?.single { it.id == rowId }?.assignmentProof)
        }
    }

    @Test
    fun replacingHistoricalUnitDetachesAssignmentAndClearsVolumeBeforeDelivery() = runBlocking {
        replaceHistoricalUnit(archived = false, linked = true)
    }

    @Test
    fun replacingHistoricalUnitUsesSavedServerUnitEvenWhenWorkTypeIsArchived() = runBlocking {
        replaceHistoricalUnit(archived = true, linked = false)
    }

    private suspend fun replaceHistoricalUnit(archived: Boolean, linked: Boolean) {
        val cable = EntryWork("cable", "Кабель", "pcs")
        val currentProfile = if (archived) profile else profile.copy(works = listOf(cable))
        val rowId = UUID.randomUUID().toString()
        val taskId = UUID.randomUUID().toString()
        val path = "$FIELD_NON_PROJECT_REPORTS/$id"

        fun office(version: Int, unit: String, linked: Boolean, volume: Int? = null) = buildJsonObject {
            report(id, version, "draft").forEach { (key, value) -> put(key, value) }
            put("lines", JsonArray(listOf(buildJsonObject {
                put("id", rowId)
                put("workTypeId", cable.id)
                put("unitId", unit)
                if (linked) put("dailyAssignmentId", taskId)
                if (volume != null) put("volume", volume)
            })))
        }

        delivery.refreshRepairSource(office(1, "m", linked, 1))
        store.reconcileReports(currentProfile)
        val downloaded = requireNotNull(store.report(id))
        val row = downloaded.lines.single().copy(volume = "3", assignmentProof = "issued-for-m".takeIf { linked }, comment = "Проверено")
        store.edit(id, downloaded.report.revision, input.copy(lines = listOf(row)), action())
        val changed = office(2, cable.unitId, false, 5)
        FieldOutbox(delivery, get = { assertEquals(path, it); changed.bytes() }, nonProjectReports = true, send = {
            assertEquals("1", it.version)
            throw FieldHttpFailure(409, "version-conflict")
        }).deliver()

        val review = requireNotNull(store.repairReview(id.toString(), currentProfile))
        val workField = if (linked) RepairLineField.ASSIGNED_WORK else RepairLineField.WORK
        val choice = review.lineChoices.single { it.lineId == rowId && it.field == workField }
        val selected = setOf(choice)
        val error = runCatching { store.confirmRepairReview(review, currentProfile, action(), selected = selected) }.exceptionOrNull()
        assertTrue(error?.message.orEmpty().contains("Единица работы"))
        store.confirmRepairReview(review, currentProfile, action(), selected = selected,
            fixes = NonProjectReviewFixes(changeUnit = setOf(rowId)))
        val queued = store.pendingActions().single().snapshot().lines.single()
        assertEquals(cable.unitId, queued.unitId)
        assertEquals("Проверено", queued.comment)
        assertNull(queued.volume)
        assertNull(queued.dailyAssignmentId)
        assertNull(queued.assignmentProof)

        FieldOutbox(delivery, get = { error(it) }, nonProjectReports = true, send = { request ->
            assertEquals("2", request.version)
            val sent = request.body.getValue("lines").jsonArray.single().jsonObject
            assertEquals(rowId, sent.fieldText("id"))
            assertEquals(cable.unitId, sent.fieldText("unitId"))
            assertNull(sent.fieldText("volume"))
            assertNull(sent.fieldText("dailyAssignmentId"))
            assertNull(sent.fieldText("assignmentProof"))
            office(3, cable.unitId, false).bytes()
        }).deliver()
        assertTrue(store.pendingActions().isEmpty())
    }

    @Test
    fun restoresOnlyMatchingActiveProofForOriginalDateAndPreservesSavedProof() = runBlocking {
        val saved = store.create(id, input, action()).report
        val task = NonProjectAssignment("task", "Склад", canTransfer = true, assignmentProof = "current")
        val snapshot = NonProjectAssignmentSnapshot(day.toString(), listOf(
            task, task.copy(id = "cancelled", canTransfer = false),
            task.copy(id = "catalog", workTypeId = "cable", unitId = "m"),
        ))
        db.syncDao().saveReferences(listOf(CachedReference("nonproject-assignments", false, saved.date,
            fieldSyncJson.encodeToString(snapshot))))
        val linked = line.copy(dailyAssignmentId = task.id)
        suspend fun proof(row: WorkLine) = db.withNonProjectProofs(saved, listOf(row)).single().assignmentProof
        assertEquals("current", proof(linked))
        assertEquals("saved", proof(linked.copy(assignmentProof = "saved")))
        assertNull(proof(linked.copy(customName = "Другая работа")))
        assertNull(proof(linked.copy(dailyAssignmentId = "cancelled")))
        assertNull(proof(linked.copy(dailyAssignmentId = "unknown")))
        val catalog = linked.copy(dailyAssignmentId = "catalog", customName = null, workTypeId = "cable", unitId = "m")
        assertNull(proof(catalog.copy(unitId = "pcs")))
        assertNull(proof(catalog.copy(workTypeId = "other")))
        assertNull(db.withNonProjectProofs(saved.copy(date = "2026-12-14"), listOf(linked)).single().assignmentProof)
        assertEquals(listOf(linked), db.withNonProjectProofs(saved, listOf(linked), listOf(linked)))
    }

    @Test
    fun explicitlyRestoresDeletedWorkFromPendingSubmissionOnKeyCollision() = runBlocking {
        restoreSubmissionAfterCollision(rejected = false)
    }

    @Test
    fun preservesSubmissionWhenEmptyCorrectionAfterRejectionHitsKeyCollision() = runBlocking {
        restoreSubmissionAfterCollision(rejected = true)
    }

    private suspend fun restoreSubmissionAfterCollision(rejected: Boolean) {
        val target = UUID.randomUUID()
        val path = "$FIELD_NON_PROJECT_REPORTS/$target"
        val submission = action()
        val archived = WorkLine(UUID.randomUUID().toString(), workTypeId = "archived", unitId = "unit")
        val submittedLines = if (rejected) listOf(line, archived) else listOf(line)
        val draft = store.create(id, input.copy(lines = submittedLines), action())
        val submitted = store.submit(id, draft.report.revision, submission)
        if (rejected) {
            FieldOutbox(delivery, get = { error(it) }, nonProjectReports = true, send = {
                assertEquals(2, it.body.getValue("lines").jsonArray.size)
                throw FieldHttpFailure(400, "invalid-request")
            }).deliver()
            assertTrue(delivery.state(id.toString()).canCorrectRejection)
        }
        val correction = action()
        store.edit(id, submitted.report.revision, input.copy(lines = emptyList()), correction)
        FieldOutbox(delivery, get = {
            assertEquals(path, it)
            report(target, 1, "draft", empty = true).bytes()
        }, nonProjectReports = true, send = {
            if (rejected) {
                assertEquals(correction.id.toString(), it.body.fieldText("changeId"))
                assertTrue(it.body.getValue("lines").jsonArray.isEmpty())
            }
            throw FieldHttpFailure(409, "report-key-taken", buildJsonObject { put("existingId", target.toString()) }.bytes())
        }).deliver()
        val review = requireNotNull(store.repairReview(id.toString(), profile))
        assertTrue(review.restoreSubmission)
        assertTrue(review.merged.isEmpty())
        assertEquals(submittedLines, review.choiceLines)
        if (rejected) {
            val empty = review.queue.last { it.action == ReportAction.EDIT }.snapshotJson
            val legacy = review.copy(queue = review.queue.map {
                if (it.action == ReportAction.SUBMIT) it.copy(snapshotJson = empty) else it
            })
            assertEquals(submittedLines, legacy.choiceLines)
            assertEquals(submittedLines, review.queue.last().snapshot().lines)
        }
        assertTrue(review.chooseHours)
        assertEquals("2", review.localHours)
        assertEquals("Добавьте хотя бы одну работу.", review.requiredLineError(review.merged, profile, review.localHours))
        assertTrue(runCatching { store.confirmRepairReview(review, profile, action(), takeLocalHours = true) }.isFailure)
        val restore = review.lineChoices.single { it.lineId == line.id }
        assertEquals(listOf(line), applyRepairLineChoices(review, setOf(restore)))
        store.confirmRepairReview(review, profile, action(), selected = setOf(restore), takeLocalHours = true)
        val sent = mutableListOf<String>()
        FieldOutbox(delivery, get = { error(it) }, nonProjectReports = true, send = { request ->
            sent += request.path
            if (request.method == "PUT") {
                assertEquals("1", request.version)
                assertEquals("2", request.body.fieldText("hours"))
                assertEquals(line.id, request.body.getValue("lines").jsonArray.single().jsonObject.fieldText("id"))
                report(target, 2, "draft").bytes()
            } else {
                assertEquals("2", request.version)
                assertEquals(submission.id.toString(), request.body.fieldText("changeId"))
                assertEquals(submission.deviceTime.toString(), request.body.fieldText("deviceTime"))
                report(target, 3, "submitted").bytes()
            }
        }).deliver()
        assertEquals(listOf(path, "$path/submit"), sent)
        assertTrue(store.pendingActions().isEmpty())
    }

    @Test
    fun keepsOriginalShiftAndPendingSubmissionWhenOfficeMovesDraft() = runBlocking {
        delivery.refreshRepairSource(report(id, 1, "draft"))
        store.reconcileReports(profile)
        val edited = store.edit(id, requireNotNull(store.report(id)).report.revision, input.copy(hours = "3"), action())
        val submit = action()
        store.submit(id, edited.report.revision, submit)
        val unfinished = NonProjectDraft(day.toString(), Shift.DAY, "4", listOf(line.copy(customName = "Ещё правлю")))
        store.persistNonProjectDraft(unfinished)
        val moved = buildJsonObject {
            report(id, 2, "draft").forEach { (key, value) -> put(key, value) }
            put("shift", "night")
        }
        FieldOutbox(delivery, get = { moved.bytes() }, nonProjectReports = true, send = {
            assertEquals("1", it.version)
            throw FieldHttpFailure(409, "version-conflict")
        }).deliver()
        val review = requireNotNull(store.repairReview(id.toString(), profile))
        assertEquals(Shift.NIGHT, review.movedTo?.shift)
        assertEquals(listOf(line), review.merged)
        assertEquals("3", review.hours)
        assertEquals(review.queue, store.pendingActions())
        val copy = action()
        val draft = requireNotNull(store.confirmRepairReview(review, profile, copy))
        val queued = store.pendingActions()
        assertEquals(listOf(ReportAction.CREATE, ReportAction.SUBMIT), queued.map { it.action })
        assertEquals(copy.id.toString(), queued.first().actionId)
        assertEquals(submit.id.toString(), queued.last().actionId)
        val newLine = queued.first().snapshot().lines.single()
        assertTrue(newLine.id != line.id)
        assertEquals(line.customName, newLine.customName)
        assertEquals("4", draft.hours)
        assertEquals(newLine.id, draft.lines.single().id)
        assertEquals("Ещё правлю", draft.lines.single().customName)
        val target = UUID.fromString(delivery.state(id.toString()).remoteId)
        assertTrue(target != id)
        store.close()
        val reopened = OfflineDatabase.open(context, owner)
        OfflineReportStore(reopened).use { fresh ->
            val received = mutableListOf<String>()
            FieldOutbox(FieldDeliveryStore(reopened), get = { error(it) }, nonProjectReports = true, send = { request ->
                received += request.path
                val writing = request.method == "PUT"
                if (writing) {
                    assertEquals("0", request.version)
                    assertEquals("3", request.body.fieldText("hours"))
                    assertEquals(newLine.id, request.body.getValue("lines").jsonArray.single().jsonObject.fieldText("id"))
                } else {
                    assertEquals("3", request.version)
                    assertEquals(submit.id.toString(), request.body.fieldText("changeId"))
                }
                buildJsonObject {
                    report(target, if (writing) 3 else 4, if (writing) "draft" else "submitted")
                        .forEach { (key, value) -> put(key, value) }
                    put("hours", 3)
                    put("lines", JsonArray(listOf(buildJsonObject {
                        put("id", newLine.id)
                        put("description", newLine.customName)
                    })))
                }.bytes()
            }).deliver()
            val path = "$FIELD_NON_PROJECT_REPORTS/$target"
            assertEquals(listOf(path, "$path/submit"), received)
            fresh.reconcileReports(profile)
            assertEquals(draft, fresh.nonProjectDrafts().single())
            assertTrue(fresh.pendingActions().isEmpty())
            assertEquals("2", fresh.nonProjectReport(day.toString(), Shift.NIGHT)?.report?.hours)
            fresh.discardNonProjectDraft(draft.key, profile)
            assertEquals("3", fresh.nonProjectReport(day.toString(), Shift.DAY)?.report?.hours)
            assertEquals(2, fresh.reports().size)
            assertEquals(moved, fresh.remoteReport(id.toString()))
        }
    }

    @Test
    fun acceptsMatchingEditWithoutSubmitAndRetainsLaterInputAcrossRestart() = runBlocking {
        delivery.refreshRepairSource(buildJsonObject {
            report(id, 1, "draft").forEach { (key, value) -> put(key, value) }
            put("hours", 1)
        })
        store.reconcileReports(profile)
        store.edit(id, requireNotNull(store.report(id)).report.revision, input, action())
        val draft = NonProjectDraft(day.toString(), Shift.DAY, "3", listOf(line))
        store.persistNonProjectDraft(draft)
        FieldOutbox(delivery, get = { report(id, 2, "accepted").bytes() }, nonProjectReports = true,
            send = { throw FieldHttpFailure(409, "version-conflict") }).deliver()
        val review = requireNotNull(store.repairReview(id.toString(), profile))
        assertFalse(review.submitPending)
        assertTrue(review.alreadyAccepted(review.merged, review.hours))
        assertFalse(review.alreadyAccepted(review.merged, "3"))
        store.confirmRepairReview(review, profile, action())
        store.close()
        OfflineReportStore.open(context, owner).use { reopened ->
            reopened.reconcileReports(profile)
            val record = requireNotNull(reopened.report(id)).report
            assertEquals(ReportStatus.ACCEPTED, record.status)
            assertEquals("2", record.hours)
            assertEquals("2026-12-13T04:00:00Z", record.submittedAt)
            assertEquals(draft, reopened.nonProjectDrafts().single())
            assertTrue(reopened.pendingActions().isEmpty())
        }
    }

    @Test
    fun missingOptionalRoutesDoNotBlockSiteReportFeedOrChangePendingRequest() = runBlocking {
        store.create(id, input, action())
        FieldOutbox(delivery, get = { error(it) }, nonProjectReports = true,
            send = { throw FieldHttpFailure(404, null) }).deliver()
        val paused = delivery.state(id.toString())
        assertEquals("nonproject-unavailable", paused.refusal)
        val prepared = requireNotNull(paused.request())
        val sync = NonProjectSync(db)
        val data = FieldSyncStore(db)
        for ((index, missing) in listOf("assignments", "reports").withIndex()) {
            val siteId = UUID.randomUUID().toString()
            val seq = index + 1
            val siteReport = buildJsonObject {
                put("id", siteId)
                put("seq", seq)
                put("version", seq.toString())
                put("status", "returned")
                put("returnComment", "Исправьте объём")
            }
            val reader = FieldReferenceSync(data) { path ->
                when {
                    path.startsWith("/api/field/v1/nonproject/$missing") -> throw FieldHttpFailure(404, null)
                    path.startsWith("/api/field/v1/nonproject/assignments") ->
                        fieldSyncJson.encodeToString(NonProjectAssignmentSnapshot(day.toString(), emptyList())).encodeToByteArray()
                    path.startsWith("$FIELD_REPORTS?since=") ->
                        fieldSyncJson.encodeToString(FieldReportPage(listOf(siteReport), emptyList(), seq.toLong(), false))
                            .encodeToByteArray()
                    else -> error(path)
                }
            }
            val result = reader.receiveReportFeeds(sync, true, "device") { true }
            assertTrue(result.reportsRead)
            assertEquals("nonproject-read-unavailable", result.warning)
            assertEquals(siteReport, data.fieldReport(siteId))
            assertEquals(prepared, delivery.state(id.toString()).request())
        }
        val recovered = FieldReferenceSync(data) { path ->
            if (path.endsWith("assignments"))
                fieldSyncJson.encodeToString(NonProjectAssignmentSnapshot(day.toString(), emptyList())).encodeToByteArray()
            else fieldSyncJson.encodeToString(FieldReportPage(emptyList(), emptyList(), 3L, false)).encodeToByteArray()
        }
        assertNull(recovered.receiveReportFeeds(sync, true, "device") { true }.warning)
        FieldOutbox(delivery, get = { error(it) }, nonProjectReports = true, send = {
            assertEquals(prepared, it)
            report(id, 4, "draft").bytes()
        }).deliver()
        assertTrue(store.pendingActions().isEmpty())
    }

    @Test
    fun doesNotSuppressAccessDenialOrMissingOrdinaryRoute() = runBlocking {
        val sync = NonProjectSync(db)
        for ((capable, status) in listOf(true to 403, false to 404)) {
            val reader = FieldReferenceSync(FieldSyncStore(db)) { throw FieldHttpFailure(status, null) }
            val error = runCatching { reader.receiveReportFeeds(sync, capable, "device") { true } }.exceptionOrNull()
            assertEquals(status, (error as FieldHttpFailure).status)
        }
    }
}
