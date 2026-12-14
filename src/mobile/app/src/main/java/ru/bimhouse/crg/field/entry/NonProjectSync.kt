package ru.bimhouse.crg.field.entry

import androidx.room.withTransaction
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.put
import java.math.BigDecimal
import java.util.UUID

internal const val FIELD_NON_PROJECT_REPORTS = "/api/field/v1/nonproject/reports"
private const val FIELD_NON_PROJECT_ASSIGNMENTS = "/api/field/v1/nonproject/assignments"
private const val NON_PROJECT_FEED = "nonproject-feed"
private const val NON_PROJECT_ASSIGNMENTS = "nonproject-assignments"
private const val NON_PROJECT_REQUESTED_DATE = "nonproject-requested-date"
private const val NON_PROJECT_DRAFTS = "nonproject-drafts"

@Serializable
internal data class NonProjectAssignmentSnapshot(val date: String, val items: List<NonProjectAssignment>)

@Serializable
internal data class NonProjectAssignment(
    val id: String,
    val name: String,
    val workTypeId: String? = null,
    val unitId: String? = null,
    val canTransfer: Boolean,
    val assignmentProof: String? = null,
)

@Serializable
internal data class NonProjectDraft(
    val date: String,
    val shift: Shift,
    val hours: String,
    val lines: List<WorkLine>,
    val repair: Boolean = false,
    val detachedLineIds: Set<String> = emptySet(),
    val assignmentOrigins: Map<String, WorkLine> = emptyMap(),
) {
    val key: String get() = nonProjectKey(date, shift)

    fun changeLine(line: WorkLine, queuedBase: WorkLine? = null): NonProjectDraft {
        fun replace(updated: WorkLine) = lines.map { if (it.id == line.id) updated else it }
        fun matches(origin: WorkLine) = line.sameAssignmentDetails(origin) &&
            line.customName?.trim() == origin.customName?.trim() &&
            lines.none { it.id != line.id && it.dailyAssignmentId == origin.dailyAssignmentId }
        val previous = lines.first { it.id == line.id }
        val origin = previous.takeIf { it.dailyAssignmentId != null } ?: assignmentOrigins[line.id]
            ?: queuedBase?.takeIf { line.id !in detachedLineIds && it.dailyAssignmentId != null && matches(it) }
            ?: return copy(lines = replace(line))
        if (!matches(origin)) return copy(lines = replace(line.withoutAssignment()),
            detachedLineIds = detachedLineIds + line.id, assignmentOrigins = assignmentOrigins + (line.id to origin))
        val linked = line.copy(
            dailyAssignmentId = origin.dailyAssignmentId, assignmentProof = origin.assignmentProof,
            assignmentName = origin.assignmentName, assignmentScheduleWorkId = origin.assignmentScheduleWorkId,
            extraAssignment = origin.extraAssignment,
        )
        return copy(lines = replace(linked), detachedLineIds = detachedLineIds - line.id,
            assignmentOrigins = assignmentOrigins - line.id)
    }

    fun detachLine(id: String): NonProjectDraft = copy(
        lines = lines.map { if (it.id == id) it.withoutAssignment() else it },
        detachedLineIds = detachedLineIds + id,
        assignmentOrigins = assignmentOrigins - id,
    )

    fun removeLine(id: String): NonProjectDraft =
        copy(lines = lines.filterNot { it.id == id }, detachedLineIds = detachedLineIds - id,
            assignmentOrigins = assignmentOrigins - id)
}

// Отчёт из веба содержит связь, но подтверждение приходит со снимком заданий.
// Сохраняем его вместе с фактом до отправки, в том числе при восстановлении
// удалённой в офисе строки. Уже записанное подтверждение переживает отмену.
private suspend fun OfflineDatabase.activeNonProjectAssignments(date: String): Map<String, NonProjectAssignment> {
    val dao = syncDao()
    val body = dao.publishedReferenceBody(NON_PROJECT_ASSIGNMENTS, date)
        ?: dao.referenceState(NON_PROJECT_ASSIGNMENTS)?.metadataJson ?: return emptyMap()
    val day = fieldSyncJson.decodeFromString<NonProjectAssignmentSnapshot>(body)
    if (day.date != date) return emptyMap()
    return day.items.filter { it.canTransfer && !it.assignmentProof.isNullOrBlank() }.associateBy { it.id }
}

private fun WorkLine.withAssignmentProof(task: NonProjectAssignment?): WorkLine {
    if (dailyAssignmentId == null || !assignmentProof.isNullOrBlank() ||
        task?.canTransfer != true || task.id != dailyAssignmentId || task.assignmentProof.isNullOrBlank()) return this
    if (task.workTypeId != workTypeId || task.unitId != unitId ||
        (workTypeId == null && task.name != customName?.trim())) return this
    return copy(assignmentProof = task.assignmentProof)
}

internal fun WorkLine.missingNonProjectProof(persisted: WorkLine?, task: NonProjectAssignment? = null): Boolean =
    dailyAssignmentId != null && dailyAssignmentId != persisted?.dailyAssignmentId &&
        withAssignmentProof(task).assignmentProof.isNullOrBlank()

internal fun WorkLine.nonProjectExpectedUnit(profile: FieldSession, base: NonProjectEditBase?, lines: List<WorkLine>): String? {
    val kind = workTypeId ?: return unitId
    // У сохранённого вида единица берётся из строки даже после архивирования вида.
    return base?.line(id, lines)?.takeIf { it.workTypeId == kind }?.unitId
        ?: unitId.takeIf { dailyAssignmentId != null } ?: profile.work(kind)?.unitId ?: unitId
}

internal fun List<WorkLine>.nonProjectDeliveryError(
    profile: FieldSession, base: NonProjectEditBase?, assignments: Map<String, NonProjectAssignment> = emptyMap(),
): String? {
    if (any { it.missingNonProjectProof(base?.serverLine(it.id), assignments[it.dailyAssignmentId]) })
        return "Связь с заданием больше не подтверждена. Уберите связь, чтобы сохранить работу и объём."
    val changed = firstOrNull { it.nonProjectExpectedUnit(profile, base, this) != it.unitId } ?: return null
    return "Единица работы «${profile.lineName(changed)}» изменилась. Выберите актуальную единицу и проверьте объём."
}

internal data class NonProjectReviewFixes(
    val detach: Set<String> = emptySet(), val changeUnit: Set<String> = emptySet(),
) {
    fun apply(lines: List<WorkLine>, profile: FieldSession, base: NonProjectEditBase): List<WorkLine> {
        val detached = lines.map {
            if (it.id in detach && it.missingNonProjectProof(base.serverLine(it.id))) it.withoutAssignment() else it
        }
        return detached.map { line ->
            val unit = line.nonProjectExpectedUnit(profile, base, detached)
            // Подтверждение относится к исходному виду и единице задания.
            if (line.id in changeUnit && unit != line.unitId)
                line.withoutAssignment().copy(unitId = unit, volume = null)
            else line
        }
    }
}

internal fun RepairReview.nonProjectReviewBase() = NonProjectEditBase(remote.takeIf { movedTo == null }.orEmpty())

internal fun WorkLine.withSavedAssignmentProof(previous: WorkLine?): WorkLine {
    if (previous == null || dailyAssignmentId == null || dailyAssignmentId != previous.dailyAssignmentId ||
        !assignmentProof.isNullOrBlank() || previous.assignmentProof.isNullOrBlank() ||
        !sameAssignmentDetails(previous) ||
        (workTypeId == null && customName?.trim() != previous.customName?.trim())) return this
    return copy(assignmentProof = previous.assignmentProof)
}

internal suspend fun OfflineDatabase.withNonProjectProofs(
    report: ReportRecord, lines: List<WorkLine>, remote: List<WorkLine> = emptyList(),
    saved: List<WorkLine> = emptyList(),
): List<WorkLine> {
    if (!report.isNonProject) return lines
    return withNonProjectProofs(report.date, lines, remote, saved)
}

internal suspend fun OfflineDatabase.withNonProjectProofs(
    date: String, lines: List<WorkLine>, remote: List<WorkLine> = emptyList(),
    saved: List<WorkLine> = emptyList(),
): List<WorkLine> {
    if (lines.none { it.dailyAssignmentId != null && it.assignmentProof.isNullOrBlank() }) return lines
    // При повторной сверке задание уже может быть отменено, а подтверждение
    // всё ещё принадлежит сохранённому на телефоне факту.
    val previous = saved.associateBy { it.id }
    val retained = if (saved.isEmpty()) lines else lines.map { it.withSavedAssignmentProof(previous[it.id]) }
    val active = activeNonProjectAssignments(date)
    if (active.isEmpty()) return retained
    val existing = remote.associate { it.id to it.dailyAssignmentId }
    return retained.map { line ->
        if (existing[line.id] == line.dailyAssignmentId) line else line.withAssignmentProof(active[line.dailyAssignmentId])
    }
}

// После отвязки в офисе задание может находиться в новой строке. Переносим туда
// его объём, но не занимаем id самостоятельной работы, уже имеющейся на телефоне.
internal fun alignNonProjectLines(
    lines: List<WorkLine>, office: List<WorkLine>, remapped: Map<String, String> = emptyMap(),
): List<WorkLine> {
    val reserved = lines.mapTo(mutableSetOf()) { remapped[it.id] ?: it.id }
    val assigned = office.filter { it.dailyAssignmentId != null && it.id !in reserved }
        .associateBy { it.dailyAssignmentId }.toMutableMap()
    return lines.map { line ->
        val id = remapped[line.id] ?: assigned.remove(line.dailyAssignmentId)?.id ?: line.id
        if (id == line.id) line else line.copy(id = id)
    }
}

// База должна следовать за той же связью, иначе самостоятельная работа из офиса
// будет выглядеть как удалённая с телефона, а объём — как новая работа без базы.
internal fun alignNonProjectBase(
    base: List<WorkLine>?, pending: List<WorkLine>, aligned: List<WorkLine>,
): List<WorkLine>? {
    if (base == null) return null
    val known = base.mapTo(mutableSetOf()) { it.id }
    val moved = pending.zip(aligned).filter { (before, after) ->
        before.id != after.id && after.id !in known && before.dailyAssignmentId != null
    }.associate { (before, after) -> before.id to after }
    return base.map { line ->
        val target = moved[line.id]
        if (target != null && target.dailyAssignmentId == line.dailyAssignmentId) line.copy(id = target.id) else line
    }
}

// Правки, начатые после постановки в очередь, остаются в форме до явного сохранения.
// Переносим только отличия от снимка телефона, сохраняя добавленные в офисе работы.
internal fun RepairReview.resumeDraft(confirmed: List<WorkLine>, confirmedHours: String?): NonProjectDraft? {
    val draft = unfinished ?: return null
    val source = queue.lastOrNull { it.action != ReportAction.SUBMIT } ?: queue.last()
    val original = source.snapshot().lines
    val remapped = original.zip(local).associate { (before, after) -> before.id to after.id }
    val input = alignNonProjectLines(draft.lines, confirmed, remapped)
    val review = reviewRepairLines(local, input, confirmed, emptyMap())
    val resumed = applyRepairLineChoices(input, review.merged, review.choices.toSet())
    val hours = if (sameReportHours(draft.hours.ifBlank { null }, localHours)) confirmedHours.orEmpty() else draft.hours
    val independent = resumed.filter { it.dailyAssignmentId == null }.mapTo(mutableSetOf()) { it.id }
    val detached = draft.detachedLineIds.map { remapped[it] ?: it }.intersect(independent)
    val origins = draft.assignmentOrigins.values.map { it.copy(id = remapped[it.id] ?: it.id) }
        .filter { it.id in detached }.associateBy { it.id }
    return draft.copy(lines = resumed, hours = hours, detachedLineIds = detached, assignmentOrigins = origins)
}

// Отчёт с тем же серверным id уже относится к другой смене. Не смешиваем
// его строки с локальными. Показанный состав станет основой отдельной записи.
internal fun movedNonProjectReview(
    pending: LocalReport, moved: ReportRecord, queue: List<PendingReportAction>,
    target: String, version: String, draft: NonProjectDraft?,
): RepairReview {
    val report = pending.report
    return RepairReview(report.id, version, pending.lines, emptyList(), null, null, pending.lines,
        report.copy(status = ReportStatus.DRAFT), queue, report.hours, report.hours, false,
        emptyList(), false, true, target, draft, moved)
}

// Вызывается внутри транзакции подтверждения сверки. Локальный id и журнал
// остаются на телефоне. Новая запись и все её строки получают свободные id.
internal suspend fun OfflineDatabase.keepNonProjectShift(
    review: RepairReview, current: ReportRecord, action: LocalAction, lines: List<WorkLine>, hours: String?,
): NonProjectDraft? {
    val local = current.id
    val dao = dao()
    val delivery = deliveryDao()
    val submit = review.queue.singleOrNull { it.action == ReportAction.SUBMIT }
    val report = current.copy(hours = hours, revision = current.revision + 1,
        status = if (submit == null) ReportStatus.DRAFT else ReportStatus.SUBMITTED,
        submittedAt = current.submittedAt.takeIf { submit != null }, returnNote = null, returnedAt = null)
    val ids = mutableMapOf<String, String>()
    fun newId(id: String) = ids.getOrPut(id) { UUID.randomUUID().toString() }
    val active = activeNonProjectAssignments(current.date)
    fun copyLine(line: WorkLine) = line.withAssignmentProof(active[line.dailyAssignmentId]).copy(id = newId(line.id))
    val copied = lines.map(::copyLine)
    dao.update(report)
    dao.deleteLines(local)
    dao.insertLines(copied.mapIndexed { index, line -> ReportLineRecord(local, index, line) })
    if (submit != null) check(dao.removePendingSubmit(submit.sequence) == 1)
    dao.acknowledge(local, review.queue.last().sequence)
    val json = Json.encodeToString(LocalReport(report, copied))
    dao.enqueue(PendingReportAction(actionId = action.id.toString(), reportId = local,
        action = ReportAction.CREATE, deviceTime = action.deviceTime.toString(), snapshotJson = json))
    if (submit != null) dao.enqueue(submit.copy(sequence = 0, snapshotJson = json))

    // Перенесённый отчёт должен снова попасть из ленты на свою смену,
    // даже если его прежний id совпадал с локальным ключом очереди.
    if (review.remoteId == local)
        delivery.save(FieldDeliveryState(reportId = UUID.randomUUID().toString(), remoteId = local))
    delivery.save(FieldDeliveryState(reportId = local, remoteId = UUID.randomUUID().toString()))

    val draft = review.resumeDraft(lines, hours) ?: return null
    val resumed = draft.copy(lines = draft.lines.map(::copyLine), repair = false,
        detachedLineIds = draft.detachedLineIds.mapTo(mutableSetOf(), ::newId),
        assignmentOrigins = draft.assignmentOrigins.values.map(::copyLine).associateBy { it.id })
    NonProjectSync(this).changeDraft(resumed.key, resumed)
    return resumed
}

// Верхняя граница ReportRules.MaxVolume на сервере Work.
private val maxNonProjectVolume = BigDecimal("99999999999999")

internal fun List<WorkLine>.nonProjectLineError(): String? {
    val invalid = any { line ->
        if (line.workTypeId == null) line.customName.isNullOrBlank() || line.unitId != null || line.volume != null
        else line.unitId.isNullOrBlank() || (line.volume != null && line.volume.decimalOrNull()?.let { volume ->
            volume.signum() > 0 && volume <= maxNonProjectVolume && volume.stripTrailingZeros().scale() <= 4
        } != true)
    }
    return "Проверьте вид работы, описание и необязательный объём.".takeIf { invalid }
}

internal class NonProjectSync(private val db: OfflineDatabase) {
    private val dao = db.syncDao()

    private suspend fun migrateSnapshot() {
        // Переносим снимок прежней версии внутри транзакции первой записи.
        dao.referenceState(NON_PROJECT_ASSIGNMENTS)?.metadataJson?.let { body ->
            val old = fieldSyncJson.decodeFromString<NonProjectAssignmentSnapshot>(body)
            saveDay(old.date, body)
            dao.deleteReferenceState(NON_PROJECT_ASSIGNMENTS)
        }
    }

    suspend fun snapshots(): Map<String, NonProjectAssignmentSnapshot> = buildMap {
        // Чтение при открытии профиля не должно конкурировать с записью обмена.
        dao.referenceState(NON_PROJECT_ASSIGNMENTS)?.metadataJson?.let { body ->
            val old = fieldSyncJson.decodeFromString<NonProjectAssignmentSnapshot>(body)
            put(old.date, old)
        }
        for (row in dao.publishedReferences(NON_PROJECT_ASSIGNMENTS)) {
            put(row.id, fieldSyncJson.decodeFromString<NonProjectAssignmentSnapshot>(row.body))
        }
    }

    private suspend fun saveDay(date: String, body: String) =
        dao.saveReferences(listOf(CachedReference(NON_PROJECT_ASSIGNMENTS, false, date, body)))

    suspend fun drafts(): List<NonProjectDraft> =
        dao.referenceState(NON_PROJECT_DRAFTS)?.metadataJson
            ?.let { fieldSyncJson.decodeFromString<List<NonProjectDraft>>(it) }.orEmpty()

    suspend fun changeDraft(key: String, draft: NonProjectDraft?) = db.withTransaction {
        val drafts = drafts().filterNot { it.key == key } + listOfNotNull(draft)
        if (drafts.isEmpty()) dao.deleteReferenceState(NON_PROJECT_DRAFTS)
        else dao.saveReferenceState(ReferenceSyncState(NON_PROJECT_DRAFTS, "", true, null,
            fieldSyncJson.encodeToString(drafts)))
    }

    suspend fun request(date: String) {
        dao.saveReferenceState(ReferenceSyncState(NON_PROJECT_REQUESTED_DATE, date, false, null, null))
    }

    suspend fun receive(
        capable: Boolean, deviceId: String, get: suspend (String) -> ByteArray, active: suspend () -> Boolean,
    ) {
        if (!capable || !active()) return
        val desired = dao.referenceState(NON_PROJECT_REQUESTED_DATE)?.cursor
        suspend fun receiveDay(day: String?): String {
            val path = if (day == null) FIELD_NON_PROJECT_ASSIGNMENTS else "$FIELD_NON_PROJECT_ASSIGNMENTS?date=$day"
            val body = get(path).decodeToString()
            val snapshot = fieldSyncJson.decodeFromString<NonProjectAssignmentSnapshot>(body)
            check(day == null || snapshot.date == day)
            db.withTransaction {
                if (active()) {
                    migrateSnapshot()
                    saveDay(snapshot.date, body)
                }
            }
            return snapshot.date
        }
        // Текущий день компании обновляется и при просмотре другой даты.
        val today = receiveDay(null)
        if (desired != null && desired != today && active()) receiveDay(desired)

        val state = dao.referenceState(NON_PROJECT_FEED)
        var cursor = state?.takeIf { it.state == deviceId }?.cursor?.toLongOrNull() ?: 0L
        while (active()) {
            val page = fieldSyncJson.decodeFromString<FieldReportPage>(get("$FIELD_NON_PROJECT_REPORTS?since=$cursor").decodeToString())
            check(page.cursor >= cursor && (!page.more || page.cursor > cursor))
            val saved = db.withTransaction {
                if (!active()) return@withTransaction false
                val cache = ReportFeedCache(dao)
                for (report in page.items) cache.save(report)
                for (report in page.deleted) cache.delete(report)
                dao.saveReferenceState(ReferenceSyncState(NON_PROJECT_FEED, page.cursor.toString(), true, deviceId, null))
                true
            }
            if (!saved) return
            if (!page.more) break
            cursor = page.cursor
        }
        if (desired != null && active()) refreshClosedReports(desired, get, active)
    }

    // Отмена закрытия компании не меняет Seq отчёта. Сверяем закрытые смены
    // выбранного дня по id, не сбрасывая курсор и не трогая очередь правок.
    private suspend fun refreshClosedReports(
        date: String, get: suspend (String) -> ByteArray, active: suspend () -> Boolean,
    ) {
        for (shift in Shift.entries) {
            val local = db.dao().nonProjectReport(nonProjectKey(date, shift)) ?: continue
            val remoteId = db.deliveryDao().state(local.id)?.remoteId ?: local.id
            val cached = dao.fieldReport(remoteId)?.body ?: continue
            val body = fieldSyncJson.decodeFromString<JsonObject>(cached)
            if (body.fieldText("periodClosed") != "true") continue
            if (!active()) return
            val latest = fieldSyncJson.decodeFromString<JsonObject>(get("$FIELD_NON_PROJECT_REPORTS/$remoteId").decodeToString())
            check(latest.requiredFieldId() == remoteId && latest.fieldText("isNonProject") == "true")
            db.withTransaction {
                if (active()) ReportFeedCache(dao).save(latest)
            }
        }
    }
}

// Только после явного отказа или подтверждения сверки, внутри транзакции Room.
// Пустая правка не может стать основанием подачи. До сверки оставляем последний
// непустой снимок для явного восстановления строк, сохраняя id и время подачи.
internal suspend fun OfflineDao.moveNonProjectSubmitLast(queue: List<PendingReportAction>): List<PendingReportAction> {
    val submit = queue.singleOrNull { it.action == ReportAction.SUBMIT } ?: return queue
    val latest = queue.last()
    if (latest == submit) return queue
    val correction = latest.snapshot()
    check(latest.action == ReportAction.EDIT && correction.report.isNonProject)
    check(removePendingSubmit(submit.sequence) == 1)
    val snapshot = if (correction.lines.isEmpty()) submit.snapshotJson else latest.snapshotJson
    enqueue(submit.copy(sequence = 0, snapshotJson = snapshot))
    return pendingAfter(submit.reportId, 0)
}

internal data class NonProjectEditBase(private val lines: List<WorkLine>, private val creating: Boolean = false) {
    private val byId = lines.associateBy { it.id }

    fun serverLine(id: String): WorkLine? = byId[id].takeUnless { creating }

    fun line(id: String, current: List<WorkLine>): WorkLine? = byId[id]?.takeUnless { origin ->
        creating && current.any { it.id != id && it.dailyAssignmentId == origin.dailyAssignmentId }
    }
}

// Соседние правки передаются одним PUT. Подготовленный запрос и подача
// образуют границу, после которой следующий PUT увидит другой состав строк.
internal fun nonProjectEditBase(
    queue: List<PendingReportAction>, delivery: FieldDeliveryState?, confirmed: List<WorkLine> = emptyList(),
): NonProjectEditBase {
    val boundary = if (delivery?.canCorrectRejection == true) null else {
        val prepared = delivery?.request()
        queue.lastOrNull { it.sequence == prepared?.sequence || it.action == ReportAction.SUBMIT }
    }
    if (boundary != null) return NonProjectEditBase(boundary.snapshot().lines)
    val first = queue.first()
    val snapshot = first.snapshot()
    return when (first.action) {
        ReportAction.EDIT -> NonProjectEditBase(snapshot.repairBase ?: confirmed)
        ReportAction.SUBMIT -> NonProjectEditBase(snapshot.lines)
        ReportAction.CREATE -> NonProjectEditBase(snapshot.lines.filter { it.dailyAssignmentId != null }, creating = true)
    }
}

internal fun JsonObject.nonProjectWireLines(): List<WorkLine> = get("lines")?.jsonArray.orEmpty().map { entry ->
    val line = entry.jsonObject
    WorkLine(
        id = line.requiredFieldId(), workTypeId = line.fieldText("workTypeId"), unitId = line.fieldText("unitId"),
        customName = line.fieldText("description"), volume = line.fieldText("volume"), comment = line.fieldText("comment"),
        dailyAssignmentId = line.fieldText("dailyAssignmentId"),
    )
}

internal fun nonProjectRequest(
    state: FieldDeliveryState, first: PendingReportAction, last: PendingReportAction, snapshot: LocalReport,
    correctiveChangeId: String? = null,
): FieldOutboxRequest? {
    val submit = first.action == ReportAction.SUBMIT
    val current = state.version ?: if (first.action == ReportAction.CREATE) "0" else return null
    val base = "$FIELD_NON_PROJECT_REPORTS/${state.remoteId}"
    val body = buildJsonObject {
        put("changeId", correctiveChangeId ?: first.actionId)
        put("deviceTime", last.deviceTime)
        if (!submit) {
            put("date", snapshot.report.date)
            put("shift", snapshot.report.shift.name.lowercase())
            put("hours", snapshot.report.hours?.replace(',', '.')?.toBigDecimalOrNull())
            put("note", snapshot.report.note)
            put("lines", JsonArray(snapshot.lines.map { line ->
                buildJsonObject {
                    put("id", line.id)
                    put("workTypeId", line.workTypeId)
                    put("unitId", line.unitId)
                    put("description", line.customName.takeIf { line.workTypeId == null })
                    put("volume", line.volume.decimalOrNull())
                    put("comment", line.comment)
                    put("dailyAssignmentId", line.dailyAssignmentId)
                    put("assignmentProof", line.assignmentProof)
                }
            }))
        }
    }
    return FieldOutboxRequest(last.sequence, if (submit) "POST" else "PUT",
        if (submit) "$base/submit" else base, body, current)
}
