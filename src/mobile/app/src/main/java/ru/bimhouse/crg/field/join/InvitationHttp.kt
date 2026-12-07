package ru.bimhouse.crg.field.join

import java.io.BufferedInputStream
import java.io.ByteArrayOutputStream
import java.io.EOFException
import java.io.File
import java.io.IOException
import java.io.OutputStream
import java.net.InetSocketAddress
import java.net.Proxy
import java.net.Socket
import java.net.URI
import java.util.Locale

/** Только явный HTTP-origin активного приглашения. Платформенные HTTP-клиенты остаются закрыты. */
internal class InvitationHttp(private val allowedOrigin: FieldOrigin) {
    init {
        require(allowedOrigin.uri.scheme == "http")
    }

    fun request(
        endpoint: URI,
        body: ByteArray?,
        limit: Int,
        accessToken: String?,
        method: String = if (body == null) "GET" else "POST",
        version: String? = null,
        versionCode: Int? = null,
        file: File? = null,
        download: File? = null,
    ): FieldReply {
        if (endpoint.scheme != "http" || endpoint.rawFragment != null ||
            FieldOrigin.parse(endpoint.resolve("/").toString()) != allowedOrigin
        ) throw FieldTransportRejected("Открытое соединение разрешено только по адресу приглашения.")
        require(accessToken == null || accessToken.matches(bearerToken))
        val origin = allowedOrigin.uri
        val port = origin.port.takeIf { it != -1 } ?: 80
        val target = endpoint.toASCIIString().removePrefix(allowedOrigin.address)
        require(target.startsWith("/"))
        val headers = buildString {
            append("$method $target HTTP/1.1\r\n")
            append("Host: ${origin.rawAuthority}\r\nConnection: close\r\nAccept-Encoding: identity\r\n")
            if (accessToken != null) append("Authorization: Bearer $accessToken\r\n")
            if (version != null) append("If-Match: $version\r\n")
            if (versionCode != null) append("X-Field-Version-Code: $versionCode\r\n")
            if (body != null) append("Content-Type: application/json\r\nContent-Length: ${body.size}\r\n")
            if (file != null) append("Content-Type: image/jpeg\r\nContent-Length: ${file.length()}\r\n")
            append("\r\n")
        }
        return Socket(Proxy.NO_PROXY).use { socket ->
            socket.connect(InetSocketAddress(origin.host.removeSurrounding("[", "]"), port), 10_000)
            socket.soTimeout = 10_000
            val output = socket.getOutputStream()
            output.write(headers.toByteArray(Charsets.US_ASCII))
            if (body != null) output.write(body)
            if (file != null) file.inputStream().use { it.copyTo(output) }
            output.flush()
            HttpResponse(BufferedInputStream(socket.getInputStream())).read(limit, method, download)
        }
    }

    private companion object {
        val bearerToken = Regex("[A-Za-z0-9_-]{1,256}")
    }
}

private class HttpResponse(private val input: BufferedInputStream) {
    private var headerBudget = 16 * 1024

    fun read(limit: Int, method: String, download: File?): FieldReply {
        val status = statusLine.matchEntire(line())?.groupValues?.get(1)?.toInt()
            ?: throw IOException("Некорректный статус HTTP.")
        if (status < 200) throw IOException("Неожиданный промежуточный ответ HTTP.")
        val headers = readHeaders()
        val location = headers["location"]?.singleOrNull()
        val type = headers["content-type"]?.singleOrNull()
        val body = if (method == "HEAD" || status in 300..399 || status == 204 || status == 205) {
            byteArrayOf()
        } else if (download != null) {
            if (status == 200 && isApk(type)) download.outputStream().use { readBody(headers, limit, it) }
            byteArrayOf()
        } else {
            val memory = ByteArrayOutputStream()
            readBody(headers, limit, memory)
            memory.toByteArray()
        }
        return FieldReply(status, location, body, type)
    }

    private fun readHeaders(): Map<String, List<String>> {
        val headers = mutableMapOf<String, MutableList<String>>()
        while (true) {
            val line = line()
            if (line.isEmpty()) return headers
            val name = line.substringBefore(":")
            if (name.length == line.length || !name.matches(headerName)) throw IOException("Некорректный заголовок HTTP.")
            headers.getOrPut(name.lowercase(Locale.ROOT)) { mutableListOf() }.add(line.substringAfter(":").trim())
        }
    }

    private fun readBody(headers: Map<String, List<String>>, limit: Int, out: OutputStream) {
        val transfer = headers["transfer-encoding"]
        val length = headers["content-length"]
        if (transfer != null) {
            if (length != null || !transfer.singleOrNull().equals("chunked", ignoreCase = true)) {
                throw IOException("Неподдерживаемый способ передачи HTTP.")
            }
            readChunks(limit, out)
            return
        }
        if (length != null) {
            val count = length.singleOrNull()?.takeIf { it.matches(decimalCount) }?.toLongOrNull()
                ?: throw IOException("Некорректный размер ответа HTTP.")
            if (count > limit) throw IOException("Ответ сервера слишком большой.")
            copy(out, count.toInt())
        } else {
            input.copyLimited(out, limit)
        }
    }

    private fun readChunks(limit: Int, out: OutputStream) {
        var remaining = limit
        while (true) {
            val size = line().substringBefore(";").takeIf { it.matches(hexCount) }?.toLongOrNull(16)
                ?: throw IOException("Некорректный размер блока HTTP.")
            if (size == 0L) {
                readHeaders()
                return
            }
            if (size > remaining) throw IOException("Ответ сервера слишком большой.")
            copy(out, size.toInt())
            remaining -= size.toInt()
            if (input.read() != '\r'.code || input.read() != '\n'.code) throw IOException("Некорректный блок HTTP.")
        }
    }

    private fun copy(destination: OutputStream, size: Int) {
        val buffer = ByteArray(minOf(8192, size))
        var remaining = size
        while (remaining > 0) {
            val count = input.read(buffer, 0, minOf(remaining, buffer.size))
            if (count < 0) throw EOFException("Ответ HTTP оборвался.")
            destination.write(buffer, 0, count)
            remaining -= count
        }
    }

    private fun line(): String {
        val result = StringBuilder()
        while (headerBudget-- > 0) {
            val byte = input.read()
            if (byte == -1) throw EOFException("Оборвался заголовок HTTP.")
            if (byte == '\r'.code && input.read() == '\n'.code) return result.toString()
            if (byte < 32 && byte != '\t'.code) throw IOException("Некорректная строка HTTP.")
            result.append(byte.toChar())
        }
        throw IOException("Заголовки ответа HTTP слишком большие.")
    }

    private companion object {
        val statusLine = Regex("HTTP/1\\.[01] ([1-5][0-9]{2})(?:[ \\t].*)?")
        val headerName = Regex("[A-Za-z0-9!#$%&'*+.^_`|~-]+")
        val decimalCount = Regex("[0-9]+")
        val hexCount = Regex("[0-9a-fA-F]+")
    }
}
