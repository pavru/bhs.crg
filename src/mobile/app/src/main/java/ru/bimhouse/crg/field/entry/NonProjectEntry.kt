package ru.bimhouse.crg.field.entry

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.relocation.BringIntoViewRequester
import androidx.compose.foundation.relocation.bringIntoViewRequester
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.FilledTonalButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedCard
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp
import java.time.LocalDate
import java.util.UUID

@Composable
internal fun NonProjectEntry(model: EntryModel, profile: FieldSession, online: Boolean) {
    val opened = model.current?.report?.takeIf { it.isNonProject }
    val latestDraft = model.nonProjectDrafts.values.lastOrNull()
    var date by remember(opened?.id) {
        val initial = opened?.date ?: latestDraft?.date
        mutableStateOf(initial?.let(LocalDate::parse) ?: LocalDate.now(profile.companyZone))
    }
    var shift by remember(opened?.id) { mutableStateOf(opened?.shift ?: latestDraft?.shift ?: Shift.DAY) }
    var chooseDate by remember { mutableStateOf(false) }
    // Дату задаёт также выбранный отчёт или восстановленная форма, минуя календарь.
    LaunchedEffect(profile.owner, date) { model.loadNonProjectAssignments(date) }
    val key = nonProjectKey(date.toString(), shift)
    val local = model.reports.find { it.report.nonProjectKey == key }
    val snapshot = model.nonProjectAssignments[date.toString()]
    val assignments = snapshot?.items.orEmpty()
    val stored = model.nonProjectDrafts[key]
    val saved = NonProjectDraft(date.toString(), shift, local?.report?.hours.orEmpty(), local?.lines.orEmpty())
    val status = local?.report?.status ?: ReportStatus.DRAFT
    val reportId = local?.report?.id
    val pending = reportId in model.pendingIds
    val closed = reportId in model.acceptedRepair.closedIds
    val delivery = reportId?.let { model.deliveries[it] }
    val reason = delivery?.refusal
    val canRepair = status == ReportStatus.ACCEPTED && !closed && (!pending || delivery?.canCorrectRejection == true)
    val conflict = reason == "version-conflict" || reason == "report-key-taken"
    var createOpen by remember(key) { mutableStateOf(false) }
    var repairOpen by remember(key) { mutableStateOf(false) }
    var confirmDiscard by remember(key) { mutableStateOf(false) }
    val repair = canRepair && (repairOpen || stored?.repair == true)
    val canEdit = !closed && !conflict && (status != ReportStatus.ACCEPTED || repair)
    val draft = if (canEdit) (stored ?: saved).copy(repair = repair) else saved
    val lines = draft.lines
    val edit = local != null || stored != null || createOpen
    var focus by remember(key) { mutableStateOf<String?>(null) }
    var openLineCount by remember(key) { mutableIntStateOf(0) }
    val linePosition = remember(key) { BringIntoViewRequester() }

    LaunchedEffect(focus, openLineCount, canEdit) {
        if (!canEdit && lines.any { it.id == focus }) linePosition.bringIntoView()
    }

    val savedById = saved.lines.associateBy { it.id }
    val editBase = model.nonProjectEditBase(reportId)
    fun queuedLine(id: String) = editBase?.line(id, lines)
    fun changeLine(line: WorkLine) = model.changeNonProjectDraft(draft.changeLine(line, queuedLine(line.id)))
    fun baseLine(id: String) = if (editBase == null) savedById[id] else queuedLine(id)
    fun missingProof(line: WorkLine): Boolean {
        val persisted = if (editBase == null) savedById[line.id] else editBase.serverLine(line.id)
        return line.missingNonProjectProof(persisted, assignments.find { it.id == line.dailyAssignmentId })
    }

    fun detach(line: WorkLine) = model.changeNonProjectDraft(draft.detachLine(line.id))
    fun issuedLine(line: WorkLine): WorkLine? =
        line.takeIf { it.dailyAssignmentId != null } ?: draft.assignmentOrigins[line.id]?.takeUnless { origin ->
            lines.any { it.id != line.id && it.dailyAssignmentId == origin.dailyAssignmentId }
        }

    fun add(assignment: NonProjectAssignment) {
        val existing = lines.find { it.dailyAssignmentId == assignment.id }
        if (existing != null) {
            focus = existing.id
            openLineCount++
            return
        }
        val line = WorkLine(id = UUID.randomUUID().toString(), workTypeId = assignment.workTypeId, unitId = assignment.unitId,
            customName = assignment.name.takeIf { assignment.workTypeId == null }, dailyAssignmentId = assignment.id,
            assignmentProof = assignment.assignmentProof, assignmentName = assignment.name)
        model.changeNonProjectDraft(draft.copy(lines = lines + line))
        focus = line.id
    }

    Column(Modifier.fillMaxSize().verticalScroll(rememberScrollState()).padding(16.dp),
        verticalArrangement = Arrangement.spacedBy(12.dp)) {
        EntryHeading("Внепроектные работы")
        if (!online) Text("Нет связи · сохранённые задания и отчёты")
        OutlinedButton(onClick = { chooseDate = true }) { Text("Начало смены · ${shortDate(date.toString())}") }
        Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            for ((option, title) in listOf(Shift.DAY to "Дневная", Shift.NIGHT to "Ночная")) {
                if (option == shift) FilledTonalButton(onClick = {}) { Text(title) }
                else OutlinedButton(onClick = { shift = option }) { Text(title) }
            }
        }
        if (snapshot?.date != date.toString()) Text("Задания на эту дату ещё не загружены")
        for (assignment in assignments) OutlinedCard(Modifier.fillMaxWidth()) {
            Column(Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                Text(assignment.name, style = MaterialTheme.typography.titleMedium)
                val existing = lines.find { it.dailyAssignmentId == assignment.id }
                if (!assignment.canTransfer) Text("Задание отменено")
                if (existing != null || assignment.canTransfer && canEdit) {
                    FilledTonalButton(onClick = { add(assignment) }) {
                        Text(if (existing != null) "Открыть строку" else "В отчёт")
                    }
                }
                if (edit && existing != null && focus == existing.id && canEdit) {
                    NonProjectLineEditor(existing, baseLine(existing.id), issuedLine(existing), profile,
                        onChange = ::changeLine, onDetach = if (missingProof(existing)) ({ detach(existing) }) else null,
                        onRemove = { model.changeNonProjectDraft(draft.removeLine(existing.id)); focus = null })
                }
            }
        }
        if (!edit) Button(onClick = { createOpen = true }) { Text("Создать внепроектный отчёт") }
        if (edit) {
            EntryHeading("Внепроектный отчёт")
            LifeStatus(status)
            local?.report?.returnNote?.let { Text(it) }
            if (canRepair && !repair) {
                OutlinedButton(onClick = { repairOpen = true }) { Text("Исправить отчёт") }
            }
            if (closed) EntryError("Период закрыт. Обычная правка недоступна.")
            if (repair) Text("Сохранение изменений вернёт отчёт в приёмку.")
            val shown = lines.filterNot { line ->
                canEdit && line.id == focus && assignments.any { it.id == line.dailyAssignmentId }
            }
            for (line in shown) {
                val position = if (!canEdit && focus == line.id) Modifier.bringIntoViewRequester(linePosition) else Modifier
                OutlinedCard(Modifier.fillMaxWidth().then(position)) {
                    Column(Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                        Text(profile.lineName(line), style = MaterialTheme.typography.titleMedium)
                        if (canEdit) NonProjectLineEditor(line, baseLine(line.id), issuedLine(line), profile,
                            onChange = ::changeLine, onDetach = if (missingProof(line)) ({ detach(line) }) else null,
                            onRemove = { model.changeNonProjectDraft(draft.removeLine(line.id)) })
                        else if (line.workTypeId != null) Text("Объём · ${line.volume ?: "без объёма"}")
                    }
                }
            }
            if (canEdit) {
                OutlinedButton(onClick = {
                    model.changeNonProjectDraft(draft.copy(lines = lines + WorkLine(UUID.randomUUID().toString(), customName = "")))
                }) { Text("Добавить свою работу") }
                OutlinedTextField(draft.hours, { model.changeNonProjectDraft(draft.copy(hours = it)) },
                    label = { Text("Часы за смену") }, singleLine = true)
                if (draft.detachedLineIds.isNotEmpty())
                    Text("После сохранения изменённая работа будет записана без связи с заданием.",
                        color = MaterialTheme.colorScheme.onSurfaceVariant)
                Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    OutlinedButton(enabled = !model.saving, onClick = {
                        model.saveNonProject(draft, false)
                        repairOpen = false
                    }) { Text("Сохранить") }
                    if (status.keyEditable) Button(enabled = !model.saving, onClick = {
                        model.saveNonProject(draft, true)
                    }) { Text("Подать") }
                }
            } else Text("Часы за смену · ${draft.hours}")
            if (stored != null) {
                TextButton(enabled = !model.saving, onClick = { confirmDiscard = true }) { Text("Отменить ввод") }
            } else if (repairOpen || createOpen && local == null) {
                TextButton(onClick = { repairOpen = false; createOpen = false }) { Text("Закрыть форму") }
            }
            if (local != null) {
                val id = local.report.id
                if (pending) Text("На телефоне · в очереди доставки")
                if (reason != null) EntryError(fieldExchangeMessage(reason, model.pendingIds.size, local.report))
                if (conflict && !closed) TextButton(
                    enabled = !model.saving, onClick = { model.readRepairConflict(id) },
                ) { Text("Перечитать и сравнить") }
                RepairConflictDialog(local.report, model, profile)
            }
        }
        model.message?.let { EntryError(it) }
    }
    if (confirmDiscard) AlertDialog(
        onDismissRequest = { confirmDiscard = false },
        title = { Text("Отменить незавершённый ввод?") },
        text = { Text("Изменения в открытой форме будут удалены.") },
        dismissButton = { TextButton(onClick = { confirmDiscard = false }) { Text("Продолжить ввод") } },
        confirmButton = { TextButton(onClick = {
            model.discardNonProjectDraft(key)
            confirmDiscard = false
            createOpen = false
            repairOpen = false
            focus = null
        }) { Text("Отменить ввод") } },
    )
    if (chooseDate) DateChoice(date, { chooseDate = false }) {
        date = it
        chooseDate = false
    }
}

@Composable
private fun NonProjectLineEditor(
    line: WorkLine, base: WorkLine?, issued: WorkLine?, profile: FieldSession,
    onChange: (WorkLine) -> Unit, onRemove: () -> Unit, onDetach: (() -> Unit)? = null,
) {
    var choosing by remember(line.id) { mutableStateOf(false) }
    Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
        TextButton(onClick = { choosing = !choosing }) { Text("Справочник") }
        TextButton(onClick = {
            choosing = false
            if (line.workTypeId != null) onChange(line.copy(workTypeId = null, unitId = null, volume = null, customName = ""))
        }) { Text("Описание") }
    }
    if (choosing) {
        var search by remember { mutableStateOf("") }
        OutlinedTextField(search, { search = it }, label = { Text("Найти вид работы") }, singleLine = true)
        profile.works.filter { it.name.contains(search.trim(), ignoreCase = true) }.take(12).forEach { work ->
            TextButton(onClick = {
                val unitId = base?.takeIf { it.workTypeId == work.id }?.unitId
                    ?: issued?.takeIf { it.workTypeId == work.id }?.unitId ?: work.unitId
                if (work.id != line.workTypeId || unitId != line.unitId) {
                    onChange(line.copy(workTypeId = work.id, unitId = unitId, customName = null, volume = null))
                }
                choosing = false
            }) { Text(work.name) }
        }
    }
    if (line.workTypeId == null) {
        OutlinedTextField(line.customName.orEmpty(), { onChange(line.copy(customName = it)) },
            label = { Text("Описание работы") })
    } else {
        Text(profile.work(line.workTypeId)?.name ?: line.assignmentName.orEmpty())
        val unit = profile.unit(line.unitId)
        OutlinedTextField(line.volume.orEmpty(), { onChange(line.copy(volume = it.ifBlank { null })) },
            label = { Text(listOfNotNull("Объём (необязательно)", unit).joinToString(" · ")) }, singleLine = true)
    }
    if (onDetach != null) {
        Text("Связь с заданием больше не подтверждена.")
        TextButton(onClick = onDetach) { Text("Убрать связь с заданием") }
    }
    TextButton(onClick = onRemove) { Text("Убрать строку") }
}
