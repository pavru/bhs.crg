package ru.bimhouse.crg.field.entry

import androidx.room.Dao
import androidx.room.Entity
import androidx.room.PrimaryKey
import androidx.room.Query
import androidx.room.Upsert
import androidx.room.withTransaction
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.JsonObject
import java.time.Instant
import java.time.LocalDate
import java.time.ZoneId
import java.util.UUID

@Entity(tableName = "field_notification_state")
internal data class FieldNotificationRecord(
    @PrimaryKey val id: Int = 0,
    val binding: String,
    val body: String,
)

@Dao
internal interface FieldNotificationDao {
    @Query("SELECT * FROM field_notification_state WHERE id = 0")
    suspend fun state(): FieldNotificationRecord?

    @Upsert
    suspend fun save(record: FieldNotificationRecord)
}

@Serializable
internal enum class FieldNoticeKind { RETURN, ASSIGNMENTS, UPDATE }

@Serializable
internal data class FieldNotice(
    val kind: FieldNoticeKind,
    val token: String = UUID.randomUUID().toString(),
    val reportId: String? = null,
    val requiredUpdate: Boolean = false,
    val targetVersion: Int? = null,
)

@Serializable
internal data class ReturnNoticeState(
    val eventSeq: Long,
    val notice: FieldNotice? = null,
    val pending: Boolean = false,
)

@Serializable
internal data class AssignmentNoticeKey(val key: String, val date: String, val zone: String) {
    fun isCurrent(now: Instant): Boolean = date == localDate(now).toString()

    fun retain(now: Instant): Boolean = date >= localDate(now).minusDays(1).toString()

    fun expiresAt(): Instant = LocalDate.parse(date).plusDays(1).atStartOfDay(ZoneId.of(zone)).toInstant()

    private fun localDate(now: Instant) = now.atZone(ZoneId.of(zone)).toLocalDate()
}

@Serializable
internal data class FieldNoticeState(
    val reportBaseline: Boolean = false,
    val reportSurvey: Boolean = true,
    val returns: Map<String, ReturnNoticeState> = emptyMap(),
    val assignmentBaseline: Boolean = false,
    val seenAssignments: Set<AssignmentNoticeKey> = emptySet(),
    val activeAssignments: Set<AssignmentNoticeKey> = emptySet(),
    val assignmentNotice: FieldNotice? = null,
    val assignmentPending: Boolean = false,
    val routes: Map<String, FieldNotice> = emptyMap(),
    val shownVersions: Set<Int> = emptySet(),
    val updateVersion: Int? = null,
    val updateNotice: FieldNotice? = null,
    val updatePending: Boolean = false,
) {
    fun report(body: JsonObject): FieldNoticeState {
        val id = body.requiredFieldId()
        val previous = returns[id]
        val active = body.fieldText("status") == "returned"
        val seq = (body["lastReturn"] as? JsonObject)?.fieldText("eventSeq")?.toLongOrNull()
        if (seq == null || seq <= (previous?.eventSeq ?: 0)) {
            return if (!active && previous?.notice != null) cancelReturn(id) else this
        }
        val notice = if (reportBaseline && active) FieldNotice(FieldNoticeKind.RETURN, reportId = id) else null
        return copy(returns = returns + (id to ReturnNoticeState(seq, notice, pending = notice != null)))
    }

    fun cancelReturn(id: String): FieldNoticeState {
        val previous = returns[id] ?: return this
        return copy(returns = returns + (id to previous.copy(notice = null, pending = false)))
    }

    fun assignments(snapshot: FieldAssignmentSnapshot): FieldNoticeState {
        val now = ru.bimhouse.crg.field.parseFieldInstant(snapshot.snapshotAt)
        val seenKeys = seenAssignments.mapTo(hashSetOf()) { it.key }
        val retained = seenAssignments.filter { it.retain(now) }.associateBy { it.key }
        val items = snapshot.items.flatMap { site ->
            site.items.map { row ->
                AssignmentNoticeKey("${site.constructionId}/${site.date}/${row.identity}", site.date, site.timeZoneId) to row.canTransfer
            }
        }
        val available = items.filter { it.second }.map { it.first }
        val added = if (assignmentBaseline) available.filter { it.key !in seenKeys }.toSet() else emptySet()
        val activeKeys = activeAssignments.mapTo(hashSetOf()) { it.key }
        val active = available.filter { it.key in activeKeys || it in added }.toSet()
        return copy(
            assignmentBaseline = true,
            seenAssignments = (retained + items.associate { (item, _) -> item.key to item }).values.toSet(),
            activeAssignments = active,
            assignmentNotice = when {
                added.isNotEmpty() -> FieldNotice(FieldNoticeKind.ASSIGNMENTS)
                active.isNotEmpty() -> assignmentNotice
                else -> null
            },
            assignmentPending = active.isNotEmpty() && (assignmentPending || added.isNotEmpty()),
        )
    }

    fun update(version: Int?, required: Boolean = false): FieldNoticeState {
        if (version == null) return copy(updateVersion = null, updateNotice = null, updatePending = false)
        if (version == updateVersion && updateNotice != null) {
            return copy(updateNotice = updateNotice.copy(requiredUpdate = required))
        }
        val notice = if (version in shownVersions) null else FieldNotice(FieldNoticeKind.UPDATE, requiredUpdate = required, targetVersion = version)
        return copy(updateVersion = version, updateNotice = notice, updatePending = notice != null)
    }
}

internal class FieldNoticeStore(private val db: OfflineDatabase, val binding: String) {
    private val dao = db.notificationDao()

    suspend fun activate(active: suspend () -> Boolean): Boolean = db.withTransaction {
        if (!active()) return@withTransaction false
        if (dao.state()?.binding != binding) save(FieldNoticeState())
        true
    }

    suspend fun state(): FieldNoticeState? = dao.state()?.takeIf { it.binding == binding }
        ?.let { fieldSyncJson.decodeFromString<FieldNoticeState>(it.body) }

    suspend fun save(state: FieldNoticeState) =
        dao.save(FieldNotificationRecord(binding = binding, body = fieldSyncJson.encodeToString(state)))

    suspend fun change(update: (FieldNoticeState) -> FieldNoticeState) = db.withTransaction {
        state()?.let { current ->
            val next = update(current)
            if (next != current) save(next)
        }
    }

    suspend fun publishChecked(
        kinds: Set<FieldNoticeKind>,
        now: Instant,
        active: suspend () -> Boolean,
        notifications: FieldNotifications,
    ) = db.withTransaction {
        val previous = state() ?: return@withTransaction
        var current = previous
        if (!active()) return@withTransaction
        val reports = FieldSyncStore(db)
        for ((id, returned) in current.returns) {
            if (returned.notice != null && reports.fieldReport(id)?.fieldText("status") != "returned")
                current = current.cancelReturn(id)
        }
        val assignments = current.activeAssignments.filter { it.isCurrent(now) }.toSet()
        val assignmentsExpire = assignments.maxOfOrNull { it.expiresAt().toEpochMilli() }
        current = current.copy(
            activeAssignments = assignments,
            assignmentNotice = current.assignmentNotice.takeIf { assignmentsExpire != null },
            assignmentPending = current.assignmentPending && assignmentsExpire != null,
        )
        val routes = current.routes.toMutableMap()
        fun show(notice: FieldNotice, expiresAt: Long? = null): Boolean {
            if (!notifications.show(binding, notice, expiresAt = expiresAt)) return false
            routes[notice.token] = notice
            return true
        }
        val tokens = current.returns.values.mapNotNull { it.notice?.token }.toMutableSet()
        current.assignmentNotice?.let { tokens.add(it.token) }
        current.updateNotice?.let { tokens.add(it.token) }
        notifications.reconcile(binding, tokens)
        if (FieldNoticeKind.RETURN in kinds && !current.reportSurvey) {
            current = current.copy(returns = current.returns.mapValues { (_, returned) ->
                if (!returned.pending || returned.notice == null) returned
                else {
                    val shown = show(returned.notice)
                    returned.copy(notice = returned.notice.takeIf { shown }, pending = false)
                }
            })
        }
        if (FieldNoticeKind.ASSIGNMENTS in kinds && current.assignmentPending) {
            val notice = current.assignmentNotice
            val shown = notice != null && show(notice, assignmentsExpire)
            current = current.copy(assignmentPending = false, assignmentNotice = notice.takeIf { shown })
        } else if (!current.assignmentPending) {
            current.assignmentNotice?.let { notifications.show(binding, it, refresh = true, expiresAt = assignmentsExpire) }
        }
        if (FieldNoticeKind.UPDATE in kinds) {
            val notice = current.updateNotice
            val version = current.updateVersion
            if (notice != null && version != null) {
                if (current.updatePending && show(notice)) {
                    current = current.copy(updatePending = false, shownVersions = current.shownVersions + version)
                } else if (!current.updatePending) notifications.show(binding, notice, refresh = true)
            }
        }
        val recent = routes.entries.filterNot { it.key in tokens }.takeLast(32).associate { it.toPair() }
        val next = current.copy(routes = recent + routes.filterKeys { it in tokens })
        if (next != previous) save(next)
    }

    suspend fun notice(token: String, now: Instant): Pair<FieldNotice, Boolean>? {
        val state = state() ?: return null
        val notice = state.routes[token] ?: return null
        val current = when (notice.kind) {
            FieldNoticeKind.RETURN -> {
                val id = requireNotNull(notice.reportId)
                state.returns[id]?.notice?.token == token && FieldSyncStore(db).fieldReport(id)?.fieldText("status") == "returned"
            }
            FieldNoticeKind.ASSIGNMENTS -> state.assignmentNotice?.token == token && state.activeAssignments.any { it.isCurrent(now) }
            FieldNoticeKind.UPDATE -> state.updateNotice?.token == token
        }
        return notice to current
    }
}
