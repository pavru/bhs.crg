package ru.bimhouse.crg.field.entry

import android.graphics.Bitmap
import android.media.ExifInterface
import android.net.Uri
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
            raw.outputStream().use { bitmap.compress(Bitmap.CompressFormat.JPEG, 90, it) }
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
                    assertEquals("pending", first.photoDao().all().single().state)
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
}
