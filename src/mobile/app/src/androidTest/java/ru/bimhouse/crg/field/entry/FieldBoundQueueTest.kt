package ru.bimhouse.crg.field.entry

import androidx.test.platform.app.InstrumentationRegistry
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.json.buildJsonArray
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.put
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test
import ru.bimhouse.crg.field.join.FieldHttpFailure
import java.io.IOException
import java.time.Instant
import java.time.LocalDate
import java.time.ZoneId
import java.util.UUID

class FieldBoundQueueTest {
    @Test
    fun queuedEditReopensWithMappedReportLineAndPhotoIds() = runBlocking {
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        val owner = ReportOwner("bound-queue-test", UUID.randomUUID())
        val sourceId = UUID.randomUUID()
        val targetId = UUID.randomUUID().toString()
        val siteId = UUID.randomUUID().toString()
        val oldLine = UUID.randomUUID().toString()
        val newLine = UUID.randomUUID().toString()
        val oldPhoto = UUID.randomUUID().toString()
        val newPhoto = UUID.randomUUID().toString()
        val now = Instant.parse("2026-11-30T04:00:00Z")
        val placement = ReportPlacement(ZoneId.of("Europe/Moscow"), unlistedSiteName = "Новый объект")
        val lines = listOf(WorkLine(
            oldLine, workTypeId = UUID.randomUUID().toString(), unitId = UUID.randomUUID().toString(), volume = "5",
            photos = listOf(WorkPhotoDeclaration(oldPhoto, "file.jpg")),
        ))
        val input = ReportInput(placement, LocalDate.parse("2026-11-30"), Shift.DAY, hours = "8", lines = lines)
        val binding = buildJsonObject {
            put("sourceId", sourceId.toString())
            put("reportId", targetId)
            put("constructionId", siteId)
            put("version", "41")
            put("lines", buildJsonArray { add(mapping(oldLine, newLine)) })
            put("photos", buildJsonArray { add(mapping(oldPhoto, newPhoto)) })
        }
        try {
            var db = OfflineDatabase.open(context, owner)
            try {
                val reports = OfflineReportStore(db)
                val created = reports.create(sourceId, input, LocalAction(UUID.randomUUID(), now))
                val store = FieldDeliveryStore(db)
                val initial = FieldOutbox(store, { error("No GET is expected") }) { encoded(sourceId.toString(), "33") }
                initial.deliver()
                val changed = reports.edit(sourceId, created.report.revision,
                    input.copy(lines = lines.map { it.copy(volume = "6") }), LocalAction(UUID.randomUUID(), now))
                reports.submit(sourceId, changed.report.revision, LocalAction(UUID.randomUUID(), now))
                val interrupted = FieldOutbox(store, { error("Чтение после отзыва запрещено") }) { request ->
                    if (request.path == "$FIELD_REPORTS/$sourceId") {
                        assertEquals("33", request.version)
                        val body = buildJsonObject { put("status", "bound"); put("binding", binding) }
                        throw FieldHttpFailure(409, "report-bound", body.toString().encodeToByteArray())
                    }
                    assertEquals("$FIELD_REPORTS/$targetId", request.path)
                    throw IOException("Потеряна сеть после получения привязки")
                }
                assertTrue(runCatching { interrupted.deliver() }.exceptionOrNull() is IOException)
            } finally {
                db.close()
            }
            db = OfflineDatabase.open(context, owner)
            try {
                val store = FieldDeliveryStore(db)
                assertEquals(targetId, store.state(sourceId.toString()).remoteId)
                assertEquals(2, store.pending().size)
                var sent = 0
                val frozen = store.state(sourceId.toString()).request()
                assertNotNull(frozen)
                FieldOutbox(store, { error("Чтение после отзыва запрещено") }) { request ->
                    if (sent++ == 0) {
                        assertEquals(frozen, request)
                        assertEquals("$FIELD_REPORTS/$targetId", request.path)
                        assertEquals("41", request.version)
                        assertEquals(sourceId.toString(), request.body.fieldText("boundSourceId"))
                        val sentLine = request.body.getValue("lines").jsonArray.single().jsonObject
                        assertEquals(newLine, sentLine.fieldText("id"))
                        assertEquals(newPhoto, sentLine.getValue("photos").jsonArray.single().jsonObject.fieldText("id"))
                        assertEquals("6", sentLine.fieldText("volume"))
                    } else {
                        assertEquals("$FIELD_REPORTS/$targetId/submit", request.path)
                        assertEquals("42", request.version)
                    }
                    encoded(targetId, "42")
                }.deliver()
                assertEquals(2, sent)
                assertTrue(store.pending().isEmpty())
                assertEquals("42", store.state(sourceId.toString()).version)
                assertNotNull(OfflineReportStore(db).report(sourceId))
            } finally {
                db.close()
            }
        } finally {
            context.deleteDatabase(owner.databaseName())
        }
    }

    private fun mapping(source: String, target: String) = buildJsonObject {
        put("sourceId", source); put("targetId", target)
    }

    private fun encoded(id: String, version: String) = buildJsonObject {
        put("id", id); put("version", version)
    }.toString().encodeToByteArray()
}
