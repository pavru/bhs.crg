package ru.bimhouse.crg.field.entry

import androidx.room.Dao
import androidx.room.Entity
import androidx.room.PrimaryKey
import androidx.room.Query
import androidx.room.Upsert
import androidx.room.withTransaction
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.jsonPrimitive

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
internal data class ReportFeedState(@PrimaryKey val id: Int = 0, val cursor: Long, val deviceId: String?)

@Entity(tableName = "report_feed")
internal data class CachedFieldReport(@PrimaryKey val id: String, val body: String?)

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
internal data class FieldReportDeletion(val id: String)

@Serializable
internal data class FieldReportPage(
    val items: List<JsonObject>,
    val deleted: List<FieldReportDeletion>,
    val cursor: Long,
    val more: Boolean,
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

internal class FieldSyncStore(private val db: OfflineDatabase) {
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
        if (state?.deviceId == deviceId) return@withTransaction state
        // Новый допуск может видеть записи ниже прежнего курсора сотрудника.
        ReportFeedState(cursor = 0, deviceId = deviceId).also { dao.saveReportCursor(it) }
    }

    suspend fun reportFeed(): ReportFeedState? = dao.reportFeed()

    suspend fun fieldReport(id: String): JsonObject? =
        dao.fieldReport(id)?.body?.let { fieldSyncJson.decodeFromString<JsonObject>(it) }

    suspend fun applyReportPage(requested: ReportFeedState, page: FieldReportPage): Boolean = db.withTransaction {
        if (dao.reportFeed() != requested) return@withTransaction false
        check(page.cursor >= requested.cursor && (!page.more || page.cursor > requested.cursor))
        dao.saveFieldReports(page.items.map { CachedFieldReport(it.requiredFieldId(), it.toString()) })
        dao.saveFieldReports(page.deleted.map { CachedFieldReport(it.id, null) })
        for (entry in page.items) {
            val binding = entry["binding"] as? JsonObject ?: continue
            val id = requireNotNull(binding.fieldText("sourceId"))
            if (db.dao().report(id) == null) continue
            val delivery = db.deliveryDao().state(id) ?: FieldDeliveryState(id)
            if (delivery.inFlightJson == null) {
                db.deliveryDao().save(delivery.copy(
                    remoteId = requireNotNull(binding.fieldText("reportId")),
                    version = requireNotNull(binding.fieldText("version")),
                    bindingJson = binding.toString(),
                ))
            }
        }
        dao.saveReportCursor(requested.copy(cursor = page.cursor))
        true
    }
}

private fun JsonObject.requiredFieldId(): String = getValue("id").jsonPrimitive.content.also {
    require(it.isNotBlank())
}
