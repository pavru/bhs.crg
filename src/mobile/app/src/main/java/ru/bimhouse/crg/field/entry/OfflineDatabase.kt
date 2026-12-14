package ru.bimhouse.crg.field.entry

import android.content.Context
import androidx.room.AutoMigration
import androidx.room.ColumnInfo
import androidx.room.Dao
import androidx.room.Database
import androidx.room.Entity
import androidx.room.ForeignKey
import androidx.room.Index
import androidx.room.Insert
import androidx.room.PrimaryKey
import androidx.room.Query
import androidx.room.Room
import androidx.room.RoomDatabase
import androidx.room.TypeConverter
import androidx.room.TypeConverters
import androidx.room.Update
import kotlinx.serialization.json.Json
import java.security.MessageDigest
import java.util.Base64
import java.util.UUID

enum class ReportAction { CREATE, EDIT, SUBMIT }

@Entity(
    tableName = "report_outbox",
    indices = [Index("actionId", unique = true), Index("reportId")],
    foreignKeys = [
        ForeignKey(
            entity = ReportRecord::class,
            parentColumns = ["id"],
            childColumns = ["reportId"],
        ),
    ],
)
data class PendingReportAction(
    @PrimaryKey(autoGenerate = true) val sequence: Long = 0,
    val actionId: String,
    val reportId: String,
    val action: ReportAction,
    val deviceTime: String,
    // Снимок действия сохраняется, даже когда сам отчёт уже отредактирован или привязан.
    val snapshotJson: String,
    @ColumnInfo(defaultValue = "0") val acknowledged: Boolean = false,
) {
    fun snapshot(): LocalReport = Json.decodeFromString(snapshotJson)
}

@Dao
internal interface OfflineDao {
    @Query("SELECT * FROM reports WHERE id = :id")
    suspend fun report(id: String): ReportRecord?

    @Query("SELECT * FROM reports WHERE nonProjectKey = :key")
    suspend fun nonProjectReport(key: String): ReportRecord?

    @Query("SELECT * FROM reports WHERE constructionId = :site AND date = :date AND shift = :shift")
    suspend fun reportForAssignment(site: String, date: String, shift: Shift): ReportRecord?

    @Query("""
        SELECT * FROM reports AS localReport
        WHERE :includeBoundSources OR NOT EXISTS (
            SELECT 1 FROM field_delivery AS alias
            JOIN reports AS target ON target.id = alias.remoteId
            WHERE alias.reportId = localReport.id AND alias.remoteId != localReport.id AND alias.bindingJson IS NOT NULL
              AND NOT EXISTS (
                  SELECT 1 FROM report_outbox AS pending WHERE pending.reportId = localReport.id AND pending.acknowledged = 0
              )
        )
        ORDER BY CASE WHEN status = 'RETURNED' THEN 0 ELSE 1 END, date DESC, id
    """)
    suspend fun reports(includeBoundSources: Boolean = false): List<ReportRecord>

    @Query("SELECT * FROM report_lines WHERE reportId = :id ORDER BY position")
    suspend fun lines(id: String): List<ReportLineRecord>

    @Query("""
        SELECT windowEndsAt FROM reports
        WHERE nonProjectKey IS NULL AND constructionId IS :constructionId AND unlistedSiteName IS :unlistedSiteName
          AND date = :date AND shift = 'NIGHT'
    """)
    suspend fun nightWindowEndTimes(constructionId: String?, unlistedSiteName: String?, date: String): List<String>

    @Query("SELECT * FROM report_outbox WHERE actionId = :id")
    suspend fun action(id: String): PendingReportAction?

    @Query("SELECT * FROM report_outbox WHERE acknowledged = 0 ORDER BY sequence")
    suspend fun pending(): List<PendingReportAction>

    @Query("SELECT * FROM report_outbox WHERE reportId = :reportId AND acknowledged = 0 AND sequence > :sequence ORDER BY sequence")
    suspend fun pendingAfter(reportId: String, sequence: Long): List<PendingReportAction>

    @Query("DELETE FROM report_outbox WHERE sequence = :sequence AND action = 'SUBMIT' AND acknowledged = 0")
    suspend fun removePendingSubmit(sequence: Long): Int

    @Update
    suspend fun updateAction(action: PendingReportAction)

    @Query("UPDATE report_outbox SET acknowledged = 1 WHERE reportId = :reportId AND sequence <= :sequence")
    suspend fun acknowledge(reportId: String, sequence: Long)

    @Query("DELETE FROM report_outbox WHERE reportId = :reportId AND acknowledged = 1")
    suspend fun deleteAcknowledged(reportId: String)

    @Insert
    suspend fun insert(report: ReportRecord)

    @Update
    suspend fun update(report: ReportRecord)

    @Query("UPDATE reports SET nonProjectKey = :key WHERE id = :id")
    suspend fun setNonProjectKey(id: String, key: String?)

    @Query("DELETE FROM report_lines WHERE reportId = :id")
    suspend fun deleteLines(id: String)

    @Query("UPDATE report_lines SET id = :serverId WHERE reportId = :reportId AND id = :localId")
    suspend fun remapLine(reportId: String, localId: String, serverId: String)

    @Query("DELETE FROM reports WHERE id = :id")
    suspend fun deleteReport(id: String)

    @Insert
    suspend fun insertLines(lines: List<ReportLineRecord>)

    @Insert
    suspend fun enqueue(action: PendingReportAction)
}

internal class LineConverters {
    @TypeConverter
    fun readMaterials(json: String): List<WorkMaterial> = Json.decodeFromString(json)

    @TypeConverter
    fun writeMaterials(materials: List<WorkMaterial>): String = Json.encodeToString(materials)

    @TypeConverter
    fun readParticipants(json: String): List<String> = Json.decodeFromString(json)

    @TypeConverter
    fun writeParticipants(participants: List<String>): String = Json.encodeToString(participants)

    @TypeConverter
    fun readPhotos(json: String): List<WorkPhotoDeclaration> = Json.decodeFromString(json)

    @TypeConverter
    fun writePhotos(photos: List<WorkPhotoDeclaration>): String = Json.encodeToString(photos)
}

/** Ключ экземпляра сохраняется подключением. Смена сотрудника или экземпляра открывает свою базу. */
data class ReportOwner(val instanceKey: String, val employeeId: UUID) {
    init {
        require(instanceKey.isNotBlank())
    }

    internal fun databaseName(): String {
        val key = "$instanceKey:$employeeId".encodeToByteArray()
        val hash = MessageDigest.getInstance("SHA-256").digest(key)
        return "offline-${Base64.getUrlEncoder().withoutPadding().encodeToString(hash)}.db"
    }
}

@Database(
    entities = [
        ReportRecord::class, ReportLineRecord::class, PendingReportAction::class,
        ReferenceSyncState::class, CachedReference::class, ReportFeedState::class, CachedFieldReport::class,
        FieldDeliveryState::class, FieldExchangeState::class,
        QueuedPhoto::class, FieldPhotoLimits::class,
        CachedAssignmentSnapshot::class, FieldAssignmentSyncState::class, FieldAssignmentDraft::class,
        FieldNotificationRecord::class,
    ],
    version = 11,
    autoMigrations = [
        AutoMigration(from = 1, to = 2), AutoMigration(from = 2, to = 3), AutoMigration(from = 3, to = 4),
        AutoMigration(from = 4, to = 5),
        AutoMigration(from = 5, to = 6),
        AutoMigration(from = 6, to = 7),
        AutoMigration(from = 7, to = 8), AutoMigration(from = 8, to = 9), AutoMigration(from = 9, to = 10), AutoMigration(from = 10, to = 11),
    ],
)
@TypeConverters(LineConverters::class)
internal abstract class OfflineDatabase : RoomDatabase() {
    abstract fun dao(): OfflineDao
    abstract fun syncDao(): FieldSyncDao
    abstract fun deliveryDao(): FieldDeliveryDao
    abstract fun photoDao(): FieldPhotoDao
    abstract fun assignmentDao(): FieldAssignmentDao
    abstract fun notificationDao(): FieldNotificationDao

    companion object {
        fun open(context: Context, owner: ReportOwner): OfflineDatabase =
            Room.databaseBuilder(context.applicationContext, OfflineDatabase::class.java, owner.databaseName())
                .enableMultiInstanceInvalidation()
                .build()
    }
}
