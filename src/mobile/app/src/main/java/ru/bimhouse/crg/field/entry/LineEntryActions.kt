package ru.bimhouse.crg.field.entry

import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import java.time.Instant
import java.util.UUID

internal fun newEntryAction() = LocalAction(UUID.randomUUID(), Instant.now())

internal suspend fun OfflineReportStore.rewrite(id: String, addedPhoto: QueuedPhoto? = null, removedPhoto: String? = null,
    transform: (ReportInput) -> ReportInput): LocalReport {
    val uuid = UUID.fromString(id)
    val current = requireNotNull(report(uuid))
    val record = current.report
    val old = current.input()
    val next = transform(old)
    return if (old == next) current else editWithPhotos(uuid, record.revision, next, newEntryAction(), addedPhoto, removedPhoto)
}

internal fun EntryModel.search(query: String) { editor = editor?.copy(query = query) }
internal fun EntryModel.source(source: WorkSource) { editor = editor?.copy(source = source) }

internal fun EntryModel.chooseWork(kind: EntryWork?) {
    val active = editor ?: return
    editor = active.copy(
        line = active.line.withWork(kind),
        step = WorkStep.DETAILS,
        errors = emptyList(),
    )
}

internal fun EntryModel.chooseReplacementAssignment(work: FieldAssignmentWork) {
    val active = editor ?: return
    if (!work.isExtra || !work.canTransfer || work.assignmentProof == null) return
    val line = active.line.copy(workTypeId = work.workTypeId, unitId = work.unitId, sectionId = work.sectionId,
        variantId = active.line.variantId.takeIf { active.line.workTypeId == work.workTypeId },
        volume = active.line.volume.takeIf { active.line.unitId == work.unitId },
        dailyAssignmentId = work.dailyAssignmentId, assignmentScheduleWorkId = null, assignmentProof = work.assignmentProof,
        assignmentName = work.name, extraAssignment = true)
    editor = active.copy(line = line, assignmentOrigin = line, step = WorkStep.DETAILS, levelChosen = true,
        errors = emptyList())
}

internal fun EntryModel.changeLine(line: WorkLine) { editor = editor?.copy(line = line, errors = emptyList()) }

internal fun EntryModel.selectLineLevel(level: String) {
    val active = editor ?: return
    val section = level.takeUnless { it == WHOLE_SITE_LEVEL }
    editor = active.copy(line = active.line.copy(sectionId = section), levelChosen = true, errors = emptyList())
}

internal fun EntryModel.swapLineWork() {
    editor = editor?.copy(step = WorkStep.PICK, errors = emptyList())
}

internal fun EntryModel.removeLine(lineId: String) {
    if (acceptedRepair.update { rows -> rows.filterNot { it.id == lineId } }) return
    val local = current ?: return
    val row = local.lines.find { it.id == lineId } ?: return
    val owner = session?.owner ?: return
    runWrite(scheduleExchange = true) {
        rewrite(local.report.id) { input -> input.copy(lines = input.lines.filterNot { it.id == lineId }) }
        withContext(Dispatchers.IO) {
            val files = LocalPhotoFiles(getApplication(), owner)
            row.photos.forEach { files.photo(it.id).delete() }
        }
    }
}

internal fun EntryModel.backFromLine() {
    val active = editor ?: return
    editor = when {
        active.step == WorkStep.PICK && active.existing -> active.copy(step = WorkStep.DETAILS)
        active.step == WorkStep.EXTRAS -> active.copy(step = WorkStep.DETAILS)
        active.step == WorkStep.DETAILS && !active.existing -> active.copy(step = WorkStep.PICK)
        else -> null
    }
}

internal fun EntryModel.nextLine() {
    val active = editor ?: return
    val local = current ?: return
    val edited = if (active.assignmentOrigin?.let(active.line::sameAssignmentDetails) != false) active.line
        else active.line.withoutAssignment()
    val profile = session ?: return
    val missing = profile.missing(edited, assignmentKind(local, edited, profile)) +
        if (active.missingLevel(profile.siteForReport(local.report))) listOf("Раздел стройки") else emptyList()
    if (missing.isNotEmpty()) {
        editor = active.copy(errors = missing)
        return
    }
    if (active.step == WorkStep.DETAILS) {
        editor = active.copy(step = WorkStep.EXTRAS)
        return
    }
    val line = edited.copy(
        customName = active.line.customName?.trim(),
        materials = active.line.materials.filter { it.nomenclatureId != null || !it.note.isNullOrBlank() },
    )
    if (acceptedRepair.update { rows ->
        if (active.existing) rows.map { if (it.id == line.id) line else it } else rows + line
    }) {
        editor = null
        return
    }
    runWrite(scheduleExchange = active.assignmentDraft) {
        if (active.assignmentDraft) saveAssignment(local.report.id, line, newEntryAction())
        else rewrite(local.report.id) { input ->
            val lines = if (active.existing) input.lines.map { if (it.id == line.id) line else it }
            else input.lines + line
            input.copy(lines = lines)
        }
        editor = null
    }
}
