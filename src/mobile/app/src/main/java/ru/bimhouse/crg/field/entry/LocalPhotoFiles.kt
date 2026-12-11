package ru.bimhouse.crg.field.entry

import android.content.Context
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.net.Uri
import androidx.exifinterface.media.ExifInterface
import java.io.File
import java.io.IOException
import java.util.UUID

internal class LocalPhotoFiles(context: Context, owner: ReportOwner) {
    private val resolver = context.contentResolver
    private val directory = File(context.filesDir, "report-photos/${owner.databaseName()}")

    fun photo(id: String): File = File(directory, "${UUID.fromString(id)}.jpg")

    fun availableForUpload(id: String): Boolean = photo(id).let { it.isFile && it.canRead() && it.length() > 0 }

    fun import(id: String, input: Uri, maxBytes: Long): File {
        if (!directory.isDirectory && !directory.mkdirs()) throw IOException("Не удалось открыть хранилище снимков.")
        val target = photo(id)
        val staging = File.createTempFile("photo-", ".tmp", directory)
        try {
            val bounds = BitmapFactory.Options().apply { inJustDecodeBounds = true }
            open(input).use { BitmapFactory.decodeStream(it, null, bounds) }
            val side = maxOf(bounds.outWidth, bounds.outHeight)
            if (side <= 0) throw IOException("Не удалось прочитать снимок.")
            val options = BitmapFactory.Options().apply {
                inSampleSize = Integer.highestOneBit((side / MAX_SIDE).coerceAtLeast(1))
            }
            val decoded = open(input).use { BitmapFactory.decodeStream(it, null, options) }
                ?: throw IOException("Не удалось прочитать снимок.")
            val scale = minOf(1.0, MAX_SIDE.toDouble() / maxOf(decoded.width, decoded.height))
            val bitmap = Bitmap.createScaledBitmap(decoded, (decoded.width * scale).toInt().coerceAtLeast(1),
                (decoded.height * scale).toInt().coerceAtLeast(1), true)
            try {
                val exif = open(input).use { source ->
                    runCatching { ExifInterface(source) }.getOrNull()
                }
                for (quality in listOf(88, 75, 60, 45, 30, 15, 5)) {
                    staging.outputStream().use { output ->
                        if (!bitmap.compress(Bitmap.CompressFormat.JPEG, quality, output)) {
                            throw IOException("Не удалось сжать снимок.")
                        }
                    }
                    if (exif != null) copyExif(exif, staging)
                    if (staging.length() <= maxBytes) {
                        if (!staging.renameTo(target)) throw IOException("Не удалось сохранить снимок.")
                        return target
                    }
                }
                throw IOException("Снимок после сжатия превышает предел размера компании.")
            } finally {
                if (bitmap !== decoded) bitmap.recycle()
                decoded.recycle()
            }
        } finally {
            staging.delete()
        }
    }

    private fun open(uri: Uri) = resolver.openInputStream(uri) ?: throw IOException("Снимок недоступен.")

    private fun copyExif(source: ExifInterface, target: File) {
        val output = ExifInterface(target.absolutePath)
        for (tag in preservedTags) source.getAttribute(tag)?.let { output.setAttribute(tag, it) }
        output.saveAttributes()
    }

    private companion object {
        const val MAX_SIDE = 2400
        val preservedTags = listOf(ExifInterface.TAG_ORIENTATION, ExifInterface.TAG_DATETIME,
            ExifInterface.TAG_DATETIME_ORIGINAL, ExifInterface.TAG_DATETIME_DIGITIZED,
            ExifInterface.TAG_GPS_LATITUDE, ExifInterface.TAG_GPS_LATITUDE_REF,
            ExifInterface.TAG_GPS_LONGITUDE, ExifInterface.TAG_GPS_LONGITUDE_REF,
            ExifInterface.TAG_GPS_ALTITUDE, ExifInterface.TAG_GPS_ALTITUDE_REF,
            ExifInterface.TAG_GPS_DATESTAMP, ExifInterface.TAG_GPS_TIMESTAMP, "OffsetTimeOriginal")
    }
}
