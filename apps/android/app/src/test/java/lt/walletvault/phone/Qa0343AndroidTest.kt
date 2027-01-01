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
    @Test fun backgroundStateIsAccessibleWithoutReadingTheFormAndClearsOnCompletionOrBack() {
        shadowOf(RuntimeEnvironment.getApplication()).grantPermissions("android.permission.HIDE_OVERLAY_WINDOWS")
        val controller = Robolectric.buildActivity(MainActivity::class.java).setup().visible()
        val activity = controller.get()
        val title = field(activity, "appTitle") as TextView
        val work = MainActivity::class.java.getDeclaredMethod("backgroundWork", String::class.java, Function0::class.java)
            .apply { isAccessible = true }
        val executor = field(activity, "worker") as java.util.concurrent.ExecutorService
        val task: () -> Unit = {}
        try {
            assertEquals(View.ACCESSIBILITY_LIVE_REGION_POLITE, title.accessibilityLiveRegion)
            assertEquals(View.ACCESSIBILITY_LIVE_REGION_NONE, (field(activity, "content") as View).accessibilityLiveRegion)
            assertNull(title.stateDescription)
            work.invoke(activity, "Preparing response…", task)
            assertEquals("Preparing response…", title.stateDescription)
            assertEquals("WalletVault", title.text)
            executor.submit {}.get(10, java.util.concurrent.TimeUnit.SECONDS)
            shadowOf(Looper.getMainLooper()).idle()
            assertNull(title.stateDescription)
            work.invoke(activity, "", task)
            assertNull(title.stateDescription)
            work.invoke(activity, "Checking the paired PC…", task)
            assertEquals("Checking the paired PC…", title.stateDescription)
            activity.onBackPressedDispatcher.onBackPressed()
            assertNull(title.stateDescription)
        } finally {
            controller.pause().stop().destroy()
        }
    }

    @Test fun barsAndKeyboardReserveOnlyTheLargestBottomInset() {
        shadowOf(RuntimeEnvironment.getApplication()).grantPermissions("android.permission.HIDE_OVERLAY_WINDOWS")
        val controller = Robolectric.buildActivity(MainActivity::class.java).setup().visible()
        val activity = controller.get()
        val root = field(activity, "root") as View
        val gap = (20 * activity.resources.displayMetrics.density).toInt()
        for (nav in listOf(24, 96)) {
            for (ime in listOf(0, 620, 0)) {
                ViewCompat.dispatchApplyWindowInsets(root, WindowInsetsCompat.Builder()
                    .setInsets(WindowInsetsCompat.Type.statusBars(), Insets.of(0, 72, 0, 0))
                    .setInsets(WindowInsetsCompat.Type.navigationBars(), Insets.of(0, 0, 0, nav))
                    .setInsets(WindowInsetsCompat.Type.ime(), Insets.of(0, 0, 0, ime)).build())
                assertEquals(gap + 72, root.paddingTop)
                assertEquals(maxOf(nav, ime), root.paddingBottom)
            }
        }
        controller.pause().stop().destroy()
    }

    @Test fun queuedPinKeyboardIsCancelledOnVisibilityAndWhenLeavingTheForm() {
        shadowOf(RuntimeEnvironment.getApplication()).grantPermissions("android.permission.HIDE_OVERLAY_WINDOWS")
        val controller = Robolectric.buildActivity(MainActivity::class.java).setup().visible()
        val activity = controller.get()
        val root = field(activity, "root") as View
        val show = MainActivity::class.java.getDeclaredMethod("showPin", String::class.java,
            String::class.java, Boolean::class.javaPrimitiveType, Boolean::class.javaPrimitiveType,
            Function1::class.java).apply { isAccessible = true }
        val confirm: (String) -> Unit = { error("Unexpected submission") }
        try {
            show.invoke(activity, "Test", "", false, false, confirm)
            val edit = field(activity, "input") as EditText
            assertSame(edit, field(activity, "pendingKeyboard"))
            for (visible in listOf(true, false)) {
                ViewCompat.dispatchApplyWindowInsets(root, WindowInsetsCompat.Builder()
                    .setVisible(WindowInsetsCompat.Type.ime(), visible).build())
                assertNull(field(activity, "pendingKeyboard"))
            }
            show.invoke(activity, "Test", "", false, false, confirm)
            assertNotSame(edit, field(activity, "pendingKeyboard"))
            assertNotNull(field(activity, "pendingKeyboard"))
            activity.onBackPressedDispatcher.onBackPressed()
            shadowOf(Looper.getMainLooper()).idleFor(1, java.util.concurrent.TimeUnit.SECONDS)
            assertNull(field(activity, "pendingKeyboard"))
            assertNull(field(activity, "input"))
        } finally {
            controller.pause().stop().destroy()
        }
    }

    @Test fun compactLayouts() {
        val out = File(requireNotNull(System.getProperty("walletvault.uiOutput")), "extra").apply { mkdirs() }
        for (font in listOf(1f, 1.5f, 2f)) {
            RuntimeEnvironment.setFontScale(font)
            shadowOf(RuntimeEnvironment.getApplication()).grantPermissions("android.permission.HIDE_OVERLAY_WINDOWS")
            val controller = Robolectric.buildActivity(MainActivity::class.java).setup().visible()
            val a = controller.get()
            fun call(n: String, vararg v: Any?) = MainActivity::class.java.declaredMethods.single {
                it.name == n && it.parameterCount == v.size
            }.apply { isAccessible = true }.invoke(a, *v)
            val root = field(a, "root") as View
            val d = a.resources.displayMetrics.density
            val cb: (String) -> Unit = {}
            fun shot(name: String, ww: Int = 360, hh: Int = 800, ime: Int = 0, r: View = root) {
                val width = (ww*d).toInt()
                val h = (hh*d).toInt()
                if (r === root) ViewCompat.dispatchApplyWindowInsets(root, WindowInsetsCompat.Builder()
                    .setInsets(WindowInsetsCompat.Type.ime(), Insets.of(0,0,0,(ime*d).toInt()))
                    .setInsets(WindowInsetsCompat.Type.systemBars(), Insets.of(0,(24*d).toInt(),0,(24*d).toInt())).build())
                repeat(2) {
                    r.measure(View.MeasureSpec.makeMeasureSpec(width,View.MeasureSpec.EXACTLY),
                        View.MeasureSpec.makeMeasureSpec(h,if(r === root) View.MeasureSpec.EXACTLY else View.MeasureSpec.AT_MOST))
                    r.layout(0,0,r.measuredWidth,r.measuredHeight)
                    shadowOf(Looper.getMainLooper()).idle()
                }
                val img = Bitmap.createBitmap(width,r.height,Bitmap.Config.ARGB_8888)
                r.draw(Canvas(img))
                if (ime > 0) {
                    val button = all(root).filterIsInstance<Button>().single { it.text == "Proceed" }
                    val viewport = button.parent.parent as ScrollView
                    assertTrue("$name $font must expose Proceed", button.bottom <= viewport.height + viewport.scrollY)
                }
                File(out,"$name-$font.png").outputStream().use { img.compress(Bitmap.CompressFormat.PNG,100,it) }
                img.recycle()
            }
            fun click(text: String) = all(root).filterIsInstance<Button>().first { it.text == text && it.visibility == View.VISIBLE }.performClick()
            val card = field(a, "surfaceCard") as ViewGroup
            val inset = (20 * d).toInt()
            fun checkPanel(panel: View) {
                assertEquals(listOf(inset, inset, inset, inset),
                    listOf(panel.paddingLeft, panel.paddingTop, panel.paddingRight, panel.paddingBottom))
            }
            fun checkBack() {
                checkPanel(card)
                val back = all(root).filterIsInstance<Button>().single { it.isShown && it.text == "Back" }
                assertNull(back.backgroundTintList)
                assertEquals(card.height - inset, back.bottom)
                assertEquals(inset, back.left)
                assertEquals(card.width - inset, back.right)
                checkActionArea(card)
            }
            shot("idle")
            all(root).filterIsInstance<Button>().forEach { checkPanel(it.parent as View) }
            shot("small-home",320,640)
            val scroll = all(root).filterIsInstance<ScrollView>().first()
            scroll.scrollTo(0,100000)
            shot("home-end",320,640)
            call("showPhoneSettings")
            shot("settings")
            checkBack()
            val reset = all(root).filterIsInstance<Button>().single { it.text == "Reset application" }
            val release = all(root).filterIsInstance<TextView>().single { it.text.startsWith("v" + BuildConfig.VERSION_NAME) }
            assertSame(reset.parent, release.parent)
            assertEquals((24 * d).toInt(), release.top - reset.bottom)
            call("showNotice", "Unable to open the file.")
            call("showNotice", "Choose another file.")
            val settings = field(a, "body") as ViewGroup
            assertEquals("Choose another file.", (settings.getChildAt(1) as TextView).text)
            assertFalse(all(root).filterIsInstance<TextView>().any { it.text == "Unable to open the file." })
            checkActionArea(card)
            click("Back")
            val scanner = call("scannerView") as com.journeyapps.barcodescanner.DecoratedBarcodeView
            shot("scanner")
            checkBack()
            assertTrue(scanner.barcodeView.isUseTextureView)
            assertEquals(card.width - 2 * inset, scanner.width)
            assertEquals(View.GONE, scanner.statusView.visibility)
            val progress = field(a, "scanProgress") as TextView
            assertEquals(View.GONE, progress.visibility)
            call("showScanProgress", 7, 11)
            shot("scanner-progress")
            assertEquals("Scanned 7 of 11", progress.text.toString())
            assertTrue(progress.isShown)
            assertEquals(View.ACCESSIBILITY_LIVE_REGION_POLITE, progress.accessibilityLiveRegion)
            assertEquals((12 * d).toInt(), progress.top - scanner.bottom)
            checkBack()
            call("showScanProgress", 179, 180)
            shot("scanner-progress-small", 320, 640)
            assertTrue(scanner.height > 0 && progress.bottom <= (progress.parent as View).height)
            assertTrue(progress.layout.getEllipsisCount(0) == 0)
            checkBack()
            assertEquals(listOf("Back"), all(root).filterIsInstance<Button>().filter { it.isShown }.map { it.text.toString() })
            click("Back")
            assertTrue(all(root).filterIsInstance<Button>().any { it.isShown && it.text == "Scan QR code" })
            call("showUsbWaiting")
            shot("waiting")
            checkBack()
            click("Open a request file manually")
            val launch = shadowOf(a).nextStartedActivityForResult
            shadowOf(a).receiveResult(launch.intent,android.app.Activity.RESULT_CANCELED,null)
            shadowOf(Looper.getMainLooper()).idle()
            shot("cancel-file")
            assertFalse(all(root).filterIsInstance<TextView>().any { it.isShown && it.text.startsWith("Checking for request") })
            call("showIdle")
            call("showUsbFolderSetup",null,false)
            shot("prepare")
            checkBack()
            click("Back")
            call("showUsbFolderSetup",null,true)
            shot("prepared")
            checkBack()
            click("Back")
            val audit = JSONObject("""{"reserve_audit":{"purpose":"Audit","network":"bitcoin","members":[{"address":"bc1qsyntheticaddress0000000000000000000000"}]},"header":{"id":"11111111-2222-4333-8444-555555555555"}}""")
                .put("desktop_public", "1".repeat(64))
            var approved = false
            call("showReserveAudit",audit, { approved = true })
            shot("audit")
            click("Review addresses")
            shot("audit-details")
            checkBack()
            click("Back")
            assertFalse(approved)
            assertFalse(all(root).filterIsInstance<Button>().any { it.isShown && it.text == "Identity matches" })
            click("Review addresses")
            click("Addresses match")
            assertFalse(approved)
            click("Identity matches")
            assertTrue(approved)
            audit.getJSONObject("reserve_audit").put("purpose","Change")
            audit.put("registry_challenge", JSONObject().put("batch","2".repeat(64)))
            approved = false
            call("showReserveAudit",audit, { approved = true })
            shot("registry")
            click("Review addresses")
            shot("registry-details")
            click("Back")
            assertFalse(approved)
            assertFalse(all(root).filterIsInstance<Button>().any { it.isShown && it.text == "Identity matches" })
            click("Review addresses")
            click("Addresses match")
            assertFalse(approved)
            click("Identity matches")
            assertTrue(approved)
            approved = false
            val many = audit.getJSONObject("reserve_audit").getJSONArray("members")
            for (i in 2..17) many.put(JSONObject().put("address", "bc1qsyntheticaddress$i"))
            call("showReserveAudit",audit, { approved = true })
            click("Review addresses")
            click("Next addresses")
            shot("registry-page")
            click("Back")
            click("Next addresses")
            click("Next addresses")
            assertFalse(approved)
            click("Addresses match")
            shot("registry-confirm")
            click("Cancel")
            assertFalse(approved)
            call("showIdle")
            call("showPin","New WalletVault PIN","Create and repeat a new PIN. Record the new matching recovery phrase after the change. Old matching pairs remain valid.",true,true,cb)
            shot("change")
            shot("change-ime",360,800,312)
            call("promptSecret","Replacement phone: 24-word recovery phrase",false,null,"",cb)
            shot("replace")
            val changeAddress = "SYNTHETIC-CHANGE-00000000000000000000000000"
            val btc = transfer().put("network","bitcoin").put("symbol","BTC").put("recipient","SYNTHETIC-DEMO")
                .put("fee_symbol","BTC").put("fee","0.00001").put("change","0.00019").put("change_address",changeAddress)
            call("showPaymentPin",btc,false,cb)
            shot("btc-change")
            assertTrue(all(root).filterIsInstance<TextView>().any { it.text == changeAddress })
            click("Verify full address and details")
            val btcDialog = field(a,"approvalDetails") as android.app.AlertDialog
            assertTrue(all(btcDialog.window!!.decorView).filterIsInstance<TextView>().any { it.text.contains(changeAddress) && it.text.contains("0.00019 BTC") })
            shot("btc-details",360,800,0,btcDialog.window!!.decorView)
            btcDialog.dismiss()
            call("showPaymentPin",btc.put("change","0.00000000"),false,cb)
            shot("btc-no-change")
            assertTrue(all(root).filterIsInstance<TextView>().any { it.text == "None" })
            assertFalse(all(root).filterIsInstance<TextView>().any { it.text == changeAddress })
            call("showPaymentPin",transfer(),true,cb)
            shot("payment",360,800,315)
            shot("payment-small",320,640,280)
            all(root).filterIsInstance<ScrollView>().first().scrollTo(0,100000)
            shot("pay-end",320,640,280)
            click("Verify full address and details")
            val details = field(a,"approvalDetails") as android.app.AlertDialog
            shot("details",320,680,0,details.window!!.decorView)
            details.dismiss()
            for (save in listOf(false,true)) {
                call("promptPhrasePassword",save,cb)
                val dialog = field(a,"phrasePasswordDialog") as android.app.AlertDialog
                shot(if(save) "save-file" else "open-file",320,680,0,dialog.window!!.decorView)
                dialog.dismiss()
            }
            call("showPaymentPin",transfer().put("network","tron").put("symbol","USDT").put("fee_symbol","TRX").put("tron_fees_estimated",true).put("energy_limit","15").put("fee","15"),false,cb)
            shot("tron",360,800,312)
            controller.pause().stop().destroy()
        }
        RuntimeEnvironment.setFontScale(1f)
    }
    private fun checkActionArea(card: ViewGroup) {
        for (index in 1 until card.childCount) {
            assertTrue("Only buttons belong below the scroll area", card.getChildAt(index) is Button)
        }
    }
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
            assertEquals(height - ((bottom + 20) * density).toInt(), card.bottom)
            val image = Bitmap.createBitmap(width, height, Bitmap.Config.ARGB_8888)
            val state = if (keyboard) "ime" else "full"
            root.draw(Canvas(image))
            File(out, "synthetic-payment-font-$fontScale-$state.png").outputStream().use { image.compress(Bitmap.CompressFormat.PNG, 100, it) }
            image.recycle()
        }
        render(false)
        render(true)
        val approval = all(root).single { it.tag == "payment_approval" }
        checkActionArea(field(activity, "surfaceCard") as ViewGroup)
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
        val back = all(dialog.window!!.decorView).filterIsInstance<Button>().single { it.text == "Back to approval" }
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
