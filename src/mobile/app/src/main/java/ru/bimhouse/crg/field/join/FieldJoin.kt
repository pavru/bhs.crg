package ru.bimhouse.crg.field.join

import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json
import ru.bimhouse.crg.field.parseFieldInstant
import java.io.IOException
import java.time.LocalDate
import java.time.ZoneId
import java.time.ZoneOffset
import java.util.UUID

private val fieldJson = Json { ignoreUnknownKeys = true }

@Serializable
internal data class FieldInfo(
    val organizationName: String,
    val logoUrl: String? = null,
    val protocolVersions: List<Int>,
    val minimumSenderVersionCode: Int,
    val androidReleaseVersionCode: Int? = null,
    val instanceId: String? = null,
    val officeNetworkOnly: Boolean = false,
    val dailyAssignmentEntry: Boolean = false,
    val extraSiteAssignments: Boolean = false,
    val nonProjectReports: Boolean = false,
)

@Serializable
internal class FieldCredentials(
    val deviceId: String,
    val employeeId: String,
    val accessToken: String,
    val refreshToken: String,
    val expiresAt: String,
    val instanceId: String? = null,
) {
    val instance: UUID? get() = instanceId?.let(::instanceUuid)

    fun validate(): FieldCredentials {
        UUID.fromString(deviceId)
        UUID.fromString(employeeId)
        parseFieldInstant(expiresAt)
        require(accessToken.isNotBlank() && refreshToken.isNotBlank())
        return this
    }
}

internal data class InspectedServer(
    val origin: FieldOrigin,
    val transport: Transport,
    val keyFingerprint: String?,
    val info: FieldInfo,
    val logo: FieldLogo?,
)

internal class PendingJoin private constructor(
    val server: InspectedServer,
    private val invitationCode: String,
    private val client: FieldClient,
) {
    suspend fun freshInfo(): FieldInfo = withContext(Dispatchers.IO) {
        val verified = fieldJson.decodeFromString<FieldInfo>(client.info(server.origin).decodeToString())
        if (instanceUuid(verified.instanceId) != instanceUuid(server.info.instanceId)) {
            throw FieldTransportRejected("Сервер подключения не совпал с проверенным экземпляром.")
        }
        verified
    }

    suspend fun accept(): FieldCredentials = withContext(Dispatchers.IO) {
        if (freshInfo().compatibility(Int.MAX_VALUE) == ExchangeCompatibility.NO_COMMON_PROTOCOL) {
            throw FieldIncompatible(ExchangeCompatibility.NO_COMMON_PROTOCOL)
        }
        val body = fieldJson.encodeToString(JoinRequest(invitationCode)).encodeToByteArray()
        val credentials = decodeCredentials(client.post(server.origin, JOIN_PATH, body))
        if (credentials.instance == null || credentials.instance != instanceUuid(server.info.instanceId)) {
            throw FieldTransportRejected("Сервер подключения не совпал с проверенным экземпляром. Отчёты сохранены на телефоне.")
        }
        credentials
    }

    companion object {
        suspend fun inspect(invitation: Invitation): PendingJoin = withContext(Dispatchers.IO) {
            val client = clientFor(invitation.origin, invitation.transport, invitation.keyFingerprint)
            val (origin, response) = client.discover(invitation.origin)
            val transport = if (invitation.transport == Transport.HTTP && origin.uri.scheme == "https") {
                Transport.SYSTEM
            } else invitation.transport
            val info = fieldJson.decodeFromString<FieldInfo>(response.decodeToString())
            info.compatibility(Int.MAX_VALUE)
            if (info.organizationName.isBlank()) throw IOException("Сервер не передал название компании.")
            if (instanceUuid(info.instanceId) == null) {
                throw FieldTransportRejected("Сервер не подтвердил идентификатор экземпляра. Обновите сервер для подключения.")
            }
            val logo = if (info.logoUrl == LOGO_PATH) {
                try {
                    client.logo(origin)
                } catch (_: IOException) {
                    null
                }
            } else null
            val server = InspectedServer(origin, transport, invitation.keyFingerprint, info, logo)
            PendingJoin(server, invitation.invitationCode, clientFor(origin, transport, invitation.keyFingerprint))
        }
    }
}

internal suspend fun refreshFieldSession(
    origin: FieldOrigin,
    transport: Transport,
    fingerprint: String?,
    refreshToken: String,
): FieldCredentials = withContext(Dispatchers.IO) {
    val body = fieldJson.encodeToString(RefreshRequest(refreshToken)).encodeToByteArray()
    decodeCredentials(clientFor(origin, transport, fingerprint).post(origin, REFRESH_PATH, body))
}

internal suspend fun loadCompanyZone(binding: FieldBinding): ZoneId = withContext(Dispatchers.IO) {
    val origin = FieldOrigin.parse(binding.address)
    val client = clientFor(origin, binding.transport, binding.keyFingerprint)
    val response = client.companyMetadata(
        origin,
        binding.credentials.accessToken,
        LocalDate.now(ZoneOffset.UTC), // Дата фильтра метаданных. Дату смены определяет только полученный пояс.
    )
    val zone = fieldJson.decodeFromString<CompanyReference>(response.decodeToString()).metadata?.companyTimeZoneId
    if (zone !in ZoneId.getAvailableZoneIds()) throw IOException("Сервер не передал часовой пояс компании.")
    ZoneId.of(zone)
}

private fun clientFor(origin: FieldOrigin, transport: Transport, fingerprint: String?): FieldClient =
    FieldClient(transport, fingerprint, cleartextOrigin = origin.takeIf { transport == Transport.HTTP })

private fun decodeCredentials(bytes: ByteArray): FieldCredentials =
    fieldJson.decodeFromString<FieldCredentials>(bytes.decodeToString()).validate()

private fun instanceUuid(value: String?): UUID? {
    if (value == null) return null
    val uuid = runCatching { UUID.fromString(value) }.getOrNull() ?: return null
    return uuid.takeIf { it.toString().equals(value, ignoreCase = true) && (it.mostSignificantBits != 0L || it.leastSignificantBits != 0L) }
}

internal fun readFailureReason(bytes: ByteArray): String? =
    runCatching { fieldJson.decodeFromString<FailureBody>(bytes.decodeToString()).reason }.getOrNull()

@Serializable private data class JoinRequest(val invitationCode: String)
@Serializable private data class RefreshRequest(val refreshToken: String)
@Serializable private data class FailureBody(val reason: String)
@Serializable private data class CompanyReference(val metadata: CompanyMetadata? = null)
@Serializable private data class CompanyMetadata(val companyTimeZoneId: String? = null)
