package lt.walletvault.phone

import android.app.KeyguardManager
import android.content.Context
import android.content.Intent
import android.graphics.Bitmap
import android.graphics.Canvas
import android.os.Looper
import android.view.View
import android.view.ViewGroup
import android.widget.Button
import android.widget.CheckBox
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
import org.robolectric.annotation.GraphicsMode
import uniffi.wv_phone_bridge.*
import java.io.File

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34], qualifiers = "w411dp-h891dp-420dpi")
@GraphicsMode(GraphicsMode.Mode.NATIVE)
class UsbReturnTest {
    private fun all(v: View): List<View> = listOf(v) + if (v is ViewGroup) (0 until v.childCount).flatMap { all(v.getChildAt(it)) } else emptyList()
    private fun request(): String = File(requireNotNull(System.getProperty("walletvault.usbRequestFixture"))).readText()
    private fun capture(activity: MainActivity, name: String) {
        val view=activity.window.decorView; view.measure(View.MeasureSpec.makeMeasureSpec(1080, View.MeasureSpec.EXACTLY),View.MeasureSpec.makeMeasureSpec(2340,View.MeasureSpec.EXACTLY));view.layout(0,0,1080,2340)
        val bitmap=Bitmap.createBitmap(1080,2340,Bitmap.Config.ARGB_8888);view.draw(Canvas(bitmap))
        val dir=File(requireNotNull(System.getProperty("walletvault.uiOutput")));dir.mkdirs();File(dir,name).outputStream().use{bitmap.compress(Bitmap.CompressFormat.PNG,100,it)};bitmap.recycle()
    }
    @Test fun usbRequestOpensTheSameMaskedSetupWithoutCameraOrManualCode() {
        val app=RuntimeEnvironment.getApplication();shadowOf(app).grantPermissions("android.permission.HIDE_OVERLAY_WINDOWS")
        shadowOf(app.getSystemService(Context.KEYGUARD_SERVICE) as KeyguardManager).setIsDeviceSecure(true)
        File(app.filesDir,"phone-store.device").delete();File(app.filesDir,"phone-store.device.bak").delete()
        val controller=Robolectric.buildActivity(MainActivity::class.java).setup().visible();val activity=controller.get()
        val connect=MainActivity::class.java.getDeclaredMethod("connectOptical",String::class.java).apply{isAccessible=true}
        connect.invoke(activity,request());shadowOf(Looper.getMainLooper()).idle()
        val fields=all(activity.window.decorView).filterIsInstance<EditText>();assertEquals(2,fields.size)
        assertTrue(fields.all{it.transformationMethod is android.text.method.PasswordTransformationMethod})
        assertEquals("Proceed", all(activity.window.decorView).filterIsInstance<Button>().single { it.visibility == View.VISIBLE }.text)
        capture(activity,"android-usb-first-pin.png");controller.pause().stop().destroy()
    }
    @Test fun startProcessRequestsOnlyTheScopedFolderGrantBeforeAnyPinOrCamera() {
        val app=RuntimeEnvironment.getApplication();shadowOf(app).grantPermissions("android.permission.HIDE_OVERLAY_WINDOWS")
        val media = PublicMediaProvider().also { it.attachInfo(app, android.content.pm.ProviderInfo().apply { authority = "media" }); org.robolectric.shadows.ShadowContentResolver.registerProviderInternal("media", it) }
        app.getSharedPreferences("usb-exchange",Context.MODE_PRIVATE).edit().clear().commit()
        val controller=Robolectric.buildActivity(MainActivity::class.java).setup().visible();val activity=controller.get()
        all(activity.window.decorView).filterIsInstance<Button>().single{it.text=="Start USB setup"}.performClick()
        val deadline = System.nanoTime() + 5_000_000_000
        while (!all(activity.window.decorView).filterIsInstance<Button>().any { it.text == "Choose folder" } && System.nanoTime() < deadline) { shadowOf(Looper.getMainLooper()).idle(); Thread.sleep(10) }
        assertEquals(1, media.created); assertTrue(media.published)
        assertNull(shadowOf(activity).nextStartedActivityForResult)
        all(activity.window.decorView).filterIsInstance<Button>().single{it.text=="Choose folder"}.performClick()
        val started=shadowOf(activity).nextStartedActivityForResult
        assertEquals(Intent.ACTION_OPEN_DOCUMENT_TREE,started.intent.action)
        assertTrue(all(activity.window.decorView).filterIsInstance<EditText>().isEmpty())
        controller.pause().stop().destroy()
    }
    @Test fun waitingUiStopsItsMailboxWhenTheActivityLeavesForeground() {
        val app=RuntimeEnvironment.getApplication();shadowOf(app).grantPermissions("android.permission.HIDE_OVERLAY_WINDOWS")
        val controller=Robolectric.buildActivity(MainActivity::class.java).setup().visible();val activity=controller.get()
        val files=java.util.concurrent.ConcurrentHashMap<String,ByteArray>()
        val folder=object:ExchangeFolder {override fun read(name:String,limit:Int)=files[name];override fun write(name:String,bytes:ByteArray){files[name]=bytes}}
        val field=MainActivity::class.java.getDeclaredField("mailbox").apply{isAccessible=true};field.set(activity,UsbMailbox(folder))
        MainActivity::class.java.getDeclaredMethod("showUsbWaiting").apply{isAccessible=true}.invoke(activity)
        assertTrue(all(activity.window.decorView).filterIsInstance<TextView>().any{it.text=="Checking for request…"})
        assertFalse(all(activity.window.decorView).filterIsInstance<EditText>().any())
        capture(activity,"android-auto-waiting.png")
        val buttons = all(activity.window.decorView).filterIsInstance<Button>().filter { it.visibility == View.VISIBLE }
        assertEquals(listOf("Open a request file manually", "Back"), buttons.map { it.text.toString() })
        assertTrue(buttons.all { it.backgroundTintList == null && it.background is android.graphics.drawable.GradientDrawable })
        val card = buttons.last().parent as ViewGroup
        assertEquals((20 * activity.resources.displayMetrics.density).toInt(), card.height - buttons.last().bottom)
        assertEquals(buttons.first().height, buttons.last().height)
        assertEquals(buttons.first().width, buttons.last().width)
        buttons.last().performClick()
        assertNull(field.get(activity))
        assertTrue(all(activity.window.decorView).filterIsInstance<Button>().any { it.text == "Scan QR code" && it.visibility == View.VISIBLE })
        field.set(activity, UsbMailbox(folder))
        MainActivity::class.java.getDeclaredMethod("showUsbWaiting").apply { isAccessible = true }.invoke(activity)
        controller.pause();assertNull(field.get(activity));controller.stop().destroy()
    }
    @Test fun nativeUsbPairProducesOnlyEncryptedFileAndComparisonAndSavePickerDoesNotDiscardIt() {
        val pin="72645183";val packet=request()
        val reply=JSONObject(pairManual(packet,newPhoneStore(pin),pin))
        assertTrue(reply.has("response_file"));assertFalse(reply.has("words"));assertFalse(reply.has("code"))
        val file=JSONObject(reply.getString("response_file"));assertEquals("WalletVault/USBResponse/1",file.getString("protocol"))
        assertEquals(8,reply.getString("comparison_code").split(" ").size)
        assertFalse(reply.getString("response_file").contains(pin))
        val phrase=reply.getString("recovery_phrase");assertEquals(24,phrase.split(" ").size)
        reply.remove("recovery_phrase");reply.remove("store") // never capture generated recovery material
        val app=RuntimeEnvironment.getApplication();shadowOf(app).grantPermissions("android.permission.HIDE_OVERLAY_WINDOWS")
        File(app.filesDir,"phone-store.device").delete();File(app.filesDir,"phone-store.device.bak").delete()
        val controller=Robolectric.buildActivity(MainActivity::class.java).setup().visible();val activity=controller.get()
        val show=MainActivity::class.java.getDeclaredMethod("showResponse",JSONObject::class.java,Boolean::class.javaPrimitiveType,Boolean::class.javaPrimitiveType).apply{isAccessible=true}
        show.invoke(activity,reply,true,false)
        val buttons=all(activity.window.decorView).filterIsInstance<Button>().filter{it.visibility==View.VISIBLE}
        assertEquals(listOf("Save encrypted response file"),buttons.map{it.text.toString()})
        assertFalse(all(activity.window.decorView).filterIsInstance<TextView>().any{it.text.startsWith("WV3C")})
        capture(activity,"android-usb-response.png")
        buttons.single().performClick();val started=shadowOf(activity).nextStartedActivityForResult
        assertEquals(Intent.ACTION_CREATE_DOCUMENT,started.intent.action)
        controller.pause();assertNotNull(MainActivity::class.java.getDeclaredField("pendingResponse").apply{isAccessible=true}.get(activity))
        controller.stop().destroy()
    }
}
