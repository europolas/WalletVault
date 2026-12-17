package lt.walletvault.phone

import android.app.KeyguardManager
import android.os.Handler
import android.os.Looper
import android.util.AtomicFile
import android.view.View
import android.view.ViewGroup
import android.view.inputmethod.EditorInfo
import android.widget.EditText
import android.widget.TextView
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.Robolectric
import org.robolectric.RobolectricTestRunner
import org.robolectric.RuntimeEnvironment
import org.robolectric.Shadows.shadowOf
import org.robolectric.annotation.Config
import java.io.File
import javax.crypto.spec.SecretKeySpec

/** Real Rust export intent with a modeled hardware-authenticated Android store. */
@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34])
class PrivateKeyExportTest {
    private fun all(v: View): List<View> = listOf(v) + if (v is ViewGroup) (0 until v.childCount).flatMap { all(v.getChildAt(it)) } else emptyList()
    @Test fun usbApprovalKeepsReviewAndReturnsOnlyEncryptedResponse() {
        val fixture = JSONObject(File(requireNotNull(System.getProperty("walletvault.exportFixture"))).readText())
        assertTrue(fixture.getBoolean("synthetic_only"))
        val request = fixture.getString("usb_request")
        val store = fixture.getString("store")
        assertEquals(fixture.getString("request"), uniffi.wv_phone_bridge.usbRequestText(request))
        val tampered = JSONObject(request).put("authentication", "").toString()
        assertTrue(runCatching { uniffi.wv_phone_bridge.TpmSession.open(tampered, store).close() }.isFailure)
        val session = uniffi.wv_phone_bridge.TpmSession.open(request, store)
        try {
            assertEquals("export_private_key", JSONObject(session.describe()).getString("operation"))
            assertTrue(runCatching { session.responseText() }.isFailure)
            val updated = session.prepare(fixture.getString("pin"))
            val response = JSONObject(session.responseText())
            assertFalse(response.has("code"))
            assertEquals("WalletVault/USBResponse/1", JSONObject(response.getString("response_file")).getString("protocol"))
            assertTrue(runCatching { session.responseText() }.isFailure)
            assertTrue(runCatching { uniffi.wv_phone_bridge.TpmSession.open(request, updated).close() }.isFailure)
        } finally { session.close() }
    }
    @Test fun exportExplicitlyNamesPlaintextDisclosureBeforePinAndReturnsTwelveCharacters() {
        val fixture = JSONObject(File(requireNotNull(System.getProperty("walletvault.exportFixture"))).readText())
        assertTrue(fixture.getBoolean("synthetic_only"))
        val app = RuntimeEnvironment.getApplication()
        shadowOf(app).grantPermissions("android.permission.HIDE_OVERLAY_WINDOWS")
        shadowOf(app.getSystemService(KeyguardManager::class.java)).setIsDeviceSecure(true)
        val file = AtomicFile(File(app.filesDir, "phone-store.device")); file.delete()
        val key = SecretKeySpec(ByteArray(32) { 47 }, "AES")
        DeviceStorage(file, { key }, { AuthBoundCipher() }) { cipher, _, done -> (cipher as AuthBoundCipher).guard.approved = true; done(cipher) }.write(fixture.getString("store")) {}
        val controller = Robolectric.buildActivity(MainActivity::class.java).setup().visible(); val activity = controller.get()
        var approved: (() -> Unit)? = null; var approvals = 0
        val handler = Handler(Looper.getMainLooper())
        val flow = AuthenticationFlow(post = { handler.post(it); Unit }, after = { delay, action -> handler.postDelayed(action, delay); Unit }, ready = { true }, launch = { cipher, _, done, _ -> approvals++; approved = { (cipher as AuthBoundCipher).guard.approved = true; done(cipher) }; {} }, busyChanged = {}, error = { fail(it) })
        val authorize = MainActivity::class.java.getDeclaredMethod("authenticate", javax.crypto.Cipher::class.java, String::class.java, kotlin.jvm.functions.Function1::class.java).apply { isAccessible = true }
        val storage = DeviceStorage(file, { key }, { AuthBoundCipher() }) { cipher, reason, done -> authorize.invoke(activity, cipher, reason, done) }
        MainActivity::class.java.getDeclaredField("authentication\$delegate").apply { isAccessible = true }.set(activity, lazyOf(flow))
        MainActivity::class.java.getDeclaredField("deviceStorage\$delegate").apply { isAccessible = true }.set(activity, lazyOf(storage))
        fun await(ready: () -> Boolean) {
            val until = System.nanoTime() + java.util.concurrent.TimeUnit.SECONDS.toNanos(45)
            while (!ready() && System.nanoTime() < until) { shadowOf(Looper.getMainLooper()).idle(); Thread.sleep(10) }
            assertTrue("Expected export approval state", ready())
        }
        MainActivity::class.java.getDeclaredMethod("connectOptical", String::class.java).apply { isAccessible = true }.invoke(activity, fixture.getString("request"))
        await { approved != null }; approved!!(); shadowOf(Looper.getMainLooper()).idle()
        await { all(activity.window.decorView).filterIsInstance<EditText>().isNotEmpty() }
        val review = all(activity.window.decorView).filterIsInstance<TextView>().joinToString("\n") { it.text }
        assertTrue(review.contains("Reveal private key on PC"))
        assertTrue(review.contains("unencrypted copy"))
        assertTrue(review.contains("without WalletVault approval"))
        val pin = all(activity.window.decorView).filterIsInstance<EditText>().single(); pin.setText(fixture.getString("pin")); pin.onEditorAction(EditorInfo.IME_ACTION_DONE)
        await { all(activity.window.decorView).filterIsInstance<TextView>().any { it.text.toString() == "12-character response" } }
        assertEquals(1, approvals); assertFalse(storage.isUnlocked)
        assertTrue(all(activity.window.decorView).filterIsInstance<TextView>().any { it.text.toString().matches(Regex("[A-Z2-7]{4} [A-Z2-7]{4} [A-Z2-7]{4}")) })
        controller.pause().stop().destroy(); file.delete()
    }
}
