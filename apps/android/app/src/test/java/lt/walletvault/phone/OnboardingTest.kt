package lt.walletvault.phone

import android.app.KeyguardManager
import android.app.Activity
import android.app.admin.DevicePolicyManager
import android.content.Intent
import android.text.method.PasswordTransformationMethod
import android.view.View
import android.view.ViewGroup
import android.view.inputmethod.EditorInfo
import android.widget.Button
import android.widget.EditText
import android.widget.TextView
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test
import org.junit.Before
import org.robolectric.RuntimeEnvironment
import org.robolectric.Shadows.shadowOf
import org.junit.runner.RunWith
import org.robolectric.Robolectric
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import org.robolectric.annotation.GraphicsMode
import android.graphics.Bitmap
import android.graphics.Canvas
import java.io.File

@GraphicsMode(GraphicsMode.Mode.NATIVE)
@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34], qualifiers = "w411dp-h891dp-420dpi")
class OnboardingTest {
    @Before fun allowDeclaredNormalPermissions() {
        val application = RuntimeEnvironment.getApplication()
        shadowOf(application).grantPermissions("android.permission.HIDE_OVERLAY_WINDOWS")
        shadowOf(application.getSystemService(android.content.Context.KEYGUARD_SERVICE) as KeyguardManager).setIsDeviceSecure(true)
    }
    private fun all(view: View): List<View> = listOf(view) + if (view is ViewGroup) (0 until view.childCount).flatMap { all(view.getChildAt(it)) } else emptyList()
    private fun capture(activity: MainActivity, name: String) {
        val view = activity.window.decorView
        view.measure(View.MeasureSpec.makeMeasureSpec(1080, View.MeasureSpec.EXACTLY), View.MeasureSpec.makeMeasureSpec(2340, View.MeasureSpec.EXACTLY)); view.layout(0, 0, 1080, 2340)
        val image = Bitmap.createBitmap(1080, 2340, Bitmap.Config.ARGB_8888); view.draw(Canvas(image))
        val folder = File(requireNotNull(System.getProperty("walletvault.uiOutput"))); folder.mkdirs()
        File(folder, name).outputStream().use { image.compress(Bitmap.CompressFormat.PNG, 100, it) }; image.recycle()
    }
    private fun showPair(activity: MainActivity, key: String = "11".repeat(32)) {
        val method = MainActivity::class.java.getDeclaredMethod("connectOptical", String::class.java).apply { isAccessible = true }
        method.invoke(activity, JSONObject().put("protocol", "WalletVault/ManualPair/3").put("desktop_public", key).put("session_id", java.util.UUID.randomUUID().toString()).put("challenge", DeviceEnvelope.encode(ByteArray(32) { 34 })).put("issued_ms", 1000).put("expires_ms", 601000).toString())
    }
    @Test fun singleScanEntryHasNoManualSetupGate() {
        val controller = Robolectric.buildActivity(MainActivity::class.java).setup().visible()
        val activity = controller.get(); val views = all(activity.window.decorView)
        assertEquals(listOf("Scan QR code", "Start USB setup"), views.filterIsInstance<Button>().map { it.text.toString() })
        assertFalse(File(activity.filesDir, "phone-store.device").exists())
        assertTrue(views.filterIsInstance<Button>().all { it.isEnabled })
        capture(activity, "android-idle.png")
        assertFalse(views.filterIsInstance<TextView>().any {it.text.toString().startsWith("v"+BuildConfig.VERSION_NAME)})
        val settings=views.filterIsInstance<android.widget.ImageButton>().single {it.contentDescription=="Settings"}
        assertEquals((settings.parent as ViewGroup).width,settings.right)
        val buttons = views.filterIsInstance<Button>()
        val cards = buttons.map { it.parent as ViewGroup }
        assertEquals(2, cards.distinct().size)
        assertEquals(cards[0].width, cards[1].width)
        assertEquals(cards[0].height, cards[1].height)
        assertTrue(cards.all { it.height > 0 })
        assertTrue(buttons.all { it.bottom <= (it.parent as ViewGroup).height - (it.parent as ViewGroup).paddingBottom })
        assertFalse(views.filterIsInstance<TextView>().any { it.text == "LOCAL ONLY" })
        assertFalse(views.filterIsInstance<TextView>().any { it.text == "OFFLINE" || it.text == "Approve securely" || it.text.contains("Ready to scan a PC request") })
        assertTrue(all(cards[0]).filterIsInstance<TextView>().any { it.text == "Connect with QR" })
        assertTrue(all(cards[1]).filterIsInstance<TextView>().any { it.text == "Connect with USB" })
        settings.performClick()
        assertTrue(all(activity.window.decorView).filterIsInstance<TextView>().any {
            it.text.toString().startsWith("v"+BuildConfig.VERSION_NAME)
        })
        capture(activity,"android-settings.png")
        activity.onBackPressedDispatcher.onBackPressed()
        assertFalse(all(activity.window.decorView).filterIsInstance<TextView>().any {
            it.text.toString().startsWith("v"+BuildConfig.VERSION_NAME) || it.text.contains("Action cancelled")
        })
        controller.pause().stop().destroy()
    }
    @Test fun firstQrShowsFocusableInlinePinAndConfirmation() {
        val controller = Robolectric.buildActivity(MainActivity::class.java).setup().visible(); val activity = controller.get()
        android.provider.Settings.System.putInt(activity.contentResolver, android.provider.Settings.System.TEXT_SHOW_PASSWORD, 1)
        showPair(activity)
        val inputs = all(activity.window.decorView).filterIsInstance<EditText>()
        assertEquals(2, inputs.size)
        capture(activity, "android-first-pin.png")
        val proceed = all(activity.window.decorView).filterIsInstance<Button>().single { it.text == "Proceed" }
        val gap = (12 * activity.resources.displayMetrics.density).toInt()
        assertEquals(gap, inputs[1].top - inputs[0].bottom)
        assertEquals(gap, proceed.top - inputs[1].bottom)
        // Emulate the first window focus arriving after the QR form has been laid out.
        controller.windowFocusChanged(true)
        shadowOf(android.os.Looper.getMainLooper()).idleFor(java.time.Duration.ofMillis(600))
        val keyboard = activity.getSystemService(android.content.Context.INPUT_METHOD_SERVICE) as android.view.inputmethod.InputMethodManager
        assertTrue("Inline PIN must request the keyboard", shadowOf(keyboard).isSoftInputVisible)
        assertTrue(inputs[0].hasFocus()); assertTrue(inputs[0].showSoftInputOnFocus)
        assertFalse(inputs[0].isSaveEnabled)
        assertEquals(EditorInfo.IME_ACTION_DONE, inputs[1].imeOptions and EditorInfo.IME_MASK_ACTION)
        assertEquals("Proceed", all(activity.window.decorView).filterIsInstance<Button>().single { it.visibility == View.VISIBLE }.text)
        for (field in inputs) {
            field.requestFocus()
            for (digit in "72645183") {
                field.text.append(digit)
                capture(activity, "android-masked-pin.png")
                val displayed = field.layout.text
                assertTrue("No typed digit, including the last one, may be echoed", (0 until displayed.length).all { displayed[it] == '•' })
            }
            assertTrue(field.transformationMethod is PasswordTransformationMethod)
            assertEquals("••••••••", field.transformationMethod.getTransformation(field.text, field).toString())
        }
        capture(activity, "android-masked-pin.png")
        assertFalse(all(activity.window.decorView).filterIsInstance<TextView>().any {
            it.text.contains("First use") || it.text.contains("8 random digits recommended")
        })
        controller.pause().stop().destroy()
    }
    @Test fun invalidOrMismatchedSetupPinStaysOnSamePageWithoutCreatingStore() {
        val controller = Robolectric.buildActivity(MainActivity::class.java).setup().visible(); val activity = controller.get(); showPair(activity)
        val inputs = all(activity.window.decorView).filterIsInstance<EditText>(); inputs[0].setText("123"); inputs[1].setText("123")
        all(activity.window.decorView).filterIsInstance<Button>().single { it.text == "Proceed" }.performClick()
        assertNotNull(inputs[0].error); assertTrue(inputs[0].hasFocus())
        inputs[0].setText("72645183"); inputs[1].setText("72645184"); inputs[1].onEditorAction(EditorInfo.IME_ACTION_DONE)
        assertNotNull(inputs[1].error); assertTrue(inputs[1].hasFocus()); assertEquals("", inputs[1].text.toString())
        assertFalse(File(activity.filesDir, "phone-store.device").exists())
        activity.onBackPressedDispatcher.onBackPressed()
        assertTrue(inputs.all { it.text.isEmpty() }); assertEquals(2, all(activity.window.decorView).filterIsInstance<Button>().size)
        controller.pause().stop().destroy()
    }
    @Test fun missingAndroidScreenLockShowsSetupBeforePinOrStoreCreation() {
        val controller = Robolectric.buildActivity(MainActivity::class.java).setup().visible(); val activity = controller.get()
        val keyguard = activity.getSystemService(android.content.Context.KEYGUARD_SERVICE) as KeyguardManager
        shadowOf(keyguard).setIsDeviceSecure(false)
        showPair(activity)
        assertTrue(all(activity.window.decorView).filterIsInstance<EditText>().isEmpty())
        assertFalse(File(activity.filesDir, "phone-store.device").exists())
        val button = all(activity.window.decorView).filterIsInstance<Button>().single { it.visibility == View.VISIBLE }
        assertEquals("Set up screen lock", button.text.toString())
        assertFalse(all(activity.window.decorView).filterIsInstance<TextView>().any { it.text.contains("java.lang.") })
        capture(activity, "android-secure-lock-required.png")
        button.performClick()
        val started = shadowOf(activity).nextStartedActivityForResult
        assertEquals(DevicePolicyManager.ACTION_SET_NEW_PASSWORD, started.intent.action)
        shadowOf(keyguard).setIsDeviceSecure(true)
        shadowOf(activity).receiveResult(started.intent, Activity.RESULT_OK, null)
        shadowOf(android.os.Looper.getMainLooper()).idle()
        assertEquals(2, all(activity.window.decorView).filterIsInstance<EditText>().size)
        assertEquals("Proceed", all(activity.window.decorView).filterIsInstance<Button>().single { it.visibility == View.VISIBLE }.text)
        controller.pause().stop().destroy()
    }
    @Test fun pairingIdentityUsesTheSameGroupedPublicKeyAsWindows() {
        val controller = Robolectric.buildActivity(MainActivity::class.java).setup().visible(); val activity = controller.get()
        val key = "0123456789abcdef".repeat(4); showPair(activity, key)
        val grouped = "01234567 89ABCDEF 01234567 89ABCDEF\n01234567 89ABCDEF 01234567 89ABCDEF"
        assertTrue(all(activity.window.decorView).filterIsInstance<TextView>().any { it.text.contains(grouped) })
        assertTrue(all(activity.window.decorView).filterIsInstance<TextView>().any { it.text.contains("must match Windows") })
        controller.pause().stop().destroy()
    }
    @Test fun vendorSecureLockErrorIsExplainedWithoutJavaExceptionText() {
        val controller = Robolectric.buildActivity(MainActivity::class.java).setup().visible(); val activity = controller.get()
        MainActivity::class.java.getDeclaredMethod("fail", String::class.java).apply { isAccessible = true }.invoke(activity, "java.lang.IllegalStateException: Secure lock screen must be enabled to create keys requiring user authentication")
        shadowOf(android.os.Looper.getMainLooper()).idle()
        val text = all(activity.window.decorView).filterIsInstance<TextView>().joinToString(" ") { it.text }
        assertFalse(text.contains("java.lang")); assertTrue(text.contains("Android screen lock"))
        assertFalse(File(activity.filesDir, "phone-store.device").exists())
        controller.pause().stop().destroy()
    }
    @Test fun responseHidesScannerAndBackReturnsToTheSingleScanEntry() {
        val controller = Robolectric.buildActivity(MainActivity::class.java).setup().visible(); val activity = controller.get()
        MainActivity::class.java.getDeclaredMethod("showResponse", JSONObject::class.java, java.lang.Boolean.TYPE).apply { isAccessible = true }.invoke(activity, JSONObject().put("code", "SYNTHETIC-RESPONSE-NOT-A-KEY"), true)
        assertEquals(0, all(activity.window.decorView).filterIsInstance<Button>().count { it.visibility == View.VISIBLE })
        assertTrue(all(activity.window.decorView).filterIsInstance<TextView>().any { it.text.contains("Back") })
        activity.onBackPressedDispatcher.onBackPressed()
        assertEquals(listOf("Scan QR code", "Start USB setup"), all(activity.window.decorView).filterIsInstance<Button>().filter { it.visibility == View.VISIBLE }.map { it.text.toString() })
        assertFalse(all(activity.window.decorView).filterIsInstance<TextView>().any { it.text.contains("SYNTHETIC-RESPONSE") })
        controller.pause().stop().destroy()
    }
    @Test fun invalidPublicQrNeverInitializesStorageOrRequestsPin() {
        val controller = Robolectric.buildActivity(MainActivity::class.java).setup().visible(); val activity = controller.get(); showPair(activity, "not-a-key")
        assertTrue(all(activity.window.decorView).filterIsInstance<EditText>().isEmpty())
        assertFalse(File(activity.filesDir, "phone-store.device").exists())
        assertTrue(all(activity.window.decorView).filterIsInstance<TextView>().any { it.text.contains("Action failed") })
        controller.pause().stop().destroy()
    }
    @Test fun walletPinIsNamedExplicitlyAndBackgroundingClearsIt() {
        val controller = Robolectric.buildActivity(MainActivity::class.java).setup().visible(); val activity = controller.get(); showPair(activity)
        val inputs = all(activity.window.decorView).filterIsInstance<EditText>()
        assertEquals("New PIN", inputs[0].hint)
        assertEquals("New WalletVault PIN", inputs[0].contentDescription)
        assertEquals("Repeat PIN", inputs[1].hint)
        assertEquals("Repeat WalletVault PIN", inputs[1].contentDescription)
        inputs[0].setText("72645183"); controller.pause()
        assertTrue(inputs.all { it.text.isEmpty() })
        controller.stop().destroy()
    }
    @Test fun nativePinFailureIsExplainedAndNeverPresentedAsApproval() {
        val controller = Robolectric.buildActivity(MainActivity::class.java).setup().visible(); val activity = controller.get()
        val rejected: (String) -> Unit = { MainActivity::class.java.getDeclaredMethod("fail", String::class.java).apply { isAccessible = true }.invoke(activity, "Authentication failed: wrong factor, password, or modified data"); Unit }
        MainActivity::class.java.getDeclaredMethod("showPin", String::class.java, String::class.java, java.lang.Boolean.TYPE, java.lang.Boolean.TYPE, kotlin.jvm.functions.Function1::class.java).apply { isAccessible = true }.invoke(activity, "Approve", "Synthetic PIN rejection", false, false, rejected)
        val pin = all(activity.window.decorView).filterIsInstance<EditText>().single(); pin.setText("72645183"); pin.onEditorAction(android.view.inputmethod.EditorInfo.IME_ACTION_DONE)
        shadowOf(android.os.Looper.getMainLooper()).idle()
        val text = all(activity.window.decorView).filterIsInstance<TextView>().joinToString(" ") { it.text }
        assertTrue(text.contains("Incorrect WalletVault PIN")); assertTrue(text.contains("No response was created"))
        assertTrue(all(activity.window.decorView).filterIsInstance<EditText>().isEmpty())
        capture(activity, "android-wrong-walletvault-pin.png")
        controller.pause().stop().destroy()
    }
    @Test fun tenMinutePhoneFlowExpiryClearsPinAndDoesNotCreateAStore() {
        val controller = Robolectric.buildActivity(MainActivity::class.java).setup().visible(); val activity = controller.get(); showPair(activity)
        val fields = all(activity.window.decorView).filterIsInstance<EditText>(); fields[0].setText("72645183")
        shadowOf(android.os.Looper.getMainLooper()).idleFor(java.time.Duration.ofMinutes(5))
        assertTrue(fields[0].text.isNotEmpty())
        shadowOf(android.os.Looper.getMainLooper()).idleFor(java.time.Duration.ofMinutes(5))
        assertTrue(fields.all { it.text.isEmpty() }); assertFalse(File(activity.filesDir, "phone-store.device").exists())
        assertTrue(all(activity.window.decorView).filterIsInstance<TextView>().any { it.text.contains("Session expired") })
        controller.pause().stop().destroy()
    }

    @Test fun finalPairingResultAsksForComparisonInsteadOfEnteringAnotherResponse() {
        val controller = Robolectric.buildActivity(MainActivity::class.java).setup().visible(); val activity = controller.get()
        MainActivity::class.java.getDeclaredMethod("showResponse", JSONObject::class.java, java.lang.Boolean.TYPE, java.lang.Boolean.TYPE).apply { isAccessible = true }
            .invoke(activity, JSONObject().put("code", "").put("words", "0123456789abcdef0123"), false, true)
        val text = all(activity.window.decorView).filterIsInstance<TextView>().joinToString(" ") { it.text }
        assertTrue(text.contains("Do not type this comparison code")); assertTrue(text.contains("Windows")); assertFalse(text.contains("Enter the response"))
        assertEquals(0, all(activity.window.decorView).filterIsInstance<Button>().count { it.visibility == View.VISIBLE })
        capture(activity, "android-pair-comparison.png")
        controller.pause().stop().destroy()
    }

    @Test fun pairingConfirmationShowsRecoveryInstructionsAndNoScanButton() {
        val controller = Robolectric.buildActivity(MainActivity::class.java).setup().visible(); val activity = controller.get()
        val reply = JSONObject().put("code", "").put("words", "0123456789abcdef0123").put("recovery_phrase", (1..24).joinToString(" ") { "exampleword" })
        MainActivity::class.java.getDeclaredMethod("showResponse", JSONObject::class.java, java.lang.Boolean.TYPE, java.lang.Boolean.TYPE).apply { isAccessible = true }.invoke(activity, reply, false, true)
        val text = all(activity.window.decorView).filterIsInstance<TextView>().joinToString(" ") { it.text }
        assertTrue(text.contains("ALL THREE")); assertTrue(text.contains("ORIGINAL WalletVault PIN")); assertTrue(text.contains("24. exampleword"))
        assertFalse(reply.has("recovery_phrase"))
        assertEquals(listOf("Save recovery phrase to a file"),
            all(activity.window.decorView).filterIsInstance<Button>().filter { it.visibility == View.VISIBLE }.map { it.text.toString() })
        assertTrue(activity.window.attributes.flags and android.view.WindowManager.LayoutParams.FLAG_SECURE != 0)
        capture(activity, "android-recovery-phrase-synthetic.png")
        activity.onBackPressedDispatcher.onBackPressed()
        assertFalse(all(activity.window.decorView).filterIsInstance<TextView>().any { it.text.contains("exampleword") })
        controller.pause().stop().destroy()
    }

    @Test fun legacyUnlockReplacesCameraAndWaitsForForegroundBeforeShowingWalletPin() {
        val controller = Robolectric.buildActivity(MainActivity::class.java).setup().visible(); val activity = controller.get()
        val key = javax.crypto.spec.SecretKeySpec(ByteArray(32) { (it + 5).toByte() }, "AES")
        val file = android.util.AtomicFile(File(activity.filesDir, "phone-store.device"))
        val cipher = javax.crypto.Cipher.getInstance("AES/GCM/NoPadding"); cipher.init(javax.crypto.Cipher.ENCRYPT_MODE, key)
        val original = JSONObject().put("iv", DeviceEnvelope.encode(cipher.iv)).put("ciphertext", DeviceEnvelope.encode(cipher.doFinal("synthetic opened state".toByteArray()))).toString()
        file.baseFile.writeText(original)
        var foreground = true; var launches = 0; var approve: (() -> Unit)? = null
        val handler = android.os.Handler(android.os.Looper.getMainLooper())
        val flow = AuthenticationFlow(post = { task -> handler.post { task() }; Unit },
            after = { delay, task -> handler.postDelayed({ task() }, delay); Unit }, ready = { foreground },
            launch = { approved, _, success, _ -> launches++; approve = { success(approved) }; {} },
            busyChanged = {}, error = { fail(it) })
        val authorize = MainActivity::class.java.getDeclaredMethod("authenticate", javax.crypto.Cipher::class.java, String::class.java, kotlin.jvm.functions.Function1::class.java).apply { isAccessible = true }
        val storage = DeviceStorage(file, { key }) { approved, reason, done -> authorize.invoke(activity, approved, reason, done) }
        // Replace dependencies only in the host test. The shipped APK has no test bypass.
        MainActivity::class.java.getDeclaredField("authentication\$delegate").apply { isAccessible = true }.set(activity, lazyOf(flow))
        MainActivity::class.java.getDeclaredField("deviceStorage\$delegate").apply { isAccessible = true }.set(activity, lazyOf(storage))
        showPair(activity); shadowOf(android.os.Looper.getMainLooper()).idle()
        assertEquals(1, launches)
        assertTrue(all(activity.window.decorView).filterIsInstance<TextView>().any { it.text.contains("Phone storage protection") })
        assertTrue(all(activity.window.decorView).filterIsInstance<TextView>().any { it.text.contains("Waiting for Android authentication") })
        assertEquals(0, all(activity.window.decorView).filterIsInstance<Button>().count { it.visibility == View.VISIBLE })
        assertTrue(all(activity.window.decorView).filterIsInstance<EditText>().isEmpty())
        capture(activity, "android-system-auth-wait.png")
        foreground = false; controller.pause(); approve!!(); shadowOf(android.os.Looper.getMainLooper()).idle()
        assertTrue(all(activity.window.decorView).filterIsInstance<EditText>().isEmpty()); assertTrue(flow.isBusy)
        controller.resume(); foreground = true; flow.wake(); shadowOf(android.os.Looper.getMainLooper()).idle()
        val fields = all(activity.window.decorView).filterIsInstance<EditText>()
        assertEquals(1, fields.size); assertEquals("WalletVault PIN", fields.single().hint)
        assertTrue(fields.single().hasFocus()); assertFalse(flow.isBusy)
        assertEquals("No automatic second system prompt during legacy read", 1, launches)
        assertEquals(original, file.baseFile.readText())
        capture(activity, "android-legacy-wallet-pin.png")
        controller.pause().stop().destroy()
    }

    @Test fun freshInstallCompletesPinPairingAndPersistsBeforeShowingResponseWithAuthBoundProvider() {
        val controller = Robolectric.buildActivity(MainActivity::class.java).setup().visible(); val activity = controller.get()
        val key = javax.crypto.spec.SecretKeySpec(ByteArray(32) { (it + 5).toByte() }, "AES")
        val file = android.util.AtomicFile(File(activity.filesDir, "phone-store.device")); assertFalse(file.baseFile.exists())
        var foreground = true; var launches = 0; var approve: (() -> Unit)? = null
        val handler = android.os.Handler(android.os.Looper.getMainLooper())
        val flow = AuthenticationFlow(post = { task -> handler.post { task() }; Unit },
            after = { delay, task -> handler.postDelayed({ task() }, delay); Unit }, ready = { foreground },
            launch = { cipher, _, success, _ ->
                launches++; val guard = (cipher as AuthBoundCipher).guard
                assertFalse(guard.earlyAad)
                approve = { guard.approved = true; success(cipher) }; {}
            }, busyChanged = {}, error = { fail(it) })
        val authorize = MainActivity::class.java.getDeclaredMethod("authenticate", javax.crypto.Cipher::class.java, String::class.java, kotlin.jvm.functions.Function1::class.java).apply { isAccessible = true }
        val storage = DeviceStorage(file, { key }, cipherFactory = { AuthBoundCipher() }) { cipher, reason, done -> authorize.invoke(activity, cipher, reason, done) }
        MainActivity::class.java.getDeclaredField("authentication\$delegate").apply { isAccessible = true }.set(activity, lazyOf(flow))
        MainActivity::class.java.getDeclaredField("deviceStorage\$delegate").apply { isAccessible = true }.set(activity, lazyOf(storage))
        val now = System.currentTimeMillis()
        val packet = JSONObject().put("protocol", "WalletVault/ManualPair/3").put("session_id", java.util.UUID.randomUUID().toString())
            .put("desktop_public", "11".repeat(32)).put("challenge", DeviceEnvelope.encode(ByteArray(32) { 34 })).put("issued_ms", now).put("expires_ms", now + 300000).toString()
        MainActivity::class.java.getDeclaredMethod("connectOptical", String::class.java).apply { isAccessible = true }.invoke(activity, packet)
        val fields = all(activity.window.decorView).filterIsInstance<EditText>(); assertEquals(2, fields.size)
        fields.forEach { it.setText("72645183") }; fields.last().onEditorAction(EditorInfo.IME_ACTION_DONE)
        val deadline = System.nanoTime() + java.util.concurrent.TimeUnit.SECONDS.toNanos(30)
        while (approve == null && System.nanoTime() < deadline) { shadowOf(android.os.Looper.getMainLooper()).idle(); Thread.sleep(10) }
        val failureLabels = all(activity.window.decorView).filterIsInstance<TextView>().filter { it !is EditText && (it.text.contains("nepavyko") || it.text.contains("Code:") || it.text.contains("WalletVault PIN")) }.joinToString(" | ") { it.text }
        assertNotNull("Native pairing must reach hardware wrapping; visible status: $failureLabels", approve); assertEquals(1, launches)
        assertFalse(file.baseFile.exists()); assertTrue(fields.all { it.text.isEmpty() })
        foreground = false; controller.pause(); approve!!(); shadowOf(android.os.Looper.getMainLooper()).idle()
        assertFalse(file.baseFile.exists()); assertTrue(flow.isBusy)
        controller.resume(); foreground = true; flow.wake(); shadowOf(android.os.Looper.getMainLooper()).idle()
        assertEquals(2, JSONObject(file.baseFile.readText()).getInt("version"))
        assertTrue(all(activity.window.decorView).filterIsInstance<TextView>().any { it.text.contains("Private pairing response") })
        assertFalse(all(activity.window.decorView).filterIsInstance<TextView>().any { it.text.contains("Action failed") })
        assertEquals(0, all(activity.window.decorView).filterIsInstance<Button>().count { it.visibility == View.VISIBLE })
        assertFalse(storage.isUnlocked); assertFalse(flow.isBusy)
        controller.pause().stop().destroy()
    }

    @Test fun safeHardwareDiagnosticIsVisibleWithoutProviderMessageOrSecrets() {
        val controller = Robolectric.buildActivity(MainActivity::class.java).setup().visible(); val activity = controller.get()
        val failure = ProtectionFailure(ProtectionFailure.Stage.WRAP, javax.crypto.IllegalBlockSizeException().apply {
            initCause(android.security.keystore.UserNotAuthenticatedException("SECRET-PROVIDER-MESSAGE"))
        })
        MainActivity::class.java.getDeclaredMethod("fail", String::class.java).apply { isAccessible = true }.invoke(activity, failure.message)
        val text = all(activity.window.decorView).filterIsInstance<TextView>().joinToString(" ") { it.text }
        assertTrue(text.contains("WV-K02")); assertTrue(text.contains("UserNotAuthenticatedException"))
        assertFalse(text.contains("SECRET-PROVIDER-MESSAGE")); assertFalse(File(activity.filesDir, "phone-store.device").exists())
        capture(activity, "android-hardware-error-code.png")
        controller.pause().stop().destroy()
    }

}
