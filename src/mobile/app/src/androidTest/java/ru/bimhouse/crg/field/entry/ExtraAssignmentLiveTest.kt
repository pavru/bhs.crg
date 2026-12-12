package ru.bimhouse.crg.field.entry

import androidx.test.platform.app.InstrumentationRegistry
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withContext
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Assume.assumeTrue
import org.junit.Test
import ru.bimhouse.crg.field.join.FieldClient
import ru.bimhouse.crg.field.join.FieldOrigin
import ru.bimhouse.crg.field.join.Transport
import java.io.File
import java.io.IOException
import java.time.Instant
import java.time.ZoneId
import java.util.UUID

/** Two-stage acceptance against a synthetic server reached over adb reverse. */
class ExtraAssignmentLiveTest {
    @Test
    fun isolatedAssignmentCanBeSavedOfflineAndDeliveredAfterOfficeCancellation(): Unit = runBlocking {
        val args = InstrumentationRegistry.getArguments()
        val path = args.getString("work63Fixture")
        assumeTrue("Нужен изолированный стенд WORK-63.", path != null)
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        require(path == "work63-live.json")
        val fixture = fieldSyncJson.decodeFromString<JsonObject>(File(context.filesDir, path).readText())
        val owner = ReportOwner(requireNotNull(fixture.fieldText("instanceId")), UUID.fromString(fixture.fieldText("employeeId")))
        val origin = FieldOrigin.parse("http://127.0.0.1:5063")
        val client = FieldClient(Transport.HTTP, cleartextOrigin = origin)
        val token = requireNotNull(fixture.fieldText("accessToken"))
        val date = requireNotNull(fixture.fieldText("date"))
        val siteId = requireNotNull(fixture.fieldText("site"))
        val zone = ZoneId.of(requireNotNull(fixture.fieldText("zone")))
        val device = requireNotNull(fixture.fieldText("deviceId"))
        val phase = args.getString("work63Phase")
        suspend fun get(route: String): ByteArray = withContext(Dispatchers.IO) { client.exchange(origin, route, token) }
        suspend fun send(request: FieldOutboxRequest): ByteArray = withContext(Dispatchers.IO) {
            client.exchange(origin, request.path, token, request.method, request.body.toString().encodeToByteArray(),
                request.version, context.installedFieldVersion())
        }
        val db = OfflineDatabase.open(context, owner)
        try {
            val cache = FieldAssignmentStore(db)
            val store = OfflineReportStore(db)
            val outbox = FieldDeliveryStore(db)
            cache.capability(true)
            cache.request(date)
            cache.receive(device) { route -> get("$route&extraSiteAssignments=true") }
            val sites = assignmentDisplay(db.assignmentDao().snapshots(), date, Instant.now(), zone).sites
            when (phase) {
                "offline" -> {
                    val normal = fieldSyncJson.decodeFromString<JsonObject>(
                        get("/api/field/v1/references/sites?date=$date").decodeToString())
                    assertFalse(normal.getValue("items").jsonArray.any { it.jsonObject.fieldText("id") == siteId })
                    val assignment = sites.single { it.constructionId == siteId }
                    assertTrue(assignment.restricted)
                    assertEquals(fixture.fieldText("siteName"), assignment.name)
                    val work = assignment.items.single()
                    assertNotNull(work.assignmentProof)
                    val action = LocalAction(UUID.randomUUID(), Instant.now())
                    val local = store.prepareAssignment(assignment, work, zone, Shift.DAY, action)
                    val reportId = UUID.fromString(local.report.report.id)
                    store.saveAssignment(reportId.toString(), requireNotNull(local.line).copy(volume = "65"), action.copy(id = UUID.randomUUID()))
                    val stored = requireNotNull(store.report(reportId))
                    val hours = store.edit(reportId, stored.report.revision, stored.input().copy(hours = "8"),
                        action.copy(id = UUID.randomUUID()))
                    store.submit(reportId, hours.report.revision, action.copy(id = UUID.randomUUID()))
                    assertTrue(outbox.pending().isNotEmpty())
                }
                "deliver" -> {
                    assertTrue(sites.none { it.constructionId == siteId })
                    val pending = store.reports().single()
                    val id = pending.report.id
                    assertEquals("65", pending.lines.single().volume)
                    var lost: FieldOutboxRequest? = null
                    val first = runCatching {
                        FieldOutbox(outbox, ::get, assignmentEntry = true, extraSiteAssignments = true) { request ->
                            assertEquals("0", request.version)
                            send(request)
                            lost = request
                            throw IOException("Ответ первого обмена потерян.")
                        }.deliver()
                    }
                    assertTrue(first.exceptionOrNull() is IOException)
                    assertNotNull(lost)
                    var repeated = false
                    FieldOutbox(outbox, ::get, assignmentEntry = true, extraSiteAssignments = true) { request ->
                        val reply = send(request)
                        if (!repeated) {
                            assertEquals(lost, request)
                            val report = fieldSyncJson.decodeFromString<JsonObject>(reply.decodeToString())
                            assertEquals("true", report.fieldText("replayed"))
                            repeated = true
                        }
                        reply
                    }.deliver()
                    assertTrue(repeated)
                    assertTrue(outbox.pending().isEmpty())
                    val received = fieldSyncJson.decodeFromString<JsonObject>(get("$FIELD_REPORTS/$id").decodeToString())
                    assertEquals("submitted", received.fieldText("status"))
                    assertEquals("8", received.fieldText("hours").decimalOrNull()?.stripTrailingZeros()?.toPlainString())
                    val fact = received.getValue("lines").jsonArray.single().jsonObject.fieldText("volume")
                    assertEquals("65", fact.decimalOrNull()?.stripTrailingZeros()?.toPlainString())
                }
                else -> error("Укажите фазу offline или deliver.")
            }
        } finally {
            db.close()
            if (phase == "deliver") context.deleteDatabase(owner.databaseName())
        }
    }
}
