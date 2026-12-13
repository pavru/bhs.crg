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
    var inlineAssignment by mutableStateOf<String?>(null)

    fun visible(deviceId: String?, exchange: FieldExchangeState?): Boolean =
        deviceId != null && sync?.blockedDeviceId != deviceId && exchange?.connectionReason != "device-revoked" &&
            (sync?.capable == true || snapshots.isNotEmpty())

    suspend fun refresh(store: OfflineReportStore?) {
        val state = store?.assignmentState()
        val days = store?.assignmentSnapshots().orEmpty()
        val pending = store?.assignmentDrafts().orEmpty()
        sync = state
        snapshots = days
        drafts = pending
    }

    internal fun targets(site: FieldAssignmentSite, reports: List<LocalReport>): List<LocalReport> =
        reports.filter { it.report.constructionId == site.constructionId && it.report.date == site.date }

    internal fun linked(target: AssignmentChoice, reports: List<LocalReport>): Boolean =
        targets(target.site, reports).any { report ->
            (report.lines + drafts[report.report.id].orEmpty()).any { it.assignmentIdentity() == target.work.identity }
        }

    fun worksFor(report: ReportRecord, companyZone: java.time.ZoneId): List<FieldAssignmentWork> =
        assignmentDisplay(snapshots, report.date, java.time.Instant.now(), companyZone).sites
            .firstOrNull { it.constructionId == report.constructionId }?.items.orEmpty().filter { it.isExtra && it.canTransfer }

    fun workFor(report: ReportRecord, line: WorkLine, companyZone: java.time.ZoneId): FieldAssignmentWork? =
        worksFor(report, companyZone).firstOrNull { it.identity == line.assignmentIdentity() }

    fun siteName(constructionId: String?): String? = snapshots.asSequence().flatMap { it.snapshot().items.asSequence() }
        .firstOrNull { it.constructionId == constructionId }?.name
}

internal fun EntryModel.refreshAssignments(scope: String = assignments.scope) {
    assignments.scope = scope
    if (assignmentsVisible) runWrite(quiet = true, scheduleExchange = true) { requestAssignments(scope) }
}

internal fun EntryModel.selectAssignment(target: AssignmentChoice) {
    if (!assignmentsVisible) return
    val candidate = assignments.targets(target.site, reports).singleOrNull()
    if (target.site.restricted || candidate == null) assignments.choice = target
    else openAssignment(target, candidate.report.shift)
}

internal fun EntryModel.openAssignment(target: AssignmentChoice, shift: Shift) {
    val profile = session ?: return
    if (!assignmentsVisible) return
    assignments.choice = null
    runWrite(scheduleExchange = true) {
        reconcileReports(profile)
        val opened = prepareAssignment(target.site, target.work, profile.companyZone, shift, newEntryAction())
        refresh(this)
        showAssignment(opened, target.work.isExtra)
    }
}

internal fun EntryModel.discardAssignment(line: WorkLine) {
    val reportId = selected ?: return
    runWrite { discardAssignment(reportId, line) }
}
