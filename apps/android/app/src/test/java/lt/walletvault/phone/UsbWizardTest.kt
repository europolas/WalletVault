package lt.walletvault.phone

import android.app.KeyguardManager
import android.os.Handler
import android.os.Looper
import android.util.AtomicFile
import android.view.View
import android.view.ViewGroup
import android.view.inputmethod.EditorInfo
import android.widget.Button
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
import java.io.File
import javax.crypto.Cipher
import javax.crypto.spec.SecretKeySpec

/** Synthetic native-core setup, modeled authenticated storage, no real phone/funds. */
@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34], qualifiers = "w411dp-h891dp-420dpi")
@GraphicsMode(GraphicsMode.Mode.NATIVE)
class UsbWizardTest {
    @Test fun scannerCountsOnlyUniquePartsAcrossCyclesAndResetsOnBack() {
        val controller = start()
        val a = controller.get()
        val scanner = MainActivity::class.java.getDeclaredMethod("scannerView").apply { isAccessible = true }
        val collect = MainActivity::class.java.getDeclaredMethod("collectFrame", String::class.java).apply { isAccessible = true }
        val request = fixture().getString("initial_request").toByteArray()
        val hash = java.security.MessageDigest.getInstance("SHA-256").digest(request).joinToString("") { "%02x".format(it) }
        val id = java.util.UUID.randomUUID()
        val parts = request.toList().chunked((request.size + 10) / 11)
        assertEquals(11, parts.size)
        fun deliver(i: Int) {
            val payload = java.util.Base64.getEncoder().encodeToString(parts[i].toByteArray())
            collect.invoke(a, "WVQR1|$id|$i|11|$hash|$payload")
            shadowOf(Looper.getMainLooper()).idle()
        }
        scanner.invoke(a)
        deliver(4)
        assertTrue(texts(a).contains("Scanned 1 of 11"))
        click(a, "Back")
        scanner.invoke(a)
        assertFalse(texts(a).any { it.startsWith("Scanned ") })
        val seen = mutableSetOf<Int>()
        for (i in listOf(4,4,5,6,8,9,10,0,1,2,3,4,5,6)) {
            seen.add(i)
            deliver(i)
            assertTrue(texts(a).contains("Scanned ${seen.size} of 11"))
            assertTrue(all(a.window.decorView).filterIsInstance<EditText>().isEmpty())
        }
        deliver(7)
        assertFalse(texts(a).any { it.startsWith("Scanned ") })
        assertTrue(texts(a).contains("Step 1 of 3 · WalletVault PIN"))
        controller.pause().stop().destroy()
    }

    @Test fun usbPairingSurvivesRequestedScreenLockSetup() {
        val controller = start()
        val a = controller.get()
        val lock = shadowOf(a.getSystemService(android.content.Context.KEYGUARD_SERVICE) as KeyguardManager)
        lock.setIsDeviceSecure(false)
        MainActivity::class.java.getDeclaredField("usbApprovalActive").apply { isAccessible = true }.set(a, true)
        prepare(a, fixture().getString("initial_request"), null)
        capture(a, "require-lock-1.0.png")
        val deadline = MainActivity::class.java.getDeclaredField("requestDeadline").apply { isAccessible = true }
        val original = deadline.getLong(a)
        click(a, "Set up screen lock")
        val launch = shadowOf(a).nextStartedActivityForResult
        controller.pause()
        lock.setIsDeviceSecure(true)
        controller.resume().visible()
        shadowOf(a).receiveResult(launch.intent, android.app.Activity.RESULT_OK, null)
        shadowOf(Looper.getMainLooper()).idle()
        assertEquals(original, deadline.getLong(a))
        assertEquals(2, all(a.window.decorView).filterIsInstance<EditText>().size)
        capture(a, "lock-return-1.0.png")
        controller.pause().stop().destroy()
    }
    private class Folder : ExchangeFolder {
        val files = java.util.concurrent.ConcurrentHashMap<String, ByteArray>()
        override fun read(name: String, limit: Int) = files[name]?.also { require(it.size <= limit) }
        override fun write(name: String, bytes: ByteArray) { files[name] = bytes.copyOf() }
    }
    private fun all(v: View): List<View> = listOf(v) + if (v is ViewGroup) (0 until v.childCount).flatMap { all(v.getChildAt(it)) } else emptyList()
    private fun texts(a: MainActivity) = all(a.window.decorView).filterIsInstance<TextView>().map { it.text.toString() }
    private fun await(test: () -> Boolean) {
        val until = System.nanoTime() + 60_000_000_000
        while (!test() && System.nanoTime() < until) { shadowOf(Looper.getMainLooper()).idle(); Thread.sleep(10) }
        assertTrue("Native USB wizard operation must complete", test())
    }
    private fun click(a: MainActivity, text: String) = all(a.window.decorView).filterIsInstance<Button>().single { it.visibility == View.VISIBLE && it.text.toString() == text }.performClick()
    private fun capture(a: MainActivity, name: String) {
        val view = a.window.decorView; view.measure(View.MeasureSpec.makeMeasureSpec(1080, View.MeasureSpec.EXACTLY), View.MeasureSpec.makeMeasureSpec(2340, View.MeasureSpec.EXACTLY)); view.layout(0, 0, 1080, 2340)
        val bitmap = android.graphics.Bitmap.createBitmap(1080, 2340, android.graphics.Bitmap.Config.ARGB_8888); view.draw(android.graphics.Canvas(bitmap))
        val folder = File(requireNotNull(System.getProperty("walletvault.uiOutput"))).resolve("usb-wizard").apply { mkdirs() }
        File(folder, name).outputStream().use { bitmap.compress(android.graphics.Bitmap.CompressFormat.PNG, 100, it) }; bitmap.recycle()
    }
    private data class Flow(val activity: MainActivity, val storage: DeviceStorage, val folder: Folder, val approve: () -> Unit, val authCount: () -> Int)
    private fun prepare(a: MainActivity, packet: String, store: String?, backupOnly: Boolean = false): Flow {
        val key = SecretKeySpec(ByteArray(32) { (it + 5).toByte() }, "AES")
        val file = AtomicFile(File(a.filesDir, "phone-store.device"))
        if (store != null) { val writer = DeviceStorage(file, { key }) { cipher, _, done -> done(cipher) }; writer.write(store) {}; writer.close() }
        if (backupOnly) { file.baseFile.copyTo(File(file.baseFile.path + ".bak")); file.baseFile.delete() }
        val handler = Handler(Looper.getMainLooper()); var approve: (() -> Unit)? = null; var count = 0
        val auth = AuthenticationFlow(post = { work -> handler.post { work() }; Unit }, after = { ms, work -> handler.postDelayed({ work() }, ms); Unit }, ready = { true },
            launch = { cipher, _, done, _ -> count++; approve = { (cipher as AuthBoundCipher).guard.approved = true; done(cipher) }; {} }, busyChanged = {}, error = { fail(it) })
        val authenticate = MainActivity::class.java.getDeclaredMethod("authenticate", Cipher::class.java, String::class.java, kotlin.jvm.functions.Function1::class.java).apply { isAccessible = true }
        val storage = DeviceStorage(file, { key }, cipherFactory = { AuthBoundCipher() }) { cipher, reason, done -> authenticate.invoke(a, cipher, reason, done) }
        MainActivity::class.java.getDeclaredField("authentication\$delegate").apply { isAccessible = true }.set(a, lazyOf(auth))
        MainActivity::class.java.getDeclaredField("deviceStorage\$delegate").apply { isAccessible = true }.set(a, lazyOf(storage))
        val folder = Folder(); val mailbox = UsbMailbox(folder)
        if (packet.startsWith("WVQR1|")) {
            MainActivity::class.java.getDeclaredMethod("collectFrame", String::class.java).apply { isAccessible = true }.invoke(a, packet)
        } else {
            mailbox.poll(); folder.files["WV-${mailbox.waitId}.wvrequest"] = JSONObject().put("protocol", "WalletVault/USBMailbox/1").put("wait_id", mailbox.waitId).put("request", packet).toString().toByteArray()
            assertEquals(packet, mailbox.poll())
            MainActivity::class.java.getDeclaredField("mailbox").apply { isAccessible = true }.set(a, mailbox)
            MainActivity::class.java.getDeclaredMethod("connectOptical", String::class.java).apply { isAccessible = true }.invoke(a, packet)
        }
        return Flow(a, storage, folder, { await { approve != null }; approve!!(); shadowOf(Looper.getMainLooper()).idle() }, { count })
    }
    private fun fixture(): JSONObject = JSONObject(File(requireNotNull(System.getProperty("walletvault.usbSetupFixture"))).readText())
    private fun start() : org.robolectric.android.controller.ActivityController<MainActivity> {
        val app = RuntimeEnvironment.getApplication(); shadowOf(app).grantPermissions("android.permission.HIDE_OVERLAY_WINDOWS")
        shadowOf(app.getSystemService(android.content.Context.KEYGUARD_SERVICE) as KeyguardManager).setIsDeviceSecure(true)
        return Robolectric.buildActivity(MainActivity::class.java).setup().visible()
    }
    @Test fun badRecoveryChecksumKeepsTheSameRequestUntilWordsAreCorrected() {
        val controller = start()
        val a = controller.get()
        val time = System.currentTimeMillis()
        val inner = JSONObject().put("protocol", "WalletVault/RecoverFull/1")
            .put("issued_ms", time).put("expires_ms", time + 600_000)
            .put("desktop_public", "0".repeat(64)).put("header", JSONObject().put("id", "synthetic-archive"))
        val packet = JSONObject().put("protocol", "WalletVault/USBRequest/1")
            .put("session_id", java.util.UUID.randomUUID().toString())
            .put("issued_ms", time).put("expires_ms", time + 600_000)
            .put("public_key", java.util.Base64.getEncoder().encodeToString(ByteArray(1216)))
            .put("authentication", "").put("request", inner.toString()).toString()
        val flow = prepare(a, packet, null)
        val good = List(23) { "abandon" }.plus("art").joinToString(" ")
        val bad = List(24) { "abandon" }.joinToString(" ")
        fun field() = all(a.window.decorView).filterIsInstance<EditText>().single()
        fun ready() = JSONObject(flow.folder.files.getValue("WalletVault.ready").toString(Charsets.UTF_8))
        val originalSlot = ready().getString("wait_id")
        val originalHash = ready().getString("request_hash")
        await { texts(a).contains("Identity matches") }
        assertTrue(texts(a).any { it.contains("PC identity") })
        assertTrue(all(a.window.decorView).filterIsInstance<EditText>().isEmpty())
        click(a, "Identity matches")
        field().setText(bad)
        field().onEditorAction(EditorInfo.IME_ACTION_DONE)
        await { texts(a).any { it.contains("checksum is invalid") } }
        assertEquals(bad, field().text.toString())
        assertEquals("processing", ready().getString("state"))
        assertEquals("RECOVERY_PHRASE_INVALID", ready().getString("error_code"))
        assertTrue(flow.folder.files.containsKey("WV-$originalSlot.wvrequest"))
        assertFalse(flow.folder.files.keys.any { it.endsWith(".wvresponse") })
        assertEquals(0, flow.authCount())
        field().text.clear()
        field().clearFocus()
        capture(a, "android-restore-checksum-retry.png")
        field().setText(good)
        field().onEditorAction(EditorInfo.IME_ACTION_DONE)
        await { texts(a).any { it.contains("ORIGINAL WalletVault PIN") } }
        assertEquals(originalSlot, ready().getString("wait_id"))
        assertEquals(originalHash, ready().getString("request_hash"))
        assertTrue(ready().isNull("error_code"))
        assertFalse(flow.folder.files.keys.any { it.endsWith(".wvresponse") })
        assertEquals(0, flow.authCount())
        controller.pause().stop().destroy()
    }
    @Test fun oneUsbSetupHasPinPhraseAcknowledgmentOneComparisonAndDone() {
        val f = fixture(); val controller = start(); val a = controller.get(); val flow = prepare(a, f.getString("initial_request"), null)
        val pins = all(a.window.decorView).filterIsInstance<EditText>(); assertEquals(2, pins.size)
        pins.forEach { it.setText(f.getString("pin")) }; pins.last().onEditorAction(EditorInfo.IME_ACTION_DONE)
        flow.approve(); await { texts(a).contains("Step 2 of 3 · Save recovery phrase") }
        assertEquals(1, flow.authCount()); assertFalse(flow.storage.isUnlocked)
        assertFalse(flow.folder.files.keys.any { it.endsWith(".wvresponse") })
        assertFalse(texts(a).any { it.contains("Changing the WalletVault PIN changes") })
        capture(a, "android-setup-phrase-synthetic.png")
        click(a, "I saved these words"); await { texts(a).contains("Step 3 of 3 · Compare code") }
        assertEquals(1, flow.folder.files.keys.count { it.endsWith(".wvresponse") })
        assertEquals(1, flow.folder.files.keys.count { it.endsWith(".wvrequest") })
        assertEquals(1, flow.authCount()); assertFalse(texts(a).contains("Continue setup"))
        capture(a, "android-setup-compare.png")
        click(a, "Done"); assertTrue(texts(a).contains("Scan QR code")); assertTrue(File(a.filesDir, "phone-store.device").exists())
        controller.pause().stop().destroy()
    }
    @Test fun qrPairingChangeShowsOnlyTheMethodThenThreeGroups() = pairingChange(false)
    @Test fun usbPairingChangeShowsOnlyTheMethodThenSendsTheFile() = pairingChange(true)

    private fun pairingChange(usb: Boolean) {
        val f = fixture()
        val controller = start()
        val a = controller.get()
        val flow = prepare(a, f.getString(if (usb) "pairing_usb" else "pairing_frame"), f.getString("store"))
        flow.approve()
        await { texts(a).contains("Change phone pairing type") }
        val screen = texts(a).joinToString(" ")
        assertTrue(screen.contains(if (usb) "Use USB" else "Use QR codes"))
        assertFalse(listOf("Wallet:", "Record:", "Asset:", "Address:", "Network:", "Verify unlock").any { screen.contains(it) })
        capture(a, if (usb) "pairing-usb.png" else "pairing-qr.png")
        val pin = all(a.window.decorView).filterIsInstance<EditText>().single()
        pin.setText(f.getString("pin"))
        assertFalse(screen.contains("Review the action") || screen.contains("Waiting for WalletVault PIN"))
        val proceed = all(a.window.decorView).filterIsInstance<Button>().single { it.text == "Proceed" }
        assertTrue(proceed.filterTouchesWhenObscured)
        assertEquals((12 * a.resources.displayMetrics.density).toInt(), proceed.top - pin.bottom)
        assertEquals(pin.width, proceed.width)
        if (usb) pin.onEditorAction(EditorInfo.IME_ACTION_DONE) else click(a, "Proceed")
        assertFalse(proceed.isEnabled)
        if (usb) {
            await { texts(a).contains("Response sent") }
            assertEquals(1, flow.folder.files.keys.count { it.endsWith(".wvresponse") })
        } else {
            await { texts(a).contains("12-character response") }
            assertTrue(texts(a).any { it.matches(Regex("[A-Z2-7]{4}\\s+[A-Z2-7]{4}\\s+[A-Z2-7]{4}")) })
            assertTrue(flow.folder.files.isEmpty())
        }
        assertFalse(flow.storage.isUnlocked)
        controller.pause().stop().destroy()
    }

    @Test fun existingPairCompletesProtectionWithOneOsApprovalAndTheExistingAppPin() {
        val f = fixture(); val controller = start(); val a = controller.get(); val flow = prepare(a, f.getString("tpm_request"), f.getString("store"))
        flow.approve(); await { all(a.window.decorView).filterIsInstance<EditText>().size == 1 }
        val pin = all(a.window.decorView).filterIsInstance<EditText>().single(); assertEquals("WalletVault PIN", pin.hint)
        pin.setText(f.getString("pin")); pin.onEditorAction(EditorInfo.IME_ACTION_DONE)
        await { texts(a).contains("Response sent") }; assertEquals(1, flow.authCount()); assertFalse(flow.storage.isUnlocked)
        assertEquals(1, flow.folder.files.keys.count { it.endsWith(".wvresponse") }); capture(a, "android-setup-response-sent.png")
        assertFalse(texts(a).any { it.contains("Windows must confirm the result.") })
        val done = all(a.window.decorView).filterIsInstance<Button>().single { it.text == "Done" }
        val card = done.parent as ViewGroup
        assertEquals(card.height - card.paddingBottom, done.bottom)
        click(a, "Done")
        assertTrue(texts(a).contains("Scan QR code"))
        controller.pause().stop().destroy()
    }
    @Test fun reinstalledPhoneReportsMissingSetupBeforeAnyPinOrSystemPrompt() {
        val f = fixture(); val controller = start(); val a = controller.get()
        val flow = prepare(a, f.getString("tpm_request"), null)
        await { texts(a).contains("This phone is not paired") }
        assertEquals(0, flow.authCount())
        assertTrue(all(a.window.decorView).filterIsInstance<EditText>().isEmpty())
        assertFalse(File(a.filesDir, "phone-store.device").exists())
        assertFalse(flow.folder.files.keys.any { it.endsWith(".wvresponse") })
        val ready = JSONObject(flow.folder.files.getValue("WalletVault.ready").toString(Charsets.UTF_8))
        assertEquals("setup_required", ready.getString("state"))
        assertEquals("PHONE_SETUP_REQUIRED", ready.getString("error_code"))
        val hash = java.security.MessageDigest.getInstance("SHA-256").digest(f.getString("tpm_request").toByteArray()).joinToString("") { "%02x".format(it) }
        assertEquals(hash, ready.getString("request_hash"))
        assertTrue(texts(a).any { it.contains("No PIN was checked") })
        assertTrue(texts(a).any { it.contains("Security → Change phone") })
        capture(a, "android-reinstalled-phone.png")
        controller.pause().stop().destroy()
    }
    @Test fun recoverableAtomicBackupIsOpenedInsteadOfTreatingThePhoneAsNew() {
        val f = fixture(); val controller = start(); val a = controller.get()
        val flow = prepare(a, f.getString("tpm_request"), f.getString("store"), backupOnly = true)
        flow.approve(); await { all(a.window.decorView).filterIsInstance<EditText>().size == 1 }
        assertFalse(texts(a).contains("Set up this phone in Windows"))
        controller.pause().stop().destroy()
    }
    @Test fun rejectionBeforeAppPinNamesTheRequestStageAndKeepsTheEncryptedStore() {
        val f = fixture(); val packet = JSONObject(f.getString("tpm_request")).put("authentication", "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=").toString()
        val controller = start(); val a = controller.get(); val flow = prepare(a, packet, f.getString("store"))
        val before = File(a.filesDir, "phone-store.device").readBytes(); flow.approve()
        await { texts(a).contains("Action failed") }
        assertTrue(texts(a).any { it.contains("WV-T06") }); assertFalse(texts(a).any { it.contains("Incorrect WalletVault PIN") })
        assertTrue(all(a.window.decorView).filterIsInstance<EditText>().isEmpty()); assertArrayEquals(before, File(a.filesDir, "phone-store.device").readBytes())
        assertFalse(flow.storage.isUnlocked); assertFalse(flow.folder.files.keys.any { it.endsWith(".wvresponse") })
        assertTrue(texts(a).contains("Retry USB setup")); capture(a, "android-setup-request-rejected.png")
        controller.pause().stop().destroy()
    }
    @Test fun automaticUsbRecoveryPhraseUtilityKeepsPinAndWordsOnPhone() {
        val f=fixture();val controller=start();val a=controller.get()
        val request=JSONObject().put("protocol","WalletVault/PhoneAction/1").put("action","recovery_phrase").toString()
        val flow=prepare(a,request,f.getString("store"));flow.approve()
        await { all(a.window.decorView).filterIsInstance<EditText>().size==1 }
        capture(a, "recovery-pin.png")
        val pin = all(a.window.decorView).filterIsInstance<EditText>().single()
        pin.setText(f.getString("pin"))
        click(a, "Proceed")
        await { texts(a).contains("Record your recovery phrase") }
        val word = Regex("""(\d{1,2})\. [a-z]+""")
        val numbers = texts(a).mapNotNull { word.matchEntire(it)?.groupValues?.get(1)?.toInt() }
        assertEquals((1..24).toList(), numbers)
        assertFalse(texts(a).any { it.startsWith("Record all 24 words") })
        assertFalse(flow.storage.isUnlocked);assertEquals(1,flow.authCount());assertFalse(flow.folder.files.keys.any{it.endsWith(".wvresponse")})
        controller.pause().stop().destroy()
    }
    @Test fun automaticUsbPinUtilityRetainsBothRequiredHardwareApprovals() {
        val f=fixture();val controller=start();val a=controller.get()
        val request=JSONObject().put("protocol","WalletVault/PhoneAction/1").put("action","change_pin").toString()
        val flow=prepare(a,request,f.getString("store"));flow.approve()
        await { all(a.window.decorView).filterIsInstance<EditText>().size==1 }
        val old=all(a.window.decorView).filterIsInstance<EditText>().single();old.setText(f.getString("pin"));old.onEditorAction(EditorInfo.IME_ACTION_DONE)
        await { all(a.window.decorView).filterIsInstance<EditText>().size==2 }
        val fields=all(a.window.decorView).filterIsInstance<EditText>();fields.forEach{it.setText("485932")};fields.last().onEditorAction(EditorInfo.IME_ACTION_DONE)
        await { flow.authCount()==2 };flow.approve();await { texts(a).contains("PIN changed") }
        assertFalse(flow.storage.isUnlocked);assertEquals(2,flow.authCount());assertFalse(flow.folder.files.keys.any{it.endsWith(".wvresponse")})
        controller.pause().stop().destroy()
    }

}
