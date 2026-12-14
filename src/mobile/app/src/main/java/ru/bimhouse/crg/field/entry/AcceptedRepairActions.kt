package ru.bimhouse.crg.field.entry

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.selection.toggleable
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.Checkbox
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.unit.dp

@Composable
internal fun AcceptedReportActions(local: LocalReport, model: EntryModel, profile: FieldSession, closed: Boolean,
    repair: LocalReport?, noLineEditor: Boolean) {
    val report = local.report
    val pending = report.id in model.pendingIds
    val reason = model.deliveries[report.id]?.refusal
    if (closed) EntryError("Период закрыт. Обычная правка недоступна.")
    if (repair != null) {
        if (!closed) Text("После доставки изменения вернут этот отчёт в приёмку. Стройка, дата и смена не меняются.")
        if (noLineEditor) Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            TextButton(onClick = model.acceptedRepair::reset, enabled = !model.saving) { Text("Выйти из правки") }
            Button(onClick = model::saveAcceptedRepair, enabled = !model.saving && !closed && repair.lines != local.lines,
                modifier = Modifier.testTag("save-accepted-repair")) { Text("Сохранить") }
        }
        return
    }
    val submittedConflict = report.status == ReportStatus.SUBMITTED && reason == "version-conflict" &&
        model.deliveries[report.id]?.bindingJson == null
    if ((!submittedConflict && report.status != ReportStatus.ACCEPTED) || report.constructionId == null) return
    if (!pending && !closed) {
        Button(onClick = model::startAcceptedRepair, modifier = Modifier.testTag("start-accepted-repair")) {
            Text("Исправить отчёт")
        }
    } else if (pending) {
        Text(when (reason) {
            null -> "Исправление сохранено на телефоне. Ожидает отправки."
            "version-conflict" -> "Отчёт изменился в офисе. Ваши правки сохранены на телефоне."
            else -> fieldExchangeMessage(reason, model.pendingIds.size, report)
        })
        if (reason == "version-conflict" && !closed) TextButton(onClick = { model.readRepairConflict(report.id) }) {
            Text("Перечитать и сравнить")
        }
    }
    RepairConflictDialog(report, model, profile)
}

@Composable
internal fun RepairConflictDialog(report: ReportRecord, model: EntryModel, profile: FieldSession) {
    model.acceptedRepair.review?.takeIf { it.reportId == report.id }?.let { review ->
        var selected by remember(review) { mutableStateOf(emptySet<RepairLineChoice>()) }
        var takeLocalHours by remember(review) { mutableStateOf(false) }
        var fixes by remember(review) { mutableStateOf(NonProjectReviewFixes()) }
        val chosen = applyRepairLineChoices(review, selected)
        val base = review.nonProjectReviewBase()
        val assignments = model.nonProjectAssignments[report.date]?.items.orEmpty().associateBy { it.id }
        val linesAfterReview = if (review.nonProject) fixes.apply(chosen, profile, base) else chosen
        val withoutLinks = if (review.nonProject)
            fixes.copy(changeUnit = emptySet()).apply(chosen, profile, base) else chosen
        var enteredHours by remember(review) { mutableStateOf("") }
        val hoursAfterReview = review.resolveHours(takeLocalHours, enteredHours)
        val alreadyAccepted = review.alreadyAccepted(linesAfterReview, hoursAfterReview)
        val deliveryError = if (review.nonProject) linesAfterReview.nonProjectDeliveryError(profile, base, assignments) else null
        val requiredError = deliveryError ?: if (alreadyAccepted) null else review.requiredLineError(linesAfterReview, profile, hoursAfterReview)
        AlertDialog(onDismissRequest = { model.acceptedRepair.review = null },
            title = { Text("Сверка исправления") },
            text = { Column(Modifier.heightIn(max = 300.dp).verticalScroll(rememberScrollState()),
                verticalArrangement = Arrangement.spacedBy(8.dp)) {
                if (review.movedTo != null) {
                    val moved = review.movedTo
                    val shift = if (moved.shift == Shift.DAY) "дневная" else "ночная"
                    Text("В офисе отчёт перенесли на ${shortDate(moved.date)}, смена «$shift». Он останется без изменений.")
                    Text("Проверьте работы и часы. На исходную смену будет отправлен отдельный отчёт.")
                }
                if (alreadyAccepted) Text("Этот состав уже принят в офисе. После подтверждения повторная подача не потребуется.")
                else if (review.remoteAccepted) Text("Офис уже принял отчёт. Изменение состава вернёт его в приёмку.")
                if (review.submitPending && !alreadyAccepted) {
                    Text("Подача отчёта сохранена в очереди.")
                    if (!review.chooseHours && !review.needsHoursInput) Text("Часы смены после сверки: ${review.hours ?: "Не указаны"}.")
                }
                if (review.needsHoursInput) OutlinedTextField(
                    value = enteredHours, onValueChange = { enteredHours = it },
                    label = { Text("Часы за смену") }, singleLine = true,
                )
                if (review.chooseHours) ReviewChoice(
                    "Часы смены. В офисе: ${review.remoteHours ?: "Не указаны"}. На телефоне: ${review.localHours ?: "Не указаны"}.",
                    takeLocalHours, { takeLocalHours = it })
                if (review.lineChoices.isNotEmpty()) {
                    if (review.restoreSubmission)
                        Text("После подачи все строки убраны. Выберите работы из сохранённой подачи, которые нужно восстановить.")
                    else if (review.nonProject && review.remoteId != review.reportId)
                        Text("На эту смену уже есть отчёт. Сверьте состав и выберите значения для спорных строк.")
                    else if (review.nonProject || review.hasLineBase)
                        Text("Отметьте, какие значения взять с телефона. Связанные реквизиты показаны вместе.")
                    else Text("У старой правки нет исходного снимка. Отметьте, что перенести с телефона. Остальное сохранится в офисной версии.")
                    val office = review.remote.associateBy { it.id }
                    val phone = review.choiceLines.associateBy { it.id }
                    val site = profile.siteForReport(report)
                    review.lineChoices.groupBy { it.lineId }.forEach { (id, changes) ->
                        val remote = office[id]
                        val localLine = phone[id]
                        Text(profile.lineName(requireNotNull(remote ?: localLine)))
                        changes.forEach { change ->
                            val label = change.fields.joinToString(" + ") { it.label }
                            val old = change.fields.joinToString(" · ") { reviewValue(it, remote, profile, site, review.nonProject) }
                            val new = change.fields.joinToString(" · ") { reviewValue(it, localLine, profile, site, review.nonProject) }
                            ReviewChoice("$label. В офисе: $old. На телефоне: $new.", change in selected) {
                                selected = if (it) selected + change else selected - change
                                fixes = fixes.copy(detach = fixes.detach - id, changeUnit = fixes.changeUnit - id)
                            }
                        }
                    }
                }

                if (review.nonProject) {
                    for (line in chosen) {
                        if (line.id in fixes.detach || line.missingNonProjectProof(base.serverLine(line.id), assignments[line.dailyAssignmentId])) {
                            ReviewChoice("Убрать связь с заданием · ${profile.lineName(line)}", line.id in fixes.detach) {
                                fixes = fixes.copy(detach = if (it) fixes.detach + line.id else fixes.detach - line.id,
                                    changeUnit = fixes.changeUnit - line.id)
                            }
                        }
                    }
                    for (line in withoutLinks) {
                        val unit = line.nonProjectExpectedUnit(profile, base, withoutLinks)
                        if (unit != line.unitId) {
                            val action = if (line.dailyAssignmentId == null) "Принять актуальную единицу и очистить объём"
                                else "Принять актуальную единицу, снять связь с заданием и очистить объём"
                            ReviewChoice("$action · ${profile.lineName(line)}", line.id in fixes.changeUnit) {
                                fixes = fixes.copy(changeUnit = if (it) fixes.changeUnit + line.id else fixes.changeUnit - line.id)
                            }
                        }
                    }
                }
                requiredError?.let { EntryError(it) }
                val groups = if (review.movedTo == null)
                    listOf("Офисный состав" to review.remote, "Состав после сверки" to linesAfterReview)
                else listOf("Новый отчёт за исходную смену" to linesAfterReview)
                groups.forEach { (title, rows) ->
                    Text(title)
                    if (rows.isEmpty()) Text("Нет строк")
                    rows.forEach { row -> Text("${profile.lineName(row)} · ${row.volume.orEmpty()}") }
                }
                review.resumeDraft(linesAfterReview, hoursAfterReview)?.let { draft ->
                    Text("В форме до отдельного сохранения останется незавершённый ввод.")
                    Text("Часы в форме · ${draft.hours.ifBlank { "не указаны" }}")
                    draft.lines.forEach { Text("${profile.lineName(it)} · ${it.volume.orEmpty()}") }
                }
            } },
            dismissButton = { TextButton(onClick = { model.acceptedRepair.review = null }) { Text("Отмена") } },
            confirmButton = {
                Button(onClick = { model.applyRepairConflict(selected, takeLocalHours, enteredHours, fixes) },
                    enabled = !model.saving && requiredError == null) {
                    Text(if (review.movedTo == null) "Сохранить этот состав" else "Создать на исходную смену")
                }
            },
        )
    }
}

@Composable
private fun ReviewChoice(label: String, checked: Boolean, onCheckedChange: (Boolean) -> Unit) {
    Row(Modifier.toggleable(checked, role = Role.Checkbox, onValueChange = onCheckedChange),
        horizontalArrangement = Arrangement.spacedBy(4.dp)) {
        Checkbox(checked, onCheckedChange = null)
        Text(label, Modifier.weight(1f))
    }
}

private fun reviewValue(field: RepairLineField, line: WorkLine?, profile: FieldSession, site: EntrySite?,
    nonProject: Boolean): String {
    if (line == null) return "Нет строки"
    fun work() = listOfNotNull(
        profile.work(line.workTypeId)?.name ?: line.customName ?: line.workTypeId ?: profile.lineName(line),
        profile.work(line.workTypeId)?.variants?.find { it.id == line.variantId }?.name ?: line.variantId,
        listOfNotNull(line.volume, profile.unit(line.unitId) ?: line.unitId).joinToString(" "),
    ).joinToString(" · ")
    fun section() = if (nonProject) null
        else site?.sections?.find { it.id == line.sectionId }?.name ?: line.sectionId ?: "По стройке в целом"
    fun assignment() = line.assignmentIdentity()?.let { line.assignmentName ?: "Из задания ($it)" }
    fun crew() = if (!line.isCrew) "Индивидуально" else
        (listOfNotNull(line.crewRole) + line.participants.map { id -> site?.crew?.find { it.id == id }?.name ?: id }).joinToString(", ")
    fun materials() = line.materials.joinToString(", ") { material ->
        listOfNotNull(profile.materials.find { it.id == material.nomenclatureId }?.name ?: material.nomenclatureId, material.note)
            .joinToString(" · ")
    }
    fun photos() = line.photos.joinToString(", ") { it.originalName ?: it.id }
    return when (field) {
        RepairLineField.ROW -> listOfNotNull(work(), section(), assignment(), line.location, line.comment, crew().takeUnless { nonProject }, materials(), photos())
            .filter { it.isNotBlank() }.joinToString(" · ")
        RepairLineField.WORK -> work()
        RepairLineField.VOLUME -> line.volume
        RepairLineField.SECTION -> section()
        RepairLineField.ASSIGNED_WORK -> listOfNotNull(work(), section(), assignment()).joinToString(" · ")
        RepairLineField.PLACE -> line.location
        RepairLineField.COMMENT -> line.comment
        RepairLineField.CREW -> crew()
        RepairLineField.MATERIALS -> materials()
        RepairLineField.PHOTOS -> photos()
    }.orEmpty().ifBlank { "Не указано" }
}
