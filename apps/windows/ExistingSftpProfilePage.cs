using System.Windows;
using System.Windows.Controls;

namespace WalletVault;

public partial class MainWindow
{
    private void ShowExistingSftpProfile() => ShowExistingSftpProfile(null,null,null,null);

    private void ShowExistingSftpProfile(StackPanel? settingsBody, Action? back, Action? connected,
        (string Host,int Port,string User,string Folder)? draft)
    {
        if(busy||storageBusy||sftpLocked&&settingsBody==null)return;
        if(!sftpLocked&&(core.Remote!=null || records.Count!=0 || paired || standardProtection || missingLocalProfile!=null))
        {
            Notice("Open an existing server profile from an empty WalletVault profile. Make a full backup of the current profile before changing profiles.");
            return;
        }

        bool locked=sftpLocked;
        long epoch=storageEpoch;
        const string title="Connect existing SFTP profile";
        const string description="Open the encrypted working profile already on your server. It stays in the same folder.";
        var hostBody=settingsBody??FormBody(title,description);
        var origin=PageHost.Content;
        bool Current()=>epoch==storageEpoch && (settingsBody==null?ReferenceEquals(origin,PageHost.Content):LoginSettingsHost.IsVisible&&hostBody.IsVisible);
        void Back()
        {
            if(back!=null)back();
            else NavigateTo("wallets");
        }
        if(settingsBody==null)
        {
            BackButton.Visibility=Visibility.Visible;
            backInteraction=Back;
        }
        if(locked&&core.RemoteRequired&&File.Exists(SftpProfileSession.BootstrapPath))
        {
            hostBody.Children.Add(T("Unlock with the saved SFTP connection or update its settings to keep the verified revision history."));
            return;
        }
        var body=new StackPanel();
        hostBody.Children.Add(Card(body));
        TextBlock Section(string headingText)
        {
            var heading=T(headingText,"Caption");
            heading.FontWeight=FontWeights.SemiBold;
            body.Children.Add(heading);
            return heading;
        }
        Section("Server");
        var hostColumn=new StackPanel();
        var portColumn=new StackPanel();
        var userColumn=new StackPanel();
        var signInColumn=new StackPanel();
        var host=TextField(hostColumn,"Server host",draft?.Host??"");
        var port=TextField(portColumn,"Port",draft?.Port.ToString()??"");
        var user=TextField(userColumn,"SFTP user",draft?.User??"");
        var method=new AccessibleComboBox{ItemsSource=new[]{"Password","SSH key"},SelectedIndex=0};
        Field(signInColumn,"Sign in with",method);
        foreach(var field in new FrameworkElement[]{host,port,user,method})field.MinWidth=0;
        var hostError=FormValidationMessage(hostColumn);
        void Hint(TextBox field,string example)
        {
            var panel=(Panel)field.Parent;
            int index=panel.Children.IndexOf(field);
            panel.Children.Remove(field);
            var holder=new Grid { Margin=field.Margin };
            field.Margin=new(0);holder.Children.Add(field);
            var hint=T(example,"Caption");
            hint.Margin=new(12,0,6,0);hint.IsHitTestVisible=false;hint.VerticalAlignment=VerticalAlignment.Center;
            holder.Children.Add(hint);panel.Children.Insert(index,holder);
            void Update()=>hint.Visibility=field.Text.Length==0?Visibility.Visible:Visibility.Collapsed;
            field.TextChanged+=(_,_)=>Update();Update();
        }
        Hint(host,"sftp.example.com");Hint(port,"22");Hint(user,"username");
        var portError=FormValidationMessage(portColumn);
        var userError=FormValidationMessage(userColumn);
        body.Children.Add(StorageColumns((hostColumn,5),(portColumn,1)));
        body.Children.Add(StorageColumns((userColumn,1),(signInColumn,1)));
        var passwordFields=new StackPanel();
        var directoryColumn=new StackPanel();
        var accountPassword=SecretField(passwordFields,"SFTP password");accountPassword.MinWidth=0;
        var accountError=FormValidationMessage(passwordFields);
        var directory=TextField(directoryColumn,"Profile folder",draft?.Folder??"");directory.MinWidth=0;
        directoryColumn.Children.Remove(directory);
        var folderInput=new DockPanel();
        directory.Margin=new(0);folderInput.Children.Add(directory);Hint(directory,"/profile/name");
        directoryColumn.Children.Add(folderInput);
        var directoryError=FormValidationMessage(directoryColumn);
        var authColumn=new StackPanel();
        authColumn.Children.Add(passwordFields);
        var keyFields=new StackPanel{Visibility=Visibility.Collapsed};authColumn.Children.Add(keyFields);
        Action keyChanged=()=>{};
        var key=AddSftpKeyFields(keyFields,()=>{accountPassword.Clear();keyChanged();});
        var keyError=FormValidationMessage(keyFields);
        body.Children.Add(StorageColumns((authColumn,1),(directoryColumn,1)));
        method.SelectionChanged+=(_,_)=>
        {
            bool useKey=method.SelectedIndex==1;
            passwordFields.Visibility=useKey?Visibility.Collapsed:Visibility.Visible;
            keyFields.Visibility=useKey?Visibility.Visible:Visibility.Collapsed;
        };
        var advanced=new StackPanel();
        var classical=SftpClassicalOption(advanced);
        advanced.Children.Add(Compact(ActionButton("Open setup guide",()=>ShowSftpServerInstructions())));
        var advancedBox=new Expander{Header="Advanced",Content=advanced,Margin=new(0,12,0,0)};
        string? trustedHost=null, trustedKey=null;
        int trustedPort=0;
        async Task<SftpConnectionSettings> Connection()
        {
            int number=22;
            if(port.Text.Length!=0&&!int.TryParse(port.Text,out number))
                throw new SftpProfileFailure("SFTP_PORT_INVALID","Enter an SFTP port from 1 to 65535.");
            var settings=new SftpConnectionSettings{Host=host.Text.Trim(),Port=number,User=user.Text.Trim(),Directory=directory.Text.Trim(),
                Password=method.SelectedIndex==0?accountPassword.Password:"",PrivateKey=method.SelectedIndex==1?key.PrivateKey:""};
            settings.Validate(allowUnpinned:true);
            if(settings.Host==trustedHost&&settings.Port==trustedPort)settings.Fingerprint=trustedKey??"";
            if(!await ConfirmSftpIdentity(settings,Current)||!Current())throw new OperationCanceledException();
            (trustedHost,trustedPort,trustedKey)=(settings.Host,settings.Port,settings.Fingerprint);
            if(classical.IsChecked==true)settings.ClassicalExchangeIdentity=settings.ExchangeIdentity;
            return settings;
        }
        var browse=Compact(AsyncButton("Browse…",async()=>
        {
            try
            {
                var server=await Connection();
                try
                {
                    using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(45));
                    var found=await SftpProfileSession.InspectDestinationAsync(server,true,false,limit.Token,markProfiles:true);
                    if(!Current())return;
                    string path=found.Directory.TrimEnd('/');
                    var parent=path.LastIndexOf('/') is >0 and var slash?path[..slash]:"/";
                    var choices=new[]{parent,found.Directory}.Concat(found.Folders.Select(name=>path+"/"+name)).Distinct()
                        .Select(folder=>new { Path=folder, Label=found.ProfileFolders?.Contains(folder)==true
                            ? $"{folder} · WalletVault profile" : folder }).ToArray();
                    var picker=new ListBox{ItemsSource=choices,DisplayMemberPath="Label",SelectedValuePath="Path",
                        SelectedValue=found.Directory,MinHeight=80,MaxHeight=220};
                    bool picked=await ShowModalPrompt("Choose profile folder","Select the folder containing your WalletVault profile.",picker,
                        false,true,"Use folder",PromptKind.Information,picker,()=>picker.SelectedItem!=null);
                    if(picked&&picker.SelectedValue is string selected)
                        directory.Text=selected;
                }
                finally{server.Password=server.PrivateKey="";}
            }
            catch(OperationCanceledException){}
            catch(Exception error)when(error is not OutOfMemoryException){if(Current())await ShowErrorPrompt("Cannot browse SFTP folders",SafeStorageError(error));}
        }));
        browse.Margin=new(8,0,0,0);DockPanel.SetDock(browse,Dock.Right);folderInput.Children.Insert(0,browse);
        Section("Profile").Margin=new(0,12,0,0);
        var password=SecretField(body,"Existing PC password");
        body.Children.Add(advancedBox);
        var result=T("","Caption");body.Children.Add(result);
        var issue=FormValidationMessage(body);
        SftpProfileSession.ExistingProfile? reviewed=null;
        Button use=null!;
        ButtonFeedback testFeedback=null!;
        TextBlock ErrorField(string code)=>code switch
        {
            "SFTP_HOST_INVALID"=>hostError,
            "SFTP_PORT_INVALID"=>portError,
            "SFTP_USER_INVALID" or "SFTP_ROOT_NOT_ALLOWED"=>userError,
            "SFTP_DIRECTORY_INVALID" or "SFTP_DIRECTORY_MISSING"=>directoryError,
            "SFTP_PASSWORD_REQUIRED"=>method.SelectedIndex==0?accountError:keyError,
            _=>issue
        };
        async Task Execute(bool open)
        {
            if(!Current()||storageBusy||open&&reviewed==null)return;
            if(open&&File.Exists(SftpProfileSession.BootstrapPath))
            {
                if(await ShowConfirmationPrompt("Reconnect saved SFTP profile",
                    "Use the already verified connection and keep its revision history.","Reconnect saved SFTP profile"))
                    await ReconnectSavedSftpProfile();
                return;
            }
            storageBusy=true;body.IsEnabled=false;RefreshNavigationState();
            SftpConnectionSettings? settings=null;
            SftpProfileSession? session=null;
            try
            {
                foreach(var error in new[]{issue,hostError,portError,userError,accountError,directoryError,keyError})
                error.Visibility=Visibility.Collapsed;
                using var limit=new CancellationTokenSource(TimeSpan.FromMinutes(2));
                settings=await Connection();
                if(!Current())return;
                var (candidate,info)=await SftpProfileSession.ConnectExistingAsync(settings,password.Password,open?reviewed:null,limit.Token);
                session=candidate;
                if(!Current())return;
                if(!open)
                {
                    reviewed=info;
                    testFeedback.Show("Connected");
                    result.Text=$"This folder already contains a WalletVault profile. Revision {info.Revision} · {info.ModifiedUtc.ToLocalTime():yyyy-MM-dd HH:mm zzz} · {info.Bytes:N0} bytes.";
                    return;
                }
                var existingCore=new CoreClient{Remote=session,RemoteRequired=true};
                await existingCore.ExecuteAsync(new(){["action"]="storage_password_check",["password"]=password.Password},cancellation:limit.Token);
                if(!Current())return;
                if(!await ShowConfirmationPrompt("Use this server profile?",
                    "WalletVault will connect to the revision you reviewed. If this PC has no previous trusted revision, it cannot compare that revision with earlier server copies.",
                    "Use the server copy"))return;
                if(!Current())return;
                if(File.Exists(SftpProfileSession.BootstrapPath))
                    throw new IOException("The saved connection changed. Reopen this page to reconnect.");
                session.ActivateMigrationBootstrap();
                StorageModeStore.Save(true,retainsLocalCopy:masterPasswordConfigured||File.Exists(Path.Combine(CoreClient.DataRoot,"vault.credential")));
                core.Remote=session;session=null;settings=null;
                core.RemoteRequired=true;sftpLocked=false;storageEpoch++;
                password.Clear();
                connected?.Invoke();
                LoadRemoteProviders();LoadRemoteAppearance(core.Remote);LoadRemoteAppLock(core.Remote);
                await RefreshRecords();
                Navigate("wallets");DisplayUnlockedStorage();
                await ShowErrorPrompt("Server profile connected","The encrypted profile was opened from your server.",success:true);
                bool needsRebind=!standardProtection&&tpmShortEnabled&&records.Count>0;
                if(needsRebind)
                {
                    var first=records.Keys.First();
                    var binding=await Run(new(){["action"]="check_tpm_binding",["vault_id"]=first},notifyFailure:false);
                    if(binding==null&&lastOperationCode=="TPM_REBIND_REQUIRED")phoneSetupMissing=true;
                }
                bool changePhone=paired&&await ShowConfirmationPrompt("Server profile connected",
                    "If you reset or replaced your phone, recover its pairing with your recovery phrase and its original PIN.",
                    "Change phone");
                if(changePhone&&!sftpLocked)
                {
                    storageBusy=false;RefreshNavigationState();
                    ShowSecurityWorkspace("replace");
                }
            }
            catch(OperationCanceledException){}
            catch(Exception error)when(error is not OutOfMemoryException)
            {
                if(Current())ShowFormValidation(error is SftpProfileFailure failure?ErrorField(failure.Code):issue,SafeStorageError(error));
            }
            finally
            {
                if(session!=null)await Task.Run(session.Dispose);
                if(settings!=null)settings.Password=settings.PrivateKey="";
                body.IsEnabled=true;storageBusy=false;RefreshNavigationState();
                use.IsEnabled=reviewed!=null&&WizardFlowPage.HasPassword(password);
            }
        }
        var test=Compact(AsyncButton("Test connection",()=>Execute(false)));
        use=Compact(AsyncButton("Use this profile",()=>Execute(true),true));use.IsEnabled=false;
        testFeedback=new(test,"Test connection");
        WizardFlowPage.BindPcPasswordConfirmation(password,test,isDefault:false);
        void ClearReview()
        {
            reviewed=null;use.IsEnabled=false;result.Text="";testFeedback.Reset();
            foreach(var error in new[]{issue,hostError,portError,userError,accountError,directoryError,keyError})
                error.Visibility=Visibility.Collapsed;
        }
        keyChanged=ClearReview;
        password.PasswordChanged+=(_,_)=>ClearReview();accountPassword.PasswordChanged+=(_,_)=>ClearReview();
        foreach(var field in new[]{host,port,user,directory})field.TextChanged+=(_,_)=>ClearReview();
        method.SelectionChanged+=(_,_)=>ClearReview();
        classical.Checked+=(_,_)=>ClearReview();classical.Unchecked+=(_,_)=>ClearReview();
        ActionRow(body,test,use);
        ((FrameworkElement)body.Children[^1]).HorizontalAlignment=HorizontalAlignment.Right;
    }
}
