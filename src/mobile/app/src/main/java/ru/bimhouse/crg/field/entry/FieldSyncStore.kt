package ru.bimhouse.crg.field.entry

import androidx.room.Dao
import androidx.room.ColumnInfo
import androidx.room.Entity
import androidx.room.PrimaryKey
import androidx.room.Query
import androidx.room.Upsert
import androidx.room.withTransaction
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonObject

@Entity(tableName = "reference_sync")
internal data class ReferenceSyncState(
    @PrimaryKey val scope: String,
    val cursor: String,
    val complete: Boolean,
    val state: String?,
    val metadataJson: String?,
)

@Entity(tableName = "reference_items", primaryKeys = ["scope", "staged", "id"])
internal data class CachedReference(val scope: String, val staged: Boolean, val id: String, val body: String)

@Entity(tableName = "report_feed_cursor")
internal data class ReportFeedState(
    @PrimaryKey val id: Int = 0,
    val cursor: Long,
    val deviceId: String?,
    val historyCursor: Long? = null,
    @ColumnInfo(defaultValue = "0") val historyComplete: Boolean = false,
) {
    val requestCursor: Long get() = historyCursor ?: cursor
}

@Entity(tableName = "report_feed")
internal data class CachedFieldReport(@PrimaryKey val id: String, val body: String?, val deletedSeq: Long? = null)

@Dao
internal interface FieldSyncDao {
    @Query("SELECT * FROM reference_sync WHERE scope = :scope")
    suspend fun referenceState(scope: String): ReferenceSyncState?

    @Upsert
    suspend fun saveReferenceState(state: ReferenceSyncState)

    @Query("DELETE FROM reference_sync WHERE scope = :scope")
    suspend fun deleteReferenceState(scope: String)

    @Query("SELECT * FROM reference_items WHERE scope = :scope AND staged = 0 ORDER BY id")
    suspend fun publishedReferences(scope: String): List<CachedReference>

    @Query("SELECT body FROM reference_items WHERE scope = :scope AND staged = 0 AND id = :id")
    suspend fun publishedReferenceBody(scope: String, id: String): String?

    @Upsert
    suspend fun saveReferences(items: List<CachedReference>)

    @Query("DELETE FROM reference_items WHERE scope = :scope AND staged = :staged")
    suspend fun clearReferences(scope: String, staged: Boolean)

    @Query("UPDATE reference_items SET staged = 0 WHERE scope = :scope AND staged = 1")
    suspend fun publishReferences(scope: String)

    @Query("SELECT * FROM report_feed_cursor WHERE id = 0")
    suspend fun reportFeed(): ReportFeedState?

    @Upsert
    suspend fun saveReportCursor(state: ReportFeedState)

    @Query("SELECT * FROM report_feed WHERE id = :id")
    suspend fun fieldReport(id: String): CachedFieldReport?

    @Query("SELECT * FROM report_feed")
    suspend fun fieldReports(): List<CachedFieldReport>

    @Upsert
    suspend fun saveFieldReports(reports: List<CachedFieldReport>)

}

@Serializable
internal data class FieldReferencePage(
    val items: List<JsonObject>,
    val state: String,
    val metadata: JsonObject? = null,
    val replace: Boolean,
    val more: Boolean,
    val cursor: String,
)

@Serializable
internal data class FieldReportDeletion(val id: String, val seq: Long? = null)

@Serializable
internal data class FieldReportPage(
    val items: List<JsonObject>,
    val deleted: List<FieldReportDeletion>,
    val cursor: Long,
    val more: Boolean,
    val supportsReturnHistory: Boolean = false,
    val supportsReturnEventSeq: Boolean = false,
)

internal val fieldSyncJson = Json { ignoreUnknownKeys = true }

internal data class FieldReferenceSnapshot(
    val items: List<JsonObject>,
    val state: String,
    val metadata: JsonObject?,
)

@Serializable
internal data class DirectoryTraversal(val deviceId: String, val anchorDay: String, val lastScope: String? = null)

// Имена настоящих областей всегда содержат разделители из ReferenceScope.key.
private const val DIRECTORY_TRAVERSAL = "directory-traversal"

internal class FieldSyncStore(
    private val db: OfflineDatabase,
    private val notices: FieldNoticeStore? = null,
    private val active: suspend () -> Boolean = { true },
) {
    private val dao = db.syncDao()

    suspend fun referenceCursor(scope: String): String? = dao.referenceState(scope)?.cursor

    suspend fun startDirectory(deviceId: String, anchorDay: String): DirectoryTraversal = db.withTransaction {
        val saved = dao.referenceState(DIRECTORY_TRAVERSAL)?.metadataJson
            ?.let { fieldSyncJson.decodeFromString<DirectoryTraversal>(it) }
        saved?.takeIf { it.deviceId == deviceId } ?: DirectoryTraversal(deviceId, anchorDay).also { saveTraversal(it) }
    }

    suspend fun completeDirectory() = dao.deleteReferenceState(DIRECTORY_TRAVERSAL)

    private suspend fun saveTraversal(traversal: DirectoryTraversal) = dao.saveReferenceState(
        ReferenceSyncState(DIRECTORY_TRAVERSAL, "", true, null, fieldSyncJson.encodeToString(traversal)),
    )

    suspend fun reference(scope: String): FieldReferenceSnapshot? = db.withTransaction {
        val state = dao.referenceState(scope) ?: return@withTransaction null
        val published = state.state ?: return@withTransaction null
        FieldReferenceSnapshot(
            dao.publishedReferences(scope).map { fieldSyncJson.decodeFromString<JsonObject>(it.body) },
            published,
            state.metadataJson?.let { fieldSyncJson.decodeFromString<JsonObject>(it) },
        )
    }

    suspend fun applyReferencePage(
        scope: String,
        requestedCursor: String?,
        page: FieldReferencePage,
        traversal: DirectoryTraversal? = null,
    ): Boolean =
        db.withTransaction {
            val previous = dao.referenceState(scope)
            if (previous?.cursor != requestedCursor) return@withTransaction false
            check(!page.more || page.cursor != requestedCursor)
            if (page.replace) dao.clearReferences(scope, staged = true)
            val assembling = page.replace || previous?.complete == false
            if (assembling) {
                dao.saveReferences(page.items.map {
                    val id = it.requiredFieldId()
                    val key = it.fieldText("planItemId")?.let { position -> "$position/$id" } ?: id
                    CachedReference(scope, true, key, it.toString())
                })
                if (!page.more) {
                    dao.clearReferences(scope, staged = false)
                    dao.publishReferences(scope)
                }
            } else {
                check(previous != null && page.items.isEmpty() && !page.more)
            }
            dao.saveReferenceState(ReferenceSyncState(
                scope, page.cursor, !page.more,
                if (page.more) previous?.state else page.state,
                if (page.more) previous?.metadataJson else page.metadata?.toString(),
            ))
            if (!page.more && traversal != null) saveTraversal(traversal.copy(lastScope = scope))
            true
        }

    suspend fun openReportFeed(deviceId: String): ReportFeedState = db.withTransaction {
        val state = dao.reportFeed()
        if (!active()) return@withTransaction state ?: ReportFeedState(cursor = 0, deviceId = null)
        if (state?.deviceId == deviceId) return@withTransaction state
        // Новый допуск может видеть записи ниже прежнего курсора сотрудника.
        ReportFeedState(cursor = 0, deviceId = deviceId).also { dao.saveReportCursor(it) }
    }

    suspend fun reportFeed(): ReportFeedState? = dao.reportFeed()

    suspend fun fieldReport(id: String): JsonObject? =
        dao.fieldReport(id)?.body?.let { fieldSyncJson.decodeFromString<JsonObject>(it) }

    suspend fun applyReportPage(requested: ReportFeedState, page: FieldReportPage): Boolean = db.withTransaction {
        if (dao.reportFeed() != requested || !active()) return@withTransaction false
        var noticeState = notices?.state()
        if (!page.supportsReturnEventSeq) noticeState = noticeState?.copy(reportSurvey = true)
        val cursor = requested.requestCursor
        check(page.cursor >= cursor && (!page.more || page.cursor > cursor))
        if (requested.historyCursor != null && !page.supportsReturnHistory) {
            if (noticeState != null) notices?.save(noticeState)
            dao.saveReportCursor(requested.copy(historyCursor = null, historyComplete = false))
            return@withTransaction true
        }
        val cache = ReportFeedCache(dao)
        for (entry in page.items) {
            val saved = cache.save(entry) ?: continue
            if (page.supportsReturnEventSeq) noticeState = noticeState?.report(saved)
            else if (saved.fieldText("status") != "returned") noticeState = noticeState?.cancelReturn(saved.requiredFieldId())
            val binding = saved["binding"] as? JsonObject ?: continue
            val id = requireNotNull(binding.fieldText("sourceId"))
            if (db.dao().report(id) == null) continue
            val delivery = db.deliveryDao().state(id) ?: FieldDeliveryState(id)
            if (delivery.inFlightJson == null) {
                val target = requireNotNull(binding.fieldText("reportId"))
                // Seq карты относится к исходнику. Сервер уже указал версию цели на момент чтения страницы.
                db.deliveryDao().save(delivery.copy(
                    remoteId = target,
                    version = requireNotNull(binding.fieldText("version")),
                    bindingJson = binding.toString(),
                ))
            }
        }
        for (deletion in page.deleted) {
            cache.delete(deletion)
            if (fieldReport(deletion.id) == null) noticeState = noticeState?.cancelReturn(deletion.id)
        }
        var next = requested.after(page)
        if (noticeState != null && page.supportsReturnEventSeq && noticeState.reportSurvey) {
            // Complete the survey from zero without replacing the live cursor with a history cursor.
            if (requested.historyCursor == null && cursor > 0) {
                next = next.copy(historyCursor = 0, historyComplete = false)
            } else if (!page.more && next.historyCursor == null) {
                noticeState = noticeState.copy(reportBaseline = true, reportSurvey = false)
            }
        }
        if (noticeState != null) notices?.save(noticeState)
        dao.saveReportCursor(next)
        true
    }
}

private fun ReportFeedState.after(page: FieldReportPage): ReportFeedState {
    if (!page.supportsReturnHistory) return copy(cursor = page.cursor, historyComplete = false)
    if (historyComplete) return copy(cursor = page.cursor)
    if (historyCursor == null && cursor > 0) return copy(cursor = page.cursor, historyCursor = 0)
    if (page.more) return copy(historyCursor = page.cursor)
    return copy(cursor = maxOf(cursor, page.cursor), historyCursor = null, historyComplete = true)
}
