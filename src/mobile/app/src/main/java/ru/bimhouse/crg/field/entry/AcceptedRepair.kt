package ru.bimhouse.crg.field.entry

import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue

/** Осознанная правка: до «Сохранить» не меняет ни отчёт, ни исходную очередь. */
internal class AcceptedRepair {
    var draft by mutableStateOf<LocalReport?>(null)
        private set
    var review by mutableStateOf<RepairReview?>(null)
    var closedIds by mutableStateOf<Set<String>>(emptySet())

    fun start(report: LocalReport) { draft = report }
    fun reset() { draft = null; review = null }
    fun update(lines: (List<WorkLine>) -> List<WorkLine>): Boolean {
        val current = draft ?: return false
        draft = current.copy(lines = lines(current.lines))
        return true
    }
}

internal data class RepairReview(
    val reportId: String,
    val version: String,
    val local: List<WorkLine>,
    val remote: List<WorkLine>,
    val remoteHours: String?,
    val remoteNote: String?,
    val merged: List<WorkLine>,
    val contested: List<String>,
    val remoteAccepted: Boolean = false,
)

internal fun mergeAcceptedRepair(base: List<WorkLine>, local: List<WorkLine>, remote: List<WorkLine>):
    Pair<List<WorkLine>, List<String>> {
    val old = base.associateBy { it.id }
    val edited = local.associateBy { it.id }
    val server = remote.associateBy { it.id }
    val changed = (old.keys + edited.keys).filter { old[it] != edited[it] }.toSet()
    val contested = changed.filter { old[it] != server[it] && edited[it] != server[it] }
    val merged = remote.mapNotNull { row ->
        if (row.id in changed) edited[row.id] else row
    } + local.filter { it.id in changed && it.id !in server }
    return merged to contested
}
