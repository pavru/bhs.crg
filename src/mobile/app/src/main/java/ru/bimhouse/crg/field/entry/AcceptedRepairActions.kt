package ru.bimhouse.crg.field.entry

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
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
        if (reason == "version-conflict" && !closed) TextButton(onClick = model::readRepairConflict) {
            Text("Перечитать и сравнить")
        }
    }
    model.acceptedRepair.review?.let { review ->
        AlertDialog(onDismissRequest = { model.acceptedRepair.review = null },
            title = { Text("Сверка исправления") },
            text = { Column(Modifier.heightIn(max = 300.dp).verticalScroll(rememberScrollState()),
                verticalArrangement = Arrangement.spacedBy(8.dp)) {
                if (review.remoteAccepted) Text("Офис уже принял отчёт. Изменение состава вернёт его в приёмку.")
                if (review.contested.isNotEmpty()) Text("Одни и те же строки изменены на телефоне и в офисе. Проверьте, какой состав уйдёт.")
                val groups = listOf("Офисный состав" to review.remote, "Уйдёт в новом исправлении" to review.merged)
                groups.forEach { (title, rows) ->
                    Text(title)
                    if (rows.isEmpty()) Text("Нет строк")
                    rows.forEach { row -> Text("${profile.lineName(row)} · ${row.volume.orEmpty()}") }
                }
            } },
            dismissButton = { TextButton(onClick = { model.acceptedRepair.review = null }) { Text("Отмена") } },
            confirmButton = { Button(onClick = model::applyRepairConflict, enabled = !model.saving) { Text("Сохранить этот состав") } },
        )
    }
}
