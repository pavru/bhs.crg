package ru.bimhouse.crg.field.join

import android.accessibilityservice.AccessibilityServiceInfo
import android.view.accessibility.AccessibilityNodeInfo
import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.hasText
import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import androidx.compose.ui.test.performScrollTo
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import ru.bimhouse.crg.field.entry.EntryActivity

@RunWith(AndroidJUnit4::class)
class JoinUiTest {
    @get:Rule val ui = createAndroidComposeRule<EntryActivity>()

    @Test
    fun manualInvitationCanChoosePinnedOrExplicitHttpWithoutOpeningTheCamera() {
        openConnectionScreen()
        ui.onNodeWithText("Ввести вручную").performClick()
        ui.onNodeWithText("Данные приглашения").assertIsDisplayed()
        ui.onNodeWithText("HTTPS · Внутренний сертификат").performScrollTo().performClick()
        ui.onNodeWithText("Отпечаток ключа").performScrollTo().assertIsDisplayed()
        ui.onNodeWithText("HTTP · Без шифрования").performScrollTo().performClick()
        ui.onNodeWithText("HTTP · Данные передаются без шифрования").performScrollTo().assertIsDisplayed()
        ui.onNodeWithText("Назад").performScrollTo().performClick()
        ui.onNodeWithText("Сканировать QR").assertIsDisplayed()
    }

    @Test
    fun decliningCameraPermissionOffersManualEntry() {
        openConnectionScreen()
        val automation = InstrumentationRegistry.getInstrumentation().uiAutomation
        automation.serviceInfo = automation.serviceInfo.apply {
            flags = flags or AccessibilityServiceInfo.FLAG_REPORT_VIEW_IDS or
                AccessibilityServiceInfo.FLAG_RETRIEVE_INTERACTIVE_WINDOWS
        }
        ui.onNodeWithText("Сканировать QR").performClick()
        ui.waitUntil(15_000) {
            automation.windows.any { window -> window.root?.let(::denyPermission) == true }
            runCatching {
                ui.onAllNodes(hasText("Данные приглашения")).fetchSemanticsNodes().isNotEmpty()
            }.getOrDefault(false)
        }
        ui.onNodeWithText("Адрес сервера").assertIsDisplayed()
    }

    private fun openConnectionScreen() {
        ui.waitUntil(10_000) { ui.onAllNodes(hasText("Профиль")).fetchSemanticsNodes().isNotEmpty() }
        ui.onNodeWithText("Профиль").performClick()
        ui.onNodeWithText("Подключиться к компании").performClick()
    }

    private fun denyPermission(node: AccessibilityNodeInfo): Boolean {
        if (node.viewIdResourceName?.substringAfter(":id/")?.startsWith("permission_deny") == true &&
            node.packageName?.let { it.endsWith("permissioncontroller") || it == "com.android.packageinstaller" } == true
        ) {
            return node.performAction(AccessibilityNodeInfo.ACTION_CLICK)
        }
        return (0 until node.childCount).any { index -> node.getChild(index)?.let(::denyPermission) == true }
    }
}
