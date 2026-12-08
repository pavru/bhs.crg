package ru.bimhouse.crg.field.entry

import android.app.NotificationManager
import androidx.test.platform.app.InstrumentationRegistry
import kotlinx.coroutines.delay
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.put
import org.junit.After
import org.junit.Assert.*
import org.junit.Test
import java.time.Instant
import java.util.UUID

class FieldNoticeRoomTest {
    private val context = InstrumentationRegistry.getInstrumentation().targetContext
    private val owner = ReportOwner("notice-test", UUID.randomUUID())
    private val binding = owner.instanceKey + owner.employeeId
    private val target = UUID.randomUUID().toString()

    @After
    fun cleanup() {
        FieldNotifications(context).cancel(binding)
        context.deleteDatabase(owner.databaseName())
    }

    @Test
    fun baselineKeepsLiveCursorAndResumesAfterRestart() = runBlocking {
        withHistoryDatabase(context, owner) { db ->
            val cached = FieldSyncStore(db)
            val previous = cached.openReportFeed("device")
            assertTrue(cached.applyReportPage(previous, page(20, "returned", 20, supports = false)))
            val notices = FieldNoticeStore(db, binding)
            assertTrue(notices.activate { true })
            val sync = FieldSyncStore(db, notices)
            assertTrue(sync.applyReportPage(requireNotNull(sync.reportFeed()), page(20, "returned", 20)))
            assertEquals(20L, sync.reportFeed()?.cursor)
            assertEquals(0L, sync.reportFeed()?.requestCursor)
            assertFalse(requireNotNull(notices.state()).reportBaseline)
        }
        withHistoryDatabase(context, owner) { db ->
            val notices = FieldNoticeStore(db, binding)
            assertTrue(notices.activate { true })
            val sync = FieldSyncStore(db, notices)
            val checkpoint = requireNotNull(sync.reportFeed())
            assertTrue(sync.applyReportPage(checkpoint, page(20, "returned", 20)))
            assertFalse(sync.applyReportPage(checkpoint, page(20, "returned", 20)))
            assertTrue(requireNotNull(notices.state()).reportBaseline)
            assertNull(notices.state()?.returns?.get(target)?.notice)
            assertTrue(sync.applyReportPage(requireNotNull(sync.reportFeed()), page(21, "returned", 21)))
            val token = notices.state()?.returns?.get(target)?.notice?.token
            assertNotNull(token)
            assertTrue(sync.applyReportPage(requireNotNull(sync.reportFeed()), page(22, "returned", 21)))
            assertEquals(token, notices.state()?.returns?.get(target)?.notice?.token)
            assertTrue(sync.applyReportPage(requireNotNull(sync.reportFeed()), page(23, "submitted", 21)))
            assertNull(notices.state()?.returns?.get(target)?.notice)

            assertTrue(sync.applyReportPage(requireNotNull(sync.reportFeed()), page(24, "returned", 24, supports = false)))
            assertTrue(requireNotNull(notices.state()).reportSurvey)
            assertNull(notices.state()?.returns?.get(target)?.notice)
            val restored = FieldReportPage(emptyList(), emptyList(), 24, more = false,
                supportsReturnHistory = true, supportsReturnEventSeq = true)
            assertTrue(sync.applyReportPage(requireNotNull(sync.reportFeed()), restored))
            assertEquals(0L, sync.reportFeed()?.requestCursor)
            assertTrue(sync.applyReportPage(requireNotNull(sync.reportFeed()), page(24, "returned", 24)))
            assertTrue(notices.state()?.returns?.get(target)?.pending == true)
            val removed = restored.copy(cursor = 25, deleted = listOf(FieldReportDeletion(target, 25)))
            assertTrue(sync.applyReportPage(requireNotNull(sync.reportFeed()), removed))
            assertNull(notices.state()?.returns?.get(target)?.notice)

            val replacement = FieldNoticeStore(db, "replacement")
            assertTrue(replacement.activate { true })
            assertNull(notices.state())
            assertFalse(notices.activate { false })
            assertFalse(requireNotNull(replacement.state()).reportBaseline)
        }
    }

    @Test
    fun publishedUpdateSurvivesProcessStateAndClearsWithoutRepeatingRelease() = runBlocking {
        val notifications = FieldNotifications(context)
        // The isolated device grants the Android 13 permission before this test.
        org.junit.Assume.assumeTrue(notifications.allowed())
        val manager = context.getSystemService(NotificationManager::class.java)
        val version = context.installedFieldVersion() + 1
        val now = Instant.now()
        lateinit var token: String
        withHistoryDatabase(context, owner) { db ->
            val store = FieldNoticeStore(db, binding)
            assertTrue(store.activate { true })
            store.change { it.update(version) }
            store.publishChecked(setOf(FieldNoticeKind.UPDATE), now, { true }, notifications)
            token = requireNotNull(store.state()?.updateNotice?.token)
            assertEquals(setOf(version), store.state()?.shownVersions)
            withTimeout(3_000) {
                while (manager.activeNotifications.none { it.tag == "field-work/$token" }) delay(25)
            }
        }
        withHistoryDatabase(context, owner) { db ->
            val store = FieldNoticeStore(db, binding)
            assertEquals(true, store.notice(token, now)?.second)
            store.change { it.update(version, required = true) }
            assertEquals(token, store.state()?.updateNotice?.token)
            store.publishChecked(setOf(FieldNoticeKind.UPDATE), now, { true }, notifications)
            notifications.cancelInstalledUpdate(binding, version)
            store.change { it.update(null) }
            withTimeout(3_000) {
                while (manager.activeNotifications.any { it.tag == "field-work/$token" }) delay(25)
            }
            assertEquals(false, store.notice(token, now)?.second)
            store.change { it.update(version) }
            assertNull(store.state()?.updateNotice)
        }
    }

    private fun page(seq: Long, status: String, event: Long, supports: Boolean = true) = FieldReportPage(
        listOf(buildJsonObject {
            put("id", target)
            put("seq", seq)
            put("status", status)
            put("lastReturn", buildJsonObject {
                put("comment", "Уточнить")
                put("returnedAt", "2026-12-07T10:00:00Z")
                if (supports) put("eventSeq", event)
            })
        }), emptyList(), seq, more = false, supportsReturnHistory = true, supportsReturnEventSeq = supports,
    )
}
