package ru.bimhouse.crg.field.join

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertNull
import org.junit.Test

class FieldBindingIdentityTest {
    @Test
    fun aReplacementAtTheSameOriginCannotInheritItsQueue() {
        val original = binding(instanceId = "4eb23e9e-840c-4ecf-8691-092c4e1a77d5")
        val replacement = binding(instanceId = "5c1363a8-f916-4d14-aae0-94454796be04")
        val legacy = binding(instanceId = null)

        assertEquals(original.address, replacement.address)
        assertEquals(original.organizationName, replacement.organizationName)
        assertEquals(original.credentials.employeeId, replacement.credentials.employeeId)
        assertNotEquals(original.reportOwner, replacement.reportOwner)
        assertNull(legacy.reportOwner)
    }

    private fun binding(instanceId: String?) = FieldBinding(
        "https://company.example", Transport.SYSTEM, null, "Одна компания",
        FieldCredentials(
            "7a14d777-f9c4-4ecc-8964-6fc90a634f03", "eab6676d-4d59-4d28-b2c4-8c85850e3092",
            "test-access", "test-refresh", "2026-11-30T10:00:00Z", instanceId,
        ),
    )
}
