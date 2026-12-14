package ru.bimhouse.crg.field.entry

internal fun EntryModel.startAcceptedRepair() {
    val source = current ?: return
    if (source.report.status == ReportStatus.ACCEPTED && source.report.id !in acceptedRepair.closedIds &&
        source.report.id !in pendingIds) acceptedRepair.start(source)
}

internal fun EntryModel.saveAcceptedRepair() {
    val draft = acceptedRepair.draft ?: return
    if (draft.lines == current?.lines) return
    runWrite(scheduleExchange = true) {
        repairAccepted(draft, newEntryAction())
        acceptedRepair.reset()
    }
}

internal fun EntryModel.readRepairConflict(reportId: String? = current?.report?.id) {
    val id = reportId ?: return
    val profile = session ?: return
    runWrite {
        acceptedRepair.review = checkNotNull(repairReview(id, profile)) {
            "Свежая версия ещё не получена или период уже закрыт. Синхронизируйте отчёты."
        }
    }
}

internal fun EntryModel.applyRepairConflict(
    selected: Set<RepairLineChoice>, takeLocalHours: Boolean, enteredHours: String, fixes: NonProjectReviewFixes,
) {
    val review = acceptedRepair.review ?: return
    val profile = session ?: return
    runWrite(scheduleExchange = true) {
        applyReviewedDraft(review, profile, selected, takeLocalHours, enteredHours, fixes)
        acceptedRepair.reset()
    }
}
