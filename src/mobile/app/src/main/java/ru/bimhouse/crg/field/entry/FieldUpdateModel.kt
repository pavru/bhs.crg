package ru.bimhouse.crg.field.entry

import android.app.Application
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.provider.Settings
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.core.content.FileProvider
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.viewModelScope
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import ru.bimhouse.crg.field.join.ExchangeCompatibility
import ru.bimhouse.crg.field.join.FieldBinding
import ru.bimhouse.crg.field.join.FieldHttpFailure
import ru.bimhouse.crg.field.join.FieldTransportRejected
import ru.bimhouse.crg.field.join.PendingJoin
import java.io.File
import java.io.IOException
import javax.net.ssl.SSLException

internal class FieldUpdateModel(private val application: Application) : AndroidViewModel(application) {
    private val source = FieldApkUpdate(application)
    private var target: FieldApkTarget? = null
    private var inspection: Job? = null
    private var exchangeSignal: Triple<ExchangeCompatibility?, Int?, Boolean>? = null
    private var inspectionInvalidated = false
    private var downloaded: File? = null
    private var selected: FieldApk? = null
    private var state by mutableStateOf(FieldUpdateUi())
    var launch by mutableStateOf<FieldUpdateLaunch?>(null)
        private set

    fun ui(binding: FieldBinding?, pending: PendingJoin?): FieldUpdateUi {
        val key = binding?.compatibilityIdentity() ?: pending
        return state.takeIf { key != null && target?.key == key } ?: FieldUpdateUi()
    }

    fun isCurrent(binding: FieldBinding?, pending: PendingJoin?): Boolean =
        target?.let { it.key == (binding?.compatibilityIdentity() ?: pending) } == true

    fun refresh(binding: FieldBinding?, pending: PendingJoin?, exchange: FieldCompatibilityStatus? = null) {
        val key = binding?.compatibilityIdentity() ?: pending
        if (key != target?.key) {
            inspection?.cancel()
            inspection = null
            exchangeSignal = null
            inspectionInvalidated = false
            clearDownload()
            state = FieldUpdateUi()
            target = if (key == null) null else FieldApkTarget(binding, pending)
        }
        val current = target ?: return
        val signal = exchange?.takeIf { it.state != null || it.awaitingProof }
            ?.let { Triple(it.state, it.androidReleaseVersionCode, it.awaitingProof) }
        if (signal != null && signal != exchangeSignal) {
            exchangeSignal = signal
            // Ответ о прежнем состоянии может прийти уже после проверки обмена.
            inspection?.cancel()
            inspection = null
            state = state.copy(check = null)
            inspectionInvalidated = true
        }
        if (state.busy || downloaded != null || inspection?.isActive == true) return
        inspectionInvalidated = false
        inspection = viewModelScope.launch {
            try {
                val checked = withContext(Dispatchers.IO) { source.inspect(current) }
                if (target === current) state = FieldUpdateUi(checked, installed = source.installed)
            } catch (error: CancellationException) {
                throw error
            } catch (error: Exception) {
                ensureActive()
                if (target === current) state = FieldUpdateUi(message = error.updateMessage())
            }
        }
    }

    fun download() {
        val current = target ?: return
        val apk = state.check?.apk ?: return
        if (state.busy || downloaded != null) return
        inspection?.cancel()
        runUpdate(current) {
            val file = withContext(Dispatchers.IO) { source.download(current, apk) }
            if (target !== current) {
                file.delete()
                return@runUpdate
            }
            downloaded = file
            selected = apk
            if (application.packageManager.canRequestPackageInstalls()) {
                prepareInstaller(current)
            } else {
                launch = FieldUpdateLaunch(Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES,
                    Uri.parse("package:${application.packageName}")), permissions = true)
            }
        }
    }

    fun returnedFromPermission() {
        val current = target ?: return
        if (downloaded == null) return
        if (!application.packageManager.canRequestPackageInstalls()) {
            clearDownload()
            state = state.copy(message = "Установка из этого источника не разрешена.", actionFailed = true)
            refreshInvalidatedInspection()
            return
        }
        runUpdate(current) { prepareInstaller(current) }
    }

    fun returnedFromInstaller() {
        val current = target
        clearDownload()
        if (current != null) refresh(current.binding, current.pending)
    }

    fun consumeLaunch(event: FieldUpdateLaunch) {
        if (launch === event) launch = null
    }

    fun installerUnavailable() {
        clearDownload()
        state = state.copy(message = "Не удалось открыть установщик Android.", actionFailed = true)
        refreshInvalidatedInspection()
    }

    private suspend fun prepareInstaller(current: FieldApkTarget) {
        val apk = selected ?: return
        val file = downloaded ?: return
        withContext(Dispatchers.IO) { source.verifyForInstaller(current, apk, file) }
        if (target !== current || downloaded != file) return
        val content = FileProvider.getUriForFile(application, "${application.packageName}.updates", file)
        val intent = Intent(Intent.ACTION_VIEW).apply {
            setDataAndType(content, ru.bimhouse.crg.field.join.APK_MIME)
            addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
        }
        val systemInstaller = application.packageManager.queryIntentActivities(intent,
            PackageManager.MATCH_DEFAULT_ONLY or PackageManager.MATCH_SYSTEM_ONLY)
            .firstOrNull { it.activityInfo.exported }?.activityInfo
            ?: throw IOException("APK: системный установщик недоступен.")
        intent.setClassName(systemInstaller.packageName, systemInstaller.name)
        launch = FieldUpdateLaunch(intent, permissions = false)
    }

    private fun runUpdate(current: FieldApkTarget, action: suspend () -> Unit) {
        state = state.copy(busy = true, message = null, actionFailed = false)
        viewModelScope.launch {
            try {
                action()
            } catch (error: CancellationException) {
                throw error
            } catch (error: Exception) {
                if (target === current) {
                    clearDownload()
                    state = state.copy(check = state.check?.copy(apk = null), message = error.updateMessage(), actionFailed = true)
                }
            } finally {
                if (target === current) {
                    state = state.copy(busy = false)
                    refreshInvalidatedInspection()
                }
            }
        }
    }

    private fun refreshInvalidatedInspection() {
        if (inspectionInvalidated) target?.let { refresh(it.binding, it.pending) }
    }

    private fun clearDownload() {
        downloaded?.delete()
        downloaded = null
        selected = null
        launch = null
    }

    override fun onCleared() {
        clearDownload()
    }
}

internal data class FieldUpdateLaunch(val intent: Intent, val permissions: Boolean)

internal data class FieldUpdateUi(
    val check: FieldApkCheck? = null,
    val installed: Int = 0,
    val busy: Boolean = false,
    val message: String? = null,
    val actionFailed: Boolean = false,
)

private fun Exception.updateMessage(): String = when {
    this is FieldTransportRejected || this is SSLException -> "Не удалось подтвердить адрес или сертификат сервера."
    this is FieldHttpFailure && status in setOf(401, 403) -> "Сервер отклонил проверку доступа."
    this is FieldHttpFailure && status == 429 -> "Сервер просит повторить проверку позже."
    this is FieldHttpFailure -> "Сведения о совместимости недоступны."
    this is IOException -> message?.takeIf { it.startsWith("APK") || it.startsWith("Контрольная сумма")
        || it.startsWith("Подходящий APK") || it.startsWith("Пакет, версия") }
        ?: "Не удалось проверить обновление. Проверьте сеть и повторите."
    else -> "Не удалось прочитать сведения об обновлении."
}
