package ru.bimhouse.crg.field.entry

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.FilledTonalButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedCard
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.unit.dp
import kotlinx.coroutines.delay
import java.time.Instant
import java.time.LocalDate
import java.time.format.DateTimeFormatter
import java.util.Locale

@Composable
internal fun AssignmentEntry(model: EntryModel, profile: FieldSession, online: Boolean) {
    val state = model.assignments
    var picker by remember { mutableStateOf(false) }
    var now by remember { mutableStateOf(Instant.now()) }
    val display = remember(state.snapshots, state.scope, now, profile.companyZone) {
        assignmentDisplay(state.snapshots, state.scope, now, profile.companyZone)
    }
    LaunchedEffect(online) {
        if (online || state.sync?.scope == null) model.refreshAssignments()
    }
    LaunchedEffect(Unit) {
        while (true) {
            now = Instant.now()
            delay(15_000)
        }
    }
    val today = state.scope == ASSIGNMENT_TODAY
    LazyColumn(
        Modifier.fillMaxSize().testTag("daily-assignments").padding(horizontal = 16.dp),
        verticalArrangement = Arrangement.spacedBy(12.dp),
    ) {
        item(key = "header") {
            Column(Modifier.padding(top = 16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                EntryHeading("Мои задания")
                if (model.nonProjectAssignments.isNotEmpty()) OutlinedButton(onClick = { model.navigate(EntryPage.NON_PROJECT) }) {
                    Text("Внепроектные задания")
                }
                Text(if (today) "Сегодня по местному времени стройки" else "Задания на ${shortDate(state.scope)}",
                    color = MaterialTheme.colorScheme.onSurfaceVariant)
                Row(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalAlignment = Alignment.CenterVertically) {
                    if (today) FilledTonalButton(onClick = { model.refreshAssignments(ASSIGNMENT_TODAY) }) { Text("Сегодня") }
                    else OutlinedButton(onClick = { model.refreshAssignments(ASSIGNMENT_TODAY) }) { Text("Сегодня") }
                    OutlinedButton(onClick = { picker = true }) { Text(if (today) "Выбрать дату" else shortDate(state.scope)) }
                }
                TextButton(onClick = { model.refreshAssignments() }, enabled = online) { Text("Обновить задания") }
            }
        }
        if (state.sync?.failure != null || state.sync?.capable == false || !online) item(key = "connection") {
            Surface(color = MaterialTheme.colorScheme.surfaceContainer, shape = MaterialTheme.shapes.medium) {
                Column(Modifier.fillMaxWidth().padding(12.dp), verticalArrangement = Arrangement.spacedBy(4.dp)) {
                    Text(if (online) state.sync?.failure ?: "Сервер пока не выдаёт задания." else "Нет связи")
                    display.snapshotAt?.let {
                        Text("Сохранённая копия · ${assignmentSavedAt.format(it.atZone(profile.companyZone))}")
                    }
                }
            }
        }
        model.message?.let { message -> item(key = "message") { EntryError(message) } }
        if (display.sites.none { it.items.isNotEmpty() } && display.missingSites.isEmpty()) item(key = "empty") {
            Text(if (display.loaded) "Заданий на эту дату нет" else "Эта дата ещё не загружена",
                Modifier.padding(vertical = 12.dp).testTag("assignment-empty"))
        }
        for (site in display.sites.filter { it.items.isNotEmpty() }) {
            item(key = site.constructionId) {
                Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                    Text(site.name, style = MaterialTheme.typography.titleMedium)
                    Text("${shortDate(site.date)} · ${site.timeZoneId.replace('_', ' ')}",
                        style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
                }
            }
            items(site.items, key = { "${site.constructionId}/${site.date}/${it.identity}" }) { work ->
                val target = AssignmentChoice(site, work)
                val opened = model.current?.takeIf { report -> state.inlineAssignment == work.identity
                    && report.report.constructionId == site.constructionId && report.report.date == site.date }
                AssignmentWorkCard(work, state.linked(target, model.reports), model.saving,
                    transfer = { model.selectAssignment(target) }, inline = {
                        if (opened != null) InlineAssignment(opened, model, profile)
                    }, expanded = opened != null)
            }
        }
        items(display.missingSites, key = { "missing/${it.constructionId}" }) { site ->
            Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                Text("${site.name} · ${shortDate(site.date)}", style = MaterialTheme.typography.titleMedium)
                Text("Эта дата ещё не загружена", color = MaterialTheme.colorScheme.onSurfaceVariant)
            }
        }
        item(key = "bottom") { Column(Modifier.padding(bottom = 16.dp)) {} }
    }
    if (picker) DateChoice(if (today) now.atZone(profile.companyZone).toLocalDate() else LocalDate.parse(state.scope),
        onClose = { picker = false }) {
        picker = false
        model.refreshAssignments(it.toString())
    }
    state.choice?.let { AssignmentShiftChoice(model, it) }
}

@Composable
private fun AssignmentWorkCard(work: FieldAssignmentWork, linked: Boolean, busy: Boolean, transfer: () -> Unit,
    inline: @Composable () -> Unit, expanded: Boolean) {
    OutlinedCard(Modifier.fillMaxWidth()) {
        Column(Modifier.fillMaxWidth().padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
            Text(work.name, style = MaterialTheme.typography.titleMedium)
            val details = listOfNotNull(work.sectionName ?: WHOLE_SITE_LABEL.takeIf { work.isExtra && work.sectionId == null },
                work.unitName).joinToString(" · ")
            if (details.isNotEmpty()) Text(details, color = MaterialTheme.colorScheme.onSurfaceVariant)
            work.plannedVolume?.let { Text("Дневной объём ${it.content} ${work.unitName.orEmpty()}".trimEnd()) }
            val status = when {
                work.state == "completed" -> "Выполнено"
                work.state == "pending" -> "Ожидает приёмки"
                work.scheduleWorkState == "completed" -> "Общий объём выполнен"
                work.scheduleWorkState == "pending" -> "Общий объём ожидает приёмки"
                else -> null
            }
            if (status != null) Text(status, color = MaterialTheme.colorScheme.onSurfaceVariant)
            if (expanded) inline()
            else if (linked || work.canTransfer) {
                FilledTonalButton(onClick = transfer, enabled = !busy, modifier = Modifier.align(Alignment.End)) {
                    Text(if (linked) "Открыть строку" else "В отчёт")
                }
            }
        }
    }
}

@Composable
private fun InlineAssignment(local: LocalReport, model: EntryModel, profile: FieldSession) {
    Text(shiftTitle(local.report), color = MaterialTheme.colorScheme.onSurfaceVariant)
    if (local.report.status.keyEditable) OutlinedTextField(
        value = model.hoursText, onValueChange = model::changeHours, enabled = !model.saving,
        label = { Text("Часы смены") }, singleLine = true,
        keyboardOptions = androidx.compose.foundation.text.KeyboardOptions(
            keyboardType = androidx.compose.ui.text.input.KeyboardType.Decimal),
        modifier = Modifier.fillMaxWidth().testTag("report-hours"),
    )
    val editor = model.editor
    if (editor != null) LineWizard(local, profile, model, editor, inlineAssignment = true)
    else local.lines.firstOrNull { it.assignmentIdentity() == model.assignments.inlineAssignment }?.let { line ->
        Text("Факт · ${line.volume.orEmpty()} ${profile.unit(line.unitId).orEmpty()}".trimEnd())
    }
    Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
        TextButton(onClick = model::showWholeAssignmentReport) { Text("Весь отчёт") }
        TextButton(onClick = model::closeInlineAssignment) { Text("Свернуть") }
    }
}

@Composable
private fun AssignmentShiftChoice(model: EntryModel, target: AssignmentChoice) {
    val reports = model.assignments.targets(target.site, model.reports).associateBy { it.report.shift }
    AlertDialog(
        onDismissRequest = { model.assignments.choice = null },
        title = { Text("Выберите смену") },
        text = {
            Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                Text("${target.site.name} · начало ${shortDate(target.site.date)}")
                Shift.entries.forEach { shift ->
                    OutlinedButton(onClick = { model.openAssignment(target, shift) }, modifier = Modifier.fillMaxWidth()) {
                        Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                            Text(if (shift == Shift.DAY) "Дневная смена" else "Ночная смена")
                            Text(if (shift == Shift.DAY) "08:00–20:00" else "20:00–08:00 следующего дня",
                                style = MaterialTheme.typography.bodySmall)
                            reports[shift]?.let { LifeStatus(it.report.status) } ?: Text("Новый черновик")
                        }
                    }
                }
            }
        },
        confirmButton = { TextButton(onClick = { model.assignments.choice = null }) { Text("Отмена") } },
    )
}

private val assignmentSavedAt = DateTimeFormatter.ofPattern("d MMMM, HH:mm", Locale.forLanguageTag("ru"))
