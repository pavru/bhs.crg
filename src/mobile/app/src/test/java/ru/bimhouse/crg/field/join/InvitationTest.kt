package ru.bimhouse.crg.field.join

import ru.bimhouse.crg.field.parseFieldInstant
import java.io.IOException
import java.net.URI
import java.time.Instant
import java.util.Base64
import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Test

class InvitationTest {
    @Test
    fun officeJsonAndManualInputUseTheSamePinnedInvitation() {
        val pin = "sha256/" + Base64.getEncoder().encodeToString(ByteArray(32) { 5 })
        val qr = Invitation.read("""
            {
              "serverUrl":"https://Brigade.Example:443",
              "transport":"https-pinned",
              "keyFingerprint":"$pin",
              "invitationCode":"Code_123",
              "expiresAt":"2026-11-30T01:02:03+00:00",
              "futureField":true
            }
        """.trimIndent())
        val manual = Invitation.fromFields("https://brigade.example/", " Code_123 ", "https-pinned", pin)

        assertEquals(qr.origin, manual.origin)
        assertEquals(qr.transport, manual.transport)
        assertEquals(qr.keyFingerprint, manual.keyFingerprint)
        assertEquals(qr.invitationCode, manual.invitationCode)
        assertEquals(Instant.parse("2026-11-30T01:02:03Z"), qr.expiresAt)
    }

    @Test
    fun rejectsImplicitHttpAndMalformedAuthorities() {
        val denied = listOf(
            "http://brigade.example", "https://brigade.example:0", "https://brigade.example:65536",
            "https://brigade.example:", "https://someone@brigade.example", "https://brigade.example/api",
            "https://brigade.example?code=123", "https://brigade.example/#code",
        )
        denied.forEach { address ->
            assertThrows(address, IllegalArgumentException::class.java) {
                Invitation.fromFields(address, "Code_123", "https-system")
            }
        }
    }

    @Test
    fun normalizesInternationalizedHostAndIpv6WithoutChangingThePort() {
        assertEquals("https://xn--e1afmkfd.xn--p1ai:8443", FieldOrigin.parse("https://пример.рф:8443/").address)
        assertEquals("https://[::1]:8443", FieldOrigin.parse("https://[::1]:8443/").address)
    }

    @Test
    fun parsesDotNetOffsetTimestampWithSevenFractionalDigits() {
        assertEquals(
            Instant.parse("2026-11-30T03:37:56.600109300Z"),
            parseFieldInstant("2026-11-30T13:37:56.6001093+10:00"),
        )
    }

    @Test
    fun pinnedModeRequiresASha256PublicKeyFingerprint() {
        for (pin in listOf(null, "", "sha256/gibberish", "sha512/" + "x".repeat(44))) {
            assertThrows(IllegalArgumentException::class.java) {
                Invitation.fromFields("https://brigade.example", "Code_123", "https-pinned", pin)
            }
        }
    }

    @Test
    fun publicLinkUsesTheSiteOriginAndKeepsTheCodeInTheFragment() {
        val path = "https://field.example/m/join"
        val public = Invitation.read("$path#invitationCode=Code_123&expiresAt=2026-11-30T01%3A02%3A03Z")
        val app = Invitation.read(
            "bhs-crg-field://join?serverUrl=https%3A%2F%2Ffield.example&transport=https-system&invitationCode=Code_123",
        )
        assertEquals(public.origin, app.origin)
        assertEquals(public.transport, app.transport)
        assertEquals(public.invitationCode, app.invitationCode)
        assertThrows(IllegalArgumentException::class.java) { Invitation.read("$path?invitationCode=Code_123") }
        assertThrows(IllegalArgumentException::class.java) {
            Invitation.read("$path#invitationCode=Code_123&serverUrl=https%3A%2F%2Fother.example")
        }
    }

    @Test
    fun infoRedirectCanUpgradeAndRejectsDowngradeOrChangingTheEndpoint() {
        val fromHttp = URI("http://brigade.example/api/field/info")
        val fromHttps = URI("https://brigade.example/api/field/info")
        assertEquals("https://field.example", infoDestination(fromHttp, "https://field.example/api/field/info").address)
        assertEquals("https://brigade.example", infoDestination(fromHttps, "/api/field/info").address)
        listOf(
            "http://brigade.example/api/field/info", "https://field.example/api/field/join",
            "https://field.example/api/field/info?data=1", "https://user@field.example/api/field/info",
        ).forEach { location ->
            assertThrows(location, IOException::class.java) { infoDestination(fromHttps, location) }
        }
    }
}
