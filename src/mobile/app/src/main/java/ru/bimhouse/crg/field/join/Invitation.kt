package ru.bimhouse.crg.field.join

import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json
import java.net.IDN
import java.net.URI
import java.net.URLDecoder
import java.time.Instant
import java.time.OffsetDateTime
import java.util.Base64
import java.util.Locale

internal enum class Transport(val wireValue: String, val scheme: String) {
    SYSTEM("https-system", "https"),
    PINNED("https-pinned", "https"),
    HTTP("http", "http"),
}

@ConsistentCopyVisibility
internal data class FieldOrigin private constructor(val uri: URI) {
    val address: String get() = uri.toASCIIString()

    fun endpoint(path: String): URI = uri.resolve(path)

    companion object {
        fun parse(value: String): FieldOrigin {
            val uri = URI(value.trim())
            val authority = uri.rawAuthority.orEmpty()
            require(uri.scheme?.lowercase(Locale.ROOT) in setOf("http", "https") &&
                uri.rawQuery == null && uri.rawFragment == null && uri.rawPath in setOf("", "/") &&
                authority.isNotEmpty() && '@' !in authority && '%' !in authority && !authority.endsWith(":")
            ) { "Укажите адрес сервера с протоколом, без пути и параметров." }

            val scheme = uri.scheme.lowercase(Locale.ROOT)
            val canonical = if (uri.host == null) {
                val port = authority.substringAfter(":", "").takeIf { ':' in authority }
                val host = IDN.toASCII(authority.substringBefore(":"), IDN.USE_STD3_ASCII_RULES)
                URI("$scheme://$host" + (port?.let { ":$it" } ?: ""))
            } else uri
            val host = requireNotNull(canonical.host) { "Неверное имя сервера." }.lowercase(Locale.ROOT)
            require(canonical.port in -1..65535 && canonical.port != 0)
            val defaultPort = if (scheme == "https") 443 else 80
            val port = if (canonical.port == defaultPort) -1 else canonical.port
            return FieldOrigin(URI(scheme, null, host, port, null, null, null))
        }
    }
}

internal class Invitation private constructor(
    val origin: FieldOrigin,
    val transport: Transport,
    val invitationCode: String,
    val keyFingerprint: String?,
    val expiresAt: Instant?,
) {
    fun encode(): String = json.encodeToString(InvitationWire(
        serverUrl = origin.address, transport = transport.wireValue, keyFingerprint = keyFingerprint,
        invitationCode = invitationCode, expiresAt = expiresAt?.toString(),
    ))

    companion object {
        private val json = Json { ignoreUnknownKeys = true }
        private val codePattern = Regex("[A-Za-z0-9_-]{1,256}")

        fun read(payload: String): Invitation {
            require(payload.length <= 4096) { "Слишком длинное приглашение." }
            val text = payload.trim()
            if (!text.startsWith("{")) return fromLink(URI(text))
            val wire = json.decodeFromString<InvitationWire>(payload)
            return fromFields(wire.serverUrl, wire.invitationCode, wire.transport, wire.keyFingerprint, wire.expiresAt)
        }

        private fun fromLink(uri: URI): Invitation {
            if (uri.scheme == "https" && uri.rawPath == "/m/join" &&
                uri.rawUserInfo == null && uri.rawQuery == null
            ) {
                val fields = parameters(uri.rawFragment)
                require(fields.keys.all { it == "invitationCode" || it == "expiresAt" })
                return fromFields(
                    uri.resolve("/").toString(), fields["invitationCode"].orEmpty(),
                    "https-system", expiry = fields["expiresAt"],
                )
            }
            require(uri.scheme == "bhs-crg-field" && uri.rawAuthority == "join" &&
                uri.rawPath == "" && uri.rawFragment == null
            ) { "Нужна ссылка или QR из приглашения BHS.CRG." }
            val fields = parameters(uri.rawQuery)
            require(fields.keys.all {
                it == "serverUrl" || it == "invitationCode" || it == "transport" ||
                    it == "keyFingerprint" || it == "expiresAt"
            })
            return fromFields(
                fields["serverUrl"].orEmpty(), fields["invitationCode"].orEmpty(), fields["transport"].orEmpty(),
                fields["keyFingerprint"], fields["expiresAt"],
            )
        }

        private fun parameters(query: String?): Map<String, String> {
            requireNotNull(query) { "В ссылке отсутствуют данные приглашения." }
            val fields = mutableMapOf<String, String>()
            for (field in query.split("&")) {
                val key = field.substringBefore("=")
                require("=" in field && key !in fields) { "Неверные данные ссылки приглашения." }
                fields[key] = URLDecoder.decode(field.substringAfter("="), "UTF-8")
            }
            return fields
        }

        fun fromFields(
            address: String,
            code: String,
            transport: String,
            fingerprint: String? = null,
            expiry: String? = null,
        ): Invitation {
            val mode = Transport.entries.find { it.wireValue == transport }
            requireNotNull(mode) { "Выберите режим связи из приглашения." }
            val origin = FieldOrigin.parse(address)
            require(mode.scheme == origin.uri.scheme) { "Адрес не соответствует режиму связи." }
            require(code.trim().matches(codePattern)) { "Проверьте одноразовый код." }
            val pin = fingerprint?.trim()?.takeUnless(String::isEmpty)
            if (mode == Transport.PINNED) {
                requireNotNull(pin) { "Введите отпечаток ключа из приглашения." }
                decodeFingerprint(pin)
            } else {
                require(pin == null) { "Отпечаток используется только для внутреннего сертификата." }
            }
            return Invitation(origin, mode, code.trim(), pin, expiry?.let(::parseFieldInstant))
        }

        fun decodeFingerprint(value: String): ByteArray {
            val bytes = if (value.startsWith("sha256/")) {
                runCatching { Base64.getDecoder().decode(value.substring(7)) }.getOrNull()
            } else null
            require(bytes?.size == 32) { "Нужен отпечаток ключа в формате sha256/base64." }
            return bytes
        }
    }
}

// Сервер передаёт DateTimeOffset. На старых Android Instant.parse принимает только суффикс Z.
internal fun parseFieldInstant(value: String): Instant = OffsetDateTime.parse(value).toInstant()

@Serializable
private data class InvitationWire(
    val serverUrl: String,
    val transport: String,
    val keyFingerprint: String? = null,
    val invitationCode: String,
    val expiresAt: String? = null,
)
