using System.Security.Cryptography;
using System.Text;

namespace WalletVault;

internal sealed record ProfileSaveReceipt(DateTimeOffset Time, string Cause, string? Host, string Folder,
    long? Revision, long? Bytes, string? Failure = null, int? Removed = null, bool CleanupFailed = false,
    bool LocalBackupFailed = false, Guid? OperationId = null, bool Runtime = false)
{
    internal static bool IsCacheFile(string name) =>
        name is "desktop/activity-references.dpapi" or "desktop/starter-guide.json" or "desktop/transaction-notifications.json"
        || name.StartsWith("monero/watch/",StringComparison.Ordinal)
        || name.StartsWith("desktop/logs/",StringComparison.Ordinal);

    internal static bool IsRuntimeFile(string name) =>
        IsCacheFile(name) || name is "manual.identity" or "pair.pending" or "manual.counter" or "manual.sequence"
        || name.StartsWith("manual/",StringComparison.Ordinal) || name.StartsWith("airgap/",StringComparison.Ordinal)
        || name.StartsWith("transactions/",StringComparison.Ordinal) || name.StartsWith("monero/prepared/",StringComparison.Ordinal);

    internal static string SettingsCause(string name) => name switch
    {
        "desktop/appearance.json" => "appearance_settings",
        "desktop/app-lock.json" => "application_lock_settings",
        "desktop/providers.dpapi" => "provider_settings",
        _ => "profile_change"
    };

    internal static string CauseText(string cause) => cause switch
    {
        "create" => "Key imported",
        "create_offline" => "Key created",
        "delete_record" => "Key deleted",
        "update_record" => "Key label or wallet changed",
        "set_pc_password" => "PC password created",
        "change_vault_password" => "PC password changed",
        "phone_maintenance" => "Phone PIN changed",
        "restore_full" => "Full profile restored",
        "rebind_tpm_records" => "TPM records re-bound",
        "app_reset" => "Profile reset",
        "setup_phone" or "pair" or "pair_qr_hybrid" => "Phone paired",
        "reset_pairing" => "Phone pairing removed",
        "replace_phone" => "Paired phone changed",
        "enable_tpm" => "TPM protection enabled",
        "configure_pc_protection" => "Protection settings changed",
        "standard_enabled" => "Standard protection enabled",
        "standard_switch_requested" => "Standard protection switch scheduled",
        "standard_switch_rechecked" => "Scheduled protection switch checked",
        "standard_switch_cancelled" => "Scheduled protection switch cancelled",
        "maximum_delay_changed" => "Maximum protection delay changed",
        "maximum_delay_reduction_scheduled" => "Maximum protection delay change scheduled",
        "broadcast_transfer" => "Payment submission state saved",
        "sign_transfer" => "Payment approval state saved",
        "transfer_history" or "refresh_transfer" => "Payment confirmation state saved",
        "address_history" => "Transaction history state saved",
        "save_recipient" => "Address book entry saved",
        "delete_recipient" => "Address book entry deleted",
        "verify" or "verify_batch" or "export" => "Wallet protection updated",
        "profile_create" => "Profile created",
        "profile_move" => "Profile moved",
        "appearance_settings" => "Appearance preferences changed",
        "application_lock_settings" => "Application lock settings changed",
        "provider_settings" => "Network provider settings changed",
        "sftp_backup_settings" => "Local copy settings for SFTP changed",
        _ => "Profile data changed"
    };

    internal ProfileSaveSummary Summary => new(Host != null, Cause, Revision, Bytes, Failure, Removed,
        CleanupFailed, LocalBackupFailed, Runtime);

    internal byte[]? ProtectFolder()
    {
        if(!OperatingSystem.IsWindows())return null;
        string location=Host==null?Folder:Host+" · "+Folder;
        if(location.Length is <1 or >4096 || location.Any(char.IsControl))return null;
        try
        {
            return ProtectedData.Protect(Encoding.UTF8.GetBytes(location),null,DataProtectionScope.CurrentUser);
        }
        catch(Exception error) when(error is CryptographicException or PlatformNotSupportedException) { return null; }
    }

    internal static string? ReadFolder(byte[]? protectedFolder)
    {
        if(!OperatingSystem.IsWindows()||protectedFolder is not {Length:>0 and <=24000})return null;
        try
        {
            string folder=Encoding.UTF8.GetString(ProtectedData.Unprotect(protectedFolder,null,DataProtectionScope.CurrentUser));
            return folder.Length<=4096&&!folder.Any(char.IsControl)?folder:null;
        }
        catch(Exception error) when(error is CryptographicException or PlatformNotSupportedException) { return null; }
    }
}

internal sealed record ProfileSaveSummary(bool Sftp, string Cause, long? Revision, long? Bytes, string? Failure,
    int? Removed, bool CleanupFailed, bool LocalBackupFailed, bool Runtime = false)
{
    internal string Code => Failure ?? (CleanupFailed || LocalBackupFailed ? "PROFILE_SAVE_PARTIAL" : "PROFILE_SAVED");
    internal string Source => Sftp ? "sftp" : "app";
    internal string Text
    {
        get
        {
            var fields=new List<string> {Sftp?"SFTP":"Local", ProfileSaveReceipt.CauseText(Cause), Failure==null?"Saved":"Failed"};
            if(Revision is {} revision)fields.Add(Runtime ? $"Runtime revision {revision}" : $"Revision {revision}");
            if(Bytes is {} bytes)fields.Add($"{bytes:N0} bytes");
            if(Failure!=null)fields.Add(ActivityError.FromCode(Failure,Source).Title);
            else if(Sftp)
            {
                fields.Add("Upload verified");
                if(Removed is {} removed)fields.Add($"{removed} old revisions removed");
                if(CleanupFailed)fields.Add("Revision cleanup needs attention");
                if(LocalBackupFailed)fields.Add("Local encrypted copy could not be updated");
            }
            return string.Join(" · ",fields);
        }
    }
}
