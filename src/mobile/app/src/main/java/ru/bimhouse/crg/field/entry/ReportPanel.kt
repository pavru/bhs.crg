package ru.bimhouse.crg.field.entry

import android.util.Log
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Card
import androidx.compose.material3.Button
import androidx.compose.material3.DatePicker
import androidx.compose.material3.DatePickerDialog
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.FilledTonalButton
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.rememberDatePickerState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.semantics.LiveRegionMode
import androidx.compose.ui.semantics.liveRegion
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import ru.bimhouse.crg.field.parseFieldInstant
import java.time.Instant
import java.time.LocalDate
import java.time.ZoneId
import java.time.ZoneOffset
import java.time.format.DateTimeParseException

@Composable
internal fun ReportPanel(local: LocalReport, model: EntryModel, profile: FieldSession, split: Boolean) {
    val report = local.report
    val date = LocalDate.parse(report.date)
    val site = profile.siteForReport(report)
    val restricted = site == null && (report.hasExtraAssignmentScope || local.lines.any { it.extraAssignment })
    val closureKnown = report.id in model.acceptedRepair.closedIds || model.deliveries[report.id]?.refusal == "period-closed"
    val editable = report.status.keyEditable && !closureKnown
    val repair = model.acceptedRepair.draft?.takeIf { it.report.id == report.id }
    val linesEditable = !closureKnown && (report.status != ReportStatus.ACCEPTED || repair != null)
    val visibleLines = repair?.lines ?: local.lines
    val sections = local.lines.mapNotNull { line -> site?.sections?.find { it.id == line.sectionId }?.name }.distinct()
    val editor = model.editor
    val inlineEditor = editor?.takeIf { it.existing && !it.assignmentDraft }
    var removingId by rememberSaveable(report.id) { mutableStateOf<String?>(null) }
    var keyOptions by rememberSaveable(report.id) { mutableStateOf(false) }
    var selectingDate by rememberSaveable(report.id) { mutableStateOf(false) }
    Column(
        Modifier.fillMaxSize().verticalScroll(rememberScrollState()).padding(16.dp),
        verticalArrangement = Arrangement.spacedBy(12.dp),
    ) {
        if (!split && editor == null) TextButton(onClick = model::showList) {
            Icon(Icons.AutoMirrored.Filled.ArrowBack, null)
            Text(if (model.assignments.fromAssignment) "Мои задания" else "Мои отчёты", Modifier.padding(start = 8.dp))
        }
        Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            if (editable && editor == null && !restricted) TextButton(onClick = { keyOptions = !keyOptions }, modifier = Modifier.weight(1f)) {
                Text(shiftTitle(report))
            } else Text(shiftTitle(report), Modifier.weight(1f))
            DeliveryIcon(report.id in model.pendingIds)
            LifeStatus(report.status)
        }
        EntryHeading(site?.name ?: model.assignments.siteName(report.constructionId) ?: profile.siteName(report))
        if (restricted) Text("Разовый доступ · работы из ваших заданий", color = MaterialTheme.colorScheme.onSurfaceVariant)
        if (sections.isNotEmpty()) Text(sections.joinToString(), color = MaterialTheme.colorScheme.onSurfaceVariant)
        if (report.constructionId == null) Text("Объекта нет в списке", color = MaterialTheme.colorScheme.onSurfaceVariant)
        if (editable && keyOptions && editor == null) {
            if (local.lines.any { it.assignmentIdentity() != null }) Text(
                "При смене даты связь с заданием прежней даты снимется, а выполненная работа останется в отчёте.",
                color = MaterialTheme.colorScheme.onSurfaceVariant,
            )
            OutlinedButton(onClick = { selectingDate = true }, enabled = !model.saving) { Text("Дата начала смены") }
            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                Shift.entries.forEach { shift ->
                    val label = if (shift == Shift.DAY) "День" else "Ночь"
                    if (shift == report.shift) FilledTonalButton(onClick = {}, enabled = false) { Text(label) }
                    else OutlinedButton(onClick = { model.changeKey(date, shift) }, enabled = !model.saving) { Text(label) }
                }
            }
        }
        HorizontalDivider()
        ReturnComment(report)
        AcceptedReportActions(local, model, profile, closureKnown, repair, editor == null)
        if (editor != null && inlineEditor == null) {
            LineWizard(local, profile, model, editor)
        } else {
            Text("Работы", style = MaterialTheme.typography.titleMedium)
            val unfinished = model.assignments.drafts[report.id].orEmpty()
            if (visibleLines.isEmpty() && unfinished.isEmpty()) Text("Добавьте первую работу смены.")
            unfinished.forEach { line ->
                Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                    Text(profile.lineName(line), style = MaterialTheme.typography.titleSmall)
                    Text("Объём не введён", color = MaterialTheme.colorScheme.onSurfaceVariant)
                    if (editable) Row {
                        TextButton(onClick = { model.beginLine(line, assignmentDraft = true) }) { Text("Открыть строку") }
                        TextButton(onClick = { model.discardAssignment(line) }) { Text("Убрать") }
                    }
                }
            }
            visibleLines.forEach { line ->
                androidx.compose.runtime.key(line.id) {
                    Card {
                        Column(Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                            SavedLine(line, site, profile, linesEditable && editor == null, onEdit = { model.beginLine(line) }) {
                                LinePhotoPanel(report.id, line, model, profile.owner, editable && editor == null)
                            }
                            if (inlineEditor?.line?.id == line.id) LineWizard(local, profile, model, inlineEditor)
                            else if (linesEditable && editor == null) TextButton(
                                onClick = { removingId = line.id }, enabled = !model.saving,
                                modifier = Modifier.testTag("remove-line-${line.id}"),
                            ) { Text("Удалить строку") }
                        }
                    }
                }
            }
            if (!restricted && repair != null && linesEditable && editor == null) {
                OutlinedButton(onClick = { model.beginLine() }) { Text("Добавить работу") }
            }
            if (editable && editor == null) {
                if (restricted) OutlinedButton(onClick = { model.navigate(EntryPage.ASSIGNMENTS) }) {
                    Text("К выданным заданиям")
                } else OutlinedButton(onClick = { model.beginLine() }) { Text("Выбрать работу") }
                OutlinedTextField(
                    value = model.hoursText, onValueChange = model::changeHours, enabled = !model.saving,
                    label = { Text("Часы смены") },
                    singleLine = true, keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Decimal),
                    modifier = Modifier.fillMaxWidth().testTag("report-hours"),
                )
            } else {
                report.hours?.let { Text("$it ч за смену") }
                if (report.status == ReportStatus.SUBMITTED && report.id in model.pendingIds) {
                    Text("Отчёт ожидает доставки.", color = MaterialTheme.colorScheme.onSurfaceVariant)
                }
            }
            model.message?.let { EntryError(it) }
            model.deliveries[report.id]?.refusal?.takeIf { it.startsWith("assignment-") }?.let {
                EntryError(fieldExchangeMessage(it, model.pendingIds.size, report))
            }
            if (editable && editor == null) Button(onClick = model::submit, enabled = !model.saving, modifier = Modifier.fillMaxWidth().testTag("submit-report")) {
                Text(if (report.status == ReportStatus.RETURNED) "Подать снова" else "Подать отчёт")
            }
        }
    }
    visibleLines.find { it.id == removingId }?.let { row ->
        AlertDialog(onDismissRequest = { removingId = null },
            title = { Text("Удалить строку?") },
            text = { Text(buildString {
                append(profile.lineName(row))
                if (row.assignmentIdentity() != null) append(". Задание потеряет факт этой строки")
                if (row.photos.isNotEmpty()) append(". Снимки строки будут удалены из очереди")
                if (repair != null) append(" после сохранения отчёта")
            }) },
            dismissButton = { TextButton(onClick = { removingId = null }) { Text("Отмена") } },
            confirmButton = { Button(onClick = { removingId = null; model.removeLine(row.id) }) { Text("Удалить") } },
        )
    }
    if (selectingDate) DateChoice(date, onClose = { selectingDate = false }) {
        model.changeKey(it, report.shift)
        selectingDate = false
    }
}

@Composable
private fun ReturnComment(report: ReportRecord) {
    val note = report.returnNote ?: return
    val active = report.status == ReportStatus.RETURNED
    val title = if (active) "Комментарий к возврату" else remember(report.returnedAt, report.windowZoneId) {
        returnHistoryTitle(report.returnedAt, report.windowZoneId)
    }
    var expanded by rememberSaveable(report.id, active) { mutableStateOf(false) }
    Surface(
        shape = MaterialTheme.shapes.medium,
        color = if (active) MaterialTheme.colorScheme.errorContainer else MaterialTheme.colorScheme.surfaceContainerLow,
        modifier = Modifier.fillMaxWidth(),
    ) {
        Column(Modifier.padding(horizontal = 12.dp, vertical = 8.dp)) {
            Text(title, style = MaterialTheme.typography.labelLarge)
            Row(verticalAlignment = Alignment.CenterVertically) {
                Text(note, Modifier.weight(1f), maxLines = if (expanded) Int.MAX_VALUE else 1, overflow = TextOverflow.Ellipsis)
                TextButton(onClick = { expanded = !expanded }, modifier = Modifier.testTag("return-comment-toggle")) {
                    Text(if (expanded) "Свернуть" else "Ещё")
                }
            }
        }
    }
}

private fun returnHistoryTitle(returnedAt: String?, windowZoneId: String): String {
    val title = "Был возврат"
    if (returnedAt == null) return title
    val instant = try {
        parseFieldInstant(returnedAt)
    } catch (_: DateTimeParseException) {
        Log.w("ReportPanel", "Could not read the saved return timestamp")
        return title
    }
    val date = instant.atZone(ZoneId.of(windowZoneId)).toLocalDate()
    return "$title ${shortDate(date.toString())}"
}

@Composable
private fun SavedLine(line: WorkLine, site: EntrySite?, profile: FieldSession, editable: Boolean,
    onEdit: () -> Unit, photos: @Composable () -> Unit) {
    val kind = profile.work(line.workTypeId)
    val variant = kind?.variants?.find { it.id == line.variantId }?.name
    val section = site?.sections?.find { it.id == line.sectionId }?.name
        ?: WHOLE_SITE_LABEL.takeIf { line.sectionId == null && site != null }
    Column(Modifier.fillMaxWidth(), verticalArrangement = Arrangement.spacedBy(4.dp)) {
        Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            Text(profile.lineName(line), Modifier.weight(1f), style = MaterialTheme.typography.titleSmall)
            Text(listOfNotNull(line.volume, profile.unit(line.unitId)).joinToString(" "))
        }
        val details = listOfNotNull(section, variant, line.location).filter(String::isNotBlank)
        if (details.isNotEmpty()) Text(details.joinToString(" · "), color = MaterialTheme.colorScheme.onSurfaceVariant)
        if (kind?.hasWebFields == true) Text("Есть поля для веба", color = MaterialTheme.colorScheme.onSurfaceVariant)
        if (line.workTypeId != null) line.customName?.let {
            Text("Введено: «$it»", color = MaterialTheme.colorScheme.onSurfaceVariant)
        }
        for (material in line.materials) material.originalNote?.let {
            Text("Материал введён как «$it»", color = MaterialTheme.colorScheme.onSurfaceVariant)
        }
        if (editable) TextButton(onClick = onEdit, modifier = Modifier.testTag("edit-line-${line.id}")) {
            Text("Изменить · ${profile.lineName(line)}")
        }
        photos()
    }
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
internal fun DateChoice(date: LocalDate, onClose: () -> Unit, onSelect: (LocalDate) -> Unit) {
    val datePicker = rememberDatePickerState(initialSelectedDateMillis = date.atStartOfDay().toInstant(ZoneOffset.UTC).toEpochMilli())
    DatePickerDialog(
        onDismissRequest = onClose,
        confirmButton = {
            TextButton(onClick = {
                datePicker.selectedDateMillis?.let { onSelect(Instant.ofEpochMilli(it).atOffset(ZoneOffset.UTC).toLocalDate()) }
            }, enabled = datePicker.selectedDateMillis != null) { Text("Готово") }
        },
        dismissButton = { TextButton(onClick = onClose) { Text("Отмена") } },
    ) { DatePicker(datePicker, showModeToggle = false) }
}

@Composable
internal fun EntryError(message: String) {
    Text(message, Modifier.semantics { liveRegion = LiveRegionMode.Polite }, color = MaterialTheme.colorScheme.error)
}
