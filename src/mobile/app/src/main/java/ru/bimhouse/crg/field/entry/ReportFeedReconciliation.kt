package ru.bimhouse.crg.field.entry

import androidx.room.withTransaction
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import java.time.LocalDate

internal suspend fun OfflineDao.replaceLines(reportId: String, lines: List<WorkLine>) {
    deleteLines(reportId)
    insertLines(lines.mapIndexed { index, line -> ReportLineRecord(reportId, index, line) })
}

internal suspend fun OfflineDao.loadReport(report: ReportRecord): LocalReport =
    LocalReport(report, lines(report.id).map { it.value })

private data class ReportFeedChange(
    val id: String,
    val owner: FieldDeliveryState?,
    val alias: FieldDeliveryState?,
    val body: JsonObject?,
)

// Вызывается внутри транзакции. Все кандидаты представляют один серверный отчёт.
internal suspend fun OfflineDatabase.removeCleanNonProjectCopies(
    keeper: String, copies: List<FieldDeliveryState>, queued: Set<String>, draftKeys: Set<String>,
): List<String> {
    val dao = dao()
    val delivery = deliveryDao()
    return buildList {
        for (copy in copies) {
            val id = copy.reportId
            if (id == keeper || id in queued || copy.bindingJson != null || copy.inFlightJson != null) continue
            val key = dao.report(id)?.nonProjectKey ?: continue
            if (key in draftKeys) continue
            dao.deleteAcknowledged(id)
            dao.deleteReport(id)
            delivery.deleteState(id)
            add(id)
        }
    }
}

internal suspend fun OfflineDatabase.reconcileReportFeed(profile: FieldSession) = withTransaction {
    val dao = dao()
    val delivery = deliveryDao()
    val assignments = assignmentDao()
    val queued = dao.pending().mapTo(mutableSetOf()) { it.reportId }
    val draftKeys = NonProjectSync(this@reconcileReportFeed).drafts().mapTo(mutableSetOf()) { it.key }
    val deliveries = delivery.states().groupBy { it.remoteId }
    val local = dao.reports(includeBoundSources = true).associateBy { it.id }.toMutableMap()
    val changes = syncDao().fieldReports().mapNotNull { cached ->
        val records = deliveries[cached.id].orEmpty()
        val alias = records.firstOrNull { it.reportId != cached.id }
        val body = cached.body?.let { fieldSyncJson.decodeFromString<JsonObject>(it) }
        // После объединения главным считаем экземпляр, который занимает смену
        // из ленты. Так освобождаются и копии от прежних версий приложения.
        val targetKey = if (records.size > 1) body?.nonProjectShiftKey() else null
        val keeper = targetKey?.let { key -> records.find { local[it.reportId]?.nonProjectKey == key } }
        if (keeper != null) {
            removeCleanNonProjectCopies(keeper.reportId, records, queued, draftKeys).forEach { local.remove(it) }
        }
        val id = when {
            keeper != null -> keeper.reportId
            alias?.bindingJson != null && cached.id in local -> cached.id
            else -> alias?.reportId ?: cached.id
        }
        val binding = if (keeper == null) alias else null
        if (id in queued || binding?.reportId in queued || local[id]?.nonProjectKey in draftKeys) return@mapNotNull null
        ReportFeedChange(id, records.firstOrNull { it.reportId == id }, binding, body)
    }
    dao.prepareNonProjectMoves(changes, local, draftKeys)
    for ((id, owner, alias, body) in changes) {
        if (body == null) {
            if (owner?.version != null && local.remove(id) != null) {
                dao.deleteAcknowledged(id)
                dao.deleteReport(id)
            }
            continue
        }
        val previous = local[id]?.let { dao.loadReport(it) }
        val binding = alias?.bindingJson?.let { fieldSyncJson.decodeFromString<JsonObject>(it) }
        val lineIds = binding?.get("lines")?.jsonArray.orEmpty().associate {
            requireNotNull(it.jsonObject.fieldText("targetId")) to requireNotNull(it.jsonObject.fieldText("sourceId"))
        }
        val sourceLines = alias?.reportId?.takeIf { it != id }?.let { sourceId -> dao.lines(sourceId).map { it.value } }
        val received = body.toLocalReport(profile, previous, lineIds, sourceLines.orEmpty()) ?: continue
        // У перенесённой серверной записи может быть отдельный локальный id.
        val record = if (received.report.isNonProject) received.report.copy(id = id) else received.report
        if (record.nonProjectKey in draftKeys) continue
        if (record.isNonProject && local.values.any { it.id != id && it.nonProjectKey == record.nonProjectKey }) continue
        if (record.constructionId != null && local.values.any {
                it.id != id && it.constructionId == record.constructionId && it.date == record.date && it.shift == record.shift
            }) continue
        if (received != previous) {
            if (previous == null) dao.insert(record) else dao.update(record.copy(revision = record.revision + 1))
            local[id] = record
            dao.replaceLines(id, received.lines)
        }
        val linked = received.lines.mapNotNull(WorkLine::assignmentIdentity).toSet()
        if (linked.isNotEmpty()) for (draft in assignments.drafts(id)) {
            val content = draft.content()
            if (content.belongsTo(record) && content.line.assignmentIdentity() in linked)
                assignments.deleteDraft(id, draft.identity)
        }
        val version = body.fieldText("version")
        val state = owner ?: FieldDeliveryState(id)
        if (version != null && state.version != version) delivery.save(state.copy(version = version))
    }
}

// SQLite проверяет уникальность ключа сразу. Освобождаем ключи всей группы
// внутри одной транзакции, чтобы чистые отчёты могли поменяться сменами.
private suspend fun OfflineDao.prepareNonProjectMoves(
    changes: List<ReportFeedChange>, local: MutableMap<String, ReportRecord>, draftKeys: Set<String>,
) {
    val occupied = local.values.mapNotNull { report -> report.nonProjectKey?.let { it to report.id } }.toMap()
    val receivedKeys = changes.mapNotNull { change ->
        change.body?.nonProjectShiftKey()?.let { change.id to it }
    }
    val unique = receivedKeys.groupingBy { it.second }.eachCount()
    val moves = receivedKeys.filter { (id, target) ->
        val source = local[id]?.nonProjectKey
        source != null && source != target && target !in draftKeys && unique[target] == 1
    }.toMap().toMutableMap()
    // Если один отчёт защищён черновиком или очередью, не двигаем и те,
    // которым нужен его ключ. Распространяем это ограничение на всю цепочку.
    val byTarget = moves.entries.associate { (id, key) -> key to id }
    val blocked = ArrayDeque(moves.filterValues { key -> occupied[key]?.let { it !in moves } == true }.keys)
    while (blocked.isNotEmpty()) {
        val id = blocked.removeFirst()
        if (moves.remove(id) != null) {
            val oldKey = local.getValue(id).nonProjectKey
            byTarget[oldKey]?.let(blocked::addLast)
        }
    }

    for (id in moves.keys) setNonProjectKey(id, null)
    for ((id, target) in moves) {
        setNonProjectKey(id, target)
        local[id] = local.getValue(id).copy(nonProjectKey = target)
    }
}

private fun JsonObject.nonProjectShiftKey(): String? {
    if (fieldText("isNonProject") != "true") return null
    if (ReportStatus.entries.none { it.name.equals(fieldText("status"), true) }) return null
    val date = LocalDate.parse(requireNotNull(fieldText("date")))
    val shift = Shift.valueOf(requireNotNull(fieldText("shift")).uppercase())
    return nonProjectKey(date.toString(), shift)
}
