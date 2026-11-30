package ru.bimhouse.crg.field.entry

import androidx.test.platform.app.InstrumentationRegistry
import androidx.work.NetworkType
import androidx.work.WorkManager
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.util.UUID
import java.util.concurrent.TimeUnit

class FieldScheduleTest {
    @Test
    fun oreoRegistersAWorkManagerNetworkConstraint() {
        for (sdk in listOf(26, 27)) {
            assertEquals(NetworkType.CONNECTED, fieldNetworkConstraints(sdk, officeNetworkOnly = false).requiredNetworkType)
            assertEquals(NetworkType.NOT_ROAMING, fieldNetworkConstraints(sdk, officeNetworkOnly = true).requiredNetworkType)
        }
    }

    @Test
    fun launchAndManualTriggersShareWorkWithinEachOwner() {
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        val owner = ReportOwner("schedule-test", UUID.randomUUID())
        val sameEmployeeElsewhere = owner.copy(instanceKey = "another-test-instance")
        val schedule = FieldExchangeSchedule(context)
        val manager = WorkManager.getInstance(context)
        fun rows(person: ReportOwner, name: String) =
            manager.getWorkInfosForUniqueWork("${person.databaseName()}/$name").get(10, TimeUnit.SECONDS)
        try {
            schedule.start(owner)
            schedule.start(owner)
            schedule.request(owner)
            schedule.start(sameEmployeeElsewhere)
            assertEquals(1, rows(owner, "periodic").count { !it.state.isFinished })
            assertEquals(1, rows(sameEmployeeElsewhere, "periodic").count { !it.state.isFinished })
            assertTrue(rows(owner, "exchange").count { !it.state.isFinished } <= 1)
            assertTrue(rows(owner, "exchange").isNotEmpty())
            assertTrue(rows(sameEmployeeElsewhere, "exchange").isNotEmpty())
        } finally {
            schedule.stop(owner)
            schedule.stop(sameEmployeeElsewhere)
        }
    }
}
