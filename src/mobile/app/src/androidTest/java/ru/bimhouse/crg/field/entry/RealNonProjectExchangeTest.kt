package ru.bimhouse.crg.field.entry

import android.content.Context
import android.content.ContextWrapper
import android.os.ParcelFileDescriptor
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import kotlinx.coroutines.delay
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import org.junit.Assert.*
import org.junit.Assume.assumeTrue
import org.junit.Test
import org.junit.runner.RunWith
import ru.bimhouse.crg.field.join.FieldConnection
import ru.bimhouse.crg.field.join.Invitation
import ru.bimhouse.crg.field.join.PendingJoin
import java.io.File
import java.time.Instant
import java.time.LocalDate
import java.time.ZoneId
import java.util.Base64
import java.util.UUID

@RunWith(AndroidJUnit4::class)
class RealNonProjectExchangeTest {
    @Test
    fun savedOfflineFactSurvivesCancellationAndProcessRestart() = runBlocking {
        val instrumentation = InstrumentationRegistry.getInstrumentation()
        val args = InstrumentationRegistry.getArguments()
        val encoded = args.getString("work65Fixture")
        assumeTrue("Нужен изолированный сервер WORK-65.", encoded != null)
        val fixture = fieldSyncJson.decodeFromString<JsonObject>(Base64.getDecoder().decode(encoded!!).decodeToString())
        val reportId = UUID.fromString(fixture.fieldText("report"))
        val application = instrumentation.targetContext
        val folder = application.cacheDir.resolve("work65-$reportId").apply { mkdirs() }
        val context = object : ContextWrapper(application) {
            override fun getApplicationContext(): Context = this
            override fun getNoBackupFilesDir(): File = folder
            override fun getDatabasePath(name: String): File = folder.resolve(name)
        }
        val connection = FieldConnection(context)
        val stage = args.getString("work65Phase") == "stage"
        val binding = if (stage) {
            connection.connect(PendingJoin.inspect(Invitation.read(fixture.getValue("invitation").toString())))
            connection.finishSetup()
        } else requireNotNull(connection.load())
        val owner = requireNotNull(binding.reportOwner)
        val server = FieldExchangeServer(connection, binding, 1)
        assertTrue(server.verifyInstance().nonProjectReports)
        val day = LocalDate.parse(fixture.fieldText("date"))
        val db = OfflineDatabase.open(context, owner)
        try {
            val store = OfflineReportStore(db)
            val sync = NonProjectSync(db)
            if (stage) {
                sync.request(day.toString())
                sync.receive(true, binding.credentials.deviceId, server::get, server::isActive)
                val assigned = sync.snapshots().getValue(day.toString()).items.single()
                assertTrue(assigned.canTransfer)
                val line = WorkLine(UUID.randomUUID().toString(), workTypeId = assigned.workTypeId,
                    unitId = assigned.unitId, customName = assigned.name.takeIf { assigned.workTypeId == null },
                    dailyAssignmentId = assigned.id, assignmentProof = requireNotNull(assigned.assignmentProof))
                fun shell(command: String): String = ParcelFileDescriptor.AutoCloseInputStream(
                    instrumentation.uiAutomation.executeShellCommand(command)).bufferedReader().use { it.readText().trim() }
                val airplane = shell("settings get global airplane_mode_on") == "1"
                val wifi = shell("settings get global wifi_on") == "1"
                try {
                    shell("cmd connectivity airplane-mode enable")
                    shell("svc wifi disable")
                    for (attempt in 0 until 20) {
                        if (shell("settings get global airplane_mode_on") == "1" &&
                            shell("settings get global wifi_on") == "0") break
                        delay(250)
                    }
                    assertEquals("1", shell("settings get global airplane_mode_on"))
                    assertEquals("0", shell("settings get global wifi_on"))
                    val input = ReportInput(ReportPlacement(ZoneId.of(binding.companyZoneId), nonProject = true),
                        day, Shift.DAY, "2", lines = listOf(line))
                    val draft = store.create(reportId, input, action())
                    store.submit(reportId, draft.report.revision, action())
                    assertEquals(2, store.pendingActions().size)
                } finally {
                    if (!airplane) shell("cmd connectivity airplane-mode disable")
                    if (wifi) shell("svc wifi enable")
                }
            } else {
                val saved = requireNotNull(store.report(reportId))
                assertEquals("2", saved.report.hours)
                val line = saved.lines.single()
                assertNotNull(line.assignmentProof)
                sync.receive(true, binding.credentials.deviceId, server::get, server::isActive)
                assertFalse(sync.snapshots().getValue(day.toString()).items.single().canTransfer)

                val delivery = FieldDeliveryStore(db)
                FieldOutbox(delivery, server::get, nonProjectReports = false, send = server::sendReport).deliver()
                val waiting = delivery.state(reportId.toString())
                assertEquals("nonproject-unavailable", waiting.refusal)
                val prepared = requireNotNull(waiting.request())
                val first = store.pendingActions().first().actionId
                assertEquals(first, prepared.body.fieldText("changeId"))
                FieldOutbox(delivery, server::get, nonProjectReports = true, send = server::sendReport).deliver()
                assertTrue(store.pendingActions().isEmpty())
                val report = fieldSyncJson.decodeFromString<JsonObject>(
                    server.get("$FIELD_NON_PROJECT_REPORTS/$reportId").decodeToString())
                assertEquals("submitted", report.fieldText("status"))
                val delivered = report.getValue("lines").jsonArray.single().jsonObject
                assertEquals(line.id, delivered.fieldText("id"))
                assertEquals("true", delivered.fieldText("assignmentCancelled"))
                val repeated = fieldSyncJson.decodeFromString<JsonObject>(server.sendReport(prepared).decodeToString())
                assertEquals("true", repeated.fieldText("replayed"))
                assertEquals(1, repeated.getValue("lines").jsonArray.size)
                connection.disconnect()
            }
        } finally {
            db.close()
            if (!stage) folder.deleteRecursively()
        }
    }

    private fun action() = LocalAction(UUID.randomUUID(), Instant.now())
}
