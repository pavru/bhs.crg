package ru.bimhouse.crg.field.entry

internal data class RepairLineChoice(
    val lineId: String,
    val field: RepairLineField,
    val requiredWithWork: List<RepairLineField> = emptyList(),
) {
    val fields: List<RepairLineField> get() = listOf(this.field) + requiredWithWork

    fun same(a: WorkLine, b: WorkLine): Boolean = fields.all { it.same(a, b) }

    fun apply(office: WorkLine, phone: WorkLine): WorkLine =
        fields.fold(office) { line, part -> part.apply(line, phone) }
}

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
            assignmentProof = phone.assignmentProof, assignmentName = phone.assignmentName, extraAssignment = phone.extraAssignment)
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

private fun EntryWork?.requiredRepairFields(): List<RepairLineField> = buildList {
    if (this@requiredRepairFields?.requiresPlace == true) add(RepairLineField.PLACE)
    if (this@requiredRepairFields?.requiresMaterial == true) add(RepairLineField.MATERIALS)
}

private fun RepairLineField.filled(line: WorkLine): Boolean = when (this) {
    RepairLineField.PLACE -> !line.location.isNullOrBlank()
    RepairLineField.MATERIALS -> line.materials.any { !it.nomenclatureId.isNullOrBlank() }
    else -> error("Only place and materials depend on work requirements")
}

private fun repairChoices(old: WorkLine?, phone: WorkLine, office: WorkLine,
    work: (String?) -> EntryWork?): List<RepairLineChoice> {
    val fields = repairFields(listOfNotNull(old, phone, office))
    // Не отделяем обязательное значение от вида, если другая сторона его очистила.
    val dependent = if (phone.workTypeId == office.workTypeId) emptyList() else
        (work(phone.workTypeId).requiredRepairFields() + work(office.workTypeId).requiredRepairFields())
            .distinct().filter { it.filled(phone) != it.filled(office) }
    return fields.filterNot { it in dependent }.map { field ->
        val withWork = if (field == RepairLineField.WORK || field == RepairLineField.ASSIGNED_WORK) dependent else emptyList()
        RepairLineChoice(phone.id, field, withWork)
    }
}

internal fun RepairReview.requiredLineError(lines: List<WorkLine>, profile: FieldSession, hours: String? = this.hours): String? {
    if (nonProject) {
        if ((submitPending || !remoteStatus.keyEditable) && hours?.reportHoursOrNull() == null)
            return "Укажите часы за смену."
        if (submitPending && remoteStatus.keyEditable && lines.isEmpty()) return "Добавьте хотя бы одну работу."
        val links = lines.mapNotNull { it.dailyAssignmentId }
        if (links.distinct().size != links.size) return "Задание повторяется. Оставьте одну связанную строку."
        return lines.nonProjectLineError()
    }
    val officeLines = remote.associateBy { it.id }
    // Для уже поданного отчёта POST подтверждает доставку без новой проверки всего состава.
    val needsManualSubmission = submitPending && remoteStatus.keyEditable
    for (line in lines) {
        val missing = profile.work(line.workTypeId).requiredRepairFields().filterNot { it.filled(line) }
        val office = officeLines[line.id]
        val requirementsChanged = office == null || office.workTypeId != line.workTypeId ||
            missing.any { !it.same(office, line) }
        if (missing.isNotEmpty() && (needsManualSubmission || requirementsChanged)) {
            return "Проверьте работу «${profile.lineName(line)}». Обязательные поля: ${missing.joinToString { it.label }}."
        }
    }
    return null
}

internal data class RepairLineReview(val merged: List<WorkLine>, val choices: List<RepairLineChoice>)

internal fun reviewRepairLines(base: List<WorkLine>?, local: List<WorkLine>, remote: List<WorkLine>,
    removedPhotos: Map<String, Set<String>>, restoreDeleted: Boolean = false,
    work: (String?) -> EntryWork? = { null }): RepairLineReview {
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
                restoreDeleted && server == null -> { choose(RepairLineField.ROW); null }
                RepairLineField.ROW.same(old, requireNotNull(mine ?: server)) -> null
                else -> { choose(RepairLineField.ROW); server }
            }
        } else {
            var line: WorkLine = server
            for (choice in repairChoices(old, mine, server, work)) {
                if (choice.same(mine, server) || (old != null && choice.same(mine, old))) continue
                if (old == null || !choice.same(server, old)) {
                    choices += choice
                    continue
                }
                val candidate = choice.apply(line, mine)
                val changesWork = candidate.workTypeId != line.workTypeId
                val needsValues = work(candidate.workTypeId).requiredRepairFields().any { !it.filled(candidate) }
                if (changesWork && needsValues) choices += choice else line = candidate
            }
            if (old == null) {
                if (!RepairLineField.PHOTOS.same(server, mine)) choose(RepairLineField.PHOTOS)
                line
            } else {
                val discarded = (photoIds(old) - photoIds(mine)) intersect removedPhotos[id].orEmpty()
                val knownPhotos = photoIds(old) + photoIds(server)
                val added = mine.photos.filter { it.id !in knownPhotos }
                line.copy(photos = server.photos.filterNot { it.id in discarded } + added)
            }
        }
    }
    return RepairLineReview(merged, choices)
}

internal fun applyRepairLineChoices(review: RepairReview, selected: Set<RepairLineChoice>): List<WorkLine> =
    applyRepairLineChoices(review.choiceLines, review.merged, selected)

internal fun applyRepairLineChoices(local: List<WorkLine>, suggested: List<WorkLine>,
    selected: Set<RepairLineChoice>): List<WorkLine> {
    if (selected.isEmpty()) return suggested
    val phone = local.associateBy { it.id }
    val choices = selected.groupBy { it.lineId }
    val merged = suggested.mapNotNull { office ->
        val rowChoices = choices[office.id].orEmpty()
        val mine = phone[office.id]
        if (mine == null && rowChoices.any { it.field == RepairLineField.ROW }) null
        else if (mine == null) office
        else rowChoices.fold(office) { line, choice -> choice.apply(line, mine) }
    }
    val mergedIds = suggested.mapTo(mutableSetOf()) { it.id }
    return merged + local.filter {
        it.id !in mergedIds && RepairLineChoice(it.id, RepairLineField.ROW) in selected
    }
}
