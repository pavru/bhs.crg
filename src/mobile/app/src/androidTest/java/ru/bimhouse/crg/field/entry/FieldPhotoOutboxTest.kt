package ru.bimhouse.crg.field.entry

import android.graphics.Bitmap
import android.net.Uri
import androidx.exifinterface.media.ExifInterface
import androidx.test.core.app.ApplicationProvider
import androidx.test.ext.junit.runners.AndroidJUnit4
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.json.JsonObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith
import ru.bimhouse.crg.field.join.FieldHttpFailure
import java.io.File
import java.io.IOException
import java.time.Instant
import java.time.LocalDate
import java.time.ZoneId
import java.util.UUID

@RunWith(AndroidJUnit4::class)
class FieldPhotoOutboxTest {
    @Test
    fun retained_file_is_resumed_by_previous_ids_and_permanent_refusal_keeps_it() = runBlocking {
        val context = ApplicationProvider.getApplicationContext<android.content.Context>()
        val owner = ReportOwner(UUID.randomUUID().toString(), UUID.randomUUID())
        val files = LocalPhotoFiles(context, owner)
        val source = UUID.randomUUID().toString()
        val line = UUID.randomUUID().toString()
        val id = UUID.randomUUID().toString()
        val queued = QueuedPhoto(id, source, line)
        val raw = File.createTempFile("photo-fixture-", ".jpg", context.cacheDir)
        try {
            val bitmap = Bitmap.createBitmap(800, 600, Bitmap.Config.ARGB_8888)
            raw.outputStream().use { check(bitmap.compress(Bitmap.CompressFormat.JPEG, 90, it)) }
            bitmap.recycle()
            ExifInterface(raw.absolutePath).apply {
                setAttribute(ExifInterface.TAG_ORIENTATION, "6")
                setAttribute(ExifInterface.TAG_GPS_LATITUDE, "55/1,45/1,0/1")
                setAttribute(ExifInterface.TAG_GPS_LATITUDE_REF, "N")
                setAttribute(ExifInterface.TAG_GPS_LONGITUDE, "37/1,37/1,0/1")
                setAttribute(ExifInterface.TAG_GPS_LONGITUDE_REF, "E")
                saveAttributes()
            }
            val photo = files.import(id, Uri.fromFile(raw), 1024 * 1024)
            val exif = ExifInterface(photo.absolutePath)
            assertEquals(6, exif.getAttributeInt(ExifInterface.TAG_ORIENTATION, 1))
            val position = FloatArray(2)
            assertTrue(exif.getLatLong(position))
            assertEquals(55.75f, position[0], 0.00001f)
            var attempts = 0
            val first = OfflineDatabase.open(context, owner)
            try {
                first.photoDao().add(queued)
                FieldPhotoOutbox(first, files).deliver { _, _ -> error("Текст ещё не подтверждён") }
                first.deliveryDao().save(FieldDeliveryState(source, version = "1"))
                assertNull(FieldSyncStore(first).fieldReport(source))
                val body = """{"id":"$source","version":"1","lines":[{"id":"$line","photos":[{"id":"$id"}]}]}"""
                first.syncDao().saveFieldReports(listOf(CachedFieldReport(source, body)))
                try {
                    FieldPhotoOutbox(first, files).deliver { _, _ -> ++attempts; throw IOException("Ответ потерян") }
                    error("Ожидался повтор после потери ответа")
                } catch (_: IOException) {
                    assertEquals("announced", first.photoDao().all().single().state)
                }
            } finally { first.close() }

            val reopened = OfflineDatabase.open(context, owner)
            try {
                val target = UUID.randomUUID().toString()
                val mappedLine = UUID.randomUUID().toString()
                val mappedPhoto = UUID.randomUUID().toString()
                val binding = """{"reportId":"$target","lines":[{"sourceId":"$line","targetId":"$mappedLine"}],
                    "photos":[{"sourceId":"$id","targetId":"$mappedPhoto"}]}"""
                reopened.deliveryDao().save(FieldDeliveryState(source, target, "2", binding))
                val parsed = fieldSyncJson.decodeFromString<JsonObject>(binding)
                assertEquals(mappedPhoto, parsed.target("photos", id))
                FieldPhotoOutbox(reopened, LocalPhotoFiles(context, owner)).deliver { path, restored ->
                    assertEquals("$FIELD_REPORTS/$source/lines/$line/photos/$id", path)
                    assertEquals(photo.absolutePath, restored.absolutePath)
                    assertTrue(restored.isFile)
                    ++attempts
                    throw FieldHttpFailure(413, null, """{"error":"Предел размера"}""".encodeToByteArray())
                }
                val refused = reopened.photoDao().all().single()
                assertEquals("refused", refused.state)
                assertEquals("Предел размера", refused.message)
                assertNotNull(photo.takeIf(File::isFile))
                FieldPhotoOutbox(reopened, files).deliver { _, _ -> error("Постоянный отказ нельзя повторять") }
                assertEquals(2, attempts)
            } finally { reopened.close() }
        } finally {
            raw.delete()
            files.photo(id).delete()
            context.deleteDatabase(owner.databaseName())
        }
    }

    @Test
    fun confirmed_photo_passes_text_conflict_and_removal_keeps_the_local_copy() = runBlocking {
        val context = ApplicationProvider.getApplicationContext<android.content.Context>()
        val owner = ReportOwner("photo-conflict", UUID.randomUUID())
        val report = UUID.randomUUID()
        val line = WorkLine(id = UUID.randomUUID().toString())
        val first = UUID.randomUUID().toString()
        val second = UUID.randomUUID().toString()
        val files = LocalPhotoFiles(context, owner)
        val db = OfflineDatabase.open(context, owner)
        fun action() = LocalAction(UUID.randomUUID(), Instant.parse("2026-11-16T15:00:00Z"))
        fun card(vararg ids: String): JsonObject {
            val photos = ids.joinToString(",") { """{"id":"$it"}""" }
            return fieldSyncJson.decodeFromString("""{"id":"$report","version":"1","lines":[{"id":"${line.id}","photos":[$photos]}]}""")
        }
        try {
            val reports = OfflineReportStore(db)
            val store = FieldDeliveryStore(db)
            val input = ReportInput(ReportPlacement(ZoneId.of("Europe/Moscow"), unlistedSiteName = "Смена"),
                LocalDate.parse("2026-11-16"), Shift.DAY, lines = listOf(line))
            var local = reports.create(report, input, action())
            for (id in listOf(first, second)) {
                val photo = files.photo(id)
                photo.parentFile?.mkdirs()
                photo.writeBytes(byteArrayOf(1))
                val changed = local.lines.single().let { it.copy(photos = it.photos + WorkPhotoDeclaration(id, null)) }
                local = reports.editWithPhotos(report, local.report.revision, input.copy(lines = listOf(changed)),
                    action(), QueuedPhoto(id, report.toString(), line.id))
            }
            FieldOutbox(store, { error("Чтение не нужно") }) { card(first, second).toString().encodeToByteArray() }.deliver()
            assertTrue(db.photoDao().all().all { it.state == "announced" })
            reports.edit(report, local.report.revision, input.copy(note = "Поздняя правка", lines = local.lines), action())
            FieldOutbox(store, { error("Чтение не нужно") }) { throw FieldHttpFailure(409, "version-conflict") }.deliver()
            assertEquals("version-conflict", store.state(report.toString()).refusal)
            db.syncDao().saveFieldReports(listOf(CachedFieldReport(report.toString(), card(first).toString())))
            val uploaded = mutableListOf<String>()
            FieldPhotoOutbox(db, files).deliver { path, _ ->
                uploaded += path.substringAfterLast('/')
                """{"state":"stored"}""".encodeToByteArray()
            }
            assertEquals(listOf(first), uploaded)
            val copies = db.photoDao().all()
            assertEquals(listOf("stored", "refused"), copies.map { it.state })
            assertTrue(files.photo(second).isFile)
            assertTrue(copies.localCopies(report.toString(), line, emptyMap()).containsKey(second))
            assertTrue(!db.photoDao().hasPending())
        } finally {
            db.close()
            files.photo(first).delete()
            files.photo(second).delete()
            context.deleteDatabase(owner.databaseName())
        }
    }
}
