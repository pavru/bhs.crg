package ru.bimhouse.crg.field.entry

import android.content.Context
import androidx.room.withTransaction
import androidx.work.CoroutineWorker
import androidx.work.WorkerParameters
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import ru.bimhouse.crg.field.join.FieldConnection
import ru.bimhouse.crg.field.join.FieldHttpFailure
import ru.bimhouse.crg.field.join.FieldIncompatible
import java.io.File
import java.io.IOException

internal class FieldPhotoOutbox(private val db: OfflineDatabase, private val files: LocalPhotoFiles) {
    suspend fun deliver(upload: suspend (String, File) -> ByteArray) {
        val queue = db.photoDao()
        for (photo in queue.all().filter(QueuedPhoto::awaitingUpload)) {
            val address = address(photo.id) ?: continue
            val file = files.photo(photo.id)
            if (!file.isFile) {
                queue.finish(photo.id, "refused", "Локальный файл снимка недоступен.")
                continue
            }
            try {
                val reply = fieldSyncJson.decodeFromString<JsonObject>(upload(address, file).decodeToString())
                if (reply.fieldText("state") != "stored") throw IOException("Сервер не подтвердил файл снимка.")
                queue.finish(photo.id, "stored")
            } catch (error: FieldHttpFailure) {
                if (error.status in setOf(401, 403, 408, 429) || error.status >= 500 ||
                    error.reason == "client-outdated") throw error
                val response = runCatching { fieldSyncJson.decodeFromString<JsonObject>(error.response.decodeToString()) }.getOrNull()
                val message = response?.fieldText("error") ?: when (error.status) {
                    410 -> PHOTO_REMOVED
                    413 -> "Снимок превышает предел размера компании."
                    else -> "Сервер не принял снимок. Файл сохранён на устройстве."
                }
                queue.finish(photo.id, "refused", message)
            }
        }
    }

    private suspend fun address(photoId: String): String? = db.withTransaction {
        val queue = db.photoDao()
        val photo = queue.awaiting(photoId) ?: return@withTransaction null
        val delivery = db.deliveryDao().state(photo.reportId) ?: return@withTransaction null
        if (delivery.version == null) return@withTransaction null
        val cached = db.syncDao().fieldReport(delivery.remoteId)
        val body = cached?.body?.let { fieldSyncJson.decodeFromString<JsonObject>(it) }
        val binding = delivery.bindingJson?.let { fieldSyncJson.decodeFromString<JsonObject>(it) }
            ?: (body?.get("binding") as? JsonObject)
        val line = binding?.target("lines", photo.lineId) ?: photo.lineId
        val id = binding?.target("photos", photo.id) ?: photo.id
        if (binding?.target("lines", photo.lineId) != null && binding.target("photos", photo.id) != null) {
            // Исходный адрес сервер разрешает по карте, в том числе в режиме досылки без чтения.
            return@withTransaction "$FIELD_REPORTS/${photo.reportId}/lines/${photo.lineId}/photos/${photo.id}"
        }
        if (cached == null || (body != null && body["lines"] == null)) return@withTransaction null
        if (body.declaresPhoto(line, id)) {
            queue.announce(photo.id)
            return@withTransaction "$FIELD_REPORTS/${delivery.remoteId}/lines/$line/photos/$id"
        }
        // Старые записи очереди ещё не помечены подтверждёнными. Ожидающее объявление отличаем по снимку правки.
        val awaitingDeclaration = photo.state == "pending" && db.dao().pending().any { action ->
            action.reportId == photo.reportId && action.snapshot().lines.any { work ->
                work.id == photo.lineId && work.photos.any { it.id == photo.id }
            }
        }
        if (body == null || !awaitingDeclaration) queue.finish(photo.id, "refused", PHOTO_REMOVED)
        null
    }
}

private const val PHOTO_REMOVED = "Объявление снимка снято в отчёте."

internal fun JsonObject?.declaresPhoto(lineId: String, photoId: String): Boolean {
    val line = this?.get("lines")?.jsonArray.orEmpty().firstOrNull { it.jsonObject.fieldText("id") == lineId }?.jsonObject
    return line?.get("photos")?.jsonArray.orEmpty().any { it.jsonObject.fieldText("id") == photoId }
}

internal fun JsonObject.target(kind: String, sourceId: String): String? = get(kind)?.jsonArray.orEmpty()
    .firstOrNull { it.jsonObject.fieldText("sourceId") == sourceId }?.jsonObject?.fieldText("targetId")

class FieldPhotoWorker(context: Context, params: WorkerParameters) : CoroutineWorker(context, params) {
    override suspend fun doWork(): Result = withContext(Dispatchers.IO) {
        val connection = FieldConnection(applicationContext)
        val binding = connection.load() ?: return@withContext Result.success()
        val owner = binding.reportOwner ?: return@withContext Result.success()
        if (owner.databaseName() != inputData.getString(OWNER_KEY)) return@withContext Result.success()
        val version = applicationContext.installedFieldVersion()
        val server = FieldExchangeServer(connection, binding, version)
        val db = OfflineDatabase.open(applicationContext, owner)
        try {
            try {
                server.verifyInstance()
                FieldPhotoOutbox(db, LocalPhotoFiles(applicationContext, owner)).deliver(server::upload)
                Result.success()
            } catch (error: FieldHttpFailure) {
                if (error.status == 429 || error.status >= 500 || error.reason == "client-outdated") Result.retry()
                else Result.success()
            } catch (_: FieldIncompatible) {
                if (server.needsRecoveryRetry) Result.retry() else Result.success()
            } catch (_: IOException) {
                if (runAttemptCount < 5) Result.retry() else Result.success()
            } catch (_: IllegalArgumentException) {
                Result.success()
            }
        } finally {
            db.close()
        }
    }
}
