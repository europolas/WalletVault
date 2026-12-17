package lt.walletvault.phone
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test

@org.junit.runner.RunWith(org.robolectric.RobolectricTestRunner::class)
@org.robolectric.annotation.Config(sdk = [34])
class UsbMailboxTest {
    private class Folder: ExchangeFolder {
        val files=mutableMapOf<String,ByteArray>()
        override fun read(name:String,limit:Int)=files[name]?.also{require(it.size<=limit)}
        override fun write(name:String,bytes:ByteArray){files[name]=bytes.copyOf()}
        override fun removeRequest(waitId:String){files.remove("WV-$waitId.wvrequest")}
    }
    @Test fun heartbeatRequiresAnActiveWaitAndRoutesExactlyOneCompleteRequestThenEncryptedResponse() {
        val folder=Folder();val mailbox=UsbMailbox(folder,"12345678-1234-1234-1234-123456789abc")
        assertNull(mailbox.poll());val first=JSONObject(folder.files["WalletVault.ready"]!!.toString(Charsets.UTF_8));assertEquals("waiting",first.getString("state"))
        mailbox.poll();assertTrue(JSONObject(folder.files["WalletVault.ready"]!!.toString(Charsets.UTF_8)).getLong("tick")>first.getLong("tick"))
        val name="WV-${mailbox.waitId}.wvrequest";folder.files[name]="{partial".toByteArray();assertNull(mailbox.poll())
        folder.files[name]=JSONObject().put("protocol","WalletVault/USBMailbox/1").put("wait_id","wrong-slot").put("request","{}").toString().toByteArray();assertNull(mailbox.poll())
        val request=JSONObject().put("protocol","WalletVault/USBRequest/1").toString()
        folder.files[name]=JSONObject().put("protocol","WalletVault/USBMailbox/1").put("wait_id",mailbox.waitId).put("request",request).toString().toByteArray()
        assertEquals(request,mailbox.poll());assertNull(mailbox.poll())
        assertEquals("processing",JSONObject(folder.files["WalletVault.ready"]!!.toString(Charsets.UTF_8)).getString("state"))
        val response=JSONObject().put("protocol","WalletVault/USBResponse/1").put("ciphertext","transport-test-only").toString();mailbox.respond(response)
        assertEquals(response,folder.files["WV-${mailbox.waitId}.wvresponse"]!!.toString(Charsets.UTF_8))
        assertFalse(folder.files.containsKey(name))
        assertEquals("response_ready",JSONObject(folder.files["WalletVault.ready"]!!.toString(Charsets.UTF_8)).getString("state"));mailbox.stop();assertNull(mailbox.poll())
        assertEquals("stopped",JSONObject(folder.files["WalletVault.ready"]!!.toString(Charsets.UTF_8)).getString("state"))
        assertTrue(folder.files.containsKey("WV-${mailbox.waitId}.wvresponse"))
    }
    @Test fun cannotExportBeforeARequestOrExportPlaintextAsIfItWasAnEncryptedReply() {
        val mailbox=UsbMailbox(Folder());assertThrows(IllegalArgumentException::class.java){mailbox.respond("private-key")}
    }
    @Test fun missingSetupDiagnosticIsBoundToTheRequestAndCannotBeAnApproval() {
        val folder = Folder(); val mailbox = UsbMailbox(folder)
        assertThrows(IllegalArgumentException::class.java) { mailbox.reportMissingPhoneStore() }
        val request = JSONObject().put("protocol", "WalletVault/USBRequest/1").toString()
        folder.files["WV-${mailbox.waitId}.wvrequest"] = JSONObject().put("protocol", "WalletVault/USBMailbox/1").put("wait_id", mailbox.waitId).put("request", request).toString().toByteArray()
        assertEquals(request, mailbox.poll())
        mailbox.reportMissingPhoneStore(); mailbox.stop()
        val ready = JSONObject(folder.files.getValue("WalletVault.ready").toString(Charsets.UTF_8))
        assertEquals(mailbox.waitId, ready.getString("wait_id"))
        assertEquals("setup_required", ready.getString("state"))
        assertEquals("PHONE_SETUP_REQUIRED", ready.getString("error_code"))
        assertEquals(64, ready.getString("request_hash").length)
        assertFalse(folder.files.keys.any { it.endsWith(".wvresponse") })
        assertThrows(IllegalArgumentException::class.java) { mailbox.respond(JSONObject().put("protocol", "WalletVault/USBResponse/1").toString()) }
    }

    @Test fun pinFailureRemainsBoundToItsWaitSlotWhenTheActivityStops() {
        val folder = Folder()
        val mailbox = UsbMailbox(folder)
        val file = "WV-${mailbox.waitId}.wvrequest"
        val request = JSONObject().put("protocol", "WalletVault/USBRequest/1").toString()
        folder.files[file] = JSONObject().put("protocol", "WalletVault/USBMailbox/1")
            .put("wait_id", mailbox.waitId).put("request", request).toString().toByteArray()
        assertEquals(request, mailbox.poll())
        mailbox.reportApprovalFailure("PHONE_PIN_NOT_ACCEPTED")
        mailbox.stop()
        val ready = JSONObject(folder.files.getValue("WalletVault.ready").toString(Charsets.UTF_8))
        assertEquals(mailbox.waitId, ready.getString("wait_id"))
        assertEquals("approval_failed", ready.getString("state"))
        assertEquals("PHONE_PIN_NOT_ACCEPTED", ready.getString("error_code"))
        assertEquals(64, ready.getString("request_hash").length)
        assertFalse(folder.files.keys.any { it.endsWith(".wvresponse") })
    }
}
