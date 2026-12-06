package ru.bimhouse.crg.field.entry

import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue

internal data class AssignmentChoice(val site: FieldAssignmentSite, val work: FieldAssignmentWork)

internal class AssignmentEntryState {
    var scope by mutableStateOf(ASSIGNMENT_TODAY)
    var snapshots by mutableStateOf(emptyList<CachedAssignmentSnapshot>())
        private set
    var drafts by mutableStateOf(emptyMap<String, List<WorkLine>>())
        private set
    var sync by mutableStateOf<FieldAssignmentSyncState?>(null)
        private set
    var choice by mutableStateOf<AssignmentChoice?>(null)
    var fromAssignment by mutableStateOf(false)

    fun visible(deviceId: String?, exchange: FieldExchangeState?): Boolean =
        deviceId != null && sync?.blockedDeviceId != deviceId && exchange?.connectionReason != "device-revoked" &&
            (sync?.capable == true || snapshots.isNotEmpty())

    suspend fun refresh(store: OfflineReportStore?) {
        sync = store?.assignmentState()
        snapshots = store?.assignmentSnapshots().orEmpty()
        drafts = store?.assignmentDrafts().orEmpty()
    }

    internal fun targets(site: FieldAssignmentSite, reports: List<LocalReport>): List<LocalReport> =
        reports.filter { it.report.constructionId == site.constructionId && it.report.date == site.date }

    internal fun linked(target: AssignmentChoice, reports: List<LocalReport>): Boolean =
        targets(target.site, reports).any { report ->
            (report.lines + drafts[report.report.id].orEmpty()).any { it.assignmentIdentity() == target.work.identity }
        }

    fun siteName(constructionId: String?): String? = snapshots.asSequence().flatMap { it.snapshot().items.asSequence() }
        .firstOrNull { it.constructionId == constructionId }?.name
}
