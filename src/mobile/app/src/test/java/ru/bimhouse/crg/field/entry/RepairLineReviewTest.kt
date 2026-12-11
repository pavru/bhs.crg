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
    fun officeWorkKeepsItsRequiredPlaceWhenPhoneClearedAnOptionalPlace() {
        val original = source.copy(location = "Ось 3")
        val phone = original.copy(location = null, comment = "Заметка монтажника")
        val office = original.copy(workTypeId = "requires-place")
        val work = EntryWork("requires-place", "Работа с местом", "metres", requiresPlace = true)
        val review = reviewRepairLines(listOf(original), listOf(phone), listOf(office), emptyMap(),
            work = { work.takeIf { kind -> kind.id == it } })
        assertEquals(listOf(office.copy(comment = phone.comment)), review.merged)
        assertEquals(listOf(RepairLineChoice(source.id, RepairLineField.WORK, listOf(RepairLineField.PLACE))), review.choices)
    }

    @Test
    fun removesPhotoOnlyWhenTheCurrentPhoneSnapshotOmitsIt() {
        val stored = WorkPhotoDeclaration("stored", "Отправленный снимок", "stored")
        val added = WorkPhotoDeclaration("added", "Фото офиса", "stored")
        val original = source.copy(photos = listOf(stored))
        val office = original.copy(photos = listOf(stored, added))
        val removed = mapOf(source.id to setOf(stored.id))
        val keep = reviewRepairLines(listOf(original), listOf(original), listOf(office), removed)
        assertEquals(listOf(office), keep.merged)
        val omit = reviewRepairLines(listOf(original), listOf(source), listOf(office), removed)
        assertEquals(listOf(office.copy(photos = listOf(added))), omit.merged)
    }

    @Test
    fun keepsOfficeEditWhenPhoneDeletedTheSameRowUnlessUserChoosesDeletion() {
        val office = source.copy(comment = "Офис изменил строку")
        val review = reviewRepairLines(listOf(source), emptyList(), listOf(office), emptyMap())
        assertEquals(listOf(office), review.merged)
        assertEquals(listOf(RepairLineChoice(source.id, RepairLineField.ROW)), review.choices)
    }
}
