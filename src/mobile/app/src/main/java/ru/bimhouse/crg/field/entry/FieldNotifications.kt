package ru.bimhouse.crg.field.entry

import android.Manifest
import android.annotation.SuppressLint
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.os.Bundle
import androidx.core.app.NotificationCompat
import java.time.Instant
import java.util.UUID

private const val NOTICE_TAG = "field-work/"
private const val NOTICE_SCOPE = "field-work-scope"
private const val NOTICE_EXPIRY = "field-work-expiry"
private const val NOTICE_TARGET_BUILD = "field-work-target-build"
private const val NOTICE_ACTION = "ru.bimhouse.crg.field.OPEN_NOTICE"

internal class FieldNotifications(private val context: Context) {
    private val manager = context.getSystemService(NotificationManager::class.java)

    fun createChannels() {
        manager.createNotificationChannels(listOf(
            NotificationChannel("field-returns", "Возвраты отчётов", NotificationManager.IMPORTANCE_DEFAULT),
            NotificationChannel("field-assignments", "Дневные задания", NotificationManager.IMPORTANCE_DEFAULT),
            NotificationChannel("field-updates", "Обновления приложения", NotificationManager.IMPORTANCE_DEFAULT),
        ))
    }

    fun allowed(): Boolean = manager.areNotificationsEnabled() && (Build.VERSION.SDK_INT < 33 ||
        context.checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) == PackageManager.PERMISSION_GRANTED)

    fun cancelOtherScopes(binding: String?) {
        val scope = binding?.let(::scope)
        for (notification in manager.activeNotifications) {
            if (notification.tag?.startsWith(NOTICE_TAG) == true &&
                (scope == null || notification.notification.extras.getString(NOTICE_SCOPE) != scope)) {
                manager.cancel(notification.tag, notification.id)
            }
        }
    }

    fun cancelInstalledUpdate(binding: String, installed: Int) {
        val scope = scope(binding)
        for (notice in manager.activeNotifications) {
            val extras = notice.notification.extras
            if (notice.tag?.startsWith(NOTICE_TAG) == true && extras.getString(NOTICE_SCOPE) == scope &&
                extras.getInt(NOTICE_TARGET_BUILD, Int.MAX_VALUE) <= installed) {
                manager.cancel(notice.tag, notice.id)
            }
        }
    }

    fun cancel(binding: String) {
        val scope = scope(binding)
        for (notification in manager.activeNotifications) {
            if (notification.tag?.startsWith(NOTICE_TAG) == true &&
                notification.notification.extras.getString(NOTICE_SCOPE) == scope) {
                manager.cancel(notification.tag, notification.id)
            }
        }
    }

    fun reconcile(binding: String, current: Set<String>) {
        val scope = scope(binding)
        for (notice in manager.activeNotifications) {
            val tag = notice.tag ?: continue
            if (tag.startsWith(NOTICE_TAG) && notice.notification.extras.getString(NOTICE_SCOPE) == scope &&
                tag.removePrefix(NOTICE_TAG) !in current) {
                manager.cancel(tag, notice.id)
            }
        }
    }

    @SuppressLint("MissingPermission")
    fun show(binding: String, notice: FieldNotice, refresh: Boolean = false, expiresAt: Long? = null): Boolean {
        if ((!refresh && foreground) || !allowed()) return false
        createChannels()
        val channel = when (notice.kind) {
            FieldNoticeKind.RETURN -> "field-returns"
            FieldNoticeKind.ASSIGNMENTS -> "field-assignments"
            FieldNoticeKind.UPDATE -> "field-updates"
        }
        if (manager.getNotificationChannel(channel)?.importance == NotificationManager.IMPORTANCE_NONE) return false
        val title = when (notice.kind) {
            FieldNoticeKind.RETURN -> "Отчёт на доработке"
            FieldNoticeKind.ASSIGNMENTS -> "Появились новые задания"
            FieldNoticeKind.UPDATE -> if (notice.requiredUpdate) "Обновите приложение для отправки отчётов"
                else "Доступно обновление приложения"
        }
        val tag = NOTICE_TAG + notice.token
        if (refresh) {
            val visible = manager.activeNotifications.firstOrNull { it.tag == tag } ?: return false
            if (visible.notification.extras.getCharSequence(Notification.EXTRA_TITLE)?.toString() == title &&
                visible.notification.extras.getLong(NOTICE_EXPIRY) == (expiresAt ?: 0L)) return false
        }
        val open = Intent(context, EntryActivity::class.java)
            .setAction(NOTICE_ACTION).setData(Uri.fromParts("bhs-local-notice", notice.token, null))
            .addFlags(Intent.FLAG_ACTIVITY_CLEAR_TOP or Intent.FLAG_ACTIVITY_SINGLE_TOP)
        val route = PendingIntent.getActivity(context, 0, open, PendingIntent.FLAG_IMMUTABLE)
        val alert = NotificationCompat.Builder(context, channel)
            .setSmallIcon(android.R.drawable.ic_dialog_info)
            .setContentTitle(title)
            .setContentIntent(route)
            .setVisibility(NotificationCompat.VISIBILITY_PRIVATE)
            .setOnlyAlertOnce(true)
            .setAutoCancel(true)
            .setTimeoutAfter(expiresAt?.let { (it - System.currentTimeMillis()).coerceAtLeast(1L) } ?: 0L)
            .addExtras(Bundle().apply {
                putString(NOTICE_SCOPE, scope(binding))
                expiresAt?.let { putLong(NOTICE_EXPIRY, it) }
                notice.targetVersion?.let { putInt(NOTICE_TARGET_BUILD, it) }
            })
            .build()
        return try {
            manager.notify(tag, 1, alert)
            true
        } catch (_: SecurityException) {
            // Permission may be revoked after checking it and before posting.
            false
        }
    }

    private fun scope(binding: String) = UUID.nameUUIDFromBytes(binding.encodeToByteArray()).toString()

    companion object {
        @Volatile var foreground = false

        fun token(intent: Intent): String? = intent.data?.schemeSpecificPart
            ?.takeIf { intent.action == NOTICE_ACTION && intent.data?.scheme == "bhs-local-notice" &&
                runCatching { UUID.fromString(it).toString() == it }.getOrDefault(false) }
    }
}

internal suspend fun FieldNoticeStore.publish(
    notifications: FieldNotifications,
    kinds: Set<FieldNoticeKind>,
    active: suspend () -> Boolean,
) {
    publishChecked(kinds, Instant.now(), active, notifications)
}
