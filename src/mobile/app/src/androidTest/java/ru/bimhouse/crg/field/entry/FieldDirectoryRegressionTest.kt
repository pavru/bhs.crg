package ru.bimhouse.crg.field.entry

import android.net.Uri
import androidx.test.platform.app.InstrumentationRegistry
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.put
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import ru.bimhouse.crg.field.join.FieldHttpFailure
import java.time.Instant
import java.time.ZoneId
import java.util.UUID

class FieldDirectoryRegressionTest {
    @Test
    fun limitDoesNotRestartTheDirectoryAfterReopeningRoom() = runBlocking {
        val now = Instant.parse("2026-11-30T23:00:00Z")
        val sites = List(24) { site(UUID.randomUUID()) }
        val paths = mutableListOf<String>()
        var refused: String? = null
        withDatabase { owner ->
            open(owner) { db ->
                val sync = FieldReferenceSync(FieldSyncStore(db)) { path ->
                    if (paths.size == 300) {
                        refused = path
                        throw FieldHttpFailure(429, null)
                    }
                    paths += path
                    page(path, sites)
                }
                val result = runCatching { sync.receiveDirectory(now, "device") }
                assertEquals(429, (result.exceptionOrNull() as? FieldHttpFailure)?.status)
            }
            open(owner) { db ->
                val store = FieldSyncStore(db)
                val resumed = mutableListOf<String>()
                val sync = FieldReferenceSync(store) { path ->
                    resumed += path
                    page(path, sites)
                }
                val nextDay = now.plusSeconds(7200)
                sync.receiveDirectory(nextDay, "device")
                assertEquals(3, resumed.size)
                assertEquals(refused, resumed.first())
                assertTrue(resumed.none(paths::contains))
                assertEquals(303, (paths + resumed).distinct().size)
                // Наблюдение ещё не ушло, поэтому перезапуск после 429 на нём не загружает справочники заново.
                sync.receiveDirectory(nextDay, "device")
                assertEquals(3, resumed.size)
                sync.completeDirectory()
                assertEquals(null, store.startDirectory("device", "2026-12-01").lastScope)
            }
        }
    }

    @Test
    fun nightShiftUsesCrewForItsStartDateAfterRoomReopens() = runBlocking {
        val now = Instant.parse("2026-11-30T16:30:00Z")
        val zone = ZoneId.of("Asia/Vladivostok")
        val today = now.atZone(zone).toLocalDate()
        val yesterday = today.minusDays(1)
        val construction = UUID.randomUUID()
        withDatabase { owner ->
            open(owner) { db ->
                val sync = FieldReferenceSync(FieldSyncStore(db)) { path ->
                    val url = Uri.parse(path)
                    val kind = url.lastPathSegment
                    val date = url.getQueryParameter("date")
                    val rows = when (kind) {
                        "sites" -> listOf(site(construction))
                        "participants" -> listOf(buildJsonObject {
                            put("id", date)
                            put("fullName", if (date == yesterday.toString()) "Вчерашний коллега" else "Сегодняшний коллега")
                        })
                        else -> emptyList()
                    }
                    fieldSyncJson.encodeToString(FieldReferencePage(rows, "ok", replace = true, more = false, cursor = path))
                        .encodeToByteArray()
                }
                sync.receiveDirectory(now)
            }
            open(owner) { db ->
                val profile = FieldSyncStore(db).directory(
                    FieldSession(owner, "MOB-08", "", zone, emptyList(), emptyList(), emptyList()), now,
                )
                val report = OfflineReportStore(db).create(UUID.randomUUID(),
                    ReportInput(ReportPlacement(zone, construction, zone), yesterday, Shift.NIGHT),
                    LocalAction(UUID.randomUUID(), now))
                assertEquals("Сегодняшний коллега", profile.site(construction.toString())?.crew?.single()?.name)
                assertEquals("Вчерашний коллега", profile.siteForReport(report.report)?.crew?.single()?.name)
                assertFalse(profile.siteForReport(report.report)?.crew.orEmpty().any { it.id == today.toString() })
            }
        }
    }

    private fun site(id: UUID) = buildJsonObject {
        put("id", id.toString())
        put("name", "Стройка")
        put("timeZoneId", "Asia/Vladivostok")
    }

    private fun page(path: String, sites: List<JsonObject>): ByteArray {
        val items = if (Uri.parse(path).lastPathSegment == "sites") sites else emptyList()
        return fieldSyncJson.encodeToString(FieldReferencePage(items, "ok", replace = true, more = false, cursor = path))
            .encodeToByteArray()
    }

    private val context get() = InstrumentationRegistry.getInstrumentation().targetContext

    private suspend fun withDatabase(test: suspend (ReportOwner) -> Unit) {
        val owner = ReportOwner("directory-regression", UUID.randomUUID())
        try { test(owner) } finally { context.deleteDatabase(owner.databaseName()) }
    }

    private suspend fun open(owner: ReportOwner, test: suspend (OfflineDatabase) -> Unit) {
        val db = OfflineDatabase.open(context, owner)
        try { test(db) } finally { db.close() }
    }
}
