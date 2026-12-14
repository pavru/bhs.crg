package ru.bimhouse.crg.field.entry

import androidx.room.Dao
import androidx.room.Entity
import androidx.room.PrimaryKey
import androidx.room.Query
import androidx.room.Upsert
import androidx.room.withTransaction
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive

@Entity(tableName = "field_delivery")
internal data class FieldDeliveryState(
    @PrimaryKey val reportId: String,
    val remoteId: String = reportId,
    val version: String? = null,
    val bindingJson: String? = null,
    val inFlightJson: String? = null,
    val refusal: String? = null,
    val refusalJson: String? = null,
    val confirmedManagerId: String? = null,
) {
    fun request(): FieldOutboxRequest? = inFlightJson?.let { fieldSyncJson.decodeFromString(it) }

    val canCorrectRejection: Boolean
        get() = refusal == "invalid-request" || refusal == "assignment-link-invalid"

    val collisionSourceRead: Boolean
        get() = refusalDetails()?.fieldText("collisionSourceRead") == "true"

    private fun refusalDetails() = refusalJson?.let { fieldSyncJson.decodeFromString<JsonObject>(it) }

    fun reviewTarget(): String? = when (refusal) {
        "version-conflict" -> remoteId
        "report-key-taken" -> refusalDetails()?.fieldText("existingId")
        else -> null
    }

    fun managerId(): String? = if (refusal == "manager-report-conflict") {
        refusalJson?.let { fieldSyncJson.decodeFromString<JsonObject>(it).fieldText("existingId") } ?: remoteId
    } else null
}

@Entity(tableName = "field_exchange")
internal data class FieldExchangeState(
    @PrimaryKey val id: Int = 0,
    val observedAt: String,
    val lastContactAt: String?,
    val connectionReason: String?,
    val reportCount: Int,
    val photoCount: Int,
    val oldestDate: String?,
)

@Dao
internal interface FieldDeliveryDao {
    @Query("SELECT * FROM field_delivery WHERE reportId = :id")
    suspend fun state(id: String): FieldDeliveryState?

    @Query("SELECT * FROM field_delivery")
    suspend fun states(): List<FieldDeliveryState>

    @Upsert
    suspend fun save(state: FieldDeliveryState)

    @Query("DELETE FROM field_delivery WHERE reportId = :reportId")
    suspend fun deleteState(reportId: String)

    @Query("SELECT * FROM field_exchange WHERE id = 0")
    suspend fun exchange(): FieldExchangeState?

    @Upsert
    suspend fun saveExchange(state: FieldExchangeState)
}

@Serializable
internal data class FieldOutboxRequest(
    val sequence: Long,
    val method: String,
    val path: String,
    val body: JsonObject,
    val version: String?,
    val assignmentLineIds: Map<String, String> = emptyMap(),
    val extraAssignmentWrite: Boolean = false,
)

internal data class ReportQueueState(
    val pendingIds: Set<String> = emptySet(),
    val deliveries: Map<String, FieldDeliveryState> = emptyMap(),
    val nonProjectBases: Map<String, NonProjectEditBase> = emptyMap(),
)

internal fun List<LocalReport>.nonProjectIds(): Set<String> =
    filter { it.report.isNonProject }.mapTo(mutableSetOf()) { it.report.id }

internal class FieldDeliveryStore(private val db: OfflineDatabase) {
    private val dao = db.deliveryDao()
    private val offline = db.dao()

    suspend fun states() = dao.states()
    suspend fun exchange() = dao.exchange()
    suspend fun observe(state: FieldExchangeState) = dao.saveExchange(state)
    suspend fun pending() = offline.pending()
    suspend fun localLines(id: String) = offline.lines(id).map { it.value }
    suspend fun state(id: String) = dao.state(id) ?: FieldDeliveryState(id)
    suspend fun cache(id: String) = FieldSyncStore(db).fieldReport(id)
    suspend fun save(state: FieldDeliveryState) = dao.save(state)

    suspend fun freezeNonProjectRequest(
        expected: FieldDeliveryState, actions: List<PendingReportAction>, prepared: FieldDeliveryState,
    ): Boolean = db.withTransaction {
        if (state(expected.reportId) != expected || offline.pendingAfter(expected.reportId, 0) != actions) return@withTransaction false
        save(prepared)
        true
    }

    suspend fun correctedQueue(state: FieldDeliveryState): List<PendingReportAction> = db.withTransaction {
        check(dao.state(state.reportId) == state) { "Состояние доставки изменилось." }
        offline.moveNonProjectSubmitLast(offline.pendingAfter(state.reportId, 0))
    }

    suspend fun refreshRepairSource(body: JsonObject, collision: FieldDeliveryState? = null) = db.withTransaction {
        val cached = ReportFeedCache(db.syncDao()).save(body)
        if (collision != null && cached != null && dao.state(collision.reportId) == collision &&
            body.requiredFieldId() == collision.reviewTarget() && body.fieldText("isNonProject") == "true") {
            val details = fieldSyncJson.decodeFromString<JsonObject>(requireNotNull(collision.refusalJson))
            dao.save(collision.copy(refusalJson = JsonObject(details + ("collisionSourceRead" to JsonPrimitive(true))).toString()))
        }
        cached
    }
    suspend fun removedPhotos(reportId: String): Map<String, List<QueuedPhoto>> = db.photoDao().all()
        .filter { it.reportId == reportId && it.state == "removed" }.groupBy { it.lineId }

    suspend fun snapshot(observedAt: String, contactAt: String?, reason: String?): FieldExchangeState = db.withTransaction {
        val pending = offline.pending().groupBy { it.reportId }
        val photos = db.photoDao().all().count(QueuedPhoto::awaitingUpload)
        FieldExchangeState(
            observedAt = observedAt, lastContactAt = contactAt, connectionReason = reason, reportCount = pending.size,
            photoCount = photos, oldestDate = pending.values.minOfOrNull { it.last().snapshot().report.date },
        )
    }

    suspend fun acknowledge(
        state: FieldDeliveryState,
        request: FieldOutboxRequest,
        reply: JsonObject,
        managerSubmit: Boolean = false,
    ) =
        db.withTransaction {
            val binding = reply["binding"]?.let { it as JsonObject }
            val remoteId = requireNotNull(binding?.fieldText("reportId") ?: reply.fieldText("id"))
            val cached = if (binding == null) ReportFeedCache(db.syncDao()).save(reply) else null
            val pendingAfter = offline.pendingAfter(state.reportId, request.sequence)
            // Следующая локальная правка построена до ответа: более новая лента не подтверждает её запись.
            val replay = request.path.startsWith("$FIELD_NON_PROJECT_REPORTS/") && reply.fieldText("replayed") == "true"
            // Повтор может вернуть тело более новой веб-правки. Следующая операция построена на исходном снимке.
            // Когда старый сервер не сообщает версию квитанции, прежний If-Match приведёт к безопасной сверке.
            val version = if (replay) {
                requireNotNull(reply.fieldText("appliedVersion") ?: request.version)
            } else requireNotNull(binding?.fieldText("version")
                ?: cached?.fieldText("version").takeIf { pendingAfter.isEmpty() } ?: reply.fieldText("version"))
            if (request.assignmentLineIds.isNotEmpty()) remapAssignmentLines(state.reportId, request)
            val photoMap = binding ?: state.bindingJson?.let { fieldSyncJson.decodeFromString<JsonObject>(it) }
            for (photo in db.photoDao().unconfirmed(state.reportId)) {
                val line = photoMap?.target("lines", photo.lineId) ?: photo.lineId
                val id = photoMap?.target("photos", photo.id) ?: photo.id
                if (reply.declaresPhoto(line, id) || (binding?.target("lines", photo.lineId) != null &&
                    binding.target("photos", photo.id) != null)) db.photoDao().announce(photo.id)
            }
            val keepManager = state.confirmedManagerId != null &&
                (managerSubmit || pendingAfter.isNotEmpty())
            dao.save(state.copy(
                remoteId = remoteId,
                version = version,
                bindingJson = binding?.toString() ?: state.bindingJson,
                inFlightJson = null,
                refusal = null,
                refusalJson = null,
                confirmedManagerId = state.confirmedManagerId.takeIf { keepManager },
            ))
            offline.acknowledge(state.reportId, request.sequence)
        }

    private suspend fun remapAssignmentLines(reportId: String, request: FieldOutboxRequest) {
        val mapped = request.assignmentLineIds
        for ((localId, serverId) in mapped) {
            offline.remapLine(reportId, localId, serverId)
            db.photoDao().remapLine(reportId, localId, serverId)
        }
        for (action in offline.pendingAfter(reportId, request.sequence)) {
            val snapshot = action.snapshot()
            val lines = snapshot.lines.map { line -> mapped[line.id]?.let { line.copy(id = it) } ?: line }
            val base = snapshot.repairBase?.map { line -> mapped[line.id]?.let { line.copy(id = it) } ?: line }
            if (lines != snapshot.lines || base != snapshot.repairBase) offline.updateAction(action.copy(
                snapshotJson = fieldSyncJson.encodeToString(snapshot.copy(lines = lines, repairBase = base))))
        }
    }

    suspend fun confirmManagerEdit(reportId: String, existingId: String) = db.withTransaction {
        val state = requireNotNull(dao.state(reportId))
        check(state.refusal == "manager-report-conflict")
        val conflict = state.refusalJson?.let { fieldSyncJson.decodeFromString<JsonObject>(it) }
        check((conflict?.fieldText("existingId") ?: state.remoteId) == existingId)
        dao.save(state.copy(
            inFlightJson = null, refusal = null, refusalJson = null, confirmedManagerId = existingId,
        ))
    }
}
