package ru.bimhouse.crg.field.entry

internal const val WHOLE_SITE_LEVEL = "whole-site"
internal const val WHOLE_SITE_LABEL = "По стройке в целом"

internal fun LineEditor.missingLevel(site: EntrySite?): Boolean =
    site?.sections?.isNotEmpty() == true && !levelChosen

internal fun WorkLine.withWork(kind: EntryWork?): WorkLine =
    if (kind?.id == workTypeId && kind?.unitId == unitId) this else copy(
        workTypeId = kind?.id,
        unitId = kind?.unitId,
        variantId = null,
        customName = null,
        volume = volume.takeIf { kind?.unitId == unitId },
    )

internal enum class WorkStep { PICK, DETAILS, EXTRAS }
internal enum class WorkSource { RECENT, SITE, ALL }

internal data class LineEditor(
    val line: WorkLine,
    val existing: Boolean = false,
    val step: WorkStep = WorkStep.PICK,
    val query: String = "",
    val source: WorkSource = WorkSource.RECENT,
    val errors: List<String> = emptyList(),
    val assignmentOrigin: WorkLine? = null,
    val assignmentDraft: Boolean = false,
    val levelChosen: Boolean = false,
)
