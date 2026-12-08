package ru.bimhouse.crg.field.entry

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
)
