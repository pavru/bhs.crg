package ru.bimhouse.crg.field.join

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.AtomicFile
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json
import ru.bimhouse.crg.field.entry.ReportOwner
import java.io.File
import java.io.FileNotFoundException
import java.io.IOException
import java.security.KeyStore
import java.util.UUID
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

@Serializable
internal data class FieldBinding(
    val address: String,
    val transport: Transport,
    val keyFingerprint: String?,
    val organizationName: String,
    val credentials: FieldCredentials,
    val companyZoneId: String? = null,
    val officeNetworkOnly: Boolean = false,
) {
    val reportOwner: ReportOwner?
        get() = credentials.instance?.let { ReportOwner(it.toString(), UUID.fromString(credentials.employeeId)) }
}

/** Хранит активную сессию отдельно от отчётов и очередей Room. */
internal class FieldBindingStore(context: Context) {
    private val file = AtomicFile(File(context.noBackupFilesDir, "field-binding.v1"))
    private val json = Json { ignoreUnknownKeys = true }
    private val cipher = FieldStateCipher("field-binding.v1")

    fun load(): FieldBinding? {
        val bytes = try {
            file.readFully()
        } catch (error: FileNotFoundException) {
            if (file.baseFile.exists()) throw error
            return null
        }
        return json.decodeFromString<FieldBinding>(cipher.decrypt(bytes)).also {
            require(FieldOrigin.parse(it.address).uri.scheme == it.transport.scheme)
            it.credentials.validate()
        }
    }

    fun save(binding: FieldBinding) {
        val encrypted = cipher.encrypt(json.encodeToString(binding))
        val output = file.startWrite()
        try {
            output.write(encrypted)
            file.finishWrite(output)
        } catch (error: Exception) {
            file.failWrite(output)
            throw error
        }
    }

    fun disconnect() {
        file.delete()
        try {
            file.openRead().close()
        } catch (error: FileNotFoundException) {
            if (file.baseFile.exists()) throw error
            return
        }
        throw IOException("Не удалось удалить активную привязку.")
    }
}

internal class FieldStateCipher(private val alias: String) {
    fun encrypt(value: String): ByteArray {
        val cipher = Cipher.getInstance(CIPHER)
        cipher.init(Cipher.ENCRYPT_MODE, key(create = true))
        check(cipher.iv.size == NONCE_SIZE)
        return (cipher.iv + cipher.doFinal(value.encodeToByteArray())).also { require(it.size <= MAX_SIZE) }
    }

    fun decrypt(bytes: ByteArray): String {
        if (bytes.size !in (NONCE_SIZE + 17)..MAX_SIZE) throw IOException("Повреждены данные подключения.")
        val cipher = Cipher.getInstance(CIPHER)
        cipher.init(Cipher.DECRYPT_MODE, key(create = false), GCMParameterSpec(128, bytes, 0, NONCE_SIZE))
        return cipher.doFinal(bytes, NONCE_SIZE, bytes.size - NONCE_SIZE).decodeToString()
    }

    private fun key(create: Boolean): SecretKey {
        val store = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        (store.getKey(alias, null) as? SecretKey)?.let { return it }
        if (!create) throw IOException("Ключ подключения недоступен.")
        val generator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore")
        val parameters = KeyGenParameterSpec.Builder(
            alias,
            KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT,
        ).setBlockModes(KeyProperties.BLOCK_MODE_GCM)
            .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
            .setKeySize(256)
            .build()
        generator.init(parameters)
        return generator.generateKey()
    }

    private companion object {
        const val CIPHER = "AES/GCM/NoPadding"
        const val NONCE_SIZE = 12
        const val MAX_SIZE = 64 * 1024
    }
}
