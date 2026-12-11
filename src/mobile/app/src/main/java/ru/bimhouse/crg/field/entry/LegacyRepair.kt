package ru.bimhouse.crg.field.entry

internal data class LegacyRepairChange(val lineId: String, val field: LegacyRepairField)

internal enum class LegacyRepairField(val label: String) {
    ROW("Строка"), WORK("Вид работы, объём, раздел и задание"), VOLUME("Объём"),
    PLACE("Место"), COMMENT("Комментарий"), CREW("Бригада"), MATERIALS("Материалы"), PHOTOS("Добавить фото");

    fun apply(office: WorkLine, phone: WorkLine): WorkLine = when (this) {
        ROW -> phone
        WORK -> office.copy(workTypeId = phone.workTypeId, variantId = phone.variantId, unitId = phone.unitId,
            volume = phone.volume, sectionId = phone.sectionId, customName = phone.customName,
            dailyAssignmentId = phone.dailyAssignmentId, assignmentScheduleWorkId = phone.assignmentScheduleWorkId,
            assignmentProof = phone.assignmentProof, assignmentName = phone.assignmentName)
        VOLUME -> office.copy(volume = phone.volume)
        PLACE -> office.copy(location = phone.location)
        COMMENT -> office.copy(comment = phone.comment)
        CREW -> office.copy(isCrew = phone.isCrew, crewRole = phone.crewRole, participants = phone.participants)
        MATERIALS -> office.copy(materials = phone.materials)
        PHOTOS -> office.copy(photos = (office.photos + phone.photos).distinctBy { it.id })
    }
}

internal fun legacyRepairChanges(local: List<WorkLine>, remote: List<WorkLine>): List<LegacyRepairChange> {
    val phone = local.associateBy { it.id }
    val office = remote.associateBy { it.id }
    return (office.keys + phone.keys).flatMap { id ->
        val mine = phone[id]
        val server = office[id]
        val fields = if (mine == null || server == null) listOf(LegacyRepairField.ROW) else {
            // Объём можно перенести отдельно, когда вид, единица и уровень совпадают.
            val sameWork = mine.copy(volume = server.volume).let { LegacyRepairField.WORK.apply(server, it) } == server
            LegacyRepairField.entries.filter { field ->
                field != LegacyRepairField.ROW &&
                    (if (sameWork) field != LegacyRepairField.WORK else field != LegacyRepairField.VOLUME) &&
                    field.apply(server, mine) != server
            }
        }
        fields.map { LegacyRepairChange(id, it) }
    }
}

internal fun applyLegacyRepairChanges(review: RepairReview, selected: Set<LegacyRepairChange>): List<WorkLine> {
    if (selected.isEmpty()) return review.merged
    val phone = review.local.associateBy { it.id }
    val choices = selected.groupBy { it.lineId }
    val merged = review.merged.mapNotNull { office ->
        val fields = choices[office.id].orEmpty().map { it.field }
        val mine = phone[office.id]
        if (mine == null && LegacyRepairField.ROW in fields) null
        else if (mine == null) office
        else fields.fold(office) { line, field -> field.apply(line, mine) }
    }
    val mergedIds = review.merged.mapTo(mutableSetOf()) { it.id }
    return merged + review.local.filter {
        it.id !in mergedIds && LegacyRepairChange(it.id, LegacyRepairField.ROW) in selected
    }
}
