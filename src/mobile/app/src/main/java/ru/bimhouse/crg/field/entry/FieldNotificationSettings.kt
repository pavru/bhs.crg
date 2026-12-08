package ru.bimhouse.crg.field.entry

import android.Manifest
import android.content.Intent
import android.os.Build
import android.provider.Settings
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Notifications
import androidx.compose.material3.Icon
import androidx.compose.material3.ListItem
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import androidx.lifecycle.compose.LocalLifecycleOwner

@Composable
internal fun FieldNotificationSettings() {
    val context = LocalContext.current
    val notifications = remember(context) { FieldNotifications(context) }
    val screen = LocalLifecycleOwner.current
    val preferences = remember(context) { context.getSharedPreferences("field-notification-settings", 0) }
    var requested by remember { mutableStateOf(preferences.getBoolean("asked", false)) }
    var allowed by remember { mutableStateOf(notifications.allowed()) }
    DisposableEffect(screen, notifications) {
        val observer = LifecycleEventObserver { _, event ->
            if (event == Lifecycle.Event.ON_RESUME) allowed = notifications.allowed()
        }
        screen.lifecycle.addObserver(observer)
        onDispose { screen.lifecycle.removeObserver(observer) }
    }
    val permission = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { granted ->
        requested = true
        preferences.edit().putBoolean("asked", true).apply()
        allowed = granted
    }
    val ask = Build.VERSION.SDK_INT >= 33 && !allowed && !requested
    ListItem(
        headlineContent = { Text(if (ask) "Включить уведомления" else "Настройки Android") },
        overlineContent = { Text("Рабочие уведомления") },
        supportingContent = { Text(when {
            ask -> "Возвраты отчётов, задания и обновления приложения"
            allowed -> "Уведомления разрешены"
            else -> "Уведомления запрещены в Android"
        }) },
        leadingContent = { Icon(Icons.Filled.Notifications, contentDescription = null) },
        modifier = Modifier.fillMaxWidth().clickable {
            notifications.createChannels()
            if (ask) permission.launch(Manifest.permission.POST_NOTIFICATIONS)
            else context.startActivity(Intent(Settings.ACTION_APP_NOTIFICATION_SETTINGS)
                .putExtra(Settings.EXTRA_APP_PACKAGE, context.packageName))
        },
    )
}
