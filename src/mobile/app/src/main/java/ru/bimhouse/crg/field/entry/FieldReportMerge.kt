package ru.bimhouse.crg.field.entry

import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.booleanOrNull
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import ru.bimhouse.crg.field.parseFieldInstant
import java.time.LocalDate
import java.time.ZoneId

internal fun JsonObject.toLocalReport(
    profile: FieldSession,
    previous: LocalReport?,
    sourceLineIds: Map<String, String>,
    sourceLines: List<WorkLine> = emptyList(),
): LocalReport? {
    val status = fieldText("status")?.let { raw -> ReportStatus.entries.find { it.name.equals(raw, true) } }
        ?: return null
    val date = LocalDate.parse(requireNotNull(fieldText("date")))
    val shift = Shift.valueOf(requireNotNull(fieldText("shift")).uppercase())
    val isNonProject = fieldText("isNonProject") == "true" || previous?.report?.isNonProject == true
    val constructionId = fieldText("constructionId")
    val sameAssignmentScope = previous?.report?.let {
        it.constructionId == constructionId && it.date == date.toString()
    } == true
    val companyZone = fieldText("companyTimeZoneId")?.let(ZoneId::of)
        ?: previous?.report?.companyZoneId?.let(ZoneId::of) ?: profile.companyZone
    val siteZone = profile.site(constructionId)?.zone
        ?: previous?.report?.siteZoneId?.let(ZoneId::of)
        ?: fieldText("timeZoneId")?.let(ZoneId::of)
    val zone = previous?.report?.windowZoneId?.let(ZoneId::of) ?: siteZone ?: companyZone
    val previousWindow = previous?.report?.takeUnless {
        isNonProject && (it.date != date.toString() || it.shift != shift)
    }?.windowEndsAt
    val ends = previousWindow ?: fieldText("windowEndsAt")
        ?: fieldText("autoSubmitAt") ?: SubmissionWindow.endsAt(zone, date, shift).toString()
    val id = previous?.report?.id ?: requireNotNull(fieldText("id"))
    val lastReturn = get("lastReturn") as? JsonObject
    val (returnNote, returnedAt) = when {
        containsKey("lastReturn") -> lastReturn?.fieldText("comment") to lastReturn?.fieldText("returnedAt")
            ?.let { runCatching { parseFieldInstant(it).toString() }.getOrNull() }
        status == ReportStatus.RETURNED -> fieldText("returnComment") to fieldText("updatedAt")
        else -> previous?.report?.takeIf { it.id == fieldText("id") }.let { it?.returnNote to it?.returnedAt }
    }
    val row = ReportRecord(
        id, constructionId, fieldText("unlistedSiteName"), companyZone.id, siteZone?.id, zone.id,
        date.toString(), shift, ends, fieldText("hours"), fieldText("note"), status, fieldText("submittedAt"),
        previous?.report?.revision ?: 1L, returnNote = returnNote, returnedAt = returnedAt,
        hasExtraAssignmentScope = fieldText("hasExtraAssignmentScope")?.toBooleanStrictOrNull()
            ?: previous?.report?.hasExtraAssignmentScope ?: false,
        assignmentSiteName = previous?.report?.assignmentSiteName ?: fieldText("constructionName"),
        nonProjectKey = nonProjectKey(date.toString(), shift).takeIf { isNonProject },
    )
    val lines = get("lines")?.jsonArray.orEmpty().map { entry ->
        val line = entry.jsonObject
        val lineId = requireNotNull(line.fieldText("id"))
        val sourceId = sourceLineIds[lineId]
        val old = previous?.lines?.find { it.id == lineId }
            ?: if (sourceId == null) null else (sourceLines.ifEmpty { previous?.lines.orEmpty() }).find { it.id == sourceId }
        val assignment = line["assignment"] as? JsonObject
        val compatible = old?.takeIf { it.workTypeId == line.fieldText("workTypeId") &&
            it.sectionId == line.fieldText("sectionId") && it.unitId == line.fieldText("unitId") }
        val legacy = compatible?.takeIf { sameAssignmentScope && "assignment" !in line }
        val received = WorkLine(
            id = lineId, workTypeId = line.fieldText("workTypeId"), variantId = line.fieldText("variantId"),
            volume = line.fieldText("volume"), unitId = line.fieldText("unitId"), sectionId = line.fieldText("sectionId"),
            location = line.fieldText("location"), comment = line.fieldText("comment"),
            isCrew = line["isCrew"]?.jsonPrimitive?.booleanOrNull ?: false, crewRole = line.fieldText("crewRole"),
            materials = line["materials"]?.jsonArray.orEmpty().mapIndexed { index, item ->
                val material = item.jsonObject
                val nomenclature = material.fieldText("nomenclatureId")
                val original = old?.materials?.getOrNull(index)?.takeIf { it.nomenclatureId == nomenclature }
                WorkMaterial(nomenclature, material.fieldText("note"), original?.originalNote)
            },
            participants = line["participants"]?.jsonArray.orEmpty().map { it.jsonPrimitive.content },
            customName = if (isNonProject) line.fieldText("description") else old?.customName ?: line.fieldText("customName"),
            dailyAssignmentId = if (isNonProject) line.fieldText("dailyAssignmentId")
                else assignment?.fieldText("dailyAssignmentId") ?: legacy?.dailyAssignmentId,
            assignmentScheduleWorkId = assignment?.fieldText("scheduleWorkId") ?: legacy?.assignmentScheduleWorkId,
            assignmentName = compatible?.assignmentName?.takeIf { assignment != null || legacy != null },
            extraAssignment = assignment?.fieldText("isExtra")?.toBooleanStrictOrNull() ?: legacy?.extraAssignment ?: false,
            photos = line["photos"]?.jsonArray.orEmpty().map { entry ->
                val photo = entry.jsonObject
                WorkPhotoDeclaration(
                    requireNotNull(photo.fieldText("id")), photo.fieldText("originalName"),
                    photo.fieldText("state") ?: "pending",
                )
            },
        )
        if (isNonProject && sameAssignmentScope) received.withSavedAssignmentProof(old) else received
    }
    return LocalReport(row, lines)
}
