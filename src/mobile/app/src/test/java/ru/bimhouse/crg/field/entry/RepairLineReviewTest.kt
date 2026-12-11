package ru.bimhouse.crg.field.entry

import org.junit.Assert.assertEquals
import org.junit.Test

class RepairLineReviewTest {
    private val source = WorkLine("row", workTypeId = "kind", unitId = "metres", sectionId = "north", volume = "10")

    @Test
    fun keepsIndependentOfficeFieldsWhenPhoneChangedVolume() {
        val office = source.copy(sectionId = "south", comment = "Офис уточнил место")
        val review = reviewRepairLines(listOf(source), listOf(source.copy(volume = "17")), listOf(office), emptyMap())
        assertEquals(listOf(office.copy(volume = "17")), review.merged)
        assertEquals(emptyList<RepairLineChoice>(), review.choices)
    }

    @Test
    fun asksForOneExplicitChoiceWhenBothChangedTheSameField() {
        val office = source.copy(volume = "12", comment = "Новый комментарий офиса")
        val review = reviewRepairLines(listOf(source), listOf(source.copy(volume = "17")), listOf(office), emptyMap())
        assertEquals(listOf(office), review.merged)
        assertEquals(listOf(RepairLineChoice(source.id, RepairLineField.VOLUME)), review.choices)
    }

    @Test
    fun doesNotApplyVolumeFromAnIncompatibleUnit() {
        val office = source.copy(unitId = "items", volume = "2")
        val review = reviewRepairLines(listOf(source), listOf(source.copy(volume = "17")), listOf(office), emptyMap())
        assertEquals(listOf(office), review.merged)
        assertEquals(listOf(RepairLineChoice(source.id, RepairLineField.WORK)), review.choices)
    }

    @Test
    fun keepsOfficeEditWhenPhoneDeletedTheSameRowUnlessUserChoosesDeletion() {
        val office = source.copy(comment = "Офис изменил строку")
        val review = reviewRepairLines(listOf(source), emptyList(), listOf(office), emptyMap())
        assertEquals(listOf(office), review.merged)
        assertEquals(listOf(RepairLineChoice(source.id, RepairLineField.ROW)), review.choices)
    }
}
