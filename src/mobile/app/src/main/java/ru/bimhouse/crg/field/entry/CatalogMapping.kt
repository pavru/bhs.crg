package ru.bimhouse.crg.field.entry

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.unit.dp

@Composable
internal fun CatalogMapping(local: LocalReport, model: EntryModel, profile: FieldSession) {
    val id = local.report.id
    var lineId by rememberSaveable(id) { mutableStateOf<String?>(null) }
    var materialIndex by rememberSaveable(id) { mutableStateOf<Int?>(null) }
    val line = local.lines.find { it.id == lineId }
    val affected = local.lines.filter { row ->
        !row.customName.isNullOrBlank() || row.materials.any { it.nomenclatureId == null || it.originalNote != null }
    }
    if (line != null) {
        val index = materialIndex
        val choices = if (index == null) profile.works.flatMap { work ->
            if (work.variants.isEmpty()) listOf(MappingOption(work.id, work.name, null))
            else work.variants.map { MappingOption(work.id, "${work.name} · ${it.name}", it.id) }
        } else profile.materials.map { MappingOption(it.id, it.name, null) }
        MappingPicker(
            label = if (index == null) "Вид работы" else "Номенклатура",
            choices = choices,
            onDismiss = { lineId = null },
            onRefresh = model::requestExchange,
        ) { choice ->
            if (index == null) model.mapWork(id, line.id, choice.id, choice.variantId)
            else model.mapMaterial(id, line.id, index, choice.id)
            lineId = null
        }
        return
    }
    AlertDialog(
        onDismissRequest = model::closeCatalogMapping,
        title = { Text("Сопоставить перед отправкой") },
        text = {
            Column(Modifier.verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(10.dp)) {
                Text("${profile.siteName(local.report)} · ${shiftTitle(local.report)}")
                for (row in affected) {
                    HorizontalDivider()
                    Text(row.customName?.let { "Введено: «$it»" } ?: profile.lineName(row),
                        style = MaterialTheme.typography.titleSmall)
                    if (row.workTypeId == null || row.customName != null) {
                        val kind = profile.work(row.workTypeId)
                        val variant = kind?.variants?.find { it.id == row.variantId }?.name
                        OutlinedButton(onClick = { materialIndex = null; lineId = row.id }, enabled = !model.saving,
                            modifier = Modifier.testTag("catalog-work-${row.id}"),
                        ) {
                            Text(listOfNotNull(kind?.name, variant).joinToString(" · ").ifEmpty { "Выбрать вид работы" })
                        }
                    }
                    for ((index, material) in row.materials.withIndex()) {
                        if (material.nomenclatureId != null && material.originalNote == null) continue
                        material.originalNote.orEmpty().ifBlank { material.note.orEmpty() }.takeIf(String::isNotBlank)?.let {
                            Text("Введено: «$it»")
                        }
                        OutlinedButton(onClick = { materialIndex = index; lineId = row.id }, enabled = !model.saving,
                            modifier = Modifier.testTag("catalog-material-${row.id}-$index"),
                        ) {
                            Text(profile.materials.find { it.id == material.nomenclatureId }?.name ?: "Выбрать номенклатуру")
                        }
                    }
                }
                if (profile.works.isEmpty() || profile.materials.isEmpty()) {
                    TextButton(onClick = model::requestExchange) { Text("Обновить справочники") }
                }
            }
        },
        confirmButton = {
            Button(
                onClick = { model.submitCatalogMapping(id) },
                enabled = !model.saving && local.lines.none(WorkLine::needsCatalogMapping),
            ) { Text("Отправить отчёт") }
        },
        dismissButton = { TextButton(onClick = model::closeCatalogMapping) { Text("Продолжить позже") } },
    )
}

/** Выбор номенклатуры для строки принятого отчёта, которую нужно отправить сразу из очереди. */
@Composable
internal fun RepairMaterialOptions(line: WorkLine, materials: List<WorkMaterial>, profile: FieldSession,
    onChange: (WorkLine) -> Unit, onRefresh: () -> Unit) {
    var selecting by rememberSaveable(line.id) { mutableStateOf<Int?>(null) }
    materials.forEachIndexed { index, material ->
        val display = profile.materials.find { it.id == material.nomenclatureId }?.name
        OutlinedButton(onClick = { selecting = index }) { Text(display ?: "Выбрать номенклатуру") }
        OutlinedTextField(material.note.orEmpty(), onValueChange = { note ->
            onChange(line.copy(materials = materials.mapIndexed { i, row -> if (i == index) row.copy(note = note) else row }))
        }, label = { Text("Примечание к материалу") }, modifier = Modifier.fillMaxWidth())
        if (materials.size > 1 || material.nomenclatureId == null) {
            TextButton(onClick = { onChange(line.copy(materials = materials.filterIndexed { i, _ -> i != index })) }) {
                Text("Убрать материал")
            }
        }
    }
    selecting?.let { index ->
        MappingPicker("Номенклатура", profile.materials.map { MappingOption(it.id, it.name, null) },
            onDismiss = { selecting = null }, onRefresh = onRefresh) { selected ->
            val rows = if (index == materials.size) materials + WorkMaterial(selected.id, null) else
                materials.mapIndexed { i, row -> if (i == index) row.copy(nomenclatureId = selected.id) else row }
            onChange(line.copy(materials = rows))
            selecting = null
        }
    }
    if (materials.any { it.nomenclatureId != null }) TextButton(onClick = { selecting = materials.size }) {
        Text("Добавить материал")
    }
}

private data class MappingOption(val id: String, val name: String, val variantId: String?)

@Composable
private fun MappingPicker(
    label: String,
    choices: List<MappingOption>,
    onDismiss: () -> Unit,
    onRefresh: () -> Unit,
    onChoose: (MappingOption) -> Unit,
) {
    var query by rememberSaveable(label) { mutableStateOf("") }
    val matches = choices.filter { it.name.contains(query.trim(), ignoreCase = true) }.sortedBy { it.name }
    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text(label) },
        text = {
            Column(Modifier.verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                OutlinedTextField(
                    query, { query = it }, singleLine = true, label = { Text("Поиск в справочнике") },
                    modifier = Modifier.fillMaxWidth(),
                )
                if (matches.isEmpty()) {
                    Text("Подходящей позиции нет в справочнике на телефоне. Черновик сохранён.")
                    TextButton(onClick = onRefresh) { Text("Обновить справочники") }
                }
                for (choice in matches.take(20)) {
                    TextButton(onClick = { onChoose(choice) }) { Text(choice.name) }
                }
                if (matches.size > 20) Text("Уточните поиск, чтобы увидеть остальные позиции.")
            }
        },
        confirmButton = { TextButton(onClick = onDismiss) { Text("Назад") } },
    )
}
