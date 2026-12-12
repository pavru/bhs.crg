package ru.bimhouse.crg.field.entry

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Button
import androidx.compose.material3.FilledTonalButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedCard
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp
import java.time.LocalDate
import java.util.UUID

@Composable
internal fun NonProjectEntry(model: EntryModel, profile: FieldSession, online: Boolean) {
    val snapshot = model.nonProjectAssignments
    val opened = model.current?.report?.takeIf { it.isNonProject }
    var date by remember(opened?.id) {
        mutableStateOf((opened?.date ?: snapshot?.date)?.let(LocalDate::parse) ?: LocalDate.now(profile.companyZone))
    }
    var shift by remember(opened?.id) { mutableStateOf(opened?.shift ?: Shift.DAY) }
    var chooseDate by remember { mutableStateOf(false) }
    val local = model.reports.find { it.report.nonProjectKey == nonProjectKey(date.toString(), shift) }
    val assignments = snapshot?.takeIf { it.date == date.toString() }?.items.orEmpty()
    val key = local?.report?.let { "${it.id}/${it.revision}" } ?: "$date/$shift"
    var edit by remember(key) { mutableStateOf(local != null) }
    var repair by remember(key) { mutableStateOf(false) }
    var focus by remember(key) { mutableStateOf<String?>(null) }
    var lines by remember(key) { mutableStateOf(local?.lines.orEmpty()) }
    var hours by remember(key) { mutableStateOf(local?.report?.hours.orEmpty()) }
    val status = local?.report?.status ?: ReportStatus.DRAFT
    val canEdit = status != ReportStatus.ACCEPTED || repair

    fun add(assignment: NonProjectAssignment) {
        val existing = lines.find { it.dailyAssignmentId == assignment.id }
        if (existing != null) {
            focus = existing.id
            edit = true
            return
        }
        val line = WorkLine(id = UUID.randomUUID().toString(), workTypeId = assignment.workTypeId, unitId = assignment.unitId,
            customName = assignment.name.takeIf { assignment.workTypeId == null }, dailyAssignmentId = assignment.id,
            assignmentProof = assignment.assignmentProof, assignmentName = assignment.name)
        lines = lines + line
        focus = line.id
        edit = true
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
                    NonProjectLineEditor(existing, profile,
                        onChange = { line -> lines = lines.map { if (it.id == line.id) line.withCompatibleAssignment(it) else it } },
                        onRemove = { lines = lines.filterNot { it.id == existing.id }; focus = null })
                }
            }
        }
        if (!edit) Button(onClick = { edit = true }) { Text("Создать внепроектный отчёт") }
        if (edit) {
            EntryHeading("Внепроектный отчёт")
            LifeStatus(status)
            local?.report?.returnNote?.let { Text(it) }
            if (!canEdit) OutlinedButton(onClick = { repair = true }) { Text("Исправить отчёт") }
            if (repair) Text("Сохранение изменений вернёт отчёт в приёмку.")
            val shown = lines.filterNot { line ->
                line.id == focus && assignments.any { it.id == line.dailyAssignmentId }
            }
            for (line in shown) OutlinedCard(Modifier.fillMaxWidth()) {
                Column(Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                    Text(profile.lineName(line), style = MaterialTheme.typography.titleMedium)
                    if (canEdit) NonProjectLineEditor(line, profile,
                        onChange = { edited -> lines = lines.map { if (it.id == edited.id) edited.withCompatibleAssignment(it) else it } },
                        onRemove = { lines = lines.filterNot { it.id == line.id } })
                    else line.volume?.let { Text(it) }
                }
            }
            if (canEdit) {
                OutlinedButton(onClick = { lines = lines + WorkLine(UUID.randomUUID().toString(), customName = "") }) {
                    Text("Добавить свою работу")
                }
                OutlinedTextField(hours, { hours = it }, label = { Text("Часы за смену") }, singleLine = true)
                Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    OutlinedButton(enabled = !model.saving, onClick = {
                        model.saveNonProject(date, shift, hours, lines, false, repair)
                    }) { Text("Сохранить") }
                    if (status.keyEditable) Button(enabled = !model.saving, onClick = {
                        model.saveNonProject(date, shift, hours, lines, true, repair)
                    }) { Text("Подать") }
                }
            } else Text("Часы за смену · $hours")
            local?.report?.id?.let { id ->
                if (id in model.pendingIds) Text("На телефоне · в очереди доставки")
                model.deliveries[id]?.refusal?.let { reason -> EntryError(fieldExchangeMessage(reason, model.pendingIds.size, local.report)) }
            }
        }
        model.message?.let { EntryError(it) }
    }
    if (chooseDate) DateChoice(date, { chooseDate = false }) {
        date = it
        chooseDate = false
        model.loadNonProjectAssignments(it)
    }
}

private fun WorkLine.withCompatibleAssignment(previous: WorkLine): WorkLine =
    if (sameAssignmentDetails(previous) && customName?.trim() == previous.customName?.trim()) this
    else withoutAssignment()

@Composable
private fun NonProjectLineEditor(line: WorkLine, profile: FieldSession, onChange: (WorkLine) -> Unit, onRemove: () -> Unit) {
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
                onChange(line.copy(workTypeId = work.id, unitId = work.unitId, customName = null,
                    volume = line.volume.takeIf { work.id == line.workTypeId }))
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
    TextButton(onClick = onRemove) { Text("Убрать строку") }
}
