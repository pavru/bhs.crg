package ru.bimhouse.crg.field.entry

import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.boolean
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.contentOrNull
import ru.bimhouse.crg.field.join.FieldHttpFailure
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

internal data class ReportFeedResult(val reportsRead: Boolean, val warning: String?)

internal class FieldReferenceSync(
    private val store: FieldSyncStore,
    private val get: suspend (String) -> ByteArray,
) {
    suspend fun receive(scope: ReferenceScope, traversal: DirectoryTraversal? = null) {
        do {
            val cursor = store.referenceCursor(scope.key)
            val page = fieldSyncJson.decodeFromString<FieldReferencePage>(get(scope.path(cursor)).decodeToString())
            val applied = store.applyReferencePage(scope.key, cursor, page, traversal)
        } while (!applied || page.more)
    }

    suspend fun receiveReportFeeds(
        nonProject: NonProjectSync, capable: Boolean, deviceId: String, active: suspend () -> Boolean,
    ): ReportFeedResult {
        // Сервер мог смениться после чтения признака поддержки. Только 404
        // дополнительного маршрута допускает продолжение обычного обмена.
        val warning = try {
            nonProject.receive(capable, deviceId, get, active)
            null
        } catch (error: FieldHttpFailure) {
            if (error.status != 404) throw error
            "nonproject-read-unavailable"
        }
        return ReportFeedResult(receiveReports(deviceId, active), warning)
    }

    suspend fun receiveReports(deviceId: String, active: suspend () -> Boolean = { true }): Boolean {
        var checkpoint = store.openReportFeed(deviceId)
        do {
            if (!active()) return false
            val page = fieldSyncJson.decodeFromString<FieldReportPage>(
                get("/api/field/v1/reports?since=${checkpoint.requestCursor}&limit=50").decodeToString(),
            )
            val applied = store.applyReportPage(checkpoint, page)
            val next = store.reportFeed()?.takeIf { it.deviceId == deviceId } ?: return false
            if (applied && !page.more && next.historyCursor == null &&
                (checkpoint.historyCursor == null || page.supportsReturnHistory)) return true
            checkpoint = next
        } while (true)
    }

    suspend fun receiveDirectory(now: Instant, deviceId: String = "") {
        val anchor = now.atZone(ZoneOffset.UTC).toLocalDate()
        val traversal = store.startDirectory(deviceId, anchor.toString())
        var resumeAfter = traversal.lastScope
        suspend fun visit(scope: ReferenceScope) {
            if (resumeAfter == null) receive(scope, traversal)
            else if (resumeAfter == scope.key) resumeAfter = null
        }

        for (kind in listOf("classifier", "units", "materials")) visit(ReferenceScope(kind))
        for (date in fieldDirectoryDates(LocalDate.parse(traversal.anchorDay))) {
            val sites = ReferenceScope("sites", date)
            visit(sites)
            visit(ReferenceScope("sections", date))
            visit(ReferenceScope("positions", date))
            for (site in store.reference(sites.key)?.items.orEmpty()) {
                val id = UUID.fromString(site.fieldText("id"))
                for (kind in listOf("participants", "issued-materials", "estimated-materials")) {
                    visit(ReferenceScope(kind, date, id))
                }
            }
        }
        check(resumeAfter == null)
    }

    suspend fun completeDirectory() = store.completeDirectory()
}

// Одно мгновение приходится на разные даты в поясах строек. Загружаем и обе возможные даты ночной смены.
internal fun fieldDirectoryDates(now: Instant): List<LocalDate> =
    fieldDirectoryDates(now.atZone(ZoneOffset.UTC).toLocalDate())

private fun fieldDirectoryDates(anchor: LocalDate): List<LocalDate> = (-2L..1L).map(anchor::plusDays)

internal suspend fun FieldSyncStore.directory(session: FieldSession, now: Instant): FieldSession {
    suspend fun rows(kind: String, date: LocalDate? = null, site: UUID? = null): List<JsonObject> =
        reference(ReferenceScope(kind, date, site).key)?.items.orEmpty()

    val dates = fieldDirectoryDates(now)
    val companyZone = reference(ReferenceScope("sites", now.atZone(session.companyZone).toLocalDate()).key)
        ?.metadata?.fieldText("companyTimeZoneId")?.let(ZoneId::of) ?: session.companyZone
    val datedSites = dates.associate { date ->
        val sections = rows("sections", date).groupBy { it.fieldText("constructionId") }
        val positions = rows("positions", date).groupBy { it.fieldText("constructionId") }
        date.toString() to rows("sites", date).map { site ->
            val id = UUID.fromString(site.fieldText("id"))
            EntrySite(
                id, requireNotNull(site.fieldText("name")), site.fieldText("timeZoneId")?.let(ZoneId::of),
                sections[id.toString()].orEmpty().map { it.choice("name") },
                positions[id.toString()].orEmpty().mapNotNull { it.fieldText("workTypeId") }.toSet(),
                rows("participants", date, id).map { it.choice("fullName") },
            )
        }
    }
    val candidates = datedSites.flatMap { (date, sites) -> sites.map { date to it } }
    val relevant = candidates.groupBy { (_, site) -> site.id }.values.mapNotNull { entries ->
        val zone = entries.first().second.zone ?: companyZone
        val today = now.atZone(zone).toLocalDate()
        (entries.find { it.first == today.toString() }
            ?: entries.find { it.first == today.minusDays(1).toString() })?.second
    }
    return session.copy(
        companyZone = companyZone,
        sites = relevant,
        datedSites = datedSites,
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
