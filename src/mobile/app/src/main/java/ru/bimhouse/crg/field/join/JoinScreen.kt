package ru.bimhouse.crg.field.join

import android.graphics.BitmapFactory
import android.webkit.WebView
import androidx.activity.compose.BackHandler
import androidx.compose.foundation.Image
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.RadioButton
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.ImageBitmap
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.semantics.LiveRegionMode
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.liveRegion
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.unit.dp
import androidx.compose.ui.viewinterop.AndroidView
import ru.bimhouse.crg.field.entry.FieldCompatibilityStatus
import ru.bimhouse.crg.field.entry.FieldUpdateCard
import ru.bimhouse.crg.field.entry.FieldUpdateUi
import java.util.Base64

@Composable
internal fun JoinScreen(model: JoinModel, scan: () -> Unit, profileReadError: String? = null,
    update: FieldUpdateUi = FieldUpdateUi(), online: Boolean = true, installed: Int = 0,
    download: () -> Unit = {}, retryUpdate: () -> Unit = {}, compatibility: FieldCompatibilityStatus? = null) {
    val binding = model.binding
    val pending = model.pending
    BackHandler(enabled = (model.requested || model.manual || pending != null) && !model.busy && binding == null, onBack = model::goBack)
    Scaffold { insets ->
        Box(Modifier.fillMaxSize().padding(insets).imePadding(), contentAlignment = Alignment.TopCenter) {
            Column(
                modifier = Modifier.widthIn(max = 480.dp).fillMaxWidth()
                    .verticalScroll(rememberScrollState()).padding(20.dp),
                verticalArrangement = Arrangement.spacedBy(14.dp),
            ) {
                when {
                    binding != null -> {
                        if (binding.transport == Transport.HTTP) HttpWarning()
                        FieldProfile(model, binding)
                        if (binding.reportOwner != null) {
                            FieldUpdateCard(update, compatibility, online, details = true, download = download,
                                retry = retryUpdate, exchangeReady = false)
                        }
                    }
                    pending != null -> ConfirmCompany(pending.server, model, update, online, installed, download, retryUpdate)
                    model.manual -> ManualJoin(model)
                    else -> {
                        JoinHeading("Подключение к компании")
                        Text("Возьмите QR или данные из приглашения менеджера.")
                        Button(onClick = scan, enabled = !model.busy, modifier = Modifier.fillMaxWidth()) {
                            Text("Сканировать QR")
                        }
                        OutlinedButton(onClick = { model.openManual() }, enabled = !model.busy, modifier = Modifier.fillMaxWidth()) {
                            Text("Ввести вручную")
                        }
                    }
                }
                if (model.busy) LinearProgressIndicator(Modifier.fillMaxWidth())
                (model.message ?: profileReadError)?.let {
                    Text(it, Modifier.semantics { liveRegion = LiveRegionMode.Polite },
                        color = MaterialTheme.colorScheme.error)
                }
            }
        }
    }
}

@Composable
private fun ManualJoin(model: JoinModel) {
    JoinHeading("Данные приглашения")
    OutlinedTextField(
        model.address, { model.address = it }, Modifier.fillMaxWidth(),
        enabled = !model.busy, singleLine = true, label = { Text("Адрес сервера") },
    )
    OutlinedTextField(
        model.code, { model.code = it }, Modifier.fillMaxWidth(),
        enabled = !model.busy, singleLine = true, label = { Text("Одноразовый код") },
    )
    Text("Режим связи", style = MaterialTheme.typography.titleMedium)
    Transport.entries.forEach { transport ->
        val selected = model.transport == transport
        Row(
            Modifier.fillMaxWidth().selectable(selected, model.busy.not(), Role.RadioButton) {
                model.transport = transport
            }.padding(vertical = 12.dp),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(12.dp),
        ) {
            RadioButton(selected = selected, onClick = null, enabled = !model.busy)
            Text(when (transport) {
                Transport.SYSTEM -> "HTTPS · Доверие Android"
                Transport.PINNED -> "HTTPS · Внутренний сертификат"
                Transport.HTTP -> "HTTP · Без шифрования"
            })
        }
    }
    if (model.transport == Transport.PINNED) OutlinedTextField(
        model.fingerprint, { model.fingerprint = it }, Modifier.fillMaxWidth(),
        enabled = !model.busy, singleLine = true, label = { Text("Отпечаток ключа") },
        supportingText = { Text("Укажите отпечаток из приглашения в формате sha256/base64.") },
    )
    if (model.transport == Transport.HTTP) HttpWarning()
    Button(onClick = model::checkManual, enabled = !model.busy, modifier = Modifier.fillMaxWidth()) {
        Text("Проверить сервер")
    }
    TextButton(onClick = model::goBack, enabled = !model.busy) { Text("Назад") }
}

@Composable
private fun ConfirmCompany(server: InspectedServer, model: JoinModel, update: FieldUpdateUi,
    online: Boolean, installed: Int, download: () -> Unit, retryUpdate: () -> Unit) {
    JoinHeading("Подключиться к компании?")
    Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(12.dp)) {
        server.logo?.let { CompanyLogo(it) }
        Column {
            Text(server.info.organizationName, style = MaterialTheme.typography.titleLarge)
            Text(server.origin.address, color = MaterialTheme.colorScheme.onSurfaceVariant)
        }
    }
    if (server.transport == Transport.HTTP) HttpWarning()
    val state = (update.check?.info ?: server.info).compatibility(installed)
    FieldUpdateCard(update, FieldCompatibilityStatus(state),
        online, download = download, retry = retryUpdate, exchangeReady = false)
    Button(onClick = model::confirm, enabled = !model.busy && state != ExchangeCompatibility.NO_COMMON_PROTOCOL,
        modifier = Modifier.fillMaxWidth()) {
        Text("Подключиться")
    }
    TextButton(onClick = model::goBack, enabled = !model.busy) { Text("Отказаться") }
}

@Composable
internal fun FieldProfile(model: JoinModel, binding: FieldBinding) {
    var disconnect by remember { mutableStateOf(false) }
    JoinHeading("Профиль")
    Text(binding.organizationName, style = MaterialTheme.typography.titleLarge)
    Text(binding.address, color = MaterialTheme.colorScheme.onSurfaceVariant)
    if (binding.reportOwner == null) {
        Text("Для доступа к отчётам подключитесь по новому приглашению от обновлённого сервера.")
    } else if (binding.companyZoneId == null) {
        Text("Подключение сохранено. Для завершения нужен часовой пояс компании.")
        Button(onClick = model::finishSetup, enabled = !model.busy) { Text("Повторить проверку") }
    }
    OutlinedButton(onClick = { disconnect = true }, enabled = !model.busy) { Text("Отключиться") }
    if (disconnect) AlertDialog(
        onDismissRequest = { disconnect = false },
        title = { Text("Отключиться от компании?") },
        text = { Text("Отчёты и очередь этой компании останутся на телефоне.") },
        confirmButton = {
            Button(onClick = { disconnect = false; model.disconnect() }) { Text("Отключиться") }
        },
        dismissButton = { TextButton(onClick = { disconnect = false }) { Text("Остаться") } },
    )
}

@Composable
private fun JoinHeading(text: String) {
    Text(text, Modifier.semantics { heading() }, style = MaterialTheme.typography.headlineSmall)
}

@Composable
internal fun HttpWarning() {
    Surface(color = MaterialTheme.colorScheme.errorContainer, contentColor = MaterialTheme.colorScheme.onErrorContainer,
        shape = MaterialTheme.shapes.medium) {
        Text("HTTP · Данные передаются без шифрования", Modifier.fillMaxWidth().padding(12.dp))
    }
}

@Composable
private fun CompanyLogo(logo: FieldLogo) {
    if (!logo.svg) {
        val bitmap = remember(logo) { decodeLogo(logo.bytes) }
        bitmap?.let { Image(it, null, Modifier.size(48.dp)) }
        return
    }
    val image = remember(logo) { Base64.getEncoder().encodeToString(logo.bytes) }
    // SVG загружается как изображение из памяти. WebView не получает сеть, файлы и доступность.
    AndroidView(
        modifier = Modifier.size(48.dp),
        factory = { context ->
            WebView(context).apply {
                settings.blockNetworkLoads = true
                settings.allowFileAccess = false
                settings.allowContentAccess = false
                setBackgroundColor(android.graphics.Color.TRANSPARENT)
                importantForAccessibility = WebView.IMPORTANT_FOR_ACCESSIBILITY_NO
            }
        },
        update = { view ->
            view.loadDataWithBaseURL(
                null,
                """<meta name="viewport" content="width=device-width,initial-scale=1"><body style="margin:0"><img alt="" style="width:100%;height:100vh;object-fit:contain" src="data:image/svg+xml;base64,$image"></body>""",
                "text/html", "UTF-8", null,
            )
        },
        onRelease = WebView::destroy,
    )
}

private fun decodeLogo(bytes: ByteArray): ImageBitmap? {
    val options = BitmapFactory.Options().apply { inJustDecodeBounds = true }
    BitmapFactory.decodeByteArray(bytes, 0, bytes.size, options)
    if (options.outWidth <= 0 || options.outHeight <= 0 || options.outWidth > 4096 || options.outHeight > 4096) return null
    options.inJustDecodeBounds = false
    options.inSampleSize = maxOf(1, Integer.highestOneBit(maxOf(options.outWidth, options.outHeight) / 128))
    return BitmapFactory.decodeByteArray(bytes, 0, bytes.size, options)?.asImageBitmap()
}
