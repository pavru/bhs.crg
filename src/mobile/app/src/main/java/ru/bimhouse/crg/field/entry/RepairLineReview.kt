package ru.bimhouse.crg.field.entry

internal data class RepairLineChoice(val lineId: String, val field: RepairLineField)

internal enum class RepairLineField(val label: String) {
    ROW("Строка"), WORK("Вид работы, вариант, единица и объём"), VOLUME("Объём"),
    SECTION("Раздел"), ASSIGNED_WORK("Работа, объём, раздел и задание"),
    PLACE("Место"), COMMENT("Комментарий"), CREW("Бригада"), MATERIALS("Материалы"), PHOTOS("Добавить фото");

    fun apply(office: WorkLine, phone: WorkLine): WorkLine = when (this) {
        ROW -> phone
        WORK -> office.copy(workTypeId = phone.workTypeId, variantId = phone.variantId, unitId = phone.unitId,
            volume = phone.volume, customName = phone.customName)
        VOLUME -> office.copy(volume = phone.volume)
        SECTION -> office.copy(sectionId = phone.sectionId)
        ASSIGNED_WORK -> WORK.apply(office, phone).copy(sectionId = phone.sectionId,
            dailyAssignmentId = phone.dailyAssignmentId, assignmentScheduleWorkId = phone.assignmentScheduleWorkId,
            assignmentProof = phone.assignmentProof, assignmentName = phone.assignmentName)
        PLACE -> office.copy(location = phone.location)
        COMMENT -> office.copy(comment = phone.comment)
        CREW -> office.copy(isCrew = phone.isCrew, crewRole = phone.crewRole, participants = phone.participants)
        MATERIALS -> office.copy(materials = phone.materials)
        PHOTOS -> office.copy(photos = (office.photos + phone.photos).distinctBy { it.id })
    }

    fun same(a: WorkLine, b: WorkLine): Boolean = when (this) {
        ROW -> repairFields(listOf(a, b)).all { it.same(a, b) } && photoIds(a) == photoIds(b)
        WORK -> workKey(a) == workKey(b) && VOLUME.same(a, b)
        ASSIGNED_WORK -> WORK.same(a, b) && a.sectionId == b.sectionId && a.assignmentIdentity() == b.assignmentIdentity()
        VOLUME -> sameReportHours(a.volume, b.volume)
        MATERIALS -> a.materials.map { it.nomenclatureId to it.note } == b.materials.map { it.nomenclatureId to it.note }
        else -> apply(a, b) == a
    }
}

private fun workKey(line: WorkLine) = listOf(line.workTypeId, line.variantId, line.unitId, line.customName)

private fun photoIds(line: WorkLine) = line.photos.mapTo(mutableSetOf()) { it.id }

private fun repairFields(rows: List<WorkLine>): List<RepairLineField> {
    // Объём зависит от вида и единицы, а подтверждение задания — ещё и от раздела.
    val work = if (rows.any { it.assignmentIdentity() != null } &&
        rows.distinctBy { listOf(workKey(it), it.sectionId, it.assignmentIdentity()) }.size > 1) {
        listOf(RepairLineField.ASSIGNED_WORK)
    } else {
        val fact = if (rows.distinctBy(::workKey).size == 1) RepairLineField.VOLUME else RepairLineField.WORK
        listOf(fact, RepairLineField.SECTION)
    }
    return work + listOf(RepairLineField.PLACE, RepairLineField.COMMENT, RepairLineField.CREW, RepairLineField.MATERIALS)
}

internal data class RepairLineReview(val merged: List<WorkLine>, val choices: List<RepairLineChoice>)

internal fun reviewRepairLines(base: List<WorkLine>?, local: List<WorkLine>, remote: List<WorkLine>,
    removedPhotos: Map<String, Set<String>>): RepairLineReview {
    val original = base.orEmpty().associateBy { it.id }
    val phone = local.associateBy { it.id }
    val office = remote.associateBy { it.id }
    val choices = mutableListOf<RepairLineChoice>()
    val merged = (office.keys + phone.keys).mapNotNull { id ->
        val old = original[id]
        val mine = phone[id]
        val server = office[id]
        fun choose(field: RepairLineField) { choices += RepairLineChoice(id, field) }
        if (mine == null || server == null) {
            when {
                base == null -> { choose(RepairLineField.ROW); server }
                old == null -> mine ?: server
                RepairLineField.ROW.same(old, requireNotNull(mine ?: server)) -> null
                else -> { choose(RepairLineField.ROW); server }
            }
        } else {
            var line: WorkLine = server
            for (field in repairFields(listOfNotNull(old, mine, server))) {
                if (field.same(mine, server) || (old != null && field.same(mine, old))) continue
                if (old != null && field.same(server, old)) line = field.apply(line, mine)
                else choose(field)
            }
            if (old == null) {
                if (!RepairLineField.PHOTOS.same(server, mine)) choose(RepairLineField.PHOTOS)
                line
            } else {
                val discarded = photoIds(old) intersect removedPhotos[id].orEmpty()
                val knownPhotos = photoIds(old) + photoIds(server)
                val added = mine.photos.filter { it.id !in knownPhotos }
                line.copy(photos = server.photos.filterNot { it.id in discarded } + added)
            }
        }
    }
    return RepairLineReview(merged, choices)
}

internal fun applyRepairLineChoices(review: RepairReview, selected: Set<RepairLineChoice>): List<WorkLine> {
    if (selected.isEmpty()) return review.merged
    val phone = review.local.associateBy { it.id }
    val choices = selected.groupBy { it.lineId }
    val merged = review.merged.mapNotNull { office ->
        val fields = choices[office.id].orEmpty().map { it.field }
        val mine = phone[office.id]
        if (mine == null && RepairLineField.ROW in fields) null
        else if (mine == null) office
        else fields.fold(office) { line, field -> field.apply(line, mine) }
    }
    val mergedIds = review.merged.mapTo(mutableSetOf()) { it.id }
    return merged + review.local.filter {
        it.id !in mergedIds && RepairLineChoice(it.id, RepairLineField.ROW) in selected
    }
}
