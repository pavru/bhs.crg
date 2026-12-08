package ru.bimhouse.crg.field.entry

import android.content.Context
import kotlinx.coroutines.withTimeoutOrNull
import ru.bimhouse.crg.field.join.ExchangeCompatibility
import ru.bimhouse.crg.field.join.FieldBinding
import ru.bimhouse.crg.field.join.FieldInfo
import ru.bimhouse.crg.field.join.compatibility
import java.io.IOException

internal suspend fun checkFieldUpdate(
    context: Context,
    binding: FieldBinding,
    info: FieldInfo,
    notices: FieldNoticeStore,
    notifications: FieldNotifications,
    active: suspend () -> Boolean,
) {
    val source = FieldApkUpdate(context)
    val version = info.androidReleaseVersionCode
    val newer = version != null && version > source.installed
    if (newer && notices.state()?.updateVersion?.let { it != version } == true && active()) {
        // A freshly advertised different release invalidates the old route even if web is unavailable.
        notices.change { it.update(null) }
        notices.publish(notifications, emptySet(), active)
    }
    val versionToOffer = if (newer) {
        try {
            val result = withTimeoutOrNull(8_000) { source.inspect(FieldApkTarget(binding, null), info) } ?: return
            result.apk?.versionCode
        } catch (_: IOException) {
            return
        }
    } else null
    if (!active()) return
    notices.change { it.update(versionToOffer, info.compatibility(source.installed) == ExchangeCompatibility.BELOW_MINIMUM) }
    notices.publish(notifications, setOf(FieldNoticeKind.UPDATE), active)
}
