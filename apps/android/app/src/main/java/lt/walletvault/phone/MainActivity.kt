package lt.walletvault.phone

import android.Manifest
import android.app.KeyguardManager
import android.app.admin.DevicePolicyManager
import android.content.Intent
import android.provider.Settings
import android.text.method.PasswordTransformationMethod
import android.content.pm.PackageManager
import android.content.res.ColorStateList
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import android.graphics.Path
import android.graphics.Rect
import android.graphics.Typeface
import android.graphics.drawable.GradientDrawable
import android.os.Bundle
import android.os.SystemClock
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyInfo
import android.security.keystore.KeyProperties
import android.text.InputFilter
import android.text.InputType
import android.util.AtomicFile
import android.view.KeyEvent
import android.view.MotionEvent
import android.view.View
import android.view.ViewGroup
import android.view.WindowManager
import android.view.inputmethod.EditorInfo
import android.widget.*
import androidx.activity.OnBackPressedCallback
import androidx.activity.SystemBarStyle
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.contract.ActivityResultContracts
import android.hardware.biometrics.BiometricManager
import android.hardware.biometrics.BiometricPrompt
import androidx.core.content.ContextCompat
import androidx.core.content.edit
import androidx.core.graphics.withClip
import androidx.core.net.toUri
import androidx.core.view.ViewCompat
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.doOnLayout
import androidx.fragment.app.FragmentActivity
import com.google.zxing.BarcodeFormat
import com.journeyapps.barcodescanner.*
import org.json.JSONObject
import java.io.File
import java.security.KeyStore
import java.util.concurrent.Executors
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.SecretKeyFactory
import uniffi.wv_phone_bridge.*

/** Offline factor only. One scan entry, explicit PIN approval, no financial key input. */
class MainActivity : FragmentActivity() {
    private val alias = "WalletVault.DeviceEnvelope.v1"
    private val worker = Executors.newSingleThreadExecutor()
    private val storeFile by lazy { AtomicFile(File(filesDir, "phone-store.device")) }
    private val approvalFile by lazy { AtomicFile(File(noBackupFilesDir, "optical-approval.device")) }
    private val approvalStorage by lazy { DeviceStorage(approvalFile, ::key, approvalOnly = true) { cipher, reason, done -> authenticate(cipher, reason, done) } }
    private var approvalDeadline = 0L
    private var resumeApprovalAuthentication = false
    private val approvalCountdown = android.os.Handler(android.os.Looper.getMainLooper())
    private val frames = mutableListOf<String>()
    private val seenFrames = mutableSetOf<String>()
    private var camera: DecoratedBarcodeView? = null
    private var scanProgress: TextView? = null
    private var activeManual: ManualSession? = null
    private var activeTpm: TpmSession? = null
    private var recoveryFlow = false
    private val deviceStorage by lazy { DeviceStorage(storeFile, ::key) { cipher, reason, done -> authenticate(cipher, reason, done) } }
    private val authentication by lazy { AuthenticationFlow(
        post = { action -> flowExpiry.post { action() }; Unit },
        after = { delay, action -> flowExpiry.postDelayed({ action() }, delay); Unit },
        ready = { !isDestroyed && !isFinishing && lifecycle.currentState.isAtLeast(androidx.lifecycle.Lifecycle.State.RESUMED) && window.decorView.hasWindowFocus() },
        launch = ::launchSystemAuthentication,
        busyChanged = { busy -> if (::scan.isInitialized) scan.isEnabled = jobs == 0 && !busy },
        error = { message ->
            if (resumeApprovalAuthentication) {
                resumeApprovalAuthentication = false
                approvalStorage.close()
                showRetainedApproval()
                showNotice("The code remains hidden. Authenticate again or dismiss this approval.")
            } else fail(message)
        }
    ) }
    private val authInProgress get() = authentication.isBusy
    private val flowExpiry = android.os.Handler(android.os.Looper.getMainLooper())
    private val expireFlow = Runnable { clearFlow(); showMessage("Session expired", "Create a new request in Windows and open it again.") }
    private val hideImportedPhrase = Runnable { clearFlow(); showPhoneSettings() }
    @Volatile private var generation = 0
    private var activePinChange: PhonePinChangeSession? = null
    private val workerGeneration = ThreadLocal<Int>()
    private var jobs = 0
    private lateinit var root: LinearLayout
    private lateinit var brand: LinearLayout
    private lateinit var appTitle: TextView
    private lateinit var surfaceCard: LinearLayout
    private var backButton: Button? = null
    private var homeVisible = false
    private var readOnlyRecovery = false
    private var protectedPhraseWords: ViewGroup? = null
    private var phrasePasswordDialog: android.app.AlertDialog? = null
    private var pendingPhraseFile: ByteArray? = null
    private var approvalDetails: android.app.AlertDialog? = null
    private var pendingKeyboard: EditText? = null
    private var lastInsets = WindowInsetsCompat.Builder().build()
    private lateinit var content: FrameLayout
    private lateinit var body: LinearLayout
    private var notice: TextView? = null
    private lateinit var settingsButton: ImageButton
    private lateinit var openRequest: Button
    private var mailbox: UsbMailbox? = null
    private var usbPolling = false
    private var usbApprovalActive = false
    private var usbFolderPrepared = false
    private var usbFlow = false
    private var pinSubmitted = false
    private val usbPoll: Runnable = object : Runnable {
        override fun run() {
            val current=mailbox ?: return
            if(!usbPolling) {
                usbPolling=true
                worker.execute {
                    try {
                        val packet=current.poll()
                        runOnUiThread {
                            if(mailbox===current) {
                                usbPolling=false
                                if(packet!=null) {
                                    usbApprovalActive=true
                                    usbInterruptionMarker(true)
                                    connectOptical(packet)
                                }
                            }
                        }
                    }
                    catch (error: Exception) { runOnUiThread { if (mailbox === current) recoverUsbExchange(error) } }
                }
            }
            flowExpiry.postDelayed(this,1500)
        }
    }
    private var pickerOpen = false
    private var pendingResponse: String? = null
    private lateinit var scan: Button
    private var input: EditText? = null
    private var repeated: EditText? = null
    private var pendingBackup: String? = null
    private var backupAcknowledgment: CheckBox? = null
    private var saveGeneration = -1
    private var cameraPermissionGeneration = -1
    private var showingResponse = false
    private var primaryAction: () -> Unit = { beginScan() }
    private var securityResume: (() -> Unit)? = null
    private var securityGeneration = -1
    private var settingScreenLock = false
    private var requestDeadline = 0L
    private val secureLockSettings = registerForActivityResult(ActivityResultContracts.StartActivityForResult()) {
        settingScreenLock = false
        val resume = securityResume ?: return@registerForActivityResult
        securityResume = null
        if (securityGeneration != generation) return@registerForActivityResult
        if (SystemClock.elapsedRealtime() >= requestDeadline) expireFlow.run()
        else if (deviceSecure()) resume()
        else if (usbApprovalActive) showUsbInterrupted()
        else { showMessage("Screen lock required", "Android secure screen lock is not enabled. Set up an Android screen lock, then scan a new QR code."); resetScanAction() }
    }
    private class AlwaysMaskedPassword : PasswordTransformationMethod() {
        override fun getTransformation(source: CharSequence, view: View): CharSequence = object : CharSequence {
            override val length: Int get() = source.length
            override fun get(index: Int): Char { if (index !in 0 until length) throw IndexOutOfBoundsException(); return '\u2022' }
            override fun subSequence(startIndex: Int, endIndex: Int): CharSequence { if (startIndex < 0 || endIndex > length || startIndex > endIndex) throw IndexOutOfBoundsException(); return "•".repeat(endIndex - startIndex) }
            override fun toString(): String = "•".repeat(length)
        }
    }
    private fun deviceSecure() = (getSystemService(KEYGUARD_SERVICE) as KeyguardManager).isDeviceSecure
    private fun resetScanAction() { primaryAction = { beginScan() }; scan.setText(R.string.scan_qr); scan.contentDescription = getString(R.string.scan_qr_description); scan.visibility = View.VISIBLE; if (::openRequest.isInitialized) { openRequest.setText(R.string.start_usb_setup);openRequest.setOnClickListener{if(jobs==0 && !authInProgress)startUsbProcess()};openRequest.visibility = View.VISIBLE } }
    private fun requireSecureDevice(packet: String): Boolean {
        if (deviceSecure()) return true
        showMessage("Screen lock required", "Set up an Android screen PIN, pattern or password before continuing. Your WalletVault PIN is separate. Pairing will resume when you return from Settings.")
        securityGeneration = generation; securityResume = { openRequestPacket(packet, requestDeadline) }
        if (::openRequest.isInitialized) openRequest.visibility = View.GONE; scan.setText(R.string.configure_screen_lock); scan.contentDescription = scan.text; scan.visibility = View.VISIBLE
        primaryAction = {
            if (!settingScreenLock) {
                settingScreenLock = true
                try {
                    try { secureLockSettings.launch(Intent(DevicePolicyManager.ACTION_SET_NEW_PASSWORD)) }
                    catch (_: android.content.ActivityNotFoundException) { secureLockSettings.launch(Intent(Settings.ACTION_SECURITY_SETTINGS)) }
                } catch (_: android.content.ActivityNotFoundException) {
                    settingScreenLock = false
                    showNotice("Open Android Settings to enable screen lock, then start a new request.")
                }
            }
        }
        return false
    }
    private fun formatIdentity(publicKey: String): String = publicKey.uppercase(java.util.Locale.ROOT).chunked(8).chunked(4).joinToString("\n") { it.joinToString(" ") }
    private val ink = Color.rgb(231, 239, 248)
    private val muted = Color.rgb(163, 183, 202)
    private val accent = Color.rgb(0, 211, 236)
    private val background = Color.rgb(11, 20, 30)
    private val surface = Color.rgb(18, 32, 47)
    private val cameraPermission = registerForActivityResult(ActivityResultContracts.RequestPermission()) { granted ->
        if (cameraPermissionGeneration != generation) return@registerForActivityResult
        if (granted) startCamera() else showIdle()
    }
    private val chooseExchange = registerForActivityResult(object : ActivityResultContracts.OpenDocumentTree() {
        override fun createIntent(context: android.content.Context, input: android.net.Uri?): Intent =
            super.createIntent(context, input).putExtra(Intent.EXTRA_LOCAL_ONLY, true)
    }) { uri ->
        pickerOpen=false
        if (uri == null) {
            showUsbFolderSetup("Folder selection was cancelled. You can try again.")
        } else if (!UsbFolderSetup.accepts(uri)) {
            showUsbFolderSetup("Selected: ${UsbFolderSetup.selectedLabel(uri)}. Select WalletVault inside your phone's Internal storage → Download.")
        } else try {
            contentResolver.takePersistableUriPermission(uri,Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_WRITE_URI_PERMISSION)
            getSharedPreferences("usb-exchange",MODE_PRIVATE).edit { putString("tree", uri.toString()) }
            startUsbProcess()
        } catch (_: SecurityException) {
            showUsbFolderSetup("Android did not grant folder access. Open WalletVault and tap Use this folder, then Allow.")
        } catch (_: Exception) {
            showUsbFolderSetup("The folder could not be opened. Choose the local WalletVault folder again.")
        }
    }
    private fun showUsbFolderSetup(note: String? = null, prepared: Boolean = usbFolderPrepared) {
        showMessage("Allow the USB folder", (note?.let { "$it\n\n" } ?: "") +
            if (prepared) "WalletVault created its USB folder.\n\nTap Choose folder, then Use this folder → Allow.\n\nInternal storage / Download / WalletVault"
            else "Choose WalletVault inside Internal storage / Download, then tap Use this folder → Allow. If the folder is missing, retry preparation below.")
        showBack()
        wizardAction("Choose folder") { pickerOpen = true; chooseExchange.launch(UsbFolderSetup.initialUri) }
        if (!prepared) body.addView(outlinedButton("Retry folder preparation").apply { setOnClickListener { if (jobs == 0) prepareUsbFolder() } }, formItemParams())
    }
    private fun prepareUsbFolder(note: String? = null) {
        clearFlow(); usbFlow = true
        showMessage("Preparing the USB folder", "Preparing Internal storage → Download → WalletVault.")
        showBack()
        backgroundWork("") {
            val prepared = UsbFolderSetup.prepare(contentResolver)
            ui { usbFolderPrepared = prepared; showUsbFolderSetup(note, prepared) }
        }
    }
    private fun recoverUsbExchange(error: Exception) {
        if (error is SecurityException || error is java.io.FileNotFoundException) {
            // A listed persisted grant can be stale or point to a deleted folder.
            // Forget only the exchange location, never the encrypted phone store.
            val preferences = getSharedPreferences("usb-exchange", MODE_PRIVATE)
            val previous = preferences.getString("tree", null)?.toUri()
            preferences.edit { remove("tree") }
            if (previous != null && UsbFolderSetup.accepts(previous)) runCatching {
                contentResolver.releasePersistableUriPermission(previous, Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_WRITE_URI_PERMISSION)
            }
            prepareUsbFolder("Folder access needs approval again.")
        } else {
            clearFlow(); usbFlow = true
            showMessage("USB transfer paused", if (error is org.json.JSONException || error is IllegalArgumentException) "The incoming USB request could not be read. Start a fresh request in Windows." else "The shared folder could not be read or written. Retry USB, or choose the folder again.")
            showBack()
            wizardAction("Retry USB") { startUsbProcess() }
            body.addView(outlinedButton("Choose folder").apply { setOnClickListener { if (jobs == 0) { clearFlow(); usbFlow = true; showUsbFolderSetup(); pickerOpen = true; chooseExchange.launch(UsbFolderSetup.initialUri) } } }, formItemParams())
        }
    }
    private fun startUsbProcess(): Unit {
        clearFlow(); usbFlow = true
        val saved=getSharedPreferences("usb-exchange",MODE_PRIVATE).getString("tree",null)?.toUri()
        if(saved==null || !UsbFolderSetup.accepts(saved) || contentResolver.persistedUriPermissions.none{it.uri==saved && it.isReadPermission && it.isWritePermission}) {
            prepareUsbFolder()
            return
        }
        mailbox=UsbMailbox(SafExchangeFolder(contentResolver,saved));usbPolling=false
        showUsbWaiting()
        flowExpiry.post(usbPoll)
    }
    private fun showUsbWaiting() {
        showMessage("Checking for request…", "Connect USB and enable Android File transfer (MTP). Select this phone in the Windows authorization page. Requests and encrypted responses transfer automatically. Keep WalletVault open. Your PIN and Android security approval remain required.")
        showBack()
        body.addView(outlinedButton("Open a request file manually").apply {
            setOnClickListener {
                clearFlow()
                pickerOpen = true
                loadRequest.launch(arrayOf("application/octet-stream", "*/*"))
            }
        }, formItemParams())
    }
    private val loadRequest = registerForActivityResult(ActivityResultContracts.OpenDocument()) { uri ->
        pickerOpen = false
        if (uri != null) try {
            val rawPacket = contentResolver.openInputStream(uri)!!.use { readLimited(it, 2 * 1024 * 1024).toString(Charsets.UTF_8) }
            val packet = if(JSONObject(rawPacket).optString("protocol")=="WalletVault/USBMailbox/1") JSONObject(rawPacket).getString("request") else rawPacket
            require(JSONObject(packet).optString("protocol") in listOf("WalletVault/USBRequest/1", "WalletVault/PhoneAction/1")) { "Select the .wvrequest file saved by Windows in USB mode." }
            connectOptical(packet)
        } catch (e: Exception) { fail(e.message ?: "Could not read the PC request file.") }
        else showIdle()
    }
    private val saveResponse = registerForActivityResult(ActivityResultContracts.CreateDocument("application/octet-stream")) { uri ->
        pickerOpen = false
        val file = pendingResponse
        if (uri != null && file != null) try {
            contentResolver.openOutputStream(uri, "wt")!!.use { it.write(file.toByteArray(Charsets.UTF_8)) }
            showNotice("Response saved.")
        } catch (_: Exception) { showNotice("Could not save the response. Choose another local folder and try again.") }
        else showNotice("Save cancelled. You can save the encrypted response again while the session is active.")
    }
    private val saveBackup = registerForActivityResult(ActivityResultContracts.CreateDocument("application/octet-stream")) { uri ->
        val backup = pendingBackup; pendingBackup = null
        if (saveGeneration != generation) return@registerForActivityResult
        if (uri != null && backup != null) {
            try { contentResolver.openOutputStream(uri, "wt")!!.use { it.write(backup.toByteArray(Charsets.UTF_8)) }; showMessage("Backup saved", "Keep R separately. Recovery still requires the original PIN and your PC password."); backupAcknowledgment = null }
            catch (_: Exception) { fail("Could not save the factor backup.") }
        } else { backupAcknowledgment?.isEnabled = true; backupAcknowledgment?.isChecked = false; showNotice("Save cancelled. Confirm that you recorded R and try again.") }
    }
    private val savePhraseFile = registerForActivityResult(ActivityResultContracts.CreateDocument("application/octet-stream")) { uri ->
        pickerOpen = false
        val file = pendingPhraseFile ?: return@registerForActivityResult
        pendingPhraseFile = null
        protectedPhraseWords?.visibility = View.VISIBLE
        if (uri == null) showNotice("Save cancelled.")
        else try {
            requireNotNull(contentResolver.openOutputStream(uri, "wt")).use { it.write(file) }
            showNotice("Encrypted recovery phrase saved. Keep its export password separately.")
        } catch (_: Exception) {
            showNotice("The recovery phrase file could not be saved completely. Choose another location and try again.")
        } finally { file.fill(0) }
    }
    private val choosePhraseFile = registerForActivityResult(ActivityResultContracts.OpenDocument()) { uri ->
        pickerOpen = false
        if (uri != null) try {
            val file=requireNotNull(contentResolver.openInputStream(uri)).use { readLimited(it,256) }
            promptPhrasePassword(false) { password ->
                backgroundWork("Opening encrypted recovery phrase…") {
                    val words = runCatching { openRecoveryPhraseFile(file,password) }.getOrNull()
                    ui {
                        if(words==null)showNotice("Unable to open the recovery phrase file. Check the file and its export password.")
                        else {
                            showMessage("Recovery phrase opened", "Use these words on the recovery phone with the PIN that matches this phrase.")
                            showRecoveryPhrase(words,false,true,allowExport=false)
                            wizardAction("Hide recovery phrase") { clearFlow(); showPhoneSettings() }
                            showingResponse=true
                            flowExpiry.postDelayed(hideImportedPhrase,60_000)
                        }
                    }
                }
            }
        } catch (_: Exception) { showNotice("This file could not be read as a WalletVault recovery phrase.") }
    }
    private val openBackup = registerForActivityResult(ActivityResultContracts.OpenDocument()) { uri ->
        if (uri != null) try {
            val backup = contentResolver.openInputStream(uri)!!.use { readLimited(it, 6 * 1024 * 1024).toString(Charsets.UTF_8) }
            promptSecret("Recovery key R", false) { recovery -> promptSecret("Original backup PIN", true) { oldPin ->
                unlockStore { current -> showPin("Restore phone factors", "Enter your WalletVault PIN. The original backup PIN and R cannot replace your PC password.") { currentPin -> backgroundWork("Restoring factors…") {
                        val restored = importFactorBackup(current, backup, recovery, oldPin, currentPin)
                        ui { encryptStore(restored) { showMessage("Factors restored", "Now pair this phone again in Windows. You still need the wallet backup and PC password.") } }
                    } }
                }
            } }
        } catch (_: Exception) { fail("Invalid or oversized factor backup.") }
    }
    private fun dp(value: Int) = (value * resources.displayMetrics.density).toInt()
    private fun formItemParams() = LinearLayout.LayoutParams(-1, -2).apply { topMargin = dp(12) }
    private fun View.padPanel() {
        val inset = dp(20)
        setPadding(inset, inset, inset, inset)
    }
    private fun panel(fill: Int = surface, radius: Int = 16) = GradientDrawable().apply {
        setColor(fill); cornerRadius = dp(radius).toFloat(); setStroke(dp(1), Color.rgb(36, 57, 76))
    }
    private fun Button.styleAction(primary: Boolean) {
        isAllCaps = false
        textSize = if (primary) 17f else 14f
        setTextColor(if (primary) this@MainActivity.background else ink)
        backgroundTintList = if (primary) ColorStateList.valueOf(accent) else null
        background = panel(if (primary) accent else surface, 12)
        setPadding(dp(16), dp(8), dp(16), dp(8))
        minHeight = dp(if (primary) 56 else 48)
        filterTouchesWhenObscured = true
    }
    private fun primaryButton(title: String) = Button(this).apply { text = title; styleAction(true) }
    private fun outlinedButton(title: String) = Button(this).apply { text = title; styleAction(false) }
    private fun label(value: CharSequence, size: Float = 15f, color: Int = ink, strong: Boolean = false) = TextView(this).apply {
        text = value; textSize = size; setTextColor(color); if (strong) setTypeface(typeface, Typeface.BOLD)
        setLineSpacing(dp(3).toFloat(), 1f); isSaveEnabled = false
    }
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        window.addFlags(WindowManager.LayoutParams.FLAG_SECURE)
        if (android.os.Build.VERSION.SDK_INT >= 31) window.setHideOverlayWindows(true)
        // The root paints both bars. Keep light icons on the dark surface in either system theme.
        val barsStyle = SystemBarStyle.dark(Color.TRANSPARENT)
        enableEdgeToEdge(statusBarStyle = barsStyle, navigationBarStyle = barsStyle)
        root = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL; setBackgroundColor(this@MainActivity.background); filterTouchesWhenObscured = true }
        ViewCompat.setOnApplyWindowInsetsListener(root) { view, insets ->
            lastInsets = insets
            if (insets.isVisible(WindowInsetsCompat.Type.ime())) pendingKeyboard = null
            val bars = insets.getInsets(WindowInsetsCompat.Type.systemBars() or WindowInsetsCompat.Type.displayCutout())
            val ime = insets.getInsets(WindowInsetsCompat.Type.ime())
            val bottom=if(readOnlyRecovery)bars.bottom else maxOf(bars.bottom,ime.bottom)
            view.setPadding(dp(20) + bars.left, dp(20) + bars.top, dp(20) + bars.right, bottom)
            insets
        }
        brand = LinearLayout(this).apply { gravity = android.view.Gravity.CENTER_VERTICAL }
        brand.addView(ImageView(this).apply { setImageResource(R.drawable.ic_walletvault); importantForAccessibility = View.IMPORTANT_FOR_ACCESSIBILITY_NO }, LinearLayout.LayoutParams(dp(36), dp(40)))
        appTitle = label("WalletVault", 25f, ink, true).apply {
            // Announce only the operation state, never changes in the PIN or recovery form.
            accessibilityLiveRegion = View.ACCESSIBILITY_LIVE_REGION_POLITE
            maxLines = 1
            setAutoSizeTextTypeUniformWithConfiguration(14, 25, 1, android.util.TypedValue.COMPLEX_UNIT_SP)
        }
        brand.addView(appTitle, LinearLayout.LayoutParams(0, -2, 1f).apply { marginStart = dp(12) })
        settingsButton = ImageButton(this).apply {
            contentDescription = "Settings"
            setImageResource(R.drawable.ic_settings)
            imageTintList = ColorStateList.valueOf(ink)
            backgroundTintList = null
            background = panel(surface, 12)
            filterTouchesWhenObscured = true
            setPadding(dp(12), dp(12), dp(12), dp(12))
            setOnClickListener { showPhoneSettings() }
        }
        brand.addView(settingsButton, LinearLayout.LayoutParams(dp(48), dp(48)))
        brand.minimumHeight = dp(52)
        root.addView(brand, LinearLayout.LayoutParams(-1, -2))
        content = FrameLayout(this)
        surfaceCard=LinearLayout(this).apply { orientation=LinearLayout.VERTICAL; background=panel() }
        surfaceCard.addView(content, LinearLayout.LayoutParams(-1, 0, 1f))
        root.addView(surfaceCard, LinearLayout.LayoutParams(-1, 0, 1f).apply { topMargin = dp(20); bottomMargin = dp(20) })
        scan = primaryButton(getString(R.string.scan_qr)).apply {
            id = View.generateViewId()
            setOnClickListener { if (jobs == 0) primaryAction() }
            contentDescription = getString(R.string.scan_qr_description)
        }
        surfaceCard.addView(scan, formItemParams())
        openRequest = outlinedButton(getString(R.string.start_usb_setup)).apply { setOnClickListener { if (jobs == 0 && !authInProgress) startUsbProcess() } }
        surfaceCard.addView(openRequest, formItemParams())
        setContentView(root)
        if (approvalFile.baseFile.exists()) showRetainedApproval()
        else if(getSharedPreferences("usb-exchange",MODE_PRIVATE).getBoolean("approval_pending",false)) showUsbInterrupted()
        else showIdle()
        onBackPressedDispatcher.addCallback(this, object : OnBackPressedCallback(true) {
            override fun handleOnBackPressed() { if(usbApprovalActive) showUsbInterrupted() else {clearFlow();showIdle()} }
        })
    }
    override fun dispatchTouchEvent(event: MotionEvent): Boolean {
        // Reject full and partial overlays at the activity boundary, including
        // dynamically-created confirmation/settings buttons and the PIN field.
        if (event.flags and (MotionEvent.FLAG_WINDOW_IS_OBSCURED or MotionEvent.FLAG_WINDOW_IS_PARTIALLY_OBSCURED) != 0) return false
        return super.dispatchTouchEvent(event)
    }
    private inner class FormScroll : ScrollView(this@MainActivity) {
        var pinAction: Button? = null
        init { isSmoothScrollingEnabled = false; scrollBarStyle = View.SCROLLBARS_OUTSIDE_OVERLAY }
        override fun onLayout(changed: Boolean, left: Int, top: Int, right: Int, bottom: Int) {
            super.onLayout(changed, left, top, right, bottom)
            val action = pinAction ?: return
            val form = getChildAt(0)
            val ime = lastInsets.getInsets(WindowInsetsCompat.Type.ime()).bottom
            if (ime <= lastInsets.getInsets(WindowInsetsCompat.Type.systemBars()).bottom || height <= 0) return
            val focused = form.findFocus() as? EditText ?: input ?: return
            if (focused.parent !== form) return
            val offset = minOf(focused.top, action.bottom - height).coerceAtLeast(0)
            if (changed || scrollY == 0) scrollTo(0, offset)
        }
    }
    private fun newBody(center: Boolean = false) {
        pendingKeyboard = null
        protectedPhraseWords?.removeAllViews()
        protectedPhraseWords=null
        homeVisible = false
        readOnlyRecovery=false
        scanProgress = null
        backButton?.let { surfaceCard.removeView(it) }
        backButton = null
        surfaceCard.background = panel()
        surfaceCard.padPanel()
        notice = null
        appTitle.stateDescription = null
        ViewCompat.dispatchApplyWindowInsets(root, lastInsets)
        if(::settingsButton.isInitialized)settingsButton.visibility=View.GONE
        restoreActionButtons()
        content.removeAllViews()
        body = object : LinearLayout(this) {
            override fun onMeasure(widthMeasureSpec: Int, heightMeasureSpec: Int) {
                if (!homeVisible || childCount != 2) return super.onMeasure(widthMeasureSpec, heightMeasureSpec)
                // Measure both cards before assigning equal space. Let the outer scroll view
                // grow past its viewport when the longer instructions need more room.
                val natural = MeasureSpec.makeMeasureSpec(0, MeasureSpec.UNSPECIFIED)
                for (i in 0..1) getChildAt(i).measure(widthMeasureSpec, natural)
                val cards = 2 * maxOf(getChildAt(0).measuredHeight, getChildAt(1).measuredHeight)
                val gap = (getChildAt(1).layoutParams as LayoutParams).topMargin
                val height = maxOf(cards + gap, MeasureSpec.getSize(heightMeasureSpec))
                super.onMeasure(widthMeasureSpec, MeasureSpec.makeMeasureSpec(height, MeasureSpec.EXACTLY))
            }
        }.apply {
            orientation = LinearLayout.VERTICAL
            if (center) gravity = android.view.Gravity.CENTER_VERTICAL
        }
        content.addView(FormScroll().apply { isFillViewport = true; clipToPadding = false; addView(body) }, FrameLayout.LayoutParams(-1, -1))
    }
    private fun showIdle() {
        resetScanAction()
        newBody(); homeVisible = true; surfaceCard.background = null; surfaceCard.setPadding(0, 0, 0, 0)
        fun method(title: String, description: String, button: Button, note: String? = null): LinearLayout {
            val card = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL; background = panel(); padPanel(); minimumHeight = dp(228) }
            card.addView(label(title, 23f, ink, true))
            card.addView(label(description, 15f, muted), LinearLayout.LayoutParams(-1, -2).apply { topMargin = dp(12) })
            if (note != null) card.addView(label(note, 12f, muted), LinearLayout.LayoutParams(-1, -2).apply { topMargin = dp(12) })
            card.addView(View(this), LinearLayout.LayoutParams(1, 0, 1f))
            (button.parent as? ViewGroup)?.removeView(button)
            button.styleAction(true)
            card.addView(button, LinearLayout.LayoutParams(-1, dp(56)).apply { topMargin = dp(20) })
            return card
        }
        val pairingNote = if (hasPhoneStore()) "First-time phone setup and full TPM recovery use USB."
            else "Restoring a profile? Start USB setup. Windows will guide you. For an existing pairing, choose Security → Change phone in Windows."
        body.addView(method("Connect with QR", "Scan the Windows QR, enter your WalletVault PIN and type the phone's response on the PC.", scan, pairingNote), LinearLayout.LayoutParams(-1, 0, 1f))
        body.addView(method("Connect with USB", "Connect the cable and enable File transfer. Windows and this phone exchange the setup files automatically.", openRequest), LinearLayout.LayoutParams(-1, 0, 1f).apply { topMargin = dp(16) })
        settingsButton.visibility=View.VISIBLE
    }
    private fun showPhoneSettings() {
        showMessage("Settings", "Reset is started from Windows → Settings → Reset application. A paired request, WalletVault PIN and Android security approval are required.")
        body.addView(outlinedButton("Open encrypted recovery phrase").apply {
            setOnClickListener {
                pickerOpen=true
                try { choosePhraseFile.launch(arrayOf("application/octet-stream","*/*")) }
                catch (_: android.content.ActivityNotFoundException) {
                    pickerOpen=false
                    showNotice("Android Files is unavailable on this device.")
                }
            }
        }, formItemParams())
        body.addView(outlinedButton("Reset application").apply {
            setOnClickListener {
                showMessage("Reset from the PC","On Windows open Settings → Reset application. Scan or receive the paired reset request here, review it, then approve. For USB, keep File transfer enabled. A lost phone cannot be erased remotely.")
                showBack { showPhoneSettings() }
            }
        }, formItemParams())
        body.addView(label(getString(R.string.app_release_info, BuildConfig.VERSION_NAME, BuildConfig.RELEASE_DATE), 12f, muted).apply {
            gravity = android.view.Gravity.CENTER_HORIZONTAL
        }, LinearLayout.LayoutParams(-1, -2).apply { topMargin = dp(24) })
        showBack()
    }
    private var resetTreeUri:String?=null
    private fun erasePhoneForReset(){
        approvalFile.delete(); deviceStorage.close();activeManual?.close();activeManual=null;activeTpm?.close();activeTpm=null
        val preferences=getSharedPreferences("usb-exchange",MODE_PRIVATE);resetTreeUri=preferences.getString("tree",null)
        ResetStorage.erase(storeFile,{
            val keys=KeyStore.getInstance("AndroidKeyStore").apply {load(null)}
            if(keys.containsAlias(alias))keys.deleteEntry(alias)
            check(!keys.containsAlias(alias)){"The Android device key was not removed. No completion receipt was sent."}
        }, { ResetStorage.clearSettings(preferences::edit) })
        cacheDir.listFiles()?.forEach {it.deleteRecursively()};input?.text?.clear();repeated?.text?.clear();frames.clear();seenFrames.clear()
    }
    private fun releaseResetFolder(){val saved=resetTreeUri;resetTreeUri=null;if(saved!=null)runCatching {val uri=saved.toUri();val grant=contentResolver.persistedUriPermissions.firstOrNull {it.uri==uri};if(grant!=null)contentResolver.releasePersistableUriPermission(uri,(if(grant.isReadPermission)Intent.FLAG_GRANT_READ_URI_PERMISSION else 0) or (if(grant.isWritePermission)Intent.FLAG_GRANT_WRITE_URI_PERMISSION else 0))}}

    private fun showBack(action: () -> Unit = { onBackPressedDispatcher.onBackPressed() }) {
        scan.visibility = View.GONE
        openRequest.visibility = View.GONE
        backButton = outlinedButton("Back").apply { setOnClickListener { action() } }
        surfaceCard.addView(backButton, formItemParams())
    }
    private fun restoreActionButtons() {
        for (button in listOf(scan, openRequest)) if (button.parent !== surfaceCard) {
            (button.parent as? ViewGroup)?.removeView(button)
            surfaceCard.addView(button, formItemParams())
        }
        openRequest.styleAction(false)
    }
    private fun showMessage(title: String, message: String) {
        newBody(); body.addView(label(title, 24f, ink, true).apply { setSingleLine(false); setHorizontallyScrolling(false) }, LinearLayout.LayoutParams(-1, -2)); body.addView(label(message, 15f, muted), formItemParams())
    }
    // Put actionable feedback next to the heading, even when the form scrolls.
    private fun showNotice(text: String) {
        if (homeVisible || body.parent !is ScrollView) return
        val message = notice ?: label("", 15f, muted).apply {
            accessibilityLiveRegion = View.ACCESSIBILITY_LIVE_REGION_POLITE
            body.addView(this, minOf(1, body.childCount), formItemParams())
            notice = this
        }
        message.text = text
        (body.parent as ScrollView).scrollTo(0, 0)
    }
    private fun hasPhoneStore() = storeFile.baseFile.exists() || File(storeFile.baseFile.path + ".bak").exists()
    private fun requirePhoneStore(): Boolean {
        if (hasPhoneStore()) return true
        val waiting = mailbox
        backgroundWork("Reporting the phone setup state…") {
            if (waiting != null) runCatching { waiting.reportMissingPhoneStore() }
            ui {
                clearFlow(); usbFlow = waiting != null
                showMessage("This phone is not paired", "In WalletVault for Windows, use Security → Change phone for an existing profile, or start pairing for a new profile. No PIN was checked and no action was approved.")
                wizardAction("Wait for Windows") { startUsbProcess() }
            }
        }
        return false
    }
    private fun ui(block: () -> Unit) { val token = workerGeneration.get() ?: generation; runOnUiThread { if (token == generation && !isDestroyed && !isFinishing) block() } }
    private fun fail(message: String) { ui { val recovering = recoveryFlow; val wasUsb = usbFlow; val checkedPin = pinSubmitted
        val recoveryError = if (!recovering) null else when {
            message.contains("valid checksum") -> "RECOVERY_PHRASE_INVALID"
            message.contains("original WalletVault PIN do not match this profile") -> "RECOVERY_CREDENTIALS_MISMATCH"
            else -> null
        }
        val pendingMailbox = mailbox
        val wrongProfile = message.contains("requires an authenticated phone", true)
        val approvalError = recoveryError ?: if (wrongProfile) "PHONE_PROFILE_MISMATCH" else if (!recovering && checkedPin && message.contains("Authentication failed", true)) "PHONE_PIN_NOT_ACCEPTED" else null
        if (approvalError != null && pendingMailbox != null)
            worker.execute { runCatching { pendingMailbox.reportApprovalFailure(approvalError) } }
        clearFlow(); val explanation = when {
        wrongProfile -> "This phone is not paired with this profile. In Windows, open Security → Change phone and use the recovery phrase and its original PIN."
        recoveryError == "RECOVERY_PHRASE_INVALID" -> "Recovery phrase checksum is invalid. Check the 24 words and their order."
        recoveryError == "RECOVERY_CREDENTIALS_MISMATCH" -> "The recovery phrase and its original WalletVault PIN do not match this profile."
        message.contains("Authentication failed", true) && recovering -> "The recovery phrase, its original WalletVault PIN, or the recovery QR did not match. No response was created. Existing phone data was retained."
        message.contains("Authentication failed", true) && checkedPin -> "Incorrect WalletVault PIN or modified protected data. No response was created and no action was approved. Start a new request in Windows."
        message.contains("Authentication failed", true) -> "The PC request could not be verified before checking your WalletVault PIN. Start a fresh request in Windows."
        message.contains("secure lock screen", true) -> "Enable secure Android screen lock. Your WalletVault PIN cannot replace it."
        message.contains("permanently invalidated", true) || message.contains("KeyPermanentlyInvalidated", true) -> "The phone hardware key is no longer valid. Restore a full WalletVault backup using your recovery phrase, its original WalletVault PIN and PC password. Legacy backups still need their original factor recovery kit."
        message.contains("java.") || message.contains("android.security.") -> "The phone security operation failed. Check Android screen lock and hardware Keystore availability."
        else -> message.removePrefix("reason=")
        }
        showMessage("Action failed", explanation)
        if (wasUsb) wizardAction("Retry USB setup") { startUsbProcess() }
    } }
    private fun backgroundWork(message: String, action: () -> Unit) {
        val token = generation
        jobs++
        scan.isEnabled = false
        appTitle.stateDescription = message.ifEmpty { null }
        worker.execute {
            try { workerGeneration.set(token); if (token == generation) action() } catch (e: Exception) { if (token == generation) fail(e.message ?: "Operation failed.") }
            finally {
                workerGeneration.remove()
                runOnUiThread {
                    if (!isDestroyed) {
                        jobs = (jobs - 1).coerceAtLeast(0)
                        if (jobs == 0) appTitle.stateDescription = null
                        scan.isEnabled = jobs == 0 && !authInProgress
                    }
                }
            }
        }
    }
    private fun usbInterruptionMarker(pending: Boolean) {
        getSharedPreferences("usb-exchange",MODE_PRIVATE).edit { putBoolean("approval_pending", pending) }
    }
    private fun showUsbInterrupted() {
        clearFlow()
        usbInterruptionMarker(false)
        showMessage("Approval interrupted", "Tap Start USB setup, then press Retry approval in Windows. If Windows has closed or expired the request, start it again there.")
        wizardAction(getString(R.string.start_usb_setup)) { startUsbProcess() }
    }
    private fun clearFlow(preserveApproval: Boolean = false) {
        pendingKeyboard = null
        if(usbApprovalActive && !preserveApproval)usbInterruptionMarker(false)
        usbApprovalActive=false
        flowExpiry.removeCallbacks(hideImportedPhrase)
        phrasePasswordDialog?.dismiss()
        phrasePasswordDialog=null
        protectedPhraseWords?.removeAllViews()
        protectedPhraseWords=null
        pendingPhraseFile?.fill(0)
        pendingPhraseFile=null
        approvalCountdown.removeCallbacksAndMessages(null)
        approvalStorage.close()
        if (!preserveApproval) approvalFile.delete()
        approvalDeadline = 0L
        resumeApprovalAuthentication = false
        val previousMailbox=mailbox;mailbox=null;usbPolling=false;flowExpiry.removeCallbacks(usbPoll);if(previousMailbox!=null)worker.execute{try{previousMailbox.stop()}catch(_:Exception){}}
        generation++; authentication.close(); flowExpiry.removeCallbacks(expireFlow); deviceStorage.close(); securityResume = null; settingScreenLock = false; securityGeneration = -1; if (::scan.isInitialized) resetScanAction(); showingResponse = false; pendingBackup = null; pendingResponse = null; pickerOpen = false; backupAcknowledgment = null; usbFlow = false; pinSubmitted = false; camera?.pause(); camera = null; frames.clear(); seenFrames.clear()
        approvalDetails?.dismiss(); approvalDetails = null
        input?.text?.clear(); repeated?.text?.clear(); input = null; repeated = null
        runCatching { activeManual?.close() }; activeManual = null
        runCatching { activeTpm?.close() }; activeTpm = null
        runCatching { activePinChange?.cancel() }; runCatching { activePinChange?.close() }; activePinChange = null
        WindowCompat.getInsetsController(window, root).hide(WindowInsetsCompat.Type.ime())
    }
    private fun beginScan() {
        clearFlow(); cameraPermissionGeneration = generation
        if (ContextCompat.checkSelfPermission(this, Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED) startCamera()
        else cameraPermission.launch(Manifest.permission.CAMERA)
    }
    private fun scannerView(): DecoratedBarcodeView {
        newBody()
        content.removeAllViews()
        showBack()
        val view = object : DecoratedBarcodeView(this) {
            private val frame = Rect()
            private val roundedPreview = Path()
            private val guide = Paint(Paint.ANTI_ALIAS_FLAG).apply {
                color = accent
                strokeWidth = dp(3).toFloat()
                strokeCap = Paint.Cap.ROUND
            }
            override fun onSizeChanged(w: Int, h: Int, oldw: Int, oldh: Int) {
                super.onSizeChanged(w, h, oldw, oldh)
                val radius = dp(12).toFloat()
                roundedPreview.reset()
                roundedPreview.addRoundRect(0f, 0f, w.toFloat(), h.toFloat(), radius, radius, Path.Direction.CW)
            }
            override fun dispatchDraw(canvas: Canvas) {
                canvas.withClip(roundedPreview) { super.dispatchDraw(canvas) }
                // Follow the decoder crop, including any letterboxing from the camera.
                val crop = barcodeView.framingRect
                if (crop != null) frame.set(crop) else {
                    val half = (minOf(width, height) * .45f).toInt()
                    frame.set(width / 2 - half, height / 2 - half, width / 2 + half, height / 2 + half)
                }
                val length = dp(20).toFloat()
                for (i in 0..3) {
                    val x = (if (i % 2 == 0) frame.left else frame.right).toFloat()
                    val y = (if (i < 2) frame.top else frame.bottom).toFloat()
                    canvas.drawLine(x, y, x + if (i % 2 == 0) length else -length, y, guide)
                    canvas.drawLine(x, y, x, y + if (i < 2) length else -length, guide)
                }
            }
        }
        view.barcodeView.background = null
        view.barcodeView.setUseTextureView(true)
        view.viewFinder.setLaserVisibility(false)
        view.background = panel(background, 12)
        view.contentDescription = getString(R.string.scan_qr)
        view.statusView.visibility = View.GONE
        view.barcodeView.cameraSettings = com.journeyapps.barcodescanner.camera.CameraSettings().apply { isAutoFocusEnabled = true; focusMode = com.journeyapps.barcodescanner.camera.CameraSettings.FocusMode.CONTINUOUS }
        view.barcodeView.previewScalingStrategy = QrScanner.previewStrategy()
        view.barcodeView.marginFraction = .05
        view.barcodeView.decoderFactory = QrScanner.decoder()
        // Keep the count outside the decoder crop and the bottom action area.
        val progress = label("", 15f, accent, true).apply {
            gravity = android.view.Gravity.CENTER
            accessibilityLiveRegion = View.ACCESSIBILITY_LIVE_REGION_POLITE
            visibility = View.GONE
        }
        scanProgress = progress
        val scanner = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            addView(view, LinearLayout.LayoutParams(-1, 0, 1f))
            addView(progress, formItemParams())
        }
        content.addView(scanner, FrameLayout.LayoutParams(-1, -1))
        return view
    }
    private fun showScanProgress(received: Int, total: Int) {
        scanProgress?.apply {
            text = getString(R.string.scan_progress, received, total)
            visibility = View.VISIBLE
        }
    }
    private fun startCamera() {
        val view = scannerView()
        camera = view
        view.decodeContinuous(object : BarcodeCallback {
            override fun barcodeResult(result: BarcodeResult) { if (camera === view && jobs == 0) collectResult(result.result) }
        }); view.resume()
    }
    private fun collectResult(result: com.google.zxing.Result) {
        val binary = QrScanner.compactPacket(result)
        if (binary == null) { collectFrame(result.text); return }
        camera?.pause(); camera = null; frames.clear(); seenFrames.clear()
        connectOptical(JSONObject().put("protocol", "WalletVault/TPMCompact/1").put("packet", android.util.Base64.encodeToString(binary, android.util.Base64.NO_WRAP)).toString())
    }
    private fun collectFrame(text: String) {
        try {
            if (text.startsWith("{") && text.length <= 1200 && JSONObject(text).optString("protocol") == "WalletVault/PhoneAction/1") { camera?.pause(); camera = null; connectOptical(text); return }
            require(text.length <= 1200 && frames.size < 360) { "QR packet is too large." }
            if (!seenFrames.add(text)) return
            frames.add(text)
            val result = JSONObject(collectOptical(frames.toList()))
            if (!result.getBoolean("complete")) {
                val received = result.getInt("received"); val total = result.getInt("total")
                showScanProgress(received, total)
                return
            }
            camera?.pause(); camera = null; frames.clear(); seenFrames.clear()
            connectOptical(result.getString("text"))
        } catch (e: Exception) { fail(e.message ?: "Invalid QR packet.") }
    }
    private fun showPin(title: String, message: String, create: Boolean = false, changingPin: Boolean = false, done: (String) -> Unit) {
        pinSubmitted = false
        showMessage(title, message)
        scan.visibility = View.GONE; if (::openRequest.isInitialized) openRequest.visibility = View.GONE
        pinInputs(create, done)
        if (changingPin) repeated?.contentDescription = "Repeat new WalletVault PIN"
    }
    private fun pinInputs(create: Boolean, done: (String) -> Unit) {
        val first = pinField(if (create) "New PIN" else "WalletVault PIN")
        if (create) first.contentDescription = "New WalletVault PIN"
        input = first; body.addView(first, formItemParams())
        val second = if (create) pinField("Repeat PIN") else null
        second?.contentDescription = "Repeat WalletVault PIN"
        repeated = second
        if (second != null) { body.addView(second, formItemParams()); first.imeOptions = EditorInfo.IME_ACTION_NEXT or EditorInfo.IME_FLAG_NO_PERSONALIZED_LEARNING }
        val proceed = primaryButton("Proceed")
        // Keep the action reachable while the keyboard occupies the lower screen.
        // On very short viewports leave the entire form scrollable.
        body.addView(proceed, formItemParams())
        (body.parent as FormScroll).pinAction = proceed
        fun submit(): Boolean {
            if (jobs != 0 || !proceed.isEnabled || input !== first) return true
            val pin = first.text.toString()
            if (pin.length !in 4..8 || pin.any { it !in '0'..'9' }) { first.error = "Enter a 4–8 digit PIN"; focusPin(first); return true }
            if (second != null && second.text.toString() != pin) { second.text.clear(); second.error = "PINs do not match"; focusPin(second); return true }
            proceed.isEnabled = false
            pendingKeyboard = null
            first.text.clear(); second?.text?.clear(); first.isEnabled = false; second?.isEnabled = false
            WindowCompat.getInsetsController(window, first).hide(WindowInsetsCompat.Type.ime())
            pinSubmitted = true; done(pin); return true
        }
        proceed.setOnClickListener { submit() }
        if (second != null) first.setOnEditorActionListener { _, action, _ -> if (action == EditorInfo.IME_ACTION_NEXT) { focusPin(second); true } else false }
        (second ?: first).setOnEditorActionListener { _, action, event -> if (action == EditorInfo.IME_ACTION_DONE || event?.keyCode == KeyEvent.KEYCODE_ENTER && event.action == KeyEvent.ACTION_UP) submit() else false }
        focusPin(first)
    }
    private fun showPaymentPin(transfer: JSONObject, allowRecentBlockhashRefresh: Boolean, done: (String) -> Unit) {
        pinSubmitted = false
        newBody()
        scan.visibility = View.GONE
        openRequest.visibility = View.GONE
        body.tag = "payment_approval"
        body.addView(label("Approve payment", 24f, ink, true).apply { includeFontPadding = false })
        fun summaryRow(name: String, value: String, strong: Boolean = false) {
            val row = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL; gravity = android.view.Gravity.CENTER_VERTICAL }
            row.addView(label(name, 13f, muted).apply { includeFontPadding = false }, LinearLayout.LayoutParams(-2, -2).apply { marginEnd = dp(8) })
            row.addView(label(value, 15f, ink, strong).apply { includeFontPadding = false; setLineSpacing(0f, 1f); gravity = android.view.Gravity.END }, LinearLayout.LayoutParams(0, -2, 1f))
            body.addView(row, if (body.childCount == 1) formItemParams() else LinearLayout.LayoutParams(-1, -2))
        }
        summaryRow("Network", transfer.getString("network"))
        summaryRow("Amount", "${transfer.getString("amount")} ${transfer.getString("symbol")}", true)
        summaryRow("Fee / limit", "${transfer.getString("fee")} ${transfer.getString("fee_symbol")}")
        if (transfer.has("rent") && transfer.optString("rent") != "0") summaryRow("Account deposit", "${transfer.optString("rent")} SOL")
        val recipient = transfer.getString("recipient")
        val shortened = if (recipient.length > 24) recipient.take(10) + "…" + recipient.takeLast(10) else recipient
        summaryRow("Recipient", shortened)
        bitcoinChange(transfer)?.let { (amount, address) ->
            summaryRow("Change", amount)
            if (address != null) summaryRow("Change address", address)
        }
        val fullDetails = describeTransfer(transfer) + if (allowRecentBlockhashRefresh) "\n\nYou also approve refreshing only the recent Solana blockhash immediately before signing. The recipient, amount, instructions and approved fee must stay unchanged." else ""
        body.addView(outlinedButton("Verify full address and details").apply {
            setOnClickListener {
                if (jobs != 0 || pinSubmitted) return@setOnClickListener
                val requestedGeneration = generation
                val fields = dialogPanel("Verify payment details", fullDetails)
                val back = outlinedButton("Back to approval")
                fields.addView(back, formItemParams())
                showPanel(fields).also { dialog ->
                    back.setOnClickListener { dialog.dismiss() }
                    approvalDetails = dialog
                    dialog.setOnDismissListener { if (approvalDetails === dialog) approvalDetails = null; if (generation == requestedGeneration && body.tag == "payment_approval") input?.takeIf { it.isAttachedToWindow && it.isEnabled }?.let(::focusPin) }
                }
            }
        }, formItemParams())
        val note = when {
            transfer.optBoolean("valid_until_nonce_changes") -> "Durable nonce: its value advances and the network fee is charged even if payment fails. Verify nonce details above."
            allowRecentBlockhashRefresh -> null
            transfer.optBoolean("tron_fees_estimated") -> "TRON fees are estimated. Energy limit: ${transfer.optString("energy_limit")} TRX."
            transfer.optBoolean("rollup_l1_fee_additional") -> "Additional L1 / operator fees are not included."
            else -> "The phone stays offline. Windows signs only the payment you approve."
        }
        if (note != null) body.addView(label(note, 12f, muted), formItemParams())
        pinInputs(false, done)
    }
    private fun showApprovalPin(title: String, message: String, transfer: JSONObject?, allowRecentBlockhashRefresh: Boolean = false, done: (String) -> Unit) {
        if (transfer == null) showPin(title, message, done = done)
        else showPaymentPin(transfer, allowRecentBlockhashRefresh, done)
    }
    private fun pinField(hintText: String) = EditText(this).apply {
        minHeight = dp(60); backgroundTintList = null; hint = hintText; contentDescription = hintText; textSize = 20f; setTextColor(ink); setHintTextColor(muted)
        setPadding(dp(16), dp(8), dp(16), dp(8)); background = panel(this@MainActivity.background, 8)
        inputType = InputType.TYPE_CLASS_NUMBER or InputType.TYPE_NUMBER_VARIATION_PASSWORD
        typeface = Typeface.DEFAULT
        setSingleLine(true); filters = arrayOf(InputFilter.LengthFilter(8)); isSaveEnabled = false
        importantForAutofill = View.IMPORTANT_FOR_AUTOFILL_NO_EXCLUDE_DESCENDANTS
        imeOptions = EditorInfo.IME_ACTION_DONE or EditorInfo.IME_FLAG_NO_PERSONALIZED_LEARNING
        showSoftInputOnFocus = true; filterTouchesWhenObscured = true
        transformationMethod = AlwaysMaskedPassword()
    }
    private fun focusPin(edit: EditText) {
        edit.isFocusableInTouchMode = true
        pendingKeyboard = edit
        edit.requestFocus()
        // A newly attached editor may not have a window or an input connection yet.
        edit.doOnLayout { requestKeyboard(edit) }
    }
    private fun requestKeyboard(edit: EditText) {
        edit.post {
            if (pendingKeyboard !== edit || !edit.isAttachedToWindow || !edit.isEnabled ||
                !edit.hasWindowFocus() || isFinishing || isDestroyed) return@post
            if (!edit.hasFocus()) {
                pendingKeyboard = null
                return@post
            }
            if (lastInsets.isVisible(WindowInsetsCompat.Type.ime())) {
                pendingKeyboard = null
                return@post
            }
            WindowCompat.getInsetsController(window, edit).show(WindowInsetsCompat.Type.ime())
            // One fallback for keyboards that ignore the first request during attachment.
            // A visible IME, changing forms or clearing the flow cancels it, including after Back.
            edit.postDelayed({
                if (pendingKeyboard !== edit || !edit.hasWindowFocus()) return@postDelayed
                pendingKeyboard = null
                if (edit.isAttachedToWindow && edit.hasFocus() && edit.isEnabled &&
                    !isFinishing && !isDestroyed && !lastInsets.isVisible(WindowInsetsCompat.Type.ime())) {
                    getSystemService(android.view.inputmethod.InputMethodManager::class.java).showSoftInput(edit, 0)
                }
            }, 500)
        }
    }
    private fun connectOptical(packet: String) = openRequestPacket(packet, null)
    private fun openRequestPacket(packet: String, previousDeadline: Long?) {
        try {
            usbFlow = JSONObject(packet).optString("protocol") == "WalletVault/USBRequest/1"
            recoveryFlow = false
            val inner = if (JSONObject(packet).optString("protocol") == "WalletVault/USBRequest/1") usbRequestText(packet) else packet
            val parsed = JSONObject(inner)
            // Compact optical timestamps are inside binary bytes, not the IPC JSON.
            // The native session authenticates them and enforces absolute expiry on
            // both opening and approval. This UI timer only limits screen lifetime.
            val lifetime = if (parsed.optString("protocol") in setOf("WalletVault/PhoneAction/1", "WalletVault/TPMCompact/1")) 600_000L else {
                val issued = parsed.getLong("issued_ms"); val expires = parsed.getLong("expires_ms")
                require(expires > issued && expires - issued <= 600_000) { "Invalid QR session lifetime." }
                expires - issued
            }
            val now = SystemClock.elapsedRealtime()
            val expiresAt = previousDeadline ?: (now + lifetime)
            if (expiresAt <= now) { expireFlow.run(); return }
            requestDeadline = expiresAt
            flowExpiry.removeCallbacks(expireFlow); flowExpiry.postDelayed(expireFlow, expiresAt - now)
            scan.visibility = View.GONE; if (::openRequest.isInitialized) openRequest.visibility = View.GONE
            when (parsed.optString("protocol")) {
                "WalletVault/ManualPair/3", "WalletVault/ManualPair/4", "WalletVault/ManualPair/5", "WalletVault/ManualPair/6" -> {
                    require(parsed.optString("protocol") != "WalletVault/ManualPair/6" || usbFlow) { "Complete setup uses encrypted USB files." }
                    val publicKey = parsed.getString("desktop_public")
                    require(publicKey.matches(Regex("[0-9a-f]{64}"))) { "Invalid PC identity." }
                    if (!requireSecureDevice(packet)) return
                    val create = !hasPhoneStore()
                    fun requestPin(existing: String?) {
                        showPin(if (usbFlow) "Step 1 of 3 · WalletVault PIN" else if (create) "First pairing" else "Pair computer", if (usbFlow) "${if (create) "Create an app PIN." else "Enter your existing WalletVault PIN."} Android screen lock is separate. You will compare a setup code with Windows next." else "PC identity — must match Windows:\n${formatIdentity(publicKey)}\n\nCompare both identities before continuing. Then enter your WalletVault app PIN.", create) { pin ->
                            backgroundWork("Checking WalletVault PIN and preparing pairing…") {
                                val store = existing ?: newPhoneStore(pin)
                                val result = JSONObject(pairManual(packet, store, pin))
                                ui { encryptStore(result.getString("store")) { result.remove("store"); showResponse(result, true) } }
                            }
                        }
                    }
                    if (create) requestPin(null) else unlockStore { requestPin(it) }
                }
                "WalletVault/RecoverFull/1" -> {
                    recoveryFlow = true
                    if (!requireSecureDevice(packet)) return
                    val audit = parsed.optJSONObject("reserve_audit")
                    if (audit != null) {
                        require(usbFlow && audit.getInt("version") == 1 && audit.getString("mode") == "Maximum")
                        if (!requirePhoneStore()) return
                    }
                    val rebinding = parsed.optBoolean("rebind_records")
                    val switchToStandard = parsed.optBoolean("switch_to_standard")
                    val purpose = when {
                        audit != null -> "Test recovery"
                        parsed.optBoolean("maximum_delay") -> "Confirm Maximum protection delay"
                        parsed.optBoolean("switch_to_standard") -> "Switch to Standard protection"
                        rebinding -> "Re-bind TPM records"
                        else -> "Restore full WalletVault"
                    }
                    val archive = if (rebinding) "" else "\n\nBackup: ${parsed.getJSONObject("header").getString("id")}"
                    fun recover(existing: String?, warning: String? = null, correction: String = "") {
                        promptSecret("24-word WalletVault recovery phrase", false, warning, correction) { phrase ->
                            backgroundWork("Checking recovery phrase checksum…") {
                                try {
                                    validateRecoveryPhrase(phrase)
                                } catch (_: PhoneException.Failed) {
                                    mailbox?.let { active -> runCatching { active.reportRecoveryPhraseRetry() } }
                                    val detail = "Recovery phrase checksum is invalid. Check the 24 words and their order."
                                    ui { recover(existing, detail, phrase) }
                                    return@backgroundWork
                                }
                                mailbox?.let { active -> runCatching { active.resumeRecoveryPhrase() } }
                                ui {
                                    showPin(purpose, "PC identity — must match Windows:\n${formatIdentity(parsed.getString("desktop_public"))}$archive\n\nEnter the ORIGINAL WalletVault PIN associated with this phrase. Your PC password stays on Windows.") { pin ->
                                        backgroundWork("Verifying recovery phrase, original PIN and PC challenge…") {
                                            val result = JSONObject(recoverFull(packet, phrase, pin, existing))
                                            if (audit != null && parsed.has("registry_challenge")) {
                                                require(result.getBoolean("reserve_recorded"))
                                                ui { encryptStore(result.getString("store")) {
                                                    result.remove("store")
                                                    showResponse(result, false)
                                                } }
                                            } else if (audit != null) {
                                                require(result.getBoolean("audit_only") && !result.has("store"))
                                                ui { showResponse(result, false) }
                                            } else ui { encryptStore(result.getString("store")) {
                                                result.remove("store")
                                                if (switchToStandard) result.put("protection_switch", true)
                                                showResponse(result, false)
                                            } }
                                        }
                                    }
                                }
                            }
                        }
                    }
                    if (audit != null) {
                        unlockStore { existing ->
                            backgroundWork("Checking the paired PC…") {
                                val review = JSONObject(describeVerifyBatch(packet, existing))
                                require(review.getJSONObject("reserve_audit").getString("id") == audit.getString("id"))
                                ui { showReserveAudit(review) { recover(existing) } }
                            }
                        }
                        return
                    }
                    val explanation = if (switchToStandard)
                        "\n\nEnter your 24 WalletVault recovery words and their original PIN here. They let WalletVault verify the protected factor for each key before moving approval to Standard."
                        else ""
                    showMessage(purpose, "PC identity — must match Windows:\n${formatIdentity(parsed.getString("desktop_public"))}$archive$explanation")
                    wizardAction("Identity matches") {
                        if (hasPhoneStore()) unlockStore { recover(it) } else recover(null)
                    }
                    recoveryCancelButton()
                }
                "WalletVault/ReplacePhone/1" -> {
                    if (!requireSecureDevice(packet)) return
                    val pc = parsed.getString("desktop_public")
                    require(pc.matches(Regex("[0-9a-f]{64}"))) { "Invalid PC identity." }
                    fun restore(existing: String?) {
                        promptSecret("Replacement phone: 24-word recovery phrase", false) { words ->
                            showPin("Original WalletVault PIN", "Enter the PIN belonging to this phrase. PC identity: ${formatIdentity(pc)}. Existing PC wallets will be retained.") { pin ->
                                backgroundWork("Verifying phone protection…") {
                                    val result=JSONObject(replacePhone(packet, words, pin, existing))
                                    val restored=result.getString("store")
                                    ui { encryptStore(restored) { result.remove("store");showResponse(result,false) } }
                                }
                            }
                        }
                    }
                    showMessage("Change phone", "PC identity — must match Windows:\n${formatIdentity(pc)}")
                    wizardAction("Identity matches") {
                        if(hasPhoneStore()) unlockStore { restore(it) } else restore(null)
                    }
                    recoveryCancelButton()
                }
                "WalletVault/Manual/3" -> {
                    require(hasPhoneStore()) { "First select Pair phone in Windows and scan its first-step QR code." }
                    if (!requireSecureDevice(packet)) return
                    unlockStore { store -> backgroundWork("Authenticating the request…") {
                        val session = ManualSession.open(packet, store); activeManual = session
                        val description = JSONObject(session.describe()); val op = description.getString("operation")
                        val title = when (op) { "confirm_pair" -> "Complete pairing"; "seal" -> "Protect PC record"; "sign_transfer" -> "Approve payment"; "rotate_pc" -> "Change PC protection"; "migrate_pc" -> "Migrate PC record"; "monero_view" -> "Update XMR view"; "monero_exchange_images" -> "Disclose XMR spend status"; "prepare_recovery" -> "Prepare full recovery"; "change_vault_password" -> "Change PC password"; "import_key" -> "Import key into WalletVault"; "export_private_key" -> "Reveal private key on PC"; else -> "Verify unlock" }
                        val t = description.optJSONObject("transfer")
                        val message = when {
                            op == "confirm_pair" -> "Compare this code with Windows:\n${description.getString("comparison_code")}\n\nIf they match, approve with your WalletVault PIN."
                            op == "monero_exchange_images" -> describeMoneroExchange(description)
                            op == "change_vault_password" -> "Approve changing the ONE common PC password for all records. Your WalletVault PIN stays the same; no financial key will be opened for this change."
                            op == "export_private_key" -> describeMetadata(description.optJSONObject("metadata")) + "\n\nAllow Windows to reveal this private key and save an unencrypted copy. Anyone holding that copy can use the key without WalletVault approval."
                            op == "import_key" -> describeMetadata(description.optJSONObject("metadata")) + "\n\nApprove this encrypted import into your WalletVault. It uses the same PC password and WalletVault PIN as all other records."
                            t != null -> describeTransfer(t)
                            else -> describeMetadata(description.optJSONObject("metadata")) + "\n\nOnly the phone factor will be used. Your PC password is not entered here."
                        }
                        ui { showApprovalPin(title, message, t) { pin -> backgroundWork("Checking PIN and preparing the factor…") {
                            val updated = session.prepare(pin)
                            ui { encryptStore(updated) { backgroundWork("Preparing response…") {
                                val reply = JSONObject(session.responseText()); session.close(); activeManual = null
                                ui { showResponse(reply, false, op == "confirm_pair") }
                            } } }
                        } } }
                    } }
                }
                "WalletVault/TPMProvision/1" -> {
                    if (!requirePhoneStore()) return
                    if (!requireSecureDevice(packet)) return
                    unlockStore { store -> backgroundWork("Authenticating secure approval setup…") {
                        describeTpmProvision(packet, store)
                        ui { showPin("Finish phone setup", "Enter your existing WalletVault PIN. Windows will complete protection in this process.") { pin -> backgroundWork("Preparing public encryption keys…") {
                            val result = JSONObject(provisionTpm(packet, store, pin))
                            ui { encryptStore(result.getString("store")) { result.remove("store"); showResponse(result, false) } }
                        } } }
                    } }
                }
                "WalletVault/VerifyBatch/1" -> {
                    require(JSONObject(packet).optString("protocol")=="WalletVault/USBRequest/1") { "Batch verification requires paired USB approval." }
                    if (!requirePhoneStore() || !requireSecureDevice(packet)) return
                    unlockStore { store ->
                        backgroundWork("Authenticating wallet addresses…") {
                            val members=org.json.JSONArray(describeVerifyBatch(packet,store))
                            ui {
                                showMessage("Verify ${members.length()} wallet addresses",
                                    "Review the full addresses below. This authorizes address verification on the paired PC only.")
                                for(i in 0 until members.length()) {
                                    val record=members.getJSONObject(i).getJSONObject("metadata").getJSONArray("records").getJSONObject(0)
                                    val asset=record.getJSONObject("asset")
                                    val description="${i+1}. ${record.getString("label")} · ${asset.getString("symbol")} · ${networkLabel(asset.getString("network"))}\n${record.getString("address")}"
                                    body.addView(label(description,14f).apply { setTextIsSelectable(false) },
                                        LinearLayout.LayoutParams(-1,-2).apply { topMargin=dp(10) })
                                }
                                wizardAction("Review complete · enter PIN") {
                                    showPin("Approve address verification","Verify these ${members.length()} wallet addresses. Your PC password stays on Windows.") { pin ->
                                        backgroundWork("Verifying PIN and preparing encrypted USB response…") {
                                            val response=JSONObject(approveVerifyBatch(packet,store,pin))
                                            ui {
                                                encryptStore(response.getString("store")) {
                                                    response.remove("store")
                                                    showResponse(response,false)
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
                "WalletVault/TPMRequest/1", "WalletVault/TPMCompact/1" -> {
                    if (!requirePhoneStore()) return
                    if (!requireSecureDevice(packet)) return
                    unlockStore { store -> backgroundWork("Authenticating the payment request…") {
                        val session = TpmSession.open(packet, store); activeTpm = session
                        val description = JSONObject(session.describe())
                        val transfer = description.optJSONObject("transfer")
                        val title = if (transfer != null) "Approve payment" else if (description.getString("operation") == "monero_exchange_images") "Disclose XMR spend status" else if (description.getString("operation") == "export_private_key") "Reveal private key on PC" else "Approve WalletVault action"
                        val message = if (transfer != null) describeTransfer(transfer) + (if (description.optBoolean("allow_recent_blockhash_refresh")) "\n\nYou also approve refreshing only the recent Solana blockhash immediately before signing. The recipient, amount, instructions and approved fee must stay unchanged." else "") else when (description.getString("operation")) {
                            "change_vault_password" -> "Approve changing the ONE common PC password for all records. Your WalletVault PIN stays the same."
                            "export_private_key" -> describeMetadata(description.optJSONObject("metadata")) + "\n\nAllow Windows to reveal this private key and save an unencrypted copy. Anyone holding that copy can use the key without WalletVault approval."
                            "import_key" -> describeMetadata(description.optJSONObject("metadata")) + "\n\nApprove importing this encrypted record. It uses your common PC password and phone protection."
                            "monero_exchange_images" -> describeMoneroExchange(description)
                            "monero_view" -> describeMetadata(description.optJSONObject("metadata")) + "\n\nApprove updating the local Monero view and key images."
                            else -> describeMetadata(description.optJSONObject("metadata")) + "\n\nApprove verifying this record. Your PC password stays on Windows."
                        }
                        ui { showApprovalPin(title, message, transfer, description.optBoolean("allow_recent_blockhash_refresh")) { pin -> backgroundWork(if (usbFlow) "Verifying PIN and preparing encrypted USB response…" else "Verifying PIN and preparing 12-character response…") {
                            val updated = session.prepare(pin)
                            ui {
                                if (usbFlow) {
                                    encryptStore(updated) { backgroundWork("Preparing one-time response…") {
                                        val reply = JSONObject(session.responseText()); session.close(); activeTpm = null
                                        ui { showResponse(reply, false) }
                                    } }
                                } else saveOpticalApproval(updated, session, expiresAt)
                            }
                        } } }
                    } }
                }
                "WalletVault/AppReset/1" -> {
                    if (!requirePhoneStore() || !requireSecureDevice(packet)) return
                    val operation=parsed.getString("mode")
                    val serverOnly=parsed.optBoolean("server_only")
                    val title=if(serverOnly) "Approve server profile deletion" else if(operation=="enroll") "Enable lost-phone reset" else if(operation=="prepare") "Approve Reset" else "Erase WalletVault phone data"
                    val message=if(serverOnly) "Authorize Windows to delete the working profile from your SFTP server and reset that PC. WalletVault data on this phone and independent backup archives are retained." else if(operation=="enroll") "Allow Windows to verify the current 24-word phrase for data deletion only. No data is removed now. This does not unlock financial keys. Re-enroll after a PIN/phrase change." else if(operation=="prepare") "Approve removing the active PC profile and this phone's WalletVault data. Existing backups/exports are not revoked. Windows will send a final commit before deletion. Monero downloaded blocks: "+(if(parsed.optBoolean("delete_monero")) "delete app-managed blocks" else "keep public blocks") else "This is the final paired-PC reset commit. Your WalletVault PIN, factors, trust and app data will be erased before the completion receipt is returned. Existing backups remain usable."
                    unlockStore { store -> showPin(title,message) { pin -> backgroundWork("Verifying reset authorization…") {
                        val reply=JSONObject(appReset(packet,store,pin))
                        ui {
                            if(reply.optBoolean("erase_phone")) {
                                erasePhoneForReset()
                                if(!reply.has("response_file"))releaseResetFolder()
                                reply.remove("store")
                                showResponse(reply,false)
                            } else encryptStore(reply.getString("store")) {reply.remove("store");showResponse(reply,false)}
                        }
                    } } }
                }
                "WalletVault/PairingType/1" -> {
                    if (!requirePhoneStore() || !requireSecureDevice(packet)) return
                    unlockStore { store -> backgroundWork("Checking the paired PC…") {
                        val usb = pairingTypeIsUsb(packet, store)
                        val message = if (usb) "Use USB for this PC. After you confirm your WalletVault PIN, the phone returns an encrypted reply."
                            else "Use QR codes for this PC. Confirm your WalletVault PIN to get three groups of four characters to enter in Windows."
                        ui { showApprovalPin("Change phone pairing type", message, null) { pin ->
                            backgroundWork("Confirming the pairing type…") {
                                val reply = JSONObject(approvePairingType(packet, store, pin))
                                ui { encryptStore(reply.getString("store")) {
                                    reply.remove("store")
                                    showResponse(reply, false)
                                } }
                            }
                        } }
                    } }
                }
                "WalletVault/PhonePinChange/1" -> {
                    if (!requirePhoneStore()) return
                    if (!requireSecureDevice(packet)) return
                    unlockStore { store -> showPin("Change WalletVault PIN", "Enter your current WalletVault PIN. The paired PC will receive only an authenticated completion receipt, never your PIN or recovery phrase.") { old ->
                        backgroundWork("Authenticating the PIN change request…") {
                            val session = PhonePinChangeSession.open(packet, store, old)
                            ui {
                                activePinChange = session
                                showPin("New WalletVault PIN", "Create and repeat a new PIN. Record the new matching recovery phrase after the change. Old matching pairs remain valid.", true, changingPin = true) { changed ->
                                    backgroundWork("Changing WalletVault PIN…") {
                                        val updated = changePhonePin(session.pendingStore(), old, changed)
                                        val phrase = recoveryPhrase(updated, changed)
                                        ui {
                                            try {
                                                deviceStorage.rotateAfterPinChange(updated) {
                                                    finishPinChange(phrase)
                                                    wizardAction("I saved the new phrase · confirm on PC") {
                                                        backgroundWork("Preparing the PIN change receipt…") {
                                                            try {
                                                                val reply = JSONObject(session.complete(updated)).apply { put("phone_pin_change_receipt", true) }
                                                                session.close()
                                                                ui { activePinChange = null; val remaining=reply.optLong("remaining_ms",60_000L); require(remaining in 1..600_000L) { "The completion receipt expired." }; flowExpiry.removeCallbacks(expireFlow); flowExpiry.postDelayed(expireFlow,remaining); showResponse(reply, false) }
                                                            } catch (_: Exception) {
                                                                session.close()
                                                                ui { activePinChange = null; showMessage("PIN changed on this phone", "The new protected store was saved, but a valid PC completion receipt could not be created. Use the NEW PIN. Windows may show an unconfirmed result. Request the recovery phrase again if needed.") }
                                                            }
                                                        }
                                                    }
                                                }
                                            } catch (e: Exception) { session.close(); activePinChange = null; fail(e.message ?: "PIN change was not committed. No completion receipt was created.") }
                                        }
                                    }
                                }
                            }
                        }
                    } }
                }
                "WalletVault/PhoneAction/1" -> {
                    // Public local utility request, never a financial approval or factor response.
                    require(parsed.length() == 2) { "Invalid phone maintenance request." }
                    if (parsed.getString("action") != "licenses" && !requireSecureDevice(packet)) return
                    when (parsed.getString("action")) {
                        "licenses" -> showLicenses()
                        "backup" -> backupFactors()
                        "restore" -> ensureStore { openBackup.launch(arrayOf("*/*")) }
                        "change_pin" -> changePin()
                        "recovery_phrase" -> unlockStore { store -> showPin("WalletVault recovery phrase", "Enter your WalletVault PIN. Record the phrase privately, separately from your backup and PC password.") { pin -> backgroundWork("Preparing recovery phrase…") {
                            val phrase = recoveryPhrase(store, pin)
                            val waiting = mailbox
                            ui {
                                deviceStorage.close(); showRecoveryPhrase(phrase)
                                if (waiting != null) worker.execute { runCatching { waiting.reportPhraseDisplayed() } }
                            }
                        } } }
                        else -> throw IllegalArgumentException("Unknown phone action.")
                    }
                }
                else -> throw IllegalArgumentException("Unsupported QR protocol. Use a compatible Windows version.")
            }
        } catch (e: Exception) { fail(e.message ?: "Invalid QR code.") }
    }
    private fun describeMoneroExchange(description: JSONObject): String {
        val exchange = description.getJSONObject("exchange")
        val session = exchange.getString("exchange_session")
        val hash = exchange.getString("encrypted_request_hash")
        val count = exchange.getInt("output_count")
        require(session.matches(Regex("[0-9a-fA-F-]{36}")) && hash.matches(Regex("[0-9a-f]{64}")) && count in 1..64) { "Invalid Monero disclosure summary." }
        return describeMetadata(description.optJSONObject("metadata")) +
            "\n\nDisclose spend-status key images for $count outputs to the online PC. This does not approve a payment. View and spend keys remain on the disconnected PC.\n\nExchange session:\n$session\n\nEncrypted request SHA-256:\n$hash\n\nCompare the session and digest with the disconnected PC before approving."
    }
    private fun bitcoinChange(t: JSONObject): Pair<String, String?>? {
        if (t.optString("network") != "bitcoin" || t.isNull("change")) return null
        val amount = t.getString("change")
        require(amount.matches(Regex("[0-9]{1,12}([.][0-9]{1,8})?")))
        if (amount.toBigDecimal().signum() == 0) return "None" to null
        val address = t.getString("change_address")
        require(!t.isNull("change_address") && address.isNotBlank())
        return "$amount BTC" to address
    }
    private fun changeDetails(t: JSONObject): String =
        bitcoinChange(t)?.let { (amount, address) ->
            "Change: $amount\n" + (address?.let { "Change address: $it\n" } ?: "")
        } ?: ""

    private fun describeTransfer(t: JSONObject): String = "Network: ${t.getString("network")}\n\nRecipient:\n${t.getString("recipient")}\n\nAmount: ${t.getString("amount")} ${t.getString("symbol")}\nEstimated fee / limit: ${t.getString("fee")} ${t.getString("fee_symbol")}\n" + changeDetails(t) + (if (!t.isNull("contract")) "Contract: ${t.optString("contract")}\n" else "") + (if (t.has("rent") && t.optString("rent") != "0") "Recipient account deposit: ${t.optString("rent")} SOL\n" else "") + (if (t.optBoolean("tron_fees_estimated")) "TRON bandwidth and activation estimates may change. Energy limit: ${t.optString("energy_limit")} TRX.\n" else "") + (if (t.optBoolean("rollup_l1_fee_additional")) "Additional L1 / operator fees are not included.\n" else "") + (if (t.optBoolean("valid_until_nonce_changes")) "\nDurable nonce account:\n${t.getString("durable_nonce_account")}\nNonce value:\n${t.getString("durable_nonce_value")}\nNonce authority:\n${t.getString("nonce_authority")}\nValid until this nonce is consumed. The nonce advances and the network fee is charged even if payment execution fails.\n" else "") + "\nThe phone is offline. The PC will sign the financial transaction."
    private fun describeMetadata(metadata: JSONObject?): String {
        if (metadata == null) return "Review the record selected on the PC."
        val rows = metadata.optJSONArray("records")
        val record = rows?.optJSONObject(0)
        val asset = record?.optJSONObject("asset")
        val network = asset?.optString("network")?.takeIf { it.isNotBlank() }?.let(::networkLabel)
        return listOfNotNull(
            metadata.optString("name").takeIf { it.isNotBlank() }?.let { "Wallet: $it" },
            record?.optString("label")?.takeIf { it.isNotBlank() }?.let { "Record: $it" },
            network?.let { "Network: $it" },
            asset?.optString("symbol")?.takeIf { it.isNotBlank() }?.let { "Asset: $it" },
            record?.optString("address")?.takeIf { it.isNotBlank() }?.let { "Address: $it" }
        ).joinToString("\n")
    }
    private fun bootCount() = Settings.Global.getInt(contentResolver, Settings.Global.BOOT_COUNT, -1)

    private fun saveOpticalApproval(store: String, session: TpmSession, deadline: Long) {
        try {
            var code = ""
            deviceStorage.writeWithApproval(store, approvalFile, {
                val boot = bootCount()
                val now = SystemClock.elapsedRealtime()
                require(now < deadline) { "The approval session expired." }
                val reply = JSONObject(session.responseText())
                code = reply.getString("code")
                require(SHORT_APPROVAL.matches(code))
                JSONObject().put("code", code).put("boot", boot).put("deadline", deadline).toString()
            }) {
                session.close(); activeTpm = null
                showOpticalApproval(code, deadline)
            }
        } catch (e: Exception) {
            fail(e.message ?: "Could not protect the approval response.")
        }
    }

    private fun showRetainedApproval() {
        showMessage("Resume phone approval", "Unlock with Android security to show the same approved response. Check that the Windows session is still open.")
        scan.visibility = View.GONE; openRequest.visibility = View.GONE
        val resume = outlinedButton("Show approval code").apply {
            setOnClickListener {
                if (authInProgress || resumeApprovalAuthentication) return@setOnClickListener
                try {
                    resumeApprovalAuthentication = true
                    approvalStorage.open { saved ->
                        resumeApprovalAuthentication = false
                        approvalStorage.close()
                        val record = JSONObject(saved)
                        val expiresAt = record.getLong("deadline")
                        val now = SystemClock.elapsedRealtime()
                        val boot = bootCount()
                        if (boot < 0 || record.getInt("boot") != boot || expiresAt - now !in 1L..600_000L) {
                            expireFlow.run()
                        } else {
                            showOpticalApproval(record.getString("code"), expiresAt)
                        }
                    }
                } catch (_: Exception) {
                    fail("The saved approval could not be opened. Start a new request in Windows.")
                }
            }
        }
        body.addView(resume, formItemParams())
        wizardAction("Dismiss") { clearFlow(); showIdle() }
    }

    private fun showOpticalApproval(code: String, deadline: Long) {
        require(SHORT_APPROVAL.matches(code)) { "Invalid short response." }
        deviceStorage.close()
        approvalDeadline = deadline
        showingResponse = true
        showMessage("12-character response", "Enter all three groups in Windows. There is no prefix to skip. Dismiss the response once Windows accepts it.")
        scan.visibility = View.GONE; openRequest.visibility = View.GONE
        body.addView(label(ResponsePresentation.shortDisplay(code), 25f).apply {
            typeface = Typeface.MONOSPACE; isSaveEnabled = false; setTextIsSelectable(false); setPadding(0, dp(24), 0, 0)
        })
        val remaining = label("", 14f, muted)
        body.addView(remaining)
        wizardAction("Dismiss") { clearFlow(); showIdle() }
        val update = object : Runnable {
            override fun run() {
                val left = approvalDeadline - SystemClock.elapsedRealtime()
                if (left <= 0) { expireFlow.run(); return }
                val seconds = (left + 999) / 1000
                remaining.text = getString(R.string.phone_time_remaining).format(java.util.Locale.ROOT, seconds / 60, seconds % 60)
                approvalCountdown.postDelayed(this, minOf(1000, left))
            }
        }
        flowExpiry.removeCallbacks(expireFlow)
        approvalCountdown.removeCallbacksAndMessages(null)
        update.run()
    }

    private fun showResponse(reply: JSONObject, enrollment: Boolean) = showResponse(reply, enrollment, false)
    private fun showResponse(reply: JSONObject, enrollment: Boolean, confirmation: Boolean) {
        deviceStorage.close()
        showingResponse = true
        scan.visibility = View.GONE; if (::openRequest.isInitialized) openRequest.visibility = View.GONE
        if (reply.has("response_file") && mailbox != null) {
            showUsbResponseWizard(reply, enrollment)
            return
        }
        if (reply.has("response_file")) {
            pendingResponse = reply.getString("response_file")
            val comparison = reply.getString("comparison_code")
            showMessage("Encrypted response ready", "Save this session response to a LOCAL folder on this phone. Copy the .wvresponse file to Windows by USB, import it and compare the file code below. It is not a private wallet key or a recovery phrase. No characters need to be typed. The session lasts up to 10 minutes.")
            body.addView(label(comparison.split(" ").chunked(4).joinToString("\n") { it.joinToString(" ") }, 18f).apply { typeface = Typeface.MONOSPACE; setPadding(0, dp(20), 0, dp(16)) })
            val phrase = reply.optString("recovery_phrase")
            var recorded: CheckBox? = null
            if (phrase.isNotEmpty() && phrase != "null") {
                showRecoveryPhrase(phrase, false)
                recorded = CheckBox(this).apply { setText(R.string.recovery_phrase_recorded); setTextColor(ink); isSaveEnabled = false }
                body.addView(recorded)
            }
            val save = primaryButton("Save encrypted response file").apply { isEnabled = recorded == null; alpha = if (isEnabled) 1f else .45f; setOnClickListener { if (pendingResponse != null) { pickerOpen = true; saveResponse.launch("WalletVault-${java.util.UUID.randomUUID()}.wvresponse") } } }
            recorded?.setOnCheckedChangeListener { _, checked -> save.isEnabled = checked; save.alpha = if (checked) 1f else .45f }
            body.addView(save, formItemParams())
            reply.remove("recovery_phrase"); reply.remove("response_file")
            return
        }
        if (reply.optBoolean("short_code")) {
            val code = reply.getString("code")
            require(code.matches(Regex("[A-Z2-7]{12}"))) { "Invalid short response." }
            showMessage("12-character response", "Enter ALL THREE groups in Windows. There is no prefix to skip. This is not your PIN or a recovery phrase.")
            body.addView(label(ResponsePresentation.shortDisplay(code), 25f).apply { typeface = Typeface.MONOSPACE; setTextIsSelectable(false); setPadding(0, dp(24), 0, 0) })
            reply.remove("code")
            return
        }
        val code = reply.optString("code"); val words = reply.optString("words")
        val pinReceipt = reply.optBoolean("phone_pin_change_receipt")
        val title = when {
            pinReceipt -> "PIN change completion receipt"
            confirmation -> "Comparison code"
            enrollment -> "Private pairing response"
            else -> "Response for computer"
        }
        showMessage(title, when {
            pinReceipt -> "The new PIN store was saved. Enter the FULL completion code in the paired PC. This confirms only the PIN change and cannot authorize a payment or reveal a private key."
            confirmation -> "Compare this code with Windows pairing step 2. Do not type this comparison code. Only press the Windows confirmation button if both codes match."
            enrollment -> "Enter the response privately in Windows. Do not photograph or share it. Then press Back and scan the new Windows confirmation QR."
            reply.optBoolean("erase_phone") -> "Phone reset complete. Enter the receipt in Windows to finish PC cleanup."
            reply.optBoolean("reset_continue") -> "Enter this response in Windows, then press Back and scan the final reset QR."
            recoveryFlow -> "Enter the response in Windows. Verify recovery there before erasing the old phone."
            else -> "Enter the response in Windows. The PC handles transaction submission and status."
        })
        if (!confirmation) body.addView(label("Skip the grey WV3C label — Windows adds it automatically. Enter only the groups after it. Use A–Z and 2–7; never digits 0, 1, 8 or 9. O and I are letters. Do not guess or replace characters.", 13f, muted), LinearLayout.LayoutParams(-1, -2).apply { topMargin = dp(16) })
        body.addView(label(ResponsePresentation.display(if (code.isNotEmpty()) code else words, muted, confirmation), 19f).apply { typeface = Typeface.MONOSPACE; setTextIsSelectable(false); setPadding(0, dp(24), 0, 0); setSingleLine(false); setHorizontallyScrolling(false) }, LinearLayout.LayoutParams(-1, -2))
        val recovery = reply.optString("recovery_phrase")
        if (recovery.isNotEmpty() && recovery != "null") showRecoveryPhrase(recovery, false)
        reply.remove("recovery_phrase"); reply.remove("words"); reply.remove("code")
    }
    private fun showReserveAudit(request: JSONObject, start: () -> Unit) {
        val batch = request.getJSONObject("reserve_audit")
        val members = batch.getJSONArray("members")
        val purpose = when (batch.getString("purpose")) {
            "Audit" -> "Existing address"
            "Receive" -> "Receive"
            "Change" -> "Change"
            "Transfer" -> "Transfer destination"
            else -> error("Unsupported purpose")
        }
        val summary = "${batch.getString("network").uppercase()} · $purpose · ${members.length()}"
        val pc = formatIdentity(request.getString("desktop_public"))
        val archive = request.getJSONObject("header").getString("id").replace("-", "-\u200B")
        val registry = request.optJSONObject("registry_challenge")
        val detail = if (registry == null) "" else "\n\nKeep this batch on this phone only after checking its purpose and all addresses.\nBatch fingerprint\n${formatIdentity(registry.getString("batch"))}"
        require(members.length() in 1..512)
        val unique = HashSet<String>()
        for (i in 0 until members.length()) {
            val address = members.getJSONObject(i).get("address") as? String ?: error("Missing address")
            require(address.length in 1..256 && address.all { it.code in 33..126 } && unique.add(address))
        }
        val message = "$summary\n\nPC identity — must match Windows\n$pc\n\nBackup\n$archive\n\nOnly approve on a trusted PC. This releases recovery keys for the listed addresses. Pairing stays unchanged.$detail"
        // This review belongs to this verified request only. Back, Cancel and
        // a new packet must never confer the previous packet's confirmation.
        fun overview(reviewed: Boolean) {
            fun addresses(first: Int) {
                val end = minOf(first + 8, members.length())
                showMessage("Address details", "$summary\nAddresses ${first + 1}–$end of ${members.length()}")
                for (i in first until end) {
                    body.addView(label("${i+1}. ${members.getJSONObject(i).getString("address")}", 14f), formItemParams())
                }
                val last = end == members.length()
                body.addView(outlinedButton(if (last) "Addresses match" else "Next addresses").apply {
                    filterTouchesWhenObscured = true
                    setOnClickListener {
                        if (last) overview(true) else addresses(end)
                    }
                }, formItemParams())
                showBack { if (first == 0) overview(false) else addresses(first - 8) }
            }
            showMessage(if (registry == null) "Test recovery" else "Confirm address batch", message)
            if (reviewed) {
                body.addView(outlinedButton("Review addresses").apply {
                    setOnClickListener { addresses(0) }
                }, formItemParams())
                wizardAction("Identity matches", start)
            } else {
                wizardAction("Review addresses") { addresses(0) }
            }
            recoveryCancelButton()
        }
        overview(false)
    }

    private fun recoveryCancelButton() {
        body.addView(outlinedButton("Cancel").apply {
            filterTouchesWhenObscured = true
            setOnClickListener { clearFlow(); showIdle() }
        }, formItemParams())
    }

    private fun wizardAction(text: String, action: () -> Unit) {
        openRequest.visibility = View.GONE
        scan.text = text; scan.contentDescription = text; scan.visibility = View.VISIBLE
        primaryAction = action
    }
    private fun showUsbResponseWizard(reply: JSONObject, enrollment: Boolean) {
        val automatic = requireNotNull(mailbox)
        pendingResponse = reply.getString("response_file")
        val comparison = reply.getString("comparison_code")
        val phrase = reply.optString("recovery_phrase")
        val compare = enrollment || recoveryFlow
        val unified = reply.optBoolean("unified_setup")
        val finalRecovery = recoveryFlow
        val protectionSwitch = reply.optBoolean("protection_switch")
        reply.remove("recovery_phrase"); reply.remove("response_file")
        fun sent() {
            usbApprovalActive=false
            usbInterruptionMarker(false)
            flowExpiry.removeCallbacks(usbPoll)
            if(reply.optBoolean("reset_continue")){startUsbProcess();return}
            if(reply.optBoolean("erase_phone")){resetTreeUri?.let { saved -> worker.execute {
                runCatching { SafExchangeFolder(contentResolver, saved.toUri()).pruneExpiredTransports("") }
                runOnUiThread { releaseResetFolder() }
            } };showMessage("Phone reset complete","WalletVault PIN, factors and trust were removed. Windows must confirm its own cleanup. Existing backups and exports were not revoked.");wizardAction("Start fresh") {clearFlow();showIdle()};return}
            if (compare) {
                showMessage(when {
                    protectionSwitch -> "Protection switch approval sent"
                    reply.optBoolean("audit_only") -> "Recovery test response sent"
                    finalRecovery -> "Recovery response sent"
                    else -> "Step 3 of 3 · Compare code"
                }, when {
                    protectionSwitch -> "Compare every group and confirm the match in Windows. Check the result in Windows to see which protection mode is active."
                    reply.optBoolean("audit_only") -> "Compare every group and confirm the test result in Windows. Pairing is unchanged."
                    finalRecovery -> "Compare every group and confirm the match in Windows. Wait for Windows to confirm recovery before erasing the old phone."
                    unified -> "Compare every group with Windows. Confirm the match on the PC to finish setup."
                    else -> "Compare every group with Windows. Confirm the match on the PC, then continue here. Keep USB connected."
                })
                body.addView(label(comparison.split(" ").chunked(4).joinToString("\n") { it.joinToString(" ") }, 20f).apply { typeface = Typeface.MONOSPACE; setPadding(0, dp(24), 0, 0) })
                wizardAction(if (protectionSwitch) "Return to home" else if (unified || finalRecovery) "Done" else "Continue setup") {
                    if (unified || finalRecovery) { clearFlow(); showIdle() }
                    else startUsbProcess()
                }
            } else {
                showMessage("Response sent", "Return to Windows to finish the operation. Your phone's private factor stays here.")
                wizardAction("Done") { clearFlow(); showIdle() }
            }
        }
        fun send() {
            scan.visibility = View.GONE
            backgroundWork("Sending encrypted response…") {
                try {
                    automatic.respond(pendingResponse ?: error("No pending response"))
                    ui { sent() }
                } catch (_: Exception) {
                    ui { showMessage("USB transfer paused", "Keep the cable connected and unlock File transfer on the phone."); wizardAction("Retry transfer") { send() } }
                }
            }
        }
        if (phrase.isNotEmpty() && phrase != "null") {
            showMessage("Step 2 of 3 · Save recovery phrase", "Write these 24 words down in order. Keep them private.")
            showRecoveryPhrase(phrase, false, true)
            wizardAction("I saved these words") { send() }
        } else send()
    }
    private fun showRecoveryPhrase(phrase: String, replace: Boolean = true, compact: Boolean = false, allowExport: Boolean = true, explain: Boolean = true) {
        if (replace) showMessage("Record your recovery phrase", "This is a WalletVault recovery phrase, not a cryptocurrency seed. Keep it offline and separately from your full backup.")
        if (!compact) body.addView(label("Recovery phrase — keep this matching phrase / PIN pair private", 18f), LinearLayout.LayoutParams(-1, -2).apply { topMargin = dp(28) })
        val table = LinearLayout(this).apply { orientation=LinearLayout.VERTICAL; isSaveEnabled=false }
        protectedPhraseWords=table
        phrase.split(" ").chunked(2).forEachIndexed { rowIndex, words ->
            val row=LinearLayout(this).apply { orientation=LinearLayout.HORIZONTAL }
            words.forEachIndexed { column,word ->
                val index=rowIndex*2+column+1
                val cell=label("$index. $word",if(compact)13f else 15f).apply {
                    typeface=Typeface.MONOSPACE
                    setTextIsSelectable(false)
                    setSingleLine(true)
                    includeFontPadding=!compact
                    gravity=android.view.Gravity.CENTER_VERTICAL
                }
                val height=if(compact)maxOf(dp(18),kotlin.math.ceil(cell.textSize*1.4f).toInt()) else -2
                row.addView(cell,LinearLayout.LayoutParams(0,height,1f).apply {
                    marginEnd=dp(8)
                    topMargin=dp(if(compact)1 else 3)
                    bottomMargin=topMargin
                })
            }
            table.addView(row,LinearLayout.LayoutParams(-1,-2))
        }
        body.addView(table, LinearLayout.LayoutParams(-1, -2).apply { topMargin = dp(if(compact) 8 else 16) })
        if(explain)body.addView(label(if (compact) "Recovery needs these words, the ORIGINAL WalletVault PIN and the PC password." else "Full recovery requires ALL THREE: these 24 words, the ORIGINAL WalletVault PIN for this phrase, and the PC password. Losing one prevents recovery. Changing the WalletVault PIN changes the displayed phrase; record it again. An old phrase/PIN pair still reconstructs the same recovery root, including for later backups. Protect every recorded pair. You can request the phrase again from Windows while this phone still works.", 13f, muted), LinearLayout.LayoutParams(-1, -2).apply { topMargin = dp(if(compact) 8 else 16) })
        if (allowExport) body.addView(outlinedButton("Save recovery phrase to a file").apply {
            setOnClickListener {
                if(jobs!=0||pickerOpen)return@setOnClickListener
                promptPhrasePassword(true) { password ->
                    backgroundWork("Encrypting recovery phrase…") {
                        val file=runCatching { sealRecoveryPhraseFile(phrase,password) }.getOrNull()
                        ui {
                            if(file==null)showNotice("Unable to encrypt the recovery phrase. Try again.")
                            else {
                                pendingPhraseFile=file
                                table.visibility=View.INVISIBLE
                                pickerOpen=true
                                try { savePhraseFile.launch("WalletVault-Recovery.wvphrase") }
                                catch (_: android.content.ActivityNotFoundException) {
                                    pickerOpen=false
                                    pendingPhraseFile=null
                                    file.fill(0)
                                    table.visibility=View.VISIBLE
                                    showNotice("Android Files is unavailable on this device.")
                                }
                            }
                        }
                    }
                }
            }
        }, formItemParams())
        if (replace) {
            showingResponse=true
            flowExpiry.removeCallbacks(expireFlow)
            flowExpiry.postDelayed(expireFlow,60_000)
            wizardAction("Hide recovery phrase") { clearFlow(); showIdle() }
        }
    }
    private fun dialogPanel(title: String, message: String) = LinearLayout(this).apply {
        orientation = LinearLayout.VERTICAL
        padPanel()
        addView(label(title, 20f, ink, true))
        addView(label(message, 15f, muted), formItemParams())
    }
    private fun showPanel(fields: LinearLayout): android.app.AlertDialog {
        val scroll = ScrollView(this).apply { addView(fields) }
        return android.app.AlertDialog.Builder(this).setView(scroll).create().apply {
            window?.setBackgroundDrawable(panel())
            window?.addFlags(WindowManager.LayoutParams.FLAG_SECURE)
            if (android.os.Build.VERSION.SDK_INT >= 31) window?.setHideOverlayWindows(true)
            show()
        }
    }
    private fun promptPhrasePassword(saving: Boolean, usePassword: (String) -> Unit) {
        val fields = dialogPanel(
            if (saving) "Protect recovery phrase file" else "Open recovery phrase file",
            if (saving) "Choose a separate password of at least 16 characters. Keep the file and password apart from your backup and WalletVault PIN. Anyone with this file and password can read your recovery words."
            else "Enter the export password. You still need your WalletVault PIN for recovery."
        )
        fun field(caption: String) = pinField(caption).apply {
            inputType=InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_PASSWORD
            textSize = 17f
            transformationMethod=AlwaysMaskedPassword(); isSaveEnabled=false
            filterTouchesWhenObscured=true; filters=arrayOf(InputFilter.LengthFilter(256))
            fields.addView(this, formItemParams())
        }
        val password=field("Password")
        val confirmation=if(saving)field("Repeat") else null
        val confirm = outlinedButton(if (saving) "Choose file location" else "Open")
        val cancel = outlinedButton("Cancel")
        fields.addView(confirm, formItemParams())
        fields.addView(cancel, formItemParams())
        val dialog = showPanel(fields)
        phrasePasswordDialog=dialog
        dialog.setOnDismissListener {
            password.text.clear(); confirmation?.text?.clear()
            if(phrasePasswordDialog===dialog)phrasePasswordDialog=null
        }
        cancel.setOnClickListener { dialog.dismiss() }
        confirm.setOnClickListener {
            val value=password.text.toString()
            if (value.codePointCount(0,value.length)<16 || (saving && value!=confirmation?.text?.toString())) {
                password.error=if(saving)"Use at least 16 matching characters." else "Enter the export password."
                return@setOnClickListener
            }
            dialog.dismiss()
            usePassword(value)
        }
    }
    private fun key(): SecretKey {
        require(deviceSecure()) { "First enable secure Android screen lock. Your WalletVault PIN cannot replace it." }
        val store = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        if (!store.containsAlias(alias)) {
            val generator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore")
            val specification = KeyGenParameterSpec.Builder(alias, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM).setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE).setKeySize(256)
                .setUserAuthenticationRequired(true).setUserAuthenticationParameters(0, KeyProperties.AUTH_BIOMETRIC_STRONG or KeyProperties.AUTH_DEVICE_CREDENTIAL)
            if (packageManager.hasSystemFeature(PackageManager.FEATURE_STRONGBOX_KEYSTORE)) specification.setIsStrongBoxBacked(true)
            generator.init(specification.build()); generator.generateKey()
        }
        val key = store.getKey(alias, null) as SecretKey
        val info = SecretKeyFactory.getInstance(key.algorithm, "AndroidKeyStore").getKeySpec(key, KeyInfo::class.java) as KeyInfo
        val hardware = if (android.os.Build.VERSION.SDK_INT >= 31) info.securityLevel == KeyProperties.SECURITY_LEVEL_TRUSTED_ENVIRONMENT || info.securityLevel == KeyProperties.SECURITY_LEVEL_STRONGBOX else { @Suppress("DEPRECATION") info.isInsideSecureHardware }
        require(hardware && info.isUserAuthenticationRequired && info.userAuthenticationValidityDurationSeconds <= 0 && info.isUserAuthenticationRequirementEnforcedBySecureHardware) { "Hardware Keystore with system authentication is required. Enable secure Android screen lock. Software protection will not be substituted." }
        return key
    }
    private fun authenticate(cipher: Cipher, reason: String, done: (Cipher) -> Unit) {
        val token = generation
        authentication.authenticate(cipher, reason) { approved -> if (token == generation) done(approved) }
    }
    private fun launchSystemAuthentication(cipher: Cipher, reason: String, success: (Cipher) -> Unit, error: (String) -> Unit): () -> Unit {
        val authenticators = BiometricManager.Authenticators.BIOMETRIC_STRONG or BiometricManager.Authenticators.DEVICE_CREDENTIAL
        val manager = getSystemService(BiometricManager::class.java)
        require(manager.canAuthenticate(authenticators) == BiometricManager.BIOMETRIC_SUCCESS) { "Enable secure Android screen lock or strong biometrics." }
        val signal = android.os.CancellationSignal()
        val prompt = BiometricPrompt.Builder(this).setTitle("Android screen lock")
            .setSubtitle("Android screen PIN or biometrics — not WalletVault PIN")
            .setDescription(reason).setAllowedAuthenticators(authenticators).build()
        prompt.authenticate(BiometricPrompt.CryptoObject(cipher), signal, ContextCompat.getMainExecutor(this), object : BiometricPrompt.AuthenticationCallback() {
            override fun onAuthenticationSucceeded(result: BiometricPrompt.AuthenticationResult) {
                val approved = result.cryptoObject?.cipher
                if (approved != null) success(approved) else error("Android did not return the approved cipher. Security checks were not bypassed.")
            }
            override fun onAuthenticationError(code: Int, message: CharSequence) { error("Android authentication did not complete: $message") }
        })
        return { signal.cancel() }
    }
    private fun unlockStore(done: (String) -> Unit) {
        // Replace the paused camera surface before handing focus to Android.
        showMessage("Phone storage protection", "Waiting for Android authentication. Use your screen lock or biometrics in the Android prompt. Then enter your separate WalletVault PIN in the app.")
        scan.visibility = View.GONE; if (::openRequest.isInitialized) openRequest.visibility = View.GONE
        try { deviceStorage.open(done) }
        catch (e: Exception) { fail("Phone storage is unavailable. ${e.message ?: "A lost OS key requires a previously prepared factor recovery kit."}") }
    }
    private fun encryptStore(store: String, done: () -> Unit) {
        try { deviceStorage.write(store, done) }
        catch (e: Exception) { fail(e.message ?: "Could not protect the phone state.") }
    }
    private fun backupFactors() {
        require(hasPhoneStore()) { "Pair this phone first." }
        unlockStore { store -> showPin("Phone-factor backup", "This public QR only opens a local action. Enter your WalletVault PIN. The backup stays in the file you choose on this phone; it is not sent to the PC.") { pin -> backgroundWork("Preparing factor backup…") {
            val result = JSONObject(exportFactorBackup(store, pin)); val backup = result.getString("backup"); val recovery = result.getString("recovery_key")
            ui { showFactorBackup(backup, recovery) }
        } } }
    }
    private fun showFactorBackup(backup: String, recovery: String) {
        deviceStorage.close()
        showMessage("Record recovery key R", "$recovery\n\nKeep R separate from the backup. You still need the original PIN and PC password. Check the box to choose a backup file.")
        val acknowledge = CheckBox(this).apply {
            setText(R.string.recovery_key_recorded)
            setTextColor(ink)
            filterTouchesWhenObscured = true
        }
        backupAcknowledgment = acknowledge
        body.addView(acknowledge)
        acknowledge.setOnCheckedChangeListener { _, checked ->
            if (checked) {
                acknowledge.isEnabled = false
                pendingBackup = backup
                saveGeneration = generation
                saveBackup.launch("WalletVault-FactorBackup.wvfactor")
            }
        }
    }
    private fun ensureStore(done: () -> Unit) {
        if (hasPhoneStore()) { done(); return }
        showPin("Prepare recovery", "Set a WalletVault PIN for this installation. The original backup PIN will be requested separately.", true) { pin ->
            backgroundWork("Preparing local storage…") { val store = newPhoneStore(pin); ui { encryptStore(store, done) } }
        }
    }
    private fun changePin() {
        require(hasPhoneStore()) { "Pair this phone first." }
        unlockStore { store -> showPin("Change WalletVault PIN", "Enter your current WalletVault PIN.") { old ->
            showPin("New WalletVault PIN", "Create and repeat a new PIN. Recovery requires a matching phrase and PIN pair. Old recorded pairs remain valid.", true, changingPin = true) { changed -> backgroundWork("Changing WalletVault PIN…") {
                val updated = changePhonePin(store, old, changed)
                val phrase = recoveryPhrase(updated, changed)
                ui { try { deviceStorage.rotateAfterPinChange(updated) { finishPinChange(phrase) } } catch (e: Exception) { fail(e.message ?: "PIN was not changed. The original storage file was retained.") } }
            } }
        } }
    }
    private fun finishPinChange(phrase: String) {
        newBody()
        readOnlyRecovery=true
        root.isFocusableInTouchMode=true
        root.requestFocus()
        WindowCompat.getInsetsController(window,root).hide(WindowInsetsCompat.Type.ime())
        ViewCompat.dispatchApplyWindowInsets(root, lastInsets)
        scan.visibility=View.GONE
        openRequest.visibility=View.GONE
        body.addView(label("PIN changed",20f,ink,true))
        body.addView(label("Recovery requires the matching PIN and PC password. Old matching phrase / PIN pairs remain valid. Words hide after 60 seconds or when you leave.",13f,muted),
            LinearLayout.LayoutParams(-1,-2).apply { topMargin=dp(4) })
        showRecoveryPhrase(phrase, false, true, explain=false)
        showingResponse = true
        flowExpiry.removeCallbacks(expireFlow)
        flowExpiry.postDelayed(expireFlow, 60_000)
    }
    private fun promptSecret(title: String, numeric: Boolean, warning: String? = null, correction: String = "", done: (String) -> Unit) {
        showMessage(title, "Enter this only on the phone. Approve using the keyboard ✓ key.")
        val recoveryPhraseField = title == "24-word WalletVault recovery phrase" || title == "Replacement phone: 24-word recovery phrase"
        val field = pinField(title).apply {
            if (!numeric) {
                inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_PASSWORD
                filters = if (recoveryPhraseField) arrayOf(InputFilter.LengthFilter(512)) else emptyArray()
            }
            if (recoveryPhraseField) hint = "24 words"
            if (warning != null) {
                setText(correction)
                setSelection(text.length)
            }
        }
        field.transformationMethod = AlwaysMaskedPassword(); scan.visibility = View.GONE; if (::openRequest.isInitialized) openRequest.visibility = View.GONE
        input = field; body.addView(field, formItemParams())
        if (warning != null) body.addView(
            label(warning, 15f, Color.rgb(255, 170, 164)).apply { accessibilityLiveRegion = View.ACCESSIBILITY_LIVE_REGION_POLITE },
            formItemParams()
        )
        field.setOnEditorActionListener { _, action, _ -> if (action == EditorInfo.IME_ACTION_DONE && field.text.isNotBlank()) { val value = field.text.toString(); field.text.clear(); done(value); true } else false }; focusPin(field)
    }
    private fun showLicenses() {
        showMessage("Third-party licenses", assets.open("THIRD_PARTY_NOTICES.txt").bufferedReader().use { it.readText() })
        val inventory = org.json.JSONArray(assets.open("licenses/rust-dependencies.json").bufferedReader().use { it.readText() })
        val choice = Spinner(this).apply {
            adapter = ArrayAdapter(this@MainActivity, android.R.layout.simple_spinner_dropdown_item,
                (0 until inventory.length()).map { val item = inventory.getJSONObject(it); "${item.getString("name")} ${item.getString("version")}" })
            contentDescription = "Select a licensed component"
            backgroundTintList = ColorStateList.valueOf(accent)
        }
        body.addView(choice, LinearLayout.LayoutParams(-1, -2).apply { topMargin = dp(20) })
        val license = label("", 12f, muted)
        body.addView(license)
        choice.onItemSelectedListener = object : AdapterView.OnItemSelectedListener {
            override fun onNothingSelected(parent: AdapterView<*>?) { license.text = "" }
            override fun onItemSelected(parent: AdapterView<*>?, view: View?, position: Int, id: Long) {
                (view as? TextView)?.setTextColor(ink)
                val paths = inventory.getJSONObject(position).getJSONArray("license_files")
                license.text = (0 until paths.length()).joinToString("\n\n") { assets.open("licenses/${paths.getString(it)}").bufferedReader().use { reader -> reader.readText() } }
            }
        }
    }
    private fun readLimited(input: java.io.InputStream, max: Int): ByteArray {
        val output = java.io.ByteArrayOutputStream(); val buffer = ByteArray(4096)
        while (true) { val n = input.read(buffer); if (n < 0) break; require(output.size() + n <= max) { "File is too large." }; output.write(buffer, 0, n) }; return output.toByteArray()
    }
    override fun onResume() { super.onResume(); camera?.resume() }
    override fun onPostResume() { super.onPostResume(); authentication.wake() }
    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        if (hasFocus) {
            authentication.wake()
            pendingKeyboard?.takeIf { it.isLaidOut }?.let(::requestKeyboard)
        } else authentication.leftForeground()
    }
    override fun onPause() {
        camera?.pause()
        authentication.leftForeground()
        phrasePasswordDialog?.dismiss()
        if (showingResponse && approvalFile.baseFile.exists()) {
            clearFlow(preserveApproval = true)
            showRetainedApproval()
        } else if (!authInProgress && !pickerOpen && !settingScreenLock && pendingBackup == null &&
            (showingResponse || mailbox != null || deviceStorage.isUnlocked || input?.text?.isNotEmpty() == true || activeManual != null || jobs > 0)) {
            if(usbApprovalActive)showUsbInterrupted() else {clearFlow();showIdle()}
        }
        super.onPause()
    }
    override fun onDestroy() { clearFlow(preserveApproval = true); pendingBackup = null; worker.shutdownNow(); super.onDestroy() }

    private companion object {
        val SHORT_APPROVAL = Regex("[A-Z2-7]{12}")
    }
}
