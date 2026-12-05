package ru.bimhouse.crg.field.entry

import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject

/** Вызывается внутри той же транзакции, что курсор или подтверждение отправки. */
internal class ReportFeedCache(private val dao: FieldSyncDao) {
    suspend fun save(incoming: JsonObject): JsonObject? {
        val id = incoming.requiredFieldId()
        val cached = dao.fieldReport(id)
        if (cached?.deletedSeq?.let { it >= incoming.serverSeq } == true) return null
        val previous = cached?.body?.let { fieldSyncJson.decodeFromString<JsonObject>(it) }
        if (previous != null && previous.serverSeq > incoming.serverSeq) return previous
        val report = incoming.withKnownDetails(previous)
        if (report != previous) dao.saveFieldReports(listOf(CachedFieldReport(id, report.toString())))
        return report
    }

    suspend fun delete(deletion: FieldReportDeletion) {
        val cached = dao.fieldReport(deletion.id)
        val seq = deletion.seq
        if (seq != null && cached != null) {
            val known = cached.deletedSeq ?: cached.body?.let { fieldSyncJson.decodeFromString<JsonObject>(it).serverSeq }
            if (known != null && known > seq) return
        }
        dao.saveFieldReports(listOf(CachedFieldReport(deletion.id, null, seq)))
    }
}

internal val JsonObject.serverSeq: Long get() = fieldText("seq")?.toLongOrNull() ?: Long.MIN_VALUE

internal fun JsonObject.requiredFieldId(): String = requireNotNull(fieldText("id")).also { require(it.isNotBlank()) }

private fun JsonObject.withKnownDetails(previous: JsonObject?): JsonObject {
    if (previous == null) return this
    val sameVersion = previous.serverSeq == serverSeq
    val values = toMutableMap()
    // Старый ответ не отменяет известную пару. Новый активный возврат старого v1
    // показывает текущий комментарий, пока серверная пара для него недоступна.
    if (!containsKey("lastReturn") && (sameVersion || fieldText("status") != "returned")) {
        previous["lastReturn"]?.let { values["lastReturn"] = it }
    }
    if (sameVersion) {
        // Доставка файла не меняет Seq отчёта. В пределах одной версии строки
        // подтверждённое фото может встретиться раньше запоздавшего ответа с pending.
        val stored = previous["lines"]?.jsonArray.orEmpty()
            .flatMap { it.jsonObject["photos"]?.jsonArray.orEmpty() }
            .map { it.jsonObject }
            .filter { it.fieldText("state") == "stored" }
            .associateBy { it.fieldText("id") }
        if (stored.isNotEmpty()) get("lines")?.jsonArray?.let { lines ->
            values["lines"] = JsonArray(lines.map { line ->
                val fields = line.jsonObject
                val photos = fields["photos"]?.jsonArray ?: return@map line
                JsonObject(fields + ("photos" to JsonArray(photos.map { photo ->
                    val view = photo.jsonObject
                    if (view.fieldText("state") == "pending") stored[view.fieldText("id")] ?: photo else photo
                })))
            })
        }
    }
    return JsonObject(values)
}
