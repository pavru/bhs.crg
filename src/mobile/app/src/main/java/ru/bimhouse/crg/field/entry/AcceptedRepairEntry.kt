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
        repairAccepted(draft, action())
        acceptedRepair.reset()
    }
}

internal fun EntryModel.readRepairConflict() {
    val report = current?.report ?: return
    val profile = session ?: return
    runWrite {
        acceptedRepair.review = checkNotNull(repairReview(report.id, profile)) {
            "Свежая версия ещё не получена или период уже закрыт. Синхронизируйте отчёты."
        }
    }
}

internal fun EntryModel.applyRepairConflict(selected: Set<LegacyRepairChange>, takeLocalHours: Boolean) {
    val review = acceptedRepair.review ?: return
    val profile = session ?: return
    runWrite(scheduleExchange = true) {
        confirmRepairReview(review, profile, action(), selected, takeLocalHours)
        acceptedRepair.reset()
    }
}
