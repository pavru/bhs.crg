package ru.bimhouse.crg.field.entry

import kotlinx.serialization.json.JsonObject
import java.time.LocalDate
import java.time.format.DateTimeFormatter
import java.util.Locale

internal fun fieldExchangeMessage(
    reason: String,
    pendingReports: Int,
    local: ReportRecord? = null,
    details: JsonObject? = null,
): String = when (reason) {
    "offline" -> "Нет связи. Отчёт сохранён и уйдёт сам"
    "server-unavailable" -> "Сервер компании недоступен"
    "office-network" -> "Сервер компании недоступен. Подключитесь к офисной сети."
    "server-identity" -> "Сервер не подтвердил себя. Обратитесь к администратору"
    "device-revoked" -> "Доступ отозван"
    "client-outdated" -> "Обновите приложение, чтобы отправить $pendingReports ${reportPlural(pendingReports)}"
    "period-closed" -> {
        val through = details?.fieldText("closedThrough")?.let(LocalDate::parse)?.format(exchangeDate)
        "${if (through == null) "Период" else "Период по $through"} закрыт. Отчёт сохранён у вас — сообщите менеджеру"
    }
    "manager-report-conflict" -> {
        val date = checkNotNull(local).let { LocalDate.parse(it.date).format(exchangeDate) }
        val shift = if (local.shift == Shift.NIGHT) "ночь" else "день"
        "За $date ($shift) уже есть отчёт, введённый менеджером."
    }
    "catalog-mapping-required" -> "Выберите вид работы и номенклатуру для строк со свободным вводом."
    "report-key-taken" -> "На эту смену уже есть отчёт. Ваш ввод сохранён на телефоне."
    "version-conflict", "version-missing" -> "Отчёт изменился в офисе. Черновик сохранён на телефоне."
    "invalid-response" -> "Сервер вернул неполные данные. Отчёты сохранены на телефоне."
    "nonproject-read-unavailable" -> "Внепроектные работы не обновились. Сохранённые данные доступны на телефоне."
    "nonproject-unavailable" -> "Внепроектный отчёт сохранён на телефоне. Отправка ждёт восстановления поддержки на сервере."
    "assignment-entry-unavailable" -> "Факт сохранён на телефоне. Отправка ждёт восстановления поддержки заданий на сервере."
    "assignment-link-unconfirmed" -> "Сервер не подтвердил связь с заданием. Факт сохранён на телефоне."
    "assignment-link-invalid" -> "Сервер отклонил связь с заданием. Проверьте работу в отчёте. Факт сохранён на телефоне."
    "invalid-request" -> details?.fieldText("error") ?: "Сервер отклонил отчёт. Отчёт сохранён на телефоне."
    else -> "Сервер отклонил отчёт ($reason). Отчёт сохранён на телефоне."
}

private val exchangeDate = DateTimeFormatter.ofPattern("dd.MM", Locale.ROOT)

private fun reportPlural(count: Int): String =
    if (count % 100 in 11..14) "отчётов" else when (count % 10) {
        1 -> "отчёт"
        2, 3, 4 -> "отчёта"
        else -> "отчётов"
    }
