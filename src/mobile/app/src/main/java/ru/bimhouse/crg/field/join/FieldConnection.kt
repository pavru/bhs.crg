package ru.bimhouse.crg.field.join

import android.content.Context
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import java.io.IOException
import java.time.Instant

internal class FieldConnection(context: Context) {
    private val store = FieldBindingStore(context)
    private val changes = Mutex()
    private var unsaved: FieldBinding? = null

    suspend fun load(): FieldBinding? = withContext(Dispatchers.IO) {
        changes.withLock { readBinding() }
    }

    suspend fun connect(pending: PendingJoin): FieldBinding = withContext(Dispatchers.IO) {
        changes.withLock {
            check(readBinding() == null) { "Сначала отключитесь от текущей компании." }
            // При отмене экрана нужно завершить локальную запись уже погашенного приглашения.
            withContext(NonCancellable) {
                val server = pending.server
                save(FieldBinding(
                    server.origin.address, server.transport, server.keyFingerprint,
                    server.info.organizationName, pending.accept(),
                ))
            }
        }
    }

    suspend fun finishSetup(): FieldBinding = withContext(Dispatchers.IO) {
        changes.withLock {
            var binding = readBinding() ?: throw IOException("Сначала подключитесь к компании.")
            if (binding.companyZoneId != null) return@withLock binding
            if (!parseFieldInstant(binding.credentials.expiresAt).isAfter(Instant.now())) {
                binding = refresh(binding)
            }
            val zone = try {
                loadCompanyZone(binding)
            } catch (error: FieldHttpFailure) {
                if (error.status != 401) throw error
                binding = refresh(binding)
                loadCompanyZone(binding)
            }
            save(binding.copy(companyZoneId = zone.id))
        }
    }

    suspend fun renew(): FieldBinding = withContext(Dispatchers.IO) {
        changes.withLock {
            refresh(readBinding() ?: throw IOException("Сначала подключитесь к компании."))
        }
    }

    suspend fun disconnect() = withContext(Dispatchers.IO) {
        changes.withLock {
            store.disconnect()
            unsaved = null
        }
    }

    private fun readBinding(): FieldBinding? = unsaved?.let(::save) ?: store.load()

    private fun save(binding: FieldBinding): FieldBinding {
        unsaved = binding
        store.save(binding)
        unsaved = null
        return binding
    }

    private suspend fun refresh(binding: FieldBinding): FieldBinding = withContext(NonCancellable) {
        val old = binding.credentials
        val credentials = refreshFieldSession(
            FieldOrigin.parse(binding.address), binding.transport, binding.keyFingerprint, old.refreshToken,
        )
        if (credentials.instance == null || credentials.instance != old.instance ||
            credentials.deviceId != old.deviceId || credentials.employeeId != old.employeeId
        ) {
            throw FieldTransportRejected("Сервер вернул данные другого экземпляра, сотрудника или устройства.")
        }
        save(binding.copy(credentials = credentials))
    }
}
