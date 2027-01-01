package lt.walletvault.phone

import android.app.Activity
import android.app.AlertDialog
import android.app.Instrumentation
import android.content.Intent
import android.os.Bundle
import android.view.View
import android.view.ViewGroup
import android.view.WindowInsets
import android.view.WindowManager
import android.widget.EditText
import android.widget.Button
import android.widget.CheckBox
import android.widget.ImageButton
import android.os.SystemClock
import android.widget.TextView
import org.json.JSONArray
import org.json.JSONObject

/** Debug test APK only. No app entry point, PIN, pairing, credentials or network. */
class AddressProtectionInstrumentation : Instrumentation() {
    override fun onCreate(arguments: Bundle?) {
        super.onCreate(arguments)
        start()
    }

    private fun labels(v: View): List<TextView> = when (v) {
        is ViewGroup -> (0 until v.childCount).flatMap { labels(v.getChildAt(it)) }
        is TextView -> listOf(v)
        else -> emptyList()
    }

    override fun onStart() {
        val result = Bundle()
        try {
            val a = startActivitySync(Intent(targetContext, MainActivity::class.java)
                .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_CLEAR_TASK)) as MainActivity
            waitForIdleSync()
            val root = a.window.decorView
            fun checkScreen(block: () -> Unit) {
                val task = java.util.concurrent.FutureTask { block() }
                runOnMainSync(task)
                task.get()
                waitForIdleSync()
            }
            fun has(text: String) = labels(root).any { it.isShown && it.text.toString() == text }
            fun click(text: String) = checkScreen {
                val b = labels(root).filterIsInstance<Button>().single { it.isShown && it.text.toString() == text }
                check(b.isEnabled && b.performClick())
            }
            fun awaitWindowFocus() {
                val deadline = SystemClock.elapsedRealtime() + 15000L
                var focused = false
                do {
                    checkScreen { focused = root.hasWindowFocus() && root.isLaidOut }
                    if (!focused) SystemClock.sleep(100)
                } while (!focused && SystemClock.elapsedRealtime() < deadline)
                check(focused) { "Activity did not receive window focus" }
            }
            awaitWindowFocus()
            checkScreen {
                val title = labels(root).single { it.text == "WalletVault" }
                check(title.accessibilityLiveRegion == View.ACCESSIBILITY_LIVE_REGION_POLITE)
                check(title.stateDescription == null)
                val controller = checkNotNull(a.window.insetsController)
                val lightBackgroundFlags = android.view.WindowInsetsController.APPEARANCE_LIGHT_STATUS_BARS or
                    android.view.WindowInsetsController.APPEARANCE_LIGHT_NAVIGATION_BARS
                check(controller.systemBarsAppearance and lightBackgroundFlags == 0)
                val settings = MainActivity::class.java.getDeclaredField("settingsButton")
                    .apply { isAccessible = true }.get(a) as ImageButton
                check(settings.isShown && settings.drawable != null && settings.performClick())
            }
            checkScreen { check(has("v${BuildConfig.VERSION_NAME} · Released ${BuildConfig.RELEASE_DATE}")) }
            click("Back")
            checkScreen {
                check(has("Start USB setup") && has("Scan QR code"))
                val approval = MainActivity::class.java.getDeclaredMethod("showOpticalApproval",
                    String::class.java, Long::class.javaPrimitiveType).apply { isAccessible = true }
                approval.invoke(a, "A".repeat(12), SystemClock.elapsedRealtime() + 65000L)
                check(has("AAAA AAAA AAAA"))
                check(labels(root).any { it.isShown && Regex("Phone time remaining: [0-9]+:[0-5][0-9]").matches(it.text) })
            }
            click("Dismiss")
            checkScreen {
                val response = MainActivity::class.java.getDeclaredMethod("showResponse",
                    JSONObject::class.java, Boolean::class.javaPrimitiveType).apply { isAccessible = true }
                val synthetic = JSONObject().put("response_file", "SYNTHETIC")
                    .put("comparison_code", "TEST").put("recovery_phrase", "SYNTHETIC EXAMPLE")
                response.invoke(a, synthetic, true)
                val recorded = labels(root).filterIsInstance<CheckBox>().single()
                val save = labels(root).single { it.text.toString() == "Save encrypted response file" }
                check(recorded.isShown && recorded.text.toString() == "I recorded the recovery phrase separately")
                check(!recorded.isChecked && !save.isEnabled)
                recorded.performClick()
                check(save.isEnabled)
                recorded.performClick()
                check(!save.isEnabled)
                a.onBackPressedDispatcher.onBackPressed()
            }
            checkScreen {
                check(has("Start USB setup"))
                val backup = MainActivity::class.java.getDeclaredMethod("showFactorBackup",
                    String::class.java, String::class.java).apply { isAccessible = true }
                backup.invoke(a, "SYNTHETIC", "EXAMPLE")
                val recorded = labels(root).filterIsInstance<CheckBox>().single()
                check(recorded.isShown && recorded.text.toString() == "I recorded recovery key R separately")
                check(!recorded.isChecked && recorded.filterTouchesWhenObscured)
                a.onBackPressedDispatcher.onBackPressed()
            }
            val scanner = MainActivity::class.java.getDeclaredMethod("scannerView").apply { isAccessible = true }
            val progress = MainActivity::class.java.getDeclaredMethod("showScanProgress",
                Int::class.javaPrimitiveType, Int::class.javaPrimitiveType).apply { isAccessible = true }
            checkScreen { scanner.invoke(a) }
            checkScreen { check(has("Back") && !has("Scanned 7 of 11")); progress.invoke(a, 7, 11) }
            checkScreen { check(has("Scanned 7 of 11") && has("Back")) }
            click("Back")
            checkScreen { check(!has("Scanned 7 of 11") && has("Scan QR code")) }
            val change = "SYNTHETIC-CHANGE-00000000000000000000000000"
            val batch = JSONObject().put("purpose", "Change").put("network","bitcoin")
                .put("members", JSONArray((1..17).map { JSONObject().put("address","bc1qsyntheticaddress$it") }))
            val request = JSONObject().put("reserve_audit",batch).put("desktop_public","1".repeat(64))
                .put("registry_challenge", JSONObject().put("batch","2".repeat(64)))
                .put("header",JSONObject().put("id","11111111-2222-4333-8444-555555555555"))
            val payment = JSONObject().put("network","bitcoin").put("recipient","SYNTHETIC-DEMO")
                .put("amount","0.001").put("symbol","BTC").put("fee","0.00001").put("fee_symbol","BTC")
                .put("change","0.00019").put("change_address",change)
            var continued = false
            val next = { continued = true }
            val pin: (String) -> Unit = { error("Unexpected submission") }
            val audit = MainActivity::class.java.getDeclaredMethod("showReserveAudit",JSONObject::class.java,Function0::class.java)
                .apply { isAccessible = true }
            val showPayment = MainActivity::class.java.getDeclaredMethod("showPaymentPin",JSONObject::class.java,
                Boolean::class.javaPrimitiveType,Function1::class.java).apply { isAccessible = true }
            checkScreen {
                check(a.window.attributes.flags and WindowManager.LayoutParams.FLAG_SECURE != 0)
                check(has("Scan QR code") && has("Start USB setup"))
                for (bad in listOf("", "a\nb", "a ".repeat(3), "bc1qsyntheticaddress1", "x".repeat(257))) {
                    val malformed = JSONObject(request.toString())
                    malformed.getJSONObject("reserve_audit").getJSONArray("members").getJSONObject(16).put("address",bad)
                    val error = runCatching { audit.invoke(a,malformed,next) }.exceptionOrNull()
                    check(error?.cause is IllegalArgumentException && !continued && !has("Identity matches"))
                }
                audit.invoke(a,request,next)
            }
            checkScreen { check(!has("Identity matches")) }
            click("Review addresses")
            click("Next addresses")
            click("Back")
            click("Next addresses")
            click("Next addresses")
            checkScreen { check(!continued && !has("Identity matches")) }
            click("Addresses match")
            checkScreen { check(!continued && has("Identity matches")) }
            click("Cancel")
            checkScreen { check(!continued); audit.invoke(a,request,next) }
            checkScreen { check(!has("Identity matches")) }
            click("Review addresses")
            click("Next addresses")
            click("Next addresses")
            click("Addresses match")
            click("Identity matches")
            awaitWindowFocus()
            checkScreen { check(continued); showPayment.invoke(a,payment,false,pin) }
            checkScreen { check(has(change) && has("Proceed")) }
            // Wait for a real IME and the final scroll position, without entering a PIN.
            val deadline = SystemClock.elapsedRealtime() + 30000L
            var stable = 0
            var state = ""
            do {
                checkScreen {
                    val insets = root.rootWindowInsets
                    val field = labels(root).filterIsInstance<EditText>().single()
                    val button = labels(root).single { it.text == "Proceed" }
                    val keyboardTop = root.height - insets.getInsets(WindowInsets.Type.ime()).bottom
                    fun fullyVisible(view: View): Boolean {
                        val rect = android.graphics.Rect()
                        return view.getGlobalVisibleRect(rect) && rect.height() == view.height &&
                            rect.bottom <= keyboardTop
                    }
                    val ime = insets.isVisible(WindowInsets.Type.ime())
                    val pinVisible = fullyVisible(field)
                    val actionVisible = fullyVisible(button)
                    val focused = root.hasWindowFocus() && field.hasFocus()
                    state = "window=${root.hasWindowFocus()} focus=${field.hasFocus()} ime=$ime " +
                        "keyboardTop=$keyboardTop inputVisible=$pinVisible proceedVisible=$actionVisible"
                    stable = if (ime && focused && pinVisible && actionVisible) stable + 1 else 0
                }
                if (stable < 2) SystemClock.sleep(150)
            } while (stable < 2 && SystemClock.elapsedRealtime() < deadline)
            check(stable >= 2) { "PIN keyboard check failed: $state" }
            result.putString("keyboard", state)
            click("Verify full address and details")
            checkScreen {
                val dialog = MainActivity::class.java.getDeclaredField("approvalDetails")
                    .apply { isAccessible = true }.get(a) as AlertDialog
                check(labels(dialog.window!!.decorView).any { it.text.contains(change) && it.text.contains("0.00019 BTC") })
                dialog.dismiss()
            }
            checkScreen { showPayment.invoke(a,payment.put("change","0.00000000"),false,pin) }
            checkScreen { check(!has(change) && has("None")); a.finish() }
            result.putString("result","PASS Address Protection / reserve pages, back, cancel, identity, BTC change, details, no change, malformed addresses refused, QR progress and Back, settings, USB, timer, recovery labels, system bars, accessibility and PIN keyboard")
            finish(Activity.RESULT_OK,result)
        } catch (error: Throwable) {
            result.putString("result","FAIL "+error.stackTraceToString().take(3500))
            finish(Activity.RESULT_CANCELED,result)
        }
    }
}
