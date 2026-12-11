package ru.bimhouse.crg.field.entry

import androidx.room.Dao
import androidx.room.Entity
import androidx.room.Insert
import androidx.room.PrimaryKey
import androidx.room.Query
import androidx.room.Upsert
import kotlinx.serialization.Serializable

@Entity(tableName = "field_photo_queue")
internal data class QueuedPhoto(
    @PrimaryKey val id: String,
    val reportId: String,
    val lineId: String,
    val state: String = "pending",
    val message: String? = null,
) {
    val awaitingUpload: Boolean get() = state == "pending" || state == "announced"
}

@Serializable
@Entity(tableName = "field_photo_limits")
internal data class FieldPhotoLimits(
    val count: Int,
    val maxBytes: Long,
    val countText: String,
    val sizeText: String,
    @PrimaryKey val key: Int = 0,
)

@Dao
internal interface FieldPhotoDao {
    @Query("SELECT * FROM field_photo_queue ORDER BY rowid")
    suspend fun all(): List<QueuedPhoto>

    @Insert
    suspend fun add(photo: QueuedPhoto)

    @Query("SELECT * FROM field_photo_queue WHERE id = :id AND state IN ('pending', 'announced')")
    suspend fun awaiting(id: String): QueuedPhoto?

    @Query("SELECT * FROM field_photo_queue WHERE reportId = :reportId AND state = 'pending'")
    suspend fun unconfirmed(reportId: String): List<QueuedPhoto>

    @Query("UPDATE field_photo_queue SET lineId = :serverId WHERE reportId = :reportId AND lineId = :localId")
    suspend fun remapLine(reportId: String, localId: String, serverId: String)

    @Query("SELECT EXISTS(SELECT 1 FROM field_photo_queue WHERE state IN ('pending', 'announced'))")
    suspend fun hasPending(): Boolean

    @Query("UPDATE field_photo_queue SET state = 'announced' WHERE id = :id AND state = 'pending'")
    suspend fun announce(id: String)

    @Query("UPDATE field_photo_queue SET state = :state, message = :message WHERE id = :id AND state IN ('pending', 'announced')")
    suspend fun finish(id: String, state: String, message: String? = null)

    @Query("UPDATE field_photo_queue SET state = 'removed', message = NULL WHERE id = :id")
    suspend fun remove(id: String)

    @Query("UPDATE field_photo_queue SET state = 'removed', message = NULL WHERE reportId = :reportId AND lineId = :lineId")
    suspend fun removeLine(reportId: String, lineId: String)

    @Query("SELECT * FROM field_photo_limits WHERE `key` = 0")
    suspend fun limits(): FieldPhotoLimits?

    @Upsert
    suspend fun saveLimits(limits: FieldPhotoLimits)
}
