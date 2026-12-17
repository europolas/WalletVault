package lt.walletvault.phone

import android.app.KeyguardManager
import android.content.Context
import android.view.View
import android.view.ViewGroup
import android.widget.TextView
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.Robolectric
import org.robolectric.RobolectricTestRunner
import org.robolectric.RuntimeEnvironment
import org.robolectric.Shadows.shadowOf
import org.robolectric.annotation.Config
import java.time.Duration
import android.util.AtomicFile
import android.widget.EditText
import android.widget.Button
import android.view.inputmethod.EditorInfo
import java.io.File
import javax.crypto.spec.SecretKeySpec

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34])
class PinChangeRecoveryTest {
    private fun all(v: View): List<View> = listOf(v) + if (v is ViewGroup) (0 until v.childCount).flatMap { all(v.getChildAt(it)) } else emptyList()
    private fun texts(a: MainActivity) = all(a.window.decorView).filterIsInstance<TextView>().map { it.text.toString() }
    @Test
    @Config(qualifiers = "w360dp-h640dp")
    fun authenticatedPinChangeCannotConfirmBeforeProtectedStoreCommit() {
        val fixture = org.json.JSONObject(File(requireNotNull(System.getProperty("walletvault.pinChangeFixture"))).readText())
        assertTrue(fixture.getBoolean("synthetic_only"))
        val app = RuntimeEnvironment.getApplication()
        shadowOf(app).grantPermissions("android.permission.HIDE_OVERLAY_WINDOWS")
        shadowOf(app.getSystemService(Context.KEYGUARD_SERVICE) as KeyguardManager).setIsDeviceSecure(true)
        val file = AtomicFile(File(app.filesDir, "phone-store.device")); file.delete()
        val key = SecretKeySpec(ByteArray(32) { 53 }, "AES")
        DeviceStorage(file, { key }, { AuthBoundCipher() }) { cipher, _, done -> (cipher as AuthBoundCipher).guard.approved = true; done(cipher) }.write(fixture.getString("store")) { }
        val original = file.baseFile.readBytes()
        var approvals = 0; var commit: (() -> Unit)? = null
        val storage = DeviceStorage(file, { key }, { AuthBoundCipher() }) { cipher, _, done ->
            approvals++
            val accept = { (cipher as AuthBoundCipher).guard.approved = true; done(cipher) }
            if (approvals == 2) commit = accept else accept()
        }
        val controller = Robolectric.buildActivity(MainActivity::class.java).setup().visible(); val activity = controller.get()
        MainActivity::class.java.getDeclaredField("deviceStorage\$delegate").apply { isAccessible = true }.set(activity, lazyOf(storage))
        fun await(ready: () -> Boolean) {
            val until = System.nanoTime() + java.util.concurrent.TimeUnit.SECONDS.toNanos(90)
            while (!ready() && System.nanoTime() < until) { shadowOf(android.os.Looper.getMainLooper()).idle(); Thread.sleep(10) }
            assertTrue("Expected authenticated PIN-change state", ready())
        }
        fun fields() = all(activity.window.decorView).filterIsInstance<EditText>()
        fun jobs() = MainActivity::class.java.getDeclaredField("jobs").apply { isAccessible = true }.getInt(activity)
        MainActivity::class.java.getDeclaredMethod("connectOptical", String::class.java).apply { isAccessible = true }.invoke(activity, fixture.getString("request"))
        await { fields().size == 1 && jobs() == 0 }
        fields().single().apply { setText(fixture.getString("pin")); onEditorAction(EditorInfo.IME_ACTION_DONE) }
        await { fields().size == 2 && jobs() == 0 }
        fields().forEach { it.setText(fixture.getString("new_pin")) }; fields().last().onEditorAction(EditorInfo.IME_ACTION_DONE)
        await { commit != null }
        assertArrayEquals(original, file.baseFile.readBytes())
        assertFalse(texts(activity).any { it == "PIN changed" || it.contains("confirm on PC") })
        commit!!()
        await { texts(activity).any { it == "PIN changed" } && jobs() == 0 }
        assertFalse(original.contentEquals(file.baseFile.readBytes()))
        val root=activity.window.decorView
        val density=activity.resources.displayMetrics.density
        val width=(360*density).toInt()
        val height=(640*density).toInt()
        root.measure(View.MeasureSpec.makeMeasureSpec(width,View.MeasureSpec.EXACTLY),
            View.MeasureSpec.makeMeasureSpec(height,View.MeasureSpec.EXACTLY))
        root.layout(0,0,width,height)
        val words=all(root).filterIsInstance<TextView>().filter { it.text.matches(Regex("[0-9]{1,2}\\. [a-z]+")) }
        assertEquals(24,words.size)
        val clipped=words.mapIndexedNotNull { i, word ->
            val bounds=android.graphics.Rect()
            if(word.getGlobalVisibleRect(bounds) && bounds.height()>=word.height) null else i+1
        }
        val frame=all(root).filterIsInstance<android.widget.ScrollView>().single()
        assertEquals("Viewport ${frame.width}×${frame.height}, body ${frame.getChildAt(0).height}, row ${words.first().height}, offset ${frame.scrollY}, density $density",
            emptyList<Int>(),clipped)
        val confirm=all(root).filterIsInstance<Button>().single { it.text.contains("confirm on PC") }
        assertTrue(confirm.getGlobalVisibleRect(android.graphics.Rect()))
        confirm.performClick()
        await { texts(activity).any { it == "PIN change completion receipt" } }
        assertTrue(texts(activity).any { it.contains("cannot authorize a payment") })
        assertFalse(storage.isUnlocked)
        controller.pause().stop().destroy(); file.delete()
    }
    @Test fun durableNonceReviewNamesAccountValueAuthorityAndFailureFee() {
        val app = RuntimeEnvironment.getApplication()
        shadowOf(app).grantPermissions("android.permission.HIDE_OVERLAY_WINDOWS")
        shadowOf(app.getSystemService(Context.KEYGUARD_SERVICE) as KeyguardManager).setIsDeviceSecure(true)
        val controller = Robolectric.buildActivity(MainActivity::class.java).setup()
        val summary = org.json.JSONObject().apply {
            put("network", "solana"); put("recipient", "synthetic recipient")
            put("amount", "0.01"); put("symbol", "SOL"); put("fee", "0.000005"); put("fee_symbol", "SOL")
            put("contract", org.json.JSONObject.NULL); put("valid_until_nonce_changes", true)
            put("durable_nonce_account", "synthetic nonce account"); put("durable_nonce_value", "synthetic nonce value"); put("nonce_authority", "synthetic source authority")
        }
        val describe = MainActivity::class.java.getDeclaredMethod("describeTransfer", org.json.JSONObject::class.java).apply { isAccessible = true }
        val text = describe.invoke(controller.get(), summary) as String
        for (expected in listOf("synthetic nonce account", "synthetic nonce value", "synthetic source authority", "even if payment execution fails")) assertTrue(text.contains(expected))
        summary.put("symbol", "USDC"); summary.put("amount", "1"); summary.put("contract", "synthetic mint"); summary.put("rent", "0.00203928")
        val tokenText = describe.invoke(controller.get(), summary) as String
        for (expected in listOf("1 USDC", "0.000005 SOL", "0.00203928 SOL", "synthetic mint", "synthetic nonce account", "synthetic nonce value", "synthetic source authority", "network fee is charged even if payment execution fails")) assertTrue("Missing reviewed financial detail: $expected", tokenText.contains(expected))
        assertFalse(tokenText.contains("refreshing only the recent Solana blockhash"))
        controller.pause().stop().destroy()
    }
    @Test fun newPhraseIsShownOnlyAfterCommitAndHiddenOnTimeoutOrLeaving() {
        val app = RuntimeEnvironment.getApplication()
        shadowOf(app).grantPermissions("android.permission.HIDE_OVERLAY_WINDOWS")
        shadowOf(app.getSystemService(Context.KEYGUARD_SERVICE) as KeyguardManager).setIsDeviceSecure(true)
        val controller = Robolectric.buildActivity(MainActivity::class.java).setup().visible()
        val activity = controller.get()
        val finish = MainActivity::class.java.getDeclaredMethod("finishPinChange", String::class.java).apply { isAccessible = true }
        val words = (1..24).joinToString(" ") { "syntheticword$it" }
        assertFalse(texts(activity).any { it.contains("syntheticword") })
        finish.invoke(activity, words)
        assertTrue(texts(activity).any { it == "PIN changed" })
        assertTrue(texts(activity).any { it.contains("syntheticword24") })
        assertTrue(texts(activity).any { it.contains("Old matching phrase / PIN pairs remain valid") })
        shadowOf(android.os.Looper.getMainLooper()).idleFor(Duration.ofSeconds(61))
        assertFalse(texts(activity).any { it.contains("syntheticword") })
        finish.invoke(activity, words)
        controller.pause()
        assertFalse(texts(activity).any { it.contains("syntheticword") })
        controller.stop().destroy()
    }
}
