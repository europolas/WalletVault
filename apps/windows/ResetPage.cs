using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
namespace WalletVault;
public partial class MainWindow
{
    private bool resetEnrolling;
    private void ShowResetSettings()
    {
        var body=FormBody("Reset WalletVault","Return WalletVault to initial setup.");returnPage="settings";
        var remote=core.Remote;
        string resetDescription=remote==null
            ? "Make a full recovery backup before resetting.\n\nRemoved: the active local profile, wallet records, PC password, pairing, profile settings and saved SFTP connections. A paired reset also clears the phone’s WalletVault data.\n\nKept: independent backup archives, exported keys, previous local copies and external node databases."
            : $"Make a full recovery backup before resetting.\n\nReset only this PC – keep the server profile at {remote.Settings.Host}/{remote.Settings.Directory.TrimStart('/')}. This clears saved connections and active settings on this PC. Your server profile, its protection and your phone stay usable. Independent backups and previous local copies are kept.";
        var resetSummary=T(resetDescription);
        body.Children.Add(Card(resetSummary));
        var deleteServer=new CheckBox{Content="Also delete the server profile",Visibility=remote==null?Visibility.Collapsed:Visibility.Visible};
        deleteServer.SetResourceReference(ForegroundProperty,"ErrorBrush");body.Children.Add(deleteServer);
        var mode=new AccessibleComboBox{ItemsSource=standardProtection?new[]{"Confirm with your Standard second factor"}:paired?new[]{"Confirm with paired phone","Phone lost — PC password and secret phrase"}:new[]{"Reset this unpaired PC"},SelectedIndex=0};Field(body,"Reset confirmation",mode);
        var password=SecretField(body,WizardFlowPage.PcPasswordLabel);if(!masterPasswordConfigured)password.Visibility=Visibility.Collapsed;
        var phraseGroup=new StackPanel{Visibility=Visibility.Collapsed};var phrase=SecretField(phraseGroup,"24-word secret phrase (reset only)");body.Children.Add(phraseGroup);mode.SelectionChanged+=(_,_)=>phraseGroup.Visibility=mode.SelectedIndex==1?Visibility.Visible:Visibility.Collapsed;
        bool enrolled=core.Remote!=null?core.Remote.ReadDesktop("desktop/reset-recovery.json")!=null:File.Exists(Path.Combine(CoreClient.DataRoot,"desktop","reset-recovery.json"));
        var recovery=T(enrolled?"Lost-phone reset recovery is enabled. It only authorizes deletion and cannot unlock financial keys.":"Lost-phone reset needs a verifier enrolled once with the paired phone. Older profiles cannot validate the phrase from its word count/checksum alone. If the phone was already lost, restore a replacement phone using the existing recovery process first.","Caption");recovery.Margin=new Thickness(0,12,0,0);body.Children.Add(recovery);
        void AddResetAction(Button action)
        {
            if(masterPasswordConfigured)WizardFlowPage.BindPcPasswordConfirmation(password,action,isDefault:false);
            body.Children.Add(action);
        }
        if(paired&&!standardProtection)AddResetAction(Compact(AsyncButton("Enable / update lost-phone reset",async()=>{if(password.Password.Length==0){await ShowErrorPrompt("Enter the PC password","This enrolls the current phone recovery phrase for reset only.",password);return;}System.Text.Json.Nodes.JsonObject? result;resetEnrolling=true;try{result=await Run(new(){["action"]="app_reset",["mode"]="enroll",["password"]=password.Password,["delete_monero"]=false},[password],false);}finally{resetEnrolling=false;}if(result==null){await ShowErrorPrompt("Reset recovery was not enabled",lastOperationFailure??"Cancelled.");return;}ShowResetSettings();await ShowErrorPrompt("Reset recovery enabled","The PC password and enrolled phrase can authorize the profile deletion flow if the phone is lost. Re-enroll after changing the phone PIN or recovery phrase.",success:true);})));
        var monero=new CheckBox{Content="Keep Monero blockchain data",IsChecked=true,Margin=new Thickness(0,12,0,4)};body.Children.Add(monero);body.Children.Add(T("This option covers WalletVault-managed downloaded blocks on this PC. External node databases and backups are kept.","Caption"));
        var confirm=TextField(body,"Type RESET to confirm permanent removal");
        var reset=Compact(AsyncButton("Reset application",async()=>{
            if(confirm.Text!="RESET"){await ShowErrorPrompt("Reset was not started","Type RESET to confirm.",confirm);return;}
            if(masterPasswordConfigured&&password.Password.Length==0){await ShowErrorPrompt("PC password required","Enter the common PC password.",password);return;}
            bool removeServer=remote!=null&&deleteServer.IsChecked==true;
            bool keepServer=remote!=null&&!removeServer;
            if(removeServer)
            {
                var folder=new TextBox{MaxLength=512};
                AutomationProperties.SetName(folder,"Server folder path");
                if(!await ShowModalPrompt("Delete the SFTP profile?",
                    $"The working profile at {remote!.Settings.Host}{remote.Settings.Directory} will be permanently deleted. Type {remote.Settings.Directory} to confirm.",
                    folder,false,true,"Delete server profile",PromptKind.Warning,folder,()=>folder.Text==remote.Settings.Directory))return;
            }
            if(remote!=null&&!ReferenceEquals(core.Remote,remote))return;
            if(!keepServer&&paired&&mode.SelectedIndex==1&&!enrolled){await ShowErrorPrompt("Reset recovery is not enrolled","No data was removed. Enroll with the paired phone, or restore a replacement phone before resetting.");return;}
            if(!keepServer&&paired&&mode.SelectedIndex==1&&phrase.Password.Split(' ',StringSplitOptions.RemoveEmptyEntries).Length!=24){await ShowErrorPrompt("Secret phrase required","Enter the complete enrolled 24-word phrase. Never enter the phone PIN on the PC.",phrase);return;}
            storageBusy=localLocationChanging=true;
            try{CancelReadOperations();await Task.WhenAll(balanceJobs.Values.Where(j=>j.Running).Select(j=>j.Task));await guideSaveGate.WaitAsync();guideSaveGate.Release();
                if(keepServer)
                {
                    if(!ReferenceEquals(core.Remote,remote))return;
                    var verified=await Run(new(){["action"]="storage_password_check",["password"]=password.Password},[password],false);
                    if(verified!=null&&ReferenceEquals(core.Remote,remote))await FinishApplicationReset(false,monero.IsChecked!=true);
                    else await ShowErrorPrompt("PC reset did not finish",lastOperationFailure??"The profile connection changed.");
                    return;
                }
                var result=await Run(standardProtection ? new(){["action"]="configure_pc_protection",["operation"]=removeServer?"authorize_server_reset":"reset_standard",["method"]=monero.IsChecked!=true?"delete_monero":"",["password"]=password.Password} : new(){["action"]="app_reset",["mode"]=!paired?"unpaired":mode.SelectedIndex==1?"lost_phone":"phone",["password"]=password.Password,["recovery_phrase"]=phrase.Password,["delete_monero"]=monero.IsChecked!=true,["authorize_server_only"]=removeServer},[password,phrase],false);
                if(result==null){ShowResetSettings();await ShowErrorPrompt("Reset did not finish",lastOperationFailure??(removeServer?"Server deletion was not approved.":"Cancelled. No completion was confirmed. If the phone already finished, use Resume approved PC reset."));return;}
                if(result["reset_complete"]?.GetValue<bool>()==true&&
                    (!removeServer||result["remote_deletion_required"]?.GetValue<bool>()==true&&ReferenceEquals(core.Remote,remote)))
                    await FinishApplicationReset(result["phone_reset"]?.GetValue<bool>()==true,result["monero_blocks_deleted"]?.GetValue<bool>()==true,removeServer);
            }finally{storageBusy=localLocationChanging=false;RefreshNavigationState();}
        },true));AddResetAction(reset);
        void ResetScopeChanged()
        {
            bool auth=remote==null||deleteServer.IsChecked==true;
            mode.IsEnabled=auth;recovery.Visibility=auth?Visibility.Visible:Visibility.Collapsed;
            phraseGroup.Visibility=auth&&mode.SelectedIndex==1?Visibility.Visible:Visibility.Collapsed;
            resetSummary.Text=remote!=null&&auth
                ? $"Make a full recovery backup before resetting.\n\nReset this PC and delete the server profile at {remote.Settings.Host}{remote.Settings.Directory}. This permanently deletes the working server profile after separate confirmation. The phone, independent backups and previous local copies are kept."
                : resetDescription;
            string label=remote==null?"Reset application":auth?"Reset this PC and delete server profile":"Reset only this PC";
            reset.Content=T(label);
            AutomationProperties.SetName(reset,label);
        }
        deleteServer.Checked+=(_,_)=>ResetScopeChanged();deleteServer.Unchecked+=(_,_)=>ResetScopeChanged();ResetScopeChanged();
        if(remote==null&&File.Exists(Path.Combine(CoreClient.DataRoot,"reset.authorized")))AddResetAction(Compact(AsyncButton("Resume approved PC reset",async()=>{if(confirm.Text!="RESET")throw new InvalidOperationException("Type RESET before resuming.");storageBusy=localLocationChanging=true;try{var result=await Run(new(){["action"]="app_reset",["mode"]="resume",["password"]=password.Password,["delete_monero"]=false},[password],false);if(result!=null)await FinishApplicationReset(result["phone_reset"]?.GetValue<bool>()==true,result["monero_blocks_deleted"]?.GetValue<bool>()==true);}finally{storageBusy=localLocationChanging=false;RefreshNavigationState();}})));
    }
    private async Task FinishApplicationReset(bool phoneReset,bool deleteMonero=false,bool deleteServer=false)
    {
        string oldRoot=CoreClient.DataRoot;var remote=core.Remote;bool wasRemote=remote!=null;
        if(remote!=null){if(deleteServer)await remote.RemoveResetProfileAsync();core.Remote=null;await Task.Run(remote.Dispose);}
        ClearSecrets();fullGuideWindow?.Close();CancelReadOperations();ResetHistory();historyFilter=null;historyDirection="All";initialRecipient=null;sendFromAddressBook=false;sendView=null;records.Clear();organization=new();balances.Clear();balanceTimes.Clear();balanceJobs.Clear();verified.Clear();providers.Clear();recipients=new(1,0,[]);addressBookView=null;selectedContact=null;contactSearch="";contactNetwork="all";dashboard=null;recordList=null;inspector=null;backupWarningSession=null;backupWarning=null;starterSelection=1;starterExpanded.Clear();starterExpanded.Add("Protect your app");selectedId=walletId=null;paired=masterPasswordConfigured=offlineCreationAvailable=tpmShortEnabled=standardProtection=false;guideEvidence=new();guideScope=null;startupBalancesStarted=false;storageEpoch++;
        var cleanupRemaining=new List<string>();
        ResetMonitor();ClearActivityReferences();
        providerOutages.Clear();
        if(activityHub!=null)
        {
            try{await activityHub.ResetProfileHistoryAsync();}
            catch(Exception e)when(e is IOException or UnauthorizedAccessException){cleanupRemaining.Add("Old Activity history could not be removed from disk.");}
        }
        ProviderSettingsStore.AutoCheckMinutes=20;balanceAttempts.Clear();userPausedBalances.Clear();offlinePausedBalances.Clear();offlineSigning=false;refreshTotalsAllowedAt=0;
        if(deleteMonero&&moneroNode==null&&!testing)moneroNode=new MoneroNode();
        if(moneroNode!=null){try{if(deleteMonero)await moneroNode.DeleteDownloadedBlocks();else await moneroNode.Stop();}catch(IOException){cleanupRemaining.Add("WalletVault-managed Monero block data could not be removed; it was retained.");}}
        if(!testing){try{File.Delete(WindowSizeStore.FilePath);}catch(IOException){cleanupRemaining.Add("Window size preference could not be removed.");}}
        if(!testing){
            string nextRoot=wasRemote?Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"WalletVault","reset-"+Guid.NewGuid().ToString("N")):oldRoot;
            Directory.CreateDirectory(nextRoot);StorageModeStore.Save(false);
            LocalProfileLocationStore.Save(new(string.Equals(Path.GetFullPath(nextRoot),Path.GetFullPath(LocalProfileLocationStore.DefaultDirectory),StringComparison.OrdinalIgnoreCase),nextRoot,null,null,[]));CoreClient.DataRoot=nextRoot;
            var configurations=new List<string>{SftpProfileSession.BootstrapPath,SftpProfileSession.PendingPasswordPath,SftpProfileSession.BootstrapPath+".previous",SftpProfileSession.BootstrapPath+".login-display",LoginThemePath};
            pendingLoginTheme=null;
            string parent=Path.GetDirectoryName(SftpProfileSession.BootstrapPath)!;string prefix=Path.GetFileName(SftpProfileSession.BootstrapPath)+".before-local-restore-";
            if(Directory.Exists(parent))configurations.AddRange(Directory.EnumerateFiles(parent,prefix+"*").Where(p=>Guid.TryParseExact(Path.GetFileName(p)[prefix.Length..],"N",out _)));
            string anchors=SftpProfileSession.MigrationAnchorDirectory;
            if(Directory.Exists(anchors))
            {
                try
                {
                    LocalProfileLocationStore.RejectLinkedAncestors(anchors);
                    configurations.AddRange(Directory.EnumerateFiles(anchors,"*.json")
                        .Where(file=>System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(file),@"^[0-9a-f]{64}\.json$")));
                }
                catch(Exception error)when(error is IOException or UnauthorizedAccessException){cleanupRemaining.Add(anchors);}
            }
            var ownedLeases=SftpProfileSession.OwnedLeaseDirectory;
            if(Directory.Exists(ownedLeases))
            {
                try
                {
                    LocalProfileLocationStore.RejectLinkedAncestors(ownedLeases);
                    configurations.AddRange(Directory.EnumerateFiles(ownedLeases,"*.dpapi")
                        .Where(file=>System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(file),@"^[0-9a-f]{64}\.dpapi$")));
                }
                catch(Exception error)when(error is IOException or UnauthorizedAccessException){cleanupRemaining.Add(ownedLeases);}
            }
            profileStorageTrust=null;
            configurations.Add(ProfileStorageTrustPath);
            foreach(string path in configurations)try{if(File.Exists(path)){if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)throw new IOException("Linked settings copy was retained.");File.Delete(path);}}catch(Exception e)when(e is IOException or UnauthorizedAccessException){cleanupRemaining.Add(path);}
        }
        missingLocalProfile=null;core.RemoteRequired=sftpLocked=false;if(testing){string testAppearance=Path.Combine(AppContext.BaseDirectory,"ui-test-appearance.json");if(File.Exists(testAppearance))File.Delete(testAppearance);}FluentTheme.Initialize(this,testing);ConfigureBackgroundFeatures();AdaptNavigation();DisplayUnlockedStorage();ShowProtectionChoice();if(cleanupRemaining.Count>0){await ShowErrorPrompt("Profile reset; cleanup needs attention","Initial setup is available. Windows could not finish the following cleanup:\n\n"+string.Join("\n",cleanupRemaining));return;}
        await ShowErrorPrompt("WalletVault reset",wasRemote&&!deleteServer?"This PC was reset. The SFTP working profile and phone were kept. Select Connect existing SFTP to reopen the profile.":
            deleteServer?"The working profile was deleted from the SFTP server and this PC was reset. Independent backup archives remain.":
            phoneReset?"The PC profile and phone app data were reset. Start with a new PC password and phone setup.":"The PC profile was reset. Phone reset was not confirmed. Existing independent backups and exported keys remain.",success:true);
    }
}
