package lt.walletvault.phone

import android.app.KeyguardManager
import android.content.Context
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
import uniffi.wv_phone_bridge.*
import java.io.File
import javax.crypto.spec.SecretKeySpec

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34])
class MoneroExchangeApprovalTest {
    private fun fixture() = JSONObject(File(requireNotNull(System.getProperty("walletvault.moneroExchangeFixture"))).readText())
    private fun all(v: View): List<View> = listOf(v) + if (v is ViewGroup) (0 until v.childCount).flatMap { all(v.getChildAt(it)) } else emptyList()
    @Test fun authenticatedDisclosureShowsExactSessionDigestCountBeforePinAndHardwareCommit() {
        val f = fixture(); val expected = f.getJSONObject("expected_exchange")
        val app = RuntimeEnvironment.getApplication()
        shadowOf(app).grantPermissions("android.permission.HIDE_OVERLAY_WINDOWS")
        shadowOf(app.getSystemService(Context.KEYGUARD_SERVICE) as KeyguardManager).setIsDeviceSecure(true)
        val file = AtomicFile(File(app.filesDir,"phone-store.device")); file.delete()
        val key = SecretKeySpec(ByteArray(32) { 73 },"AES")
        var approvals = 0
        val storage = DeviceStorage(file,{key},{AuthBoundCipher()}) { cipher,_,done -> approvals++; (cipher as AuthBoundCipher).guard.approved=true; done(cipher) }
        storage.write(f.getString("store")) { };storage.close()
        val beforeOpen=approvals;val original=file.baseFile.readBytes()
        val controller = Robolectric.buildActivity(MainActivity::class.java).setup().visible(); val activity=controller.get()
        MainActivity::class.java.getDeclaredField("deviceStorage\$delegate").apply { isAccessible=true }.set(activity,lazyOf(storage))
        fun texts()=all(activity.window.decorView).filterIsInstance<TextView>().map { it.text.toString() }
        fun fields()=all(activity.window.decorView).filterIsInstance<EditText>()
        fun jobs()=MainActivity::class.java.getDeclaredField("jobs").apply { isAccessible=true }.getInt(activity)
        fun await(ready:()->Boolean){val limit=System.nanoTime()+java.util.concurrent.TimeUnit.SECONDS.toNanos(90);while(!ready()&&System.nanoTime()<limit){shadowOf(android.os.Looper.getMainLooper()).idle();Thread.sleep(10)};assertTrue("Expected authenticated Monero disclosure state",ready())}
        MainActivity::class.java.getDeclaredMethod("connectOptical",String::class.java).apply { isAccessible=true }.invoke(activity,f.getString("request"))
        await { fields().size==1&&jobs()==0 }
        val text=texts().joinToString("\n")
        assertTrue(text.contains("Disclose XMR spend status"));assertFalse(text.contains("Approve payment"))
        assertTrue(text.contains(expected.getString("exchange_session")));assertTrue(text.contains(expected.getString("encrypted_request_hash")))
        assertTrue(text.contains("${expected.getInt("output_count")} outputs"));assertTrue(text.contains("does not approve a payment"))
        assertTrue(text.contains("keys remain on the disconnected PC"));assertFalse(texts().any { it=="12-character response" })
        assertTrue("Opening the protected store needs system authorization",approvals>beforeOpen)
        fields().single().apply { setText(f.getString("pin"));onEditorAction(EditorInfo.IME_ACTION_DONE) }
        await { texts().any { it=="12-character response" }&&jobs()==0 }
        assertFalse(storage.isUnlocked);assertFalse(original.contentEquals(file.baseFile.readBytes()))
        var updated:String?=null;storage.open { updated=it }
        var replayDenied=false
        try{TpmSession.open(f.getString("request"),requireNotNull(updated)).close()}catch(_:PhoneException){replayDenied=true}finally{storage.close()}
        assertTrue("Committed phone counter must reject the consumed request",replayDenied)
        controller.pause().stop().destroy();file.delete()
    }
    @Test fun nativeBridgeRejectsAlteredOutputCountAndDigestBeforeApproval() {
        val f=fixture()
        TpmSession.open(f.getString("request"),f.getString("store")).use { session ->
            val description=JSONObject(session.describe())
            assertEquals("monero_exchange_images",description.getString("operation"))
            val expected=f.getJSONObject("expected_exchange");val actual=description.getJSONObject("exchange")
            for(name in listOf("exchange_session","encrypted_request_hash","output_count"))assertEquals(expected.get(name),actual.get(name))
        }
        for(field in listOf("tampered_count_request","tampered_hash_request")){
            var denied=false
            try{TpmSession.open(f.getString(field),f.getString("store")).close()}catch(_:PhoneException){denied=true}
            assertTrue("Altered authenticated Monero disclosure must be rejected",denied)
        }
    }
}
