package ru.bimhouse.crg.field.join

import android.app.Application
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.viewModelScope
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.launch
import java.net.SocketTimeoutException
import javax.net.ssl.SSLException

internal class JoinModel(application: Application) : AndroidViewModel(application) {
    private val connection = FieldConnection(application)
    private var incoming: String? = null
    var requested by mutableStateOf(false)
        private set
    var changeRequested by mutableStateOf(false)
        private set
    var busy by mutableStateOf(true)
        private set
    var manual by mutableStateOf(false)
        private set
    var binding by mutableStateOf<FieldBinding?>(null)
        private set
    var pending by mutableStateOf<PendingJoin?>(null)
        private set
    var message by mutableStateOf<String?>(null)
        private set
    var address by mutableStateOf("")
    var code by mutableStateOf("")
    var transport by mutableStateOf(Transport.SYSTEM)
    var fingerprint by mutableStateOf("")

    init {
        viewModelScope.launch {
            try {
                binding = connection.load()
            } catch (error: CancellationException) {
                throw error
            } catch (_: Exception) {
                fail("Не удалось открыть сохранённое подключение.")
            } finally {
                busy = false
            }
            inspectIncoming()
        }
    }

    fun open() { requested = true }

    fun invitationReceived(value: String) {
        requested = true
        incoming = value.takeIf { it.length <= 4096 }
        if (incoming == null) {
            fail("Ссылка приглашения слишком длинная.")
            return
        }
        inspectIncoming()
    }

    private fun inspectIncoming() {
        if (busy) return
        if (binding != null) {
            if (incoming != null) {
                changeRequested = true
                fail("Перед сменой компании отключите текущее подключение.")
            }
            return
        }
        val payload = incoming ?: return
        incoming = null
        inspect { Invitation.read(payload) }
    }

    fun openManual(hint: String? = null) {
        manual = true
        message = hint
    }

    fun checkManual() = inspect { Invitation.fromFields(address, code, transport.wireValue, fingerprint.takeIf { transport == Transport.PINNED }) }

    private fun inspect(invitation: () -> Invitation) = runOperation("Не удалось проверить сервер. Проверьте адрес и связь.") {
        pending = null
        val candidate = try {
            invitation()
        } catch (_: Exception) {
            fail("Проверьте адрес, код и параметры приглашения.")
            return@runOperation
        }
        pending = PendingJoin.inspect(candidate)
    }

    fun goBack() {
        if (busy) return
        when {
            pending != null -> {
                pending = null
                code = ""
            }
            manual -> manual = false
            else -> requested = false
        }
        message = null
    }

    fun confirm() = runOperation("Не удалось подключиться. Проверьте связь и приглашение.") {
        val accepted = pending ?: return@runOperation
        binding = try {
            connection.connect(accepted)
        } catch (error: CancellationException) {
            throw error
        } catch (error: Exception) {
            connection.load() ?: throw error
        }
        pending = null
        code = ""
        try {
            binding = connection.finishSetup()
        } catch (error: CancellationException) {
            throw error
        } catch (_: Exception) {
            fail("Подключение сохранено. Не удалось получить часовой пояс компании.")
        }
    }

    fun finishSetup() = runOperation("Подключение сохранено. Не удалось получить часовой пояс компании.") {
        binding = connection.finishSetup()
    }

    fun disconnect() = runOperation("Не удалось отключить профиль.") {
        connection.disconnect()
        requested = true
        changeRequested = false
        binding = null
        pending = null
        manual = false
        address = ""
        code = ""
        fingerprint = ""
        transport = Transport.SYSTEM
    }

    fun profileOpened() { changeRequested = false }

    private fun fail(text: String) { message = text }

    private fun runOperation(fallback: String, action: suspend () -> Unit) {
        if (busy) return
        busy = true
        message = null
        viewModelScope.launch {
            try {
                action()
            } catch (error: CancellationException) {
                throw error
            } catch (error: FieldHttpFailure) {
                fail(when (error.reason) {
                    "invitation-invalid" -> "Приглашение недействительно или уже использовано."
                    "invalid-session", "device-revoked" -> "Полевой доступ отозван. Обратитесь к менеджеру."
                    else -> fallback
                })
            } catch (_: SSLException) {
                fail("Не удалось проверить сертификат сервера. Сверьте адрес и ключ из приглашения.")
            } catch (error: FieldTransportRejected) {
                fail(error.message ?: fallback)
            } catch (_: SocketTimeoutException) {
                fail("Сервер не ответил вовремя. Проверьте связь и повторите.")
            } catch (_: Exception) {
                fail(fallback)
            } finally {
                busy = false
            }
            inspectIncoming()
        }
    }
}
