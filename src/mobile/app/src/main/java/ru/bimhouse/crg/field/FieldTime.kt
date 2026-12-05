package ru.bimhouse.crg.field

import java.time.Instant
import java.time.OffsetDateTime

// Сервер передаёт DateTimeOffset. Instant.parse на старых Android требует суффикс Z.
internal fun parseFieldInstant(value: String): Instant = OffsetDateTime.parse(value).toInstant()
