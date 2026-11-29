package ru.bimhouse.crg.field.join

import android.content.Context
import android.content.ContextWrapper
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.jsonObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Assume.assumeTrue
import org.junit.Test
import org.junit.runner.RunWith
import ru.bimhouse.crg.field.entry.LocalAction
import ru.bimhouse.crg.field.entry.OfflineReportStore
import ru.bimhouse.crg.field.entry.ReportInput
import ru.bimhouse.crg.field.entry.ReportPlacement
import ru.bimhouse.crg.field.entry.ReportStatus
import ru.bimhouse.crg.field.entry.WorkLine
import java.io.File
import java.nio.file.Files
import java.time.Instant
import java.time.ZoneId
import java.util.Base64
import java.util.UUID
import javax.net.ssl.SSLException

@RunWith(AndroidJUnit4::class)
class RealInstanceJoinTest {
    @Test
    fun newerInvitationsRecoverOnlyTheQueueOfTheSameServerAndEmployee() = runBlocking {
        val encoded = InstrumentationRegistry.getArguments().getString("mob07Fixture")
        assumeTrue("Нужны реальные приглашения двух тестовых экземпляров.", encoded != null)
        val fixture = Json.parseToJsonElement(Base64.getDecoder().decode(requireNotNull(encoded)).decodeToString()).jsonObject
        val application = InstrumentationRegistry.getInstrumentation().targetContext
        val directory = Files.createTempDirectory(application.cacheDir.toPath(), "mob07-live").toFile()
        val sandbox = object : ContextWrapper(application) {
            override fun getApplicationContext(): Context = this
            override fun getNoBackupFilesDir(): File = directory
            override fun getDatabasePath(name: String): File = directory.resolve(name)
        }
        try {
            val alphaInvitation = Invitation.read(fixture.getValue("alpha").toString())
            val wrongKey = "sha256/" + Base64.getEncoder().encodeToString(ByteArray(32))
            val wrong = Invitation.fromFields(
                alphaInvitation.origin.address, alphaInvitation.invitationCode, Transport.PINNED.wireValue, wrongKey,
            )
            assertThrows(SSLException::class.java) { runBlocking { PendingJoin.inspect(wrong) } }

            val connection = FieldConnection(sandbox)
            suspend fun connect(key: String): FieldBinding {
                val invitation = Invitation.read(fixture.getValue(key).toString())
                val pending = PendingJoin.inspect(invitation)
                connection.connect(pending)
                return connection.finishSetup()
            }
            val alpha = connect("alpha")
            assertEquals("MOB-07 Альфа", alpha.organizationName)
            val owner = requireNotNull(alpha.reportOwner)
            val reportId = UUID.randomUUID()
            val createId = UUID.randomUUID()
            val submitId = UUID.randomUUID()
            val line = WorkLine(UUID.randomUUID().toString(), volume = "5", customName = "Монтаж")
            val now = Instant.now()
            val zone = ZoneId.of(requireNotNull(alpha.companyZoneId))
            val placement = ReportPlacement(zone, unlistedSiteName = "Приёмка MOB‑07")
            OfflineReportStore.open(sandbox, owner).use {
                val written = it.create(
                    reportId, ReportInput(placement, now.atZone(zone).toLocalDate(), hours = "8", lines = listOf(line)),
                    LocalAction(createId, now),
                )
                it.submit(reportId, written.report.revision, LocalAction(submitId, now))
            }
            connection.disconnect()
            assertNull(FieldConnection(sandbox).load())

            val beta = connect("beta")
            val betaOwner = requireNotNull(beta.reportOwner)
            assertEquals("MOB-07 Бета", beta.organizationName)
            assertEquals(owner.employeeId, betaOwner.employeeId)
            assertNotEquals(owner, betaOwner)
            OfflineReportStore.open(sandbox, betaOwner).use {
                assertTrue(it.reports().isEmpty())
                assertTrue(it.pendingActions().isEmpty())
            }
            connection.disconnect()

            val other = connect("otherEmployee")
            val otherOwner = requireNotNull(other.reportOwner)
            assertEquals(owner.instanceKey, otherOwner.instanceKey)
            assertNotEquals(owner.employeeId, otherOwner.employeeId)
            OfflineReportStore.open(sandbox, otherOwner).use {
                assertTrue(it.reports().isEmpty())
                assertTrue(it.pendingActions().isEmpty())
            }
            connection.disconnect()

            val renewed = connect("renewed")
            assertEquals(owner, renewed.reportOwner)
            assertNotEquals(alpha.credentials.deviceId, renewed.credentials.deviceId)
            OfflineReportStore.open(sandbox, requireNotNull(renewed.reportOwner)).use {
                assertEquals(reportId.toString(), it.reports().single().report.id)
                assertEquals(listOf(createId.toString(), submitId.toString()), it.pendingActions().map { row -> row.actionId })
            }
            connection.disconnect()

            val moved = connect("moved")
            assertEquals(owner, moved.reportOwner)
            assertNotEquals(alpha.address, moved.address)
            assertEquals(owner, FieldConnection(sandbox).load()?.reportOwner)
            OfflineReportStore.open(sandbox, requireNotNull(moved.reportOwner)).use {
                val saved = it.reports().single()
                assertEquals(reportId.toString(), saved.report.id)
                assertEquals(ReportStatus.SUBMITTED, saved.report.status)
                assertEquals(listOf(line), saved.lines)
                assertEquals(setOf(createId.toString(), submitId.toString()), it.pendingActions().map { row -> row.actionId }.toSet())
                assertEquals(2, it.pendingActions().size)
            }
        } finally {
            directory.deleteRecursively()
        }
    }
}
