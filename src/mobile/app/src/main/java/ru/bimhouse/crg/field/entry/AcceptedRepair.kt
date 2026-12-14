package ru.bimhouse.crg.field.entry

import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue

/** Осознанная правка: до «Сохранить» не меняет ни отчёт, ни исходную очередь. */
internal class AcceptedRepair {
    var draft by mutableStateOf<LocalReport?>(null)
        private set
    var review by mutableStateOf<RepairReview?>(null)
    var closedIds by mutableStateOf<Set<String>>(emptySet())

    fun start(report: LocalReport) { draft = report }
    fun reset() { draft = null; review = null }
    fun update(lines: (List<WorkLine>) -> List<WorkLine>): Boolean {
        val current = draft ?: return false
        draft = current.copy(lines = lines(current.lines))
        return true
    }
}

internal data class RepairReview(
    val reportId: String,
    val version: String,
    val local: List<WorkLine>,
    val remote: List<WorkLine>,
    val remoteHours: String?,
    val remoteNote: String?,
    val merged: List<WorkLine>,
    val remoteReport: ReportRecord,
    val queue: List<PendingReportAction>,
    val localHours: String?,
    val hours: String?,
    val chooseHours: Boolean,
    private val differences: List<RepairLineChoice>,
    val hasLineBase: Boolean,
    val nonProject: Boolean,
    val remoteId: String,
    val unfinished: NonProjectDraft?,
    val movedTo: ReportRecord? = null,
) {
    val submitPending: Boolean get() = queue.any { it.action == ReportAction.SUBMIT }
    val remoteStatus: ReportStatus get() = remoteReport.status
    val remoteAccepted: Boolean get() = remoteStatus == ReportStatus.ACCEPTED

    // После подачи могли удалить все строки. Для подтверждения пустого черновика
    // предлагаем восстановить работу из SUBMIT, но не возвращаем её без выбора.
    val restoreSubmission = nonProject && submitPending && remoteStatus.keyEditable &&
        local.isEmpty() && merged.isEmpty()
    val choiceLines = if (!restoreSubmission) local else {
        val submitted = queue.single { it.action == ReportAction.SUBMIT }.snapshot().lines
        // Старый клиент мог заменить снимок подачи пустой правкой до ответа сервера.
        submitted.ifEmpty { queue.asReversed().firstNotNullOfOrNull { action ->
            action.snapshot().lines.takeIf { it.isNotEmpty() }
        }.orEmpty() }
    }
    val lineChoices = if (restoreSubmission) choiceLines.map { RepairLineChoice(it.id, RepairLineField.ROW) } else differences

    val needsHoursInput: Boolean get() = nonProject && (submitPending || !remoteStatus.keyEditable) &&
        localHours == null && remoteHours == null

    fun resolveHours(takeLocal: Boolean, entered: String?): String? = when {
        needsHoursInput -> entered?.reportHoursOrNull()?.toPlainString()
        takeLocal -> localHours
        else -> hours
    }

    fun matchesRemote(lines: List<WorkLine>, reviewedHours: String?): Boolean {
        if (!sameReportHours(reviewedHours, remoteHours) || lines.size != remote.size) return false
        if (!nonProject) return lines == remote
        // Подтверждение хранится на телефоне и не меняет состав работ на сервере.
        return lines.indices.all { i -> lines[i].copy(assignmentProof = remote[i].assignmentProof) == remote[i] }
    }

    fun alreadyAccepted(lines: List<WorkLine>, reviewedHours: String?): Boolean =
        (nonProject || submitPending) && remoteAccepted && matchesRemote(lines, reviewedHours)
}

internal fun sameReportHours(a: String?, b: String?): Boolean {
    val first = a.decimalOrNull() ?: return a == b
    val second = b.decimalOrNull() ?: return a == b
    return first.compareTo(second) == 0
}

internal fun List<PendingReportAction>.canReviewReportConflict(): Boolean {
    val report = lastOrNull()?.snapshot()?.report ?: return false
    if (report.isNonProject) return count { it.action == ReportAction.SUBMIT } <= 1
    return report.constructionId != null && report.status in setOf(ReportStatus.ACCEPTED, ReportStatus.SUBMITTED) &&
        dropLast(1).all { it.action == ReportAction.EDIT } && last().action != ReportAction.CREATE
}
