package lt.walletvault.phone

import android.content.ContentResolver
import android.net.Uri
import android.provider.DocumentsContract
import org.json.JSONObject
import java.io.ByteArrayOutputStream
import java.util.UUID

/** The only shared files are public readiness/request data and encrypted replies. */
internal interface ExchangeFolder {
    fun read(name: String, limit: Int): ByteArray?
    fun write(name: String, bytes: ByteArray)
    fun pruneExpiredTransports(active: String) {}
    fun removeRequest(waitId: String) {}
}
internal class SafExchangeFolder(private val resolver: ContentResolver, private val tree: Uri): ExchangeFolder {
    override fun removeRequest(waitId: String) {
        require(UUID.fromString(waitId).toString() == waitId)
        find("WV-$waitId.wvrequest")?.let { DocumentsContract.deleteDocument(resolver, it) }
    }

    override fun pruneExpiredTransports(active: String) {
        val parent=DocumentsContract.getTreeDocumentId(tree)
        val children=DocumentsContract.buildChildDocumentsUriUsingTree(tree,parent)
        val fields=arrayOf(DocumentsContract.Document.COLUMN_DOCUMENT_ID,DocumentsContract.Document.COLUMN_DISPLAY_NAME,
            DocumentsContract.Document.COLUMN_LAST_MODIFIED,DocumentsContract.Document.COLUMN_MIME_TYPE)
        val transport=Regex("WV-[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\\.wv(request|response)", RegexOption.IGNORE_CASE)
        // All approval requests expire within ten minutes. Leave additional
        // time for filesystem timestamp resolution and concurrent MTP copies.
        val legacyInstructions=Regex("WalletVault-USB(?: \\([0-9]{1,6}\\))?\\.txt")
        val cutoff=System.currentTimeMillis()-15L*60*1000
        val expired=mutableListOf<Pair<Uri,Boolean>>()
        resolver.query(children,fields,null,null,null)?.use { cursor ->
            var scanned=0
            while(cursor.moveToNext() && ++scanned<=1024 && expired.size<128) {
                val name=cursor.getString(1) ?: continue
                val changed=cursor.getLong(2)
                val oldTransport=changed>0 && changed<cutoff && transport.matches(name) && !name.startsWith("WV-$active.", ignoreCase = true)
                if((oldTransport || legacyInstructions.matches(name)) && cursor.getString(3)!=DocumentsContract.Document.MIME_TYPE_DIR) {
                    expired.add(DocumentsContract.buildDocumentUriUsingTree(tree,cursor.getString(0)) to legacyInstructions.matches(name))
                }
            }
        }
        for((file, instructions) in expired)try {
            if (instructions && resolver.openInputStream(file)?.use { source ->
                val actual = ByteArray(UsbFolderSetup.publicInstructions.length+8)
                var offset = 0
                while (offset < actual.size) {
                    val count = source.read(actual, offset, actual.size - offset)
                    if (count <= 0) break
                    offset += count
                }
                offset < actual.size && UsbFolderSetup.isPublicInstructions(actual.copyOf(offset))
            } != true) continue
            DocumentsContract.deleteDocument(resolver,file)
        } catch (_:Exception) {}
    }
    private fun find(name: String): Uri? {
        val parent=DocumentsContract.getTreeDocumentId(tree)
        val children=DocumentsContract.buildChildDocumentsUriUsingTree(tree,parent)
        val result = resolver.query(children,arrayOf(DocumentsContract.Document.COLUMN_DOCUMENT_ID,DocumentsContract.Document.COLUMN_DISPLAY_NAME),null,null,null)
            ?: throw java.io.IOException("The USB folder provider returned no directory listing.")
        result.use { cursor ->
            var count=0
            while(cursor.moveToNext()) {
                require(++count <= 1024) { "Clean up old WalletVault exchange files before continuing." }
                if(cursor.getString(1)==name) return DocumentsContract.buildDocumentUriUsingTree(tree,cursor.getString(0))
            }
        }
        return null
    }
    override fun read(name: String, limit: Int): ByteArray? {
        val file=find(name) ?: return null
        return resolver.openInputStream(file)?.use { input ->
            val out=ByteArrayOutputStream();val block=ByteArray(4096)
            while(true) { val n=input.read(block);if(n<0)break; require(out.size()+n<=limit) { "Oversized USB request." };out.write(block,0,n) };out.toByteArray()
        }
    }
    override fun write(name: String, bytes: ByteArray) {
        require(bytes.size<=2 * 1024 * 1024 && name.matches(Regex("WalletVault\\.ready|WV-[0-9a-f-]{36}\\.wvresponse")))
        val parent=DocumentsContract.buildDocumentUriUsingTree(tree,DocumentsContract.getTreeDocumentId(tree))
        val uri=find(name) ?: DocumentsContract.createDocument(resolver,parent,"application/octet-stream",name) ?: error("Cannot create USB exchange file.")
        resolver.openOutputStream(uri,"wt")?.use { it.write(bytes);it.flush() } ?: error("Cannot write USB exchange file.")
    }
}
internal class UsbMailbox(private val folder: ExchangeFolder, val waitId: String=UUID.randomUUID().toString()) {
    private var tick=0L
    private var state="waiting"
    private var requestHash: String?=null
    private var errorCode: String?=null
    fun poll(): String? {
        if(tick==0L && state=="waiting")try { folder.pruneExpiredTransports(waitId) } catch (_:Exception) {}
        folder.write("WalletVault.ready",JSONObject().put("protocol","WalletVault/USBReady/1").put("wait_id",waitId).put("state",state).put("request_hash",requestHash).put("error_code",errorCode).put("processing_heartbeat",true).put("tick",++tick).toString().toByteArray(Charsets.UTF_8))
        if(state!="waiting")return null
        val raw=folder.read("WV-$waitId.wvrequest",2 * 1024 * 1024) ?: return null
        // Incomplete MTP copies are retried; routing metadata is not peer authentication.
        val envelope=try { JSONObject(raw.toString(Charsets.UTF_8)) } catch (_: Exception) { return null }
        if(envelope.optString("protocol")!="WalletVault/USBMailbox/1" || envelope.optString("wait_id")!=waitId)return null
        val request=envelope.getString("request")
        require(JSONObject(request).optString("protocol") in setOf("WalletVault/USBRequest/1", "WalletVault/PhoneAction/1")) { "Invalid WalletVault USB request." }
        requestHash=java.security.MessageDigest.getInstance("SHA-256").digest(request.toByteArray(Charsets.UTF_8)).joinToString(""){"%02x".format(it)}
        state="processing";poll();return request
    }
    fun reportRecoveryPhraseRetry() {
        require(state == "processing" && requestHash != null)
        // Keep the processing heartbeat and active slot. This is diagnostic
        // metadata only. No response file is created by a failed phrase check.
        errorCode = "RECOVERY_PHRASE_INVALID"
        poll()
    }

    fun resumeRecoveryPhrase() {
        if (state == "processing" && errorCode == "RECOVERY_PHRASE_INVALID") {
            errorCode = null
            poll()
        }
    }

    fun respond(file: String) {
        require(state=="processing" && file.toByteArray(Charsets.UTF_8).size<=2 * 1024 * 1024)
        require(JSONObject(file).optString("protocol")=="WalletVault/USBResponse/1")
        folder.write("WV-$waitId.wvresponse",file.toByteArray(Charsets.UTF_8));state="response_ready";errorCode=null
        poll()
        try { folder.removeRequest(waitId) } catch (_:Exception) {}
    }
    // Public routing diagnosis only: never a cryptographic reply or permission
    // to reset trust. Keep it available after the Activity stops this attempt.
    fun reportMissingPhoneStore() {
        require(state=="processing" && requestHash!=null)
        errorCode="PHONE_SETUP_REQUIRED";state="setup_required";poll()
    }
    fun reportPhraseDisplayed() {
        require(state=="processing" && requestHash!=null)
        state="utility_complete"
        poll()
        try { folder.removeRequest(waitId) } catch (_:Exception) {}
    }
    fun reportApprovalFailure(code: String) {
        require(state == "processing" && requestHash != null)
        require(code in setOf("RECOVERY_PHRASE_INVALID", "RECOVERY_CREDENTIALS_MISMATCH", "PHONE_PIN_NOT_ACCEPTED", "PHONE_PROFILE_MISMATCH"))
        errorCode = code
        state = if (code.startsWith("PHONE_")) "approval_failed" else "recovery_failed"
        poll()
        try { folder.removeRequest(waitId) } catch (_: Exception) {}
    }

    fun stop() {
        when (state) {
            "processing" -> { state = "interrupted"; errorCode = "PHONE_APPROVAL_INTERRUPTED" }
            "setup_required", "interrupted", "recovery_failed", "approval_failed" -> Unit
            else -> state = "stopped"
        }
        poll()
        if (state=="interrupted" && requestHash!=null) {
            try { folder.removeRequest(waitId) } catch (_:Exception) {}
        }
    }
}
