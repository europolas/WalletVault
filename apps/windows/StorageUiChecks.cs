using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
namespace WalletVault;
public partial class MainWindow
{
    private Func<string?>? qaLocalBackupFolder;
    private async Task<bool> RunStorageUiChecks()
    {
        Left=0;Top=0;Width=1120;Height=720;
        using var recipeKey=new SftpKeySelection();
        recipeKey.Generate();
        storageSetupPublicKey=recipeKey.PublicKey;
        var dialog=CreateSftpServerDialog();
        dialog.Loaded+=async(_,_)=> {
            try {
                await Task.Delay(500);dialog.UpdateLayout();await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                if(!dialog.Commands.Text.Contains("ChrootDirectory /srv/walletvault")||!dialog.Commands.Text.Contains(storageSetupPublicKey))throw new InvalidOperationException("Server recipe differs from generated app public key.");
                ScreenCapture.Save(dialog,Path.Combine(AppContext.BaseDirectory,"ui-wpf-sftp-server-guide.png"));
                dialog.Method.SelectedIndex=1;dialog.UpdateLayout();await Task.Delay(300);await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                if(!dialog.Commands.Text.Contains("NOT a chroot"))throw new InvalidOperationException("No-admin recipe omits its security limitation.");
                ScreenCapture.Save(dialog,Path.Combine(AppContext.BaseDirectory,"ui-wpf-sftp-no-admin-guide.png"));
                dialog.Method.SelectedIndex=dialog.Method.Items.Count-1;if(!dialog.Commands.Text.Contains("NOT an independent recovery backup"))throw new InvalidOperationException("Recovery guidance missing.");
            } catch(Exception e) {File.WriteAllText(Path.Combine(AppContext.BaseDirectory,"ui-wpf-storage-error.txt"),e.ToString());}
            finally {dialog.Close();}
        };dialog.ShowDialog();
        if(File.Exists(Path.Combine(AppContext.BaseDirectory,"ui-wpf-storage-error.txt")))throw new InvalidOperationException("Storage guidance UI check failed.");
        string? fixture=Environment.GetEnvironmentVariable("WV_SFTP_UI_FIXTURE");
        if(fixture==null){Navigate("wallets");return false;}
        var settings=JsonSerializer.Deserialize<SftpConnectionSettings>(File.ReadAllBytes(fixture))!;
        var files=new JsonObject();foreach(string path in Directory.EnumerateFiles(CoreClient.DataRoot,"*.wvlt",SearchOption.AllDirectories))files[Path.GetRelativePath(CoreClient.DataRoot,path).Replace('\\','/')]=Convert.ToBase64String(File.ReadAllBytes(path));
        files["vault.credential"]=Convert.ToBase64String(File.ReadAllBytes(Path.Combine(fixtureRoot!,"security-onboarding","vault.credential")));
        var priorProviders=providers.ToDictionary(k=>k.Key,v=>v.Value.Copy());double width=Width,height=Height;
        string priorTheme=FluentTheme.Mode;bool priorUsb=FluentTheme.UseUsbFiles;
        string localAppearance=Path.Combine(AppContext.BaseDirectory,"ui-test-appearance.json");byte[] localAppearanceBefore=File.ReadAllBytes(localAppearance);
        const string password="Synthetic security onboarding password 0320!";
        string localBackupFolder=Path.Combine(Path.GetTempPath(),"WalletVault-copy-ui-"+Guid.NewGuid().ToString("N"));
        storageTimer.Stop();
        try {
            core.Remote=await SftpProfileSession.CreateAsync(settings,password,JsonSerializer.SerializeToUtf8Bytes(new{files}));core.RemoteRequired=true;sftpLocked=false;storageInteraction=Environment.TickCount64;
            await RefreshRecords();paired=true;Width=1120;Height=720;Navigate("wallets");UpdateLayout();await Task.Delay(200);
            if(dashboard == null || !priorityStrip.Children.Contains(statusButtons["profile"])) throw new InvalidOperationException("SFTP status is missing from the shared status bar.");
            ScreenCapture.Save(this,Path.Combine(AppContext.BaseDirectory,"ui-wpf-sftp-connected.png"));
            Navigate("phone");var options=ShowProfileStorageDialog();UpdateLayout();
            Descendants(FormDialogHost).OfType<Expander>().Single().IsExpanded=true;UpdateLayout();
            var saveCopy=Descendants(FormDialogHost).OfType<Button>().Single(b=>AutomationProperties.GetName(b)=="Save local backup settings");
            var chooseCopy=Descendants(FormDialogHost).OfType<CheckBox>().Single(c=>AutomationProperties.GetName(c)=="Also save an encrypted backup on this PC");
            if(saveCopy.IsEnabled)throw new InvalidOperationException("Unchecked local backup settings can be saved.");
            chooseCopy.IsChecked=true;UpdateLayout();qaLocalBackupFolder=()=>"";saveCopy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            for(int i=0;i<200&&ErrorOverlay.Visibility!=Visibility.Visible;i++)await Task.Delay(25);
            if(ErrorOverlay.Visibility!=Visibility.Visible||ErrorPromptTitle.Text!="Local backup settings were not saved"||core.Remote!.Settings.LocalBackupEnabled)throw new InvalidOperationException("Missing backup folder did not show a modal without changing settings.");
            ErrorPromptOk.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await Task.Delay(50);qaLocalBackupFolder=()=>localBackupFolder;
            saveCopy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            for(int i=0;i<200&&core.Remote!.LastLocalBackup==null;i++)await Task.Delay(25);
            if(!core.Remote!.Settings.LocalBackupEnabled||core.Remote.LocalBackupError!=null||!File.Exists(Path.Combine(localBackupFolder,LocalSftpBackup.FileName(core.Remote.Settings.LocalBackupId))))throw new InvalidOperationException("The local backup checkbox did not save a real encrypted copy.");
            var copyScroll=Descendants(FormDialogOverlay).OfType<ScrollViewer>().First();var copyHeading=Descendants(FormDialogHost).OfType<TextBlock>().Single(t=>t.Text=="Local encrypted backup");copyScroll.ScrollToVerticalOffset(copyScroll.VerticalOffset+copyHeading.TranslatePoint(new Point(),copyScroll).Y-16);
            await Dispatcher.InvokeAsync(()=>UpdateLayout(),System.Windows.Threading.DispatcherPriority.ApplicationIdle);await Task.Delay(200);UpdateLayout();
            if(saveCopy.TranslatePoint(new Point(0,saveCopy.ActualHeight),copyScroll).Y>copyScroll.ActualHeight+1)throw new InvalidOperationException("Local backup settings action is clipped.");
            ScreenCapture.Save(this,Path.Combine(AppContext.BaseDirectory,"ui-wpf-sftp-local-backup-connected.png"));
            qaLocalBackupFolder=null;closeFormDialog!.Invoke();await options;
            Navigate("wallets");UpdateLayout();
            Width=900;Height=640;UpdateLayout();await Task.Delay(150);ScreenCapture.Save(this,Path.Combine(AppContext.BaseDirectory,"ui-wpf-sftp-connected-minimum.png"));
            Navigate("appearance");UpdateLayout();await Task.Delay(50);Descendants(ContentHost).OfType<ComboBox>().Single(c=>System.Windows.Automation.AutomationProperties.GetName(c)=="Theme").SelectedIndex=1;
            async Task WaitAppearance(Func<JsonElement,bool> ready) {for(int i=0;i<200;i++){byte[]? current=core.Remote?.ReadDesktop("desktop/appearance.json");if(current!=null){using var doc=JsonDocument.Parse(current);if(ready(doc.RootElement))return;}await Task.Delay(25);}throw new InvalidOperationException("SFTP appearance save did not finish.");}
            await WaitAppearance(d=>d.GetProperty("theme").GetString()=="dark");
            Navigate("connection");UpdateLayout();await Task.Delay(50);Descendants(ContentHost).OfType<ComboBox>().Single().SelectedIndex=0;
            await WaitAppearance(d=>!d.GetProperty("usb_files").GetBoolean());
            if(!File.ReadAllBytes(localAppearance).SequenceEqual(localAppearanceBefore))throw new InvalidOperationException("SFTP appearance settings were saved locally.");
            string memory=core.Remote.MemoryRoot;
            var pendingApi=new PasswordBox{Password="synthetic provider input"};
            var pendingDraft=new Dictionary<string,ProviderConnection>{{"ethereum",new ProviderConnection{ProviderId="disabled"}}};
            var savingSession=core.Remote!;var pausedSave=await savingSession.AcquireProfileAsync();
            var providerSave=SaveProviderDraft(pendingDraft,pendingApi);var lockDuringSave=LockSftp();
            try{for(int i=0;i<200&&savingSession.Connected;i++)await Task.Delay(25);if(savingSession.Connected)throw new InvalidOperationException("SFTP disposal did not start while the queued provider save was paused.");}
            finally{pausedSave.Dispose();}
            await Task.WhenAll(lockDuringSave,providerSave);
            if(providers.Count!=0||pendingApi.Password.Length!=0)throw new InvalidOperationException("A late provider save restored cleared state after lock.");
            UpdateLayout();await Task.Delay(150);
            if(records.Count!=0||Summary.Text!=""||Directory.Exists(memory))throw new InvalidOperationException("Locked SFTP profile retained records or a local directory.");
            ScreenCapture.Save(this,Path.Combine(AppContext.BaseDirectory,"ui-wpf-sftp-locked.png"));
            string diskFixtureRoot=CoreClient.DataRoot;
            try {CoreClient.DataRoot=Path.Combine(fixtureRoot!,"empty-sftp-lock-race");Directory.CreateDirectory(CoreClient.DataRoot);var entry=new PasswordBox{Password=password};var pending=UnlockSftp(entry);await LockSftp();await pending;if(!sftpLocked||core.Remote!=null||records.Count!=0||PrivacyOverlay.Visibility!=Visibility.Visible)throw new InvalidOperationException("A delayed SFTP unlock bypassed a newer lock.");}
            finally {CoreClient.DataRoot=diskFixtureRoot;}
            try {
                CoreClient.DataRoot=Path.Combine(fixtureRoot!,"empty-sftp-lock-race");
                FluentTheme.SetMode(this,"light",false);FluentTheme.SetFileTransport(true,false);
                var previousDisconnect=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                storageDisconnect=previousDisconnect.Task;
                storageLocking=true;
                var immediate=UnlockSftp(new PasswordBox{Password=password});
                if(immediate.IsCompleted)
                    throw new InvalidOperationException("Immediate SFTP unlock did not wait for lease cleanup.");
                storageLocking=false;
                previousDisconnect.TrySetResult();
                await immediate;
                if(core.Remote==null||records.Count!=7||FluentTheme.Mode!="dark"||FluentTheme.UseUsbFiles||PrivacyOverlay.Visibility!=Visibility.Collapsed||AppContent.Visibility!=Visibility.Visible||!core.Remote.Settings.LocalBackupEnabled||core.Remote.LastLocalBackup==null)throw new InvalidOperationException("Actual SFTP unlock did not restore records, settings and local backup choice.");
                UpdateLayout();await Task.Delay(250);await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                ScreenCapture.Save(this,Path.Combine(AppContext.BaseDirectory,"ui-wpf-sftp-restored-dark.png"));
            } finally {CoreClient.DataRoot=diskFixtureRoot;}
            var failed=core.Remote!;
            var outsideSettings=JsonSerializer.Deserialize<SftpConnectionSettings>(File.ReadAllBytes(fixture))!;
            using(var outside=new Renci.SshNet.SftpClient(new Renci.SshNet.ConnectionInfo(outsideSettings.Host,outsideSettings.Port,outsideSettings.User,new Renci.SshNet.PrivateKeyAuthenticationMethod(outsideSettings.User,new Renci.SshNet.PrivateKeyFile(new MemoryStream(Encoding.UTF8.GetBytes(outsideSettings.PrivateKey))))))) {
                outside.HostKeyReceived+=(_,e)=>e.CanTrust="SHA256:"+Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(e.HostKey)).TrimEnd('=')==settings.Fingerprint;
                storageHeartbeat=true;
                try {
                    await Task.Run(outside.Connect);outside.WriteAllText(settings.Directory+"/session.lock","synthetic changed lease");
                    await RunUiAction(()=>failed.WriteDesktopAsync("desktop/rejected-save.txt",[]));
                    if(!sftpLocked||core.Remote!=null||records.Count!=0||PrivacyOverlay.Visibility!=Visibility.Visible)throw new InvalidOperationException("A failed settings save left the profile visible until heartbeat.");
                    outside.DeleteFile(settings.Directory+"/session.lock");
                } finally {storageHeartbeat=false;}
            }
        } finally {storageTimer.Start();core.Remote?.Dispose();core.Remote=null;core.RemoteRequired=false;sftpLocked=false;DisplayUnlockedStorage();FluentTheme.SetMode(this,priorTheme,false);FluentTheme.SetFileTransport(priorUsb,false);Width=width;Height=height;providers=priorProviders;await RefreshRecords();paired=true;Navigate("wallets");if(Directory.Exists(localBackupFolder))Directory.Delete(localBackupFolder,true);}
        return true;
    }
}
