package ru.bimhouse.crg.field.entry

import android.content.Context
import android.content.ContextWrapper
import android.os.ParcelFileDescriptor
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withContext
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.jsonObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Assume.assumeTrue
import org.junit.Test
import org.junit.runner.RunWith
import ru.bimhouse.crg.field.join.FieldBinding
import ru.bimhouse.crg.field.join.FieldClient
import ru.bimhouse.crg.field.join.FieldConnection
import ru.bimhouse.crg.field.join.FieldOrigin
import ru.bimhouse.crg.field.join.Invitation
import ru.bimhouse.crg.field.join.PendingJoin
import java.io.File
import java.io.IOException
import java.nio.file.Files
import java.time.Instant
import java.time.LocalDate
import java.time.ZoneId
import java.util.Base64
import java.util.TimeZone
import java.util.UUID

@RunWith(AndroidJUnit4::class)
class RealFieldExchangeTest {
    @Test
    fun realReferencesWorkAfterOfflineReopenAndLostResponseDoesNotDuplicateReport() = runBlocking {
        val encoded = InstrumentationRegistry.getArguments().getString("mob08Fixture")
        assumeTrue("Нужен выделенный HTTPS-стенд MOB-08.", encoded != null)
        val fixture = fieldSyncJson.decodeFromString<JsonObject>(
            Base64.getDecoder().decode(requireNotNull(encoded)).decodeToString(),
        )
        val application = InstrumentationRegistry.getInstrumentation().targetContext
        val folder = Files.createTempDirectory(application.cacheDir.toPath(), "mob08-live").toFile()
        val context = object : ContextWrapper(application) {
            override fun getApplicationContext(): Context = this
            override fun getNoBackupFilesDir(): File = folder
            override fun getDatabasePath(name: String): File = folder.resolve(name)
        }
        val previousZone = TimeZone.getDefault()
        TimeZone.setDefault(TimeZone.getTimeZone("UTC"))
        val now = Instant.parse("2026-11-30T14:30:00Z")
        val date = LocalDate.parse("2026-11-30")
        val connection = FieldConnection(context)
        val airplane = InstrumentationRegistry.getArguments().getString("mob08Airplane") == "true"
        suspend fun bind(key: String): FieldBinding {
            connection.connect(PendingJoin.inspect(Invitation.read(fixture.getValue(key).toString())))
            return connection.finishSetup()
        }
        try {
            val binding = bind("assigned")
            val profile = binding.profile()
            withDb(context, profile.owner) { db ->
                FieldReferenceSync(FieldSyncStore(db)) { binding.get(it) }.receiveDirectory(now)
            }
            val reportId = UUID.randomUUID()
            val lineId = UUID.randomUUID().toString()
            val photoId = UUID.randomUUID().toString()
            lateinit var initialRequest: FieldOutboxRequest
            lateinit var outbound: FieldSession
            withAirplane(airplane) {
                withDb(context, profile.owner) { db ->
                    val store = OfflineReportStore(db)
                    outbound = store.receivedDirectory(profile, now)
                    assertEquals("Отчёты MOB-08", outbound.productName)
                    assertEquals(ZoneId.of("Europe/Moscow"), outbound.companyZone)
                    val site = outbound.sites.single()
                    assertEquals(fixture.fieldText("site"), site.id.toString())
                    assertEquals("2026-12-01", now.atZone(site.zone).toLocalDate().toString())
                    val kind = requireNotNull(outbound.work(fixture.fieldText("work")))
                    val variant = kind.variants.single()
                    assertEquals(fixture.fieldText("variant"), variant.id)
                    val original = WorkLine(
                        id = lineId, customName = "Проложить питание", unitId = kind.unitId, volume = "5",
                        materials = listOf(WorkMaterial(null, "синий кабель")),
                        photos = listOf(WorkPhotoDeclaration(photoId, "file.jpg")),
                    )
                    val placement = ReportPlacement(outbound.companyZone, site.id, site.zone)
                    val input = ReportInput(placement, date, Shift.NIGHT, hours = "8", lines = listOf(original))
                    val created = store.create(reportId, input, action(now))
                    assertEquals(date, store.suggested(placement, now).date)
                    assertEquals("Asia/Vladivostok", created.report.windowZoneId)
                    val partial = original.chooseCatalogWork(kind, variant.id)
                    store.edit(reportId, created.report.revision, input.copy(lines = listOf(partial)), action(now))
                    assertTrue(partial.needsCatalogMapping())
                    assertEquals("2026-11-30", now.atZone(outbound.companyZone).toLocalDate().toString())
                    val noSite = ReportPlacement(outbound.companyZone, unlistedSiteName = "Новый объект")
                    val unlisted = store.create(UUID.randomUUID(), ReportInput(noSite, date, Shift.NIGHT), action(now))
                    assertEquals("Europe/Moscow", unlisted.report.windowZoneId)
                }
                withDb(context, profile.owner) { db ->
                    val store = OfflineReportStore(db)
                    val saved = requireNotNull(store.report(reportId))
                    val site = outbound.sites.single()
                    val material = outbound.materials.single { it.id == fixture.fieldText("material") }
                    assertEquals(fixture.fieldText("variant"), saved.lines.single().variantId)
                    assertTrue(saved.lines.single().needsCatalogMapping())
                    val mapped = saved.lines.single().chooseCatalogMaterial(0, material)
                    val input = ReportInput(
                        ReportPlacement(outbound.companyZone, site.id, site.zone), date, Shift.NIGHT, hours = "8", lines = listOf(mapped),
                    )
                    val edited = store.edit(reportId, saved.report.revision, input, action(now))
                    store.submit(reportId, edited.report.revision, action(now))
                }
            }
            withDb(context, profile.owner) { db ->
                val outbox = FieldOutbox(FieldDeliveryStore(db), { binding.get(it) }) { request ->
                    val response = binding.send(request)
                    initialRequest = request
                    assertEquals(reportId.toString(), fieldSyncJson.decodeFromString<JsonObject>(response.decodeToString()).fieldText("id"))
                    throw IOException("Локальная фиксация не успела получить записанный ответ")
                }
                assertNotNull(runCatching { outbox.deliver() }.exceptionOrNull())
            }
            withDb(context, profile.owner) { db ->
                val delivery = FieldDeliveryStore(db)
                var replayed = false
                FieldOutbox(delivery, { binding.get(it) }) { request ->
                    if (request.body.fieldText("id") == reportId.toString()) {
                        assertEquals(initialRequest, request)
                        replayed = true
                    }
                    binding.send(request)
                }.deliver()
                assertTrue(replayed)
                assertTrue(delivery.pending().none { it.reportId == reportId.toString() })
                FieldReferenceSync(FieldSyncStore(db)) { binding.get(it) }.receiveReports()
                val store = OfflineReportStore(db)
                store.reconcileReports(outbound)
                val saved = requireNotNull(store.report(reportId))
                assertEquals(ReportStatus.SUBMITTED, saved.report.status)
                val line = saved.lines.single()
                assertEquals(fixture.fieldText("variant"), line.variantId)
                assertEquals("Проложить питание", line.customName)
                assertEquals("синий кабель", line.materials.single().originalNote)
                assertEquals(WorkPhotoDeclaration(photoId, "file.jpg"), line.photos.single())
                assertEquals(1, store.reports().count { it.report.constructionId == fixture.fieldText("site") })
            }
            connection.disconnect()
            val unassigned = bind("unassigned")
            val blank = unassigned.profile()
            withDb(context, blank.owner) { db ->
                val store = FieldSyncStore(db)
                FieldReferenceSync(store) { unassigned.get(it) }.receiveDirectory(now)
                val cached = store.directory(blank, now)
                assertTrue(cached.sites.isEmpty())
                assertEquals(ZoneId.of("Europe/Moscow"), cached.companyZone)
            }
        } finally {
            TimeZone.setDefault(previousZone)
            folder.deleteRecursively()
        }
    }

    private suspend fun withDb(context: Context, owner: ReportOwner, block: suspend (OfflineDatabase) -> Unit) {
        val db = OfflineDatabase.open(context, owner)
        try {
            block(db)
        } finally {
            db.close()
        }
    }

    private suspend fun withAirplane(enabled: Boolean, block: suspend () -> Unit) {
        if (!enabled) return block()
        val device = InstrumentationRegistry.getInstrumentation().uiAutomation
        fun shell(command: String): String = ParcelFileDescriptor.AutoCloseInputStream(device.executeShellCommand(command))
            .bufferedReader().use { it.readText().trim() }
        val wasAirplane = shell("settings get global airplane_mode_on") == "1"
        val wasWifi = (shell("settings get global wifi_on").toIntOrNull() ?: 0) != 0
        try {
            shell("cmd connectivity airplane-mode enable")
            shell("svc wifi disable")
            repeat(20) {
                if (shell("settings get global airplane_mode_on") == "1" &&
                    shell("settings get global wifi_on") == "0"
                ) return block()
                delay(250)
            }
            error("На устройстве не включился авиарежим с выключенным Wi-Fi.")
        } finally {
            if (!wasAirplane) shell("cmd connectivity airplane-mode disable")
            if (wasWifi) shell("svc wifi enable")
        }
    }

    private fun action(now: Instant) = LocalAction(UUID.randomUUID(), now)

    private fun FieldBinding.profile() = FieldSession(
        requireNotNull(reportOwner), organizationName, "", ZoneId.of(requireNotNull(companyZoneId)), emptyList(), emptyList(), emptyList(),
    )

    private suspend fun FieldBinding.get(path: String) = call(path)

    private suspend fun FieldBinding.send(request: FieldOutboxRequest): ByteArray =
        call(request.path, request.method, request.body, request.version)

    private suspend fun FieldBinding.call(path: String, method: String = "GET", body: JsonObject? = null, version: String? = null) =
        withContext(Dispatchers.IO) {
            FieldClient(transport, keyFingerprint).exchange(
                FieldOrigin.parse(address), path, credentials.accessToken, method, body?.toString()?.encodeToByteArray(), version, 1,
            )
        }
}
