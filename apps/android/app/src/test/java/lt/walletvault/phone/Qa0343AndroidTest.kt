package lt.walletvault.phone

import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.Rect
import android.os.Looper
import android.view.MotionEvent
import android.view.View
import android.view.ViewGroup
import android.widget.Button
import android.widget.EditText
import android.widget.ScrollView
import android.widget.TextView
import androidx.core.graphics.Insets
import androidx.core.view.ViewCompat
import androidx.core.view.WindowInsetsCompat
import com.google.zxing.BarcodeFormat
import com.google.zxing.EncodeHintType
import com.google.zxing.RGBLuminanceSource
import com.google.zxing.Result
import com.google.zxing.ResultMetadataType
import com.google.zxing.qrcode.QRCodeWriter
import com.google.zxing.qrcode.decoder.ErrorCorrectionLevel
import com.journeyapps.barcodescanner.Size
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
import java.io.File

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34], qualifiers = "w407dp-h904dp-480dpi")
@GraphicsMode(GraphicsMode.Mode.NATIVE)
class Qa0343AndroidTest {
    private fun all(view: View): List<View> = listOf(view) + if (view is ViewGroup) (0 until view.childCount).flatMap { all(view.getChildAt(it)) } else emptyList()
    private fun field(activity: MainActivity, name: String) = MainActivity::class.java.getDeclaredField(name).apply { isAccessible = true }.get(activity)
    private fun transfer() = JSONObject().apply {
        put("network", "solana"); put("recipient", "SYNTHETIC-RECIPIENT-0000000000000000000000000000")
        put("amount", "0.001"); put("symbol", "SOL"); put("fee", "0.000005"); put("fee_symbol", "SOL")
    }

    @Test fun approvalFitsWithKeyboardAndFullAddressIsAccessible() = approvalLayout(1f)
    @Test fun approvalFitsWithLargeFontAndKeyboard() = approvalLayout(1.5f)
    private fun approvalLayout(fontScale: Float) {
        RuntimeEnvironment.setFontScale(fontScale)
        shadowOf(RuntimeEnvironment.getApplication()).grantPermissions("android.permission.HIDE_OVERLAY_WINDOWS")
        val controller = Robolectric.buildActivity(MainActivity::class.java).setup().visible()
        val activity = controller.get(); val intent = transfer()
        val done: (String) -> Unit = {}
        MainActivity::class.java.getDeclaredMethod("showPaymentPin", JSONObject::class.java, java.lang.Boolean.TYPE, kotlin.jvm.functions.Function1::class.java).apply { isAccessible = true }.invoke(activity, intent, true, done)
        val root = field(activity, "root") as View
        val density = activity.resources.displayMetrics.density
        val out = File(System.getProperty("walletvault.uiOutput") ?: activity.cacheDir.path).apply { mkdirs() }
        val width = (407 * density).toInt(); val height = (904 * density).toInt()
        fun render(keyboard: Boolean) {
            val bottom = if (keyboard) 360 else 0
            val insets = WindowInsetsCompat.Builder()
                .setInsets(WindowInsetsCompat.Type.ime(), Insets.of(0, 0, 0, (density * bottom).toInt()))
                .setInsets(WindowInsetsCompat.Type.systemBars(), if (keyboard) Insets.of(0, (density * 24).toInt(), 0, (density * 24).toInt()) else Insets.NONE)
                .build()
            ViewCompat.dispatchApplyWindowInsets(root, insets)
            root.measure(View.MeasureSpec.makeMeasureSpec(width, View.MeasureSpec.EXACTLY), View.MeasureSpec.makeMeasureSpec(height, View.MeasureSpec.EXACTLY))
            root.layout(0, 0, width, height)
            shadowOf(Looper.getMainLooper()).idle()
            val brand = field(activity, "brand") as View
            val card = field(activity, "surfaceCard") as View
            assertEquals(View.VISIBLE, brand.visibility)
            assertEquals((20 * density).toInt(), card.top - brand.bottom)
            assertEquals(height - ((bottom + 16) * density).toInt(), card.bottom)
            val image = Bitmap.createBitmap(width, height, Bitmap.Config.ARGB_8888)
            val state = if (keyboard) "ime" else "full"
            root.draw(Canvas(image))
            File(out, "synthetic-payment-font-$fontScale-$state.png").outputStream().use { image.compress(Bitmap.CompressFormat.PNG, 100, it) }
            image.recycle()
        }
        render(false)
        render(true)
        val approval = all(root).single { it.tag == "payment_approval" }
        assertEquals(View.GONE, (field(activity, "footer") as View).visibility)
        val viewport = approval.parent as ScrollView
        assertFalse("The approval must fit without scrolling", viewport.canScrollVertically(1) || viewport.canScrollVertically(-1))
        val proceed = all(approval).filterIsInstance<Button>().single { it.text == "Proceed" }
        assertTrue(proceed.height >= 56 * density)
        val pin = all(approval).filterIsInstance<EditText>().single()
        assertEquals((12 * density).toInt(), proceed.top - pin.bottom)
        assertFalse(all(approval).filterIsInstance<TextView>().any { it.text.contains("blockhash") })
        val details = all(approval).filterIsInstance<Button>().single { it.text == "Verify full address and details" }
        assertEquals((12 * density).toInt(), pin.top - details.bottom)
        assertNull(details.backgroundTintList)
        assertTrue(details.height >= 48 * density)
        assertNotNull(proceed.backgroundTintList)
        val content = field(activity, "content") as View
        val pinBounds = Rect(); val contentBounds = Rect(); pin.getGlobalVisibleRect(pinBounds); content.getGlobalVisibleRect(contentBounds)
        assertEquals("No clipped PIN field at font scale $fontScale", pin.height, pinBounds.height())
        assertTrue(pinBounds.bottom <= contentBounds.bottom)
        for (text in all(approval).filterIsInstance<TextView>()) {
            val bounds = Rect(); text.getGlobalVisibleRect(bounds)
            assertEquals("No clipped text: ${text.text}", text.height, bounds.height())
            if (text !is EditText && text.layout != null) assertTrue("Text must fit its measured height: ${text.text}", text.layout.height <= text.height - text.totalPaddingTop - text.totalPaddingBottom)
        }
        details.performClick()
        val dialog = org.robolectric.shadows.ShadowAlertDialog.getLatestAlertDialog()
        val detailText = all(dialog.window!!.decorView).filterIsInstance<TextView>().joinToString("\n") { it.text }
        assertTrue(detailText.contains(intent.getString("recipient")))
        assertTrue(detailText.contains("0.001 SOL")); assertTrue(detailText.contains("0.000005 SOL"))
        assertTrue(detailText.contains("recipient, amount, instructions and approved fee must stay unchanged"))
        assertTrue(dialog.window!!.attributes.flags and android.view.WindowManager.LayoutParams.FLAG_SECURE != 0)
        val back = dialog.getButton(android.app.AlertDialog.BUTTON_POSITIVE)
        assertNull(back.backgroundTintList)
        back.performClick()
        shadowOf(Looper.getMainLooper()).idle()
        assertFalse(dialog.isShowing)
        controller.pause().stop().destroy(); RuntimeEnvironment.setFontScale(1f)
    }

    @Test fun obscuredTouchesAreRejectedAtTheActivityBoundary() {
        shadowOf(RuntimeEnvironment.getApplication()).grantPermissions("android.permission.HIDE_OVERLAY_WINDOWS")
        val controller = Robolectric.buildActivity(MainActivity::class.java).setup().visible(); val activity = controller.get()
        val coords = arrayOf(MotionEvent.PointerCoords().apply { x = 10f; y = 10f }); val properties = arrayOf(MotionEvent.PointerProperties().apply { id = 0 })
        for (flags in listOf(MotionEvent.FLAG_WINDOW_IS_OBSCURED, MotionEvent.FLAG_WINDOW_IS_PARTIALLY_OBSCURED)) {
            val obscured = MotionEvent.obtain(0, 0, MotionEvent.ACTION_DOWN, 1, properties, coords, 0, 0, 1f, 1f, 0, 0, 0, flags)
            assertFalse(activity.dispatchTouchEvent(obscured)); obscured.recycle()
        }
        controller.pause().stop().destroy()
    }

    @Test fun denseStationaryByteQrRoundTripsAcrossModuleScalesAndPolarity() {
        // Invalid synthetic protocol bytes only: never a live financial request.
        val payload = ByteArray(2742) { ((it * 73 + 17) and 255).toByte() }.apply { "WVQ4".toByteArray().copyInto(this) }
        for (scale in listOf(3, 5)) for (inverted in listOf(false, true)) {
            val width = 181 * scale
            val matrix = QRCodeWriter().encode(payload.toString(Charsets.ISO_8859_1), BarcodeFormat.QR_CODE, width, width, mapOf(EncodeHintType.CHARACTER_SET to "ISO-8859-1", EncodeHintType.ERROR_CORRECTION to ErrorCorrectionLevel.L, EncodeHintType.QR_VERSION to 39, EncodeHintType.MARGIN to 4))
            val pixels = IntArray(width * width) { index -> if (matrix[index % width, index / width] xor inverted) 0xff202020.toInt() else 0xffeeeeee.toInt() }
            val diagnostics = ScanDiagnostics(); val decoder = QrScanner.decoder(diagnostics).createDecoder(emptyMap<com.google.zxing.DecodeHintType, Any>())
            val source = RGBLuminanceSource(width, width, pixels)
            var result: Result? = null
            repeat(4) { if (result == null) result = decoder.decode(source) }
            assertNotNull("v39 L module scale $scale inverted $inverted", result)
            assertArrayEquals(payload, QrScanner.compactPacket(result!!))
            val summary = diagnostics.summary()
            assertTrue(summary.contains("bytes 2742")); assertTrue(summary.contains("ECC L")); assertTrue(summary.contains("version 39"))
            assertFalse(summary.contains(payload.toString(Charsets.ISO_8859_1)))
        }
    }

    @Test fun diagnosticsNeverRetainResultTextAndPreviewChoiceIsBounded() {
        val diagnostics = ScanDiagnostics()
        val result = Result("SYNTHETIC-DO-NOT-LOG", byteArrayOf(1, 2), emptyArray(), BarcodeFormat.QR_CODE)
        result.putMetadata(ResultMetadataType.BYTE_SEGMENTS, listOf(ByteArray(25)))
        result.putMetadata(ResultMetadataType.ERROR_CORRECTION_LEVEL, "L")
        diagnostics.success(result)
        assertFalse(diagnostics.summary().contains("SYNTHETIC"))
        assertTrue(diagnostics.summary().contains("bytes 25"))
        val best = QrScanner.previewStrategy().getBestPreviewSize(listOf(Size(640, 480), Size(1920, 1080), Size(3840, 2160)), Size(1080, 1920))
        assertEquals(Size(1920, 1080), best)
    }
}
