package ru.bimhouse.crg.field.entry

import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.async
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import ru.bimhouse.crg.field.join.ExchangeCompatibility
import ru.bimhouse.crg.field.join.FIELD_PROTOCOLS
import ru.bimhouse.crg.field.join.FieldHttpFailure
import ru.bimhouse.crg.field.join.FieldIncompatible
import ru.bimhouse.crg.field.join.FieldInfo
import ru.bimhouse.crg.field.join.compatibility
import java.io.IOException
import java.io.File
import java.time.Clock
import java.time.Instant
import java.time.ZoneId
import java.time.ZoneOffset
import javax.net.ssl.SSLException

class FieldCompatibilityGateTest {
    private val info = FieldInfo("Тест", protocolVersions = listOf(1), minimumSenderVersionCode = 20)
    private val clock = AdjustableClock()
    private var persisted = FieldCompatibilityStatus()
    private fun gate() = FieldCompatibilityGate(20, persisted, persist = { persisted = it; true }, clock = clock)

    @Test
    fun signedApkMetadataUsesTheProtocolsCompiledIntoTheClient() {
        val published = File(System.getProperty("publishedFieldProtocolsFile")).readText()
        assertEquals(FIELD_PROTOCOLS, fieldSyncJson.decodeFromString<List<Int>>(published).toSet())
    }

    @Test
    fun thresholdAndProtocolDoNotRequireMatchingBuilds() {
        assertEquals(ExchangeCompatibility.COMPATIBLE, info.compatibility(20))
        assertEquals(ExchangeCompatibility.COMPATIBLE, info.copy(androidReleaseVersionCode = 3000000).compatibility(4000000))
        assertEquals(ExchangeCompatibility.BELOW_MINIMUM, info.compatibility(19))
        assertEquals(ExchangeCompatibility.NO_COMMON_PROTOCOL, info.copy(protocolVersions = listOf(2)).compatibility(4000000))
        assertTrue(runCatching { info.copy(protocolVersions = emptyList()).compatibility(20) }.exceptionOrNull() is IOException)
    }

    @Test
    fun initialFailureStaysUnknownAndLaterNetworkFailuresDoNotClearKnownPause() = runBlocking {
        val gate = gate()
        val errors = listOf(SSLException("test"), IOException("offline"), FieldHttpFailure(401, null),
            FieldHttpFailure(403, null), FieldHttpFailure(429, null), FieldHttpFailure(503, null))
        for (error in errors) {
            runCatching { gate.check { throw error } }
            assertNull(gate.status.value.state)
        }
        gate.check { info.copy(minimumSenderVersionCode = 21) }
        clock.advance(3)
        for (error in errors) {
            runCatching { gate.check { throw error } }
            assertEquals(ExchangeCompatibility.BELOW_MINIMUM, gate.status.value.state)
        }
        assertFalse(gate.status.value.awaitingProof)
    }

    @Test
    fun bothSendersShareOneProbeEvenAfterTheServerReturnsAnIdenticalInfoPayload() = runBlocking {
        val gate = gate()
        gate.check { info }
        runCatching { gate.write({ true }) { throw FieldHttpFailure(409, "client-outdated") } }
        assertTrue(gate.status.value.awaitingProof)
        assertTrue(runCatching { gate.write({ true }) { error("must stay paused") } }.exceptionOrNull() is FieldIncompatible)
        gate.check { info }
        val entered = CompletableDeferred<Unit>()
        val finish = CompletableDeferred<Unit>()
        val first = async {
            gate.write({ true }) { entered.complete(Unit); finish.await(); byteArrayOf(1) }
        }
        entered.await()
        assertTrue(runCatching { gate.write({ true }) { error("second probe") } }.exceptionOrNull() is FieldIncompatible)
        finish.complete(Unit)
        first.await()
        assertFalse(gate.status.value.awaitingProof)
    }

    @Test
    fun replicaRefusalPersistsDelayAcrossRestartAndKnownDomainRefusalUnlocksDelivery() = runBlocking {
        val first = gate()
        first.check { info }
        runCatching { first.write({ true }) { throw FieldHttpFailure(409, "client-outdated") } }
        first.check { info }
        runCatching { first.write({ true }) { throw FieldHttpFailure(409, "client-outdated") } }
        assertTrue(persisted.nextAttemptAt > clock.millis())
        val restarted = gate()
        restarted.check { info }
        assertTrue(runCatching { restarted.write({ true }) { error("too early") } }.exceptionOrNull() is FieldIncompatible)
        clock.advance(61)
        restarted.check { info }
        val refusal = runCatching { restarted.write({ true }) { throw FieldHttpFailure(409, "version-conflict") } }
        assertEquals("version-conflict", (refusal.exceptionOrNull() as FieldHttpFailure).reason)
        assertFalse(restarted.status.value.awaitingProof)
    }

    @Test
    fun checkStartedBeforeOutdatedRefusalCannotAuthorizeProbe() = runBlocking {
        val gate = gate()
        gate.check { info }
        clock.advance(3)
        val started = CompletableDeferred<Unit>()
        val resume = CompletableDeferred<Unit>()
        val oldCheck = async { gate.check { started.complete(Unit); resume.await(); info } }
        started.await()
        runCatching { gate.write({ true }) { throw FieldHttpFailure(409, "client-outdated") } }
        resume.complete(Unit)
        oldCheck.await()
        assertTrue(runCatching { gate.write({ true }) { error("stale information") } }.exceptionOrNull() is FieldIncompatible)
    }

    @Test
    fun assignmentRefusalConfirmsTheVersionButStillReachesTheOutbox() = runBlocking {
        val gate = gate()
        gate.check { info }
        runCatching { gate.write({ true }) { throw FieldHttpFailure(409, "client-outdated") } }
        gate.check { info }

        val domainRefusal = FieldHttpFailure(400, "assignment-link-invalid")
        val result = runCatching { gate.write({ true }) { throw domainRefusal } }

        assertEquals(domainRefusal, result.exceptionOrNull())
        assertFalse(persisted.awaitingProof)
        assertTrue(gate.write({ true }) { byteArrayOf(1) }.contentEquals(byteArrayOf(1)))
    }

    @Test
    fun aProbeFromBeforeANewerPauseConfirmsOnlyItsOwnOperation() = runBlocking {
        val gate = gate()
        gate.check { info }
        runCatching { gate.write({ true }) { throw FieldHttpFailure(409, "client-outdated") } }
        gate.check { info }
        val started = CompletableDeferred<Unit>()
        val response = CompletableDeferred<ByteArray>()
        val oldWrite = async {
            gate.write({ true }) { started.complete(Unit); response.await() }
        }
        started.await()
        val reservedUntil = persisted.nextAttemptAt
        clock.advance(3)
        gate.check { info.copy(minimumSenderVersionCode = 21) }
        response.complete(byteArrayOf(1))

        assertTrue(oldWrite.await().contentEquals(byteArrayOf(1)))
        assertEquals(ExchangeCompatibility.BELOW_MINIMUM, persisted.state)
        assertTrue(persisted.awaitingProof)
        assertEquals(reservedUntil, persisted.nextAttemptAt)
        clock.advance(3)
        gate.check { info }
        assertTrue(runCatching { gate.write({ true }) { error("wait for a fresh probe") } }.exceptionOrNull() is FieldIncompatible)
        clock.advance(15)
        gate.check { info }
        gate.write({ true }) { byteArrayOf(2) }
        assertFalse(persisted.awaitingProof)
    }

    @Test
    fun failedReservationDoesNotKeepTheProbeInFlight() = runBlocking {
        var rejectReservation = false
        val gate = FieldCompatibilityGate(20, persist = { status ->
            if (rejectReservation && status.nextAttemptAt > clock.millis()) false
            else { persisted = status; true }
        }, clock = clock)
        gate.check { info }
        runCatching { gate.write({ true }) { throw FieldHttpFailure(409, "client-outdated") } }
        gate.check { info }
        rejectReservation = true
        val failed = runCatching { gate.write({ true }) { error("reservation was not saved") } }
        assertEquals(IOException::class.java, failed.exceptionOrNull()?.javaClass)
        assertTrue(persisted.awaitingProof)

        rejectReservation = false
        clock.advance(15)
        gate.check { info }
        gate.write({ true }) { byteArrayOf(1) }
        assertFalse(persisted.awaitingProof)
    }
}

private class AdjustableClock(private var now: Instant = Instant.parse("2026-12-07T01:00:00Z")) : Clock() {
    override fun instant() = now
    override fun getZone(): ZoneId = ZoneOffset.UTC
    override fun withZone(zone: ZoneId): Clock = Clock.fixed(now, zone)
    fun advance(seconds: Long) { now = now.plusSeconds(seconds) }
}
