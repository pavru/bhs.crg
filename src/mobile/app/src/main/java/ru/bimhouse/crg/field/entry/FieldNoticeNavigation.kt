package ru.bimhouse.crg.field.entry

import ru.bimhouse.crg.field.join.FieldBinding
import ru.bimhouse.crg.field.join.FieldConnection
import java.time.Instant

internal enum class FieldNoticeNavigation { DEFERRED, HANDLED, CHECK_UPDATE }

internal fun EntryModel.notificationNavigationBusy(splitReports: Boolean): Boolean =
    editor != null || creating || saving || assignments.choice != null ||
        catalogMappingId != null || managerReport != null || hasUnfinishedHours(splitReports)

private fun EntryModel.hasUnfinishedHours(splitReports: Boolean): Boolean {
    val report = current?.report ?: return false
    if (page != EntryPage.REPORTS || !(showReport || splitReports) || !report.status.keyEditable) return false
    val entered = hoursText.trim()
    val saved = report.hours.orEmpty()
    if (entered == saved) return false
    val validHours = entered.reportHoursOrNull()
    return if (validHours == null) entered.isNotEmpty() || saved.isNotEmpty()
    else saved.reportHoursOrNull()?.compareTo(validHours) != 0
}

internal suspend fun EntryModel.navigateFieldNotification(
    currentStore: OfflineReportStore,
    binding: FieldBinding,
    token: String,
    splitReports: Boolean,
): FieldNoticeNavigation {
    val profile = session ?: return FieldNoticeNavigation.HANDLED
    val identity = binding.compatibilityIdentity()
    val connection = FieldConnection(getApplication())
    if (binding.reportOwner != profile.owner || connection.load()?.compatibilityIdentity() != identity)
        return FieldNoticeNavigation.HANDLED
    val (notice, available) = currentStore.notification(identity, token, Instant.now())
        ?: return FieldNoticeNavigation.HANDLED
    if (notificationNavigationBusy(splitReports)) return FieldNoticeNavigation.DEFERRED

    val returnedReport = if (notice.kind == FieldNoticeKind.RETURN && available &&
        exchange?.connectionReason != "device-revoked") {
        currentStore.reconcileReports(profile)
        refreshDeliveryState(currentStore)
        reports.firstOrNull {
            it.report.status == ReportStatus.RETURNED &&
                (it.report.id == notice.reportId || deliveries[it.report.id]?.remoteId == notice.reportId)
        }
    } else null

    if (connection.load()?.compatibilityIdentity() != identity) return FieldNoticeNavigation.HANDLED
    if (notificationNavigationBusy(splitReports)) return FieldNoticeNavigation.DEFERRED
    if (exchange?.connectionReason == "device-revoked") {
        navigate(EntryPage.CONNECTION)
        return FieldNoticeNavigation.HANDLED
    }
    when (notice.kind) {
        FieldNoticeKind.RETURN -> {
            navigate(EntryPage.REPORTS)
            returnedReport?.let { open(it.report.id) }
        }
        FieldNoticeKind.ASSIGNMENTS -> {
            navigate(EntryPage.ASSIGNMENTS)
            refreshAssignments(ASSIGNMENT_TODAY)
        }
        FieldNoticeKind.UPDATE -> {
            navigate(EntryPage.CONNECTION)
            return FieldNoticeNavigation.CHECK_UPDATE
        }
    }
    return FieldNoticeNavigation.HANDLED
}
