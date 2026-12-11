package ru.bimhouse.crg.field.entry

import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.put
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import org.junit.After
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import ru.bimhouse.crg.field.join.FieldHttpFailure
import java.io.IOException
import java.time.Instant
import java.time.ZoneId
import java.util.UUID

@RunWith(AndroidJUnit4::class)
class AcceptedRepairStoreTest {
    private val context = InstrumentationRegistry.getInstrumentation().targetContext
    private val owner = ReportOwner("work66-tests", UUID.randomUUID())
    private val reportId = UUID.randomUUID()
    private val site = UUID.randomUUID()
    private val kind = UUID.randomUUID().toString()
    private val unit = UUID.randomUUID().toString()
    private val removed = UUID.randomUUID().toString()
    private val kept = UUID.randomUUID().toString()
    private val addedByOffice = UUID.randomUUID().toString()
    private val photo = UUID.randomUUID().toString()
    private val profile = FieldSession(owner, "Field", "Монтажник", ZoneId.of("UTC"), emptyList(), emptyList(), emptyList())

    @After
    fun cleanup() { context.deleteDatabase(owner.databaseName()) }

    @Test
    fun queuedRepairSurvivesReopenAndKeepsPreparedRequestAfterLostResponse() = runBlocking {
        seed()
        val action = LocalAction(UUID.randomUUID(), Instant.parse("2026-12-09T08:03:00Z"))
        var prepared: FieldOutboxRequest? = null
        open { store, db ->
            val start = requireNotNull(store.report(reportId))
            store.repairAccepted(start.copy(lines = start.lines.filterNot { it.id == removed }), action)
            assertFalse(db.photoDao().hasPending())
            val delivery = FieldDeliveryStore(db)
            val lost = runCatching { FieldOutbox(delivery, { error("Unexpected read") }) {
                prepared = it
                throw IOException("Ответ потерян")
            }.deliver() }.exceptionOrNull()
            assertTrue(lost is IOException)
            assertEquals(action.id.toString(), prepared?.body?.fieldText("changeId"))
            assertEquals(action.deviceTime.toString(), prepared?.body?.fieldText("deviceTime"))
        }
        open { store, db ->
            val pending = store.pendingActions().single().snapshot()
            assertEquals(setOf(removed, kept), pending.repairBase!!.map { it.id }.toSet())
            assertEquals(ReportStatus.ACCEPTED, store.report(reportId)?.report?.status)
            FieldOutbox(FieldDeliveryStore(db), { error("Unexpected read") }) {
                assertEquals(prepared, it)
                assertFalse(it.body["lines"]!!.jsonArray.map { row -> row.jsonObject }.any { row -> row.fieldText("id") == removed })
                reply(2, "submitted", listOf(kept)).toString().encodeToByteArray()
            }.deliver()
            store.reconcileReports(profile)
            assertEquals(ReportStatus.SUBMITTED, store.report(reportId)?.report?.status)
            assertTrue(store.pendingActions().isEmpty())
        }
    }

    @Test
    fun staleRepairRequiresChoiceAndNeverRestoresDeletedLine() = runBlocking {
        seed()
        open { store, db ->
            val start = requireNotNull(store.report(reportId))
            store.repairAccepted(start.copy(lines = start.lines.filterNot { it.id == removed }), action())
            val fresh = reply(2, "submitted", listOf(removed, kept, addedByOffice), hours = 9,
                note = "Офис уточнил часы").toString().encodeToByteArray()
            val outbox = FieldOutbox(FieldDeliveryStore(db), { fresh }) { throw FieldHttpFailure(409, "version-conflict") }
            outbox.deliver()
            val comparison = requireNotNull(store.repairReview(reportId.toString(), profile))
            assertEquals(listOf(kept, addedByOffice), comparison.merged.map { it.id })
            assertEquals(listOf(kept), store.report(reportId)?.lines?.map { it.id })
            val retry = action()
            store.confirmRepairReview(comparison, profile, retry)
            FieldOutbox(FieldDeliveryStore(db), { error("Unexpected read") }) {
                assertEquals("2", it.version)
                assertEquals(retry.id.toString(), it.body.fieldText("changeId"))
                assertEquals("9", it.body.fieldText("hours"))
                assertEquals("Офис уточнил часы", it.body.fieldText("note"))
                assertEquals(listOf(kept, addedByOffice), it.body["lines"]!!.jsonArray.map { row -> row.jsonObject }.map { row -> row.fieldText("id") })
                reply(3, "submitted", listOf(kept, addedByOffice), hours = 9,
                    note = "Офис уточнил часы").toString().encodeToByteArray()
            }.deliver()
            store.reconcileReports(profile)
            assertEquals(ReportStatus.SUBMITTED, store.report(reportId)?.report?.status)
        }
    }

    @Test
    fun confirmingManagerRepairKeepsDeletionAndDoesNotBypassAConcurrentVersion() = runBlocking {
        seed()
        val originalAction = action()
        open { store, db ->
            val start = requireNotNull(store.report(reportId))
            store.repairAccepted(start.copy(lines = start.lines.filterNot { it.id == removed }), originalAction)
            val delivery = FieldDeliveryStore(db)
            val id = reportId.toString()
            FieldOutbox(delivery, { error("Unexpected read") }) { request ->
                assertNull(request.body.fieldText("confirmManagerEdit"))
                throw FieldHttpFailure(409, "manager-report-conflict")
            }.deliver()
            delivery.confirmManagerEdit(id, id)

            val fresh = reply(2, "submitted", listOf(removed, kept, addedByOffice), hours = 10, note = "Поправка офиса")
            var attempts = 0
            FieldOutbox(delivery, {
                assertEquals(1, attempts)
                assertEquals("$FIELD_REPORTS/$id", it)
                fresh.toString().encodeToByteArray()
            }) { request ->
                attempts++
                assertEquals("1", request.version)
                assertEquals(originalAction.id.toString(), request.body.fieldText("changeId"))
                assertEquals("true", request.body.fieldText("confirmManagerEdit"))
                assertEquals(listOf(kept), request.body["lines"]!!.jsonArray.map { it.jsonObject.fieldText("id") })
                throw FieldHttpFailure(409, "version-conflict")
            }.deliver()
            assertEquals(1, attempts)
            assertEquals("version-conflict", delivery.state(id).refusal)

            store.confirmRepairReview(requireNotNull(store.repairReview(id, profile)), profile, action())
            FieldOutbox(delivery, { error("Do not adopt a newer version implicitly") }) { request ->
                assertEquals("2", request.version)
                assertEquals("true", request.body.fieldText("confirmManagerEdit"))
                assertEquals("10", request.body.fieldText("hours"))
                assertEquals("Поправка офиса", request.body.fieldText("note"))
                assertEquals(listOf(kept, addedByOffice), request.body["lines"]!!.jsonArray.map { it.jsonObject.fieldText("id") })
                reply(3, "submitted", listOf(kept, addedByOffice), hours = 10).toString().encodeToByteArray()
            }.deliver()
            store.reconcileReports(profile)
            assertEquals(listOf(kept, addedByOffice), store.report(reportId)?.lines?.map { it.id })
            assertTrue(store.pendingActions().isEmpty())
        }
    }

    @Test
    fun confirmingManagerEditOfSubmittedReportDoesNotRestoreDeletedLine() = runBlocking {
        seed(status = "submitted")
        val edit = action()
        val id = reportId.toString()
        open { store, db ->
            val start = requireNotNull(store.report(reportId))
            assertEquals(ReportStatus.SUBMITTED, start.report.status)
            val input = start.input().copy(lines = start.lines.filterNot { it.id == removed })
            store.edit(reportId, start.report.revision, input, edit)
            assertEquals(start.lines, store.pendingActions().single().snapshot().repairBase)

            val delivery = FieldDeliveryStore(db)
            FieldOutbox(delivery, { error("Initial edit must use the downloaded version") }) { request ->
                assertNull(request.body.fieldText("confirmManagerEdit"))
                throw FieldHttpFailure(409, "manager-report-conflict")
            }.deliver()
            assertEquals(id, delivery.state(id).managerId())
            delivery.confirmManagerEdit(id, id)
        }

        open { store, db ->
            val delivery = FieldDeliveryStore(db)
            FieldOutbox(delivery, { error("Confirmation must not reload the report for merging") }) { request ->
                assertEquals("PUT", request.method)
                assertEquals("$FIELD_REPORTS/$id", request.path)
                assertEquals("1", request.version)
                assertEquals(edit.id.toString(), request.body.fieldText("changeId"))
                assertEquals("true", request.body.fieldText("confirmManagerEdit"))
                assertEquals(listOf(kept), request.body["lines"]!!.jsonArray.map { it.jsonObject.fieldText("id") })
                reply(2, "submitted", listOf(kept)).toString().encodeToByteArray()
            }.deliver()
            store.reconcileReports(profile)
            assertEquals(ReportStatus.SUBMITTED, store.report(reportId)?.report?.status)
            assertEquals(listOf(kept), store.report(reportId)?.lines?.map { it.id })
            assertTrue(store.pendingActions().isEmpty())
        }
    }

    @Test
    fun submittedEditRequiresExplicitReviewAgainstFreshVersionAcrossRestart() = runBlocking {
        seed(status = "submitted")
        val id = reportId.toString()
        open { store, db ->
            val start = requireNotNull(store.report(reportId))
            val first = store.edit(reportId, start.report.revision,
                start.input().copy(lines = start.lines.filterNot { it.id == removed }), action())
            store.edit(reportId, first.report.revision,
                first.input().copy(lines = first.lines.map { it.copy(volume = "17") }), action())
            val delivery = FieldDeliveryStore(db)
            FieldOutbox(delivery, { error("Unexpected read") }) {
                throw FieldHttpFailure(409, "manager-report-conflict")
            }.deliver()
            delivery.confirmManagerEdit(id, id)
            FieldOutbox(delivery, {
                reply(2, "submitted", listOf(removed, kept, addedByOffice), hours = 9).toString().encodeToByteArray()
            }) {
                assertEquals("1", it.version)
                assertEquals("true", it.body.fieldText("confirmManagerEdit"))
                throw FieldHttpFailure(409, "version-conflict")
            }.deliver()
        }
        open { store, db ->
            val delivery = FieldDeliveryStore(db)
            FieldOutbox(delivery, { error("Unexpected read") }) { error("Must wait for explicit review") }.deliver()
            val review = requireNotNull(store.repairReview(id, profile))
            assertEquals(listOf(kept, addedByOffice), review.merged.map { it.id })
            assertEquals("17", review.merged.first().volume)
            val confirmed = action()
            store.confirmRepairReview(review, profile, confirmed)
            val newer = reply(3, "accepted", listOf(removed, kept, addedByOffice), hours = 10)
            FieldOutbox(delivery, { newer.toString().encodeToByteArray() }) {
                assertEquals("2", it.version)
                assertEquals(confirmed.id.toString(), it.body.fieldText("changeId"))
                assertEquals("9", it.body.fieldText("hours"))
                throw FieldHttpFailure(409, "version-conflict")
            }.deliver()
            val second = requireNotNull(store.repairReview(id, profile))
            assertTrue(second.remoteAccepted)
            store.confirmRepairReview(second, profile, action())
            FieldOutbox(delivery, { error("Must use the version reviewed by the installer") }) {
                assertEquals("3", it.version)
                assertEquals("10", it.body.fieldText("hours"))
                assertEquals(listOf(kept, addedByOffice), it.body.getValue("lines").jsonArray.map { row -> row.jsonObject.fieldText("id") })
                reply(4, "submitted", listOf(kept, addedByOffice)).toString().encodeToByteArray()
            }.deliver()
            assertTrue(store.pendingActions().isEmpty())
        }
    }

    @Test
    fun legacySubmittedConflictTransfersOnlySelectedFieldsAndPreservesOfficeChanges() = runBlocking {
        seed(status = "submitted")
        val id = reportId.toString()
        open { store, db ->
            val start = requireNotNull(store.report(reportId))
            val local = start.lines.map { if (it.id == kept) it.copy(volume = "17") else it }
            store.edit(reportId, start.report.revision, start.input().copy(lines = local), action())
            val queued = store.pendingActions().single()
            db.dao().updateAction(queued.copy(snapshotJson = fieldSyncJson.encodeToString(queued.snapshot().copy(repairBase = null))))
            val fresh = reply(2, "submitted", listOf(removed, kept, addedByOffice),
                comments = mapOf(kept to "Комментарий офиса на той же строке", removed to "На другой строке"))
            FieldOutbox(FieldDeliveryStore(db), { fresh.toString().encodeToByteArray() }) { request ->
                assertEquals("1", request.version)
                throw FieldHttpFailure(409, "version-conflict")
            }.deliver()
            assertEquals(queued.actionId, store.pendingActions().single().actionId)
        }
        open { store, db ->
            val review = requireNotNull(store.repairReview(id, profile))
            assertEquals(review.remote, review.merged)
            assertEquals("10", review.merged.single { it.id == kept }.volume)
            val volume = RepairLineChoice(kept, RepairLineField.VOLUME)
            assertTrue(volume in review.lineChoices)
            assertTrue(RepairLineChoice(removed, RepairLineField.COMMENT) in review.lineChoices)
            assertTrue(RepairLineChoice(addedByOffice, RepairLineField.ROW) in review.lineChoices)
            store.confirmRepairReview(review, profile, action(), selected = setOf(volume))
            val newer = reply(3, "submitted", listOf(removed, kept, addedByOffice),
                comments = mapOf(kept to "Офис снова изменил комментарий", removed to "На другой строке"))
            FieldOutbox(FieldDeliveryStore(db), { newer.toString().encodeToByteArray() }) { request ->
                assertEquals("2", request.version)
                val lines = request.body.getValue("lines").jsonArray.map { it.jsonObject }
                assertEquals(listOf(removed, kept, addedByOffice), lines.map { it.fieldText("id") })
                assertEquals("На другой строке", lines.first().fieldText("comment"))
                assertEquals("Комментарий офиса на той же строке", lines[1].fieldText("comment"))
                assertEquals("17", lines[1].fieldText("volume"))
                throw FieldHttpFailure(409, "version-conflict")
            }.deliver()
        }
        open { store, db ->
            val second = requireNotNull(store.repairReview(id, profile))
            assertEquals("3", second.version)
            assertTrue(second.lineChoices.isEmpty())
            assertEquals("17", second.merged.single { it.id == kept }.volume)
            assertEquals("Офис снова изменил комментарий", second.merged.single { it.id == kept }.comment)
            store.confirmRepairReview(second, profile, action())
            FieldOutbox(FieldDeliveryStore(db), { error("Use the confirmed version") }) { request ->
                assertEquals("3", request.version)
                val lines = request.body.getValue("lines").jsonArray.map { it.jsonObject }
                assertEquals("17", lines[1].fieldText("volume"))
                assertEquals("Офис снова изменил комментарий", lines[1].fieldText("comment"))
                reply(4, "submitted", listOf(removed, kept, addedByOffice)).toString().encodeToByteArray()
            }.deliver()
            assertTrue(store.pendingActions().isEmpty())
        }
    }

    @Test
    fun legacyReviewOnlyOffersPhotosWithPendingLocalFilesAndRechecksOnConfirm() = runBlocking {
        val id = reportId.toString()
        val officeRemoved = WorkPhotoDeclaration(UUID.randomUUID().toString(), "Удалено офисом", "stored")
        val officeKept = WorkPhotoDeclaration(UUID.randomUUID().toString(), "Фото из офиса", "stored")
        val removedWithRow = WorkPhotoDeclaration(UUID.randomUUID().toString(), "Фото удалённой строки", "stored")
        val ready = WorkPhotoDeclaration(UUID.randomUUID().toString(), "Готово к отправке")
        val missing = WorkPhotoDeclaration(UUID.randomUUID().toString(), "Нет файла")
        val files = LocalPhotoFiles(context, owner)
        val readyFile = files.photo(ready.id)
        assertTrue(readyFile.parentFile!!.isDirectory || readyFile.parentFile!!.mkdirs())
        readyFile.writeBytes(byteArrayOf(1, 2, 3))
        try {
            open { store, db ->
                val delivery = FieldDeliveryStore(db)
                delivery.refreshRepairSource(reply(1, "submitted", listOf(kept, addedByOffice),
                    photos = mapOf(kept to listOf(officeKept, officeRemoved), addedByOffice to listOf(removedWithRow))))
                store.reconcileReports(profile)
                val start = requireNotNull(store.report(reportId))
                val row = start.lines.single { it.id == kept }
                val restored = start.lines.single { it.id == addedByOffice }
                val edited = row.copy(photos = row.photos + listOf(ready, missing))
                store.edit(reportId, start.report.revision, start.input().copy(lines = listOf(edited, restored)), action())
                db.photoDao().add(QueuedPhoto(ready.id, id, kept))
                db.photoDao().add(QueuedPhoto(missing.id, id, kept))
                val queued = store.pendingActions().single()
                db.dao().updateAction(queued.copy(snapshotJson =
                    fieldSyncJson.encodeToString(queued.snapshot().copy(repairBase = null, repairBaseHeader = null))))
                val fresh = reply(2, "submitted", listOf(kept), photos = mapOf(kept to listOf(officeKept)))
                FieldOutbox(delivery, { fresh.toString().encodeToByteArray() }) {
                    assertEquals("1", it.version)
                    throw FieldHttpFailure(409, "version-conflict")
                }.deliver()
                val review = requireNotNull(store.repairReview(id, profile))
                val addPhoto = RepairLineChoice(kept, RepairLineField.PHOTOS)
                val addRow = RepairLineChoice(addedByOffice, RepairLineField.ROW)
                assertEquals(setOf(addPhoto, addRow), review.lineChoices.toSet())
                assertEquals(listOf(officeKept.id, ready.id), review.local.first().photos.map { it.id })
                assertTrue(review.local.last().photos.isEmpty())
                assertTrue(readyFile.delete())
                val failure = runCatching { store.confirmRepairReview(review, profile, action(), setOf(addPhoto)) }.exceptionOrNull()
                assertTrue(failure is IllegalStateException)
                assertEquals(queued.actionId, store.pendingActions().single().actionId)
                val withoutFile = requireNotNull(store.repairReview(id, profile))
                assertEquals(listOf(addRow), withoutFile.lineChoices)
                readyFile.writeBytes(byteArrayOf(1, 2, 3))
                val current = requireNotNull(store.repairReview(id, profile))
                store.confirmRepairReview(current, profile, action(), setOf(addPhoto, addRow))
                FieldOutbox(delivery, { error("Use the reviewed version") }) { request ->
                    assertEquals("2", request.version)
                    val rows = request.body.getValue("lines").jsonArray.map { it.jsonObject }
                    val ids = rows.first().getValue("photos").jsonArray.map { it.jsonObject.fieldText("id") }
                    assertEquals(listOf(officeKept.id, ready.id), ids)
                    assertNull(rows.last()["photos"])
                    reply(3, "submitted", listOf(kept, addedByOffice),
                        photos = mapOf(kept to listOf(officeKept, ready))).toString().encodeToByteArray()
                }.deliver()
                var uploads = 0
                FieldPhotoOutbox(db, files).deliver { path, file ->
                    uploads++
                    assertEquals("$FIELD_REPORTS/$id/lines/$kept/photos/${ready.id}", path)
                    assertEquals(readyFile, file)
                    """{"state":"stored"}""".encodeToByteArray()
                }
                assertEquals(1, uploads)
                assertFalse(db.photoDao().hasPending())
            }
        } finally {
            readyFile.delete()
        }
    }

    @Test
    fun reviewedEditPreservesOfflineSubmitIdTimeAndOrderAcrossRestart() = runBlocking {
        seed(status = "returned")
        val id = reportId.toString()
        val submit = action()
        val fresh = reply(2, "returned", listOf(removed, kept, addedByOffice), hours = 10,
            comments = mapOf(kept to "Комментарий офиса на той же строке"))
        open { store, db ->
            val original = requireNotNull(store.report(reportId))
            val edited = store.edit(reportId, original.report.revision,
                original.input().copy(lines = listOf(original.lines.single { it.id == kept }.copy(volume = "17"))), action())
            store.submit(reportId, edited.report.revision, submit)
            FieldOutbox(FieldDeliveryStore(db), { fresh.toString().encodeToByteArray() }) {
                assertEquals("PUT", it.method)
                assertEquals("1", it.version)
                throw FieldHttpFailure(409, "version-conflict")
            }.deliver()
            assertEquals(listOf(ReportAction.EDIT, ReportAction.SUBMIT), store.pendingActions().map { it.action })
        }
        open { store, db ->
            val delivery = FieldDeliveryStore(db)
            FieldOutbox(delivery, { error("Office snapshot is cached") }) { error("Must wait for explicit review") }.deliver()
            val originalSubmit = store.pendingActions().last()
            val review = requireNotNull(store.repairReview(id, profile))
            assertTrue(review.submitPending)
            assertEquals(listOf(kept, addedByOffice), review.merged.map { it.id })
            val confirmedEdit = action()
            store.confirmRepairReview(review, profile, confirmedEdit)
            val queued = store.pendingActions()
            assertEquals(listOf(ReportAction.EDIT, ReportAction.SUBMIT), queued.map { it.action })
            assertEquals(confirmedEdit.id.toString(), queued.first().actionId)
            assertEquals(originalSubmit, queued.last())
            var calls = 0
            val afterSubmitConflict = reply(4, "returned", listOf(kept, addedByOffice), hours = 11)
            FieldOutbox(delivery, {
                assertEquals(2, calls)
                afterSubmitConflict.toString().encodeToByteArray()
            }) { request ->
                calls++
                if (calls == 1) {
                    assertEquals("PUT", request.method)
                    assertEquals("2", request.version)
                    assertEquals("10", request.body.fieldText("hours"))
                    val lines = request.body.getValue("lines").jsonArray.map { it.jsonObject }
                    assertEquals(listOf(kept, addedByOffice), lines.map { it.fieldText("id") })
                    assertEquals("17", lines.first().fieldText("volume"))
                    assertEquals("Комментарий офиса на той же строке", lines.first().fieldText("comment"))
                    reply(3, "returned", listOf(kept, addedByOffice), hours = 10).toString().encodeToByteArray()
                } else {
                    assertEquals("POST", request.method)
                    assertEquals("$FIELD_REPORTS/$id/submit", request.path)
                    assertEquals("3", request.version)
                    assertEquals(submit.id.toString(), request.body.fieldText("changeId"))
                    assertEquals(submit.deviceTime.toString(), request.body.fieldText("deviceTime"))
                    throw FieldHttpFailure(409, "version-conflict")
                }
            }.deliver()
            assertEquals(2, calls)
            assertEquals(originalSubmit, store.pendingActions().single())
            FieldOutbox(delivery, { error("Office snapshot is cached") }) { error("Must wait for explicit review") }.deliver()
            val submitReview = requireNotNull(store.repairReview(id, profile))
            assertEquals("4", submitReview.version)
            assertTrue(submitReview.submitPending)
            store.confirmRepairReview(submitReview, profile, action())
            assertEquals(originalSubmit, store.pendingActions().single())
            FieldOutbox(delivery, { error("Use the confirmed submission version") }) { request ->
                assertEquals("POST", request.method)
                assertEquals("$FIELD_REPORTS/$id/submit", request.path)
                assertEquals("4", request.version)
                assertEquals(submit.id.toString(), request.body.fieldText("changeId"))
                assertEquals(submit.deviceTime.toString(), request.body.fieldText("deviceTime"))
                reply(5, "submitted", listOf(kept, addedByOffice), hours = 11).toString().encodeToByteArray()
            }.deliver()
            assertTrue(store.pendingActions().isEmpty())
            store.reconcileReports(profile)
            assertEquals(ReportStatus.SUBMITTED, store.report(reportId)?.report?.status)
        }
    }

    @Test
    fun legacyLineBaseDoesNotTreatMissingOriginalHoursAsNullHours() = runBlocking {
        seed()
        val id = reportId.toString()
        open { store, db ->
            val start = requireNotNull(store.report(reportId))
            store.repairAccepted(start.copy(lines = start.lines.filterNot { it.id == removed }), action())
            val queued = store.pendingActions().single()
            db.dao().updateAction(queued.copy(snapshotJson =
                fieldSyncJson.encodeToString(queued.snapshot().copy(repairBaseHeader = null))))
            val fresh = reply(2, "accepted", listOf(removed, kept), hours = null)
            FieldOutbox(FieldDeliveryStore(db), { fresh.toString().encodeToByteArray() }) {
                throw FieldHttpFailure(409, "version-conflict")
            }.deliver()
            val review = requireNotNull(store.repairReview(id, profile))
            assertNull(review.hours)
            store.confirmRepairReview(review, profile, action())
            assertNull(store.pendingActions().single().snapshot().report.hours)
        }
    }

    @Test
    fun alreadyAcceptedReviewedCompositionNeedsNoRedundantSubmission() = runBlocking {
        seed(status = "draft")
        val id = reportId.toString()
        open { store, db ->
            val original = requireNotNull(store.report(reportId))
            val edited = store.edit(reportId, original.report.revision,
                original.input().copy(lines = original.lines.filterNot { it.id == removed }), action())
            store.submit(reportId, edited.report.revision, action())
            val delivery = FieldDeliveryStore(db)
            val fresh = reply(2, "accepted", listOf(kept))
            FieldOutbox(delivery, { fresh.toString().encodeToByteArray() }) {
                assertEquals("1", it.version)
                throw FieldHttpFailure(409, "version-conflict")
            }.deliver()
            val review = requireNotNull(store.repairReview(id, profile))
            assertTrue(review.alreadyAccepted(review.merged, review.hours))
            assertEquals(2, store.pendingActions().size)
            store.confirmRepairReview(review, profile, action())
            FieldOutbox(delivery, { error("Unexpected read") }) { error("Already accepted by the office") }.deliver()
            assertTrue(store.pendingActions().isEmpty())
            assertEquals(ReportStatus.ACCEPTED, store.report(reportId)?.report?.status)
            assertEquals("2", delivery.state(id).version)
        }
    }

    @Test
    fun rejectsUnmappedWorkAndMaterialBeforePersistingRepair() = runBlocking {
        seed()
        open { store, db ->
            val start = requireNotNull(store.report(reportId))
            val work = WorkLine("custom", volume = "4", unitId = unit, customName = "Своя работа")
            val material = start.lines.last().copy(materials = listOf(WorkMaterial(null, "Кабель")))
            for (row in listOf(work, material)) {
                val draft = start.copy(lines = listOf(row))
                val error = runCatching { store.repairAccepted(draft, action()) }.exceptionOrNull()
                assertEquals("Перед сохранением выберите вид работы и материалы из справочников.", error?.message)
                assertEquals(start, store.report(reportId))
                assertTrue(store.pendingActions().isEmpty())
                assertTrue(db.photoDao().hasPending())
            }
        }
    }

    @Test
    fun mapsAnUnsentRepairFromThePreviousVersionWithoutLosingOtherChanges() = runBlocking {
        seed()
        val originalAction = action()
        val custom = WorkLine(UUID.randomUUID().toString(), volume = "4", unitId = unit, customName = "Своя работа",
            materials = listOf(WorkMaterial(null, "Кабель")))
        open { store, db ->
            val start = requireNotNull(store.report(reportId))
            val keptLine = start.lines.single { it.id == kept }.copy(volume = "17")
            store.repairAccepted(start.copy(lines = listOf(keptLine)), originalAction)
            val queued = store.pendingActions().single()
            // Снимок прежней версии мог содержать несопоставленные позиции.
            val oldSnapshot = queued.snapshot().copy(lines = listOf(keptLine, custom))
            db.dao().updateAction(queued.copy(snapshotJson = fieldSyncJson.encodeToString(oldSnapshot)))
            db.dao().insertLines(listOf(ReportLineRecord(reportId.toString(), 1, custom)))
            val delivery = FieldDeliveryStore(db)
            FieldOutbox(delivery, { error("Unexpected read") }) { error("Unmapped repair must not be sent") }.deliver()
            assertEquals("catalog-mapping-required", delivery.state(reportId.toString()).refusal)
            assertNull(delivery.state(reportId.toString()).request())
        }

        open { store, db ->
            val id = reportId.toString()
            val material = EntryChoice(UUID.randomUUID().toString(), "Кабель из каталога")
            assertTrue(store.mapQueuedRepairCatalogLine(id, custom.id) { it.chooseCatalogWork(EntryWork(kind, "Монтаж", unit), null) })
            assertTrue(store.mapQueuedRepairCatalogLine(id, custom.id) { it.chooseCatalogMaterial(0, material) })
            val healed = store.pendingActions().single()
            assertEquals(originalAction.id.toString(), healed.actionId)
            assertEquals(originalAction.deviceTime.toString(), healed.deviceTime)
            assertEquals(setOf(removed, kept), healed.snapshot().repairBase!!.map { it.id }.toSet())
            assertEquals(listOf(kept, custom.id), store.report(reportId)?.lines?.map { it.id })
            FieldOutbox(FieldDeliveryStore(db), { error("Unexpected read") }) { request ->
                assertEquals("1", request.version)
                assertEquals(originalAction.id.toString(), request.body.fieldText("changeId"))
                val rows = request.body["lines"]!!.jsonArray.map { it.jsonObject }
                assertEquals(listOf(kept, custom.id), rows.map { it.fieldText("id") })
                assertEquals("17", rows.first().fieldText("volume"))
                assertEquals(kind, rows.last().fieldText("workTypeId"))
                assertEquals(material.id, rows.last()["materials"]!!.jsonArray.single().jsonObject.fieldText("nomenclatureId"))
                reply(2, "submitted", listOf(kept, custom.id)).toString().encodeToByteArray()
            }.deliver()
            assertTrue(store.pendingActions().isEmpty())
        }
    }

    @Test
    fun queuedRepairWaitsForConfirmedReopeningAndSendsUnchangedRequest() = runBlocking {
        seed()
        var prepared: FieldOutboxRequest? = null
        open { store, db ->
            val initial = requireNotNull(store.report(reportId))
            store.repairAccepted(initial.copy(lines = initial.lines.filterNot { it.id == removed }), action())
            FieldOutbox(FieldDeliveryStore(db), { error("Unexpected read") }) { request ->
                prepared = request
                throw FieldHttpFailure(409, "period-closed")
            }.deliver()
        }

        open { store, db ->
            val delivery = FieldDeliveryStore(db)
            var reads = 0
            for (closed in listOf(true, null)) {
                FieldOutbox(delivery, {
                    reads++
                    assertEquals("$FIELD_REPORTS/$reportId", it)
                    reply(1, "accepted", listOf(removed, kept), periodClosed = closed).toString().encodeToByteArray()
                }) { error("Do not send without proof of reopening") }.deliver()
                assertEquals("period-closed", delivery.state(reportId.toString()).refusal)
                assertEquals(prepared, delivery.state(reportId.toString()).request())
                assertEquals(listOf(kept), store.pendingActions().single().snapshot().lines.map { it.id })
                assertEquals(ReportStatus.ACCEPTED, store.report(reportId)?.report?.status)
            }
            assertEquals(2, reads)

            FieldOutbox(delivery, {
                assertEquals("$FIELD_REPORTS/$reportId", it)
                reply(1, "accepted", listOf(removed, kept), periodClosed = false).toString().encodeToByteArray()
            }) { request ->
                assertEquals(prepared, request)
                reply(2, "submitted", listOf(kept), periodClosed = false).toString().encodeToByteArray()
            }.deliver()
            store.reconcileReports(profile)
            assertTrue(store.pendingActions().isEmpty())
            assertEquals(ReportStatus.SUBMITTED, store.report(reportId)?.report?.status)
            assertFalse(reportId.toString() in store.knownClosedReports())
        }
    }

    @Test
    fun queuedRepairSurvivesClosedPeriodInDeliveryOnlyModeAndSendsAfterReopening() = runBlocking {
        seed()
        val id = reportId.toString()
        val edit = action()
        var prepared: FieldOutboxRequest? = null
        open { store, db ->
            val initial = requireNotNull(store.report(reportId))
            store.repairAccepted(initial.copy(lines = initial.lines.filterNot { it.id == removed }), edit)
            FieldOutbox(FieldDeliveryStore(db), { error("Initial delivery does not read the report") }) { request ->
                prepared = request
                throw FieldHttpFailure(409, "period-closed")
            }.deliver()
        }

        open { store, db ->
            val delivery = FieldDeliveryStore(db)
            for ((status, reason) in listOf(403 to "forbidden", 404 to "report-not-found")) {
                FieldOutbox(delivery, { throw FieldHttpFailure(status, reason) }) {
                    error("An unrelated read refusal must not retry the edit")
                }.deliver()
                assertEquals("period-closed", delivery.state(id).refusal)
            }
            var attempts = 0
            FieldOutbox(delivery, { throw FieldHttpFailure(403, "device-revoked") }) { request ->
                attempts++
                assertEquals(prepared, request)
                throw FieldHttpFailure(409, "period-closed")
            }.deliver()
            assertEquals(1, attempts)
            assertEquals("period-closed", delivery.state(id).refusal)
            assertEquals(prepared, delivery.state(id).request())
            assertEquals(edit.id.toString(), store.pendingActions().single().actionId)
        }

        open { store, db ->
            val delivery = FieldDeliveryStore(db)
            FieldOutbox(delivery, {
                assertEquals("$FIELD_REPORTS/$id", it)
                throw FieldHttpFailure(403, "device-revoked")
            }) { request ->
                assertEquals(prepared, request)
                assertEquals("PUT", request.method)
                assertEquals("1", request.version)
                assertEquals(edit.deviceTime.toString(), request.body.fieldText("deviceTime"))
                reply(2, "submitted", listOf(kept), periodClosed = false).toString().encodeToByteArray()
            }.deliver()
            store.reconcileReports(profile)
            assertEquals(ReportStatus.SUBMITTED, store.report(reportId)?.report?.status)
            assertEquals(listOf(kept), store.report(reportId)?.lines?.map { it.id })
            assertTrue(store.pendingActions().isEmpty())
        }
    }

    private suspend fun seed(status: String = "accepted") = open { store, db ->
        FieldDeliveryStore(db).refreshRepairSource(reply(1, status, listOf(removed, kept)))
        store.reconcileReports(profile)
        db.photoDao().add(QueuedPhoto(photo, reportId.toString(), removed))
    }

    private fun reply(version: Int, status: String, ids: List<String>, hours: Int? = 8, note: String? = null,
        periodClosed: Boolean? = null, comments: Map<String, String> = emptyMap(),
        photos: Map<String, List<WorkPhotoDeclaration>> = emptyMap()) = buildJsonObject {
        put("id", reportId.toString()); put("constructionId", site.toString())
        put("date", "2026-12-09"); put("shift", "day"); put("hours", hours); put("note", note)
        put("status", status); put("seq", version); put("version", version.toString())
        if (periodClosed != null) put("periodClosed", periodClosed)
        put("lines", JsonArray(ids.map { id -> buildJsonObject {
            put("id", id); put("workTypeId", kind); put("unitId", unit); put("volume", 10)
            comments[id]?.let { put("comment", it) }
            val declared = photos[id] ?: if (id == removed) listOf(WorkPhotoDeclaration(photo, null)) else emptyList()
            if (declared.isNotEmpty()) put("photos", JsonArray(declared.map { attachment -> buildJsonObject {
                put("id", attachment.id); put("state", attachment.state); put("originalName", attachment.originalName)
            } }))
        } }))
    }

    private fun action() = LocalAction(UUID.randomUUID(), Instant.parse("2026-12-09T09:00:00Z"))

    private suspend fun open(block: suspend (OfflineReportStore, OfflineDatabase) -> Unit) {
        val db = OfflineDatabase.open(context, owner)
        OfflineReportStore(db, LocalPhotoFiles(context, owner)).use { block(it, db) }
    }
}
