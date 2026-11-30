package ru.bimhouse.crg.field.entry

import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.boolean
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.contentOrNull
import java.net.URLEncoder
import java.time.Instant
import java.time.LocalDate
import java.time.ZoneId
import java.time.ZoneOffset
import java.util.UUID

internal data class ReferenceScope(val kind: String, val date: LocalDate? = null, val site: UUID? = null) {
    val key = "$kind/${date ?: ""}/${site ?: ""}"

    fun path(cursor: String?): String = "/api/field/v1/references/$kind?" + buildList {
        add("limit=100")
        date?.let { add("date=$it") }
        site?.let { add("siteId=$it") }
        cursor?.let { add("cursor=" + URLEncoder.encode(it, Charsets.UTF_8.name())) }
    }.joinToString("&")
}

internal class FieldReferenceSync(
    private val store: FieldSyncStore,
    private val get: suspend (String) -> ByteArray,
) {
    suspend fun receive(scope: ReferenceScope) {
        do {
            val cursor = store.referenceCursor(scope.key)
            val page = fieldSyncJson.decodeFromString<FieldReferencePage>(get(scope.path(cursor)).decodeToString())
            val applied = store.applyReferencePage(scope.key, cursor, page)
        } while (!applied || page.more)
    }

    suspend fun receiveReports(deviceId: String) {
        var checkpoint = store.openReportFeed(deviceId)
        do {
            val page = fieldSyncJson.decodeFromString<FieldReportPage>(
                get("/api/field/v1/reports?since=${checkpoint.cursor}&limit=50").decodeToString(),
            )
            if (store.applyReportPage(checkpoint, page) && !page.more) return
            checkpoint = store.reportFeed()?.takeIf { it.deviceId == deviceId } ?: return
        } while (true)
    }

    suspend fun receiveDirectory(now: Instant) {
        for (kind in listOf("classifier", "units", "materials")) receive(ReferenceScope(kind))
        for (date in fieldDirectoryDates(now)) {
            val sites = ReferenceScope("sites", date)
            receive(sites)
            receive(ReferenceScope("sections", date))
            receive(ReferenceScope("positions", date))
            for (site in store.reference(sites.key)?.items.orEmpty()) {
                val id = UUID.fromString(site.fieldText("id"))
                for (kind in listOf("participants", "issued-materials", "estimated-materials")) {
                    receive(ReferenceScope(kind, date, id))
                }
            }
        }
    }
}

// Одно мгновение приходится на разные даты в поясах строек. Загружаем и обе возможные даты ночной смены.
internal fun fieldDirectoryDates(now: Instant): List<LocalDate> {
    val date = now.atZone(ZoneOffset.UTC).toLocalDate()
    return (-2L..1L).map(date::plusDays)
}

internal suspend fun FieldSyncStore.directory(session: FieldSession, now: Instant): FieldSession {
    suspend fun rows(kind: String, date: LocalDate? = null, site: UUID? = null): List<JsonObject> =
        reference(ReferenceScope(kind, date, site).key)?.items.orEmpty()

    val dates = fieldDirectoryDates(now)
    val companyZone = reference(ReferenceScope("sites", now.atZone(session.companyZone).toLocalDate()).key)
        ?.metadata?.fieldText("companyTimeZoneId")?.let(ZoneId::of) ?: session.companyZone
    val candidates = dates.flatMap { date -> rows("sites", date).map { date to it } }
    val relevant = candidates.groupBy { (_, site) -> site.fieldText("id") }.values.mapNotNull { entries ->
        val zone = entries.first().second.fieldText("timeZoneId")?.let(ZoneId::of) ?: companyZone
        val today = now.atZone(zone).toLocalDate()
        entries.find { it.first == today } ?: entries.find { it.first == today.minusDays(1) }
    }
    return session.copy(
        companyZone = companyZone,
        sites = relevant.map { (date, site) ->
            val id = UUID.fromString(site.fieldText("id"))
            EntrySite(
                id, requireNotNull(site.fieldText("name")), site.fieldText("timeZoneId")?.let(ZoneId::of),
                rows("sections", date).filter { it.fieldText("constructionId") == id.toString() }.map { it.choice("name") },
                rows("positions", date).filter { it.fieldText("constructionId") == id.toString() }
                    .mapNotNull { it.fieldText("workTypeId") }.toSet(),
                rows("participants", date, id).map { it.choice("fullName") },
            )
        },
        works = rows("classifier").filterNot { it.isArchived() }.map { work ->
            EntryWork(
                requireNotNull(work.fieldText("id")), requireNotNull(work.fieldText("displayName")), work.fieldText("unitId").orEmpty(),
                work["variants"]?.jsonArray.orEmpty().map { it.jsonObject }.filterNot { it.isArchived() }.map { it.choice("name") },
                work["requiresLocation"]?.jsonPrimitive?.boolean == true,
                work["requiresMaterials"]?.jsonPrimitive?.boolean == true,
            )
        },
        units = rows("units").filterNot { it.isArchived() }.map { it.choice("name") },
        materials = rows("materials").map { it.choice("displayName") },
    )
}

internal fun JsonObject.fieldText(name: String): String? = get(name)?.jsonPrimitive?.contentOrNull
private fun JsonObject.isArchived(): Boolean = get("archived")?.jsonPrimitive?.boolean == true
private fun JsonObject.choice(label: String) = EntryChoice(requireNotNull(fieldText("id")), requireNotNull(fieldText(label)))
