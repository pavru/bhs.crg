package ru.bimhouse.crg.field.entry

import android.app.Application
import androidx.lifecycle.ViewModelProvider
import androidx.lifecycle.ViewModelStore
import androidx.test.platform.app.InstrumentationRegistry
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withContext
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.put
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test
import ru.bimhouse.crg.field.join.FieldBinding
import ru.bimhouse.crg.field.join.FieldCredentials
import ru.bimhouse.crg.field.join.Transport
import java.time.Instant
import java.time.ZoneId
import java.util.UUID

class FieldSubmissionTimeTest {
    private val app = InstrumentationRegistry.getInstrumentation().targetContext.applicationContext as Application
    private val deadline = Instant.parse("2026-12-01T14:00:00Z")
    private val zone = ZoneId.of("Europe/Moscow")

    @Test
    fun serverDeadlinesKeepTheSameWindowForBothDraftKinds() = runBlocking {
        for (listed in listOf(true, false)) {
            for (wireTime in listOf("2026-12-01T14:00:00+00:00", deadline.toString())) {
                verifyDraft(listed, wireTime)
            }
        }
    }

    private suspend fun verifyDraft(listed: Boolean, wireTime: String) {
        val device = UUID.randomUUID().toString()
        val credentials = FieldCredentials(
            device, UUID.randomUUID().toString(), "stub-access", "stub-refresh",
            "2026-12-01T00:00:00Z", UUID.randomUUID().toString(),
        )
        val binding = FieldBinding("https://field.example.test", Transport.SYSTEM, null, "MOB-12", credentials, zone.id)
        val owner = requireNotNull(binding.reportOwner)
        val profile = FieldSession(owner, "MOB-12", "", zone, emptyList(), emptyList(), emptyList())
        val id = UUID.randomUUID()
        val constructionId = if (listed) UUID.randomUUID() else null
        val unlistedName = if (listed) null else "Проверка срока подачи"
        val placement = ReportPlacement(zone, constructionId = constructionId, unlistedSiteName = unlistedName)
        val views = ViewModelStore()
        val db = OfflineDatabase.open(app, owner)
        try {
            val row = buildJsonObject {
                put("id", id.toString())
                put("constructionId", constructionId?.toString())
                put("unlistedSiteName", unlistedName)
                put("date", "2026-11-30")
                put("shift", "night")
                put("status", "draft")
                put("hours", 8)
                put("version", "1")
                put(if (listed) "autoSubmitAt" else "windowEndsAt", wireTime)
            }
            val sync = FieldSyncStore(db)
            val store = OfflineReportStore(db)
            val checkpoint = sync.openReportFeed(device)
            sync.applyReportPage(checkpoint, FieldReportPage(listOf(row), emptyList(), 1, false))
            store.reconcileReports(profile)
            val draft = requireNotNull(store.report(id)).report
            assertEquals(wireTime, draft.windowEndsAt)
            val before = deadline.minusSeconds(1)
            assertEquals(Shift.NIGHT, store.suggested(placement, before).shift)
            assertEquals(Shift.DAY, store.suggested(placement, deadline).shift)
            withContext(Dispatchers.Main) {
                val model = ViewModelProvider(views, ViewModelProvider.AndroidViewModelFactory.getInstance(app))[EntryModel::class.java]
                model.applyBinding(binding)
                assertEquals(id.toString(), model.night(before)?.report?.id)
                assertNull(model.night(deadline))
            }
            val submitted = store.submit(id, draft.revision, LocalAction(UUID.randomUUID(), deadline.plusSeconds(1)))
            assertEquals(ReportStatus.SUBMITTED, submitted.report.status)
            assertEquals(deadline.toString(), submitted.report.submittedAt)
        } finally {
            withContext(Dispatchers.Main) { views.clear() }
            FieldExchangeSchedule(app).stop(owner)
            db.close()
            app.deleteDatabase(owner.databaseName())
        }
    }
}
