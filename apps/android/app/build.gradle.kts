import java.security.KeyStore
import java.security.MessageDigest
import java.security.cert.X509Certificate
import java.io.File

plugins { id("com.android.application") }

val releaseSigner = mapOf(
    "store" to System.getenv("WV_ANDROID_RELEASE_KEYSTORE"),
    "storePassword" to System.getenv("WV_ANDROID_RELEASE_STORE_PASSWORD"),
    "alias" to System.getenv("WV_ANDROID_RELEASE_KEY_ALIAS"),
    "keyPassword" to System.getenv("WV_ANDROID_RELEASE_KEY_PASSWORD"),
    "fingerprint" to System.getenv("WV_ANDROID_RELEASE_CERT_SHA256")
)
val publisherSigningGate = tasks.register("validatePublisherSigning") {
    doLast {
        require(releaseSigner.values.all { !it.isNullOrBlank() }) {
            "Publisher signing is not configured. Set the WV_ANDROID_RELEASE_* credentials and pinned certificate fingerprint; debug signing is never a release fallback."
        }
        val keystore = KeyStore.getInstance(File(releaseSigner.getValue("store")!!), releaseSigner.getValue("storePassword")!!.toCharArray())
        val certificate = keystore.getCertificate(releaseSigner.getValue("alias")) as? X509Certificate
            ?: error("Publisher signing certificate was not found.")
        val expected = releaseSigner.getValue("fingerprint")!!.replace(":", "").lowercase()
        val actual = MessageDigest.getInstance("SHA-256").digest(certificate.encoded).joinToString("") { "%02x".format(it.toInt() and 255) }
        require(expected.matches(Regex("[0-9a-f]{64}")) && expected == actual) { "Publisher signing certificate does not match its pinned SHA-256 fingerprint." }
        require(!certificate.subjectX500Principal.name.contains("Android Debug", ignoreCase = true)) { "The Android debug certificate cannot sign a publisher release." }
        certificate.checkValidity()
    }
}
kotlin {
    jvmToolchain(17)
    compilerOptions { allWarningsAsErrors.set(true) }
}
android {
    namespace = "lt.walletvault.phone"
    compileSdk = 37
    defaultConfig { testInstrumentationRunner = "lt.walletvault.phone.AddressProtectionInstrumentation" }
    defaultConfig { applicationId = "lt.walletvault.phone"; minSdk = 30; targetSdk = 37; versionCode = 62; versionName = "0.3.60-dev"; ndk { abiFilters += "arm64-v8a" } }
    lint {
        abortOnError = true
        warningsAsErrors = true
        // Phone builds ship only the ARM64 native bridge. ChromeOS x86_64 is outside the supported targets.
        disable += "ChromeOsAbiSupport"
    }
    buildFeatures { buildConfig = true }
    // Fixed release metadata, not the date on which the user opens the app.
    defaultConfig { buildConfigField("String", "RELEASE_DATE", "\"2027-01-01\"") }
    compileOptions { sourceCompatibility = JavaVersion.VERSION_17; targetCompatibility = JavaVersion.VERSION_17 }
    testOptions { unitTests.isIncludeAndroidResources = true }
    packaging { jniLibs.useLegacyPackaging = true }
    signingConfigs {
        create("publisher") {
            if (releaseSigner.values.all { !it.isNullOrBlank() }) {
                storeFile = file(releaseSigner.getValue("store")!!)
                storePassword = releaseSigner.getValue("storePassword")
                keyAlias = releaseSigner.getValue("alias")
                keyPassword = releaseSigner.getValue("keyPassword")
                enableV2Signing = true
                enableV3Signing = true
            }
        }
    }
    buildTypes {
        getByName("debug") { isDebuggable = false }
        getByName("release") {
            isDebuggable = false
            isMinifyEnabled = true
            isShrinkResources = true
            signingConfig = signingConfigs.getByName("publisher")
            proguardFiles(getDefaultProguardFile("proguard-android-optimize.txt"), "proguard-rules.pro")
        }
        create("validation") {
            initWith(getByName("debug"))
            applicationIdSuffix = ".validation"
            versionNameSuffix = "-validation"
            matchingFallbacks += listOf("debug")
            signingConfig = signingConfigs.getByName("debug")
            isDebuggable = false
        }
    }
}
tasks.matching { it.name in setOf("assembleRelease", "bundleRelease", "packageRelease", "validateSigningRelease", "installRelease") }.configureEach {
    dependsOn(publisherSigningGate)
}
dependencies {
    testImplementation("junit:junit:4.13.2")
    testRuntimeOnly("net.java.dev.jna:jna:5.19.1@jar") // Host JNI for real native-core tests, never packaged in the APK.
    testImplementation("org.robolectric:robolectric:4.18.1")
    implementation("androidx.fragment:fragment-ktx:1.9.2")
    implementation("com.journeyapps:zxing-android-embedded:4.3.0")
    implementation("net.java.dev.jna:jna:5.19.1@aar")
}

tasks.withType<org.gradle.api.tasks.testing.Test>().configureEach {
    maxHeapSize = "1024m"
    maxParallelForks = 1
    jvmArgs("--add-exports=java.base/jdk.internal.ref=ALL-UNNAMED")
    systemProperty("walletvault.usbSetupFixture", System.getenv("WV_USB_SETUP_TEST_FIXTURE") ?: rootProject.rootDir.resolve("../../local/usb0311-setup-fixture.json").absolutePath)
    systemProperty("walletvault.moneroExchangeFixture", System.getenv("WV_MONERO_EXCHANGE_TEST_FIXTURE") ?: rootProject.rootDir.resolve("../../local/monero-exchange.test.json").absolutePath)
    systemProperty("walletvault.pinChangeFixture", System.getenv("WV_PIN_CHANGE_TEST_FIXTURE") ?: rootProject.rootDir.resolve("../../local/phone-pin-change.test.json").absolutePath)
    systemProperty("walletvault.exportFixture", System.getenv("WV_EXPORT_TEST_FIXTURE") ?: rootProject.rootDir.resolve("../../local/key-export-phone.test.json").absolutePath)
    systemProperty("walletvault.tpmFixture", rootProject.rootDir.resolve("../../local/tpm039-optical-fixture.json").absolutePath)
    systemProperty("walletvault.tpmQrDirectory", rootProject.rootDir.resolve("../../local/ui0311-captures").absolutePath)
    systemProperty("walletvault.usbRequestFixture", System.getenv("WV_USB_REQUEST_TEST_FIXTURE") ?: rootProject.rootDir.resolve("../../local/usb038-public-request.json").absolutePath)
    systemProperty("walletvault.opticalFixture", rootProject.rootDir.resolve("../../local/ui037-optical-fixture.json").absolutePath)
    systemProperty("walletvault.windowsQrDirectory", rootProject.rootDir.resolve("../../local/ui038-captures").absolutePath)
    systemProperty("walletvault.uiOutput", System.getenv("WV_ANDROID_UI_OUTPUT") ?: rootProject.rootDir.resolve("../../local/ui0343-android-captures").absolutePath)
    systemProperty("uniffi.component.wv_phone_bridge.libraryOverride", rootProject.rootDir.resolve("../../target/debug/libwv_phone_bridge.so").absolutePath)
    systemProperty("robolectric.dependency.repo.url", "https://repo.maven.apache.org/maven2")
}

tasks.withType<org.gradle.api.tasks.testing.Test>().configureEach {
    // Robolectric's native graphics extraction can exceed a small host /tmp
    // quota. Keep test-only temporary data in this ignored build directory.
    val testTemp = layout.buildDirectory.dir("tmp/$name/runtime").get().asFile
    systemProperty("java.io.tmpdir", testTemp.absolutePath)
    doFirst {
        testTemp.mkdirs()
        testTemp.setReadable(false, false); testTemp.setWritable(false, false); testTemp.setExecutable(false, false)
        testTemp.setReadable(true, true); testTemp.setWritable(true, true); testTemp.setExecutable(true, true)
    }
}
