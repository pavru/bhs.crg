package ru.bimhouse.crg.field.entry

import android.content.Context
import androidx.room.withTransaction
import kotlinx.coroutines.flow.Flow
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import ru.bimhouse.crg.field.parseFieldInstant
import java.time.Instant
import java.time.LocalDate
import java.time.ZoneId
import java.util.UUID

/** Идентификатор действия назначает вызывающий и повторно использует при повторе сохранения. */
data class LocalAction(val id: UUID, val deviceTime: Instant)

class OfflineReportStore internal constructor(private val db: OfflineDatabase,
    private val photoFiles: LocalPhotoFiles? = null,
) : AutoCloseable {
    private val dao = db.dao()
    private val assignments = db.assignmentDao()

    suspend fun report(id: UUID): LocalReport? = db.withTransaction {
        dao.report(id.toString())?.let { load(it) }
    }

    suspend fun reports(): List<LocalReport> = db.withTransaction {
        dao.reports().map { load(it) }
    }

    suspend fun pendingActions(): List<PendingReportAction> = dao.pending()

    internal fun exchangeChanges(): Flow<Set<String>> = db.invalidationTracker.createFlow(
        "field_exchange", "field_delivery", "reference_sync", "reference_items", "report_feed", "report_outbox",
        "field_photo_queue", "field_photo_limits",
        "field_assignment_sync", "field_assignment_snapshots", "field_assignment_drafts",
    )

    internal suspend fun assignmentState() = assignments.state()

    internal suspend fun assignmentSnapshots() = assignments.snapshots()

    internal suspend fun notification(binding: String, token: String, now: Instant) =
        FieldNoticeStore(db, binding).notice(token, now)

    internal suspend fun assignmentDrafts() = db.withTransaction {
        val editable = dao.reports(includeBoundSources = true).filter { it.status.keyEditable }.associateBy { it.id }
        assignments.drafts().mapNotNull { draft ->
            val report = editable[draft.reportId] ?: return@mapNotNull null
            val content = draft.content()
            if (content.belongsTo(report)) draft.reportId to content.line else null
        }.groupBy({ it.first }, { it.second })
    }

    internal suspend fun requestAssignments(scope: String) = FieldAssignmentStore(db).request(scope)

    internal suspend fun receivedDirectory(session: FieldSession, now: Instant): FieldSession =
        FieldSyncStore(db).directory(session, now)

    internal suspend fun exchangeState() = FieldDeliveryStore(db).exchange()

    internal suspend fun deliveryStates() = FieldDeliveryStore(db).states()

    internal suspend fun photoLimits() = db.photoDao().limits()

    internal suspend fun photoQueue() = db.photoDao().all()

    internal suspend fun remoteReport(id: String) = FieldSyncStore(db).fieldReport(id)

    internal suspend fun knownClosedReports(): Set<String> = db.withTransaction {
        val byRemote = db.deliveryDao().states().groupBy { it.remoteId }
        db.syncDao().fieldReports().flatMap { cached ->
            val closed = cached.body?.let { fieldSyncJson.decodeFromString<JsonObject>(it).fieldText("periodClosed") } == "true"
            val aliases = byRemote[cached.id].orEmpty()
            if (!closed) emptyList() else aliases.map { it.reportId } +
                listOfNotNull(cached.id.takeUnless { aliases.any { it.bindingJson == null && it.reportId != cached.id } })
        }.toSet()
    }

    internal suspend fun repairAccepted(draft: LocalReport, action: LocalAction): LocalReport =
        editWithPhotos(UUID.fromString(draft.report.id), draft.report.revision, draft.input(), action, acceptedRepair = true)

    internal suspend fun repairReview(id: String, profile: FieldSession): RepairReview? = db.withTransaction {
        val state = db.deliveryDao().state(id) ?: return@withTransaction null
        val target = state.reviewTarget() ?: return@withTransaction null
        val queue = dao.pendingAfter(id, 0)
        val collision = state.refusal == "report-key-taken"
        if (collision && queue.firstOrNull()?.snapshot()?.report?.isNonProject != true) return@withTransaction null
        check(queue.canReviewReportConflict() && state.bindingJson == null) {
            "В очереди есть действия, которые нельзя сверить вместе. Они сохранены на телефоне."
        }
        val edits = queue.filter { it.action != ReportAction.SUBMIT }
        val pending = edits.lastOrNull()?.snapshot() ?: queue.last().snapshot()
        val base = edits.firstOrNull()?.snapshot()
        val fresh = remoteReport(target) ?: return@withTransaction null
        if (pending.report.isNonProject && fresh.fieldText("isNonProject") != "true") return@withTransaction null
        val version = fresh.fieldText("version")?.takeUnless { it == (state.request()?.version ?: state.version) }
            ?: return@withTransaction null
        val remote = fresh.toLocalReport(profile, pending, emptyMap()) ?: return@withTransaction null
        val key = pending.report
        if (key.isNonProject && remote.report.nonProjectKey != key.nonProjectKey) {
            val draft = nonProjectDrafts().find { it.key == key.nonProjectKey }
            return@withTransaction movedNonProjectReview(pending, remote.report, queue, target, version, draft)
        }
        if (fresh.fieldText("periodClosed") == "true") return@withTransaction null
        check(remote.report.isNonProject == key.isNonProject && remote.report.constructionId == key.constructionId &&
            remote.report.date == key.date && remote.report.shift == key.shift) { "В офисе изменили стройку, дату или смену. Ваши правки сохранены на телефоне." }
        val localHours = pending.report.hours
        val remoteHours = remote.report.hours
        val baseHeader = base?.repairBaseHeader
        val localChangedHours = baseHeader != null && !sameReportHours(localHours, baseHeader.hours)
        // После доставки PUT в очереди может остаться одна подача с полным снимком смены.
        val compareInput = edits.isNotEmpty() || key.isNonProject
        val submitting = key.isNonProject && queue.any { it.action == ReportAction.SUBMIT }
        val hoursRequired = key.isNonProject && (submitting || !remote.report.status.keyEditable)
        val restoreHours = hoursRequired && (remoteHours == null || localHours == null)
        val chooseHours = !sameReportHours(localHours, remoteHours) && compareInput &&
            (restoreHours || baseHeader == null || (localChangedHours && !sameReportHours(remoteHours, baseHeader.hours)))
        val photos = if (edits.isEmpty()) emptyList() else db.photoDao().all().filter { it.reportId == id }
        val officeByLine = remote.lines.associateBy { it.id }
        val aligned = if (key.isNonProject) alignNonProjectLines(pending.lines, remote.lines) else pending.lines
        val local = aligned.map { line ->
            val officeIds = officeByLine[line.id]?.photos.orEmpty().mapTo(mutableSetOf()) { it.id }
            val uploadable = photos.filter { it.lineId == line.id && it.state == "pending" }
                .mapTo(mutableSetOf()) { it.id }
            line.copy(photos = line.photos.filter {
                it.id in officeIds || (it.id in uploadable && photoFiles?.availableForUpload(it.id) == true)
            })
        }
        val removedPhotos = photos.filter { it.state == "removed" }.groupBy { it.lineId }
            .mapValues { (_, rows) -> rows.mapTo(mutableSetOf()) { it.id } }
        val comparisonBase = when {
            collision -> emptyList()
            key.isNonProject -> alignNonProjectBase(base?.repairBase, pending.lines, aligned)
            else -> base?.repairBase
        }
        val lines = if (!compareInput) RepairLineReview(remote.lines, emptyList())
            else reviewRepairLines(comparisonBase, local, remote.lines, removedPhotos,
                restoreDeleted = submitting && remote.report.status.keyEditable) {
                if (key.isNonProject) null else profile.work(it)
            }
        val unfinished = key.nonProjectKey?.let { shiftKey -> nonProjectDrafts().find { it.key == shiftKey } }
        RepairReview(id, version, local, remote.lines, remoteHours, remote.report.note, lines.merged,
            remote.report, queue, localHours,
            if (localChangedHours && !chooseHours) localHours else remoteHours, chooseHours, lines.choices,
            base?.repairBase != null, nonProject = key.isNonProject, remoteId = target, unfinished = unfinished)
    }

    internal suspend fun confirmRepairReview(review: RepairReview, profile: FieldSession, action: LocalAction,
        selected: Set<RepairLineChoice> = emptySet(), takeLocalHours: Boolean = false, enteredHours: String? = null): NonProjectDraft? = db.withTransaction {
        check(repairReview(review.reportId, profile) == review) { "Отчёт снова изменился. Перечитайте его." }
        check(selected.all { it in review.lineChoices } && (!takeLocalHours || review.chooseHours))
        val state = requireNotNull(db.deliveryDao().state(review.reportId))
        val current = requireNotNull(dao.report(review.reportId))
        val chosen = applyRepairLineChoices(review, selected)
        val lines = db.withNonProjectProofs(current, chosen, review.remote)
        val hours = review.resolveHours(takeLocalHours, enteredHours)
        val alreadyAccepted = review.alreadyAccepted(lines, hours)
        val requiredError = if (alreadyAccepted) null else review.requiredLineError(lines, profile, hours)
        check(requiredError == null) { requireNotNull(requiredError) }
        if (review.movedTo != null)
            return@withTransaction db.keepNonProjectShift(review, current, action, lines, hours)
        val status = if (alreadyAccepted) ReportStatus.ACCEPTED else current.status
        val header = if (alreadyAccepted && review.nonProject) review.remoteReport else current
        val report = header.copy(id = current.id, hours = hours, note = review.remoteNote, status = status,
            revision = current.revision + 1)
        dao.update(report)
        for (row in dao.lines(report.id)) {
            if (lines.none { it.id == row.value.id }) db.photoDao().removeLine(report.id, row.value.id)
        }
        replaceLines(report.id, lines)
        if (alreadyAccepted) {
            // Монтажник подтвердил совпадающий состав уже принятого отчёта.
            dao.acknowledge(report.id, review.queue.last().sequence)
        } else {
            queueReviewedReport(review, LocalReport(report, lines), action)
        }
        db.deliveryDao().save(state.copy(remoteId = review.remoteId, version = review.version,
            inFlightJson = null, refusal = null, refusalJson = null))
        review.resumeDraft(lines, hours)?.let { draft ->
            val resumed = if (alreadyAccepted) draft.copy(repair = false) else draft
            persistNonProjectDraft(resumed)
            resumed
        }
    }

    private suspend fun queueReviewedReport(review: RepairReview, result: LocalReport, action: LocalAction) {
        val queue = if (review.nonProject) dao.moveNonProjectSubmitLast(review.queue) else review.queue
        val edit = queue.lastOrNull { it.action != ReportAction.SUBMIT }
        val changed = result.lines != review.remote || !sameReportHours(result.report.hours, review.remoteHours)
        val restore = edit == null && review.nonProject && changed
        if (edit != null || restore) {
            val slot = edit ?: queue.single()
            dao.acknowledge(review.reportId, slot.sequence - 1)
            val snapshot = result.copy(repairBase = review.remote, repairBaseHeader = ReportEditBaseHeader(review.remoteHours))
            dao.updateAction(slot.copy(action = ReportAction.EDIT, actionId = action.id.toString(),
                deviceTime = action.deviceTime.toString(), snapshotJson = Json.encodeToString(snapshot)))
        }
        if (review.nonProject && review.submitPending) {
            val submit = queue.last().copy(snapshotJson = Json.encodeToString(result))
            // Для восстановления из единственного SUBMIT его место занял EDIT.
            // Возвращаем подачу в очередь с прежним идентификатором и временем действия.
            if (restore) dao.enqueue(submit.copy(sequence = 0)) else dao.updateAction(submit)
        }
    }

    /** Сопоставление меняет только ещё не подготовленное к отправке исправление, не его changeId или исходный состав. */
    internal suspend fun mapQueuedRepairCatalogLine(reportId: String, lineId: String, map: (WorkLine) -> WorkLine): Boolean =
        db.withTransaction {
            val action = dao.pendingAfter(reportId, 0).singleOrNull() ?: return@withTransaction false
            val snapshot = action.snapshot()
            if (snapshot.report.status != ReportStatus.ACCEPTED || snapshot.repairBase == null) return@withTransaction false
            val state = db.deliveryDao().state(reportId)
            check(state?.refusal == "catalog-mapping-required" && state.inFlightJson == null) {
                "Сопоставление доступно только до подготовки запроса."
            }
            check(snapshot.lines.any { it.id == lineId }) { "Строка не найдена в исправлении." }
            val lines = snapshot.lines.map { if (it.id == lineId) map(it) else it }
            val current = requireNotNull(dao.report(reportId)) { "Отчёт не найден." }
            val updated = current.copy(revision = current.revision + 1)
            dao.update(updated)
            replaceLines(reportId, lines)
            dao.updateAction(action.copy(snapshotJson = Json.encodeToString(snapshot.copy(report = updated, lines = lines))))
            true
        }

    internal suspend fun confirmManagerEdit(reportId: String, managerId: String) =
        FieldDeliveryStore(db).confirmManagerEdit(reportId, managerId)

    internal suspend fun reconcileReports(profile: FieldSession) = db.withTransaction {
        val queued = dao.pending().mapTo(mutableSetOf()) { it.reportId }
        val nonProjectDraftKeys = nonProjectDrafts().mapTo(mutableSetOf()) { it.key }
        val deliveries = db.deliveryDao().states().groupBy { it.remoteId }
        val local = dao.reports(includeBoundSources = true).associateBy { it.id }.toMutableMap()
        for (cached in db.syncDao().fieldReports()) {
            val records = deliveries[cached.id].orEmpty()
            val alias = records.firstOrNull { it.reportId != cached.id }
            val id = if (alias?.bindingJson != null && cached.id in local) cached.id else alias?.reportId ?: cached.id
            val owner = records.firstOrNull { it.reportId == id }
            if (id in queued || alias?.reportId in queued ||
                local[id]?.nonProjectKey in nonProjectDraftKeys) continue
            val json = cached.body
            if (json == null) {
                if (owner?.version != null && local.remove(id) != null) {
                    dao.deleteAcknowledged(id)
                    dao.deleteReport(id)
                }
                continue
            }
            val body = fieldSyncJson.decodeFromString<JsonObject>(json)
            val previous = local[id]?.let { load(it) }
            val binding = alias?.bindingJson?.let { fieldSyncJson.decodeFromString<JsonObject>(it) }
            val lineIds = binding?.get("lines")?.jsonArray.orEmpty().associate {
                requireNotNull(it.jsonObject.fieldText("targetId")) to requireNotNull(it.jsonObject.fieldText("sourceId"))
            }
            val sourceLines = alias?.reportId?.takeIf { it != id }?.let { sourceId -> dao.lines(sourceId).map { it.value } }
            val received = body.toLocalReport(profile, previous, lineIds, sourceLines.orEmpty()) ?: continue
            // До первого чтения перенесённого отчёта локального снимка ещё нет.
            // Используем выделенный ему id даже при совпадении серверного id с другой сменой.
            val record = if (received.report.isNonProject) received.report.copy(id = id) else received.report
            // Черновик продолжает работу с прежней версией. Новый ответ остаётся в кэше до разбора конфликта.
            if (record.nonProjectKey in nonProjectDraftKeys) continue
            if (record.isNonProject && local.values.any { it.id != id && it.nonProjectKey == record.nonProjectKey }) continue
            // Черновик с тем же ключом остаётся отдельным до разбора конфликта.
            if (record.constructionId != null && local.values.any {
                    it.id != id && it.constructionId == record.constructionId && it.date == record.date && it.shift == record.shift
                }) continue
            if (received != previous) {
                if (previous == null) dao.insert(record) else dao.update(record.copy(revision = record.revision + 1))
                local[id] = record
                replaceLines(id, received.lines)
            }
            val linked = received.lines.mapNotNull(WorkLine::assignmentIdentity).toSet()
            if (linked.isNotEmpty()) for (draft in activeDrafts(record)) {
                if (draft.content().line.assignmentIdentity() in linked) assignments.deleteDraft(id, draft.identity)
            }
            val version = body.fieldText("version")
            val state = owner ?: FieldDeliveryState(id)
            if (version != null && state.version != version) db.deliveryDao().save(state.copy(version = version))
        }
    }

    internal data class AssignmentTarget(val report: LocalReport, val line: WorkLine?, val pending: Boolean = false)

    internal suspend fun prepareAssignment(
        site: FieldAssignmentSite, work: FieldAssignmentWork, companyZone: ZoneId, shift: Shift, action: LocalAction,
    ): AssignmentTarget = db.withTransaction {
        val saved = dao.reportForAssignment(site.constructionId, site.date, shift)?.let { load(it) }
        val existing = saved?.lines?.firstOrNull { it.assignmentIdentity() == work.identity }
        if (existing != null || saved?.report?.status?.keyEditable == false)
            return@withTransaction AssignmentTarget(requireNotNull(saved), existing)
        val pending = saved?.let { local ->
            activeDrafts(local.report).firstOrNull { it.content().line.assignmentIdentity() == work.identity }
        }
        if (pending != null) return@withTransaction AssignmentTarget(requireNotNull(saved), pending.content().line, pending = true)

        val detached = assignments.drafts().firstOrNull { draft ->
            val content = draft.content()
            content.line.assignmentIdentity() == work.identity && content.forSiteDate(site.constructionId, site.date)
                && dao.report(draft.reportId)?.let(content::belongsTo) != true
        }
        check(detached != null || (work.canTransfer && work.assignmentProof != null)) {
            "Работа из задания сейчас недоступна для переноса."
        }
        val placement = ReportPlacement(companyZone, UUID.fromString(site.constructionId), ZoneId.of(site.timeZoneId))
        val local = saved ?: create(UUID.randomUUID(), ReportInput(placement, LocalDate.parse(site.date), shift), action,
            extraScope = site.restricted, assignmentSiteName = site.name.takeIf { site.restricted })
        // У записей до добавления контура не было даты и стройки. Их можно открыть заново по выданному заданию.
        val legacy = if (detached == null) assignments.drafts(local.report.id).firstOrNull {
            val content = it.content()
            content.constructionId == null && content.line.assignmentIdentity() == work.identity
        } else null
        val line = detached?.content()?.line ?: WorkLine(
            id = legacy?.content()?.line?.id ?: UUID.randomUUID().toString(),
            workTypeId = work.workTypeId, unitId = work.unitId, sectionId = work.sectionId,
            dailyAssignmentId = work.dailyAssignmentId, assignmentScheduleWorkId = work.scheduleWorkId,
            assignmentProof = work.assignmentProof, assignmentName = work.name, extraAssignment = work.isExtra,
        )
        (detached ?: legacy)?.let { assignments.deleteDraft(it.reportId, it.identity) }
        assignments.saveDraft(FieldAssignmentDraft.of(local.report.id, site, work, line))
        AssignmentTarget(local, line, pending = true)
    }

    internal suspend fun saveAssignment(id: String, line: WorkLine, action: LocalAction) = db.withTransaction {
        val report = requireNotNull(dao.report(id)) { "Отчёт не найден." }
        check(report.status.keyEditable) { "Отчёт закрыт для переноса из задания." }
        val unfinished = assignments.drafts(id).firstOrNull { it.content().line.id == line.id }
            ?: error("Эта работа уже сохранена. Откройте её в отчёте.")
        check(unfinished.content().belongsTo(report)) {
            "Стройка или дата отчёта изменилась. Откройте работу из задания за исходную дату."
        }
        if (line.extraAssignment) {
            val view = assignmentDisplay(assignments.snapshots(), report.date, Instant.now(), ZoneId.of(report.companyZoneId))
            check(!view.loaded || view.sites.any { site -> site.constructionId == report.constructionId &&
                site.items.any { work -> work.identity == line.assignmentIdentity() && work.canTransfer } }) {
                "Этого задания больше нет в актуальной выдаче."
            }
        }
        val current = load(report)
        val input = current.input()
        edit(UUID.fromString(id), report.revision, input.copy(lines = input.lines + line), action)
        assignments.deleteDraft(id, unfinished.identity)
    }

    internal suspend fun discardAssignment(id: String, line: WorkLine) = db.withTransaction {
        val report = dao.report(id) ?: return@withTransaction
        activeDrafts(report).firstOrNull { it.content().line.id == line.id }?.let {
            assignments.deleteDraft(id, it.identity)
        }
    }

    private suspend fun activeDrafts(report: ReportRecord) =
        assignments.drafts(report.id).filter { it.content().belongsTo(report) }

    suspend fun suggested(placement: ReportPlacement, now: Instant): SuggestedShift {
        val zone = SubmissionWindow.effectiveZone(placement.companyZone, placement.siteZone)
        val today = now.atZone(zone).toLocalDate()
        val nightEndsAt = dao.nightWindowEndTimes(
            placement.constructionId?.toString(), placement.unlistedSiteName, today.minusDays(1).toString(),
        ).maxOfOrNull(::parseFieldInstant)
        return SubmissionWindow.suggested(today, now, nightEndsAt)
    }

    suspend fun create(id: UUID, input: ReportInput, action: LocalAction, extraScope: Boolean = false,
        assignmentSiteName: String? = null): LocalReport =
        change(id, action, ReportAction.CREATE) { key ->
            val placement = input.placement
            val zone = SubmissionWindow.effectiveZone(placement.companyZone, placement.siteZone)
            val report = ReportRecord(
                id = key,
                constructionId = placement.constructionId?.toString(),
                unlistedSiteName = placement.unlistedSiteName,
                companyZoneId = placement.companyZone.id,
                siteZoneId = placement.siteZone?.id,
                windowZoneId = zone.id,
                date = input.date.toString(),
                shift = input.shift,
                windowEndsAt = SubmissionWindow.endsAt(zone, input.date, input.shift).toString(),
                hours = input.hours,
                note = input.note,
                status = ReportStatus.DRAFT,
                submittedAt = null,
                revision = 1,
                hasExtraAssignmentScope = extraScope,
                assignmentSiteName = assignmentSiteName,
                nonProjectKey = nonProjectKey(input.date.toString(), input.shift).takeIf { placement.nonProject },
            )
            dao.insert(report)
            replaceLines(key, input.lines)
            LocalReport(report, input.lines)
        }

    internal suspend fun nonProjectReport(day: String, shift: Shift): LocalReport? =
        dao.nonProjectReport(nonProjectKey(day, shift))?.let { load(it) }

    internal suspend fun nonProjectSnapshots() = NonProjectSync(db).snapshots()

    internal suspend fun requestNonProject(date: String) = NonProjectSync(db).request(date)

    internal suspend fun nonProjectDrafts(): List<NonProjectDraft> = NonProjectSync(db).drafts()

    internal suspend fun persistNonProjectDraft(draft: NonProjectDraft) = NonProjectSync(db).changeDraft(draft.key, draft)

    internal suspend fun finishNonProjectDraft(key: String, save: suspend () -> Unit) = db.withTransaction {
        save()
        NonProjectSync(db).changeDraft(key, null)
    }

    internal suspend fun discardNonProjectDraft(key: String, profile: FieldSession) = db.withTransaction {
        NonProjectSync(db).changeDraft(key, null)
        reconcileReports(profile)
    }

    suspend fun edit(id: UUID, revision: Long, input: ReportInput, action: LocalAction): LocalReport =
        editWithPhotos(id, revision, input, action)

    internal suspend fun editWithPhotos(id: UUID, revision: Long, input: ReportInput, action: LocalAction,
        added: QueuedPhoto? = null, removed: String? = null, acceptedRepair: Boolean = false): LocalReport =
        change(id, action, ReportAction.EDIT) { key ->
            val current = requireRevision(key, revision)
            check((current.status == ReportStatus.ACCEPTED) == acceptedRepair) { "Откройте исправление принятого отчёта." }
            val delivery = db.deliveryDao().state(key)
            check(delivery?.refusal != "period-closed" && remoteReport(delivery?.remoteId ?: key)?.fieldText("periodClosed") != "true") { "Период закрыт." }
            // Для отвергнутой правки основанием остаётся последняя принятая версия, включая её часы.
            val pending = if (acceptedRepair) dao.pendingAfter(key, 0) else emptyList()
            val rejected = if (current.isNonProject && delivery?.canCorrectRejection == true &&
                pending.all { it.action == ReportAction.EDIT }) pending.firstOrNull()?.snapshot() else null
            val repairBase = if (acceptedRepair) {
                check(input.placement.constructionId == null || input.lines.none(WorkLine::needsCatalogMapping)) {
                    "Перед сохранением выберите вид работы и материалы из справочников."
                }
                check((pending.isEmpty() || rejected != null) && delivery?.version != null) {
                    "Проверьте очередь или синхронизируйте отчёт."
                }
                if (rejected != null) rejected.repairBase else load(current).lines
            } else if ((current.constructionId != null || current.isNonProject) && delivery?.bindingJson == null &&
                (current.status == ReportStatus.SUBMITTED || delivery?.version != null)) {
                load(current).lines
            } else null
            val placement = input.placement
            check(placement.nonProject == current.isNonProject)
            val constructionId = placement.constructionId?.toString()
            val date = input.date.toString()
            val keyChanged = current.constructionId != constructionId ||
                current.date != date || current.shift != input.shift
            check(!keyChanged || current.status.keyEditable) { "Стройка, дата и смена поданного отчёта зафиксированы." }
            val dateOrSiteChanged = current.constructionId != constructionId || current.date != date
            check(!dateOrSiteChanged || activeDrafts(current).isEmpty()) {
                "Сначала сохраните факт или уберите незаполненную работу из задания."
            }
            val zone = SubmissionWindow.effectiveZone(placement.companyZone, placement.siteZone)
            val report = current.copy(
                constructionId = constructionId,
                unlistedSiteName = placement.unlistedSiteName,
                companyZoneId = if (keyChanged) placement.companyZone.id else current.companyZoneId,
                siteZoneId = if (keyChanged) placement.siteZone?.id else current.siteZoneId,
                windowZoneId = if (keyChanged) zone.id else current.windowZoneId,
                date = date,
                shift = input.shift,
                nonProjectKey = nonProjectKey(date, input.shift).takeIf { placement.nonProject },
                windowEndsAt = if (keyChanged) {
                    SubmissionWindow.endsAt(zone, input.date, input.shift).toString()
                } else {
                    current.windowEndsAt
                },
                hours = input.hours,
                note = input.note,
                revision = current.revision + 1,
            )
            dao.update(report)
            val lines = if (dateOrSiteChanged) input.lines.map(WorkLine::withoutAssignment)
                else db.withNonProjectProofs(report, input.lines)
            val removedLines = dao.lines(key).filter { old -> lines.none { it.id == old.value.id } }
            for (row in removedLines) db.photoDao().removeLine(key, row.value.id)
            replaceLines(key, lines)
            if (added != null) db.photoDao().add(added)
            if (removed != null) db.photoDao().remove(removed)
            val baseHeader = if (rejected != null) rejected.repairBaseHeader else repairBase?.let { ReportEditBaseHeader(current.hours) }
            LocalReport(report, lines, repairBase = repairBase, repairBaseHeader = baseHeader)
        }

    suspend fun submit(id: UUID, revision: Long, action: LocalAction): LocalReport =
        change(id, action, ReportAction.SUBMIT) { key ->
            val current = requireRevision(key, revision)
            check(current.status.keyEditable) { "Отчёт уже подан." }
            check(activeDrafts(current).isEmpty()) { "Введите факт или уберите незаполненные работы из задания." }
            check(current.isNonProject || current.constructionId != null || !current.unlistedSiteName.isNullOrBlank()) {
                "Укажите название стройки."
            }
            val submittedAt = SubmissionWindow.momentOfManual(action.deviceTime, parseFieldInstant(current.windowEndsAt))
            val report = current.copy(
                status = ReportStatus.SUBMITTED, submittedAt = submittedAt.toString(), revision = current.revision + 1,
            )
            dao.update(report)
            load(report)
        }

    /** Подтверждённая привязка этого отчёта сохраняет исходные дату, смену, пояс и окно. */
    suspend fun applyConfirmedSite(id: UUID, constructionId: UUID, siteZone: ZoneId?): LocalReport =
        db.withTransaction {
            require(siteZone == null || siteZone.id in ZoneId.getAvailableZoneIds())
            val current = requireNotNull(dao.report(id.toString()))
            check(!current.isNonProject) { "Внепроектный отчёт нельзя привязать к стройке." }
            val targetId = constructionId.toString()
            check(current.constructionId == null || current.constructionId == targetId)
            if (current.constructionId == targetId) return@withTransaction load(current)
            val report = current.copy(
                constructionId = targetId,
                unlistedSiteName = null,
                siteZoneId = siteZone?.id,
                revision = current.revision + 1,
            )
            dao.update(report)
            load(report)
        }

    private suspend fun change(
        id: UUID,
        action: LocalAction,
        kind: ReportAction,
        write: suspend (String) -> LocalReport,
    ): LocalReport = db.withTransaction {
        val key = id.toString()
        val actionId = action.id.toString()
        dao.action(actionId)?.let { previous ->
            check(previous.reportId == key && previous.action == kind)
            return@withTransaction previous.snapshot()
        }
        val saved = write(key)
        dao.enqueue(PendingReportAction(
            actionId = actionId,
            reportId = key,
            action = kind,
            deviceTime = action.deviceTime.toString(),
            snapshotJson = Json.encodeToString(saved),
        ))
        saved
    }

    private suspend fun requireRevision(key: String, revision: Long): ReportRecord {
        val report = requireNotNull(dao.report(key)) { "Отчёт не найден." }
        check(report.revision == revision) { "Отчёт уже изменён." }
        return report
    }

    private suspend fun replaceLines(reportId: String, lines: List<WorkLine>) {
        dao.deleteLines(reportId)
        dao.insertLines(lines.mapIndexed { index, line -> ReportLineRecord(reportId, index, line) })
    }

    private suspend fun load(report: ReportRecord): LocalReport =
        LocalReport(report, dao.lines(report.id).map { it.value })

    override fun close() = db.close()

    companion object {
        fun open(context: Context, owner: ReportOwner): OfflineReportStore =
            OfflineReportStore(OfflineDatabase.open(context, owner), LocalPhotoFiles(context, owner))
    }
}
