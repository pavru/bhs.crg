package ru.bimhouse.crg.field.entry

import android.app.Application
import androidx.lifecycle.ViewModelProvider
import androidx.lifecycle.ViewModelStore
import androidx.test.platform.app.InstrumentationRegistry
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeout
import kotlinx.serialization.json.buildJsonArray
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.put
import org.junit.Assert.assertEquals
import org.junit.Test
import ru.bimhouse.crg.field.join.FieldBinding
import ru.bimhouse.crg.field.join.FieldCredentials
import ru.bimhouse.crg.field.join.Transport
import java.util.UUID

class FieldHoursRegressionTest {
    @Test
    fun submittingSelectedDraftUsesNewOfficeHoursWithoutWritingAnEdit() = runBlocking {
        val app = InstrumentationRegistry.getInstrumentation().targetContext.applicationContext as Application
        val device = UUID.randomUUID().toString()
        val credentials = FieldCredentials(
            device, UUID.randomUUID().toString(), "stub-access", "stub-refresh", "2026-12-01T00:00:00Z", UUID.randomUUID().toString(),
        )
        val binding = FieldBinding("https://field.example.test", Transport.SYSTEM, null, "MOB-08", credentials, "Europe/Moscow")
        val owner = requireNotNull(binding.reportOwner)
        val db = OfflineDatabase.open(app, owner)
        val views = ViewModelStore()
        val id = UUID.randomUUID().toString()
        val site = UUID.randomUUID().toString()
        val workLine = buildJsonObject {
            put("id", UUID.randomUUID().toString())
            put("workTypeId", UUID.randomUUID().toString())
            put("unitId", UUID.randomUUID().toString())
            put("volume", 1)
        }
        suspend fun acceptHours(hours: Int, cursor: Long) {
            val sync = FieldSyncStore(db)
            val checkpoint = sync.openReportFeed(device)
            val row = buildJsonObject {
                put("id", id)
                put("constructionId", site)
                put("date", "2026-11-30")
                put("shift", "day")
                put("status", "draft")
                put("hours", hours)
                put("version", cursor.toString())
                put("lines", buildJsonArray { add(workLine) })
            }
            sync.applyReportPage(checkpoint, FieldReportPage(listOf(row), emptyList(), cursor, false))
        }
        try {
            acceptHours(6, 1)
            OfflineReportStore(db).reconcileReports(
                FieldSession(owner, "MOB-08", "", java.time.ZoneId.of("Europe/Moscow"), emptyList(), emptyList(), emptyList()),
            )
            withContext(Dispatchers.Main) {
                val model = ViewModelProvider(views, ViewModelProvider.AndroidViewModelFactory.getInstance(app))[EntryModel::class.java]
                model.applyBinding(binding)
                model.open(id)
                assertEquals("6", model.hoursText)
                acceptHours(8, 2)
                withTimeout(5000) { while (model.current?.report?.hours != "8") delay(25) }
                assertEquals("8", model.hoursText)
                model.submit()
                withTimeout(5000) { while (model.saving) delay(25) }
            }
            val actions = FieldDeliveryStore(db).pending()
            assertEquals(ReportAction.SUBMIT, actions.single().action)
            assertEquals("8", actions.single().snapshot().report.hours)
        } finally {
            withContext(Dispatchers.Main) { views.clear() }
            FieldExchangeSchedule(app).stop(owner)
            db.close()
            app.deleteDatabase(owner.databaseName())
        }
    }
}
