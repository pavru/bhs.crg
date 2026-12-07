package ru.bimhouse.crg.field.entry

import androidx.activity.compose.setContent
import androidx.compose.material3.MaterialTheme
import androidx.compose.runtime.Composable
import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.junit4.createEmptyComposeRule
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.core.app.ActivityScenario
import org.junit.Assert.assertEquals
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import ru.bimhouse.crg.field.join.ExchangeCompatibility
import ru.bimhouse.crg.field.join.FieldInfo
import java.util.concurrent.atomic.AtomicInteger

@RunWith(AndroidJUnit4::class)
class FieldUpdateCardTest {
    @get:Rule val compose = createEmptyComposeRule()

    @Test
    fun offlineShowsLastKnownPauseWithoutOfferingADownload() = show({
        FieldUpdateCard(FieldUpdateUi(), FieldCompatibilityStatus(ExchangeCompatibility.BELOW_MINIMUM),
            online = false, details = true, download = {}, retry = {})
    }) {
        compose.onNodeWithText("Для отправки нужно обновление").assertIsDisplayed()
        compose.onNodeWithText("Скачать обновление").assertDoesNotExist()
    }

    @Test
    fun recommendationStartsDownloadOnlyAfterTheUserConfirms() {
        val requests = AtomicInteger()
        val info = FieldInfo("Тест", protocolVersions = listOf(1), minimumSenderVersionCode = 1, androidReleaseVersionCode = 3001000)
        val digest = "a".repeat(64)
        val apk = fieldSyncJson.decodeFromString<FieldApk>("""
            {"versionCode":3001000,"versionName":"3.1.0","applicationId":"biz.bimhouse.crg.fieldapp",
            "minSdk":26,"protocolVersions":[1],"signerSha256":"$digest","sha256":"$digest",
            "apkPath":"/m/apk/$digest/bhs-crg-field.apk"}
        """.trimIndent())
        val ui = FieldUpdateUi(FieldApkCheck(info, apk), installed = 3000000)
        show({ FieldUpdateCard(ui, download = { requests.incrementAndGet() }, retry = {}) }) {
            compose.onNodeWithText("Доступно обновление").assertIsDisplayed()
            compose.onNodeWithText("Скачать обновление").performClick()
            compose.onNodeWithText("Отмена").performClick()
            assertEquals(0, requests.get())
            compose.onNodeWithText("Скачать обновление").performClick()
            compose.onNodeWithText("Скачать", substring = false).performClick()
            assertEquals(1, requests.get())
        }
    }

    private fun show(content: @Composable () -> Unit, check: () -> Unit) =
        ActivityScenario.launch(EntryActivity::class.java).use { scenario ->
            scenario.onActivity { it.setContent { MaterialTheme(content = content) } }
            check()
        }
}
