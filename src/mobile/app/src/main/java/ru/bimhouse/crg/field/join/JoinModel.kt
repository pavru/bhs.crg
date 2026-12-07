package ru.bimhouse.crg.field.join

import android.app.Application
import android.os.Bundle
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.SavedStateHandle
import androidx.lifecycle.viewModelScope
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.net.SocketTimeoutException
import javax.net.ssl.SSLException

internal class JoinModel(application: Application, private val savedState: SavedStateHandle) : AndroidViewModel(application) {
    private val connection = FieldConnection(application)
    private val invitationCipher = FieldStateCipher("field-invitation.v1")
    private var incoming: (() -> Invitation)? = null
    private var waitingForDisconnect: Invitation? = null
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
                restoreInvitation()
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
        if (value.length > 4096) {
            fail("Ссылка приглашения слишком длинная.")
            return
        }
        incoming = { Invitation.read(value) }
        inspectIncoming()
    }

    private fun inspectIncoming() {
        if (busy) return
        val invitation = incoming ?: return
        incoming = null
        inspect(invitation)
    }

    fun openManual(hint: String? = null) {
        manual = true
        message = hint
    }

    fun checkManual() = inspect { Invitation.fromFields(address, code, transport.wireValue, fingerprint.takeIf { transport == Transport.PINNED }) }

    private fun inspect(invitation: () -> Invitation) = runOperation("Не удалось проверить сервер. Проверьте адрес и связь.") {
        pending = null
        waitingForDisconnect = null
        val candidate = try {
            invitation()
        } catch (_: Exception) {
            forgetInvitation()
            fail("Проверьте адрес, код и параметры приглашения.")
            return@runOperation
        }
        val switching = binding != null
        val encrypted = withContext(Dispatchers.IO) { invitationCipher.encrypt(candidate.encode()) }
        savedState[INVITATION_STATE] = Bundle().apply {
            putByteArray(ENCRYPTED_INVITATION, encrypted)
            putBoolean(WAITING_FOR_DISCONNECT, switching)
        }
        if (switching) {
            waitingForDisconnect = candidate
            changeRequested = true
            fail("Перед сменой компании отключите текущее подключение.")
            return@runOperation
        }
        pending = PendingJoin.inspect(candidate)
    }

    private suspend fun restoreInvitation() {
        val state = savedState.get<Bundle>(INVITATION_STATE) ?: return
        if (binding != null && !state.getBoolean(WAITING_FOR_DISCONNECT)) {
            forgetInvitation()
            return
        }
        try {
            val encrypted = requireNotNull(state.getByteArray(ENCRYPTED_INVITATION))
            val value = withContext(Dispatchers.IO) { invitationCipher.decrypt(encrypted) }
            if (incoming == null) incoming = { Invitation.read(value) }
            requested = true
        } catch (error: CancellationException) {
            throw error
        } catch (_: Exception) {
            forgetInvitation()
            fail("Не удалось восстановить приглашение. Откройте его из сообщения ещё раз.")
        }
    }

    private fun forgetInvitation() { savedState.remove<Bundle>(INVITATION_STATE) }

    fun goBack() {
        if (busy) return
        forgetInvitation()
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
        forgetInvitation()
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
        val waiting = waitingForDisconnect
        if (incoming == null && waiting != null) incoming = { waiting }
        waitingForDisconnect = null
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
                    "invitation-invalid" -> {
                        pending = null
                        forgetInvitation()
                        "Приглашение недействительно или уже использовано."
                    }
                    "invalid-session", "device-revoked" -> "Полевой доступ отозван. Обратитесь к менеджеру."
                    else -> fallback
                })
            } catch (error: FieldIncompatible) {
                fail(error.message ?: fallback)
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

    private companion object {
        const val INVITATION_STATE = "field-invitation"
        const val ENCRYPTED_INVITATION = "ciphertext"
        const val WAITING_FOR_DISCONNECT = "waiting-for-disconnect"
    }
}
