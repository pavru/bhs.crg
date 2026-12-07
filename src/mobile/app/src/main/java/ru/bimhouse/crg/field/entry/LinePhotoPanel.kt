package ru.bimhouse.crg.field.entry

import android.Manifest
import android.content.pm.PackageManager
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.graphics.Matrix
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.Image
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.produceState
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.unit.dp
import androidx.core.content.FileProvider
import androidx.exifinterface.media.ExifInterface
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import kotlinx.serialization.json.JsonObject
import java.io.File

@Composable
internal fun LinePhotoPanel(reportId: String, line: WorkLine, model: EntryModel, owner: ReportOwner, editable: Boolean) {
    val context = LocalContext.current
    val limits = model.photoLimits
    var add by rememberSaveable { mutableStateOf(false) }
    var open by rememberSaveable { mutableStateOf<String?>(null) }
    var cameraPath by rememberSaveable { mutableStateOf<String?>(null) }
    var captureError by rememberSaveable { mutableStateOf<String?>(null) }
    fun uri(file: File) = FileProvider.getUriForFile(context, "${context.packageName}.photos", file)
    val camera = rememberLauncherForActivityResult(ActivityResultContracts.TakePicture()) { ok ->
        val file = cameraPath?.let(::File)
        cameraPath = null
        if (file != null && ok) model.addPhoto(reportId, line.id, uri(file), file) else file?.delete()
    }
    fun capture() {
        val folder = File(context.cacheDir, "camera").apply { mkdirs() }
        runCatching {
            val file = File.createTempFile("capture-", ".jpg", folder)
            cameraPath = file.absolutePath
            camera.launch(uri(file))
        }.onFailure {
            cameraPath?.let { File(it).delete() }
            cameraPath = null
            captureError = "Не удалось открыть камеру. Можно выбрать снимок."
        }
    }
    val permission = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { granted ->
        if (granted) capture() else captureError = "Камере нужен доступ. Можно выбрать снимок."
    }
    val picker = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocument()) { picked ->
        picked?.let { model.addPhoto(reportId, line.id, it) }
    }

    val copies = model.photoQueue.localCopies(reportId, line, model.deliveries)
    val refused = copies.filter { (id, local) -> local.state == "refused" && line.photos.none { it.id == id } }
    val visiblePhotos = line.photos + refused.keys.map { WorkPhotoDeclaration(it, null) }
    if (!editable && visiblePhotos.isEmpty()) return
    Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
        if (editable) OutlinedButton(onClick = { add = true },
            enabled = !model.saving && limits != null && line.photos.size < limits.count) {
            Text(if (limits == null) "Добавить фото" else "Добавить фото · ${line.photos.size} из ${limits.count}")
        }
        if (editable && limits == null) Text("Подключитесь к серверу, чтобы получить пределы фото.",
            style = MaterialTheme.typography.bodySmall)
        captureError?.let { EntryError(it) }
        for (photo in visiblePhotos) {
            val local = copies[photo.id]
            val delivered = photo.state == "stored" || local?.state == "stored"
            val status = when {
                delivered -> "Доставлено"
                local?.state == "refused" -> "Файл сохранён на устройстве"
                local?.state == "announced" -> "Ожидает отправки"
                reportId in model.pendingIds -> "Ожидает подтверждения текста"
                else -> "Ожидает отправки"
            }
            Text("${photo.originalName ?: "Снимок"} · $status", style = MaterialTheme.typography.bodyMedium)
            local?.message?.let { EntryError(it) }
            if (local != null) Row(horizontalArrangement = Arrangement.spacedBy(4.dp)) {
                TextButton(onClick = { open = local.id }) { Text("Открыть снимок") }
                if (editable && !delivered && local.id == photo.id && photo.id !in refused) TextButton(
                    onClick = { model.removePhoto(reportId, line.id, local.id) }, enabled = !model.saving,
                ) { Text("Удалить из строки") }
            }
        }
    }
    if (add) AlertDialog(onDismissRequest = { add = false }, title = { Text("Добавить фото") },
        text = { Text("Если в снимке есть координаты, они сохранятся в отчёте как данные о месте съёмки.") },
        confirmButton = { TextButton(onClick = {
            add = false
            captureError = null
            if (context.checkSelfPermission(Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED) capture()
            else permission.launch(Manifest.permission.CAMERA)
        }) { Text("Сделать снимок") } },
        dismissButton = { TextButton(onClick = { add = false; captureError = null; picker.launch(arrayOf("image/*")) }) {
            Text("Выбрать снимок")
        } },
    )
    open?.let { id -> PhotoPreview(LocalPhotoFiles(context, owner).photo(id)) { open = null } }
}

internal fun List<QueuedPhoto>.localCopies(reportId: String, line: WorkLine,
    deliveries: Map<String, FieldDeliveryState>): Map<String, QueuedPhoto> = buildMap {
    for (photo in this@localCopies) {
        val delivery = deliveries[photo.reportId]
        if (photo.state == "removed" || (photo.reportId != reportId && delivery?.remoteId != reportId)) continue
        val binding = delivery?.bindingJson?.let { fieldSyncJson.decodeFromString<JsonObject>(it) }
        val targetLine = binding?.target("lines", photo.lineId)
        val targetPhoto = binding?.target("photos", photo.id)
        val id = when {
            targetLine == line.id && targetPhoto != null -> targetPhoto
            photo.reportId == reportId && photo.lineId == line.id -> photo.id
            else -> continue
        }
        put(id, photo)
    }
}

@Composable
private fun PhotoPreview(file: File, dismiss: () -> Unit) {
    val result by produceState<Result<Bitmap>?>(null, file) {
        value = withContext(Dispatchers.IO) { runCatching { checkNotNull(readPreview(file)) } }
    }
    AlertDialog(onDismissRequest = dismiss, title = { Text("Снимок") }, text = {
        val bitmap = result?.getOrNull()
        when {
            bitmap != null -> Image(bitmap.asImageBitmap(), contentDescription = "Фото строки", Modifier.fillMaxWidth().heightIn(max = 480.dp))
            result == null -> Text("Открываем локальный снимок…")
            else -> Text("Не удалось открыть локальный снимок.")
        }
    }, confirmButton = { TextButton(onClick = dismiss) { Text("Закрыть") } })
}

private fun readPreview(file: File): Bitmap? = runCatching {
    val bitmap = BitmapFactory.decodeFile(file.absolutePath, BitmapFactory.Options().apply { inSampleSize = 2 })
        ?: return null
    val orientation = ExifInterface(file.absolutePath).getAttributeInt(ExifInterface.TAG_ORIENTATION, 1)
    val matrix = Matrix().apply {
        when (orientation) {
            2 -> setScale(-1f, 1f)
            3 -> setRotate(180f)
            4 -> setScale(1f, -1f)
            5 -> { setRotate(90f); postScale(-1f, 1f) }
            6 -> setRotate(90f)
            7 -> { setRotate(270f); postScale(-1f, 1f) }
            8 -> setRotate(270f)
        }
    }
    Bitmap.createBitmap(bitmap, 0, 0, bitmap.width, bitmap.height, matrix, true)
}.getOrNull()
