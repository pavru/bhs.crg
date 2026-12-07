package ru.bimhouse.crg.field.join

import kotlinx.serialization.Serializable
import java.io.IOException

internal const val FIELD_PROTOCOL = 1
internal val FIELD_PROTOCOLS = setOf(FIELD_PROTOCOL)

@Serializable
internal enum class ExchangeCompatibility { COMPATIBLE, BELOW_MINIMUM, NO_COMMON_PROTOCOL }

internal fun FieldInfo.compatibility(installedVersionCode: Int, supported: Set<Int> = FIELD_PROTOCOLS): ExchangeCompatibility {
    if (protocolVersions.isEmpty() || protocolVersions.any { it <= 0 } || minimumSenderVersionCode <= 0) {
        throw IOException("Сервер не подтвердил правила совместимости.")
    }
    return when {
        protocolVersions.none { it in supported } -> ExchangeCompatibility.NO_COMMON_PROTOCOL
        installedVersionCode < minimumSenderVersionCode -> ExchangeCompatibility.BELOW_MINIMUM
        else -> ExchangeCompatibility.COMPATIBLE
    }
}

internal class FieldIncompatible(val state: ExchangeCompatibility) : IOException(
    when (state) {
        ExchangeCompatibility.NO_COMMON_PROTOCOL -> "Сервер не поддерживает полевой протокол этого приложения."
        ExchangeCompatibility.BELOW_MINIMUM -> "Для отправки нужно обновить приложение."
        ExchangeCompatibility.COMPATIBLE -> "Отправка ожидает подтверждения совместимости."
    },
)
