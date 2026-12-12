package ru.bimhouse.crg.field.entry

import androidx.room.Dao
import androidx.room.Entity
import androidx.room.ForeignKey
import androidx.room.PrimaryKey
import androidx.room.Query
import androidx.room.Upsert
import androidx.room.withTransaction
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.decodeFromJsonElement
import kotlinx.serialization.json.jsonObject
import ru.bimhouse.crg.field.join.FieldHttpFailure
import ru.bimhouse.crg.field.parseFieldInstant
import java.io.IOException
import java.time.Instant
import java.time.LocalDate
import java.time.ZoneId
import java.util.UUID

internal const val ASSIGNMENT_TODAY = "today"
internal const val FIELD_ASSIGNMENTS = "/api/field/v1/daily-assignments"
internal const val FIELD_ASSIGNMENT_REPORTS = "/api/field/v1/assignment-reports"
internal const val FIELD_EXTRA_ASSIGNMENT_REPORTS = "$FIELD_ASSIGNMENT_REPORTS/extra"

@Serializable
internal data class FieldAssignmentSnapshot(val snapshotAt: String, val items: List<FieldAssignmentSite>)

@Serializable
internal data class FieldAssignmentSite(
    val constructionId: String,
    val name: String,
    val date: String,
    val timeZoneId: String,
    val items: List<FieldAssignmentWork>,
    val restricted: Boolean = false,
)

@Serializable
internal data class FieldAssignmentWork(
    val dailyAssignmentId: String? = null,
    val scheduleWorkId: String? = null,
    val workTypeId: String,
    val sectionId: String? = null,
    val unitId: String,
    val name: String,
    val sectionName: String? = null,
    val unitName: String? = null,
    val plannedVolume: JsonPrimitive? = null,
    val state: String,
    val scheduleWorkState: String? = null,
    val canTransfer: Boolean,
    val assignmentProof: String? = null,
    val isExtra: Boolean = false,
    val kind: FieldAssignmentKind? = null,
) {
    val identity: String
        get() = scheduleWorkId?.let { "schedule:$it" } ?: "manual:${requireNotNull(dailyAssignmentId)}"
}

@Serializable
internal data class FieldAssignmentKind(
    val id: String, val requiresLocation: Boolean, val requiresMaterials: Boolean, val variants: List<FieldAssignmentVariant>,
)

@Serializable
internal data class FieldAssignmentVariant(val id: String, val name: String)

@Entity(tableName = "field_assignment_snapshots")
internal data class CachedAssignmentSnapshot(@PrimaryKey val scope: String, val sequence: Long, val body: String) {
    fun snapshot(): FieldAssignmentSnapshot = fieldSyncJson.decodeFromString(body)
}

private fun String.isTodaySnapshot() = this == ASSIGNMENT_TODAY || startsWith("$ASSIGNMENT_TODAY/")

@Entity(tableName = "field_assignment_sync")
internal data class FieldAssignmentSyncState(
    @PrimaryKey val id: Int = 1,
    val scope: String? = null,
    val sequence: Long = 0,
    val capable: Boolean = false,
    val blockedDeviceId: String? = null,
    val failure: String? = null,
)

@Entity(tableName = "field_assignment_drafts", primaryKeys = ["reportId", "identity"], foreignKeys = [
    ForeignKey(entity = ReportRecord::class, parentColumns = ["id"], childColumns = ["reportId"], onDelete = ForeignKey.CASCADE),
])
internal data class FieldAssignmentDraft(val reportId: String, val identity: String, val body: String) {
    fun content(): AssignmentDraftContent {
        val json = fieldSyncJson.parseToJsonElement(body).jsonObject
        return if ("line" in json) fieldSyncJson.decodeFromJsonElement(json)
        else AssignmentDraftContent(fieldSyncJson.decodeFromJsonElement(json))
    }

    companion object {
        fun of(reportId: String, site: FieldAssignmentSite, work: FieldAssignmentWork, line: WorkLine) =
            FieldAssignmentDraft(reportId, "${site.constructionId}/${site.date}/${work.identity}",
                fieldSyncJson.encodeToString(AssignmentDraftContent(line, site.constructionId, site.date)))
    }
}

@Serializable
internal data class AssignmentDraftContent(val line: WorkLine, val constructionId: String? = null, val date: String? = null) {
    fun belongsTo(report: ReportRecord): Boolean = forSiteDate(report.constructionId, report.date)

    fun forSiteDate(site: String?, day: String): Boolean = constructionId != null && constructionId == site && date == day
}

@Dao
internal interface FieldAssignmentDao {
    @Query("SELECT * FROM field_assignment_sync WHERE id = 1")
    suspend fun state(): FieldAssignmentSyncState?

    @Upsert
    suspend fun saveState(state: FieldAssignmentSyncState)

    @Query("SELECT * FROM field_assignment_snapshots ORDER BY sequence DESC")
    suspend fun snapshots(): List<CachedAssignmentSnapshot>

    @Query("SELECT sequence FROM field_assignment_snapshots WHERE scope = :scope")
    suspend fun sequence(scope: String): Long?

    @Query("SELECT * FROM field_assignment_snapshots WHERE scope = 'today'")
    suspend fun today(): CachedAssignmentSnapshot?

    @Upsert
    suspend fun saveSnapshot(snapshot: CachedAssignmentSnapshot)

    @Query("SELECT * FROM field_assignment_drafts")
    suspend fun drafts(): List<FieldAssignmentDraft>

    @Query("SELECT * FROM field_assignment_drafts WHERE reportId = :reportId")
    suspend fun drafts(reportId: String): List<FieldAssignmentDraft>

    @Upsert
    suspend fun saveDraft(draft: FieldAssignmentDraft)

    @Query("DELETE FROM field_assignment_drafts WHERE reportId = :reportId AND identity = :identity")
    suspend fun deleteDraft(reportId: String, identity: String)
}

internal data class AssignmentDisplay(
    val loaded: Boolean = false,
    val sites: List<FieldAssignmentSite> = emptyList(),
    val snapshotAt: Instant? = null,
    val missingSites: List<FieldAssignmentSite> = emptyList(),
)

internal fun assignmentDisplay(
    snapshots: List<CachedAssignmentSnapshot>, scope: String, now: Instant, companyZone: ZoneId,
): AssignmentDisplay {
    val decoded = snapshots.sortedByDescending { it.sequence }.map { it.scope to it.snapshot() }
    val knownSites = decoded.flatMap { it.second.items }.distinctBy { it.constructionId }
    val exact = decoded.firstOrNull { it.first == scope }?.second
    fun relevant(site: FieldAssignmentSite, date: String): FieldAssignmentSnapshot? {
        val zone = ZoneId.of(site.timeZoneId)
        return decoded.firstOrNull { (selected, snapshot) ->
            selected == date || (selected.isTodaySnapshot() &&
                (snapshot.items.firstOrNull { it.constructionId == site.constructionId }?.date
                    ?: parseFieldInstant(snapshot.snapshotAt).atZone(zone).toLocalDate().toString()) == date)
        }?.second
    }
    val sites = knownSites.mapNotNull { site ->
        val date = if (scope == ASSIGNMENT_TODAY) now.atZone(ZoneId.of(site.timeZoneId)).toLocalDate().toString() else scope
        val snapshot = relevant(site, date) ?: return@mapNotNull null
        snapshot.items.firstOrNull { it.constructionId == site.constructionId && it.date == date }
            ?.let { it to parseFieldInstant(snapshot.snapshotAt) }
    }
    val missing = if (scope == ASSIGNMENT_TODAY) exact?.items.orEmpty().mapNotNull { site ->
        val date = now.atZone(ZoneId.of(site.timeZoneId)).toLocalDate().toString()
        if (relevant(site, date) != null) null else site.copy(date = date, items = emptyList())
    } else emptyList()
    val zones = knownSites.map { ZoneId.of(it.timeZoneId) }.ifEmpty { listOf(companyZone) }
    val exactInstant = exact?.snapshotAt?.let(::parseFieldInstant) ?: if (scope == ASSIGNMENT_TODAY) null else
        decoded.asSequence().filter { it.first.isTodaySnapshot() }.map { parseFieldInstant(it.second.snapshotAt) }
            .firstOrNull { at -> zones.all { at.atZone(it).toLocalDate().toString() == scope } }
    val current = exactInstant != null && (scope != ASSIGNMENT_TODAY || zones.all {
        now.atZone(it).toLocalDate() == exactInstant.atZone(it).toLocalDate()
    })
    val asOf = (sites.map { it.second } + listOfNotNull(exactInstant.takeIf { current })).minOrNull()
    return AssignmentDisplay(current || sites.isNotEmpty(), sites.map { it.first }.sortedBy { it.name }, asOf, missing)
}

internal class FieldAssignmentStore(private val db: OfflineDatabase) {
    private val dao = db.assignmentDao()

    suspend fun request(scope: String) = db.withTransaction {
        val state = dao.state() ?: FieldAssignmentSyncState()
        if (state.scope != scope) dao.saveState(state.copy(scope = scope, failure = null))
    }

    suspend fun capability(supported: Boolean) = db.withTransaction {
        val state = dao.state() ?: FieldAssignmentSyncState()
        if (state.capable != supported) dao.saveState(state.copy(capable = supported))
    }

    suspend fun receive(deviceId: String, get: suspend (String) -> ByteArray) {
        val scope = dao.state()?.scope ?: return
        receiveScope(deviceId, scope, get)
    }

    suspend fun receiveTodayAndSelection(
        deviceId: String,
        get: suspend (String) -> ByteArray,
        notices: FieldNoticeStore,
        active: suspend () -> Boolean,
    ): Boolean {
        val today = receiveScope(deviceId, ASSIGNMENT_TODAY, get, notices, active)
        dao.state()?.scope?.takeUnless { it == ASSIGNMENT_TODAY }
            ?.let { receiveScope(deviceId, it, get, active = active) }
        return today
    }

    private suspend fun receiveScope(
        deviceId: String,
        scope: String,
        get: suspend (String) -> ByteArray,
        notices: FieldNoticeStore? = null,
        active: suspend () -> Boolean = { true },
    ): Boolean {
        val requested = db.withTransaction {
            if (!active()) return@withTransaction null
            val stored = dao.state()?.takeIf { it.capable } ?: return@withTransaction null
            stored.copy(sequence = stored.sequence + 1).also { dao.saveState(it) }
        } ?: return false
        val query = if (scope == ASSIGNMENT_TODAY) "" else "?date=$scope"
        return try {
            val raw = get(FIELD_ASSIGNMENTS + query).decodeToString()
            val snapshot = fieldSyncJson.decodeFromString<FieldAssignmentSnapshot>(raw)
            validate(snapshot, scope)
            db.withTransaction {
                if (!active() || (dao.sequence(scope) ?: 0) >= requested.sequence) return@withTransaction false
                if (scope == ASSIGNMENT_TODAY) {
                    keepPreviousLocalDates(snapshot)
                    notices?.state()?.let { notices.save(it.assignments(snapshot)) }
                }
                dao.saveSnapshot(CachedAssignmentSnapshot(scope, requested.sequence, raw))
                val latest = dao.state()
                if (latest?.sequence == requested.sequence && latest.scope == scope)
                    dao.saveState(latest.copy(failure = null, blockedDeviceId = null))
                true
            }
        } catch (error: IOException) {
            val revoked = error is FieldHttpFailure && error.reason == "device-revoked"
            val unavailable = error is FieldHttpFailure && error.status == 404
            failed(requested, scope, deviceId.takeIf { revoked }, unavailable, active)
            false
        } catch (_: IllegalArgumentException) {
            failed(requested, scope, null, false, active)
            false
        } catch (_: java.time.DateTimeException) {
            failed(requested, scope, null, false, active)
            false
        }
    }

    private suspend fun keepPreviousLocalDates(incoming: FieldAssignmentSnapshot) {
        val saved = dao.today() ?: return
        val previous = saved.snapshot()
        val before = parseFieldInstant(previous.snapshotAt)
        val after = parseFieldInstant(incoming.snapshotAt)
        val currentSites = (incoming.items + previous.items).distinctBy { it.constructionId }
        val cachedSites = dao.snapshots().asSequence().flatMap { it.snapshot().items.asSequence() }
        val zones = (currentSites.asSequence() + cachedSites).map { it.timeZoneId }.distinct().toList()
            .ifEmpty { ZoneId.getAvailableZoneIds().toList() }
        val changedDate = zones.any { id ->
            val zone = ZoneId.of(id)
            before.atZone(zone).toLocalDate() != after.atZone(zone).toLocalDate()
        }
        val changedSiteZone = incoming.items.any { site ->
            previous.items.any { it.constructionId == site.constructionId && it.date != site.date }
        }
        if (changedDate || changedSiteZone)
            dao.saveSnapshot(saved.copy(scope = "$ASSIGNMENT_TODAY/${saved.sequence}"))
    }

    private suspend fun failed(
        requested: FieldAssignmentSyncState,
        scope: String,
        revoked: String?,
        unavailable: Boolean,
        active: suspend () -> Boolean,
    ) = db.withTransaction {
        if (!active()) return@withTransaction
        val latest = dao.state() ?: return@withTransaction
        if (latest.sequence == requested.sequence && (latest.scope == scope || revoked != null))
                dao.saveState(latest.copy(failure = "Не удалось обновить задания.", blockedDeviceId = revoked ?: latest.blockedDeviceId,
                    capable = latest.capable && !unavailable))
        }

    private fun validate(snapshot: FieldAssignmentSnapshot, scope: String) {
        val at = parseFieldInstant(snapshot.snapshotAt)
        require(snapshot.items.distinctBy { it.constructionId }.size == snapshot.items.size)
        for (site in snapshot.items) {
            UUID.fromString(site.constructionId)
            val localDate = at.atZone(ZoneId.of(site.timeZoneId)).toLocalDate()
            require(LocalDate.parse(site.date) == if (scope == ASSIGNMENT_TODAY) localDate else LocalDate.parse(scope))
            require(site.items.distinctBy { it.identity }.size == site.items.size)
            for (row in site.items) {
                (row.scheduleWorkId ?: row.dailyAssignmentId)?.let(UUID::fromString)
                require(!row.canTransfer || !row.assignmentProof.isNullOrBlank())
            }
        }
    }
}
