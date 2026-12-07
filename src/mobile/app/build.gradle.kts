import groovy.json.JsonSlurper
import javax.xml.parsers.DocumentBuilderFactory

plugins {
    id("com.android.application") version "9.4.1"
    id("com.google.devtools.ksp") version "2.3.6"
    id("org.jetbrains.kotlin.plugin.serialization") version "2.2.10"
    id("org.jetbrains.kotlin.plugin.compose") version "2.2.10"
    id("androidx.room") version "2.8.5"
}

val productVersion = providers.fileContents(
    rootProject.layout.projectDirectory.file("../server/Directory.Build.props"),
).asText.map { props ->
    val project = DocumentBuilderFactory.newInstance().newDocumentBuilder()
        .parse(props.byteInputStream()).documentElement
    val versions = project.getElementsByTagName("Version")
    require(versions.length == 1) { "Expected one Version in Directory.Build.props" }
    versions.item(0).textContent.trim()
}.get()
fun androidVersionCode(version: String): Int? {
    val parts = version.split('.')
    if (parts.size != 3 || parts.any { !it.matches(Regex("0|[1-9][0-9]{0,3}")) }) return null
    val (major, minor, patch) = parts.map(String::toInt)
    val code = major * 1_000_000L + minor * 1_000 + patch
    return if (minor < 1_000 && patch < 1_000 && code in 1..2_100_000_000) code.toInt() else null
}
val productVersionCode = requireNotNull(androidVersionCode(productVersion)) {
    "Version $productVersion cannot be encoded as an Android versionCode"
}
val versionCases = rootProject.file("../../docs/field/android-version-codes.json")
val verifyAndroidVersionCodes = tasks.register("verifyAndroidVersionCodes") {
    inputs.file(versionCases)
    doLast {
        val cases = JsonSlurper().parse(versionCases) as Map<*, *>
        for ((version, code) in cases) {
            check(androidVersionCode(version as String) == code) { "Unexpected Android code for $version" }
        }
    }
}
tasks.matching { it.name == "check" }.configureEach { dependsOn(verifyAndroidVersionCodes) }

android {
    namespace = "ru.bimhouse.crg.field"
    compileSdk = 36

    buildFeatures {
        compose = true
    }

    defaultConfig {
        applicationId = "biz.bimhouse.crg.fieldapp"
        minSdk = 26
        targetSdk = 36
        versionCode = productVersionCode
        versionName = productVersion
        testInstrumentationRunner = "androidx.test.runner.AndroidJUnitRunner"
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
}

room {
    schemaDirectory("$projectDir/schemas")
}

val submissionCases = rootProject.file("../server/BHS.CRG.Modules.Work/Submission/SubmissionCases.json")
val publishedProtocols = project.file("src/main/assets/field-protocols.json")

androidComponents {
    onVariants { variant ->
        variant.hostTests.values.forEach { hostTest ->
            hostTest.configureTestTask { test ->
                test.inputs.file(submissionCases)
                test.systemProperty("submissionCasesFile", submissionCases.absolutePath)
                test.inputs.file(publishedProtocols)
                test.systemProperty("publishedFieldProtocolsFile", publishedProtocols.absolutePath)
            }
        }
    }
}

dependencies {
    val compose = platform("androidx.compose:compose-bom:2026.02.00")
    implementation(compose)
    androidTestImplementation(compose)
    implementation("androidx.activity:activity-compose:1.12.4")
    implementation("androidx.compose.material3:material3")
    implementation("androidx.compose.material:material-icons-core")
    implementation("androidx.lifecycle:lifecycle-viewmodel-ktx:2.10.0")
    implementation("androidx.room:room-runtime:2.8.5")
    implementation("androidx.exifinterface:exifinterface:1.4.2")
    implementation("androidx.work:work-runtime-ktx:2.11.2")
    ksp("androidx.room:room-compiler:2.8.5")
    implementation("org.jetbrains.kotlinx:kotlinx-serialization-json:1.9.0")
    implementation("com.journeyapps:zxing-android-embedded:4.3.0")

    testImplementation("junit:junit:4.13.2")
    androidTestImplementation("androidx.test.ext:junit:1.3.0")
    androidTestImplementation("androidx.test:runner:1.7.0")
    androidTestImplementation("androidx.room:room-testing:2.8.5")
    androidTestImplementation("androidx.compose.ui:ui-test-junit4")
}
