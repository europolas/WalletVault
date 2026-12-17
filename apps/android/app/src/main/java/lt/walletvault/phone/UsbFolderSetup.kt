package lt.walletvault.phone

import android.content.ContentResolver
import android.content.ContentValues
import android.net.Uri
import android.provider.DocumentsContract
import android.provider.MediaStore

/** Only public bootstrap instructions; financial keys and the phone store never go here. */
internal object UsbFolderSetup {
    private const val AUTHORITY = "com.android.externalstorage.documents"
    const val PATH = "Download/WalletVault"
    private const val MARKER = "WalletVault-USB.txt"
    const val publicInstructions = "WalletVault USB exchange folder.\nOnly public requests and encrypted response files belong here.\nNever copy private keys, PINs or recovery phrases into this folder.\n"
    fun isPublicInstructions(bytes: ByteArray): Boolean =
        bytes.toString(Charsets.UTF_8).removePrefix("\uFEFF").replace("\r\n", "\n") == publicInstructions
    val initialUri: Uri get() = DocumentsContract.buildDocumentUri(AUTHORITY, "primary:$PATH")

    fun accepts(uri: Uri): Boolean = try {
        uri.scheme == "content" && uri.authority == AUTHORITY && DocumentsContract.isTreeUri(uri) &&
            DocumentsContract.getTreeDocumentId(uri).trimEnd('/').equals("primary:$PATH", true)
    } catch (_: IllegalArgumentException) { false }

    fun selectedLabel(uri: Uri): String = try {
        DocumentsContract.getTreeDocumentId(uri).substringAfter(':').filter { !it.isISOControl() }.take(120)
    } catch (_: IllegalArgumentException) { "another location" }

    /** Scoped MediaStore creates the directory before the system permission picker opens.
     * This does not grant access to PC-created incoming files: SAF permission is still required.
     * Even if an OEM refuses preparation, selecting an existing folder remains available. */
    fun prepare(resolver: ContentResolver): Boolean {
        var inserted: Uri? = null
        return try {
            val collection = MediaStore.Downloads.EXTERNAL_CONTENT_URI
            val columns = arrayOf(MediaStore.MediaColumns._ID)
            resolver.query(collection, columns,
                "${MediaStore.MediaColumns.DISPLAY_NAME} = ? AND ${MediaStore.MediaColumns.RELATIVE_PATH} = ? AND ${MediaStore.MediaColumns.IS_PENDING} = 0",
                arrayOf(MARKER, "$PATH/"), null)?.use { if (it.moveToFirst()) return true }
            val values = ContentValues().apply {
                put(MediaStore.MediaColumns.DISPLAY_NAME, MARKER)
                put(MediaStore.MediaColumns.MIME_TYPE, "text/plain")
                put(MediaStore.MediaColumns.RELATIVE_PATH, "$PATH/")
                put(MediaStore.MediaColumns.IS_PENDING, 1)
            }
            val target = resolver.insert(collection, values) ?: return false
            inserted = target
            resolver.openOutputStream(target, "w")?.use {
                it.write(publicInstructions.toByteArray(Charsets.UTF_8))
            } ?: error("Cannot prepare public USB folder")
            check(resolver.update(target, ContentValues().apply { put(MediaStore.MediaColumns.IS_PENDING, 0) }, null, null) == 1)
            true
        } catch (_: Exception) {
            // Remove ONLY the new app-created bootstrap item, never other files or the folder.
            inserted?.let { runCatching { resolver.delete(it, null, null) } }
            false
        }
    }
}
