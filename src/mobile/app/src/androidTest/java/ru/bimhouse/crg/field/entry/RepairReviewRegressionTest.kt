package ru.bimhouse.crg.field.entry

import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.put
import org.junit.After
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import ru.bimhouse.crg.field.join.FieldHttpFailure
import java.time.Instant
import java.time.ZoneId
import java.util.UUID

@RunWith(AndroidJUnit4::class)
class RepairReviewRegressionTest {
    private val context = InstrumentationRegistry.getInstrumentation().targetContext
    private val owner = ReportOwner("work66-review-tests", UUID.randomUUID())
    private val id = UUID.randomUUID()
    private val site = UUID.randomUUID().toString()
    private val oldKind = UUID.randomUUID().toString()
    private val requiredKind = UUID.randomUUID().toString()
    private val unit = UUID.randomUUID().toString()
    private val material = UUID.randomUUID().toString()
    private val rowId = UUID.randomUUID().toString()
    private val otherId = UUID.randomUUID().toString()
    private val works = listOf(EntryWork(oldKind, "Обычная работа", unit),
        EntryWork(requiredKind, "Работа с обязательными реквизитами", unit, requiresPlace = true, requiresMaterial = true))
    private val profile = FieldSession(owner, "Field", "Монтажник", ZoneId.of("UTC"), emptyList(), works, emptyList())

    @After
    fun cleanup() { context.deleteDatabase(owner.databaseName()) }

    @Test
    fun requiredValuesFollowChosenWorkTypeBeforeQueuedSubmission() = runBlocking {
        val old = row(rowId)
        val phone = old.copy(workTypeId = requiredKind)
        val office = old.copy(location = null, materials = emptyList(), comment = "Офис уточнил комментарий")
        val submit = action(8)
        open { store, db ->
            val delivery = FieldDeliveryStore(db)
            delivery.refreshRepairSource(reply(1, "returned", old))
            store.reconcileReports(profile)
            val initial = requireNotNull(store.report(id))
            val saved = store.edit(id, initial.report.revision, initial.input().copy(lines = listOf(phone)), action(7))
            store.submit(id, saved.report.revision, submit)
            FieldOutbox(delivery, { reply(2, "returned", office).bytes() }) { request ->
                assertEquals("PUT", request.method)
                assertEquals("1", request.version)
                throw FieldHttpFailure(409, "version-conflict")
            }.deliver()
        }
        open { store, db ->
            val delivery = FieldDeliveryStore(db)
            val originalSubmit = store.pendingActions().last()
            val review = requireNotNull(store.repairReview(id.toString(), profile))
            assertEquals(office, review.merged.single())
            val group = review.lineChoices.single()
            assertEquals(listOf(RepairLineField.WORK, RepairLineField.PLACE, RepairLineField.MATERIALS), group.fields)
            val resolved = applyRepairLineChoices(review, setOf(group))
            val expected = phone.copy(comment = office.comment)
            assertEquals(listOf(expected), resolved)
            assertNull(review.requiredLineError(resolved, profile))
            store.confirmRepairReview(review, profile, action(9), selected = setOf(group))
            assertEquals(originalSubmit, store.pendingActions().last())
            var calls = 0
            FieldOutbox(delivery, { error("Use the confirmed version") }) { request ->
                calls++
                when (calls) {
                    1 -> {
                        assertEquals("PUT", request.method)
                        assertEquals("2", request.version)
                        val outgoing = request.body.getValue("lines").jsonArray.single().jsonObject
                        assertEquals(requiredKind, outgoing.fieldText("workTypeId"))
                        assertEquals("Ось 3", outgoing.fieldText("location"))
                        assertEquals(material, outgoing.getValue("materials").jsonArray.single().jsonObject.fieldText("nomenclatureId"))
                        assertEquals(office.comment, outgoing.fieldText("comment"))
                        reply(3, "returned", expected).bytes()
                    }
                    2 -> {
                        assertEquals("POST", request.method)
                        assertEquals("$FIELD_REPORTS/$id/submit", request.path)
                        assertEquals("3", request.version)
                        assertEquals(submit.id.toString(), request.body.fieldText("changeId"))
                        assertEquals(submit.deviceTime.toString(), request.body.fieldText("deviceTime"))
                        reply(4, "submitted", expected).bytes()
                    }
                    else -> error("Unexpected delivery")
                }
            }.deliver()
            assertEquals(2, calls)
            assertTrue(store.pendingActions().isEmpty())
        }
    }

    @Test
    fun cannotConfirmAReviewThatWouldQueueMissingRequiredValues() = runBlocking {
        val old = row(rowId).copy(location = null, materials = emptyList())
        val phone = old.copy(workTypeId = requiredKind)
        val office = old.copy(comment = "Офисный комментарий")
        open { store, db ->
            val delivery = FieldDeliveryStore(db)
            delivery.refreshRepairSource(reply(1, "returned", old))
            store.reconcileReports(profile)
            val initial = requireNotNull(store.report(id))
            val saved = store.edit(id, initial.report.revision, initial.input().copy(lines = listOf(phone)), action(7))
            store.submit(id, saved.report.revision, action(8))
            FieldOutbox(delivery, { reply(2, "returned", office).bytes() }) {
                throw FieldHttpFailure(409, "version-conflict")
            }.deliver()
            val previousQueue = store.pendingActions()
            val frozenState = delivery.state(id.toString())
            val review = requireNotNull(store.repairReview(id.toString(), profile))
            assertEquals(office, review.merged.single())
            val selected = setOf(review.lineChoices.single())
            assertNotNull(review.requiredLineError(applyRepairLineChoices(review, selected), profile))
            val error = runCatching { store.confirmRepairReview(review, profile, action(9), selected) }.exceptionOrNull()
            assertTrue(error is IllegalStateException)
            assertTrue(error?.message.orEmpty().contains("Место"))
            assertTrue(error?.message.orEmpty().contains("Материалы"))
            assertEquals(previousQueue, store.pendingActions())
            assertEquals(frozenState, delivery.state(id.toString()))
        }
    }

    @Test
    fun independentEditCanFollowOfficeSubmissionWithAnIncompleteOfficeLine() = runBlocking {
        val original = row(rowId)
        val edited = original.copy(volume = "17")
        val officeOnly = row(otherId).copy(workTypeId = requiredKind, location = null, materials = emptyList())
        val submit = action(8)
        open { store, db ->
            val delivery = FieldDeliveryStore(db)
            delivery.refreshRepairSource(reply(1, "draft", original))
            store.reconcileReports(profile)
            val initial = requireNotNull(store.report(id))
            val saved = store.edit(id, initial.report.revision, initial.input().copy(lines = listOf(edited)), action(7))
            store.submit(id, saved.report.revision, submit)
            FieldOutbox(delivery, { reply(2, "returned", original, officeOnly).bytes() }) { request ->
                assertEquals("PUT", request.method)
                assertEquals("1", request.version)
                throw FieldHttpFailure(409, "version-conflict")
            }.deliver()
            val returned = requireNotNull(store.repairReview(id.toString(), profile))
            assertNotNull(returned.requiredLineError(returned.merged, profile))
        }
        open { store, db ->
            val delivery = FieldDeliveryStore(db)
            val pendingSubmit = store.pendingActions().last()
            // Автоподача допускает пропуски в офисной строке. Локальная подача только подтверждает доставку.
            delivery.refreshRepairSource(reply(3, "submitted", original, officeOnly))
            val review = requireNotNull(store.repairReview(id.toString(), profile))
            assertEquals(ReportStatus.SUBMITTED, review.remoteStatus)
            assertEquals(listOf(edited, officeOnly), review.merged)
            assertTrue(review.lineChoices.isEmpty())
            assertNull(review.requiredLineError(review.merged, profile))
            val invalidEdit = edited.copy(workTypeId = requiredKind, location = null, materials = emptyList())
            assertNotNull(review.requiredLineError(listOf(invalidEdit, officeOnly), profile))
            store.confirmRepairReview(review, profile, action(9))
            assertEquals(pendingSubmit, store.pendingActions().last())

            val requests = mutableListOf<FieldOutboxRequest>()
            FieldOutbox(delivery, { error("Do not adopt a newer version implicitly") }) { request ->
                requests += request
                if (requests.size == 1) {
                    assertEquals("PUT", request.method)
                    assertEquals("3", request.version)
                    val rows = request.body.getValue("lines").jsonArray.map { it.jsonObject }
                    assertEquals(listOf(rowId, otherId), rows.map { it.fieldText("id") })
                    assertEquals("17", rows.first().fieldText("volume"))
                    assertNull(rows.last().fieldText("location"))
                    assertTrue(rows.last().getValue("materials").jsonArray.isEmpty())
                    reply(4, "submitted", edited, officeOnly).bytes()
                } else {
                    assertEquals("POST", request.method)
                    assertEquals("$FIELD_REPORTS/$id/submit", request.path)
                    assertEquals("4", request.version)
                    assertEquals(submit.id.toString(), request.body.fieldText("changeId"))
                    assertEquals(submit.deviceTime.toString(), request.body.fieldText("deviceTime"))
                    JsonObject(reply(4, "submitted", edited, officeOnly) +
                        ("alreadySubmitted" to JsonPrimitive(true))).bytes()
                }
            }.deliver()
            assertEquals(2, requests.size)
            assertTrue(store.pendingActions().isEmpty())
            store.reconcileReports(profile)
            assertEquals(listOf(edited, officeOnly), store.report(id)?.lines)
        }
    }

    @Test
    fun keptOfficePhotographSurvivesTwoVersionConflictsAfterLocalRowDeletion() = runBlocking {
        val stored = WorkPhotoDeclaration(UUID.randomUUID().toString(), "Загруженное фото", "stored")
        val added = WorkPhotoDeclaration(UUID.randomUUID().toString(), "Фото из офиса", "stored")
        val original = row(rowId).copy(photos = listOf(stored))
        val office = original.copy(comment = "Первое уточнение", photos = listOf(stored, added))
        val latest = office.copy(comment = "Второе уточнение")
        val other = row(otherId)
        open { store, db ->
            val delivery = FieldDeliveryStore(db)
            delivery.refreshRepairSource(reply(1, "submitted", original, other))
            store.reconcileReports(profile)
            db.photoDao().add(QueuedPhoto(stored.id, id.toString(), rowId, state = "stored"))
            val initial = requireNotNull(store.report(id))
            store.edit(id, initial.report.revision, initial.input().copy(lines = listOf(other.copy(volume = "17"))), action(7))
            assertEquals("removed", db.photoDao().all().single().state)
            FieldOutbox(delivery, { reply(2, "submitted", office, other).bytes() }) { request ->
                assertEquals("1", request.version)
                throw FieldHttpFailure(409, "version-conflict")
            }.deliver()
            val first = requireNotNull(store.repairReview(id.toString(), profile))
            assertTrue(RepairLineChoice(rowId, RepairLineField.ROW) in first.lineChoices)
            store.confirmRepairReview(first, profile, action(8))
            FieldOutbox(delivery, { reply(3, "submitted", latest, other).bytes() }) { request ->
                assertEquals("2", request.version)
                assertEquals(listOf(stored.id, added.id), outgoingPhotos(request))
                throw FieldHttpFailure(409, "version-conflict")
            }.deliver()
        }
        open { store, db ->
            val delivery = FieldDeliveryStore(db)
            val second = requireNotNull(store.repairReview(id.toString(), profile))
            assertEquals(latest, second.merged.first())
            store.confirmRepairReview(second, profile, action(9))
            FieldOutbox(delivery, { error("Use the reviewed version") }) { request ->
                assertEquals("3", request.version)
                assertEquals(listOf(stored.id, added.id), outgoingPhotos(request))
                assertEquals("Второе уточнение", request.body.getValue("lines").jsonArray.first().jsonObject.fieldText("comment"))
                reply(4, "submitted", latest, other.copy(volume = "17")).bytes()
            }.deliver()
            assertTrue(store.pendingActions().isEmpty())
            assertFalse(db.photoDao().hasPending())
        }
    }

    private fun outgoingPhotos(request: FieldOutboxRequest) = request.body.getValue("lines").jsonArray
        .first().jsonObject.getValue("photos").jsonArray.map { it.jsonObject.fieldText("id") }

    private fun row(lineId: String) = WorkLine(lineId, workTypeId = oldKind, unitId = unit,
        location = "Ось 3", materials = listOf(WorkMaterial(material, null)), volume = "10")

    private fun reply(version: Int, status: String, vararg lines: WorkLine) = buildJsonObject {
        put("id", id.toString()); put("constructionId", site); put("date", "2026-12-09"); put("shift", "day")
        put("hours", 8); put("status", status); put("seq", version); put("version", version.toString())
        put("lines", JsonArray(lines.map { line -> buildJsonObject {
            put("id", line.id); put("workTypeId", line.workTypeId); put("unitId", line.unitId); put("volume", line.volume)
            put("location", line.location); put("comment", line.comment)
            put("materials", JsonArray(line.materials.map { buildJsonObject {
                put("nomenclatureId", it.nomenclatureId); put("note", it.note)
            } }))
            put("photos", JsonArray(line.photos.map { buildJsonObject {
                put("id", it.id); put("originalName", it.originalName); put("state", it.state)
            } }))
        } }))
    }

    private fun JsonObject.bytes() = toString().encodeToByteArray()

    private fun action(hour: Int) = LocalAction(UUID.randomUUID(), Instant.parse("2026-12-09T00:00:00Z").plusSeconds(hour * 3600L))

    private suspend fun open(block: suspend (OfflineReportStore, OfflineDatabase) -> Unit) {
        val db = OfflineDatabase.open(context, owner)
        OfflineReportStore(db, LocalPhotoFiles(context, owner)).use { block(it, db) }
    }
}
