using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
namespace WalletVault;

internal static class StorageModeStore
{
    private static string PathName=>Path.Combine(Path.GetDirectoryName(SftpProfileSession.BootstrapPath)!,"storage-mode.json");
    internal static bool SftpEnabled
    {
        get {if(!File.Exists(PathName))return File.Exists(SftpProfileSession.BootstrapPath);try{using var d=JsonDocument.Parse(File.ReadAllBytes(PathName));return d.RootElement.GetProperty("mode").GetString()!="local";}catch(Exception e)when(e is JsonException or IOException or KeyNotFoundException or InvalidOperationException or UnauthorizedAccessException){return true;}}
    }
    internal static bool RetainsLocalCopy
    {
        get
        {
            try { using var data=JsonDocument.Parse(File.ReadAllBytes(PathName));return data.RootElement.TryGetProperty("retainsLocalCopy",out var retained)&&retained.ValueKind==JsonValueKind.True; }
            catch(Exception e)when(e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException){return false;}
        }
    }
    internal static void Save(bool remote,bool retainsLocalCopy=false)=>RemoteProfileCrypto.AtomicLocal(PathName,
        JsonSerializer.SerializeToUtf8Bytes(new {mode=remote?"sftp":"local",retainsLocalCopy=remote&&retainsLocalCopy}));
}
public partial class MainWindow
{
    private bool sftpLocked, storageBusy, storageHeartbeat, storageClosing, storageLocking;
    private Task storageDisconnect=Task.CompletedTask;
    private long storageEpoch;
    private long storageInteraction=Environment.TickCount64;
    private readonly DispatcherTimer storageTimer=new() {Interval=TimeSpan.FromSeconds(15)};
    private void InitializeStorage()
    {
        core.RemoteRequired=!testing&&StorageModeStore.SftpEnabled; sftpLocked=core.RemoteRequired || !testing&&ApplicationLockStore.Enabled;
        PreviewMouseDown+=(_,_)=>storageInteraction=Environment.TickCount64;
        PreviewKeyDown+=(_,e)=> { storageInteraction=Environment.TickCount64; if(!previewRunning && e.Key==Key.L&&Keyboard.Modifiers==(ModifierKeys.Control|ModifierKeys.Shift)&&(core.Remote!=null||ApplicationLockStore.HasCredential)) {e.Handled=true;_ = LockSftp();} };
        storageTimer.Tick+=async (_,_)=> { if(storageHeartbeat||storageBusy||sftpLocked||restoringFullProfile)return;storageHeartbeat=true;try {if(!phoneApprovalOpen&&AppLockEnabled&&Environment.TickCount64-storageInteraction>TimeSpan.FromMinutes(AppLockMinutes).TotalMilliseconds)await LockSftp();else if(core.Remote is {} remote){try{await remote.CheckAsync();UpdateStorageIndicator();await WarnLocalBackupFailure(remote);}catch{await LockSftp();}}}finally{storageHeartbeat=false;} };
        storageTimer.Start();
        Closing+=async (_,e)=>
        {
            if(profileStorageMove is {} move){e.Cancel=true;move.Cancel();return;}
            if(CloseIntoTray()){e.Cancel=true;return;}
            storageTimer.Stop();CancelOperation();
            if(storageClosing){e.Cancel=storageLocking;return;}
            if(core.Remote==null&&!storageLocking)return;
            e.Cancel=true;storageClosing=true;
            try
            {
                if(storageLocking)await storageDisconnect;
                if(core.Remote!=null)await LockSftp();
            }
            finally{Close();}
        };
    }
    private void ShowStorageSettings()
    {
        if(page=="storage")
        {
            page="phone";
            ShowSecurityWorkspace();
        }
        _=ShowProfileStorageDialog();
    }
    private void RemoveCopiedEmptyProfile(byte[] snapshot)
    {
        using var data=JsonDocument.Parse(snapshot);
        foreach(var entry in data.RootElement.GetProperty("files").EnumerateObject()) {
            if(entry.Name.StartsWith("vaults/",StringComparison.Ordinal)) throw new IOException("Local profile changed during storage selection; removal stopped.");
            string path;
            if(entry.Name=="desktop/providers.dpapi")path=providerFile;
            else {string root=Path.GetFullPath(CoreClient.DataRoot)+Path.DirectorySeparatorChar;path=Path.GetFullPath(Path.Combine(CoreClient.DataRoot,entry.Name.Replace('/',Path.DirectorySeparatorChar)));if(!path.StartsWith(root,StringComparison.OrdinalIgnoreCase)||entry.Name.Split('/').Any(p=>p.Equals(".git",StringComparison.OrdinalIgnoreCase)))throw new IOException("Invalid local cleanup path. No outside file was removed.");}
            for(string? parent=Path.GetDirectoryName(path);parent!=null;parent=Path.GetDirectoryName(parent))if(Directory.Exists(parent)&&(File.GetAttributes(parent)&FileAttributes.ReparsePoint)!=0)throw new IOException("Linked directories are never removed automatically.");
            if(File.Exists(path)&&(File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)throw new IOException("Linked files are never removed automatically.");
            if(!File.Exists(path))continue;
            byte[] current=File.ReadAllBytes(path), original=Convert.FromBase64String(entry.Value.GetString()!);
            try {if(!CryptographicOperations.FixedTimeEquals(SHA256.HashData(current),SHA256.HashData(original)))throw new IOException("Local profile changed; its original files were retained.");File.Delete(path);}finally{CryptographicOperations.ZeroMemory(current);CryptographicOperations.ZeroMemory(original);}
        }
    }
    private void ShowSftpUnlock()
    {
        if(!core.RemoteRequired){ShowLocalUnlock();return;}
        var body=BeginUnlockForm();
        var password=UnlockPassword(body);
        var unlock=UnlockAction(body,()=>UnlockSftp(password));
        BindUnlockEnter(password,unlock);
        BindUnlockDelay(body,password,unlock);
        password.Focus();
    }

    private async Task ClearUnlockStaleLock(string password, Func<bool> current)
    {
        if(storageBusy||storageLocking||password.Length==0)return;
        storageBusy=true;
        try
        {
            using var limit=new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var candidate=await SftpProfileSession.StaleLeaseAsync(password,cancellation:limit.Token);
            if(!current())return;
            if(candidate==null)
            {
                activityHub?.ResolveSftpLockFailures();
                await ShowErrorPrompt("No server lock found","Return to Unlock to connect.",kind:PromptKind.Information);
                return;
            }
            if(candidate.ModifiedUtc.AddMinutes(10)>DateTime.UtcNow)
            {
                await ShowErrorPrompt("Server lock is still recent",
                    $"Clear stale lock is available after {FluentTheme.FormatDateTime(candidate.ModifiedUtc.AddMinutes(10))}.",
                    kind:PromptKind.Information);
                return;
            }
            if(!await ShowConfirmationPrompt("Clear stale SFTP lock?",
                "Close WalletVault on every other PC and verify that no other session is using this profile before continuing. WalletVault will rename the old lock on the server.",
                "Clear stale lock")||!current())return;
            await SftpProfileSession.StaleLeaseAsync(password,candidate,limit.Token);
            if(!current())return;
            RecordActivity("sftp_connect","SFTP_STALE_LOCK_CLEARED");
            activityHub?.ResolveSftpLockFailures();
            await ShowErrorPrompt("Stale lock cleared","Return to Unlock to connect.",success:true);
        }
        finally{storageBusy=false;refreshUnlockDelay?.Invoke();}
    }

    private void DisplayUnlockedStorage()
    {
        if(guideSawLock){GuideComplete(4,"The application was locked and successfully unlocked with the PC password.");guideSawLock=false;}if(guideSawSftpLock&&core.Remote!=null){GuideComplete(26,"The SFTP profile was saved, disconnected and authenticated again.");guideSawSftpLock=false;}
        if(sftpLocked)return;
        ExitLoginSettings();PrivacyOverlay.Visibility=Visibility.Collapsed;PrivacyContent.Content=null;ClearSecrets();AppContent.Visibility=Visibility.Visible;AppContent.IsEnabled=true;NavigationPane.Visibility=Visibility.Visible;UpdateActivityPrivacy();NavigationPane.IsEnabled=true;ToolTipService.SetIsEnabled(AppContent,true);
        // RefreshRecords ran behind the privacy overlay. Only now is the
        // authenticated profile visible and eligible for address observations.
        LoadMonitor();
        RefreshMonitorIndicators();
        if(reopenProfileStorage)Dispatcher.InvokeAsync(()=>{if(!sftpLocked&&reopenProfileStorage){Navigate("phone");_ = ShowProfileStorageDialog();}},DispatcherPriority.ContextIdle);
        _=ReloadActivityReferences();
        _=StartupBalances();
    }
    private async Task ReloadActivityReferences()
    {
        await LoadActivityReferences();
        QueueActivityRefresh();
    }
    private async Task ReconnectSavedSftpProfile()
    {
        if(busy||storageBusy||core.RemoteRequired||!File.Exists(SftpProfileSession.BootstrapPath))return;
        long epoch=storageEpoch;
        var body=new StackPanel();
        var password=SecretField(body,WizardFlowPage.PcPasswordLabel);
        try
        {
            if(await ShowModalPrompt("Reconnect saved SFTP profile",
                    "Use the saved connection and unlock the encrypted server profile. The local profile stays on this PC.",
                    password,false,true,"Reconnect",fields:body,allowAccept:()=>WizardFlowPage.HasPassword(password))
                &&epoch==storageEpoch&&!core.RemoteRequired)
                await UnlockSftp(password,reconnect:true);
        }
        finally {password.Clear();secrets.Remove(password);}
    }

    private async Task UnlockSftp(PasswordBox password,bool reconnect=false)
    {
        if(!WizardFlowPage.HasPassword(password)||storageBusy||unlockRetryDelay.Remaining(Environment.TickCount64)>TimeSpan.Zero)return;
        long openingEpoch=storageEpoch;storageBusy=true;SetNavigationEnabled(false);Guid? unlockActivity=activityHub?.Start("unlock");
        refreshUnlockDelay?.Invoke();
        using var limit=new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try {
            if(storageLocking)await storageDisconnect.WaitAsync(limit.Token);
            if(openingEpoch!=storageEpoch)return;
            bool retained=reconnect||StorageModeStore.RetainsLocalCopy;if(!retained&&Directory.Exists(Path.Combine(CoreClient.DataRoot,"vaults"))&&Directory.EnumerateFiles(Path.Combine(CoreClient.DataRoot,"vaults")).Any())throw new IOException("The local wallet profile must be empty before SFTP mode can be used. No local wallet files were deleted.");SftpProfileSession opened;
            try{opened=await SftpProfileSession.OpenAsync(password.Password,limit.Token);}catch(Exception e)when((e is CryptographicException or IOException)&&File.Exists(SftpProfileSession.PendingPasswordPath)){opened=await SftpProfileSession.OpenAsync(password.Password,limit.Token,pendingPassword:true);}
            if(opened.Snapshot()["files"]!["vault.credential"]!=null){try{await new CoreClient{Remote=opened,RemoteRequired=true}.ExecuteAsync(new(){["action"]="storage_password_check",["password"]=password.Password});opened.PromotePasswordRecovery();}catch{opened.Dispose();throw;}}
            if(openingEpoch!=storageEpoch){opened.Dispose();return;}core.Remote=opened;StorageModeStore.Save(true,retained);core.RemoteRequired=true;

            if(core.Remote.Settings.LocalCleanupPending){byte[] original=JsonSerializer.SerializeToUtf8Bytes(core.Remote.Snapshot());try{RemoveCopiedEmptyProfile(original);core.Remote.Settings.LocalCleanupPending=false;core.Remote.PersistBootstrap();}finally{CryptographicOperations.ZeroMemory(original);}}
            await ApplyRemoteRestoredSettings();
            if(openingEpoch!=storageEpoch)return;
            sftpLocked=false;password.Clear();LoadRemoteProviders();LoadRemoteAppearance(core.Remote);ApplySavedLoginTheme();LoadRemoteAppLock(core.Remote);await RefreshRecords();if(openingEpoch!=storageEpoch||sftpLocked)return;Navigate("wallets");DisplayUnlockedStorage();storageInteraction=Environment.TickCount64;unlockRetryDelay.Succeeded();rejectedUnlockAttempts=0;if(unlockActivity is {} success)activityHub?.Finish(success,ActivityOutcome.Completed);activityHub?.ResolveSftpLockFailures();}
        catch(Exception e) when(e is not OutOfMemoryException)
        {
            if(openingEpoch!=storageEpoch)return;
            var safe=e is CryptographicException?ActivityError.FromCode("PASSWORD_NOT_ACCEPTED"):SafeActivityFailure("storage_password_check",e);
            if(safe.Code=="PASSWORD_NOT_ACCEPTED"){unlockRetryDelay.Failed(Environment.TickCount64);rejectedUnlockAttempts++;}
            if(unlockActivity is {} failed)activityHub?.Finish(failed,ActivityOutcome.Failed,safe,attempt:safe.Code=="PASSWORD_NOT_ACCEPTED"?rejectedUnlockAttempts:null);
            if(core.Remote!=null)await LockSftp();
            else if(reconnect)await ShowErrorPrompt("Reconnect failed",safe.Title+" "+safe.Fix);
            ShowUnlockFailure(password,safe.Code);
        }
        finally {storageBusy=false;RefreshNavigationState();refreshUnlockDelay?.Invoke();_=StartupBalances();_=StartBackgroundHistory();}
    }
    private async Task LockSftp()
    {
        if(profileStorageMove is {} moving && profileStorageMoveFinished is {} completion)
        {
            moving.Cancel();
            await completion.Task;
        }
        if(sftpLocked&&storageLocking)return;
        if(!core.RemoteRequired&&!ApplicationLockStore.HasCredential&&!ApplicationLockStore.Enabled)return;
        if(!sftpLocked){guideSawLock=true;guideSawSftpLock=core.Remote!=null;RecordActivity("lock","PROFILE_LOCKED");}
        reopenProfileStorage=profileStorageFormOpen;
        sftpLocked=true;storageEpoch++;navigationGeneration++;CancelOperation();dismissFormDialog?.Invoke();dismissErrorPrompt?.Invoke();ResetHistory();ErrorOverlay.Visibility=Visibility.Collapsed;ErrorPromptTitle.Text=ErrorPromptMessage.Text="";foreach(var element in Descendants(this).OfType<FrameworkElement>())if(element.ContextMenu is {} menu)menu.IsOpen=false;ToolTipService.SetIsEnabled(AppContent,false);ClearSecrets();records.Clear();balances.Clear();balanceTimes.Clear();verified.Clear();providers.Clear();recipients=new(1,0,[]);addressBookView=null;selectedContact=null;contactSearch="";contactNetwork="all";selectedId=walletId=null;dashboard=null;recordList=null;inspector=null;organization=new();FooterStates.Children.Clear();
        backupWarningSession=null;backupWarning=null;
        ResetMonitor();ClearActivityReferences();var session=core.Remote;core.Remote=null;
        var disconnect=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if(session!=null){storageLocking=true;storageDisconnect=disconnect.Task;}
        ShowSftpUnlock();
        await coreGate.WaitAsync();
        try
        {
            if(session!=null)
            {
                await Task.Run(session.Dispose);
                if(session.LeaseReleaseNeedsAttention)
                    RecordActivity("sftp_connect","SFTP_LEASE_RELEASE_UNCONFIRMED",ActivityOutcome.Warning,"sftp");
            }
        }
        finally{coreGate.Release();ClearTemporaryRecoveryArchive();if(session!=null){storageLocking=false;disconnect.TrySetResult();refreshUnlockDelay?.Invoke();}}
    }
    private void LoadRemoteProviders()
    {
        byte[]? bytes=core.Remote?.ReadDesktop("desktop/providers.dpapi");providers=[];ProviderSettingsStore.AutoCheckMinutes=20;if(bytes==null){providers["monero"]=ProviderCatalog.DefaultMonero();providers["tron"]=ProviderCatalog.DefaultTron();return;}
        byte[] plain=System.Security.Cryptography.ProtectedData.Unprotect(bytes,null,System.Security.Cryptography.DataProtectionScope.CurrentUser);
        try{providers=ProviderSettingsStore.Decode(plain);}finally{CryptographicOperations.ZeroMemory(plain);CryptographicOperations.ZeroMemory(bytes);}
    }
    private static byte[] AppearanceSnapshot()=>JsonSerializer.SerializeToUtf8Bytes(new {theme=FluentTheme.Mode,close_to_tray=FluentTheme.CloseToTray,notify_transactions=FluentTheme.NotifyTransactions,date_format=FluentTheme.DateFormat,time_format=FluentTheme.TimeFormat,usb_files=FluentTheme.UseUsbFiles,fiat_currency=FluentTheme.FiatCurrency,text_scale=FluentTheme.TextScalePercent,font_size=FluentTheme.BaseFontSize,font_family=FluentTheme.FontFamilyName,navigation_font_family=FluentTheme.NavigationFontFamilyName,navigation_font_size=FluentTheme.NavigationFontSize,table_font_family=FluentTheme.TableFontFamilyName,table_font_size=FluentTheme.TableBaseFontSize,table_layout_version=2,wallet_columns=FluentTheme.WalletColumns,transaction_columns=FluentTheme.TransactionColumns});
    private async Task SaveRemoteAppearance()
    {
        if(core.Remote is {} session){await session.WriteDesktopAsync("desktop/appearance.json",AppearanceSnapshot());}
    }
    private void LoadRemoteAppearance(SftpProfileSession session)
    {
        byte[]? bytes=session.ReadDesktop("desktop/appearance.json");if(bytes==null)return;
        try {using var doc=JsonDocument.Parse(bytes);FluentTheme.SetBackgroundOptions(doc.RootElement.TryGetProperty("close_to_tray",out var close)&&close.ValueKind==JsonValueKind.True,doc.RootElement.TryGetProperty("notify_transactions",out var notify)&&notify.ValueKind==JsonValueKind.True,false);FluentTheme.ReadTypography(doc.RootElement,this);FluentTheme.ReadDateTimeFormats(doc.RootElement);FluentTheme.ReadWalletColumns(doc.RootElement);FluentTheme.ReadTransactionColumns(doc.RootElement);if(doc.RootElement.TryGetProperty("fiat_currency",out var fiat))FluentTheme.SetFiatCurrency(fiat.GetString()??"USD",false);if(doc.RootElement.TryGetProperty("theme",out var theme))FluentTheme.SetMode(this,theme.GetString()??"light",false);if(doc.RootElement.TryGetProperty("usb_files",out var usb)&&usb.ValueKind is JsonValueKind.True or JsonValueKind.False)FluentTheme.SetFileTransport(usb.GetBoolean(),false);}
        finally {CryptographicOperations.ZeroMemory(bytes);}
    }
    private void UpdateStorageIndicator()
    {
        UpdateProfileFooter();
        if(core.Remote != null) UpdateFooterStates();
    }
    private CheckBox SftpClassicalOption(Panel panel)
    {
        var option = new CheckBox { Content = T("Allow classical key exchange (not post-quantum)"),
            Margin = new(0, 8, 0, 8), IsChecked = false };
        option.ToolTip = "Only applies to the host, port and fingerprint verified for this connection.";
        panel.Children.Add(option);
        return option;
    }

    private static string SafeStorageError(Exception e)=>e switch
    {
        CryptographicException=>"WalletVault could not unlock with this PC password. Check keyboard layout and Caps Lock, then try again.",
        Renci.SshNet.Common.SshAuthenticationException=>"SFTP authentication failed. Check the account password or installed public key.",
        Renci.SshNet.Common.SshOperationTimeoutException=>"The SFTP server did not respond in time. Check server connectivity.",
        Renci.SshNet.Common.SftpPermissionDeniedException=>"The SFTP account has insufficient permission for this directory or file.",
        Renci.SshNet.Common.SftpPathNotFoundException=>"The SFTP directory or file was not found.",
        Renci.SshNet.Common.SshConnectionException=>"SFTP connection or server identity check failed. Verify the host fingerprint and connectivity.",
        Renci.SshNet.Common.SshException when ActivityError.FromFailure("backup_upload",e.Message).Code=="SFTP_DISK_FULL"=>"The SFTP server reported insufficient space. Free space and retry.",
        IOException or InvalidDataException or InvalidOperationException=>e.Message,
        _=>"SFTP operation failed. Check the server and connection settings."
    };
}

public partial class MainWindow
{
    private async Task ApplyRemoteRestoredSettings()
    {
        var session=core.Remote!;using var operation=await session.AcquireProfileAsync();var snapshot=session.Snapshot();var files=snapshot["files"]!.AsObject();
        bool changed=false;
        foreach(var (restored,destination) in new[]{("restored-providers.dpapi","desktop/providers.dpapi"),("restored-operations.jsonl","desktop/logs/operations.jsonl"),("restored-appearance.json","desktop/appearance.json")}) {
            if(files[restored] is {} value){files[destination]=value.DeepClone();files.Remove(restored);changed=true;}
        }
        if(changed)await session.CommitAsync(snapshot,cause:"restore_full");
    }
}
