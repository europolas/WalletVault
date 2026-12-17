package lt.walletvault.phone

import android.app.KeyguardManager
import android.graphics.BitmapFactory
import android.os.Handler
import android.os.Looper
import android.util.AtomicFile
import android.view.View
import android.view.ViewGroup
import android.view.inputmethod.EditorInfo
import android.widget.EditText
import android.widget.TextView
import com.google.zxing.RGBLuminanceSource
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Assume.assumeTrue
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.Robolectric
import org.robolectric.RobolectricTestRunner
import org.robolectric.Shadows.shadowOf
import org.robolectric.RuntimeEnvironment
import org.robolectric.annotation.Config
import org.robolectric.annotation.GraphicsMode
import java.io.File
import javax.crypto.spec.SecretKeySpec

/** Decode every actual WPF-rendered TPM request frame, then approve via the real native core.
 * Fixture includes synthetic secrets and stays in local/. No physical camera/Keystore claim. */
@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34], qualifiers = "w411dp-h891dp-420dpi")
@GraphicsMode(GraphicsMode.Mode.NATIVE)
class TpmOpticalRoundTripTest {
    private fun all(v: View): List<View> = listOf(v) + if (v is ViewGroup) (0 until v.childCount).flatMap { all(v.getChildAt(it)) } else emptyList()
    @Test fun windowsTpmQrDecodesAndApprovesWithExactlyTwelveCharacters() {
        val fixtureFile = File(requireNotNull(System.getProperty("walletvault.tpmFixture")))
        val images = File(requireNotNull(System.getProperty("walletvault.tpmQrDirectory")))
        assumeTrue("Generate the local synthetic fixture and render WPF QR images first", fixtureFile.exists() && File(images, "ui-wpf-tpm-frame-0.png").exists())
        val fixture = JSONObject(fixtureFile.readText()); val frames = fixture.getJSONArray("frames")
        assertEquals("Daily approval must fit exactly one QR", 1, frames.length())
        val decoded = (0 until frames.length()).map { index ->
            val bitmap = requireNotNull(BitmapFactory.decodeFile(File(images, "ui-wpf-tpm-frame-$index.png").path))
            val pixels = IntArray(bitmap.width * bitmap.height); bitmap.getPixels(pixels, 0, bitmap.width, 0, 0, bitmap.width, bitmap.height)
            val source = RGBLuminanceSource(bitmap.width, bitmap.height, pixels)
            val decoder = QrScanner.decoder().createDecoder(emptyMap<com.google.zxing.DecodeHintType, Any>()); var result: com.google.zxing.Result? = null
            repeat(3) { if (result == null) result = decoder.decode(source) }
            bitmap.recycle(); assertNotNull("WPF displayed QR part $index must decode", result)
            val actual = requireNotNull(QrScanner.compactPacket(result!!))
            val expected = android.util.Base64.decode(frames.getString(index).removePrefix("WVQ4:"), android.util.Base64.DEFAULT)
            assertArrayEquals("Decode exact binary payload, without UTF-8 conversion", expected, actual)
            result!!
        }
        val app = RuntimeEnvironment.getApplication()
        shadowOf(app).grantPermissions("android.permission.HIDE_OVERLAY_WINDOWS")
        shadowOf(app.getSystemService(android.content.Context.KEYGUARD_SERVICE) as KeyguardManager).setIsDeviceSecure(true)
        val controller = Robolectric.buildActivity(MainActivity::class.java).setup().visible(); val activity = controller.get()
        val file = AtomicFile(File(activity.filesDir, "phone-store.device"))
        val key = SecretKeySpec(ByteArray(32) { (it + 5).toByte() }, "AES")
        val setup = DeviceStorage(file, { key }) { cipher, _, done -> done(cipher) }
        setup.write(fixture.getJSONObject("store").toString()) {}; setup.close()
        var approve: (() -> Unit)? = null; var approvals = 0
        val handler = Handler(Looper.getMainLooper())
        val flow = AuthenticationFlow(post = { task -> handler.post { task() }; Unit }, after = { delay, task -> handler.postDelayed({ task() }, delay); Unit }, ready = { true },
            launch = { cipher, _, done, _ -> approvals++; approve = { (cipher as AuthBoundCipher).guard.approved = true; done(cipher) }; {} }, busyChanged = {}, error = { fail(it) })
        val authorize = MainActivity::class.java.getDeclaredMethod("authenticate", javax.crypto.Cipher::class.java, String::class.java, kotlin.jvm.functions.Function1::class.java).apply { isAccessible = true }
        val storage = DeviceStorage(file, { key }, cipherFactory = { AuthBoundCipher() }) { cipher, reason, done -> authorize.invoke(activity, cipher, reason, done) }
        MainActivity::class.java.getDeclaredField("authentication\$delegate").apply { isAccessible = true }.set(activity, lazyOf(flow))
        MainActivity::class.java.getDeclaredField("deviceStorage\$delegate").apply { isAccessible = true }.set(activity, lazyOf(storage))
        val collect = MainActivity::class.java.getDeclaredMethod("collectResult", com.google.zxing.Result::class.java).apply { isAccessible = true }
        collect.invoke(activity, decoded.single()) // ONE continuous-camera callback, no sequence or second scan.
        shadowOf(Looper.getMainLooper()).idle(); assertEquals(1, approvals); assertNotNull(approve)
        approve!!(); shadowOf(Looper.getMainLooper()).idle()
        fun await(predicate: () -> Boolean) {
            val end = System.nanoTime() + java.util.concurrent.TimeUnit.SECONDS.toNanos(30)
            while (!predicate() && System.nanoTime() < end) { shadowOf(Looper.getMainLooper()).idle(); Thread.sleep(10) }
            assertTrue("The native operation must complete", predicate())
        }
        await { all(activity.window.decorView).filterIsInstance<EditText>().isNotEmpty() }
        val pin = all(activity.window.decorView).filterIsInstance<EditText>().single()
        all(activity.window.decorView).filterIsInstance<android.widget.Button>().single { it.text == "Verify full address and details" }.performClick()
        val details = org.robolectric.shadows.ShadowAlertDialog.getLatestAlertDialog()
        assertTrue("Full decoded recipient remains accessible for independent verification", all(details.window!!.decorView).filterIsInstance<TextView>().any { it.text.contains(fixture.getString("expected_recipient")) })
        assertTrue(all(details.window!!.decorView).filterIsInstance<TextView>().any { it.text.contains("You also approve refreshing only the recent Solana blockhash") })
        details.dismiss()
        assertEquals("WalletVault PIN", pin.hint); pin.setText(fixture.getString("pin"))
        assertNotEquals("PIN digits must stay masked", pin.text.toString(), pin.transformationMethod.getTransformation(pin.text, pin).toString())
        fun capture(name: String) {
            val root = activity.window.decorView
            val bitmap = android.graphics.Bitmap.createBitmap(root.width, root.height, android.graphics.Bitmap.Config.ARGB_8888)
            root.draw(android.graphics.Canvas(bitmap))
            val directory = File(requireNotNull(System.getProperty("walletvault.uiOutput"))).resolve("tpm-optical"); directory.mkdirs()
            File(directory, name).outputStream().use { bitmap.compress(android.graphics.Bitmap.CompressFormat.PNG, 100, it) }; bitmap.recycle()
        }
        capture("android-tpm-payment-pin.png")
        pin.onEditorAction(EditorInfo.IME_ACTION_DONE)
        await { all(activity.window.decorView).filterIsInstance<TextView>().any { it.text.toString() == "12-character response" } }
        val texts = all(activity.window.decorView).filterIsInstance<TextView>().map { it.text.toString() }
        val codes = texts.filter { it.matches(Regex("[A-Z2-7]{4} [A-Z2-7]{4} [A-Z2-7]{4}")) }
        assertEquals("Exactly one complete short response", 1, codes.size)
        assertEquals(12, codes.single().replace(" ", "").length)
        assertTrue(texts.any { it.contains("no prefix", ignoreCase = true) })
        assertFalse(all(activity.window.decorView).filterIsInstance<android.widget.Button>().any { it.visibility == View.VISIBLE && it.text.toString() == "Scan QR code" })
        assertEquals(1, approvals)
        capture("android-tpm-short-response.png")
        assertFalse(storage.isUnlocked); controller.pause().stop().destroy()
    }
}
