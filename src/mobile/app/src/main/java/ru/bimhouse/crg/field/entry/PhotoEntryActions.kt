package ru.bimhouse.crg.field.entry

import android.app.Application
import android.net.Uri
import android.provider.OpenableColumns
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import java.util.UUID

internal fun EntryModel.addPhoto(reportId: String, lineId: String, uri: Uri, capture: java.io.File? = null) {
    val owner = session?.owner ?: return
    val limits = photoLimits ?: return
    runWrite(scheduleExchange = true) {
        val source = requireNotNull(report(UUID.fromString(reportId)))
        val line = source.lines.first { it.id == lineId }
        check(line.photos.size < limits.count) { limits.countText }
        val photo = QueuedPhoto(UUID.randomUUID().toString(), reportId, lineId)
        val app = getApplication<Application>()
        val storage = LocalPhotoFiles(app, owner)
        val name = try {
            withContext(Dispatchers.IO) {
                storage.import(photo.id, uri, limits.maxBytes)
                if (capture != null) "Снимок.jpg" else app.contentResolver.query(uri,
                    arrayOf(OpenableColumns.DISPLAY_NAME), null, null, null)?.use { cursor ->
                    if (cursor.moveToFirst()) cursor.getString(0) else null
                }?.filterNot(Char::isISOControl)?.take(255) ?: "Снимок.jpg"
            }
        } catch (failure: java.io.IOException) {
            error(failure.message ?: "Не удалось сохранить снимок.")
        } finally {
            capture?.delete()
        }
        rewrite(reportId, addedPhoto = photo) { old ->
            old.copy(lines = old.lines.map { if (it.id != lineId) it else
                it.copy(photos = it.photos + WorkPhotoDeclaration(photo.id, name)) })
        }
    }
}

internal fun EntryModel.removePhoto(reportId: String, lineId: String, id: String) {
    val owner = session?.owner ?: return
    runWrite(scheduleExchange = true) {
        rewrite(reportId, removedPhoto = id) { old -> old.copy(lines = old.lines.map { line ->
            if (line.id != lineId) line else line.copy(photos = line.photos.filterNot { it.id == id })
        }) }
        withContext(Dispatchers.IO) { LocalPhotoFiles(getApplication(), owner).photo(id).delete() }
    }
}
