using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
namespace WalletVault;
public partial class MainWindow
{
    private async Task CheckPortableBackupLifetimes(Action<string> save)
    {
        if(!testing)throw new InvalidOperationException("Isolated UI mode required.");
        string priorRoot=CoreClient.DataRoot;bool priorPaired=paired,priorMaster=masterPasswordConfigured;
        var priorProviders=providers.ToDictionary(p=>p.Key,p=>p.Value.Copy());
        string root=Path.Combine(fixtureRoot!,"portable-archive-lifetimes");Directory.CreateDirectory(root);
        File.Copy(Path.Combine(fixtureRoot!,"security-onboarding","vault.credential"),Path.Combine(root,"vault.credential"));
        // Deliberately stops the real core AFTER its password check, before any
        // financial/phone/backup operation. Never contacts an SFTP account.
        File.WriteAllText(Path.Combine(root,"phone.pairing"),"{}");
        const string password="Synthetic security onboarding password 0320!";
        string fingerprint="SHA256:"+Convert.ToBase64String(new byte[32]).TrimEnd('=');
        async Task Until(Func<bool> done){var timer=System.Diagnostics.Stopwatch.StartNew();while(!done()){if(timer.Elapsed>TimeSpan.FromSeconds(35))throw new InvalidOperationException("Portable archive lifecycle check timed out.");await Task.Delay(25);}}
        T Named<T>(string name)where T:FrameworkElement{UpdateLayout();return Descendants(PageHost).OfType<T>().Single(x=>AutomationProperties.GetName(x)==name);}
        void Server(){Named<TextBox>("Backup server").Text="127.0.0.1";Named<TextBox>("Backup server port").Text="1";Named<ComboBox>("Backup authentication").SelectedIndex=1;Named<PasswordBox>("Backup account password").Password="Synthetic unused server password";}
        void Create(string output){ShowPortableBackupForm();Named<ComboBox>("Destination").SelectedIndex=2;Named<TextBox>("Local archive").Text=output;Named<PasswordBox>(WizardFlowPage.PcPasswordLabel).Password=password;Server();}
        void Unlocked(){sftpLocked=false;core.RemoteRequired=false;DisplayUnlockedStorage();}
        async Task SelectPopupOption(string name,int index,string expected)
        {
            var combo=Named<ComboBox>(name);
            combo.IsDropDownOpen=true;
            await Dispatcher.InvokeAsync(()=>UpdateLayout(),System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            if(combo.ItemContainerGenerator.ContainerFromIndex(index) is not ComboBoxItem item||
                UIElementAutomationPeer.CreatePeerForElement(item) is not {} peer||
                peer.GetName()!=expected||peer.GetPattern(PatternInterface.SelectionItem) is not ISelectionItemProvider selector||
                selector.SelectionContainer==null)
                throw new InvalidOperationException($"Backup popup item lacks native selection automation: {name}.");
            selector.Select();
            if(combo.SelectedIndex!=index||combo.IsDropDownOpen)
                throw new InvalidOperationException($"Backup popup did not select and close: {name}.");
        }
        try{
            CoreClient.DataRoot=root;Unlocked();Navigate("backups");
            ShowPortableBackupForm();
            await SelectPopupOption("Destination",1,"SFTP server");
            await SelectPopupOption("Backup authentication",1,"SFTP account password");
            string validationOutput=Path.Combine(root,"validation.wvbackup");Create(validationOutput);
            var validationPassword=Named<PasswordBox>(WizardFlowPage.PcPasswordLabel);
            var serverPassword=Named<PasswordBox>("Backup account password");
            var validationButton=Named<Button>("Create encrypted backup");
            var beforeValidation=activityHub?.Items.Select(i=>i.Id).ToHashSet()??[];
            int errorsBefore=activityHub?.UnseenFailureCount??0;
            int logsBefore=activityHub?.Logs.Count??0;
            void NoValidationActivity()
            {
                if(activityHub?.Items.Any(i=>!beforeValidation.Contains(i.Id)&&i.Action=="backup_full")==true||
                    (activityHub?.UnseenFailureCount??0)!=errorsBefore||(activityHub?.Logs.Count??0)!=logsBefore)
                    throw new InvalidOperationException("Input validation produced a backup Activity entry or log.");
            }
            bool Shows(string message)=>Descendants(PageHost).OfType<TextBlock>().Any(t=>t.IsVisible&&t.Text.Contains(message,StringComparison.Ordinal));
            validationPassword.Clear();
            if(validationButton.IsEnabled||!validationButton.IsDefault)throw new InvalidOperationException("An empty PC password enabled Create encrypted backup.");
            validationButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if(Shows("12 to 1024 UTF-8 bytes")||serverPassword.Password.Length==0)throw new InvalidOperationException("An empty password started validation or cleared the server password.");
            NoValidationActivity();
            save("ui-wpf-portable-backup-missing-pc-password.png");
            var backupPath=Named<TextBox>("Local archive");
            validationPassword.Password=password;
            if(!validationButton.IsEnabled)throw new InvalidOperationException("Entering a PC password did not enable Create encrypted backup.");
            // An empty path deliberately opens a native Save dialog. Exercise
            // the inline destination error with a real collision instead.
            backupPath.Text=Path.Combine(root,"vault.credential");
            validationButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(()=>validationButton.IsEnabled);
            if(!Shows("Choose a new local archive filename")||serverPassword.Password.Length==0)
                throw new InvalidOperationException("An existing local backup filename was not shown inline or cleared the account password.");
            NoValidationActivity();
            backupPath.Text=validationOutput;
            const string wrongPassword="Synthetic wrong PC password 0350!";
            validationPassword.Password=wrongPassword;
            Named<TextBox>("Verified server fingerprint").Text=fingerprint;
            validationButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(()=>Shows(WizardFlowPage.PcPasswordRejected));
            if(!validationButton.IsEnabled||validationPassword.Password!=wrongPassword||serverPassword.Password.Length==0)
                throw new InvalidOperationException("The backup form lost the rejected password or SFTP input before the user could edit it.");
            save("ui-wpf-portable-backup-pc-password-rejected.png");
            validationPassword.Password=wrongPassword+" changed";
            if(Shows(WizardFlowPage.PcPasswordRejected)||!validationButton.IsEnabled)
                throw new InvalidOperationException("Editing the password did not dismiss its old error.");
            validationButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(()=>Shows(WizardFlowPage.PcPasswordRejected));
            validationPassword.Clear();
            if(validationButton.IsEnabled||Shows(WizardFlowPage.PcPasswordRejected)||serverPassword.Password.Length==0||backupPath.Text!=validationOutput)
                throw new InvalidOperationException("Clearing the password left a stale error, enabled backup, or changed the destination.");
            beforeValidation=activityHub?.Items.Select(i=>i.Id).ToHashSet()??[];
            errorsBefore=activityHub?.UnseenFailureCount??0;
            logsBefore=activityHub?.Logs.Count??0;
            serverPassword.Clear();
            validationPassword.Password=password;
            validationButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(()=>validationButton.IsEnabled);
            if(!Shows("Enter the backup account password.")||File.Exists(validationOutput)||
                activityHub?.Items.Any(i=>!beforeValidation.Contains(i.Id)&&i.Error?.Code=="UNKNOWN_APP")==true)
                throw new InvalidOperationException("SFTP validation created a file, omitted its inline field error, or recorded UNKNOWN_APP.");
            NoValidationActivity();
            save("ui-wpf-portable-backup-missing-sftp-password.png");
            string output=Path.Combine(root,"first-trust.wvbackup");Create(output);
            var input=Named<PasswordBox>(WizardFlowPage.PcPasswordLabel);var create=Named<Button>("Create encrypted backup");
            archiveProbeForTest=_=>Task.FromResult(fingerprint);
            create.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(()=>ErrorOverlay.Visibility==Visibility.Visible&&ErrorPromptTitle.Text=="Confirm backup server identity");
            if(input.IsEnabled)throw new InvalidOperationException("The backup form remained interactive during server identity confirmation.");
            save("ui-wpf-portable-backup-first-trust.png");
            ErrorPromptOk.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(()=>Shows("pair this desktop using the new private manual enrollment"));
            if(lastOperationFailure?.Contains("pair this desktop using the new private manual enrollment",StringComparison.Ordinal)!=true||File.Exists(output))throw new InvalidOperationException("First-trust continuation lost the scoped PC password or bypassed the expected synthetic pairing stop.");
            if(input.Password.Length!=0)throw new InvalidOperationException("The completed operation restored a password field.");
            // Actual callback + actual delayed probe: navigation or lock while it
            // waits must stop before the trust prompt, core backup or account authentication.
            foreach(string action in new[]{"create","list","download"})foreach(bool locked in new[]{false,true}){
                Unlocked();Navigate("backups");
                Button button;
                output=Path.Combine(root,action+"-"+locked+".wvbackup");
                if(action=="create"){Create(output);button=Named<Button>("Create encrypted backup");}
                else{
                    records.Clear();paired=masterPasswordConfigured=false;RestorePortableBackupFromServer();Server();
                    if(action=="download"){var files=Named<ComboBox>("Full recovery archive");files.ItemsSource=new[]{new SftpArchiveStore.Archive("WalletVault-synthetic.wvbackup",1024,DateTime.UtcNow)};files.SelectedIndex=0;}
                    button=Named<Button>(action=="list"?"List full backups":"Download and continue to recovery");
                }
                SftpConnectionSettings? copied=null;var probe=new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                archiveProbeForTest=s=>{copied=s;return probe.Task;};lastOperationFailure=null;
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await Until(()=>copied!=null);
                if(locked)await LockSftp();else Navigate("help");
                var current=PageHost.Content;string title=PageTitle.Text;probe.SetResult(fingerprint);
                await Until(()=>action=="create"?copied!.Password.Length==0:button.IsEnabled);await Task.Delay(50);
                if(!ReferenceEquals(current,PageHost.Content)||PageTitle.Text!=title||ErrorOverlay.Visibility==Visibility.Visible||File.Exists(output)||lastOperationFailure!=null||copied!.Password.Length!=0||copied.PrivateKey.Length!=0)throw new InvalidOperationException("A stale portable archive callback showed trust, used credentials, created output, or replaced the active page.");
                if(locked&&PrivacyOverlay.Visibility!=Visibility.Visible)throw new InvalidOperationException("A stale archive callback bypassed the privacy lock.");
            }
        }finally{
            archiveProbeForTest=null;ClearSecrets();CoreClient.DataRoot=priorRoot;Unlocked();providers=priorProviders;
            await RefreshRecords();paired=priorPaired;masterPasswordConfigured=priorMaster;Navigate("wallets");
        }
    }
}
