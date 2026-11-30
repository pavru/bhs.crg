package ru.bimhouse.crg.field.entry

import android.Manifest
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.os.Build
import androidx.core.app.NotificationCompat
import androidx.work.CoroutineWorker
import androidx.work.ExistingPeriodicWorkPolicy
import androidx.work.PeriodicWorkRequestBuilder
import androidx.work.WorkManager
import androidx.work.WorkerParameters
import androidx.work.workDataOf
import ru.bimhouse.crg.field.join.FieldConnection
import java.time.Duration
import java.time.LocalTime
import java.time.ZoneId
import java.time.ZonedDateTime
import java.util.concurrent.TimeUnit

internal class FieldReminder(private val context: Context) {
    private val manager = WorkManager.getInstance(context)
    private val preferences = context.getSharedPreferences("field-reminders", Context.MODE_PRIVATE)

    fun time(owner: ReportOwner): LocalTime? = preferences.getString(owner.databaseName(), null)?.let(LocalTime::parse)

    fun change(profile: FieldSession, time: LocalTime?) {
        preferences.edit().putString(profile.owner.databaseName(), time?.toString()).apply()
        if (time == null) stop(profile.owner) else schedule(profile, time, ExistingPeriodicWorkPolicy.CANCEL_AND_REENQUEUE)
    }

    fun restore(profile: FieldSession) {
        time(profile.owner)?.let { schedule(profile, it, ExistingPeriodicWorkPolicy.KEEP) }
    }

    fun stop(owner: ReportOwner) {
        manager.cancelUniqueWork("${owner.databaseName()}/reminder")
    }

    private fun schedule(profile: FieldSession, time: LocalTime, policy: ExistingPeriodicWorkPolicy) {
        val key = profile.owner.databaseName()
        val now = ZonedDateTime.now(profile.companyZone)
        val today = now.toLocalDate().atTime(time).atZone(profile.companyZone)
        val next = if (today.isAfter(now)) today else now.toLocalDate().plusDays(1).atTime(time).atZone(profile.companyZone)
        manager.enqueueUniquePeriodicWork("$key/reminder", policy,
            PeriodicWorkRequestBuilder<FieldReminderWorker>(24, TimeUnit.HOURS)
                .setInitialDelay(Duration.between(now, next))
                .setInputData(workDataOf(REMINDER_OWNER to key))
                .build(),
        )
    }
}

private const val REMINDER_OWNER = "reminderOwner"
private const val CHANNEL = "report-reminder"

class FieldReminderWorker(context: Context, params: WorkerParameters) : CoroutineWorker(context, params) {
    override suspend fun doWork(): Result {
        val context = applicationContext
        val binding = FieldConnection(context).load() ?: return Result.success()
        val owner = binding.reportOwner ?: return Result.success()
        if (owner.databaseName() != inputData.getString(REMINDER_OWNER) || FieldReminder(context).time(owner) == null) {
            return Result.success()
        }
        if (Build.VERSION.SDK_INT >= 33 && context.checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) !=
            PackageManager.PERMISSION_GRANTED
        ) return Result.success()
        val zone = binding.companyZoneId?.let(ZoneId::of) ?: return Result.success()
        val now = ZonedDateTime.now(zone)
        val reports = OfflineReportStore.open(context, owner)
        val deservesReminder = try {
            reports.reports().any {
                it.report.status.keyEditable && it.report.date >= now.toLocalDate().minusDays(1).toString()
            }
        } finally {
            reports.close()
        }
        if (!deservesReminder) return Result.success()
        val manager = context.getSystemService(NotificationManager::class.java)
        manager.createNotificationChannel(NotificationChannel(CHANNEL, "Напоминание об отчёте", NotificationManager.IMPORTANCE_DEFAULT))
        val open = PendingIntent.getActivity(context, 0, Intent(context, EntryActivity::class.java),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT)
        val notification = NotificationCompat.Builder(context, CHANNEL)
            .setSmallIcon(android.R.drawable.ic_dialog_info)
            .setContentTitle(binding.organizationName)
            .setContentText("Подайте отчёт за смену")
            .setContentIntent(open)
            .setAutoCancel(true)
            .build()
        manager.notify(owner.databaseName(), 1, notification)
        return Result.success()
    }
}
