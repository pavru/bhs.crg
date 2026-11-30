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
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.put
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Assume.assumeTrue
import org.junit.Test
import org.junit.runner.RunWith
import ru.bimhouse.crg.field.join.FieldBinding
import ru.bimhouse.crg.field.join.FieldClient
import ru.bimhouse.crg.field.join.FieldConnection
import ru.bimhouse.crg.field.join.FieldHttpFailure
import ru.bimhouse.crg.field.join.FieldOrigin
import ru.bimhouse.crg.field.join.Invitation
import ru.bimhouse.crg.field.join.PendingJoin
import ru.bimhouse.crg.field.join.refreshFieldSession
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
                FieldReferenceSync(FieldSyncStore(db)) { binding.get(it) }.receiveReports(binding.credentials.deviceId)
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

    @Test
    fun replacementRecoversFrozenSubmitAndMappedPhotosFromTheRealServer() = runBlocking {
        val encoded = InstrumentationRegistry.getArguments().getString("mob08Fixture")
        assumeTrue("Нужен выделенный HTTPS-стенд MOB-08.", encoded != null)
        val fixture = fieldSyncJson.decodeFromString<JsonObject>(
            Base64.getDecoder().decode(requireNotNull(encoded)).decodeToString(),
        )
        val application = InstrumentationRegistry.getInstrumentation().targetContext
        for (item in fixture.getValue("replacements").jsonArray) {
            val row = item.jsonObject
            val folder = Files.createTempDirectory(application.cacheDir.toPath(), "mob08-replacement").toFile()
            val context = object : ContextWrapper(application) {
                override fun getApplicationContext(): Context = this
                override fun getNoBackupFilesDir(): File = folder
                override fun getDatabasePath(name: String): File = folder.resolve(name)
            }
            try {
                verifyReplacement(context, row)
            } finally {
                folder.deleteRecursively()
            }
        }
    }

    private suspend fun verifyReplacement(context: Context, fixture: JsonObject) {
        fun value(key: String) = requireNotNull(fixture.fieldText(key))
        val source = UUID.fromString(value("sourceId"))
        val target = value("targetId")
        val date = LocalDate.parse(value("date"))
        val owner = ReportOwner(value("instance"), UUID.fromString(value("employee")))
        val now = Instant.now()
        lateinit var frozen: FieldOutboxRequest
        withDb(context, owner) { db ->
            val reports = OfflineReportStore(db)
            val placement = ReportPlacement(ZoneId.of("Europe/Moscow"), unlistedSiteName = "Новая стройка")
            val line = WorkLine(
                value("lineId"), workTypeId = value("work"), variantId = value("variant"), unitId = value("unit"),
                volume = "2", photos = listOf(WorkPhotoDeclaration(value("photoId"), "proof.jpg")),
            )
            val draft = reports.create(source, ReportInput(placement, date, Shift.DAY, hours = "8", lines = listOf(line)),
                LocalAction(UUID.fromString(value("createId")), now))
            val delivery = FieldDeliveryStore(db)
            val outbox = FieldOutbox(delivery, { error("До замены нет чтения") }) { request ->
                if (request.path.endsWith("/submit")) {
                    frozen = request
                    throw IOException("Ответ сервера на подачу был потерян")
                }
                buildJsonObject {
                    put("id", source.toString())
                    put("version", value("sourceVersion"))
                }.toString().encodeToByteArray()
            }
            outbox.deliver()
            reports.submit(source, draft.report.revision, LocalAction(UUID.fromString(value("submitId")), now))
            assertTrue(runCatching { outbox.deliver() }.exceptionOrNull() is IOException)
            val store = FieldSyncStore(db)
            val old = store.openReportFeed(value("oldDevice"))
            val previousTarget = fixture["cachedTarget"] as? JsonObject
            assertTrue(store.applyReportPage(old, FieldReportPage(listOfNotNull(previousTarget), emptyList(), 10_000L, false)))
            reports.reconcileReports(FieldSession(owner, "MOB-08", "", placement.companyZone, emptyList(), emptyList(), emptyList()))
        }

        val connection = FieldConnection(context)
        val invitation = Invitation.read(fixture.getValue("invitation").toString())
        connection.connect(PendingJoin.inspect(invitation))
        val joined = connection.finishSetup()
        val profile = joined.profile()
        assertEquals(owner, profile.owner)
        assertNotEquals(value("oldDevice"), joined.credentials.deviceId)
        val origin = FieldOrigin.parse(joined.address)
        val oldAccess = withContext(Dispatchers.IO) {
            runCatching {
                FieldClient(joined.transport, joined.keyFingerprint).exchange(
                    origin, "$FIELD_REPORTS/$source", value("oldAccess"), versionCode = 1,
                )
            }.exceptionOrNull() as? FieldHttpFailure
        }
        assertEquals("device-revoked", oldAccess?.reason)
        for (key in listOf("oldRefresh", "previousRefresh")) {
            val failure = runCatching {
                refreshFieldSession(origin, joined.transport, joined.keyFingerprint, value(key))
            }.exceptionOrNull() as? FieldHttpFailure
            assertEquals("device-revoked", failure?.reason)
        }

        withDb(context, owner) { db ->
            val delivery = FieldDeliveryStore(db)
            assertEquals(frozen, delivery.state(source.toString()).request())
            FieldOutbox(delivery, { joined.get(it) }) { request ->
                assertEquals(frozen, request)
                val response = joined.send(request)
                val body = fieldSyncJson.decodeFromString<JsonObject>(response.decodeToString())
                assertEquals("true", body.fieldText("replayed"))
                assertEquals(target, body.fieldText("id"))
                response
            }.deliver()
            val cache = FieldSyncStore(db)
            val requested = mutableListOf<String>()
            FieldReferenceSync(cache) { path ->
                requested += path
                joined.get(path)
            }.receiveReports(joined.credentials.deviceId)
            assertTrue(requested.first().contains("since=0&"))
            val store = OfflineReportStore(db)
            store.reconcileReports(profile)
            val state = delivery.state(source.toString())
            assertEquals(target, state.remoteId)
            val mapping = fieldSyncJson.decodeFromString<JsonObject>(requireNotNull(state.bindingJson))
            assertEquals(mapping.fieldText("version"), state.version)
            val lineId = mapping.getValue("lines").jsonArray.single().jsonObject.fieldText("targetId")
            val photoId = mapping.getValue("photos").jsonArray.single().jsonObject.fieldText("targetId")
            assertNotEquals(value("lineId"), lineId)
            assertNotEquals(value("photoId"), photoId)
            val local = store.reports().single { it.report.date == date.toString() && it.report.shift == Shift.DAY }
            val remapped = local.lines.single { it.id == lineId }
            assertEquals(photoId, remapped.photos.single().id)
            assertEquals("pending", remapped.photos.single().state)
            val page = fieldSyncJson.decodeFromString<FieldReportPage>(joined.get("$FIELD_REPORTS?since=0").decodeToString())
            assertEquals(target, page.items.single {
                it.fieldText("date") == date.toString() && it.fieldText("shift") == "day"
            }.fieldText("id"))
            assertTrue(delivery.pending().isEmpty())
            assertNull(delivery.state(source.toString()).request())
        }
        withDb(context, owner) { db ->
            assertTrue(requireNotNull(FieldSyncStore(db).reportFeed()).cursor > 0L)
            assertEquals(target, FieldDeliveryStore(db).state(source.toString()).remoteId)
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
