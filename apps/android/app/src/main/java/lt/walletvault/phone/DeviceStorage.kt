package lt.walletvault.phone

import android.util.AtomicFile
import org.json.JSONObject
import java.io.ByteArrayOutputStream
import javax.crypto.Cipher
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

/** Production always supplies the hardware Keystore key and per-operation BiometricPrompt.
 * A test authorizer can count operations without pretending to test physical Keystore.
 */
internal class DeviceStorage(
    private val file: AtomicFile,
    private val hardwareKey: () -> SecretKey,
    private val cipherFactory: () -> Cipher = { Cipher.getInstance("AES/GCM/NoPadding") },
    private val approvalOnly: Boolean = false,
    private val authorize: (Cipher, String, (Cipher) -> Unit) -> Unit
) : AutoCloseable {
    private var active: DeviceEnvelope? = null
    private var pendingKey: ByteArray? = null
    private var legacyOpened = false
    private var generation = 0
    val isUnlocked: Boolean get() = active != null || legacyOpened
    private fun authenticate(cipher: Cipher, reason: String, done: (Cipher) -> Unit) {
        val token = generation
        authorize(cipher, reason) { approved -> if (token == generation) done(approved) }
    }
    private fun readDocument(): JSONObject = file.openRead().use { input ->
        val output = ByteArrayOutputStream(); val buffer = ByteArray(8192)
        while (true) { val count = input.read(buffer); if (count < 0) break; require(output.size() + count <= 6 * 1024 * 1024) { "Phone storage is too large." }; output.write(buffer, 0, count) }
        JSONObject(output.toString("UTF-8"))
    }
    private fun persist(document: String, destination: AtomicFile = file) {
        val output = destination.startWrite()
        try { output.write(document.toByteArray(Charsets.UTF_8)); destination.finishWrite(output) }
        catch (e: Exception) { destination.failWrite(output); throw e }
    }
    fun open(done: (String) -> Unit) {
        close()
        val document = readDocument(); val version = document.optInt("version", 1)
        require(version == 2 || (!approvalOnly && version == 1)) { "Unsupported phone storage version. Stored data is unchanged." }
        val cipher = cipherFactory()
        if (version == 2) {
            require(document.length() == 5)
            cipher.init(Cipher.DECRYPT_MODE, hardwareKey(), GCMParameterSpec(128, DeviceEnvelope.decode(document.getString("key_iv"))))
            authenticate(cipher, "Use your Android screen PIN, pattern or biometrics. This is not your WalletVault PIN.") { approved ->
                val dataKey = ProtectionFailure.at(ProtectionFailure.Stage.UNWRAP) {
                    // updateAAD is a real Keystore update operation. It also requires approval.
                    approved.updateAAD(DeviceEnvelope.KEY_AAD)
                    approved.doFinal(DeviceEnvelope.decode(document.getString("wrapped_key")))
                }
                if (dataKey.size != 32) { dataKey.fill(0); throw IllegalArgumentException("Invalid phone protection envelope.") }
                val envelope = DeviceEnvelope(dataKey, document.getString("key_iv"), document.getString("wrapped_key"))
                try { val store = ProtectionFailure.at(ProtectionFailure.Stage.PAYLOAD) { if (approvalOnly) envelope.open(document, APPROVAL_CONTEXT) else envelope.open(document) }; active = envelope; done(store) }
                catch (e: Exception) { envelope.close(); active = null; throw e }
            }
        } else {
            require(document.length() == 2)
            cipher.init(Cipher.DECRYPT_MODE, hardwareKey(), GCMParameterSpec(128, DeviceEnvelope.decode(document.getString("iv"))))
            authenticate(cipher, "Unlock the legacy phone storage with Android screen PIN or biometrics. The app will then request your separate WalletVault PIN.") { approved ->
                val bytes = ProtectionFailure.at(ProtectionFailure.Stage.UNWRAP) { approved.doFinal(DeviceEnvelope.decode(document.getString("ciphertext"))) }
                val store = try { bytes.toString(Charsets.UTF_8) } finally { bytes.fill(0) }
                // Do NOT start another system prompt here. Return to the app's PIN approval.
                // Migrate only when that approved operation later commits its updated state.
                legacyOpened = true
                done(store)
            }
        }
    }
    private fun createEnvelope(reason: String, done: (DeviceEnvelope) -> Unit) {
        require(pendingKey == null)
        val dataKey = ByteArray(32).also { java.security.SecureRandom().nextBytes(it) }; pendingKey = dataKey
        try {
            val cipher = ProtectionFailure.at(ProtectionFailure.Stage.INITIALIZE) { cipherFactory().apply { init(Cipher.ENCRYPT_MODE, hardwareKey()) } }
            authenticate(cipher, reason) { approved ->
                try {
                    val (iv, wrapped) = ProtectionFailure.at(ProtectionFailure.Stage.WRAP) {
                        // Do not call updateAAD before BiometricPrompt: some providers cache the
                        // unauthorized-update failure and report it from doFinal with no message.
                        val iv = requireNotNull(approved.iv).copyOf(); require(iv.size == 12)
                        approved.updateAAD(DeviceEnvelope.KEY_AAD)
                        iv to approved.doFinal(dataKey)
                    }
                    val envelope = DeviceEnvelope(dataKey.copyOf(), DeviceEnvelope.encode(iv), DeviceEnvelope.encode(wrapped))
                    try { done(envelope) } catch (e: Exception) { envelope.close(); throw e }
                } finally { dataKey.fill(0); if (pendingKey === dataKey) pendingKey = null }
            }
        } catch (e: Exception) { dataKey.fill(0); pendingKey = null; throw e }
    }
    fun write(store: String, done: () -> Unit) = write(store, null, null, done)

    fun writeWithApproval(store: String, destination: AtomicFile, approval: () -> String, done: () -> Unit) =
        write(store, destination, approval, done)

    private fun write(store: String, destination: AtomicFile?, approval: (() -> String)?, done: () -> Unit) {
        check(!approvalOnly)
        fun commit(envelope: DeviceEnvelope) {
            try {
                ProtectionFailure.at(ProtectionFailure.Stage.SAVE) {
                    persist(envelope.seal(store))
                    // The replay counter is durable before asking native code for its one-shot response.
                    if (destination != null && approval != null)
                        persist(envelope.seal(approval(), APPROVAL_CONTEXT), destination)
                }
            } finally { envelope.close(); active = null; legacyOpened = false }
            done()
        }
        val current = active
        if (current != null) commit(current)
        else createEnvelope(if (legacyOpened) "WalletVault PIN verified. Confirm saving the upgraded storage with Android screen PIN or biometrics once. Later ordinary actions need only one Android authentication." else "Approve the first storage protection using Android screen PIN or biometrics. Use your Android screen PIN or biometrics. Your WalletVault PIN is separate.") { commit(it) }
    }
    fun rotateAfterPinChange(store: String, done: () -> Unit) {
        // A captured old data key must not unlock states protected by the new app PIN.
        // This deliberate key rotation needs a second hardware operation, unlike normal commits.
        close()
        createEnvelope("WalletVault PIN change: approve a new storage encryption key. Cancelling retains the original PIN and file.") { envelope ->
            try { ProtectionFailure.at(ProtectionFailure.Stage.SAVE) { persist(envelope.seal(store)) } } finally { envelope.close() }
            done()
        }
    }
    companion object {
        private val APPROVAL_CONTEXT = "WalletVault/RetainedOpticalApproval/1".toByteArray(Charsets.US_ASCII)
    }

    override fun close() { generation++; active?.close(); active = null; legacyOpened = false; pendingKey?.fill(0); pendingKey = null }
}
