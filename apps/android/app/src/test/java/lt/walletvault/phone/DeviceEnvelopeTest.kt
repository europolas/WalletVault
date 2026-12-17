package lt.walletvault.phone

import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import uniffi.wv_phone_bridge.*

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34])
class DeviceEnvelopeTest {
    @Test fun updatedStoreReusesOnlyTheHardwareWrapperWithAFreshDataNonce() {
        val key = ByteArray(32).also { java.security.SecureRandom().nextBytes(it) }
        val envelope = DeviceEnvelope(key, "test-hardware-iv", "test-hardware-wrapped-key")
        val before = JSONObject(envelope.seal("synthetic state 1")); val after = JSONObject(envelope.seal("synthetic state 2"))
        assertEquals(before.getString("wrapped_key"), after.getString("wrapped_key"))
        assertNotEquals(before.getString("iv"), after.getString("iv"))
        assertEquals("synthetic state 1", envelope.open(before)); assertEquals("synthetic state 2", envelope.open(after))
        assertFalse(after.toString().contains("synthetic state")); assertEquals(5, after.length())
        envelope.close(); assertTrue(key.all { it == 0.toByte() })
        try { envelope.seal("must fail"); fail("Closed operation accepted a write") } catch (_: IllegalStateException) { }
    }
    @Test fun changedCiphertextOrWrapperCannotOpen() {
        val envelope = DeviceEnvelope(ByteArray(32) { (it + 1).toByte() }, "test-iv", "test-wrapper")
        val document = JSONObject(envelope.seal("synthetic"))
        val cipher = DeviceEnvelope.decode(document.getString("ciphertext")); cipher[0] = (cipher[0].toInt() xor 1).toByte()
        document.put("ciphertext", DeviceEnvelope.encode(cipher))
        try { envelope.open(document); fail("Modified ciphertext accepted") } catch (_: java.security.GeneralSecurityException) { }
        document.put("wrapped_key", "different-wrapper")
        try { envelope.open(document); fail("Different wrapper accepted") } catch (_: IllegalArgumentException) { }
        envelope.close()
    }
    @Test fun actualNativePairRejectsWrongWalletVaultPinAndRetryPreservesTheRoot() {
        val pin = "72645183"; val now = System.currentTimeMillis()
        val challenge = JSONObject().put("protocol", "WalletVault/ManualPair/3").put("session_id", java.util.UUID.randomUUID().toString())
            .put("desktop_public", "11".repeat(32)).put("challenge", DeviceEnvelope.encode(ByteArray(32) { 34 })).put("issued_ms", now).put("expires_ms", now + 300000).toString()
        val original = newPhoneStore(pin)
        var rejected = false
        try { pairManual(challenge, original, "00000000") } catch (e: PhoneException) { rejected = e.message?.contains("Authentication failed") == true }
        assertTrue("Wrong WalletVault PIN must not produce any response", rejected)
        val result = JSONObject(pairManual(challenge, original, pin))
        assertTrue(result.getString("code").startsWith("WV3C ")); assertEquals(40, result.getString("words").split(" ").size - 1)
        val state = result.getString("store"); val retry = JSONObject(pairManual(challenge, state, pin))
        assertEquals(JSONObject(state).getString("manual_root"), JSONObject(retry.getString("store")).getString("manual_root"))
        assertEquals(result.getString("code"), retry.getString("code"))
    }
}
