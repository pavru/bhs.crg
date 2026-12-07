package ru.bimhouse.crg.field.entry

import android.Manifest
import android.content.pm.PackageManager
import android.os.Build
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.unit.dp
import kotlinx.serialization.json.JsonObject
import java.time.Instant
import java.time.LocalTime
import java.time.format.DateTimeFormatter

@Composable
internal fun FieldConnectionPage(model: EntryModel, profile: FieldSession, online: Boolean, connected: Boolean,
    update: FieldUpdateUi, compatibility: FieldCompatibilityStatus?, download: () -> Unit, retryUpdate: () -> Unit) {
    val pending = model.reports.filter { it.report.id in model.pendingIds }
    val photoCount = model.photoQueue.count(QueuedPhoto::awaitingUpload)
    val exchange = model.exchange
    val reason = if (exchange?.connectionReason == "server-identity") "server-identity"
        else if (!online && pending.isNotEmpty()) "offline" else exchange?.connectionReason
    var managerChange by rememberSaveable { mutableStateOf<String?>(null) }
    Column(Modifier.fillMaxSize().verticalScroll(rememberScrollState()).padding(20.dp),
        verticalArrangement = Arrangement.spacedBy(12.dp),
    ) {
        EntryHeading("Связь")
        if (connected) FieldUpdateCard(update, compatibility, online, details = true, download = download, retry = retryUpdate)
        Surface(color = MaterialTheme.colorScheme.surfaceContainer, shape = MaterialTheme.shapes.medium) {
            Column(Modifier.fillMaxWidth().padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween) {
                    Text("Отчёты · ${pending.size}", style = MaterialTheme.typography.titleMedium)
                    Text("Фото · $photoCount", style = MaterialTheme.typography.titleMedium)
                }
                exchange?.let {
                    val date = observedTime.format(Instant.parse(it.observedAt).atZone(profile.companyZone))
                    Text("Проверено $date · отчёты ${it.reportCount} · фото ${it.photoCount}",
                        color = MaterialTheme.colorScheme.onSurfaceVariant)
                }
            }
        }
        reason?.takeUnless { it == "no-common-protocol" }?.let { EntryError(fieldExchangeMessage(it, pending.size)) }
        if (connected) OutlinedButton(onClick = model::requestExchange, enabled = online && reason != "server-identity") {
            Text("Синхронизировать")
        }
        model.message?.let { EntryError(it) }
        for (local in pending) {
            val report = local.report
            val delivery = model.deliveries[report.id]
            val refusal = delivery?.refusal
            HorizontalDivider()
            Text(profile.siteName(report), style = MaterialTheme.typography.titleMedium)
            Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween) {
                Text(shiftTitle(report))
                LifeStatus(report.status)
            }
            if (refusal != null && refusal != reason) {
                val body = delivery.refusalJson?.let { fieldSyncJson.decodeFromString<JsonObject>(it) }
                EntryError(fieldExchangeMessage(refusal, pending.size, report, body))
            }
            when {
                refusal == "manager-report-conflict" -> {
                    OutlinedButton(onClick = { model.viewManagerReport(report.id) }) { Text("Открыть его") }
                    Button(onClick = { managerChange = report.id }) { Text("Отправить как правку") }
                }
                connected && report.constructionId != null && local.lines.any(WorkLine::needsCatalogMapping) ->
                    Button(onClick = { model.beginCatalogMapping(report.id) }) { Text("Сопоставить работу и материал") }
                else -> TextButton(onClick = { model.open(report.id) }) { Text("Открыть отчёт") }
            }
        }
        if (connected) ReminderAction(model)
    }
    managerChange?.let { id ->
        AlertDialog(
            onDismissRequest = { managerChange = null },
            title = { Text("Отправить как правку?") },
            text = { Text("Ваши работы будут добавлены в существующий отчёт за эту смену.") },
            confirmButton = {
                Button(onClick = { model.sendManagerEdit(id); managerChange = null }) { Text("Отправить как правку") }
            },
            dismissButton = { TextButton(onClick = { managerChange = null }) { Text("Отмена") } },
        )
    }
}

@Composable
internal fun ReminderAction(model: EntryModel) {
    val context = LocalContext.current
    val time = model.reminderTime
    val permission = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) {
        if (it) model.changeReminder(defaultReminderTime)
    }
    TextButton(onClick = {
        if (time != null) model.changeReminder(null)
        else if (Build.VERSION.SDK_INT >= 33 &&
            context.checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED
        ) {
            permission.launch(Manifest.permission.POST_NOTIFICATIONS)
        } else model.changeReminder(defaultReminderTime)
    }) {
        Text(if (time == null) "Напоминать в 19:00" else "Отключить напоминание · $time")
    }
}

@Composable
internal fun ManagerReport(report: LocalReport, profile: FieldSession, close: () -> Unit) {
    AlertDialog(
        onDismissRequest = close,
        title = { Text("Отчёт менеджера") },
        text = {
            Column(Modifier.verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                Text(profile.siteName(report.report), style = MaterialTheme.typography.titleMedium)
                Text(shiftTitle(report.report))
                report.report.hours?.let { Text("$it ч за смену") }
                for (line in report.lines) {
                    Text(listOfNotNull(profile.lineName(line), line.volume, profile.unit(line.unitId)).joinToString(" · "))
                }
            }
        },
        confirmButton = { TextButton(onClick = close) { Text("Закрыть") } },
    )
}

private val defaultReminderTime: LocalTime = LocalTime.of(19, 0)
private val observedTime: DateTimeFormatter = DateTimeFormatter.ofPattern("dd.MM HH:mm")
