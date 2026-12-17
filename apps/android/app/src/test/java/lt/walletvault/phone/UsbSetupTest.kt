package lt.walletvault.phone

import android.app.Activity
import android.content.ContentProvider
import android.content.ContentValues
import android.content.Intent
import android.content.pm.ProviderInfo
import android.database.Cursor
import android.database.MatrixCursor
import android.net.Uri
import android.os.Bundle
import android.os.Looper
import android.os.ParcelFileDescriptor
import android.provider.DocumentsContract
import android.provider.MediaStore
import android.view.View
import android.view.ViewGroup
import android.widget.Button
import android.widget.TextView
import org.junit.Assert.*
import org.junit.Before
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.Robolectric
import org.robolectric.RobolectricTestRunner
import org.robolectric.RuntimeEnvironment
import org.robolectric.Shadows.shadowOf
import org.robolectric.annotation.Config
import org.robolectric.annotation.GraphicsMode
import org.robolectric.shadows.ShadowContentResolver
import java.io.File
import java.util.concurrent.ConcurrentHashMap

internal class PublicMediaProvider : ContentProvider() {
    var created = 0; var published = false; var removed = 0; var failPublish = false
    lateinit var marker: File
    override fun onCreate(): Boolean { marker = File(requireNotNull(context).cacheDir, "public-usb-bootstrap.txt"); return true }
    override fun query(uri: Uri, projection: Array<out String>?, selection: String?, args: Array<out String>?, order: String?): Cursor =
        MatrixCursor(arrayOf(MediaStore.MediaColumns._ID)).apply { if (published) addRow(arrayOf(1)) }
    override fun insert(uri: Uri, values: ContentValues?): Uri {
        require(values?.getAsString(MediaStore.MediaColumns.RELATIVE_PATH) == "Download/WalletVault/")
        require(values.getAsInteger(MediaStore.MediaColumns.IS_PENDING) == 1)
        created++; return Uri.withAppendedPath(uri, "1")
    }
    override fun update(uri: Uri, values: ContentValues?, selection: String?, args: Array<out String>?): Int {
        if (failPublish) throw SecurityException("synthetic publication denial")
        published = values?.getAsInteger(MediaStore.MediaColumns.IS_PENDING) == 0; return 1
    }
    override fun delete(uri: Uri, selection: String?, args: Array<out String>?): Int { removed++; marker.delete(); published = false; return 1 }
    override fun getType(uri: Uri) = "text/plain"
    override fun openFile(uri: Uri, mode: String): ParcelFileDescriptor = ParcelFileDescriptor.open(marker, ParcelFileDescriptor.parseMode(mode))
}

internal class PublicDocumentsProvider : ContentProvider() {
    val files = ConcurrentHashMap<String, File>()
    var queryFailure: Exception? = null
    var nullListing = false
    lateinit var folder: File
    override fun onCreate(): Boolean { folder = File(requireNotNull(context).cacheDir, "usb-saf-test").apply { mkdirs() }; return true }
    override fun query(uri: Uri, projection: Array<out String>?, selection: String?, args: Array<out String>?, order: String?): Cursor? {
        queryFailure?.let { throw it }
        if (nullListing) return null
        val columns = projection ?: arrayOf(DocumentsContract.Document.COLUMN_DOCUMENT_ID, DocumentsContract.Document.COLUMN_DISPLAY_NAME)
        return MatrixCursor(columns).apply {
            files.keys.toList().forEach { name -> addRow(columns.map { if (it == DocumentsContract.Document.COLUMN_DOCUMENT_ID) "primary:Download/WalletVault/$name" else name }.toTypedArray()) }
        }
    }
    override fun call(method: String, arg: String?, extras: Bundle?): Bundle {
        require(method == "android:createDocument")
        val name = requireNotNull(extras?.getString(DocumentsContract.Document.COLUMN_DISPLAY_NAME))
        files[name] = File(folder, name).apply { createNewFile() }
        val tree = Uri.parse("content://com.android.externalstorage.documents/tree/primary%3ADownload%2FWalletVault")
        return Bundle().apply { putParcelable("uri", DocumentsContract.buildDocumentUriUsingTree(tree, "primary:Download/WalletVault/$name")) }
    }
    override fun openFile(uri: Uri, mode: String): ParcelFileDescriptor {
        val name = DocumentsContract.getDocumentId(uri).substringAfterLast('/')
        return ParcelFileDescriptor.open(requireNotNull(files[name]), ParcelFileDescriptor.parseMode(mode))
    }
    override fun getType(uri: Uri) = "application/octet-stream"
    override fun insert(uri: Uri, values: ContentValues?): Uri? = null
    override fun update(uri: Uri, values: ContentValues?, selection: String?, args: Array<out String>?) = 0
    override fun delete(uri: Uri, selection: String?, args: Array<out String>?) = 0
}

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34], qualifiers = "w411dp-h891dp-420dpi")
@GraphicsMode(GraphicsMode.Mode.NATIVE)
class UsbSetupTest {
    private lateinit var media: PublicMediaProvider
    private lateinit var documents: PublicDocumentsProvider
    @Test fun cleanupRecognizesOnlyPublicWalletVaultInstructions() {
        val text = UsbFolderSetup.publicInstructions
        assertTrue(UsbFolderSetup.isPublicInstructions(text.toByteArray()))
        assertTrue(UsbFolderSetup.isPublicInstructions(("\uFEFF" + text.replace("\n", "\r\n")).toByteArray()))
        assertFalse(UsbFolderSetup.isPublicInstructions((text + "personal note").toByteArray()))
        assertFalse(UsbFolderSetup.isPublicInstructions("user data".toByteArray()))
    }
    @Before fun providers() {
        val app = RuntimeEnvironment.getApplication()
        shadowOf(app).grantPermissions("android.permission.HIDE_OVERLAY_WINDOWS")
        media = PublicMediaProvider().also { it.attachInfo(app, ProviderInfo().apply { authority = "media" }); ShadowContentResolver.registerProviderInternal("media", it) }
        documents = PublicDocumentsProvider().also { it.attachInfo(app, ProviderInfo().apply { authority = "com.android.externalstorage.documents" }); ShadowContentResolver.registerProviderInternal("com.android.externalstorage.documents", it) }
    }
    private fun views(v: View): List<View> = listOf(v) + if (v is ViewGroup) (0 until v.childCount).flatMap { views(v.getChildAt(it)) } else emptyList()
    private fun button(activity: MainActivity, text: String) = views(activity.window.decorView).filterIsInstance<Button>().single { it.visibility == View.VISIBLE && it.text.toString() == text }
    private fun await(test: () -> Boolean) {
        val until = System.nanoTime() + 5_000_000_000
        while (!test() && System.nanoTime() < until) { shadowOf(Looper.getMainLooper()).idle(); Thread.sleep(10) }
        assertTrue("USB setup must complete", test())
    }
    private fun start(activity: MainActivity) {
        button(activity, "Start USB setup").performClick()
        await { views(activity.window.decorView).filterIsInstance<Button>().any { it.text.toString() == "Choose folder" && it.visibility == View.VISIBLE } }
    }
    private fun capture(activity: MainActivity, name: String) {
        val view = activity.window.decorView; view.measure(View.MeasureSpec.makeMeasureSpec(1080, View.MeasureSpec.EXACTLY), View.MeasureSpec.makeMeasureSpec(2340, View.MeasureSpec.EXACTLY)); view.layout(0, 0, 1080, 2340)
        val bitmap = android.graphics.Bitmap.createBitmap(1080, 2340, android.graphics.Bitmap.Config.ARGB_8888); view.draw(android.graphics.Canvas(bitmap))
        val folder = File(requireNotNull(System.getProperty("walletvault.uiOutput"))).resolve("usb-setup").apply { mkdirs() }
        File(folder, name).outputStream().use { bitmap.compress(android.graphics.Bitmap.CompressFormat.PNG, 100, it) }; bitmap.recycle()
    }
    @Test fun appCreatesTheFolderIdempotentlyWithoutBroadStoragePermission() {
        val resolver = RuntimeEnvironment.getApplication().contentResolver
        assertTrue(UsbFolderSetup.prepare(resolver)); assertTrue(media.published); assertEquals(1, media.created)
        assertTrue(media.marker.readText().contains("WalletVault USB exchange folder"))
        assertTrue(UsbFolderSetup.prepare(resolver)); assertEquals(1, media.created)
        val info = RuntimeEnvironment.getApplication().packageManager.getPackageInfo("lt.walletvault.phone", android.content.pm.PackageManager.GET_PERMISSIONS)
        assertFalse(info.requestedPermissions.orEmpty().any { it.contains("EXTERNAL_STORAGE") || it == "android.permission.INTERNET" })
    }
    @Test fun failedPreparationDeletesOnlyItsOwnNewBootstrapFile() {
        media.failPublish = true
        assertFalse(UsbFolderSetup.prepare(RuntimeEnvironment.getApplication().contentResolver))
        assertEquals(1, media.removed); assertFalse(media.marker.exists()); assertFalse(media.published)
    }
    @Test fun instructionsAreVisibleBeforeTheSystemPickerAndTheFolderAlreadyExists() {
        val controller = Robolectric.buildActivity(MainActivity::class.java).setup().visible(); val activity = controller.get()
        start(activity)
        assertTrue(media.published); assertNull(shadowOf(activity).nextStartedActivityForResult)
        assertTrue(views(activity.window.decorView).filterIsInstance<TextView>().any { it.text.contains("WalletVault created its USB folder") })
        assertFalse(File(activity.filesDir, "phone-store.device").exists()); capture(activity, "android-usb-folder-permission.png")
        button(activity, "Choose folder").performClick(); val pick = shadowOf(activity).nextStartedActivityForResult
        assertEquals(Intent.ACTION_OPEN_DOCUMENT_TREE, pick.intent.action); assertTrue(pick.intent.getBooleanExtra(Intent.EXTRA_LOCAL_ONLY, false))
        assertEquals(UsbFolderSetup.initialUri, pick.intent.getParcelableExtra(DocumentsContract.EXTRA_INITIAL_URI, Uri::class.java))
        controller.pause().stop().destroy()
    }
    @Test fun wrongAnyFolderAndCancellationKeepAWorkingRetryWithoutAnActionFailedScreen() {
        val controller = Robolectric.buildActivity(MainActivity::class.java).setup().visible(); val activity = controller.get(); start(activity)
        button(activity, "Choose folder").performClick(); val pick = shadowOf(activity).nextStartedActivityForResult
        shadowOf(activity).receiveResult(pick.intent, Activity.RESULT_OK, Intent().setData(Uri.parse("content://com.android.externalstorage.documents/tree/primary%3ADownload%2FAny")))
        assertTrue(views(activity.window.decorView).filterIsInstance<TextView>().any { it.text.contains("Selected: Download/Any") })
        assertFalse(views(activity.window.decorView).filterIsInstance<TextView>().any { it.text.toString() == "Action failed" })
        assertNull(activity.getSharedPreferences("usb-exchange", 0).getString("tree", null)); assertTrue(activity.contentResolver.persistedUriPermissions.isEmpty())
        button(activity, "Choose folder").performClick(); val again = shadowOf(activity).nextStartedActivityForResult
        shadowOf(activity).receiveResult(again.intent, Activity.RESULT_CANCELED, null)
        assertTrue(button(activity, "Choose folder").isEnabled); capture(activity, "android-usb-folder-retry.png")
        controller.pause().stop().destroy()
    }
    @Test fun permissionToThePreparedFolderStartsWaitingAndPublishesTheRealHeartbeat() {
        val controller = Robolectric.buildActivity(MainActivity::class.java).setup().visible(); val activity = controller.get(); start(activity)
        button(activity, "Choose folder").performClick(); val pick = shadowOf(activity).nextStartedActivityForResult
        val tree = Uri.parse("content://com.android.externalstorage.documents/tree/primary%3ADownload%2FWalletVault")
        shadowOf(activity).receiveResult(pick.intent, Activity.RESULT_OK, Intent().setData(tree).addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_WRITE_URI_PERMISSION))
        await { documents.files["WalletVault.ready"]?.length()?.let { it > 0 } == true }
        val ready = org.json.JSONObject(documents.files["WalletVault.ready"]!!.readText()); assertEquals("waiting", ready.getString("state")); assertTrue(ready.getLong("tick") > 0)
        assertEquals(tree.toString(), activity.getSharedPreferences("usb-exchange", 0).getString("tree", null))
        assertEquals(1, activity.contentResolver.persistedUriPermissions.size); assertFalse(File(activity.filesDir, "phone-store.device").exists())
        capture(activity, "android-usb-waiting.png"); controller.pause().stop().destroy()
    }
    @Test fun onlyTheExactLocalPrimaryWalletVaultDirectoryIsAccepted() {
        assertTrue(UsbFolderSetup.accepts(Uri.parse("content://com.android.externalstorage.documents/tree/primary%3ADownload%2FWalletVault")))
        for (uri in listOf("content://cloud.example/tree/primary%3ADownload%2FWalletVault", "content://com.android.externalstorage.documents/tree/primary%3ADownload", "content://com.android.externalstorage.documents/tree/primary%3ADownload%2FAny", "content://com.android.externalstorage.documents/tree/primary%3ADocuments%2FWalletVault", "file:///Download/WalletVault")) assertFalse(UsbFolderSetup.accepts(Uri.parse(uri)))
    }
    private val tree get() = Uri.parse("content://com.android.externalstorage.documents/tree/primary%3ADownload%2FWalletVault")
    private fun rememberFolder(activity: MainActivity) {
        activity.contentResolver.takePersistableUriPermission(tree, Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_WRITE_URI_PERMISSION)
        activity.getSharedPreferences("usb-exchange", 0).edit().putString("tree", tree.toString()).commit()
    }
    @Test fun listedButUnusableGrantIsForgottenAndTheRealPickerCanGrantItAgainWithoutTouchingSecrets() {
        val controller = Robolectric.buildActivity(MainActivity::class.java).setup().visible(); val activity = controller.get()
        val protectedFile = File(activity.filesDir, "phone-store.device"); val sentinel = "synthetic encrypted store; must never be opened during USB setup".toByteArray(); protectedFile.writeBytes(sentinel)
        rememberFolder(activity); assertEquals(1, activity.contentResolver.persistedUriPermissions.size)
        documents.queryFailure = SecurityException("synthetic stale OEM grant")
        start(activity)
        assertNull(activity.getSharedPreferences("usb-exchange", 0).getString("tree", null))
        assertTrue(activity.contentResolver.persistedUriPermissions.isEmpty()); assertArrayEquals(sentinel, protectedFile.readBytes())
        assertTrue(views(activity.window.decorView).filterIsInstance<android.widget.EditText>().isEmpty())
        assertFalse(views(activity.window.decorView).filterIsInstance<TextView>().any { it.text.toString() == "Action failed" })
        capture(activity, "android-usb-regrant.png")
        button(activity, "Choose folder").performClick(); val pick = shadowOf(activity).nextStartedActivityForResult
        assertEquals(Intent.ACTION_OPEN_DOCUMENT_TREE, pick.intent.action)
        assertEquals(UsbFolderSetup.initialUri, pick.intent.getParcelableExtra(DocumentsContract.EXTRA_INITIAL_URI, Uri::class.java))
        documents.queryFailure = null
        shadowOf(activity).receiveResult(pick.intent, Activity.RESULT_OK, Intent().setData(tree).addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_WRITE_URI_PERMISSION))
        await { documents.files["WalletVault.ready"]?.length()?.let { it > 0 } == true }
        assertEquals("waiting", org.json.JSONObject(documents.files["WalletVault.ready"]!!.readText()).getString("state"))
        assertEquals(tree.toString(), activity.getSharedPreferences("usb-exchange", 0).getString("tree", null))
        assertArrayEquals(sentinel, protectedFile.readBytes()); controller.pause().stop().destroy()
    }
    @Test fun ioFailureKeepsTheGrantAndOffersAnExplicitFolderPickerInsteadOfAFalsePermissionError() {
        val controller = Robolectric.buildActivity(MainActivity::class.java).setup().visible(); val activity = controller.get(); rememberFolder(activity)
        documents.queryFailure = java.io.IOException("synthetic busy USB provider")
        button(activity, "Start USB setup").performClick()
        await { views(activity.window.decorView).filterIsInstance<TextView>().any { it.text.toString() == "USB transfer paused" } }
        assertEquals(tree.toString(), activity.getSharedPreferences("usb-exchange", 0).getString("tree", null))
        assertEquals(1, activity.contentResolver.persistedUriPermissions.size); assertTrue(button(activity, "Retry USB").isEnabled)
        capture(activity, "android-usb-paused.png")
        button(activity, "Choose folder").performClick(); assertEquals(Intent.ACTION_OPEN_DOCUMENT_TREE, shadowOf(activity).nextStartedActivityForResult.intent.action)
        controller.pause().stop().destroy()
    }
    @Test fun nullDirectoryListingIsNotTreatedAsASuccessfulEmptyFolder() {
        val controller = Robolectric.buildActivity(MainActivity::class.java).setup().visible(); val activity = controller.get(); rememberFolder(activity); documents.nullListing = true
        button(activity, "Start USB setup").performClick()
        await { views(activity.window.decorView).filterIsInstance<TextView>().any { it.text.toString() == "USB transfer paused" } }
        assertTrue(documents.files.isEmpty()); assertEquals(1, activity.contentResolver.persistedUriPermissions.size)
        controller.pause().stop().destroy()
    }
    @Test fun failedMediaPreparationDoesNotBlockGrantingAnExistingFolder() {
        media.failPublish = true
        val controller = Robolectric.buildActivity(MainActivity::class.java).setup().visible(); val activity = controller.get(); start(activity)
        assertTrue(button(activity, "Retry folder preparation").isEnabled)
        button(activity, "Choose folder").performClick(); val pick = shadowOf(activity).nextStartedActivityForResult
        assertEquals(Intent.ACTION_OPEN_DOCUMENT_TREE, pick.intent.action)
        shadowOf(activity).receiveResult(pick.intent, Activity.RESULT_OK, Intent().setData(tree).addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_WRITE_URI_PERMISSION))
        await { documents.files["WalletVault.ready"]?.length()?.let { it > 0 } == true }; controller.pause().stop().destroy()
    }
}
