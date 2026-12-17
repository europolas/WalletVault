package lt.walletvault.phone

import android.util.AtomicFile
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import java.io.File
import javax.crypto.Cipher
import javax.crypto.spec.SecretKeySpec

/** Uses a software test key and authorizer spy, NOT a hardware-authentication claim. */
@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34])
class DeviceStorageTest {
    private val testKey = SecretKeySpec(ByteArray(32) { (it + 5).toByte() }, "AES")
    @Test fun newStoreThenReadModifyWriteEachRequireOnlyOneSystemApproval() {
        val folder = kotlin.io.path.createTempDirectory().toFile(); val file = AtomicFile(File(folder, "test.device"))
        var approvals = 0; var committed = false
        val storage = DeviceStorage(file, { testKey }) { cipher, _, done -> approvals++; done(cipher) }
        storage.write("synthetic state") { committed = true }; assertTrue(committed); assertEquals(1, approvals)
        approvals = 0
        storage.open { state -> assertEquals("synthetic state", state); storage.write("updated synthetic state") { } }
        assertEquals("Reading and committing the same operation must not ask twice", 1, approvals)
        assertFalse(storage.isUnlocked)
        storage.open { state -> assertEquals("updated synthetic state", state) }; storage.close(); folder.deleteRecursively()
    }
    @Test fun legacyReadDoesNotMigrateOrStartASecondPromptBeforeTheWalletPinStep() {
        val folder = kotlin.io.path.createTempDirectory().toFile(); val file = AtomicFile(File(folder, "test.device"))
        val cipher = Cipher.getInstance("AES/GCM/NoPadding"); cipher.init(Cipher.ENCRYPT_MODE, testKey)
        val legacy = JSONObject().put("iv", DeviceEnvelope.encode(cipher.iv)).put("ciphertext", DeviceEnvelope.encode(cipher.doFinal("legacy synthetic state".toByteArray()))).toString()
        file.baseFile.writeText(legacy)
        val reasons = mutableListOf<String>()
        val storage = DeviceStorage(file, { testKey }) { approved, reason, done -> reasons.add(reason); done(approved) }
        var returned = false
        storage.open { assertEquals("legacy synthetic state", it); returned = true }
        assertTrue(returned); assertEquals(1, reasons.size)
        assertEquals("Reading must not rewrite a store before WalletVault PIN validation", legacy, file.baseFile.readText())
        assertTrue(storage.isUnlocked)
        // Production calls write only after the native operation verifies the WalletVault PIN.
        storage.write("state after migration") { }
        assertEquals(2, reasons.size); assertTrue(reasons[1].contains("WalletVault PIN verified"))
        assertEquals(2, JSONObject(file.baseFile.readText()).getInt("version"))
        reasons.clear(); storage.open { assertEquals("state after migration", it); storage.write(it) { } }
        assertEquals(1, reasons.size); storage.close(); folder.deleteRecursively()
    }
    @Test fun cancelledSetupCannotCommitEvenWhenAnOldAuthenticationCallbackArrives() {
        val folder = kotlin.io.path.createTempDirectory().toFile(); val file = AtomicFile(File(folder, "test.device"))
        var approvedCipher: Cipher? = null; var callback: ((Cipher) -> Unit)? = null; var completed = false
        val storage = DeviceStorage(file, { testKey }) { cipher, _, done -> approvedCipher = cipher; callback = done }
        storage.write("synthetic") { completed = true }; storage.close(); callback!!(approvedCipher!!)
        assertFalse(completed); assertFalse(file.baseFile.exists()); assertFalse(storage.isUnlocked); folder.deleteRecursively()
    }
    @Test fun cancelledSecondMigrationApprovalLeavesLegacyBytesUntouched() {
        val folder = kotlin.io.path.createTempDirectory().toFile(); val file = AtomicFile(File(folder, "test.device"))
        val cipher = Cipher.getInstance("AES/GCM/NoPadding"); cipher.init(Cipher.ENCRYPT_MODE, testKey)
        val legacy = JSONObject().put("iv", DeviceEnvelope.encode(cipher.iv)).put("ciphertext", DeviceEnvelope.encode(cipher.doFinal("legacy".toByteArray()))).toString(); file.baseFile.writeText(legacy)
        var count = 0; var completed = false; var pending: (() -> Unit)? = null
        val storage = DeviceStorage(file, { testKey }) { approved, _, done -> count++; if (count == 1) done(approved) else pending = { done(approved) } }
        storage.open { assertEquals("legacy", it) }; assertEquals(1, count)
        storage.write("approved updated state") { completed = true }; assertEquals(2, count)
        storage.close(); pending!!.invoke()
        assertFalse(completed); assertEquals(legacy, file.baseFile.readText()); folder.deleteRecursively()
    }
    @Test fun wrongWalletPinAfterOneSystemApprovalNeitherCommitsNorReturnsAResponse() {
        val folder = kotlin.io.path.createTempDirectory().toFile(); val file = AtomicFile(File(folder, "test.device"))
        var approvals = 0; var responseProduced = false
        val storage = DeviceStorage(file, { testKey }) { approved, _, done -> approvals++; done(approved) }
        val pin = "72645183"; val state = uniffi.wv_phone_bridge.newPhoneStore(pin)
        val now = System.currentTimeMillis()
        val packet = JSONObject().put("protocol", "WalletVault/ManualPair/3").put("session_id", java.util.UUID.randomUUID().toString())
            .put("desktop_public", "11".repeat(32)).put("challenge", DeviceEnvelope.encode(ByteArray(32) { 34 })).put("issued_ms", now).put("expires_ms", now + 300000).toString()
        for (legacy in listOf(false, true)) {
            if (legacy) {
                val cipher = Cipher.getInstance("AES/GCM/NoPadding"); cipher.init(Cipher.ENCRYPT_MODE, testKey)
                file.baseFile.writeText(JSONObject().put("iv", DeviceEnvelope.encode(cipher.iv)).put("ciphertext", DeviceEnvelope.encode(cipher.doFinal(state.toByteArray()))).toString())
            } else storage.write(state) { }
            val original = file.baseFile.readBytes(); approvals = 0
            try { storage.open { opened -> uniffi.wv_phone_bridge.pairManual(packet, opened, "00000000"); responseProduced = true }; fail("Wrong PIN accepted") }
            catch (_: uniffi.wv_phone_bridge.PhoneException) { storage.close() }
            assertEquals(1, approvals); assertFalse(responseProduced); assertArrayEquals(original, file.baseFile.readBytes()); assertFalse(storage.isUnlocked)
        }
        folder.deleteRecursively()
    }

    @Test fun changingWalletPinRotatesTheDataKeyAndWrapperDeliberately() {
        val folder = kotlin.io.path.createTempDirectory().toFile(); val file = AtomicFile(File(folder, "test.device"))
        var approvals = 0
        val storage = DeviceStorage(file, { testKey }) { approved, _, done -> approvals++; done(approved) }
        storage.write("old synthetic PIN-wrapped state") { }; val oldWrapper = JSONObject(file.baseFile.readText()).getString("wrapped_key")
        approvals = 0
        storage.open { storage.rotateAfterPinChange("new synthetic PIN-wrapped state") { } }
        assertEquals(2, approvals)
        assertNotEquals(oldWrapper, JSONObject(file.baseFile.readText()).getString("wrapped_key"))
        storage.open { assertEquals("new synthetic PIN-wrapped state", it) }; storage.close(); folder.deleteRecursively()
    }

    @Test fun validNativeWalletPinAllowsLegacyCommitAndResponseOnlyAfterSecondApproval() {
        val folder = kotlin.io.path.createTempDirectory().toFile(); val file = AtomicFile(File(folder, "test.device"))
        val pin = "72645183"; val state = uniffi.wv_phone_bridge.newPhoneStore(pin)
        val cipher = Cipher.getInstance("AES/GCM/NoPadding"); cipher.init(Cipher.ENCRYPT_MODE, testKey)
        val legacy = JSONObject().put("iv", DeviceEnvelope.encode(cipher.iv)).put("ciphertext", DeviceEnvelope.encode(cipher.doFinal(state.toByteArray()))).toString()
        file.baseFile.writeText(legacy)
        var approvals = 0; var pending: (() -> Unit)? = null; var opened: String? = null; var response = false
        val storage = DeviceStorage(file, { testKey }) { approved, _, done -> approvals++; if (approvals == 1) done(approved) else pending = { done(approved) } }
        storage.open { opened = it }; assertEquals(1, approvals); assertEquals(legacy, file.baseFile.readText())
        val now = System.currentTimeMillis()
        val packet = JSONObject().put("protocol", "WalletVault/ManualPair/3").put("session_id", java.util.UUID.randomUUID().toString())
            .put("desktop_public", "11".repeat(32)).put("challenge", DeviceEnvelope.encode(ByteArray(32) { 34 })).put("issued_ms", now).put("expires_ms", now + 300000).toString()
        val result = JSONObject(uniffi.wv_phone_bridge.pairManual(packet, opened!!, pin))
        storage.write(result.getString("store")) { response = true }
        assertEquals(2, approvals); assertFalse(response); assertEquals(legacy, file.baseFile.readText())
        pending!!(); assertTrue(response); assertEquals(2, JSONObject(file.baseFile.readText()).getInt("version")); assertFalse(storage.isUnlocked)
        assertTrue(result.getString("code").isNotBlank()); storage.close(); folder.deleteRecursively()
    }

    @Test fun freshStoreAndReopenSubmitAadOnlyAfterTheExactCipherIsApproved() {
        val folder = kotlin.io.path.createTempDirectory().toFile(); val file = AtomicFile(File(folder, "test.device"))
        val ciphers = mutableListOf<AuthBoundCipher>(); var pending: (() -> Unit)? = null; var saved = false
        val storage = DeviceStorage(file, { testKey }, cipherFactory = { AuthBoundCipher().also { ciphers.add(it) } }) { cipher, _, done ->
            val guarded = cipher as AuthBoundCipher
            assertFalse("No Keystore AAD update is permitted before authorization", guarded.guard.earlyAad)
            assertEquals(0, guarded.guard.aadUpdates)
            pending = { guarded.guard.approved = true; done(cipher) }
        }
        storage.write("synthetic new store") { saved = true }
        assertFalse(saved); assertFalse(file.baseFile.exists()); pending!!(); assertTrue(saved)
        val first = JSONObject(file.baseFile.readText()); assertEquals(2, first.getInt("version"))
        assertEquals(1, ciphers[0].guard.aadUpdates)
        var opened: String? = null; storage.open { opened = it }
        assertNull(opened); pending!!(); assertEquals("synthetic new store", opened)
        assertEquals(1, ciphers[1].guard.aadUpdates)
        storage.write("updated store") { }; assertFalse(storage.isUnlocked)
        assertNotEquals(first.getString("iv"), JSONObject(file.baseFile.readText()).getString("iv"))
        storage.close(); folder.deleteRecursively()
    }

    @Test fun oldAadOrderReproducesMessageLessFailureEvenAfterLaterApproval() {
        val cipher = AuthBoundCipher(); cipher.init(Cipher.ENCRYPT_MODE, testKey)
        cipher.updateAAD(DeviceEnvelope.KEY_AAD); cipher.guard.approved = true
        try { cipher.doFinal(ByteArray(32)); fail("Old ordering accepted") }
        catch (failure: javax.crypto.IllegalBlockSizeException) {
            assertNull(failure.message); assertTrue(failure.cause is android.security.keystore.UserNotAuthenticatedException)
        }
    }

    @Test fun wrappingFailureHasSafeDiagnosticCodeAndNeverCreatesAStoreOrResponse() {
        val folder = kotlin.io.path.createTempDirectory().toFile(); val file = AtomicFile(File(folder, "test.device")); var response = false
        val storage = DeviceStorage(file, { testKey }, cipherFactory = { AuthBoundCipher() }) { cipher, _, done ->
            (cipher as AuthBoundCipher).guard.apply { approved = true; finishFailure = javax.crypto.IllegalBlockSizeException().apply { initCause(android.security.keystore.UserNotAuthenticatedException("SECRET-MESSAGE-MUST-NOT-BE-DISPLAYED")) } }
            done(cipher)
        }
        try { storage.write("PRIVATE-STATE-NOT-FOR-DIAGNOSTICS") { response = true }; fail("Failed operation accepted") }
        catch (failure: ProtectionFailure) {
            assertTrue(failure.message!!.contains("WV-K02")); assertTrue(failure.message!!.contains("UserNotAuthenticatedException"))
            assertFalse(failure.message!!.contains("SECRET-MESSAGE")); assertFalse(failure.message!!.contains("PRIVATE-STATE"))
        }
        assertFalse(response); assertFalse(file.baseFile.exists()); storage.close(); folder.deleteRecursively()
    }

}
