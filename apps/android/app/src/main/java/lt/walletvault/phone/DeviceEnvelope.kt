package lt.walletvault.phone

import org.json.JSONObject
import javax.crypto.Cipher
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

/** Short-lived unlocked copy of a file data key; only its hardware-encrypted wrapper is persisted.
 * The same unlocked operation can commit a new state without another OS prompt.
 * This is not a software fallback: opening the wrapper always requires Keystore.
 */
internal class DeviceEnvelope(private val dataKey: ByteArray, private val keyIv: String, private val wrappedKey: String) : AutoCloseable {
    private var closed = false
    init { require(dataKey.size == 32) }
    fun open(document: JSONObject, context: ByteArray = DATA_AAD): String {
        check(!closed)
        require(document.getInt("version") == 2 && document.length() == 5)
        require(document.getString("key_iv") == keyIv && document.getString("wrapped_key") == wrappedKey)
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.DECRYPT_MODE, SecretKeySpec(dataKey, "AES"), GCMParameterSpec(128, decode(document.getString("iv"))))
        cipher.updateAAD(context)
        val plain = cipher.doFinal(decode(document.getString("ciphertext")))
        return try { plain.toString(Charsets.UTF_8) } finally { plain.fill(0) }
    }
    fun seal(store: String, context: ByteArray = DATA_AAD): String {
        check(!closed)
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.ENCRYPT_MODE, SecretKeySpec(dataKey, "AES")) // Fresh random IV for every commit.
        cipher.updateAAD(context)
        val plain = store.toByteArray(Charsets.UTF_8)
        val encrypted = try { cipher.doFinal(plain) } finally { plain.fill(0) }
        return JSONObject().put("version", 2).put("key_iv", keyIv).put("wrapped_key", wrappedKey)
            .put("iv", encode(cipher.iv)).put("ciphertext", encode(encrypted)).toString()
    }
    override fun close() { dataKey.fill(0); closed = true }
    companion object {
        val KEY_AAD = "WalletVault/DeviceKey/2".toByteArray(Charsets.US_ASCII)
        private val DATA_AAD = "WalletVault/DeviceEnvelope/2".toByteArray(Charsets.US_ASCII)
        fun encode(bytes: ByteArray): String = android.util.Base64.encodeToString(bytes, android.util.Base64.NO_WRAP)
        fun decode(value: String): ByteArray = android.util.Base64.decode(value, android.util.Base64.NO_WRAP)
    }
}
