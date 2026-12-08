package ru.bimhouse.crg.field.entry

import android.Manifest
import android.content.Intent
import android.content.pm.PackageManager
import android.hardware.camera2.CameraManager
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.contract.ActivityResultContracts
import androidx.activity.viewModels
import androidx.compose.foundation.isSystemInDarkTheme
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.darkColorScheme
import androidx.compose.material3.lightColorScheme
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.compose.runtime.remember
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalConfiguration
import com.journeyapps.barcodescanner.ScanContract
import com.journeyapps.barcodescanner.ScanOptions
import kotlinx.coroutines.channels.awaitClose
import kotlinx.coroutines.flow.callbackFlow
import ru.bimhouse.crg.field.join.JoinModel
import ru.bimhouse.crg.field.join.JoinScreen

class EntryActivity : ComponentActivity() {
    private val model: EntryModel by viewModels()
    private val join: JoinModel by viewModels()
    private val updates: FieldUpdateModel by viewModels()
    private var notificationToken by mutableStateOf<String?>(null)
    private val installSource = registerForActivityResult(ActivityResultContracts.StartActivityForResult()) {
        updates.returnedFromPermission()
    }
    private val installer = registerForActivityResult(ActivityResultContracts.StartActivityForResult()) {
        updates.returnedFromInstaller()
        model.requestExchange()
    }
    private val scanner = registerForActivityResult(ScanContract()) { result ->
        result.contents?.let(join::invitationReceived)
    }
    private val cameraPermission = registerForActivityResult(ActivityResultContracts.RequestPermission()) { allowed ->
        if (allowed) launchScanner()
        else join.openManual("Камера недоступна. Используйте данные из приглашения.")
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        val connectivity = getSystemService(ConnectivityManager::class.java)
        val connection = observeConnection(connectivity)
        notificationToken = savedInstanceState?.getString("notificationToken")
        if (savedInstanceState == null) receiveEntryIntent(intent)
        setContent {
            val online by connection.collectAsState(initial = false)
            MaterialTheme(colorScheme = if (isSystemInDarkTheme()) nightColors else dayColors) {
                val binding = join.binding
                val pending = join.pending
                val ready = binding?.takeIf { it.companyZoneId != null && it.reportOwner != null }
                val gate = remember(ready?.compatibilityIdentity()) {
                    ready?.let { FieldCompatibilityGate.forBinding(applicationContext, it, installedFieldVersion()) }
                }
                val compatibility = gate?.status?.collectAsState()?.value
                val update = updates.ui(binding, pending)
                val owner = model.session?.owner
                val retry = { updates.refresh(join.binding, join.pending) }
                LaunchedEffect(binding?.compatibilityIdentity(), pending, online, compatibility?.awaitingProof,
                    compatibility?.state, compatibility?.androidReleaseVersionCode) {
                    if (online || binding == null && pending == null) updates.refresh(binding, pending, compatibility)
                }
                LaunchedEffect(updates.launch) {
                    val event = updates.launch ?: return@LaunchedEffect
                    updates.consumeLaunch(event)
                    if (!updates.isCurrent(join.binding, join.pending)) {
                        updates.returnedFromInstaller()
                        return@LaunchedEffect
                    }
                    try {
                        if (event.permissions) installSource.launch(event.intent) else installer.launch(event.intent)
                    } catch (_: RuntimeException) {
                        updates.installerUnavailable()
                    }
                }
                LaunchedEffect(ready) {
                    val current = ru.bimhouse.crg.field.join.FieldConnection(applicationContext).load()
                    val notifications = FieldNotifications(applicationContext)
                    notifications.cancelOtherScopes(current?.compatibilityIdentity())
                    current?.let { notifications.cancelInstalledUpdate(it.compatibilityIdentity(), installedFieldVersion()) }
                    model.applyBinding(ready)
                }
                val splitReports = LocalConfiguration.current.usesSplitFieldReports()
                val navigationBusy = model.notificationNavigationBusy(splitReports)
                LaunchedEffect(notificationToken, ready?.compatibilityIdentity(), owner, navigationBusy, model.loading, splitReports) {
                    val token = notificationToken ?: return@LaunchedEffect
                    if (model.loading || navigationBusy || ready == null || owner != ready.reportOwner)
                        return@LaunchedEffect
                    val navigation = model.openNotification(ready, token, splitReports)
                    if (navigation == FieldNoticeNavigation.DEFERRED) return@LaunchedEffect
                    notificationToken = null
                    if (navigation == FieldNoticeNavigation.CHECK_UPDATE) retry()
                }
                LaunchedEffect(ready?.reportOwner, online) {
                    if (ready != null && online) model.requestExchange()
                }
                LaunchedEffect(join.changeRequested, owner, ready) {
                    if (join.changeRequested && ready != null && owner == ready.reportOwner) {
                        model.navigate(EntryPage.PROFILE)
                        join.profileOpened()
                    }
                }
                when {
                    ready != null && owner == ready.reportOwner -> FieldEntry(model, online, join, ready,
                        update, compatibility, updates::download, retry)
                    join.requested || binding != null || (owner == null && !model.loading) ->
                        JoinScreen(join, ::scanInvitation, model.message.takeIf { binding != null }, update,
                            online, installedFieldVersion(), updates::download, retry, compatibility)
                    else -> FieldEntry(model, online, join, null)
                }
            }
        }
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        receiveEntryIntent(intent)
    }

    override fun onStart() {
        super.onStart()
        FieldNotifications.foreground = true
    }

    override fun onStop() {
        FieldNotifications.foreground = false
        super.onStop()
    }

    override fun onSaveInstanceState(outState: Bundle) {
        outState.putString("notificationToken", notificationToken)
        super.onSaveInstanceState(outState)
    }

    override fun onResume() {
        super.onResume()
        model.requestExchange()
        updates.refresh(join.binding, join.pending)
    }

    private fun receiveEntryIntent(intent: Intent) {
        if (intent.action == Intent.ACTION_VIEW) intent.dataString?.let(join::invitationReceived)
        else FieldNotifications.token(intent)?.let { notificationToken = it }
    }

    private fun scanInvitation() {
        val hasCamera = packageManager.hasSystemFeature(PackageManager.FEATURE_CAMERA_ANY) &&
            runCatching { getSystemService(CameraManager::class.java)?.cameraIdList?.isNotEmpty() == true }
                .getOrDefault(false)
        when {
            !hasCamera ->
                join.openManual("Камера недоступна. Используйте данные из приглашения.")
            checkSelfPermission(Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED -> launchScanner()
            else -> cameraPermission.launch(Manifest.permission.CAMERA)
        }
    }

    private fun launchScanner() {
        scanner.launch(ScanOptions().apply {
            setDesiredBarcodeFormats(ScanOptions.QR_CODE)
            setPrompt("Наведите камеру на QR приглашения")
            setBeepEnabled(false)
            setOrientationLocked(false)
        })
    }
}

private fun observeConnection(manager: ConnectivityManager) = callbackFlow {
    fun update() {
        trySend(manager.activeNetwork != null)
    }
    val callback = object : ConnectivityManager.NetworkCallback() {
        override fun onAvailable(network: Network) = update()
        override fun onLost(network: Network) = update()
        override fun onCapabilitiesChanged(network: Network, caps: NetworkCapabilities) = update()
    }
    manager.registerDefaultNetworkCallback(callback)
    update()
    awaitClose { manager.unregisterNetworkCallback(callback) }
}

// Роли из текущей темы BHS.CRG UI. Статусы и действия используют те же роли в обеих темах.
private val dayColors = lightColorScheme(
    primary = Color(0xFF1D5FB0), onPrimary = Color.White,
    primaryContainer = Color(0xFFD6E3FF), onPrimaryContainer = Color(0xFF0B305E),
    secondaryContainer = Color(0xFFD9E3F9), onSecondaryContainer = Color(0xFF192334),
    surface = Color(0xFFF9F9FF), onSurface = Color(0xFF191C20),
    surfaceContainer = Color(0xFFEDEDF4), surfaceContainerLow = Color(0xFFF3F3FA),
    onSurfaceVariant = Color(0xFF44474E), outline = Color(0xFF74777F), outlineVariant = Color(0xFFC4C6CF),
)

private val nightColors = darkColorScheme(
    primary = Color(0xFFA9C7FF), onPrimary = Color(0xFF0B305E),
    primaryContainer = Color(0xFF264777), onPrimaryContainer = Color(0xFFD6E3FF),
    secondaryContainer = Color(0xFF3E4758), onSecondaryContainer = Color(0xFFD9E3F9),
    surface = Color(0xFF111318), onSurface = Color(0xFFE2E2E9),
    surfaceContainer = Color(0xFF1D2024), surfaceContainerLow = Color(0xFF191C20),
    onSurfaceVariant = Color(0xFFC4C6CF), outline = Color(0xFF8E9099), outlineVariant = Color(0xFF44474E),
)
