package ru.bimhouse.crg.field.join

import java.io.ByteArrayOutputStream
import java.io.File
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.net.Proxy
import java.net.URI
import java.security.MessageDigest
import java.security.cert.CertificateException
import java.security.cert.X509Certificate
import java.time.LocalDate
import javax.net.ssl.HttpsURLConnection
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLSocketFactory
import javax.net.ssl.TrustManager
import javax.net.ssl.X509TrustManager

internal class FieldHttpFailure(
    val status: Int,
    val reason: String?,
    val response: ByteArray = byteArrayOf(),
) : IOException("Полевой API: $status")
internal class FieldTransportRejected(message: String) : IOException(message)
internal class FieldKeyMismatch : CertificateException("Ключ сервера не совпал.")

internal class FieldClient(
    private val transport: Transport,
    fingerprint: String? = null,
    cleartextOrigin: FieldOrigin? = null,
) {
    private val socketFactory: SSLSocketFactory?
    private val cleartext: InvitationHttp?

    init {
        require((fingerprint != null) == (transport == Transport.PINNED))
        require((cleartextOrigin != null) == (transport == Transport.HTTP))
        cleartext = cleartextOrigin?.let(::InvitationHttp)
        socketFactory = fingerprint?.let {
            val trust = LeafKeyTrust(Invitation.decodeFingerprint(it))
            SSLContext.getInstance("TLS").apply {
                init(null, arrayOf<TrustManager>(trust), null)
            }.socketFactory
        }
    }

    fun discover(origin: FieldOrigin): Pair<FieldOrigin, ByteArray> {
        var address = origin
        repeat(6) {
            val endpoint = address.endpoint(INFO_PATH)
            val reply = request(endpoint, limit = JSON_LIMIT)
            if (reply.status == 200) return address to reply.body
            if (reply.status !in redirects) throw failure(reply)
            val next = infoDestination(endpoint, reply.location)
            if (transport == Transport.PINNED && next != origin) {
                throw FieldTransportRejected("Сервер с закреплённым ключом перенаправил на другой адрес.")
            }
            address = next
        }
        throw IOException("Сервер слишком много раз перенаправил запрос сведений.")
    }

    fun logo(origin: FieldOrigin): FieldLogo? {
        val reply = request(origin.endpoint(LOGO_PATH), limit = LOGO_LIMIT)
        if (reply.status != 200) return null
        val mimeType = reply.contentType?.substringBefore(';')?.trim()?.lowercase()
        if (mimeType !in logoTypes) return null
        return FieldLogo(reply.body, mimeType == "image/svg+xml")
    }

    fun info(origin: FieldOrigin): ByteArray {
        val reply = request(origin.endpoint(INFO_PATH), limit = JSON_LIMIT)
        if (reply.status in redirects) throw FieldTransportRejected("Сервер перенаправил запрос сведений.")
        if (reply.status != 200) throw failure(reply)
        return reply.body
    }

    fun apkMetadata(origin: FieldOrigin): ByteArray? {
        val reply = request(origin.endpoint("/m/android-release.json"), limit = JSON_LIMIT)
        if (reply.status == 429 || reply.status >= 500) throw failure(reply)
        return reply.body.takeIf { reply.status == 200 && mimeType(reply.contentType) == "application/json" }
    }

    fun apkAvailable(origin: FieldOrigin, path: String): Boolean {
        require(apkPath.matches(path))
        val reply = request(origin.endpoint(path), limit = 0, method = "HEAD")
        if (reply.status == 429 || reply.status >= 500) throw failure(reply)
        return reply.status == 200 && isApk(reply.contentType)
    }

    fun downloadApk(origin: FieldOrigin, path: String, destination: File) {
        require(apkPath.matches(path))
        val reply = request(origin.endpoint(path), limit = APK_LIMIT, download = destination)
        if (reply.status != 200 || !isApk(reply.contentType)) throw IOException("APK недоступен для скачивания.")
    }

    fun post(origin: FieldOrigin, path: String, body: ByteArray): ByteArray {
        require(path == JOIN_PATH || path == REFRESH_PATH)
        val reply = request(origin.endpoint(path), body, limit = JSON_LIMIT)
        if (reply.status in redirects) throw FieldTransportRejected("Сервер перенаправил запрос. Проверьте адрес подключения.")
        if (reply.status != 200) throw failure(reply)
        return reply.body
    }

    fun companyMetadata(origin: FieldOrigin, accessToken: String, date: LocalDate): ByteArray {
        val destination = origin.endpoint("/api/field/v1/references/sites?date=$date&limit=1")
        val reply = request(destination, limit = JSON_LIMIT, accessToken = accessToken)
        if (reply.status != 200) throw failure(reply)
        return reply.body
    }

    fun exchange(
        origin: FieldOrigin,
        path: String,
        accessToken: String,
        method: String = "GET",
        body: ByteArray? = null,
        version: String? = null,
        versionCode: Int? = null,
        file: File? = null,
    ): ByteArray {
        val destination = origin.endpoint(path).normalize()
        require(destination.rawPath.startsWith("/api/field/v$FIELD_PROTOCOL/") && destination.rawFragment == null &&
            destination.resolve("/") == origin.uri.resolve("/"))
        require(method in setOf("GET", "POST", "PUT") && (method == "GET") == (body == null && file == null))
        require(file == null || body == null && method == "PUT")
        val reply = request(destination, body, EXCHANGE_LIMIT, accessToken, method, version, versionCode, file)
        if (reply.status in redirects) throw FieldTransportRejected("Сервер перенаправил полевой запрос.")
        if (reply.status !in 200..299) throw failure(reply)
        return reply.body
    }

    private fun request(
        endpoint: URI,
        body: ByteArray? = null,
        limit: Int,
        accessToken: String? = null,
        method: String = if (body == null) "GET" else "POST",
        version: String? = null,
        versionCode: Int? = null,
        file: File? = null,
        download: File? = null,
    ): FieldReply {
        require(version == null || version.matches(Regex("[A-Za-z0-9_-]{1,256}")))
        require(versionCode == null || versionCode > 0)
        if (endpoint.scheme == "http") {
            val client = cleartext ?: throw FieldTransportRejected("Открытое соединение не разрешено.")
            return client.request(endpoint, body, limit, accessToken, method, version, versionCode, file, download)
        }
        require(endpoint.scheme == "https")
        val connection = endpoint.toURL().openConnection(Proxy.NO_PROXY) as HttpsURLConnection
        try {
            socketFactory?.let { connection.sslSocketFactory = it }
            connection.instanceFollowRedirects = false
            connection.useCaches = false
            connection.connectTimeout = 10_000
            connection.readTimeout = 10_000
            connection.requestMethod = method
            if (download != null) connection.setRequestProperty("Accept-Encoding", "identity")
            accessToken?.let { connection.setRequestProperty("Authorization", "Bearer $it") }
            version?.let { connection.setRequestProperty("If-Match", it) }
            versionCode?.let { connection.setRequestProperty("X-Field-Version-Code", it.toString()) }
            if (body != null) {
                connection.setRequestProperty("Content-Type", "application/json")
                connection.setFixedLengthStreamingMode(body.size)
                connection.doOutput = true
                connection.outputStream.use { it.write(body) }
            } else if (file != null) {
                connection.setRequestProperty("Content-Type", "image/jpeg")
                connection.setFixedLengthStreamingMode(file.length())
                connection.doOutput = true
                connection.outputStream.use { output -> file.inputStream().use { it.copyTo(output) } }
            }
            val status = connection.responseCode
            if (method == "HEAD" || download != null) {
                if (download != null && status == 200 && isApk(connection.contentType)) {
                    if (connection.contentLengthLong > limit) throw IOException("Ответ сервера слишком большой.")
                    download.outputStream().use { out -> connection.inputStream.use { it.copyLimited(out, limit) } }
                }
                return FieldReply(status, connection.getHeaderField("Location"), byteArrayOf(), connection.contentType)
            }
            val stream = when {
                status in 200..299 -> connection.inputStream
                status >= 400 -> connection.errorStream
                else -> null
            }
            val bytes = stream?.use { input ->
                val result = ByteArrayOutputStream()
                input.copyLimited(result, limit)
                result.toByteArray()
            } ?: byteArrayOf()
            return FieldReply(status, connection.getHeaderField("Location"), bytes, connection.contentType)
        } finally {
            connection.disconnect()
        }
    }
}

internal const val APK_MIME = "application/vnd.android.package-archive"
internal fun isApk(value: String?) = mimeType(value) == APK_MIME
private fun mimeType(value: String?) = value?.substringBefore(';')?.trim()?.lowercase()
private val apkPath = Regex("/m/apk/[a-f0-9]{64}/bhs-crg-field\\.apk")
private const val APK_LIMIT = 300 * 1024 * 1024

internal fun InputStream.copyLimited(out: OutputStream, limit: Int) {
    var remaining = limit
    val buffer = ByteArray(8192)
    while (true) {
        val count = read(buffer)
        if (count < 0) break
        if (count > remaining) throw IOException("Ответ сервера слишком большой.")
        out.write(buffer, 0, count)
        remaining -= count
    }
}

private class LeafKeyTrust(private val expected: ByteArray) : X509TrustManager {
    override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()

    override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) {
        throw CertificateException("Client certificates are unsupported")
    }

    override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) {
        val leaf = chain?.firstOrNull() ?: throw CertificateException("Missing server certificate")
        leaf.checkValidity()
        val actual = MessageDigest.getInstance("SHA-256").digest(leaf.publicKey.encoded)
        if (!MessageDigest.isEqual(expected, actual)) throw FieldKeyMismatch()
    }
}

internal data class FieldReply(val status: Int, val location: String?, val body: ByteArray, val contentType: String?)
internal class FieldLogo(val bytes: ByteArray, val svg: Boolean)

private fun failure(reply: FieldReply): FieldHttpFailure =
    FieldHttpFailure(reply.status, readFailureReason(reply.body), reply.body)

internal fun infoDestination(current: URI, location: String?): FieldOrigin {
    val next = location?.let { runCatching { current.resolve(it) }.getOrNull() }
        ?: throw IOException("Сервер не указал адрес перенаправления.")
    if (next.scheme.equals("http", ignoreCase = true)) {
        val reason = if (current.scheme == "https") "Переход с HTTPS на HTTP запрещён."
            else "HTTP-перенаправление запрещено. Проверьте адрес приглашения."
        throw FieldTransportRejected(reason)
    }
    if (!next.scheme.equals("https", ignoreCase = true) || next.rawPath != INFO_PATH ||
        next.rawQuery != null || next.rawFragment != null || next.rawUserInfo != null
    ) throw IOException("Некорректный адрес перенаправления сведений.")
    return try {
        FieldOrigin.parse(next.resolve("/").toString())
    } catch (error: Exception) {
        throw IOException("Некорректный адрес перенаправления сведений.", error)
    }
}

private val redirects = setOf(301, 302, 303, 307, 308)
private val logoTypes = setOf("image/png", "image/jpeg", "image/webp", "image/svg+xml")
internal const val INFO_PATH = "/api/field/info"
internal const val LOGO_PATH = "/api/field/info/logo"
internal const val JOIN_PATH = "/api/field/join"
internal const val REFRESH_PATH = "/api/field/refresh"
private const val JSON_LIMIT = 64 * 1024
private const val EXCHANGE_LIMIT = 8 * 1024 * 1024
private const val LOGO_LIMIT = 5 * 1024 * 1024
