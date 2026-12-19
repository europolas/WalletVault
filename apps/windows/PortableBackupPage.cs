using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
namespace WalletVault;

public partial class MainWindow
{
    private readonly HashSet<string> temporaryRecoveryArchives=[];
    private bool recoveryCleanupRegistered;
    // The delayed probe is available only to the isolated native UI suite.
    private Func<SftpConnectionSettings,Task<string>>? archiveProbeForTest;
    private bool ArchiveFormCurrent(long epoch,long generation,object? origin)=>epoch==storageEpoch&&generation==navigationGeneration&&!sftpLocked&&IsCurrentForm(origin);
    private void RequireArchiveForm(long epoch,long generation,object? origin){if(!ArchiveFormCurrent(epoch,generation,origin))throw new OperationCanceledException();}
    private void ClearTemporaryRecoveryArchive()
    {
        foreach(string path in temporaryRecoveryArchives.ToArray())RemoveTemporaryRecoveryArchive(path);
    }
    private void RemoveTemporaryRecoveryArchive(string path)
    {
        if(!temporaryRecoveryArchives.Contains(path))return;
        try{File.Delete(path);temporaryRecoveryArchives.Remove(path);}catch(IOException){}catch(UnauthorizedAccessException){}
        // Keep failed cleanup tracked. Navigation, lock and close retry without
        // converting a successful financial recovery into a false failure.
    }
    private void TrackTemporaryRecoveryArchive(string path)
    {
        temporaryRecoveryArchives.Add(path);
        if(!recoveryCleanupRegistered){Closed+=(_,_)=>ClearTemporaryRecoveryArchive();recoveryCleanupRegistered=true;}
    }
    private (Func<Task<SftpConnectionSettings>> Read, PasswordBox Password, TextBlock Error) ArchiveConnectionFields(Panel parent,bool workingProfile=false)
    {
        long epoch=storageEpoch,generation=navigationGeneration;var origin=PageHost.Content;
        void RequireCurrent(){if(!workingProfile)RequireArchiveForm(epoch,generation,origin);}
        var active=workingProfile?null:core.Remote?.Settings;
        Expander? editConnection=null;
        if(active!=null)
        {
            var summary = new StackPanel();
            var heading = T("Saved SFTP connection", "Subtitle");
            heading.Margin = new Thickness(0, 0, 0, 8);
            summary.Children.Add(heading);
            summary.Children.Add(T($"{active.Host}:{active.Port} · {active.User}\n{active.Directory}","Caption"));
            var card = Card(summary);
            card.Margin = new Thickness(0, FormActionGap, 0, FormActionGap);
            parent.Children.Add(card);
            var fields=new StackPanel();editConnection=new Expander{Header="Use a different backup connection",Content=fields};
            parent.Children.Add(editConnection);parent=fields;
        }
        var host=TextField(parent,workingProfile?"Server host":"Backup server",active?.Host??"");
        var port=TextField(parent,workingProfile?"Port":"Backup server port",(active?.Port??22).ToString());
        var user=TextField(parent,workingProfile?"SFTP account":"Backup account",active?.User??"walletvault");
        parent.Children.Add(T("Use the dedicated SFTP account, never root. Root / sudo is only for running the server setup recipe in the administrator's console.","Caption"));
        var directory=TextField(parent,workingProfile?"Existing profile folder":"Existing backup directory",active?.Directory??"/profile");
        parent.Children.Add(T("For the recommended chroot recipe use /profile. The administrator sees the same directory as /srv/walletvault/profile on the server.","Caption"));
        var pin=TextField(parent,"Verified server fingerprint",active?.Fingerprint??"");
        var allowClassical = SftpClassicalOption(parent);
        var authentication=new AccessibleComboBox{ItemsSource=new[]{"SSH private key","SFTP account password"},SelectedIndex=active!=null&&active.PrivateKey.Length==0?1:0};Field(parent,"Backup authentication",authentication);authentication.Margin=new(0);
        var keyPanel=new StackPanel();var passwordPanel=new StackPanel();parent.Children.Add(keyPanel);parent.Children.Add(passwordPanel);
        var password=SecretField(passwordPanel,"Backup account password");
        var passwordError=FormValidationMessage(passwordPanel);
        password.PasswordChanged+=(_,_)=>passwordError.Visibility=Visibility.Collapsed;
        var key=AddSftpKeyFields(keyPanel,()=>password.Clear());
        void Authentication(){bool useKey=authentication.SelectedIndex==0;keyPanel.Visibility=useKey?Visibility.Visible:Visibility.Collapsed;passwordPanel.Visibility=useKey?Visibility.Collapsed:Visibility.Visible;if(useKey)password.Clear();}
        authentication.SelectionChanged+=(_,_)=>Authentication();Authentication();
        parent.Children.Add(Compact(AsyncButton("Server setup instructions",()=>{ShowSftpServerInstructions(backupOnly:true);return Task.CompletedTask;})));
        parent.Unloaded+=(_,_)=>{if(!ArchiveFormCurrent(epoch,generation,origin))password.Clear();};
        parent.Children.Add(T("A key generated on another form is not shared automatically. Save its private key there, then choose that file here, or generate a new key here and authorize its public key on the server. Optional: SFTP account password in Server setup instructions enables password login only for the dedicated account.","Caption"));
        if(!workingProfile)parent.Children.Add(T("Use a separate backup account/server where possible. Archives on the same server/account as the active profile do not protect against server loss or deletion. Connection secrets are not saved by this form.","Caption"));
        async Task<SftpConnectionSettings> Read(){
            RequireCurrent();
            if(active!=null && editConnection?.IsExpanded==false)
            {
                var saved=new SftpConnectionSettings{Host=active.Host,Port=active.Port,User=active.User,
                    Directory=active.Directory,Fingerprint=active.Fingerprint,PrivateKey=active.PrivateKey,Password=active.Password,ClassicalExchangeIdentity=active.ClassicalExchangeIdentity};
                saved.Validate();return saved;
            }
            if(!int.TryParse(port.Text,out int parsed))throw new InvalidDataException("Enter a valid SFTP port.");
            bool reuse=active!=null&&host.Text.Trim()==active.Host&&parsed==active.Port&&user.Text.Trim()==active.User&&pin.Text.Trim()==active.Fingerprint&&key.PrivateKey.Length==0&&password.Password.Length==0;
            var s=new SftpConnectionSettings{Host=host.Text.Trim(),Port=parsed,User=user.Text.Trim(),Directory=directory.Text.Trim(),Fingerprint=pin.Text.Trim(),PrivateKey=authentication.SelectedIndex==0?(reuse?active!.PrivateKey:key.PrivateKey):"",Password=authentication.SelectedIndex==1?(reuse?active!.Password:password.Password):""};
            try{
                if(authentication.SelectedIndex==1 && s.Password.Length==0)
                    throw new SftpArchiveStore.Failure("SFTP_PASSWORD_REQUIRED", "Enter the backup account password.");
                s.Validate(allowUnpinned:true);
                if(s.Fingerprint.Length==0){
                    string detected=testing&&archiveProbeForTest!=null?await archiveProbeForTest(s):await SftpProfileSession.ProbeFingerprintAsync(s);
                    RequireCurrent();
                    if(!await ShowConfirmationPrompt(workingProfile?"Confirm profile server identity":"Confirm backup server identity",$"Detected host key: {detected}\nCompare this fingerprint with your server console before continuing. No account authentication has occurred."))throw new OperationCanceledException();
                    RequireCurrent();pin.Text=s.Fingerprint=detected;
                }
                RequireCurrent();s.Validate();
                if (allowClassical.IsChecked == true) s.ClassicalExchangeIdentity = s.ExchangeIdentity;
                return s;
            }catch{s.PrivateKey=s.Password="";throw;}
        }
        return (Read,password,passwordError);
    }
    private async Task CreatePortableBackup()
    {
        long epoch=storageEpoch,generation=navigationGeneration;var origin=PageHost.Content;
        RequireArchiveForm(epoch,generation,origin);
        var result=await Run(new(){["action"]="backup_readiness"},notifyFailure:false);
        RequireArchiveForm(epoch,generation,origin);
        if(result==null){if(!lastOperationCancelled)Notice(lastOperationFailure??"Backup readiness could not be checked.",PromptKind.Error);return;}
        ShowPortableBackupForm();
    }
    private void ShowPortableBackupForm(int initialDestination=0)
    {
        var pageBody=FormBody("Create full WalletVault backup","Choose where to save the same encrypted, portable recovery archive.");
        NameSftpScrollArea();
        var body=new StackPanel();pageBody.Children.Add(body);
        body.Children.Add(T("This creates an independent archive; your current Local or SFTP working-profile location stays unchanged. Full restore is available only in an empty, unpaired profile.","Caption"));
        var destination=new AccessibleComboBox{ItemsSource=new[]{"Local file","SFTP server","Both local file and SFTP server"},SelectedIndex=Math.Clamp(initialDestination,0,2)};Field(body,"Destination",destination);destination.Margin=new(0);
        var local=new StackPanel();body.Children.Add(local);
        var archiveRow=new Grid();
        archiveRow.ColumnDefinitions.Add(new());
        archiveRow.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        Field(local,"Local archive",archiveRow);
        archiveRow.Margin=new(0);
        var path=new TextBox{IsReadOnly=true,MinWidth=0};
        path.SetResourceReference(MarginProperty,"TableControlGap");
        System.Windows.Automation.AutomationProperties.SetName(path,"Local archive");
        System.Windows.Automation.AutomationProperties.SetLabeledBy(path,System.Windows.Automation.AutomationProperties.GetLabeledBy(archiveRow));
        archiveRow.Children.Add(path);
        var pathError=FormValidationMessage(local);
        path.TextChanged+=(_,_)=>pathError.Visibility=Visibility.Collapsed;
        var chooseBackup = Compact(ActionButton("Choose backup file",()=>{var dialog=new SaveFileDialog{Filter="WalletVault full backup (*.wvbackup)|*.wvbackup",FileName=$"WalletVault-full-{DateTime.Now:yyyyMMdd-HHmmss}.wvbackup",OverwritePrompt=false};if(dialog.ShowDialog(this)==true)path.Text=dialog.FileName;}));
        chooseBackup.Margin=new(0);Grid.SetColumn(chooseBackup,1);archiveRow.Children.Add(chooseBackup);
        var remote=new StackPanel();body.Children.Add(remote);var (settings,serverPassword,serverPasswordError)=ArchiveConnectionFields(remote);
        var password=SecretField(body,WizardFlowPage.PcPasswordLabel);
        var passwordError=FormValidationMessage(body);
        password.PasswordChanged+=(_,_)=>passwordError.Visibility=Visibility.Collapsed;
        body.Children.Add(T(standardProtection ? "Recovery requires the backup PC password and one unused recovery code from the time of this backup." : "Full recovery still requires the archive PC password and a matching recovery phrase / phone PIN pair. A completed server upload is read back and verified before success is reported.","Caption"));
        var backupError=FormValidationMessage(body);
        CancellationTokenSource? uploadCancellation=null;
        var wizard=FrameForm(pageBody, () => { if (busy) CancelOperation(); else { uploadCancellation?.Cancel(); Navigate("backups"); } },
            new WizardStep("Choose the backup destination", "Save locally, to SFTP, or to both destinations."));
        void Toggle()
        {
            local.Visibility = destination.SelectedIndex == 1 ? Visibility.Collapsed : Visibility.Visible;
            remote.Visibility = destination.SelectedIndex == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (destination.SelectedIndex == 0)
                wizard.ReplaceFollowingSteps(new WizardStep("Create encrypted backup", "Save the encrypted archive to the selected local file."));
            else
                wizard.ReplaceFollowingSteps(
                    new("Verify SFTP connection", "Confirm the server fingerprint before using its credentials."),
                    new("Create and verify the backup", "WalletVault encrypts the archive and verifies any uploaded copy."));
        }
        destination.SelectionChanged += (_, _) => Toggle();
        Toggle();
        long epoch=storageEpoch,generation=navigationGeneration;var origin=PageHost.Content;
        var uploadStatus=T("", "Caption");uploadStatus.TextWrapping=TextWrapping.Wrap;
        var uploadProgress=new ProgressBar{Minimum=0,Maximum=100,Height=4, Margin=new Thickness(0,8,0,8)};
        var stopUpload=Compact(ActionButton("Stop upload",()=>uploadCancellation?.Cancel()));
        var uploadControls=new StackPanel{Visibility=Visibility.Collapsed};
        uploadControls.Children.Add(uploadStatus);uploadControls.Children.Add(uploadProgress);uploadControls.Children.Add(stopUpload);
        pageBody.Children.Add(uploadControls);
        pageBody.Unloaded+=(_,_)=>uploadCancellation?.Cancel();
        bool creating=false;
        Action updateConfirmation = null!;
        var create=AsyncButton("Create encrypted backup",async()=>{
            if(creating||busy||password.Password.Length==0||!ArchiveFormCurrent(epoch,generation,origin))return;
            backupError.Visibility=pathError.Visibility=passwordError.Visibility=serverPasswordError.Visibility=Visibility.Collapsed;
            if(destination.SelectedIndex!=1&&string.IsNullOrWhiteSpace(path.Text))
            {
                chooseBackup.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if(string.IsNullOrWhiteSpace(path.Text))return;
            }
            if(System.Text.Encoding.UTF8.GetByteCount(password.Password) is <12 or >1024)
            {
                ShowFormValidation(passwordError,"Enter the existing PC password (12 to 1024 UTF-8 bytes).");
                password.Focus();
                return;
            }
            creating=true;body.IsEnabled=false;
            string pcPassword=password.Password;
            bool serverPasswordEntered;
            using(var entered=serverPassword.SecurePassword)serverPasswordEntered=entered.Length>0;
            Guid? backupActivity=null;bool backupStarted=false,activityComplete=false,retainServerPassword=false,preserveInputs=false;
            string profileRoot=CoreClient.DataRoot;
            string? auditRoot=testing||core.RemoteRequired?null:profileRoot;
            void CompleteBackup(ActivityOutcome outcome,ActivityError? failure=null,bool coreFinishedActivity=false)
            {
                if(!backupStarted||activityComplete)return;
                activityComplete=true;
                RecordPortableBackupOutcome(coreFinishedActivity?null:backupActivity,outcome,failure,auditRoot);
            }
            bool keepLocal=true;string? output=null,savedLocalCopy=null;SftpConnectionSettings? connection=null;
            (TextBlock Field,string Message)? validation=null;
            try{
                bool sendRemote=destination.SelectedIndex!=0;keepLocal=destination.SelectedIndex!=1;
                if(keepLocal&&(string.IsNullOrWhiteSpace(path.Text)||File.Exists(path.Text)))
                    throw new CoreOperationException("BACKUP_DESTINATION_INVALID","Choose a new local archive filename. Existing files are never overwritten.");
                if(keepLocal&&Path.GetFullPath(path.Text).StartsWith(Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"WalletVault"))+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
                    throw new CoreOperationException("BACKUP_DESTINATION_INVALID","Choose a backup location outside the WalletVault application folder.");
                output=keepLocal?path.Text:Path.Combine(Path.GetTempPath(),"WalletVault-full-"+Guid.NewGuid().ToString("N")+".wvbackup");
                connection=sendRemote?await settings():null;RequireArchiveForm(epoch,generation,origin);
                backupStarted=true;
                backupActivity=activityHub?.Start("backup_full");
                var result=await Run(new(){["action"]="backup_full",["output"]=output,["password"]=pcPassword},
                    retryInputs:[password,serverPassword],notifyFailure:false,activityOverride:backupActivity,deferActivityCompletion:true);
                pcPassword="";
                if(result==null)
                {
                    CompleteBackup(lastOperationCancelled?ActivityOutcome.Cancelled:ActivityOutcome.Failed,coreFinishedActivity:true);
                    if(!lastOperationCancelled&&BackupProfileCurrent(epoch,profileRoot))lastArchiveFailed=true;
                    if(!ArchiveFormCurrent(epoch,generation,origin)||lastOperationCancelled)return;
                    retainServerPassword=lastOperationCode=="PASSWORD_NOT_ACCEPTED";
                    preserveInputs=retainServerPassword;
                    validation=(retainServerPassword?passwordError:backupError,
                        retainServerPassword?WizardFlowPage.PcPasswordRejected:lastOperationFailure??"The backup could not be created.");
                    return;
                }
                int? skippedAuditLine=result["skipped_audit_line"]?.GetValue<int>();
                void CompleteCreatedArchive()=>CompleteBackup(skippedAuditLine.HasValue?ActivityOutcome.Warning:ActivityOutcome.Completed,
                    skippedAuditLine.HasValue?ActivityError.FromCode("BACKUP_AUDIT_PARTIAL"):null);
                string? name=null;
                if(keepLocal)
                {
                    if(connection==null)CompleteCreatedArchive();
                    if(BackupProfileCurrent(epoch,profileRoot))
                    {
                        if(backupActivity is {} subject)SetActivityFile(subject,Path.GetFullPath(output));
                        await ConfirmPortableBackup();
                    }
                }
                if(connection!=null&&!ArchiveFormCurrent(epoch,generation,origin))return;
                if(connection!=null){var uploadClock=System.Diagnostics.Stopwatch.StartNew();try{
                    using var upload=new CancellationTokenSource();uploadCancellation=upload;
                    long bytes=new FileInfo(output).Length;
                    uploadProgress.Value=0;uploadStatus.Text="Uploading encrypted backup…";uploadControls.Visibility=Visibility.Visible;
                    var progress=new Progress<long>(position=>{
                        if(!ReferenceEquals(uploadCancellation,upload))return;
                        int percent=(int)(position*100/bytes);
                        if(percent<=uploadProgress.Value)return;
                        uploadProgress.Value=percent;
                        if(percent==100)uploadStatus.Text="Verifying encrypted backup on the server…";
                        if(backupActivity is {} uploading)activityHub?.Progress(uploading,position,bytes,"Upload");
                    });
                    try{name=await Task.Run(()=>{using var store=new SftpArchiveStore(connection);return store.Upload(output,upload.Token,progress);});}
                    finally{uploadCancellation=null;uploadControls.Visibility=Visibility.Collapsed;}
                    if(backupActivity is {} uploaded){activityHub?.RecordStage(uploaded,ActivityStage.UploadAndVerify,ActivityOutcome.Completed,uploadClock.Elapsed);activityHub?.LogCode("BACKUP_VERIFIED","sftp",uploaded);}
                    CompleteCreatedArchive();
                }catch(Exception e)when(e is not OutOfMemoryException){
                    bool stopped=e is OperationCanceledException;
                    if(!stopped&&BackupProfileCurrent(epoch,profileRoot))lastArchiveFailed=true;
                    var outcome=stopped?ActivityOutcome.Cancelled:ActivityOutcome.Failed;
                    var failure=stopped?ActivityError.FromCode("USER_CANCELLED"):SafeActivityFailure("backup_upload",e);
                    retainServerPassword=failure.Code=="SFTP_DIRECTORY_MISSING";
                    if(backupActivity is {} failed)activityHub?.RecordStage(failed,ActivityStage.UploadAndVerify,outcome,uploadClock.Elapsed);
                    CompleteBackup(outcome,failure);
                    if(ArchiveFormCurrent(epoch,generation,origin))
                    {
                        string title=stopped?"Upload stopped":"Server backup was not confirmed";
                        string reason=stopped?"Upload was cancelled.":SafeStorageError(e);
                        if(keepLocal)
                            await ShowErrorPrompt(title,$"{reason}\n\nYour selected local archive is available at:\n{output}",kind:stopped?PromptKind.Warning:PromptKind.Error);
                        else if(await ShowConfirmationPrompt(title,
                            $"{reason}\n\nSave a local copy of this encrypted backup, or cancel to discard the temporary copy.","Save local copy") &&
                            ArchiveFormCurrent(epoch,generation,origin))
                        {
                            var saved=await SaveFailedUploadCopy(output);
                            if(saved!=null && ArchiveFormCurrent(epoch,generation,origin))
                            {
                                if(backupActivity is {} retained)SetActivityFile(retained,saved);
                                savedLocalCopy=saved;
                                await ConfirmPortableBackup();
                            }
                        }
                    }
                    return;
                }}
                if(name!=null&&BackupProfileCurrent(epoch,profileRoot))await ConfirmPortableBackup(uploaded:true);
                if(!ArchiveFormCurrent(epoch,generation,origin))return;
                await RefreshRecords();RequireArchiveForm(epoch,generation,origin);
                string message=name==null?$"Full encrypted backup saved: {output}":$"Full encrypted backup uploaded and verified: {name}"+(keepLocal?$"\nLocal copy: {output}":"");
                if(skippedAuditLine is int line)message+=line==0?"\nThe operations.jsonl audit log was unreadable or exceeded the size limit. Wallet data was backed up.":$"\nInvalid entries in operations.jsonl were omitted, beginning at line {line}. Wallet data was backed up.";
                ShowBackups();Notice(message,skippedAuditLine.HasValue?PromptKind.Warning:PromptKind.Success);
            }catch(OperationCanceledException){CompleteBackup(ActivityOutcome.Cancelled,ActivityError.FromCode("USER_CANCELLED"));throw;}
            catch(Exception error)when(error is not OutOfMemoryException)
            {
                var failure=SafeActivityFailure("backup_full",error);
                preserveInputs=!backupStarted&&(error is InvalidDataException or ArgumentException||
                    failure.Code is ("BACKUP_DESTINATION_INVALID" or "SFTP_PASSWORD_REQUIRED"));
                if(backupStarted){if(!activityComplete&&BackupProfileCurrent(epoch,profileRoot))lastArchiveFailed=true;}
                else if(!preserveInputs)RecordActivity("sftp_connect",failure.Code,ActivityOutcome.Failed);
                CompleteBackup(ActivityOutcome.Failed,failure);
                validation=(failure.Code switch{"SFTP_PASSWORD_REQUIRED"=>serverPasswordError,"BACKUP_DESTINATION_INVALID"=>pathError,_=>backupError},
                    error is CoreOperationException?error.Message:SafeStorageError(error));
            }
            finally{
                CompleteBackup(ActivityOutcome.Cancelled,ActivityError.FromCode("USER_CANCELLED"));
                pcPassword="";
                if(!preserveInputs)password.Clear();
                if(!retainServerPassword&&!preserveInputs)serverPassword.Clear();
                // The modal or a WPF re-template can clear the field during the core call.
                // Only return a value entered on this same, still unlocked form.
                else if(serverPasswordEntered&&connection is {Password.Length:>0}
                    &&ArchiveFormCurrent(epoch,generation,origin))
                    serverPassword.Password=connection.Password;
                if(connection!=null)connection.PrivateKey=connection.Password="";
                string? cleanupFailure=null;
                if(!keepLocal&&output!=null)
                {
                    try{File.Delete(output);}
                    catch(Exception error)when(error is IOException or UnauthorizedAccessException)
                    {
                        if(!sftpLocked)cleanupFailure=$"Could not remove the temporary encrypted backup at {output}.";
                    }
                }
                creating=false;body.IsEnabled=true;updateConfirmation();
                if(validation is {} issue && ArchiveFormCurrent(epoch,generation,origin))
                {
                    ShowFormValidation(issue.Field,issue.Message);
                    if (ReferenceEquals(issue.Field, passwordError)) { password.Focus(); password.SelectAll(); }
                    issue.Field.BringIntoView();
                }
                if(savedLocalCopy!=null && ArchiveFormCurrent(epoch,generation,origin))
                    await ShowErrorPrompt("Local backup saved",$"Encrypted backup saved to:\n{savedLocalCopy}"+
                        (cleanupFailure==null?"":"\n\n"+cleanupFailure),kind:cleanupFailure==null?PromptKind.Success:PromptKind.Warning);
                else if(cleanupFailure!=null)
                    Notice(cleanupFailure,PromptKind.Warning);
            }
        },true);
        updateConfirmation = WizardFlowPage.BindPcPasswordConfirmation(password, create, () => !creating);
        body.Children.Add(Compact(create));
    }

    private bool BackupProfileCurrent(long epoch,string root)=>
        epoch==storageEpoch&&!ActivityLocked&&string.Equals(root,CoreClient.DataRoot,StringComparison.OrdinalIgnoreCase);

    private void RecordPortableBackupOutcome(Guid? activity,ActivityOutcome outcome,ActivityError? error,string? auditRoot)
    {
        if(activity is {} id)activityHub?.Finish(id,outcome,error);
        if(auditRoot!=null)AppendOperationAudit(auditRoot,"backup_full",outcome==ActivityOutcome.Completed||
            outcome==ActivityOutcome.Warning&&error?.Code=="BACKUP_AUDIT_PARTIAL");
    }

    private async Task ConfirmPortableBackup(bool uploaded=false)
    {
        lastArchiveAt=DateTimeOffset.UtcNow;lastArchiveFailed=false;
        QueueActivityRefresh();
        if(core.Remote is {} active)
        {
            active.Settings.RecoveryExported=lastArchiveAt;
            try{active.PersistBootstrap();}
            catch(Exception error)when(error is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
            {activityHub?.LogCode("STORAGE_UNAVAILABLE");}
        }
        GuideComplete(9,"The complete encrypted archive was written. Off-device storage is not automatically verified.");
        if(uploaded)GuideFact("portable-archive-uploaded");
        await SaveActivityReferences();
    }

    private async Task<string?> SaveFailedUploadCopy(string temporary)
    {
        var picker=new SaveFileDialog { Filter="WalletVault full backup (*.wvbackup)|*.wvbackup",
            FileName=$"WalletVault-full-{DateTime.Now:yyyyMMdd-HHmmss}.wvbackup",OverwritePrompt=false };
        while(picker.ShowDialog(this)==true)
        {
            try
            {
                string destination=Path.GetFullPath(picker.FileName);
                File.Move(temporary,destination);
                return destination;
            }
            catch(Exception error)when(error is IOException or UnauthorizedAccessException)
            {
                if(!File.Exists(temporary))return null;
                await ShowErrorPrompt("Backup copy could not be saved","Choose a new file in a writable location.");
            }
        }
        return null;
    }

    private void RestorePortableBackupFromServer()
    {
        if(!RestoreDestinationIsEmpty){Notice(ActivityError.RestoreProfileNotEmpty);return;}
        var body=FormBody("Restore full backup from SFTP","Connect with an existing backup account or SSH key. The new phone receives the recovery phrase and PIN; this PC receives only the archive PC password.");
        NameSftpScrollArea();
        long epoch=storageEpoch,generation=navigationGeneration;object? origin=null;
        var (getSettings,_,_)=ArchiveConnectionFields(body);
        var currentProfileHelp=T("","Caption");currentProfileHelp.Visibility=Visibility.Collapsed;
        var connectProfile=Compact(ActionButton("Connect existing SFTP profile",ShowExistingSftpProfile));connectProfile.Visibility=Visibility.Collapsed;
        var archives=new AccessibleComboBox{DisplayMemberPath="Label"};Field(body,"Full recovery archive",archives);
        var errorText=T("", "Caption");errorText.TextWrapping=TextWrapping.Wrap;errorText.SetResourceReference(TextBlock.ForegroundProperty,"ErrorBrush");errorText.Visibility=Visibility.Collapsed;body.Children.Add(errorText);
        void ShowArchiveError(Exception error){if(ArchiveFormCurrent(epoch,generation,origin)){errorText.Text=SafeStorageError(error);errorText.Visibility=Visibility.Visible;}}
        body.Children.Add(currentProfileHelp);body.Children.Add(connectProfile);
        bool reading=false;Button list=null!,download=null!;
        void Reading(bool value){reading=value;body.IsEnabled=!value;list.IsEnabled=download.IsEnabled=!value;}
        list=AsyncButton("List full backups",async()=>{
            if(reading)return;RequireArchiveForm(epoch,generation,origin);errorText.Visibility=Visibility.Collapsed;Reading(true);SftpConnectionSettings? s=null;
            try{s=await getSettings();RequireArchiveForm(epoch,generation,origin);
                var (entries,currentAt)=await Task.Run(()=>{using var store=new SftpArchiveStore(s);return (store.List(),store.WorkingProfileModifiedUtc());});RequireArchiveForm(epoch,generation,origin);
                archives.ItemsSource=entries;archives.SelectedIndex=0;
                currentProfileHelp.Visibility=connectProfile.Visibility=Visibility.Collapsed;
                if(archives.Items.Count==0)
                {
                    currentProfileHelp.Text="No full backups here. Select the folder where you saved .wvbackup archives, or connect to the active current.wvs profile.";
                    currentProfileHelp.Visibility=connectProfile.Visibility=Visibility.Visible;
                }
                else if(currentAt is {} date && entries.All(item=>item.Modified.ToUniversalTime()<date))
                {
                    currentProfileHelp.Text="This folder also contains a newer working profile. Restoring an older archive leaves out changes made after that backup.";
                    currentProfileHelp.Visibility=connectProfile.Visibility=Visibility.Visible;
                }
            }catch(OperationCanceledException){}catch(Exception error)when(error is not OutOfMemoryException){ShowArchiveError(error);}
            finally{if(s!=null)s.PrivateKey=s.Password="";Reading(false);}
        });
        download=AsyncButton("Download and continue to recovery",async()=>{
            if(reading)return;RequireArchiveForm(epoch,generation,origin);
            if(archives.SelectedItem is not SftpArchiveStore.Archive archive){ShowArchiveError(new InvalidOperationException("Select a full backup first."));return;}
            errorText.Visibility=Visibility.Collapsed;
            Reading(true);SftpConnectionSettings? s=null;
            string output=Path.Combine(Path.GetTempPath(),"WalletVault-recovery-"+Guid.NewGuid().ToString("N")+".wvbackup");
            try{s=await getSettings();RequireArchiveForm(epoch,generation,origin);
                await Task.Run(()=>{using var store=new SftpArchiveStore(s);store.Download(archive.Name,output);});ClearTemporaryRecoveryArchive();TrackTemporaryRecoveryArchive(output);
                if(!ArchiveFormCurrent(epoch,generation,origin)){RemoveTemporaryRecoveryArchive(output);return;}
                await RestoreBackupFromPath(output,removeAfter:true);
            }catch(OperationCanceledException){RemoveTemporaryRecoveryArchive(output);}
            catch(Exception error)when(error is not OutOfMemoryException){RemoveTemporaryRecoveryArchive(output);ShowArchiveError(error);}
            finally{if(s!=null)s.PrivateKey=s.Password="";Reading(false);}
        },true);FinalActionRow(body,list,download);
        origin=FrameForm(body, () => { if (!busy) Navigate("backups"); else CancelOperation(); },
            new("Connect to SFTP", "Verify the host and choose the encrypted backup."),
            new("Download the archive", "Download the archive and inspect its structure."),
            new("Confirm the backup", "Enter its PC password."),
            new("Authorize recovery", "Approve the recovery on your phone or with a Standard recovery code."),
            new("Load the restored profile", "Review the restored records."));
    }
}
