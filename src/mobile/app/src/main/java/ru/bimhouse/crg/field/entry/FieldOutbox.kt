package ru.bimhouse.crg.field.entry

import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.put
import ru.bimhouse.crg.field.join.FieldHttpFailure
import java.util.UUID

internal const val FIELD_REPORTS = "/api/field/v1/reports"

internal class FieldOutbox(
    private val store: FieldDeliveryStore,
    private val get: suspend (String) -> ByteArray,
    private val assignmentEntry: Boolean = false,
    private val extraSiteAssignments: Boolean = false,
    private val nonProjectReports: Boolean = false,
    private val send: suspend (FieldOutboxRequest) -> ByteArray,
) {
    suspend fun deliver() {
        for ((id, actions) in store.pending().groupBy { it.reportId }) {
            var outstanding = actions
            while (outstanding.isNotEmpty()) {
                val current = store.state(id)
                val snapshot = outstanding.first().snapshot()
                val repair = snapshot.report.status == ReportStatus.ACCEPTED && snapshot.repairBase != null
                val canReview = current.bindingJson == null && outstanding.canReviewReportConflict()
                if (current.refusal in explicitChoices) {
                    if (canReview && (current.refusal == "version-conflict" || snapshot.report.isNonProject))
                        refreshReviewSource(current)
                    break
                }
                val prepared = current.request()
                if (repair && current.refusal == "period-closed" && !canRetryPausedRepair(current.remoteId, prepared)) break
                var inFlight = current
                try {
                    val repairManagerLink = assignmentEntry && current.confirmedManagerId != null &&
                        prepared?.assignmentWrite == true && prepared.assignmentLineIds.isEmpty() &&
                        current.refusal in recoverableManagerLinks
                    val repaired = if (repairManagerLink)
                        prepare(current, outstanding)?.takeIf { it.assignmentLineIds.isNotEmpty() } else null
                    if (repairManagerLink && repaired == null && current.refusal == "report-conflict") break

                    val rejected = prepared?.takeIf { current.canCorrectRejection }
                    val request = repaired ?: if (rejected != null) {
                        if (snapshot.report.isNonProject && outstanding.last().action == ReportAction.EDIT &&
                            outstanding.last().sequence > rejected.sequence) {
                            outstanding = store.correctedQueue(current)
                        }
                        val correctiveEdit = outstanding.takeWhile { it.action != ReportAction.SUBMIT }.lastOrNull()
                        if (correctiveEdit == null || correctiveEdit.sequence <= rejected.sequence) break
                        prepare(current, outstanding, correctiveEdit.actionId)
                    } else prepared ?: prepare(current, outstanding)
                    if (request == null) break
                    inFlight = current.copy(
                        inFlightJson = fieldSyncJson.encodeToString(request), refusal = null, refusalJson = null,
                    )
                    if (snapshot.report.isNonProject && request != prepared) {
                        // Форма могла сохранить правку на прежней базе до фиксации этого запроса.
                        if (!store.freezeNonProjectRequest(current, outstanding, inFlight)) {
                            outstanding = store.pending().filter { it.reportId == id }
                            continue
                        }
                    } else store.save(inFlight)
                    if (request.path.startsWith("$FIELD_NON_PROJECT_REPORTS/") && !nonProjectReports) {
                        store.save(inFlight.copy(refusal = "nonproject-unavailable"))
                        break
                    }
                    if ((request.assignmentWrite && !assignmentEntry) || (request.extraAssignmentWrite && !extraSiteAssignments)) {
                        store.save(inFlight.copy(refusal = "assignment-entry-unavailable"))
                        break
                    }
                    val reply = fieldSyncJson.decodeFromString<JsonObject>(send(request).decodeToString())
                    if (request.assignmentWrite && !reply.confirmsAssignments(request.body)) {
                        store.save(inFlight.copy(refusal = "assignment-link-unconfirmed"))
                        break
                    }
                    outstanding = outstanding.dropWhile { it.sequence <= request.sequence }
                    val managerSubmit = !request.path.endsWith("/submit") && outstanding.firstOrNull()?.action == ReportAction.SUBMIT
                    store.acknowledge(inFlight, request, reply, managerSubmit)
                    if (request.assignmentLineIds.isNotEmpty() && outstanding.isNotEmpty()) {
                        val remaining = outstanding.mapTo(mutableSetOf()) { it.sequence }
                        outstanding = store.pending().filter { it.sequence in remaining }
                    }
                } catch (error: FieldHttpFailure) {
                    if (error.status == 401 || error.status == 429 || error.status >= 500 ||
                        (error.status == 409 && error.reason == "client-outdated")) throw error
                    val details = runCatching { fieldSyncJson.decodeFromString<JsonObject>(error.response.decodeToString()) }
                        .getOrNull()
                    val binding = details?.get("binding") as? JsonObject
                    if (binding != null && details.fieldText("status") == "bound") {
                        val targetId = requireNotNull(binding.fieldText("reportId"))
                        check(current.remoteId != targetId || inFlight.request()?.path?.contains("/${current.reportId}") == true)
                        store.save(inFlight.copy(
                            remoteId = targetId,
                            version = binding.fieldText("version"),
                            bindingJson = binding.toString(),
                            inFlightJson = null,
                        ))
                        continue
                    }
                    val attempted = inFlight.request()
                    val unavailable = error.status == 404 && error.reason != "report-not-found"
                    val reason = when {
                        unavailable && snapshot.report.isNonProject -> "nonproject-unavailable"
                        unavailable && attempted?.assignmentWrite == true -> "assignment-entry-unavailable"
                        else -> error.reason ?: "http-${error.status}"
                    }
                    val refused = inFlight.copy(refusal = reason, refusalJson = details?.toString())
                    store.save(refused)
                    if (canReview && (reason == "version-conflict" ||
                            snapshot.report.isNonProject && reason == "report-key-taken")) refreshReviewSource(refused)
                    break
                }
            }
        }
    }

    private suspend fun refreshReviewSource(state: FieldDeliveryState) {
        val target = state.reviewTarget() ?: return
        val expected = state.request()?.version ?: state.version
        val cached = store.cache(target)
        val collision = state.takeIf { it.refusal == "report-key-taken" }
        // При занятом ключе версия запроса относится к другому отчёту.
        val known = if (collision != null) state.collisionSourceRead else cached?.fieldText("version")?.let { it != expected } == true
        if (known && cached != null && cached.fieldText("periodClosed") != "true") return
        val base = if (state.request()?.path?.startsWith("$FIELD_NON_PROJECT_REPORTS/") == true) FIELD_NON_PROJECT_REPORTS else FIELD_REPORTS
        val latest = try {
            fieldSyncJson.decodeFromString<JsonObject>(get("$base/$target").decodeToString())
        } catch (error: FieldHttpFailure) {
            if (error.status == 403 || error.status == 404) return
            throw error
        }
        store.refreshRepairSource(latest, collision)
    }

    private suspend fun canRetryPausedRepair(remoteId: String, prepared: FieldOutboxRequest?): Boolean {
        // Отмена закрытия не меняет Seq отчёта. Ответ ленты и старый кэш не подтверждают открытие.
        val latest = try {
            val base = if (prepared?.path?.startsWith("$FIELD_NON_PROJECT_REPORTS/") == true) FIELD_NON_PROJECT_REPORTS else FIELD_REPORTS
            fieldSyncJson.decodeFromString<JsonObject>(get("$base/$remoteId").decodeToString())
        } catch (error: FieldHttpFailure) {
            // При досылке чтение закрыто. Повторяем только готовый PUT, а период и допуск сверит сервер.
            if (error.status == 403) return error.reason == "device-revoked" && prepared?.method == "PUT"
            if (error.status == 404) return false
            throw error
        }
        val cached = store.refreshRepairSource(latest)
        return latest.fieldText("periodClosed") == "false" && cached?.fieldText("periodClosed") == "false"
    }

    private suspend fun prepare(
        state: FieldDeliveryState,
        actions: List<PendingReportAction>,
        correctiveChangeId: String? = null,
    ): FieldOutboxRequest? {
        val first = actions.first()
        val edits = actions.takeWhile { it.action != ReportAction.SUBMIT }
        // Перед разовым переносом досылаем уже начатый обычный отчёт в его прежнем протоколе.
        val ordinaryPrefix = if (first.action == ReportAction.CREATE && !first.snapshot().report.hasExtraAssignmentScope)
            edits.takeWhile { entry -> entry.snapshot().lines.none { it.extraAssignment && it.assignmentProof != null } }
        else emptyList()
        val last = if (first.action == ReportAction.SUBMIT) first else ordinaryPrefix.lastOrNull() ?: edits.last()
        val snapshot = last.snapshot()
        if (snapshot.report.isNonProject) return nonProjectRequest(state, first, last, snapshot, correctiveChangeId)
        val local = if (snapshot.report.constructionId != null) {
            val currentLines = store.localLines(state.reportId).associateBy { it.id }
            snapshot.copy(lines = snapshot.lines.map { it.reuseCatalogMapping(currentLines[it.id]) })
        } else snapshot
        if (local.report.constructionId != null && actions.none { it.action == ReportAction.SUBMIT } &&
            local.report.status.keyEditable && local.lines.any { line ->
                line.customName != null || line.materials.any { it.nomenclatureId == null || it.originalNote != null }
            }
        ) return null
        val binding = state.bindingJson?.let { fieldSyncJson.decodeFromString<JsonObject>(it) }
        val targetId = state.confirmedManagerId ?: state.remoteId
        val submit = first.action == ReportAction.SUBMIT
        val boundSourceEdit = !submit && binding != null && local.report.constructionId == null
        // Подтверждение для скачанного отчёта разрешает запись, но не превращает полный состав в досылку.
        val sameReportEdit = first.action == ReportAction.EDIT && state.version != null &&
            state.confirmedManagerId == state.remoteId
        val needsManagerSnapshot = state.confirmedManagerId != null && !submit && !boundSourceEdit && !sameReportEdit
        // У локального дубля после объединения адрес уже серверный, но в очереди ещё могут быть
        // снимки без строк менеджера. Отсутствие такой строки в снимке не означает удаление.
        val mergedAliasEdit = first.action == ReportAction.EDIT && binding == null &&
            state.reportId != state.remoteId && !needsManagerSnapshot
        val cached = store.cache(targetId)
        val remote = if (needsManagerSnapshot || (mergedAliasEdit && cached?.get("lines") !is JsonArray)) {
            fieldSyncJson.decodeFromString<JsonObject>(get("$FIELD_REPORTS/$targetId").decodeToString())
        } else cached
        val version = if (needsManagerSnapshot) remote?.fieldText("version") else state.version ?: remote?.fieldText("version")
        val create = first.action == ReportAction.CREATE && state.confirmedManagerId == null && binding == null
        val assignmentLineIds = if (needsManagerSnapshot) local.assignmentLineIds(remote) else emptyMap()
        val lines = if (submit) emptyList() else reportLines(local, binding, remote.takeUnless { boundSourceEdit },
            store.removedPhotos(state.reportId), assignmentLineIds)
        // На известной стройке запрос ждёт явно выбранных каталожных позиций.
        if (!boundSourceEdit && local.report.constructionId != null && lines.any { it.needsCatalog() }) {
            store.save(state.copy(refusal = "catalog-mapping-required"))
            return null
        }
        if (!create && version == null) {
            store.save(state.copy(refusal = "version-missing"))
            return null
        }
        val proofIds = lines.filter { it.fieldText("assignmentProof") != null }.map { it.fieldText("id") }.toSet()
        val extraAssignmentWrite = local.lines.any { line ->
            line.extraAssignment && (assignmentLineIds[line.id] ?: line.id) in proofIds
        }
        if (create && local.report.hasExtraAssignmentScope && !extraAssignmentWrite) return null
        val collection = when {
            extraAssignmentWrite -> FIELD_EXTRA_ASSIGNMENT_REPORTS
            proofIds.isNotEmpty() -> FIELD_ASSIGNMENT_REPORTS
            else -> FIELD_REPORTS
        }
        val path = when {
            create -> collection
            submit -> "$FIELD_REPORTS/$targetId/submit"
            else -> "$collection/$targetId"
        }
        val body = buildJsonObject {
            val changeId = if (state.confirmedManagerId != null && !sameReportEdit && !submit) UUID.randomUUID().toString()
                else correctiveChangeId ?: first.actionId
            put("changeId", changeId)
            put("deviceTime", if (create) first.deviceTime else last.deviceTime)
            if (state.confirmedManagerId != null) put("confirmManagerEdit", true)
            if (!submit) {
                put("id", targetId)
                if (boundSourceEdit) put("boundSourceId", state.reportId)
                put("constructionId", binding?.fieldText("constructionId") ?: local.report.constructionId)
                if (binding == null) local.report.unlistedSiteName?.let { put("unlistedSiteName", it) }
                put("date", local.report.date)
                put("shift", local.report.shift.name.lowercase())
                put("hours", local.report.hours.decimalOrNull())
                put("note", local.report.note)
                val originalIds = if (mergedAliasEdit) first.snapshot().repairBase.orEmpty().mapTo(mutableSetOf()) { it.id }
                    else emptySet()
                val preserved = if (needsManagerSnapshot || mergedAliasEdit) remote.lines().filter { old ->
                    val id = old.fieldText("id")
                    id !in originalIds && lines.none { it.fieldText("id") == id }
                } else emptyList()
                put("lines", JsonArray(preserved + lines))
            }
        }
        return FieldOutboxRequest(last.sequence, if (create || submit) "POST" else "PUT", path, body,
            if (create && extraAssignmentWrite) "0" else version.takeUnless { create }, assignmentLineIds, extraAssignmentWrite)
    }

    private companion object {
        val explicitChoices = setOf("manager-report-conflict", "version-conflict", "report-key-taken")
        val recoverableManagerLinks = setOf("report-conflict", "assignment-entry-unavailable")
    }
}

private fun reportLines(local: LocalReport, binding: JsonObject?, remote: JsonObject?,
    removed: Map<String, List<QueuedPhoto>>, assignmentLineIds: Map<String, String>): List<JsonObject> {
    val lineIds = binding?.get("lines")?.jsonArray.orEmpty().associate {
        it.jsonObject.fieldText("sourceId") to it.jsonObject.fieldText("targetId")
    }
    val photoIds = binding?.get("photos")?.jsonArray.orEmpty().associate {
        it.jsonObject.fieldText("sourceId") to it.jsonObject.fieldText("targetId")
    }
    return local.lines.map { line ->
        val id = lineIds[line.id] ?: assignmentLineIds[line.id] ?: line.id
        val removedIds = removed[line.id].orEmpty().map { photoIds[it.id] ?: it.id }.toSet()
        val accepted = remote.lines().find { it.fieldText("id") == id }
        buildJsonObject {
            put("id", id)
            put("workTypeId", line.workTypeId ?: accepted?.fieldText("workTypeId").takeIf { binding != null })
            if (binding == null && local.report.constructionId == null) put("customName", line.customName)
            put("variantId", line.variantId)
            put("volume", line.volume.decimalOrNull())
            put("unitId", line.unitId)
            put("sectionId", line.sectionId ?: accepted?.fieldText("sectionId").takeIf { binding != null })
            put("location", line.location)
            put("comment", line.comment)
            put("isCrew", line.isCrew)
            put("crewRole", line.crewRole)
            if (line.assignmentProof != null && !accepted.confirmsAssignment(line.dailyAssignmentId, line.assignmentScheduleWorkId)) {
                put("assignmentProof", line.assignmentProof)
                val schedule = line.assignmentScheduleWorkId
                if (schedule != null) put("assignmentScheduleWorkId", schedule)
                else put("dailyAssignmentId", line.dailyAssignmentId)
            }
            put("participants", JsonArray(line.participants.map(::JsonPrimitive)))
            put("materials", JsonArray(line.materials.mapIndexed { index, material ->
                buildJsonObject {
                    val mapped = accepted?.get("materials")?.jsonArray?.getOrNull(index)?.jsonObject
                    val mappedId = mapped?.fieldText("nomenclatureId").takeIf {
                        binding != null && mapped?.fieldText("note") == material.note
                    }
                    put("nomenclatureId", material.nomenclatureId ?: mappedId)
                    put("note", material.note)
                }
            }))
            if (line.photos.isNotEmpty() || removedIds.isNotEmpty()) {
                val photos = line.photos.map { photo ->
                    buildJsonObject {
                        put("id", photoIds[photo.id] ?: photo.id)
                        put("originalName", photo.originalName)
                    }
                }
                val retained = accepted?.get("photos")?.jsonArray.orEmpty().filter { existing ->
                    val existingId = existing.jsonObject.fieldText("id")
                    existingId !in removedIds && photos.none { it.fieldText("id") == existingId }
                }
                put("photos", JsonArray(retained + photos))
            }
        }
    }
}

private fun LocalReport.assignmentLineIds(remote: JsonObject?): Map<String, String> {
    if (remote == null || remote.fieldText("constructionId") != report.constructionId || remote.fieldText("date") != report.date ||
        !report.shift.name.equals(remote.fieldText("shift"), ignoreCase = true)) return emptyMap()
    val serverLines = remote.lines()
    return lines.mapNotNull { local ->
        val partner = serverLines.singleOrNull { it.confirmsAssignment(local.dailyAssignmentId, local.assignmentScheduleWorkId)
            && it.fieldText("workTypeId") == local.workTypeId && it.fieldText("sectionId") == local.sectionId
            && it.fieldText("unitId") == local.unitId }
        partner?.fieldText("id")?.takeUnless { it == local.id }?.let { local.id to it }
    }.toMap()
}

private fun JsonObject?.lines(): List<JsonObject> = this?.get("lines")?.jsonArray.orEmpty().map { it.jsonObject }

internal val FieldOutboxRequest.assignmentWrite: Boolean
    get() = path == FIELD_ASSIGNMENT_REPORTS || path.startsWith("$FIELD_ASSIGNMENT_REPORTS/")

internal fun JsonObject.confirmsAssignments(request: JsonObject): Boolean {
    val returned = lines().associateBy { it.fieldText("id") }
    return request.lines().filter { it.fieldText("assignmentProof") != null }.all { expected ->
        returned[expected.fieldText("id")].confirmsAssignment(expected.fieldText("dailyAssignmentId"),
            expected.fieldText("assignmentScheduleWorkId"))
    }
}

private fun JsonObject?.confirmsAssignment(manual: String?, schedule: String?): Boolean {
    val actual = this?.get("assignment") as? JsonObject ?: return false
    return if (schedule != null) schedule == actual.fieldText("scheduleWorkId")
    else manual != null && manual == actual.fieldText("dailyAssignmentId")
}

private fun JsonObject.needsCatalog(): Boolean = fieldText("workTypeId") == null ||
    getValue("materials").jsonArray.any { it.jsonObject.fieldText("nomenclatureId") == null }
