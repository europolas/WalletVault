using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
namespace WalletVault;

internal sealed class CoreClient
{
    internal delegate Task<JsonObject> SmokeTestCore(Dictionary<string, object?> request,
        Func<JsonObject, Task<string>>? optical, Func<JsonObject, Task<string>>? secret, CancellationToken token);
    internal SmokeTestCore? ExecuteForSmokeTest { private get; set; }
    internal bool RemoteRequired {get;set;}
    internal SftpProfileSession? Remote { get; set; }
    public static string DataRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WalletVault", "data");
    public async Task<JsonObject> ExecuteAsync(Dictionary<string, object?> request, Action<JsonObject>? progress = null, CancellationToken cancellation = default, Func<JsonObject, Task<string>>? optical = null, Func<JsonObject, Task<string>>? secret = null,Guid? saveOperation=null)
    {
        if (ExecuteForSmokeTest is {} fixture) return await fixture(request, optical, secret, cancellation);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        request.Remove("_managed_monero");
        bool needsApproval = new[] { "configure_pc_protection", "audit_backup", "backup_full", "monero_cross_pc", "phone_maintenance", "check_pairing_type", "pair", "pair_qr_hybrid", "replace_phone", "rebind_tpm_records", "setup_phone", "enable_tpm", "create", "create_offline", "verify", "verify_batch", "export", "sign_transfer", "rotate_pc", "migrate_pc", "recover_pending", "monero_refresh", "restore_full", "prepare_recovery", "change_vault_password", "app_reset" }.Contains(request["action"]?.ToString());
        bool moneroScan=request.Remove("_monero_scan",out var scanHint)&&scanHint is true;
        bool moneroBroadcast=request["action"]?.ToString()=="broadcast_transfer"&&request.GetValueOrDefault("signed") is JsonNode signed&&signed["plan"]?["kind"]?.GetValue<string>()=="monero";
        bool twoStages = request["action"]?.ToString() is "rotate_pc" or "migrate_pc";
        bool remoteRecoveryRead=Remote!=null&&request["action"]?.ToString() is "status" or "storage_password_check";
        timeout.CancelAfter(twoStages ? TimeSpan.FromMinutes(21) : needsApproval ? TimeSpan.FromMinutes(11) : moneroScan||moneroBroadcast?TimeSpan.FromMinutes(10):remoteRecoveryRead||request["action"]?.ToString()=="address_history"?TimeSpan.FromMinutes(3):TimeSpan.FromSeconds(45));
        cancellation = timeout.Token;
        bool forceUsb = request.Remove("_usb_transport", out var usbOverride) && usbOverride is true;
        bool forceQr = request.Remove("_qr_transport", out var qrOverride) && qrOverride is true;
        if(RemoteRequired && Remote is null) throw new IOException("Unlock the SFTP profile first.");
        // Address syntax needs no profile snapshot, provider, or financial data.
        var remote = request["action"]?.ToString()=="validate_address"?null:Remote;
        bool snapshotHint=request.Remove("_snapshot_read",out var hint)&&hint is true;
        bool metadataRead=request["action"]?.ToString()=="list_recipients"||snapshotHint&&request["action"]?.ToString() is "validate_address" or "balance" or "address_history" or "transfer_history" or "probe_provider" or "prepare_transfer" or "prepare_offline_transfer" or "inspect_offline_transfer";
        using var profileOperation=remote is null||metadataRead?null:await remote.AcquireProfileAsync(cancellation);
        if(remote is not null && request.TryGetValue("password",out var pcPassword) && pcPassword is string password && request["action"]?.ToString() is "set_pc_password" or "create" or "create_offline" or "backup_full" or "audit_backup" or "restore_full" or "rebind_tpm_records")
        {
            try { await remote.VerifyPasswordAsync(password); }
            catch(System.Security.Cryptography.CryptographicException) when(request["action"]?.ToString() is "backup_full" or "restore_full")
            {
                throw new CoreOperationException("PASSWORD_NOT_ACCEPTED", request["action"]?.ToString()=="restore_full"
                    ? "The PC password was not accepted for this SFTP profile. The profile and backup must use the same password."
                    : "The PC password was not accepted.");
            }
        }
        string cause=request["action"]?.ToString()??"profile_change";
        string protectionAction=cause=="configure_pc_protection"?request.GetValueOrDefault("operation")?.ToString()??"":"";
        string ProtectionSaveCause(bool runtime, JsonObject? files=null, JsonObject? result=null) => protectionAction switch
        {
            "schedule_standard" => result?["mode"]?.ToString()=="standard" || files?["pc-protection.json"]!=null
                ? "standard_enabled" : result?["pending"]?.GetValue<bool>()==true || files?["pc-mode-switch.json"]!=null
                    ? "standard_switch_requested" : "configure_pc_protection",
            "enable_standard" => runtime || result?["pending"]?.GetValue<bool>()==true || files?["pc-protection.json"]==null && result==null
                ? "standard_switch_rechecked" : result?["mode"]?.ToString()=="standard" || files?["pc-protection.json"]!=null ? "standard_enabled" : "configure_pc_protection",
            "cancel_standard" => "standard_switch_cancelled",
            "set_maximum_delay" => result?["change_at"]!=null || files?["maximum-delay-change.dpapi"]!=null
                ? "maximum_delay_reduction_scheduled" : "maximum_delay_changed",
            _ => cause
        };
        bool changingRemotePassword=remote is not null&&request["action"]?.ToString()=="change_vault_password";
        if(remote is not null && !remote.Connected) throw new IOException("SFTP is disconnected. Unlock the profile again.");
        request["root"] = remote?.MemoryRoot ?? DataRoot;
        ProfileSaveState.Write? localSave=null;
        bool localWriteFailed=false,localWritePending=false,localMutated=false,localProfilePending=false,localProfileFailed=false;
        long localBytes=0;
        string? localFailure=null;

        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "walletvault-cli.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            Arguments = (remote is null ? "--" : "--memory-") + (forceUsb || !forceQr && FluentTheme.UseUsbFiles || request["action"]?.ToString() is "enable_tpm" or "setup_phone" ? "usb" : "manual"),
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8
        };
        using var process = Process.Start(start) ?? throw new InvalidOperationException(Ui.Get("Ui_CoreClient_001"));
        void Kill()
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(true);
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        using var registration = cancellation.Register(Kill);
        // Drain diagnostics without exposing provider credentials or secret context.
        var stderr = BoundedLineReader.DrainAsync(process.StandardError,cancellation);
        using var stdout=new BoundedLineReader(process.StandardOutput);
        JsonObject? result = null;
        try
        {
            var ready = await stdout.ReadObjectAsync(16*1024,cancellation).WaitAsync(TimeSpan.FromSeconds(15), cancellation);
            if (ready?["event"]?.GetValue<string>() != "core_ready" || ready?["version"]?.GetValue<string>() != "0.4.45-dev" || ready?["transport"]?.GetValue<string>() != "manual_noise_kn_psk0")
                throw new InvalidOperationException(Ui.Get("Ui_CoreClient_002"));
        if(changingRemotePassword)await remote!.PreparePasswordChangeAsync((string)request["old_password"]!,(string)request["new_password"]!);
            // Snapshot parsing and large wire JSON serialization run off the UI
            // thread. The copied dictionary is owned by this serialization and
            // is cleared only after its worker completes, including cancellation.
            string? payload;
            var wireRequest=new Dictionary<string,object?>(request);
            try{payload=await Task.Run(()=>remote is null?JsonSerializer.Serialize(wireRequest):JsonSerializer.Serialize(new {request=wireRequest,memory_profile=remote.Snapshot()}),cancellation);}
            finally{wireRequest.Clear();}
            try
            {
                await process.StandardInput.WriteLineAsync(payload.AsMemory(), cancellation);
                await process.StandardInput.FlushAsync(cancellation);
            }
            finally
            {
                // Managed strings cannot be guaranteed erased; retain no UI request references.
                request.Remove("recovery_phrase");request.Remove("private_key");
                request.Remove("password");
                request.Remove("old_password");
                request.Remove("new_password");
                payload = null;
            }
            while (await stdout.ReadObjectAsync((remote is null ? 12 : 96)*1024*1024,cancellation) is { } message)
            {
                string? response = null;
                if (message["event"]?.GetValue<string>() == "profile_write")
                {
                    if(remote!=null)throw new InvalidDataException("Unexpected local write event.");
                    string state=message["state"]?.GetValue<string>()??"";
                    bool runtime=message["runtime"]?.GetValue<bool>()==true;
                    if(!runtime)
                    {
                        if(state=="saving"){localMutated=true;localProfilePending=true;}
                        else if(state=="saved"){localBytes+=message["bytes"]?.GetValue<long>()??0;localProfilePending=false;}
                        else if(state=="error"){localProfileFailed=true;localProfilePending=false;}
                    }
                    if(state=="saving"){localSave??=ProfileSaveState.Begin();localWritePending=true;}
                    else if(state is "saved" or "error"){localWritePending=false;localWriteFailed|=state=="error";}
                    else throw new InvalidDataException("Invalid write state.");
                }
                else if (message["event"]?.GetValue<string>() == "profile_checkpoint")
                {
                    if(remote is null||metadataRead) throw new InvalidDataException("Unexpected storage checkpoint.");
                    bool runtimeCheckpoint=message["runtime"]?.GetValue<bool>()==true;
                    var checkpoint=message["profile"]!.AsObject();
                    await remote.CommitAsync(checkpoint, cancellation,cause:ProtectionSaveCause(runtimeCheckpoint,checkpoint["files"]?.AsObject()),
                        runtimeCheckpoint:runtimeCheckpoint,operationId:saveOperation);
                    response = "profile_saved";
                }
                else if (message["event"]?.GetValue<string>() == "manual_required")
                {
                    if (optical is null)
                        throw new InvalidOperationException(Ui.Get("Ui_CoreClient_005"));
                    response = await optical(message);
                }
                else if (message["event"]?.GetValue<string>() == "secret_required")
                {
                    if (secret is null)
                        throw new InvalidOperationException(Ui.Get("Ui_CoreClient_006"));
                    response = await secret(message);
                }
                else if (message.ContainsKey("event"))
                    progress?.Invoke(message);
                else
                    result = message;
                if (response != null)
                {
                    await process.StandardInput.WriteLineAsync(response.AsMemory(), cancellation);
                    await process.StandardInput.FlushAsync(cancellation);
                    response = null;
                }
            }
            await process.WaitForExitAsync(cancellation);
            await stderr;
            if (result?["ok"]?.GetValue<bool>() != true)
                throw new CoreOperationException(result?["code"]?.GetValue<string>()??"UNKNOWN_CLI",result?["error"]?.GetValue<string>() ?? Ui.Get("Ui_CoreClient_007"));
            if(changingRemotePassword)remote!.FinishPasswordChange();
            if(cause=="phone_maintenance" && result["data"]?["pin_change_complete"]?.GetValue<bool>()==true)
            {
                byte[] receipt=JsonSerializer.SerializeToUtf8Bytes(DateTimeOffset.UtcNow);
                if(remote!=null)
                {
                    var snapshot=remote.Snapshot();
                    snapshot["files"]!["desktop/phone-pin-changed.json"]=Convert.ToBase64String(receipt);
                    await remote.CommitAsync(snapshot,cancellation,cause:cause);
                }
                else
                {
                    ProfileSaveAudit.SaveLocal(cause,DataRoot,receipt.Length,
                        ()=>RemoteProfileCrypto.AtomicLocal(Path.Combine(DataRoot,"desktop","phone-pin-changed.json"),receipt));
                }
            }
            var data=result["data"]?.AsObject() ?? throw new InvalidDataException(Ui.Get("Ui_CoreClient_008"));
            return data;
        }
        catch(Exception error) when(error is not OutOfMemoryException)
        {
            if(localProfileFailed||localProfilePending)
                localFailure=error is CoreOperationException coreError && coreError.Code=="FILE_UNREADABLE"
                    ?"PROFILE_SAVE_PERMISSION":ProfileSaveAudit.FailureCode(error);
            throw;
        }
        finally
        {
            localSave?.Complete(!localWriteFailed&&!localWritePending);localSave?.Dispose();
            if(changingRemotePassword)remote!.AbortPasswordChange();
            Kill();
            request.Remove("recovery_phrase");request.Remove("private_key");request.Remove("password");
            request.Remove("old_password");request.Remove("new_password");
            if(localMutated)ProfileSaveAudit.RecordLocal(ProtectionSaveCause(false,result:result?["data"]?.AsObject()),DataRoot,localBytes,localFailure??(localProfileFailed||localProfilePending?"PROFILE_SAVE_UNCONFIRMED":null),saveOperation);
        }
    }
}
