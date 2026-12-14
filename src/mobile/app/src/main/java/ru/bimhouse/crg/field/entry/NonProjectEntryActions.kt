package ru.bimhouse.crg.field.entry

import java.time.LocalDate
import java.util.UUID

internal fun EntryModel.loadNonProjectAssignments(date: LocalDate) = runWrite(quiet = true, scheduleExchange = true) {
    requestNonProject(date.toString())
}

internal fun EntryModel.discardNonProjectDraft(key: String) {
    val profile = session ?: return
    runWrite {
        discardNonProjectDraft(key, profile)
        clearNonProjectDraft(key)
    }
}

internal fun EntryModel.saveNonProject(draft: NonProjectDraft, submitNow: Boolean) {
    val date = LocalDate.parse(draft.date)
    val shift = draft.shift
    val hours = draft.hours
    val lines = draft.lines
    val profile = session ?: return
    val parsed = hours.reportHoursOrNull()
    runWrite(scheduleExchange = true) {
        check(parsed != null || hours.isBlank() && !submitNow) {
            "Укажите часы смены от 0 до 24 с точностью до сотых."
        }
        check(!submitNow || lines.isNotEmpty()) { "Добавьте хотя бы одну работу." }
        lines.nonProjectLineError()?.let { error(it) }
        finishNonProjectDraft(draft.key) {
            val previous = nonProjectReport(draft.date, shift)
            val base = previous?.let { nonProjectSaveBase(it) }
            for (line in lines) {
                val kind = session?.work(line.workTypeId) ?: continue
                val persisted = base?.line(line.id, lines)
                val unit = persisted?.takeIf { it.workTypeId == kind.id }?.unitId
                    ?: line.unitId.takeIf { line.dailyAssignmentId != null }
                    ?: kind.unitId
                check(line.unitId == unit) {
                    "Единица работы «${kind.name}» изменилась. Выберите вид работы снова и проверьте объём."
                }
            }
            val status = previous?.report?.status
            check(parsed != null || status != ReportStatus.SUBMITTED && status != ReportStatus.ACCEPTED) {
                "Укажите часы за смену."
            }
            val input = ReportInput(ReportPlacement(profile.companyZone, nonProject = true),
                date, shift, parsed?.toPlainString(), previous?.report?.note, lines)
            val id = previous?.report?.id?.let(UUID::fromString) ?: UUID.randomUUID()
            val saved = when {
                previous == null -> create(id, input, newEntryAction())
                status == ReportStatus.ACCEPTED -> {
                    check(draft.repair) { "Откройте исправление принятого отчёта." }
                    repairAccepted(previous.copy(report = previous.report.copy(hours = input.hours), lines = lines), newEntryAction())
                }
                else -> edit(id, previous.report.revision, input, newEntryAction())
            }
            if (submitNow) submit(id, saved.report.revision, newEntryAction())
        }
        clearNonProjectDraft(draft.key)
    }
}
