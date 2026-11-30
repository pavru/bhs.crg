package ru.bimhouse.crg.field.entry

import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.put
import org.junit.Assert.assertEquals
import org.junit.Test

class FieldExchangeIssueTest {
    @Test
    fun mob21Phrases() {
        val report = ReportRecord(
            "id", null, "Объект", "Asia/Vladivostok", null, "Asia/Vladivostok", "2026-09-17",
            Shift.DAY, "2026-09-17T14:00:00Z", "8", null, ReportStatus.SUBMITTED, null, 1,
        )
        val details = buildJsonObject { put("closedThrough", "2026-09-30") }
        val text = mapOf(
            "offline" to "Нет связи. Отчёт сохранён и уйдёт сам",
            "server-unavailable" to "Сервер компании недоступен",
            "office-network" to "Сервер компании недоступен. Подключитесь к офисной сети.",
            "server-identity" to "Сервер не подтвердил себя. Обратитесь к администратору",
            "device-revoked" to "Доступ отозван",
            "client-outdated" to "Обновите приложение, чтобы отправить 12 отчётов",
            "period-closed" to "Период по 30.09 закрыт. Отчёт сохранён у вас — сообщите менеджеру",
            "manager-report-conflict" to "За 17.09 (день) уже есть отчёт, введённый менеджером.",
        )
        for ((reason, expected) in text) {
            assertEquals(expected, fieldExchangeMessage(reason, 12, report, details))
        }
    }

    @Test
    fun explicitMappingKeepsSourceAndCanBeReusedForAnOlderUnsentSnapshot() {
        val unmapped = WorkLine("local", customName = "Работа от монтажника", materials = listOf(WorkMaterial(null, " Кабель ")))
        val kind = EntryWork("work", "Работа", "unit", listOf(EntryChoice("variant", "Вариант")))
        val partial = unmapped.chooseCatalogWork(kind, "variant")
        assertEquals(true, partial.needsCatalogMapping())
        val complete = partial.chooseCatalogMaterial(0, EntryChoice("item", "Номенклатура"))
        val replay = unmapped.reuseCatalogMapping(complete)
        assertEquals(false, replay.needsCatalogMapping())
        assertEquals(unmapped.customName, replay.customName)
        assertEquals("variant", replay.variantId)
        assertEquals(" Кабель ", replay.materials.single().originalNote)
        assertEquals(null, unmapped.copy(materials = listOf(WorkMaterial(null, "Другое"))).reuseCatalogMapping(complete)
            .materials.single().nomenclatureId)
    }
}
