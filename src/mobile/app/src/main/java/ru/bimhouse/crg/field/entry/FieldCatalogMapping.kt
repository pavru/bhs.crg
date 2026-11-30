package ru.bimhouse.crg.field.entry

internal fun WorkLine.needsCatalogMapping(): Boolean =
    workTypeId == null || materials.any { it.nomenclatureId == null }

internal fun WorkLine.chooseCatalogWork(kind: EntryWork, variantId: String?): WorkLine {
    require(variantId == null && kind.variants.isEmpty() || kind.variants.any { it.id == variantId })
    return copy(workTypeId = kind.id, variantId = variantId, unitId = unitId ?: kind.unitId.takeIf(String::isNotBlank))
}

internal fun WorkLine.chooseCatalogMaterial(index: Int, choice: EntryChoice): WorkLine {
    require(index in materials.indices)
    val selected = materials.mapIndexed { position, material ->
        if (position != index) material
        else material.copy(nomenclatureId = choice.id, originalNote = material.originalNote ?: material.note)
    }
    return copy(materials = selected)
}

internal fun WorkLine.reuseCatalogMapping(current: WorkLine?): WorkLine {
    if (current == null || id != current.id) return this
    val explicitlyMappedWork = workTypeId == null && !customName.isNullOrBlank() &&
        customName == current.customName && current.workTypeId != null
    return copy(
        workTypeId = if (explicitlyMappedWork) current.workTypeId else workTypeId,
        variantId = if (explicitlyMappedWork) current.variantId else variantId,
        materials = materials.mapIndexed { index, material ->
            val mapped = current.materials.getOrNull(index)
            if (material.nomenclatureId == null && mapped?.nomenclatureId != null &&
                !material.note.isNullOrBlank() && mapped.originalNote == material.note
            ) mapped else material
        },
    )
}
