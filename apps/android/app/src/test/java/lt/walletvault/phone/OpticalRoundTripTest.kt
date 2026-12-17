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

/** Decode actual WPF-rendered synthetic step-2 QR images, then approve through real native Noise.
 * Fixture includes synthetic secrets and stays in local/. No physical camera/Keystore claim. */
@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34], qualifiers = "w411dp-h891dp-420dpi")
@GraphicsMode(GraphicsMode.Mode.NATIVE)
class OpticalRoundTripTest {
    private fun all(v: View): List<View> = listOf(v) + if (v is ViewGroup) (0 until v.childCount).flatMap { all(v.getChildAt(it)) } else emptyList()
    @Test fun windowsStepTwoImagesDecodeCollectAuthenticateAndShowComparisonWithoutAnotherResponseCode() {
        val fixtureFile = File(requireNotNull(System.getProperty("walletvault.opticalFixture")))
        val images = File(requireNotNull(System.getProperty("walletvault.windowsQrDirectory")))
        assumeTrue("Generate the local synthetic fixture and render WPF QR images first", fixtureFile.exists() && File(images, "ui-wpf-optical-frame-0.png").exists())
        val fixture = JSONObject(fixtureFile.readText()); val frames = fixture.getJSONArray("frames")
        assertTrue(frames.length() > 1)
        val decoded = (0 until frames.length()).map { index ->
            val bitmap = requireNotNull(BitmapFactory.decodeFile(File(images, "ui-wpf-optical-frame-$index.png").path))
            val pixels = IntArray(bitmap.width * bitmap.height); bitmap.getPixels(pixels, 0, bitmap.width, 0, 0, bitmap.width, bitmap.height)
            val source = RGBLuminanceSource(bitmap.width, bitmap.height, pixels)
            val decoder = QrScanner.decoder().createDecoder(emptyMap<com.google.zxing.DecodeHintType, Any>()); var result: com.google.zxing.Result? = null
            repeat(3) { if (result == null) result = decoder.decode(source) }
            bitmap.recycle(); assertNotNull("WPF displayed QR part $index must decode", result)
            result!!.text.also { assertEquals(frames.getString(index), it) }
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
        val collect = MainActivity::class.java.getDeclaredMethod("collectFrame", String::class.java).apply { isAccessible = true }
        for (frame in decoded.reversed()) collect.invoke(activity, frame)
        shadowOf(Looper.getMainLooper()).idle(); assertEquals(1, approvals); assertNotNull(approve)
        approve!!(); shadowOf(Looper.getMainLooper()).idle()
        fun await(predicate: () -> Boolean) {
            val end = System.nanoTime() + java.util.concurrent.TimeUnit.SECONDS.toNanos(30)
            while (!predicate() && System.nanoTime() < end) { shadowOf(Looper.getMainLooper()).idle(); Thread.sleep(10) }
            assertTrue("The native operation must complete", predicate())
        }
        await { all(activity.window.decorView).filterIsInstance<EditText>().isNotEmpty() }
        val pin = all(activity.window.decorView).filterIsInstance<EditText>().single()
        assertEquals("WalletVault PIN", pin.hint); pin.setText(fixture.getString("pin")); pin.onEditorAction(EditorInfo.IME_ACTION_DONE)
        await { all(activity.window.decorView).filterIsInstance<TextView>().any { it.text.toString() == "Comparison code" } }
        val texts = all(activity.window.decorView).filterIsInstance<TextView>().map { it.text.toString() }
        assertTrue(texts.contains(fixture.getString("comparison_code")))
        assertTrue(texts.any { it.contains("Do not type this comparison code") })
        assertFalse(texts.any { it.startsWith("WV3C ") }); assertEquals(1, approvals)
        assertFalse(storage.isUnlocked); controller.pause().stop().destroy()
    }
}
