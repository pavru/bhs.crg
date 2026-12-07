package ru.bimhouse.crg.field.entry

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.compose.runtime.remember
import androidx.compose.ui.Modifier
import androidx.compose.ui.semantics.LiveRegionMode
import androidx.compose.ui.semantics.liveRegion
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.unit.dp
import ru.bimhouse.crg.field.join.ExchangeCompatibility
import ru.bimhouse.crg.field.join.compatibility
import java.time.Instant
import java.time.ZoneId
import java.time.format.DateTimeFormatter

@Composable
internal fun FieldUpdateCard(
    ui: FieldUpdateUi,
    previous: FieldCompatibilityStatus? = null,
    online: Boolean = true,
    details: Boolean = false,
    download: () -> Unit,
    retry: () -> Unit,
    exchangeReady: Boolean = true,
) {
    val fresh = ui.check?.info?.compatibility(ui.installed)
    val confirmedPause = previous?.takeIf { it.confirmedAt != null && it.state != ExchangeCompatibility.COMPATIBLE }?.state
    val compatibility = if (online) confirmedPause ?: fresh ?: previous?.state else previous?.state
    val recovering = previous?.awaitingProof == true
    val candidate = ui.check?.apk?.takeIf {
        online && (confirmedPause == null || fresh == confirmedPause && it.versionCode == previous?.androidReleaseVersionCode)
    }
    val paused = recovering || compatibility == ExchangeCompatibility.BELOW_MINIMUM ||
        compatibility == ExchangeCompatibility.NO_COMMON_PROTOCOL
    if (!details && !paused && candidate == null && !ui.actionFailed) return

    val (heading, text) = when {
        compatibility == ExchangeCompatibility.NO_COMMON_PROTOCOL ->
            "Сервер не поддерживает полевой протокол" to "Обмен приостановлен. Можно работать с локальными отчётами."
        compatibility == ExchangeCompatibility.BELOW_MINIMUM ->
            "Для отправки нужно обновление" to "Отправка отчётов и фото на паузе. Черновики и очередь остаются на устройстве."
        recovering -> "Отправка ждёт подтверждения" to
            "Отчёты и фото остаются на устройстве. После проверки совместимости доставка продолжится."
        candidate != null -> "Доступно обновление" to
            if (exchangeReady) "Можно установить версию ${candidate.versionName}. Обмен продолжается."
            else "Можно установить версию ${candidate.versionName}."
        ui.actionFailed -> "Обновление не завершено" to "Работу можно продолжить в установленном приложении."
        online && fresh == ExchangeCompatibility.COMPATIBLE &&
            ui.check?.info?.androidReleaseVersionCode?.let { it < ui.installed } == true ->
            "Совместимость подтверждена" to "Приложение новее выпуска на сервере. Обмен продолжается."
        compatibility == ExchangeCompatibility.COMPATIBLE && online && fresh != null ->
            "Совместимость подтверждена" to "Версия приложения поддерживает обмен с сервером."
        !online -> "Нет связи с сервером" to "Сведения о совместимости обновятся при восстановлении связи."
        else -> "Совместимость не подтверждена" to "Проверьте связь с сервером и повторите."
    }

    var confirm by remember(candidate) { mutableStateOf(false) }
    Surface(
        color = if (paused) MaterialTheme.colorScheme.secondaryContainer else MaterialTheme.colorScheme.surfaceContainer,
        contentColor = if (paused) MaterialTheme.colorScheme.onSecondaryContainer else MaterialTheme.colorScheme.onSurface,
        shape = MaterialTheme.shapes.medium,
    ) {
        Column(Modifier.fillMaxWidth().padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
            Text(heading, Modifier.semantics { liveRegion = LiveRegionMode.Polite }, style = MaterialTheme.typography.titleMedium)
            Text(text)
            if (previous?.confirmedAt != null && paused && (fresh == null || !online)) {
                val checked = checkedAt.format(Instant.ofEpochMilli(previous.confirmedAt).atZone(ZoneId.systemDefault()))
                Text("Последняя проверка: $checked")
            }
            if (paused && candidate == null && online) {
                Text("Подходящий APK недоступен. Проверьте снова или обратитесь к администратору сервера.")
            }
            if (details || ui.actionFailed) ui.message?.let { EntryError(it) }
            if (ui.busy) LinearProgressIndicator(Modifier.fillMaxWidth())
            if (candidate != null) {
                Button(onClick = { confirm = true }, enabled = !ui.busy) { Text("Скачать обновление") }
            } else if (online && (paused || fresh == null || ui.actionFailed)) {
                TextButton(onClick = retry, enabled = !ui.busy) { Text("Проверить снова") }
            }
        }
    }
    if (confirm && candidate != null) {
        AlertDialog(onDismissRequest = { confirm = false },
            title = { Text("Скачать BHS.CRG ${candidate.versionName}?") },
            text = { Text("Загрузим APK с сервера компании. Для установки Android запросит подтверждение.") },
            confirmButton = { Button(onClick = { confirm = false; download() }) { Text("Скачать") } },
            dismissButton = { TextButton(onClick = { confirm = false }) { Text("Отмена") } },
        )
    }
}

private val checkedAt = DateTimeFormatter.ofPattern("dd.MM.yyyy HH:mm")
