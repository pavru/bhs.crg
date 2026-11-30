package ru.bimhouse.crg.field.entry

import android.content.Context
import android.content.ContextWrapper
import android.graphics.Bitmap
import android.net.Uri
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withContext
import kotlinx.serialization.json.JsonObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Assume.assumeTrue
import org.junit.Test
import org.junit.runner.RunWith
import ru.bimhouse.crg.field.join.FieldConnection
import ru.bimhouse.crg.field.join.Invitation
import ru.bimhouse.crg.field.join.PendingJoin
import java.io.File
import java.io.IOException
import java.time.LocalDate
import java.time.OffsetDateTime
import java.time.ZoneId
import java.util.Base64
import java.util.UUID

@RunWith(AndroidJUnit4::class)
class RealFieldPhotoDeliveryTest {
    @Test
    fun stage_or_resume_against_external_https() = runBlocking {
        val args = InstrumentationRegistry.getArguments()
        val payload = args.getString("mob09Fixture")
        val phase = args.getString("mob09Phase")
        assumeTrue("Нужен выделенный HTTPS-стенд MOB-09.", payload != null && phase in setOf("stage", "resume"))
        val fixture = fieldSyncJson.decodeFromString<JsonObject>(Base64.getDecoder().decode(payload!!).decodeToString())
        fun value(name: String) = requireNotNull(fixture.fieldText(name))
        val source = UUID.fromString(value("source"))
        val base = InstrumentationRegistry.getInstrumentation().targetContext
        val folder = File(base.filesDir, "mob09-instrumentation/$source").apply { mkdirs() }
        val context = object : ContextWrapper(base) {
            override fun getApplicationContext(): Context = this
            override fun getNoBackupFilesDir(): File = folder
            override fun getDatabasePath(name: String): File = folder.resolve(name)
        }
        val connection = FieldConnection(context)
        val binding = if (phase == "stage") {
            connection.connect(PendingJoin.inspect(Invitation.read(fixture.getValue("invitation").toString())))
            connection.finishSetup()
        } else requireNotNull(connection.load())
        val owner = requireNotNull(binding.reportOwner)
        val files = LocalPhotoFiles(context, owner)
        val server = FieldExchangeServer(connection, binding, 1)
        val photoIds = listOf(value("first"), value("second"))
        val db = OfflineDatabase.open(context, owner)
        try {
            withContext(Dispatchers.IO) { server.verifyInstance() }
            if (phase == "stage") {
                val lineId = value("line")
                val moment = OffsetDateTime.parse(value("moment")).toInstant()
                fun action() = LocalAction(UUID.randomUUID(), moment)
                val store = OfflineReportStore(db)
                val line = WorkLine(id = lineId, workTypeId = value("work"), unitId = value("unit"), volume = "5")
                val input = ReportInput(ReportPlacement(ZoneId.of("Europe/Moscow"), unlistedSiteName = "Объект MOB-09"),
                    LocalDate.parse(value("date")), Shift.DAY, hours = "8", lines = listOf(line))
                var saved = store.create(source, input, action())
                val limits = withContext(Dispatchers.IO) {
                    fieldSyncJson.decodeFromString<FieldPhotoLimits>(server.get("$FIELD_REPORTS/photo-limits").decodeToString())
                }
                photoIds.forEachIndexed { index, id ->
                    val raw = File.createTempFile("mob09-", ".jpg", folder)
                    try {
                        val bitmap = Bitmap.createBitmap(640 + index * 80, 480, Bitmap.Config.ARGB_8888)
                        raw.outputStream().use { bitmap.compress(Bitmap.CompressFormat.JPEG, 90, it) }
                        bitmap.recycle()
                        files.import(id, Uri.fromFile(raw), limits.maxBytes)
                    } finally { raw.delete() }
                    val current = saved.lines.single()
                    val changed = input.copy(lines = listOf(current.copy(photos = current.photos + WorkPhotoDeclaration(id, "$index.jpg"))))
                    saved = store.editWithPhotos(source, saved.report.revision, changed, action(), QueuedPhoto(id, source.toString(), lineId))
                }
                store.submit(source, saved.report.revision, action())
                FieldPhotoOutbox(db, files).deliver { _, _ -> error("Текст ещё не отправлен") }
                withContext(Dispatchers.IO) {
                    FieldOutbox(FieldDeliveryStore(db), server::get) { request ->
                        server.exchange(request.path, request.method, request.body, request.version)
                    }.deliver()
                    assertTrue(db.dao().pending().isEmpty())
                    val failure = runCatching {
                        FieldPhotoOutbox(db, files).deliver { path, file ->
                            assertTrue(path.endsWith(photoIds.first()))
                            server.upload(path, file)
                            throw IOException("Ответ первого снимка потерян после записи")
                        }
                    }.exceptionOrNull()
                    assertEquals("Ответ первого снимка потерян после записи", failure?.message)
                }
                assertEquals(listOf("announced", "announced"), db.photoDao().all().map { it.state })
            } else {
                assertEquals(photoIds, db.photoDao().all().map { it.id })
                assertTrue(photoIds.all { files.photo(it).isFile })
                withContext(Dispatchers.IO) {
                    FieldReferenceSync(FieldSyncStore(db), server::get).receiveReports(binding.credentials.deviceId)
                    val state = requireNotNull(db.deliveryDao().state(source.toString()))
                    assertEquals(value("target"), state.remoteId)
                    assertTrue(state.bindingJson != null)
                    FieldPhotoOutbox(db, files).deliver { path, file ->
                        val reply = server.upload(path, file)
                        assertEquals(value("target"), fieldSyncJson.decodeFromString<JsonObject>(reply.decodeToString()).fieldText("reportId"))
                        reply
                    }
                }
                assertEquals(listOf("stored", "stored"), db.photoDao().all().map { it.state })
            }
        } finally { db.close() }
    }
}
