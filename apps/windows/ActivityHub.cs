using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using System.Text.RegularExpressions;

namespace WalletVault;

internal enum ActivityOutcome { Running, Completed, Failed, Warning, Cancelled, Info }
internal enum ActivityStage { OpenFile, InspectBackup, CreateArchive, UploadAndVerify, PhoneApproval }
internal interface ISensitiveValue { }
internal sealed class SensitiveString : ISensitiveValue
{
    private readonly string value;
    internal SensitiveString(string value) { this.value=value; }
    public override string ToString()=>"•••";
}
internal sealed class Secret<T> : ISensitiveValue
{
    private readonly T value;
    internal Secret(T value) { this.value=value; }
    public override string ToString()=>"•••";
}

// Every public-facing/loggable string comes from this catalog. Neither CLI
// exception text nor requests, subjects, addresses or paths enter the journal.
internal sealed record ActivityError(string Code,string Title,string Message,string Fix,string Step,bool Retryable,string Source,string SafeNote)
{
    internal const string RestoreProfileNotEmpty="Restore requires an empty, unpaired WalletVault profile. Existing wallet data will not be overwritten.";
    private static readonly HashSet<string> Sources=["app","cli","tpm","monerod","sftp","rpc","phone","transactions"];
    internal static string SafeSource(string source)=>Sources.Contains(source)?source:"app";
    internal static bool IsProviderFailure(string code) =>
        code is "RPC_UNAVAILABLE" or "RPC_RATE_LIMITED" or "RPC_RESPONSE_TOO_LARGE" or "RPC_ACCESS_DENIED";
    public static ActivityError FromCode(string code,string source="app")
    {
        source=SafeSource(source);
        var result=code switch {
            "FILE_NOT_FOUND"=>new[]{"File not found","The selected file was moved or deleted.","Choose the file again.","Open file"},
            "FILE_UNREADABLE"=>new[]{"File cannot be read","Windows could not read the selected file.","Check file permissions and try another copy.","Open file"},
            "FILE_WRITE_FAILED"=>new[]{"Export file could not be written","The new export file could not be created or written.","Choose an unused file name in a writable folder and retry.","Write export file"},
            "CLIPBOARD_UNAVAILABLE"=>new[]{"Clipboard is unavailable","Windows could not copy the redacted activity to the clipboard.","Retry Copy after the clipboard becomes available.","Copy redacted activity"},
            "BACKUP_INVALID_JSON"=>new[]{"Backup JSON is invalid","The file is not a valid JSON backup document.","Copy or download the original backup again.","Read document"},
            "BACKUP_INCOMPLETE_JSON"=>new[]{"Backup document is incomplete","The file ends before its JSON document is complete.","Copy or download the original backup again.","Read document"},
            "BACKUP_MAGIC_MISMATCH"=>new[]{"Backup header is not WalletVault","The document's backup identifier does not match WalletVault.","Choose a full .wvbackup created by WalletVault.","Read header"},
            "BACKUP_INVALID_CONTENT"=>new[]{"Backup content encoding is invalid","The backup ciphertext field is invalid or too short for its format.","Choose another copy of the original backup.","Validate structure"},
            "BACKUP_NOT_WALLETVAULT"=>new[]{"Not a WalletVault backup","The document does not identify itself as a full WalletVault backup.","Choose a .wvbackup created by WalletVault.","Read header"},
            "BACKUP_UNSUPPORTED_VERSION"=>new[]{"Backup format not supported","This version of WalletVault cannot open the backup format.","Use the WalletVault version that created the backup or a compatible newer version.","Read header"},
            "WINDOWS_TOAST_SHOWN"=>new[]{"Windows toast confirmed in Notification Center","","","Notify about payment"},
            "WINDOWS_TOAST_SUPPRESSED"=>new[]{"Windows toast suppressed","","","Notify about payment"},
            "WINDOWS_TOAST_UNAVAILABLE"=>new[]{"Windows toast could not be confirmed","","","Notify about payment"},
            "WINDOWS_NOTIFICATION_NOT_DELIVERED"=>new[]{"Windows notification not delivered","WalletVault could not deliver a Windows notification for this check.","Review the payment in Activity.","Notify about payment"},
            "WINDOWS_NOTIFICATION_SUPPRESSED"=>new[]{"Notifications blocked by Windows","Windows notification settings or policy blocked a WalletVault payment alert.","The payment is available in Activity. Review Windows notification settings if you want to see alerts.","Notify about payment"},
            "ACTIVITY_REFERENCES_LIMIT"=>new[]{"Activity detail limit reached","Only recent personal details that fit within the profile limit are retained.","The Activity summaries and transaction history are still available.","Save Activity details"},
            "TRANSACTION_RECEIVED"=>new[]{"Incoming payment detected","A positive incoming transaction was confirmed.","Open Transactions to review the payment.","Read chain history"},
            "EVM_HISTORY_LIMITED"=>new[]{"Transaction history limited","The provider limits how many blocks or logs WalletVault can read in one page.","Choose a provider with wider history coverage in Networks & providers, then refresh Transactions.","Load history"},
            "HISTORY_READ_TIMEOUT"=>new[]{"Transaction history timed out","This wallet's transaction history did not finish in time.","Refresh Transactions when its provider is available.","Load history"},
            "TRON_HISTORY_UNAVAILABLE"=>new[]{"TRON address history is unavailable","The selected TRON provider did not return this wallet's address history.","Choose a TronGrid-compatible history provider or retry later. Balance and submission lookups use different requests.","Load history"},
            "KEY_HISTORY_UNAVAILABLE"=>new[]{"Wallet history is unavailable","The history source for this wallet could not be read.","Check the network provider and refresh Transactions. For Monero, check that its local scan has completed.","Load history"},
            "BACKUP_INVALID_STRUCTURE" or "BACKUP_CORRUPTED"=>new[]{"Backup structure is invalid","The backup has missing, invalid or unsupported structural fields.","Check another copy from the original location.","Validate structure"},
            "BACKUP_AUDIT_PARTIAL"=>new[]{"Backup saved with partial audit history","Wallet data was backed up. Some entries in operations.jsonl could not be included.","The source audit file is still available in the original profile.","Check audit history"},
            "RESTORE_PROFILE_NOT_EMPTY"=>new[]{"Profile is not empty",RestoreProfileNotEmpty,"Use a separate Windows account or another TPM 2.0 PC for recovery testing.","Check destination"},
            "ACTIVITY_POPOUT_UNAVAILABLE"=>new[]{"Activity could not open in a separate window","Activity is still open in the main window.","Review this activity here or retry Pop out after checking your display settings.","Open panel"},
            "PASSWORD_NOT_ACCEPTED"=>new[]{"PC password was not accepted","WalletVault could not unlock with this password.","Check keyboard layout and Caps Lock, then retry after any displayed delay.","Authenticate"},
            "BACKUP_PASSWORD_NOT_ACCEPTED"=>new[]{"Backup password was not accepted","The PC password was not accepted for this backup.","Enter the PC password used to create this backup.","Authenticate backup"},
            "BACKUP_DESTINATION_INVALID"=>new[]{"Choose a new backup file","The selected local backup destination cannot be used.","Choose a new filename outside the WalletVault application folder.","Validate destination"},
            "CREDENTIAL_UNREADABLE"=>new[]{"Credential file cannot be read","The credential file is missing, unreadable or structurally invalid.","Check storage access and use the documented recovery procedure.","Read credential"},
            "SFTP_HOST_INVALID"=>new[]{"Invalid SFTP host","Enter a hostname or IP address without a URL, path or spaces.","Check the Host field.","Connect SFTP"},
            "SFTP_PORT_INVALID"=>new[]{"Invalid SFTP port","The port must be a whole number from 1 to 65535.","Check the port configured on the server.","Connect SFTP"},
            "SFTP_USER_INVALID"=>new[]{"Invalid SFTP username","The dedicated account name is missing or malformed.","Check the Username field.","Connect SFTP"},
            "SFTP_FINGERPRINT_INVALID"=>new[]{"Invalid server fingerprint","The fingerprint must use SHA256 format.","Compare it with the fingerprint on the server.","Connect SFTP"},
            "SFTP_DIRECTORY_INVALID"=>new[]{"Invalid SFTP folder","Use an absolute server folder without symbolic links.","Choose a folder for the dedicated account.","Connect SFTP"},
            "SFTP_DIRECTORY_NOT_EMPTY"=>new[]{"SFTP folder is occupied","Existing files have been kept.","Choose an empty server folder.","Connect SFTP"},
            "SFTP_PROFILE_NOT_OWNED"=>new[]{"Server copy could not be matched","The server copy could not be verified as belonging to this profile.","Use its original configuration or choose an empty folder.","Connect SFTP"},
            "SFTP_LEASE_RELEASE_UNCONFIRMED"=>new[]{"SFTP lock release unconfirmed","The connection ended before WalletVault confirmed release of its server lock.","Check the connection. Ask WalletVault to inspect a stale lock only after other sessions have closed.","Lock"},
            "SFTP_STALE_LOCK_CLEARED"=>new[]{"Stale SFTP lock moved aside","The saved profile remains on the server.","Select Unlock to reconnect.","Recover SFTP session"},
            "SFTP_SESSION_IN_USE"=>new[]{"SFTP profile already in use","Another session may own the server lock.","Close the other session. If it ended unexpectedly, use Clear stale lock in the locked Settings recovery section after checking that no other session is active.","Connect SFTP"},
            "SFTP_ROOT_NOT_ALLOWED"=>new[]{"Root account is not allowed","WalletVault requires a dedicated SFTP account.","Use Server setup instructions to create a restricted non-root account.","Check account"},
            "SFTP_AUTH_FAILED"=>new[]{"SFTP login failed","The server rejected the account authentication.","Check the dedicated account and its password or SSH key.","Authenticate server"},
            "SFTP_HYBRID_REQUIRED"=>new[]{"Hybrid SFTP exchange required","The server did not negotiate hybrid key exchange.","Enable a hybrid algorithm on the server or allow classical exchange for its verified identity.","Connect SFTP"},
            "SFTP_HOSTKEY_MISMATCH"=>new[]{"Server identity changed","The server key does not match the pinned identity.","Stop and verify the fingerprint through a trusted server console.","Verify server identity"},
            "SFTP_UNREACHABLE"=>new[]{"Server not reachable","A connection to the selected server could not be established.","Check the server address, port and availability.","Connect to server"},
            "SFTP_PERMISSION_DENIED"=>new[]{"SFTP permission denied","The server refused access to the selected folder.","Check permissions for the dedicated SFTP account.","Access remote folder"},
            "SFTP_DISK_FULL"=>new[]{"Server disk is full","The server reported insufficient free storage.","Free server space, retain your local archive and retry.","Upload archive"},
            "LOCAL_PROFILE_DESTINATION_IN_USE"=>new[]{"Local folder already in use","WalletVault kept the existing files.","Choose a new or empty folder.","Select local destination"},
            "SFTP_DIRECTORY_MISSING"=>new[]{"SFTP directory not found","The selected directory does not exist on the server.","Check the directory for the dedicated account.","Open directory"},
            "SFTP_PASSWORD_REQUIRED"=>new[]{"SFTP password required","The backup account password is empty.","Enter the backup account password or select SSH key authentication.","Authenticate server"},
            "SFTP_TIMEOUT"=>new[]{"SFTP request timed out","The server did not respond in time.","Check server connectivity and retry.","Contact server"},
            "SFTP_STAGE_CLEANUP_PENDING"=>new[]{"Upload cleanup pending","An incomplete encrypted temporary upload may remain on the backup server.","Check the backup directory before retrying.","Clean up upload"},
            "SFTP_UPLOAD_UNCONFIRMED"=>new[]{"Upload confirmation was interrupted","The final archive could not be verified before the connection ended.","Check the backup directory before retrying.","Verify upload"},
            "SFTP_SESSION_INTERRUPTED"=>new[]{"SFTP session interrupted","The connection ended during the upload.","Check the SFTP service. The encrypted archive was retained locally.","Upload archive"},
            "MONERO_NODE_SYNCING"=>new[]{"Monero node is syncing","The local node is downloading and validating the chain.","Wallet scanning starts after the node is synchronized.","Sync node"},
            MoneroNode.StartRequiresAttention=>new[]{"Monero needs a first start","Windows may ask about network access for the local node.","Open Status → Monero node and choose Start node while the screen is active.","Start node"},
            "MONERO_PORT_IN_USE"=>new[]{"Monero node could not start","A managed loopback port is already in use.","Check ports 18089 and 18090, then refresh Monero balances.","Start node"},
            "MONERO_BINARY_INVALID"=>new[]{"Monero executable is missing or invalid","The bundled Monero executable could not be verified.","Extract the complete WalletVault package and start it again.","Start node"},
            "MONERO_OFFLINE_NETWORK_ACTIVE"=>new[]{"Offline signing PC is connected","A network adapter is still active on this PC.","Disconnect Ethernet, Wi-Fi and VPN, then select Prepare offline PC again.","Check network"},
            "MONERO_OFFLINE_LOCAL_REQUIRED"=>new[]{"Offline signing needs a Local profile","The selected profile relies on an SFTP connection.","Open the matching Local profile on your offline signing PC.","Check profile"},
            "MONERO_VIEW_STATE_INVALID"=>new[]{"Monero view state could not be read","The protected view data is unreadable or belongs to another wallet.","Use the protected backup for this wallet before preparing the offline PC again.","Check Monero view"},
            "MONERO_EXCHANGE_STATUS_UNREADABLE"=>new[]{"Saved Monero sessions could not be read","Some or all protected exchange sessions could not be read. Saved files were kept.","Reload saved sessions, resume a readable session, or start a new session.","Read exchange sessions"},
            "PROVIDER_NOT_CONFIGURED"=>new[]{"Provider is disabled","No saved active provider is available for this network.","Open Networks & providers and save a connection, then retry.","Test provider"},
            "RPC_UNAVAILABLE"=>new[]{"Network provider unavailable","The network provider did not complete the request.","Retry later or review Networks & providers.","Read network"},
            "RPC_RATE_LIMITED"=>new[]{"Provider rate limit reached","The network provider refused the request because its rate limit was reached (HTTP 429).","Wait before retrying or check your provider plan.","Read network"},
            "RPC_ACCESS_DENIED"=>new[]{"Provider rejected access","The network provider refused access (HTTP 401 or 403).","Check the selected provider's credentials and account restrictions.","Read network"},
            "RPC_RESPONSE_TOO_LARGE"=>new[]{"Network provider response was too large","WalletVault could not safely read the provider response.","Try again later or choose another provider in Networks & providers.","Read network"},
            "APPROVAL_EXPIRED"=>new[]{"Phone approval expired","The approval session has expired.","Start a new request and approve it on the paired phone.","Check approval"},
            "REQUEST_TIMED_OUT"=>new[]{"Action timed out","The action did not finish within its allowed time.","Review the current status before starting the action again.","Wait for result"},
            "APPROVAL_REJECTED"=>new[]{"Phone approval was not accepted","The response could not authenticate this approval session.","Start a fresh request and use its new phone response.","Check approval"},
            "IMPORT_PRIVATE_KEY_INVALID"=>new[]{"Private key field could not be validated","The private key does not match the selected network's format.","Check the Private key or recovery words field and try again.","Validate private key"},
            "IMPORT_RECOVERY_WORDS_INVALID"=>new[]{"Recovery words field could not be validated","The recovery words are invalid for the selected key source.","Check the Private key or recovery words field and the selected recovery format.","Validate recovery words"},
            "IMPORT_ASSET_INVALID"=>new[]{"Asset fields could not be validated","The asset, contract / mint, or decimal places do not match the selected network.","Check the selected asset and its fields.","Validate asset"},
            "STANDARD_DEADLINES_RECALCULATED"=>new[]{"Standard deadlines recalculated after update","Existing waiting periods were restarted when WalletVault first saved the protected clock.","Open Security to review the recalculated deadlines before approving a payment or protection change.","Update safeguard deadlines"},
            "PC_FACTOR_REJECTED"=>new[]{"Second factor was rejected","The approval did not match a current code or registered security key.","Wait for any retry delay and use a fresh code or registered key.",""},
            "PC_FACTOR_WAIT"=>new[]{"Second factor on hold","Too many rejected approvals temporarily stopped new attempts.","Wait and then approve with a fresh code.",""},
            "PC_CLOCK_CHANGED"=>new[]{"PC clock changed","Windows time changed unexpectedly. Waiting periods and limits are still in effect.","Correct the Windows date and time.",""},
            "TPM_UNAVAILABLE"=>new[]{"Native TPM 2.0 is unavailable","The required native TPM protection is not available.","Use a Windows PC with a usable TPM 2.0. There is no software fallback.","Check TPM"},
            "TPM_RECORD_BINDING_MISMATCH"=>new[]{"TPM storage key does not match this record","The existing record could not be matched to the Windows TPM storage key.","Preserve this profile and its full archive. Review the recovery options before attempting another approval.","Check TPM binding"},
            "TPM_RECORD_CREDENTIAL_MISMATCH" or "TPM_PHONE_BINDING_MISMATCH"=>new[]{"Wallet record does not match the current profile","The stored record does not match the profile credential or paired-phone protection.","Preserve the current profile and its independent full backup before recovery.","Check record binding"},
            "TPM_DA_BUDGET_UNAVAILABLE" or "TPM_LOCKED_OUT"=>new[]{"TPM approval is temporarily blocked","Windows TPM anti-guessing protection is limiting attempts.","Allow Windows TPM recovery. Avoid repeated verification attempts.","Check TPM limits"},
            "PHONE_FACTOR_MISMATCH"=>new[]{"Paired phone does not match the record","The stored phone binding does not match this profile. No TPM approval was submitted.","Use Re-bind records to repair native TPM protection over USB.","Check phone binding"},
            "PHONE_PROFILE_MISMATCH"=>new[]{"Phone pairing needs recovery","This phone is not paired with this profile.","Open Security → Change phone with the recovery phrase and its original PIN.","Change phone"},
            "TPM_REBIND_REQUIRED"=>new[]{"Restored TPM record needs re-binding","This record was restored before native TPM seal verification. No TPM approval was submitted.","Use Re-bind records to repair native TPM protection over USB.","Check record binding"},
            "TPM_AUTH_REJECTED"=>new[]{"TPM rejected the phone approval","The TPM rejected the record authorization and the session ended.","Review TPM status before making another attempt.","Check TPM approval"},
            "VERIFY_RESPONSE_INVALID"=>new[]{"Verification response is invalid","The phone response did not match the expected verification format. No TPM authorization was attempted.","Check the phone connection and start a fresh request after reviewing the record binding.","Check response"},
            "TPM_RECORD_INVALID" or "TPM_OPERATION_FAILED"=>new[]{"TPM verification did not complete","The TPM record or operation failed validation.","Keep the current profile and review recovery options before retrying.","Check TPM"},
            "ADDRESS_INVALID"=>new[]{"Recipient address is invalid","The address does not satisfy the selected network format.","Verify the complete address and selected network.","Check recipient"},
            "ADDRESS_CHECKSUM_INVALID"=>new[]{"Address checksum does not match","The mixed-case address checksum is invalid.","Copy and independently verify the original recipient address.","Check recipient"},
            "BROADCAST_UNCERTAIN"=>new[]{"Payment submission is unconfirmed","The broadcast outcome could not be confirmed.","Check the original transaction ID and on-chain status before retrying.","Broadcast transaction"},
            "USER_CANCELLED"=>new[]{"Action cancelled","The user cancelled this action.","Start a new action when ready.","Cancelled"},
            "OPERATION_INTERRUPTED"=>new[]{"Action was interrupted","The previous app session ended before a result was confirmed.","Review the relevant operation before starting it again.","Interrupted"},
            "OPERATION_STARTED"=>new[]{"Action started","The action is running.","View its progress.","Start"},
            "OPERATION_COMPLETED"=>new[]{"Action completed","The action reported completion.","Review its result.","Complete"},
            "OPERATION_WARNING"=>new[]{"Action needs attention","The action reported a warning.","Review its details before continuing.","Review"},
            "OPERATION_INFO"=>new[]{"Activity updated","An informational activity update was recorded.","Review the current status.","Status"},
            "PROFILE_LOCKED"=>new[]{"Profile locked","The application privacy lock is active.","Unlock to view personal activity details.","Lock"},
            "PROFILE_UNLOCKED"=>new[]{"Profile unlocked","The PC password was accepted.","Continue with the desired action.","Unlock"},
            "APP_STARTED"=>new[]{"WalletVault started","The app session started.","Review the current subsystem status.","Start app"},
            "APP_EXITED"=>new[]{"WalletVault exited","The app session ended.","Reopen WalletVault when needed.","Exit app"},
            "APPROVAL_PENDING"=>new[]{"Phone approval pending","An action is waiting for paired-phone approval.","Review and approve the action on the paired phone.","Await approval"},
            "APPROVAL_ACCEPTED"=>new[]{"Phone approval accepted","The paired-phone response was authenticated.","Continue the protected action where requested.","Check approval"},
            "SETTINGS_CHANGED"=>new[]{"Settings saved","The settings change was acknowledged.","Review the current settings if needed.","Save settings"},
            "BACKUP_VERIFIED"=>new[]{"Backup upload verified","The uploaded encrypted archive was read back and verified.","Retain an independent recovery copy.","Verify upload"},
            "CLIPBOARD_COPIED"=>new[]{"Public address copied","A public address was copied with a timed clear.","Independently verify the recipient before sending.","Copy public address"},
            "PROFILE_SAVED"=>new[]{"Profile saved","","","Save profile"},
            "PROFILE_SAVE_PARTIAL"=>new[]{"Profile saved with a storage warning","The SFTP upload was verified, but a follow-up storage step failed.","Review the save details.","Save profile"},
            "PROFILE_SAVE_CONNECTION"=>new[]{"Storage connection interrupted","The connection ended before storage could acknowledge the save.","Reconnect and check the profile before trying again.","Save profile"},
            "PROFILE_SAVE_PERMISSION"=>new[]{"Storage access denied","The profile folder did not allow the attempted write.","Check folder permissions before trying again.","Save profile"},
            "PROFILE_SAVE_FOLDER"=>new[]{"Profile folder not found","The destination folder or file could not be found.","Check the configured storage location.","Save profile"},
            "PROFILE_SAVE_SPACE"=>new[]{"Not enough storage space","The destination reported insufficient free space.","Free space and check the profile before trying again.","Save profile"},
            "PROFILE_SAVE_TIMEOUT"=>new[]{"Storage save interrupted","The save timed out or was cancelled before it could be confirmed.","Check the profile before trying again.","Save profile"},
            "PROFILE_SAVE_UNCONFIRMED"=>new[]{"Profile save unconfirmed","Storage did not confirm the requested save.","Check the profile and storage connection before trying again.","Save profile"},
            "STORAGE_UNAVAILABLE"=>new[]{"Storage operation failed","Storage could not complete the requested operation.","Check available space, permissions and storage connection.","Access storage"},
            "DOCUMENT_INVALID_JSON"=>new[]{"Document is invalid","The document could not be read in the expected format.","Choose a compatible document and try again.","Read document"},
            "INVALID_INPUT"=>new[]{"Action input was rejected","The supplied fields did not satisfy this operation's requirements.","Review the fields and retry.","Validate input"},
            "PHONE_REQUIRED"=>new[]{"Phone approval is required","This action requires the authenticated paired phone.","Connect or use the paired phone to approve the action.","Check phone"},
            "PHONE_NOT_PROVISIONED"=>new[]{"Phone setup required","The connected phone has no saved WalletVault setup.","Use Security → Change phone for an existing profile, or pair a phone with a new profile.","Check phone"},
            "PHONE_APPROVAL_INTERRUPTED"=>new[]{"Phone approval interrupted","The USB approval ended before a response was accepted.","Press Start USB setup on the phone. For an active payment, select Retry approval in Windows.","Check phone"},
            "PHONE_DISCONNECTED"=>new[]{"Phone disconnected","The phone was disconnected during USB approval.","Reconnect in File transfer mode and press Retry.","Check phone"},
            "RECOVERY_CREDENTIALS_MISMATCH"=>new[]{"Recovery credentials do not match","The recovery phrase and its original WalletVault PIN do not match this profile.","Start a new recovery request and verify the matching phrase and PIN.","Check recovery credentials"},
            "PHONE_PIN_NOT_ACCEPTED"=>new[]{"Phone PIN was not accepted","The phone rejected the approval after the WalletVault PIN was entered.","Start a new request and use the current WalletVault PIN on the phone.","Retry approval"},
            "RECOVERY_PHRASE_INVALID"=>new[]{"Recovery phrase is invalid","The 24-word phrase contains invalid words or has an invalid checksum.","Verify the words and their order.","Check phrase"},
            "RECOVERY_PHRASE_MISMATCH"=>new[]{"Recovery phrase does not match","The phrase does not match the one enrolled for this profile.","Use this profile's enrolled recovery phrase.","Check phrase"},
            "RECORD_INTEGRITY_FAILED"=>new[]{"Wallet record failed its integrity check","WalletVault could not authenticate the stored record.","Preserve the current profile and use a verified full recovery archive.","Check record"},
            "RECORD_ADDRESS_DUPLICATE"=>new[]{"This address is already in WalletVault","The profile already has a key for this asset and address.","Use the existing record for this asset.","Check address"},
            "RECIPIENT_BURN_ADDRESS"=>new[]{"Recognized burn address","The destination is a recognized burn address.","Check the recipient address through an independent channel.","Check recipient"},
            "BACKUP_CONTENT_DAMAGED"=>new[]{"Backup file is damaged","WalletVault could not authenticate the archive contents.","Select another verified full backup.","Check backup"},
            "SIGNER_HARDENING_FAILED"=>new[]{"Signer protection could not start","The protected operation could not initialize its process safeguards.","Restart WalletVault and check the installation.","Start protected operation"},
            _=>null
        };
        if(result==null)return new("UNKNOWN_"+source.ToUpperInvariant(),"Action failed","The action did not return a recognized safe result.","Export redacted details and provide them to support.","Unknown",false,source,"No success was confirmed.");
        return new(code,result[0],result[1],result[2],result[3],!code.StartsWith("TPM_",StringComparison.Ordinal) && code is not ("SFTP_HOSTKEY_MISMATCH" or "RESTORE_PROFILE_NOT_EMPTY" or "BACKUP_UNSUPPORTED_VERSION"),source,"No profile changes are implied by this status.");
    }
    public static ActivityError FromFailure(string action,string legacyMessage)
    {
        string text=legacyMessage.Length<=8192?legacyMessage:"";
        bool Has(string s)=>text.Contains(s,StringComparison.OrdinalIgnoreCase);
        if(action=="check_backup")return FromCode(Has("NotFound")?"FILE_NOT_FOUND":Has("unsupported format version")?"BACKUP_UNSUPPORTED_VERSION":Has("Unsupported full WalletVault backup")?"BACKUP_NOT_WALLETVAULT":Has("document")?"BACKUP_INVALID_JSON":"BACKUP_INVALID_STRUCTURE","cli");
        if(Has("PC password")||Has("vault credential"))return FromCode("PASSWORD_NOT_ACCEPTED");
        if(Has("full recovery requires an empty")||Has("profile is not empty"))return FromCode("RESTORE_PROFILE_NOT_EMPTY");
        if(Has("fingerprint")&&(Has("mismatch")||Has("changed")))return FromCode("SFTP_HOSTKEY_MISMATCH","sftp");
        if(Has("root")&&Has("account"))return FromCode("SFTP_ROOT_NOT_ALLOWED","sftp");
        if(Has("SFTP authentication")||Has("Permission denied (publickey")||Has("SftpAuthenticationException"))return FromCode("SFTP_AUTH_FAILED","sftp");
        if(Has("disk full")||Has("no space left")||Has("quota exceeded"))return FromCode("SFTP_DISK_FULL","sftp");
        if(Has("permission denied"))return FromCode("SFTP_PERMISSION_DENIED","sftp");
        if(Has("TPM")&&(Has("not available")||Has("requires Windows")||Has("unavailable")))return FromCode("TPM_UNAVAILABLE","tpm");
        if(Has("checksum"))return FromCode("ADDRESS_CHECKSUM_INVALID","cli");
        if(Has("address"))return FromCode("ADDRESS_INVALID","cli");
        if(Has("expired"))return FromCode("APPROVAL_EXPIRED","cli");
        if(Has("Authentication failed")||Has("phone response")||Has("TPM authorization"))return FromCode("APPROVAL_REJECTED","tpm");
        if(action=="broadcast_transfer"&&Has("submission"))return FromCode("BROADCAST_UNCERTAIN","rpc");
        if(Has("provider response too large"))return FromCode("RPC_RESPONSE_TOO_LARGE","rpc");
        if(Has("provider rate limit reached"))return FromCode("RPC_RATE_LIMITED","rpc");
        if(Has("provider rejected access"))return FromCode("RPC_ACCESS_DENIED","rpc");
        if(Has("Network request failed")||Has("provider"))return FromCode("RPC_UNAVAILABLE","rpc");
        return FromCode("UNKNOWN_APP");
    }
}

internal sealed record ActivityStep(string Name,ActivityOutcome State,TimeSpan Duration)
{
    internal ActivityStage? Stage {get;init;}
}
internal sealed class ActivityReference
{
    private ActivityReference(string kind,string value){Kind=kind;Value=value;}
    public string Kind {get;}
    internal string Value {get;}
    internal static ActivityReference FromFilePath(string path){if(!Path.IsPathFullyQualified(path)||path.Length>4096||path.Any(char.IsControl))throw new ArgumentException("Use an absolute file path.");return new("file",path);}
    internal static ActivityReference FromHost(string host){if(host.Length is <1 or >253||host.Any(c=>!(char.IsAsciiLetterOrDigit(c)||c is '.' or '-' or ':' or '[' or ']')))throw new ArgumentException("Use a host name without credentials.");return new("host",host);}
    internal static ActivityReference FromPublicWallet(string label,string address){if(label.Length>80||label.Any(char.IsControl)||address.Length is <20 or >200||address.Any(c=>!char.IsAsciiLetterOrDigit(c)))throw new ArgumentException("Use public wallet metadata only.");return new("wallet",label+" · "+address);}
    // Only a trusted encrypted-profile adapter may restore these personal
    // references. Every kind passes the same validation as a new RAM reference.
    internal static ActivityReference Rehydrate(string kind,string value)
    {
        if(kind=="file")return FromFilePath(value);
        if(kind=="host")return FromHost(value);
        if(kind=="wallet"){
            int separator=value.LastIndexOf(" · ",StringComparison.Ordinal);
            if(separator>=0)return FromPublicWallet(value[..separator],value[(separator+3)..]);
        }
        throw new ArgumentException("Unsupported personal reference kind or value.");
    }
    public override string ToString()=>"[personal reference]";
}
internal sealed class ActivityItem : INotifyPropertyChanged
{
    internal ActivityItem(Guid id,string action,string name,DateTimeOffset started){Id=id;Action=action;displayName=name;Started=started;}
    public Guid Id {get;}
    public string Action {get;}
    public string Operation=>Action;
    private readonly string displayName;
    public string Name => Action.StartsWith("rpc_", StringComparison.Ordinal) ? State switch
    {
        ActivityOutcome.Running => displayName.Replace(" unavailable", " retry", StringComparison.Ordinal),
        ActivityOutcome.Completed => displayName.Replace(" unavailable", " available", StringComparison.Ordinal),
        _ => displayName
    } : displayName;
    public string Title=>Name;
    public ActivityOutcome State {get;internal set;}=ActivityOutcome.Running;
    public ActivityOutcome Outcome=>State;
    public DateTimeOffset Started {get;internal set;}
    public DateTimeOffset? Finished {get;internal set;}
    public TimeSpan Duration=>(Finished??DateTimeOffset.UtcNow)-Started;
    public ActivityError? Error {get;internal set;}
    public ObservableCollection<ActivityStep> Steps {get;}=[];
    public double? Progress {get;internal set;}
    public double? Percentage=>Progress;
    public string ProgressText {get;internal set;}="";
    internal ActivityReference? Reference {get;set;}
    internal IncomingPaymentDetails? Payment {get;set;}
    internal ProfileSaveSummary? ProfileSave {get;set;}
    internal byte[]? ProtectedFolder {get;set;}
    public string Subject=>Reference?.Value??""; // RAM only; never written to the plain journal.
    public bool Seen {get;internal set;}
    internal bool RestoredFromJournal {get;set;}
    internal bool IsNewSessionFailure => State == ActivityOutcome.Failed && !Seen && !Resolved && !Cleared && !RestoredFromJournal;
    public int RepeatCount {get;internal set;}=1;
    internal bool Resolved {get;set;}
    internal bool Cleared {get;set;}
    internal bool CanClear => !Cleared && State != ActivityOutcome.Running;
    public event PropertyChangedEventHandler? PropertyChanged;
    internal void Notify()=>PropertyChanged?.Invoke(this,new PropertyChangedEventArgs(null));
}
internal sealed record IncomingPaymentDetails(string WalletId,string RowProof,string Amount,string Asset,string Network,long Timestamp,long Confirmations);
internal sealed record SafeLogLine(DateTimeOffset Time,string Level,string Source,string Message,Guid? OperationId,string Code,int? Attempt,int? HResult=null)
{
    public ProfileSaveSummary? ProfileSave {get;init;}
    public byte[]? ProtectedFolder {get;init;}
    internal string HResultText=>HResult is {} code?$" HRESULT=0x{code:X8}":"";
    internal static int? SafeHResult(string code,int? value)=>code=="WINDOWS_TOAST_UNAVAILABLE"&&value<0?value:null;
}

internal sealed class ActivityHub : IDisposable
{
    private static readonly Dictionary<string,string> Names=new(StringComparer.Ordinal){
        ["pair_qr_hybrid"]="Pair phone using QR",["check_tpm_binding"]="Check TPM record binding",["rebind_tpm_records"]="Re-bind TPM records",
        ["move_profile_local"]="Move profile to this PC",["move_profile_sftp"]="Move profile to SFTP",
        ["profile_save"]="Save profile",["sftp_runtime_save"]="Save SFTP operation state",["sftp_test"]="Test SFTP connection",["configure_pc_protection"]="Update protection",["update_record"]="Edit record",["delete_record"]="Delete key",
        ["prepare_offline_monero_pc"]="Prepare offline PC",
        ["estimate_fee"]="Estimate network fee",
        ["activity_popout"]="Pop out Activity",
        ["rpc_bitcoin"]="Bitcoin RPC unavailable",["rpc_ethereum"]="Ethereum RPC unavailable",["rpc_base"]="Base RPC unavailable",
        ["rpc_arbitrum"]="Arbitrum RPC unavailable",["rpc_solana"]="Solana RPC unavailable",["rpc_tron"]="Tron RPC unavailable",["rpc_monero"]="Monero RPC unavailable",
        ["standard_deadlines"]="Update Standard waiting periods",["check_backup"]="Check backup structure",["audit_backup"]="Test backup recovery",["backup_full"]="Create full backup",["restore_full"]="Restore full backup",["check_pairing_type"]="Change phone pairing type",["phone_maintenance"]="Change phone PIN",["sign_transfer"]="Sign payment",["broadcast_transfer"]="Submit payment",["change_vault_password"]="Change PC password",["storage_password_check"]="Check PC password",["unlock"]="Unlock WalletVault",["pair"]="Pair phone",["setup_phone"]="Set up phone",["enable_tpm"]="Set up TPM",["create"]="Import key",["create_offline"]="Create key",["verify"]="Verify key",["verify_batch"]="Verify wallet addresses",["export"]="Export key",["save_recipient"]="Save recipient",["delete_recipient"]="Delete recipient",["address_history"]="Load transaction history",["balance"]="Check balance",["monero_node_sync"]="Monero node sync",["monero_refresh"]="Monero wallet scan",["probe_provider"]="Test provider",["monero_cross_pc"]="Monero offline exchange",["app_reset"]="Reset application",["status"]="Read profile",["prepare_transfer"]="Prepare payment",["prepare_offline_transfer"]="Prepare offline payment",["inspect_offline_transfer"]="Inspect payment file",["operation"]="Action",["app_start"]="Start WalletVault",["app_exit"]="Exit WalletVault",["lock"]="Lock WalletVault",["backup_upload"]="Upload encrypted backup",["sftp_connect"]="Connect SFTP",["sftp_hostkey"]="Verify server identity",["settings_change"]="Change settings",["replace_phone"]="Replace paired phone",["monero_wallet_scan"]="Monero wallet scan",["transfer_finalized"]="Confirm payment",["transaction_received"]="Incoming payment detected",["public_address_copy"]="Copy public address",["activity_export"]="Export redacted activity",["activity_copy"]="Copy redacted activity",["set_pc_password"]="Set PC password",["backup_readiness"]="Check backup readiness",["prepare_recovery"]="Prepare recovery",["rotate_pc"]="Rotate PC protection",["migrate_pc"]="Migrate PC protection",["recover_pending"]="Recover pending PC protection"
    };
    private readonly SynchronizationContext? context;
    private readonly int ownerThreadId;
    private readonly Func<DateTimeOffset> clock;
    private readonly ActivityJournal? journal;
    private readonly Channel<Action> writes=Channel.CreateBounded<Action>(new BoundedChannelOptions(128){SingleReader=true,FullMode=BoundedChannelFullMode.Wait});
    private readonly Task worker;
    private bool disposed;
    public ObservableCollection<ActivityItem> Items {get;}=[];
    public ObservableCollection<SafeLogLine> Logs {get;}=[];
    public int FailureCount=>Items.Count(i=>!i.Cleared&&!i.Resolved&&i.State==ActivityOutcome.Failed);
    public int UnseenFailureCount=>Items.Count(i=>i.IsNewSessionFailure);
    public bool LoggingAvailable {get;private set;}=true;
    // Optional trusted adapter: it must encrypt these RAM-only personal fields
    // into the current unlocked profile. The plain journal never invokes it.
    public Action<Guid,ActivityReference>? PersonalReferencePersistence {get;set;}
    public event EventHandler? Changed;
    public ActivityHub(string? directory=null,Func<DateTimeOffset>? clock=null,long maxLogBytes=10*1024*1024)
    {
        context=SynchronizationContext.Current;ownerThreadId=Environment.CurrentManagedThreadId;this.clock=clock??(()=>DateTimeOffset.UtcNow);
        if(directory!=null){try{journal=new ActivityJournal(directory,maxLogBytes,this.clock);foreach(var item in journal.ReadActivities().Where(item=>item.Action!="sftp_runtime_save"))Items.Add(item);foreach(var line in journal.ReadLogs().TakeLast(10000))Logs.Add(line);}catch(Exception e)when(e is IOException or UnauthorizedAccessException or JsonException){LoggingAvailable=false;}}
        worker=Task.Run(async()=>{await foreach(var write in writes.Reader.ReadAllAsync()){try{write();}catch(Exception e)when(e is IOException or UnauthorizedAccessException or JsonException){LoggingAvailable=false;}}});
        Prune();Save();
    }
    public static string OperationName(string action)=>Names.TryGetValue(action,out var name)?name:"Action";
    internal static string? StageName(ActivityStage stage)=>stage switch{ActivityStage.OpenFile=>"Open file",ActivityStage.InspectBackup=>"Inspect backup",ActivityStage.CreateArchive=>"Create archive",ActivityStage.UploadAndVerify=>"Upload and verify",ActivityStage.PhoneApproval=>"Phone approval",_=>null};
    internal static string SafeAction(string action)=>action!=null&&Names.ContainsKey(action)?action:"operation";
    private void OnUi(Action action){if(context!=null&&Environment.CurrentManagedThreadId!=ownerThreadId)context.Post(_=>action(),null);else action();}
    public Guid Start(string action)
    {
        var id=Guid.NewGuid();var safe=SafeAction(action);var started=clock();
        OnUi(()=>{Items.Insert(0,new(id,safe,OperationName(safe),started));LogCode("OPERATION_STARTED","app",id);Prune();Save();Changed?.Invoke(this,EventArgs.Empty);});return id;
    }
    public void Finish(Guid id,ActivityOutcome outcome,ActivityError? error=null,int? attempt=null)
    {
        OnUi(()=>{var item=Items.FirstOrDefault(i=>i.Id==id);if(item==null||item.State!=ActivityOutcome.Running)return;
            if(outcome==ActivityOutcome.Failed && error?.Code is ("PHONE_PROFILE_MISMATCH" or "PHONE_NOT_PROVISIONED" or "TPM_REBIND_REQUIRED"))
            {
                var prior=Items.FirstOrDefault(other=>other.Id!=id&&!other.Resolved&&!other.Cleared&&
                    other.Action==item.Action&&other.State==ActivityOutcome.Failed&&other.Error?.Code==error.Code);
                if(prior!=null)
                {
                    prior.Finished=clock();prior.RepeatCount=Math.Min(1_000_000,prior.RepeatCount+1);prior.Seen=false;
                    prior.RestoredFromJournal=false;
                    prior.Notify();Items.Remove(item);Save();Changed?.Invoke(this,EventArgs.Empty);return;
                }
            }
            item.State=outcome;item.Finished=clock();item.Error=error==null?null:ActivityError.FromCode(error.Code,error.Source);item.Progress=outcome==ActivityOutcome.Completed?100:item.Progress;
            var code=outcome switch{ActivityOutcome.Completed=>"OPERATION_COMPLETED",ActivityOutcome.Cancelled=>"USER_CANCELLED",ActivityOutcome.Info=>error?.Code??"OPERATION_INFO",ActivityOutcome.Warning=>error?.Code??"OPERATION_WARNING",_=>error?.Code??"UNKNOWN_APP"};
            var safe=ActivityError.FromCode(code,error?.Source??"app");item.Notify();LogCode(safe.Code,safe.Source,id,attempt);Save();Changed?.Invoke(this,EventArgs.Empty);});
    }
    public void Progress(Guid id,long current,long total,string safePhase)
    {
        OnUi(()=>{var item=Items.FirstOrDefault(i=>i.Id==id);if(item==null||item.State!=ActivityOutcome.Running)return;
            item.Progress=total>0?Math.Clamp((double)Math.Max(0,current)/total*100,0,100):null;
            string phase=safePhase switch{"Syncing node" or "monero_node_sync"=>"Syncing node","Scanning" or "monero_refresh"=>"Scanning","Upload" or "upload"=>"Uploading","Read back" or "readback"=>"Verifying upload",_=>"Working"};
            item.ProgressText=item.Progress is {} percent?$"{phase} {percent:0.#}%":phase;item.Notify();Changed?.Invoke(this,EventArgs.Empty);});
    }
    public void MarkSeen(Guid id){OnUi(()=>{var item=Items.FirstOrDefault(i=>i.Id==id);if(item==null)return;item.Seen=true;item.Notify();Save();Changed?.Invoke(this,EventArgs.Empty);});}
    public Guid RecordProviderFailure(string network,Guid? activeFailure,string code="RPC_UNAVAILABLE")
    {
        string action=SafeAction("rpc_"+network);
        if(!action.StartsWith("rpc_",StringComparison.Ordinal))throw new ArgumentException("Unknown network.",nameof(network));
        var existing=Items.FirstOrDefault(i=>i.Id==activeFailure&&!i.Cleared&&!i.Resolved&&i.Action==action&&i.State==ActivityOutcome.Failed);
        var error=ActivityError.FromCode(ActivityError.IsProviderFailure(code)?code:"RPC_UNAVAILABLE","rpc");
        if(existing==null)
        {
            var now=clock();
            var item=new ActivityItem(Guid.NewGuid(),action,OperationName(action),now){State=ActivityOutcome.Failed,Finished=now,Error=error};
            Items.Insert(0,item);LogCode(error.Code,error.Source,item.Id);Prune();Save();Changed?.Invoke(this,EventArgs.Empty);return item.Id;
        }
        if(existing.Error?.Code!=error.Code||existing.RestoredFromJournal)
        {
            existing.Error=error;
            existing.Seen=false;
            existing.RestoredFromJournal=false;
            LogCode(error.Code,error.Source,existing.Id);
        }
        existing.RepeatCount=Math.Min(1_000_000,existing.RepeatCount+1);
        existing.Finished=clock();existing.Notify();Save();Changed?.Invoke(this,EventArgs.Empty);return existing.Id;
    }
    internal bool RepeatHistoryNotice(Guid id)
    {
        var item = Items.FirstOrDefault(i => i.Id == id && i.Action == "address_history"
            && i.State is ActivityOutcome.Info or ActivityOutcome.Warning && !i.Resolved && !i.Cleared);
        if (item == null) return false;
        item.RepeatCount = Math.Min(1_000_000, item.RepeatCount + 1);
        item.Finished = clock();
        item.Notify();
        Save();
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }
    internal bool BeginProviderRetry(Guid id)
    {
        var item = Items.FirstOrDefault(i => i.Id == id && !i.Cleared && i.State == ActivityOutcome.Failed);
        if (item == null || !item.Action.StartsWith("rpc_", StringComparison.Ordinal)) return false;
        item.Started = clock();
        item.Finished = null;
        item.Resolved = false;
        item.Error = null;
        item.RestoredFromJournal = false;
        item.Seen = true;
        item.State = ActivityOutcome.Running;
        item.ProgressText = "Retrying connection…";
        item.Notify();
        LogCode("OPERATION_STARTED", "rpc", id);
        Save();
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }
    internal void ResolvePhoneRecoveryFailures(bool verified) => OnUi(()=>
    {
        foreach(var item in Items.Where(item=>item.State==ActivityOutcome.Failed&&!item.Resolved &&
            (item.Error?.Code is "PHONE_PROFILE_MISMATCH" or "PHONE_NOT_PROVISIONED" or "TPM_REBIND_REQUIRED" ||
             (verified && item.Error?.Code is "PHONE_FACTOR_MISMATCH" or "TPM_AUTH_REJECTED"))))
        {
            item.Resolved=true;item.Seen=true;item.Notify();
        }
        Save();Changed?.Invoke(this,EventArgs.Empty);
    });

    internal void ResolveSftpLockFailures() => OnUi(()=>
    {
        var matches=Items.Where(item=>item.State==ActivityOutcome.Failed&&!item.Resolved&&
            (item.Action is "unlock" or "sftp_connect")&&item.Error?.Code=="SFTP_SESSION_IN_USE").ToArray();
        if(matches.Length==0)return;
        foreach(var item in matches){item.Resolved=true;item.Seen=true;item.Notify();}
        Save();Changed?.Invoke(this,EventArgs.Empty);
    });

    internal void ResolveStorageMoveFailures(string action) => OnUi(()=>
    {
        var matches=Items.Where(item=>item.Action==action&&item.State==ActivityOutcome.Failed&&!item.Resolved).ToArray();
        if(matches.Length==0)return;
        foreach(var item in matches){item.Resolved=true;item.Seen=true;item.Notify();}
        Save();Changed?.Invoke(this,EventArgs.Empty);
    });

    internal void ResolveProviderFailure(Guid id)
    {
        var item=Items.FirstOrDefault(i=>i.Id==id);
        if(item==null)return;
        item.Resolved=true;
        item.Notify();Save();Changed?.Invoke(this,EventArgs.Empty);
    }
    internal void ClearNonRunning()=>OnUi(()=>
    {
        var cleared=Items.Where(i=>i.CanClear).ToArray();
        if(cleared.Length==0)return;
        foreach(var item in cleared){item.Cleared=true;item.Notify();}
        Save();Changed?.Invoke(this,EventArgs.Empty);
    });
    public void SetFileReference(Guid id,string path)=>SetReference(id,ActivityReference.FromFilePath(path));
    public void SetReference(Guid id,ActivityReference reference,IncomingPaymentDetails? payment=null,bool persist=true)
    {
        OnUi(()=>{
            var item=Items.FirstOrDefault(i=>i.Id==id);
            if(item==null)return;
            item.Reference=reference;
            if(payment!=null)item.Payment=payment;
            item.Notify();
            if(persist)PersonalReferencePersistence?.Invoke(id,reference);
            Changed?.Invoke(this,EventArgs.Empty);
        });
    }
    public void RecordStep(Guid id,string code,ActivityOutcome outcome,TimeSpan measuredDuration){if(measuredDuration<TimeSpan.Zero||measuredDuration>TimeSpan.FromDays(30))throw new ArgumentOutOfRangeException(nameof(measuredDuration));var safe=ActivityError.FromCode(code);OnUi(()=>{var item=Items.FirstOrDefault(i=>i.Id==id);if(item==null)return;item.Steps.Add(new(safe.Step,outcome,measuredDuration));item.Notify();Changed?.Invoke(this,EventArgs.Empty);});}
    public void RecordStage(Guid id,ActivityStage stage,ActivityOutcome outcome,TimeSpan measuredDuration)
    {
        if(measuredDuration<TimeSpan.Zero||measuredDuration>TimeSpan.FromDays(30))throw new ArgumentOutOfRangeException(nameof(measuredDuration));
        string name=StageName(stage)??throw new ArgumentOutOfRangeException(nameof(stage));
        if(!Enum.IsDefined(outcome))throw new ArgumentOutOfRangeException(nameof(outcome));
        OnUi(()=>{var item=Items.FirstOrDefault(i=>i.Id==id);if(item==null)return;item.Steps.Add(new(name,outcome,measuredDuration){Stage=stage});item.Notify();Save();Changed?.Invoke(this,EventArgs.Empty);});
    }
    public void LogCode(string code,string source="app",Guid? operationId=null,int? attempt=null,int? hresult=null)
    {
        var safe=ActivityError.FromCode(code,source);
        var level=safe.Code is "OPERATION_WARNING" or "OPERATION_INTERRUPTED" or "WINDOWS_NOTIFICATION_NOT_DELIVERED" or "WINDOWS_NOTIFICATION_SUPPRESSED" or "ACTIVITY_REFERENCES_LIMIT" or "SFTP_LEASE_RELEASE_UNCONFIRMED"?"WARN":safe.Code.StartsWith("OPERATION_",StringComparison.Ordinal)||safe.Code is "USER_CANCELLED" or "MONERO_NODE_SYNCING" or "PROFILE_LOCKED" or "PROFILE_UNLOCKED" or "APP_STARTED" or "APP_EXITED" or "APPROVAL_PENDING" or "APPROVAL_ACCEPTED" or "SETTINGS_CHANGED" or "BACKUP_VERIFIED" or "CLIPBOARD_COPIED" or "TRANSACTION_RECEIVED" or "EVM_HISTORY_LIMITED" or "SFTP_STALE_LOCK_CLEARED"?"INFO":"ERROR";
        if(safe.Code.StartsWith("WINDOWS_TOAST_",StringComparison.Ordinal))level=safe.Code=="WINDOWS_TOAST_UNAVAILABLE"?"WARN":"INFO";
        var line=new SafeLogLine(clock(),level,safe.Source,safe.Title,operationId,safe.Code,safe.Code=="PASSWORD_NOT_ACCEPTED"&&attempt is >0 and <=1000000?attempt:null,SafeLogLine.SafeHResult(safe.Code,hresult));
        OnUi(()=>{Logs.Add(line);while(Logs.Count>10000)Logs.RemoveAt(0);Enqueue(()=>journal?.Append(line));Changed?.Invoke(this,EventArgs.Empty);});
    }
    internal void RecordRecordFailure(Guid id,string action,ActivityError error)
    {
        OnUi(() =>
        {
            if(Items.Any(item=>item.Id==id))return;
            var now=clock();
            Items.Insert(0,new(id,SafeAction(action),OperationName(action),now)
            { State=ActivityOutcome.Failed, Finished=now, Error=ActivityError.FromCode(error.Code,error.Source) });
            LogCode(error.Code,error.Source,id);Prune();Save();Changed?.Invoke(this,EventArgs.Empty);
        });
    }

    internal void RecordProfileSave(ProfileSaveReceipt receipt)
    {
        var summary=receipt.Summary;
        var folder=receipt.ProtectFolder();
        OnUi(()=>
        {
            var state=summary.Failure!=null?ActivityOutcome.Failed:
                summary.CleanupFailed||summary.LocalBackupFailed?ActivityOutcome.Warning:ActivityOutcome.Completed;
            var id=receipt.OperationId??Guid.NewGuid();
            if(!receipt.Runtime)
            {
                const string action="profile_save";
                Items.Insert(0,new(id,action,OperationName(action),receipt.Time)
                {
                    State=state,Finished=receipt.Time,ProfileSave=summary,ProtectedFolder=folder,
                    Error=state==ActivityOutcome.Completed?null:ActivityError.FromCode(summary.Code,summary.Source)
                });
            }
            var line=new SafeLogLine(receipt.Time,state==ActivityOutcome.Failed?"ERROR":state==ActivityOutcome.Warning?"WARN":receipt.Runtime?"DEBUG":"INFO",
                summary.Source,summary.Text,id,summary.Code,null){ProfileSave=summary,ProtectedFolder=folder};
            Logs.Add(line);
            while(Logs.Count>10000)Logs.RemoveAt(0);
            Enqueue(()=>journal?.Append(line));
            if(!receipt.Runtime){Prune();Save();}
            Changed?.Invoke(this,EventArgs.Empty);
        });
    }
    public void LogValue(object value)=>throw new ArgumentException(value is ISensitiveValue?"Sensitive values cannot enter activity logs.":"Free-form values cannot enter activity logs. Use LogCode.");
    public void Prune(){OnUi(()=>{int before=Items.Count;var cutoff=clock().AddDays(-30);foreach(var item in Items.Where(i=>i.Started<cutoff).ToArray())Items.Remove(item);while(Items.Count>500)Items.RemoveAt(Items.Count-1);foreach(var line in Logs.Where(l=>l.Time<clock().AddDays(-14)).ToArray())Logs.Remove(line);if(before!=Items.Count)Save();});}
    private void Enqueue(Action action){if(journal!=null&&!disposed&&!writes.Writer.TryWrite(action))LoggingAvailable=false;}
    private void Save(){if(journal==null)return;var snapshot=Items.Select(i=>new ActivityJournal.Entry(i.Id,i.Action,i.Started,i.Finished,i.State,i.Error?.Code,i.Error?.Source,i.Seen,i.Steps.Where(s=>s.Stage.HasValue).TakeLast(64).Select(s=>new ActivityJournal.StageEntry(s.Stage!.Value,s.State,s.Duration)).ToArray(),i.RepeatCount,i.Resolved,i.Cleared,i.ProfileSave,i.ProtectedFolder)).ToArray();Enqueue(()=>journal.SaveActivities(snapshot));}
    public string SafeDetails(ActivityItem item){var e=item.Error==null?null:ActivityError.FromCode(item.Error.Code,item.Error.Source);return $"{OperationName(item.Action)}\nOperation: {item.Id}\nState: {item.State}\nStarted: {item.Started:O}\n"+(item.ProfileSave is {} save?save.Text+"\n":"")+(e is {}?$"{e.Code}: {e.Title}\n{e.Message}\nWhat to do: {e.Fix}\nStep: {e.Step}\nSource: {e.Source}":"");}
    private static SafeLogLine SafeExport(SafeLogLine line){var safe=ActivityError.FromCode(line.Code,line.Source);return line with{Code=safe.Code,Source=safe.Source,Message=line.ProfileSave?.Text??safe.Title,ProfileSave=null,ProtectedFolder=null,Level=line.Level is "DEBUG" or "INFO" or "WARN" or "ERROR"?line.Level:"INFO",Attempt=safe.Code=="PASSWORD_NOT_ACCEPTED"&&line.Attempt is >0 and <=1000000?line.Attempt:null,HResult=SafeLogLine.SafeHResult(safe.Code,line.HResult)};}
    public string ExportRedacted(){var header=JsonSerializer.Serialize(new{type="WalletVaultRedactedActivity",version=typeof(ActivityHub).Assembly.GetName().Version?.ToString(),os=Environment.OSVersion.VersionString,time_zone=TimeZoneInfo.Local.Id});return header+"\n"+string.Join("\n",Logs.Select(l=>JsonSerializer.Serialize(SafeExport(l))));}
    private static string ExportTextHeader=>$"WalletVault redacted activity\nApp version: {typeof(ActivityHub).Assembly.GetName().Version}\nOS build: {Environment.OSVersion.VersionString}\nTime zone: {TimeZoneInfo.Local.Id}\n";
    public string ExportText()=>ExportSelectedText(Logs);
    public string ExportSelectedText(IEnumerable<SafeLogLine> selection)=>ExportTextHeader+string.Join("\n",selection.Select(SafeExport).Select(l=>$"{l.Time:O} {l.Level} [{l.Source}] {l.Code}: {l.Message} op={l.OperationId} attempt={l.Attempt}{l.HResultText}"));
    public async Task FlushAsync(){if(disposed||journal==null)return;var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);await writes.Writer.WriteAsync(()=>done.TrySetResult());await done.Task;}
    internal async Task ResetProfileHistoryAsync()
    {
        Items.Clear();
        Logs.Clear();
        Changed?.Invoke(this,EventArgs.Empty);
        if(journal==null)return;
        var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await writes.Writer.WriteAsync(()=>{
            try {journal.ClearHistory();done.TrySetResult();}
            catch(Exception e)when(e is IOException or UnauthorizedAccessException){done.TrySetException(e);}
        });
        await done.Task;
    }
    public void Dispose(){if(disposed)return;disposed=true;writes.Writer.TryComplete();try{if(!worker.Wait(TimeSpan.FromSeconds(3)))LoggingAvailable=false;}catch(AggregateException){LoggingAvailable=false;}}
}

internal sealed class ActivityJournal
{
    internal sealed record StageEntry(ActivityStage Stage,ActivityOutcome State,TimeSpan Duration);
    internal sealed record Entry(Guid Id,string Action,DateTimeOffset Started,DateTimeOffset? Finished,ActivityOutcome State,string? Code,string? Source,bool Seen,StageEntry[]? Stages=null,int RepeatCount=1,bool Resolved=false,bool Cleared=false,ProfileSaveSummary? ProfileSave=null,byte[]? ProtectedFolder=null);
    private readonly string directory;
    private readonly long maxBytes;
    private readonly Func<DateTimeOffset> clock;
    private DateTimeOffset? lastSweep;
    internal ActivityJournal(string directory,long maxBytes,Func<DateTimeOffset> clock){this.directory=directory;this.maxBytes=Math.Clamp(maxBytes,256,10*1024*1024);this.clock=clock;Directory.CreateDirectory(directory);Expire(force:true);}
    private string Active=>Path.Combine(directory,"activity-log.jsonl");
    private string Archive(int n)=>Path.Combine(directory,$"activity-log.{n}.jsonl");
    internal void ClearHistory()
    {
        var logs=Enumerable.Range(1,4).Select(Archive).Append(Active);
        foreach(var path in logs)
        {
            File.Delete(path);
            File.Delete(path+".retention");
        }
        string metadata=Path.Combine(directory,"activity-metadata.json");
        File.Delete(metadata);
        File.Delete(metadata+".pending");
    }
    private void Expire(bool force=false)
    {
        var now=clock();
        if(!force&&lastSweep is {} last&&now>=last&&now-last<TimeSpan.FromMinutes(1))return;
        lastSweep=now;
        var cutoff=now.AddDays(-14);
        foreach(var path in Directory.EnumerateFiles(directory,"activity-log*.jsonl")){
            if(File.GetLastWriteTimeUtc(path)<cutoff.UtcDateTime){File.Delete(path);continue;}
            // A recently appended file may still contain an expired prefix.
            // Read just its first line on the common path; rewrite only when
            // retention actually expires records, never copy raw legacy text.
            SafeLogLine? first=null;using(var reader=File.OpenText(path)){try{var text=reader.ReadLine();if(text!=null)first=JsonSerializer.Deserialize<SafeLogLine>(text);}catch(JsonException){}}
            if(first==null||first.Time>=cutoff)continue;
            var keep=new List<string>();
            foreach(var text in File.ReadLines(path)){
                SafeLogLine? line;try{line=JsonSerializer.Deserialize<SafeLogLine>(text);}catch(JsonException){continue;}
                if(line==null||line.Time<cutoff)continue;var safe=ActivityError.FromCode(line.Code,line.Source);
                keep.Add(JsonSerializer.Serialize(line with{Code=safe.Code,Source=safe.Source,Message=line.ProfileSave?.Text??safe.Title,HResult=SafeLogLine.SafeHResult(safe.Code,line.HResult)}));
            }
            if(keep.Count==0)File.Delete(path);else{string temporary=path+".retention";File.WriteAllLines(temporary,keep);File.Move(temporary,path,true);}
        }
    }
    internal void Append(SafeLogLine line)
    {
        Expire();byte[] bytes=Encoding.UTF8.GetBytes(JsonSerializer.Serialize(line)+"\n");if(bytes.Length>maxBytes)return;
        if(File.Exists(Active)&&new FileInfo(Active).Length+bytes.Length>maxBytes){if(File.Exists(Archive(4)))File.Delete(Archive(4));for(int n=3;n>=1;n--)if(File.Exists(Archive(n)))File.Move(Archive(n),Archive(n+1));File.Move(Active,Archive(1));}
        using var stream=new FileStream(Active,FileMode.Append,FileAccess.Write,FileShare.Read);stream.Write(bytes);
    }
    internal void SaveActivities(Entry[] entries)
    {
        string target=Path.Combine(directory,"activity-metadata.json");string temporary=target+".pending";File.WriteAllText(temporary,JsonSerializer.Serialize(entries));File.Move(temporary,target,true);
    }
    internal IEnumerable<ActivityItem> ReadActivities()
    {
        string path=Path.Combine(directory,"activity-metadata.json");if(!File.Exists(path)||new FileInfo(path).Length>1024*1024)yield break;
        Entry?[] entries;try{entries=JsonSerializer.Deserialize<Entry?[]>(File.ReadAllText(path))??[];}catch(JsonException){yield break;}
        foreach(var e in entries.OfType<Entry>().Where(e=>e.Started>=clock().AddDays(-30)&&Enum.IsDefined(e.State)).OrderByDescending(e=>e.Started).Take(500)){
            string action=ActivityHub.SafeAction(e.Action);
            var item=new ActivityItem(e.Id,action,ActivityHub.OperationName(action),e.Started){State=e.State,Finished=e.Finished,Seen=e.Seen,RepeatCount=Math.Clamp(e.RepeatCount,1,1_000_000),Resolved=e.Resolved,Cleared=e.Cleared,ProfileSave=e.ProfileSave,ProtectedFolder=e.ProtectedFolder,RestoredFromJournal=true};
            foreach(var stage in (e.Stages??[]).OfType<StageEntry>().TakeLast(64))if(ActivityHub.StageName(stage.Stage) is {} name&&Enum.IsDefined(stage.State)&&stage.Duration>=TimeSpan.Zero&&stage.Duration<=TimeSpan.FromDays(30))item.Steps.Add(new(name,stage.State,stage.Duration){Stage=stage.Stage});
            if(e.State==ActivityOutcome.Running){item.State=ActivityOutcome.Warning;item.Finished=clock();item.Error=ActivityError.FromCode("OPERATION_INTERRUPTED");}
            else if(e.Code!=null)item.Error=ActivityError.FromCode(e.Code,e.Source??"app");yield return item;
        }
    }
    internal IEnumerable<SafeLogLine> ReadLogs()
    {
        foreach(var path in Enumerable.Range(1,4).Reverse().Select(Archive).Append(Active)){
            if(!File.Exists(path)||new FileInfo(path).Length>10*1024*1024)continue;
            foreach(var text in File.ReadLines(path)){
                SafeLogLine? line;try{line=JsonSerializer.Deserialize<SafeLogLine>(text);}catch(JsonException){continue;}
                if(line==null||line.Time<clock().AddDays(-14))continue;var safe=ActivityError.FromCode(line.Code,line.Source);yield return line with{Code=safe.Code,Source=safe.Source,Message=line.ProfileSave?.Text??safe.Title,HResult=SafeLogLine.SafeHResult(safe.Code,line.HResult),Level=line.Level is "DEBUG" or "INFO" or "WARN" or "ERROR"?line.Level:"INFO"};
            }
        }
    }
}

internal static class ActivityRedaction
{
    // Defense in depth for personal display/copy fields; the journal itself
    // accepts catalog IDs only and never relies on regex secret detection.
    internal static string MaskPersonal(string text)
    {
        if(text.Length>65536)text=text[..65536];
        string home=Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if(home.Length>1)text=text.Replace(home,"%USERPROFILE%",StringComparison.OrdinalIgnoreCase);
        var timeout=TimeSpan.FromMilliseconds(100);
        try{
            text=Regex.Replace(text,@"(?i)SHA256:[A-Za-z0-9+/=]{20,}","[fingerprint masked]",RegexOptions.None,timeout);
            text=Regex.Replace(text,@"(?i)(?:https?|sftp|ssh)://[^\s]+","[endpoint masked]",RegexOptions.None,timeout);
            text=Regex.Replace(text,@"%(?:USERPROFILE|LOCALAPPDATA|APPDATA)%[^\r\n]*","[path masked]",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant,timeout);
            text=Regex.Replace(text,@"\\\\[^\r\n]+","[path masked]",RegexOptions.None,timeout);
            text=Regex.Replace(text,@"(?i)(?:[A-Z]:\\|/(?:home|Users|root)/)[^\r\n]+","[path masked]",RegexOptions.None,timeout);
            text=Regex.Replace(text,@"\b(?:0x[0-9a-fA-F]{40,}|[1-9A-HJ-NP-Za-km-z]{32,}|[0-9a-fA-F]{64,})\b",m=>m.Value[..4]+"…"+m.Value[^4..],RegexOptions.None,timeout);
            text=Regex.Replace(text,@"\b(?:\d{1,3}\.){3}\d{1,3}\b","[IP masked]",RegexOptions.None,timeout);
            text=Regex.Replace(text,@"\b[A-Za-z0-9][A-Za-z0-9.-]*\.[A-Za-z]{2,}\b","[host or file masked]",RegexOptions.None,timeout);
            return text;
        }catch(RegexMatchTimeoutException){return "[details masked]";}
    }
}
