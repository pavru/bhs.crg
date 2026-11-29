package ru.bimhouse.crg.field.join

import android.hardware.camera2.CameraManager
import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.hasAnyAncestor
import androidx.compose.ui.test.hasText
import androidx.compose.ui.test.isDialog
import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import androidx.compose.ui.test.performScrollTo
import androidx.compose.ui.test.performTextInput
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assume.assumeTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import ru.bimhouse.crg.field.entry.EntryActivity
import java.util.Base64

@RunWith(AndroidJUnit4::class)
class ManualLiveJoinUiTest {
    @get:Rule val ui = createAndroidComposeRule<EntryActivity>()

    @Test
    fun aDeviceWithoutCamerasCanUseARealInvitationAndOpenReports() {
        val encoded = InstrumentationRegistry.getArguments().getString("mob07Manual")
        assumeTrue("Нужно приглашение реального экземпляра на чистом устройстве без камер.", encoded != null)
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        assumeTrue(context.getSystemService(CameraManager::class.java)?.cameraIdList?.isEmpty() == true)
        val payload = Base64.getDecoder().decode(requireNotNull(encoded)).decodeToString()
        val invitation = Invitation.read(payload)
        assumeTrue(invitation.transport == Transport.PINNED)
        val connection = FieldConnection(context)
        assumeTrue(runBlocking { connection.load() } == null)

        ui.waitUntil(10_000) { ui.onAllNodes(hasText("Профиль")).fetchSemanticsNodes().isNotEmpty() }
        ui.onNodeWithText("Профиль").performClick()
        ui.onNodeWithText("Подключиться к компании").performClick()
        ui.onNodeWithText("Сканировать QR").performClick()
        ui.onNodeWithText("Данные приглашения").assertIsDisplayed()
        ui.onNodeWithText("Адрес сервера").performTextInput(invitation.origin.address)
        ui.onNodeWithText("Одноразовый код").performTextInput(invitation.invitationCode)
        ui.onNodeWithText("HTTPS · Внутренний сертификат").performScrollTo().performClick()
        ui.onNodeWithText("Отпечаток ключа").performScrollTo().performTextInput(requireNotNull(invitation.keyFingerprint))
        ui.onNodeWithText("Проверить сервер").performScrollTo().performClick()
        ui.waitUntil(20_000) { ui.onAllNodes(hasText("Подключиться к компании?")).fetchSemanticsNodes().isNotEmpty() }
        ui.onNodeWithText("MOB-07 Альфа").assertIsDisplayed()
        runBlocking { assertEquals(null, connection.load()) }
        ui.onNodeWithText("Подключиться", substring = false).performScrollTo().performClick()
        ui.waitUntil(20_000) { ui.onAllNodes(hasText("Мои отчёты")).fetchSemanticsNodes().isNotEmpty() }
        ui.onNodeWithText("Мои отчёты").assertIsDisplayed()
        runBlocking { assertNotNull(connection.load()?.reportOwner) }
        ui.onNodeWithText("Профиль").performClick()
        ui.onNodeWithText("Отключиться").performClick()
        ui.onNode(hasText("Отключиться") and hasAnyAncestor(isDialog())).performClick()
        ui.waitUntil(10_000) { ui.onAllNodes(hasText("Сканировать QR")).fetchSemanticsNodes().isNotEmpty() }
    }
}
