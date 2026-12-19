using System.Globalization;
using System.Security;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Path = System.IO.Path;
using Microsoft.Win32;

namespace WalletVault;

public partial class MainWindow
{
    private CancellationTokenSource? profileStorageMove;
    private TaskCompletionSource? profileStorageMoveFinished;
    private bool profileStorageFormOpen, reopenProfileStorage;
    private (string Host,string Port,string User,string Directory,bool MakeFolder,bool UseSshKey)? profileStorageDraft;
    private (string Host,int Port,string Fingerprint,bool Classical)? profileStorageTrust;

    private static string ProfileStorageTrustPath => SftpProfileSession.BootstrapPath + ".host-trust";
    private static (string Host,int Port,string Fingerprint,bool Classical)? ReadProfileStorageTrust()
    {
        try
        {
            var info = new FileInfo(ProfileStorageTrustPath);
            if (!info.Exists || info.Length is <1 or >8192) return null;
            var bytes = ProtectedData.Unprotect(File.ReadAllBytes(info.FullName),null,DataProtectionScope.CurrentUser);
            return JsonSerializer.Deserialize<(string,int,string,bool)>(bytes,new JsonSerializerOptions { IncludeFields=true });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        { return null; }
    }

    private void RememberProfileStorageTrust(SftpConnectionSettings settings)
    {
        profileStorageTrust=(settings.Host,settings.Port,settings.Fingerprint,settings.AllowsClassicalExchange);
        if(testing)return;
        try
        {
            var bytes=JsonSerializer.SerializeToUtf8Bytes(profileStorageTrust.Value,new JsonSerializerOptions{IncludeFields=true});
            RemoteProfileCrypto.AtomicLocal(ProfileStorageTrustPath,ProtectedData.Protect(bytes,null,DataProtectionScope.CurrentUser),trackSave:false);
        }
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or CryptographicException)
        {activityHub?.LogCode("PROFILE_SAVE_UNCONFIRMED","sftp");}
    }

    private static string StorageConnectionError(Exception error, ActivityError failure) =>
        error is SftpProfileFailure or ProfileStorageTransfer.OccupiedLocalFolder ? error.Message : failure.Code.StartsWith("UNKNOWN_",StringComparison.Ordinal)
            ? SafeStorageError(error) : $"{failure.Message} {failure.Fix}";

    private RadioButton StorageChoice(string name, string detail, string icon)
    {
        var line=new DockPanel { LastChildFill=true };
        var symbol=AssetIcons.Symbol(icon,16);
        symbol.Margin=new(0,0,8,0);
        DockPanel.SetDock(symbol,Dock.Left);
        line.Children.Add(symbol);
        var title=T(name);title.FontWeight=FontWeights.SemiBold;
        line.Children.Add(title);
        var copy=T(detail,"Caption");copy.Margin=new(0,2,0,0);
        var captions=new StackPanel { VerticalAlignment=VerticalAlignment.Center };
        captions.Children.Add(line);captions.Children.Add(copy);
        var choice=new RadioButton
        {
            GroupName="ProfileStorageLocation", Content=captions,
            Style=(Style)FindResource("StorageChoiceButton")
        };
        AutomationProperties.SetName(choice,name);
        AutomationProperties.SetHelpText(choice,detail);
        return choice;
    }

    private FrameworkElement StorageColumns(params (FrameworkElement Element,double Share)[] items)
    {
        var grid=new Grid();
        for(int i=0;i<items.Length;i++)
        {
            if(i>0)grid.ColumnDefinitions.Add(new(){Width=new(9)});
            grid.ColumnDefinitions.Add(new(){Width=new(items[i].Share,GridUnitType.Star)});
            Grid.SetColumn(items[i].Element,i*2);grid.Children.Add(items[i].Element);
        }
        return grid;
    }

    private void StorageField(Panel host,string title,FrameworkElement input)
    {
        Field(host,title,input);input.MinWidth=0;
        var label=(TextBlock)host.Children[host.Children.Count-2];
        label.FontWeight=FontWeights.SemiBold;
        label.Margin=new(0,5,0,3);
    }

    private Border StorageOutline(FrameworkElement contents)
    {
        if (contents is TextBox or PasswordBox) ClearInputFrame((Control)contents);
        var frame = new Border { Child = contents };
        frame.SetResourceReference(StyleProperty,"StorageOutline");
        return frame;
    }

    private static void ClearInputFrame(Control input)
    {
        input.MinWidth=0; input.BorderThickness=new(0); input.Background=Brushes.Transparent;
    }

    private async Task ShowProfileStorageDialog(SftpConnectionSettings? visualFixture=null)
    {
        if(closeFormDialog!=null||busy||storageBusy||sftpLocked)return;
        long formEpoch=storageEpoch;
        var source=core.Remote;
        if(visualFixture!=null&&(!testing||source!=null))throw new InvalidOperationException("Storage layout fixture requires isolated QA.");
        var connectedSettings=source?.Settings??visualFixture;
        if(!masterPasswordConfigured&&!testing)
        {
            if(File.Exists(SftpProfileSession.BootstrapPath))
                await ReconnectSavedSftpProfile();
            else if(await ShowConfirmationPrompt("Profile Location","Set a PC password before moving a new profile, or reconnect an existing server profile.",
                "Connect existing SFTP profile"))ShowExistingSftpProfile();
            return;
        }
        if(core.RemoteRequired&&source==null)return;
        var body=new StackPanel();
        var form=new VerticalBlockPanel();
        body.Children.Add(form);
        var local=StorageChoice("This PC (Local)","Encrypted profile in a folder on this PC.","\uE7F4");
        var remote=StorageChoice("SFTP server","Encrypted profile on your own server.","\uE753");
        var cards=StorageColumns((local,1),(remote,1));
        form.Children.Add(cards);

        var remoteForm=new StackPanel();
        var hostPanel=new StackPanel();var portPanel=new StackPanel();var userPanel=new StackPanel();
        SftpConnectionSettings? savedConnection=null;
        SecureString? savedMovePassword=null;
        if(source==null&&visualFixture==null)
        {
            if(File.Exists(SftpProfileSession.BootstrapPath))
                remoteForm.Children.Add(Compact(AsyncButton("Reconnect saved SFTP profile",async()=>
                {
                    closeFormDialog?.Invoke();
                    await Dispatcher.InvokeAsync(()=>{},System.Windows.Threading.DispatcherPriority.ContextIdle);
                    await ReconnectSavedSftpProfile();
                })));
            remoteForm.Children.Add(Compact(ActionButton("Connect existing SFTP profile",()=>
            {
                closeFormDialog?.Invoke();
                Dispatcher.InvokeAsync(ShowExistingSftpProfile,System.Windows.Threading.DispatcherPriority.ContextIdle);
            })));
        }
        var host=new TextBox { Text=profileStorageDraft?.Host??"",MaxLength=253 };
        var port=new TextBox { Text=profileStorageDraft?.Port??"22",MaxLength=5 };
        var user=new TextBox { Text=profileStorageDraft?.User??"walletvault",MaxLength=128 };
        StorageField(hostPanel,"Host",StorageOutline(host));
        StorageField(portPanel,"Port",StorageOutline(port));
        StorageField(userPanel,"Username",StorageOutline(user));
        AutomationProperties.SetName(host,"Host"); AutomationProperties.SetName(port,"Port"); AutomationProperties.SetName(user,"Username");
        remoteForm.Children.Add(StorageColumns((hostPanel,3.2),(portPanel,1),(userPanel,1.75)));
        var accountColumn=new StackPanel();
        var accountPassword=SecretField(accountColumn,"Password");
        accountPassword.MinWidth=0;
        accountColumn.Children.Remove(accountPassword);
        var passwordFrame=StorageOutline(accountPassword);
        accountColumn.Children.Add(passwordFrame);
        var passLabel=(TextBlock)accountColumn.Children[0];
        passLabel.FontWeight=FontWeights.SemiBold;passLabel.Margin=new(0,5,0,3);
        using var key = new SftpKeySelection();
        var accountStatus=T("","Caption");
        var connectionError=T("","Caption");
        connectionError.Visibility=Visibility.Collapsed;
        connectionError.SetResourceReference(TextBlock.ForegroundProperty,"ErrorBrush");
        AutomationProperties.SetLiveSetting(connectionError,AutomationLiveSetting.Polite);
        var keyButton=ActionButton("Choose SSH key",()=>
        {
            var picker=new OpenFileDialog{Title="Choose the SFTP account private key"};
            if(picker.ShowDialog(this)!=true)return;
            try { key.Load(picker.FileName); accountStatus.Text="SSH key selected"; }
            catch(Exception error)when(error is IOException or UnauthorizedAccessException or ArgumentException or Renci.SshNet.Common.SshException)
            { ShowFormValidation(connectionError,SafeStorageError(error)); }
        });
        var keyPanel=new StackPanel();
        keyPanel.Children.Add(keyButton);keyPanel.Children.Add(accountStatus);
        accountColumn.Children.Add(keyPanel);
        var signIn=new StackPanel();
        var authControls=new UniformGrid { Columns=2, Height=34 };
        var usePassword=new RadioButton { GroupName="ProfileStorageAuthentication",Content="Password",IsChecked=profileStorageDraft?.UseSshKey!=true,
            Style=(Style)FindResource("StorageAuthentication") };
        var useKey=new RadioButton { GroupName=usePassword.GroupName,Content="SSH key",Style=usePassword.Style,IsChecked=profileStorageDraft?.UseSshKey==true };
        authControls.Children.Add(usePassword);authControls.Children.Add(useKey);
        StorageField(signIn,"Sign in with",StorageOutline(authControls));remoteForm.Children.Add(StorageColumns((signIn,1),(accountColumn,1.66)));
        void AuthMode()
        {
            bool password=usePassword.IsChecked==true;
            passwordFrame.Visibility=password?Visibility.Visible:Visibility.Collapsed;
            keyPanel.Visibility=password?Visibility.Collapsed:Visibility.Visible;
            passLabel.Text=password?"Password":"SSH private key";
            if(!password)accountPassword.Clear();
        }
        usePassword.Checked+=(_,_)=>AuthMode();useKey.Checked+=(_,_)=>AuthMode();AuthMode();

        var directory=new TextBox { Text=profileStorageDraft?.Directory??"/profile", MaxLength=512 };
        var serverFolder=new DockPanel();
        serverFolder.Children.Add(directory);
        ClearInputFrame(directory);
        StorageField(remoteForm,"Folder on server",StorageOutline(serverFolder));
        AutomationProperties.SetName(directory,"Folder on server");
        var createFolder=new CheckBox { Content="Create the folder if it is missing",IsChecked=profileStorageDraft?.MakeFolder??true,Margin=new(0) };
        createFolder.Resources["AccentFillColorDefaultBrush"]=FindResource("FormDialogAccentBrush");
        remoteForm.Children.Add(createFolder);
        var connectionBar=new DockPanel { LastChildFill=true };
        var connectionStatus=T("Test the connection before moving the profile.","Caption");
        connectionStatus.VerticalAlignment=VerticalAlignment.Center;
        var testButton=Compact(ActionButton("Test connection",()=>{}));
        testButton.Margin=new(6,0,0,0);
        DockPanel.SetDock(testButton,Dock.Right);
        connectionBar.Children.Add(testButton);connectionBar.Children.Add(connectionStatus);
        var connectionCard=Card(connectionBar,6);
        connectionCard.Margin=VerticalBlockPanel.Before;remoteForm.Children.Add(connectionCard);
        remoteForm.Children.Add(connectionError);
        form.Children.Add(remoteForm);

        string defaultFolder=testing?Path.Combine(fixtureRoot!,"storage-local"):LocalProfileLocationStore.DefaultDirectory;
        string originalLocal=CoreClient.DataRoot;
        string? defaultDestination=source==null?defaultFolder:
            ProfileStorageTransfer.SuggestLocalDestination(defaultFolder,
                StorageModeStore.RetainsLocalCopy?LocalProfileLocationStore.Current.Directory:null);
        var localForm=new StackPanel();form.Children.Add(localForm);
        var localFolder=new TextBox { Text=source==null?originalLocal:defaultDestination??"" };
        if(visualFixture==null)
            localForm.Children.Add(new Expander{Header="Previous local copies",Content=PreviousLocalCopies(),
                Margin=VerticalBlockPanel.After});
        var localDefault=new CheckBox { Content="Use the default folder",IsChecked=source!=null||LocalProfileLocationStore.Current.DefaultLocation,Margin=new(0) };
        var localBrowse=Compact(ActionButton("Browse…",()=>
        {
            if(PickProfileDirectory(localFolder.Text,"Choose a dedicated WalletVault folder") is not {} picked)return;
            localDefault.IsChecked=false;
            localFolder.Text=picked;
        }));
        var localFolderRow=new DockPanel();
        DockPanel.SetDock(localBrowse,Dock.Right);localFolderRow.Children.Add(localBrowse);localFolderRow.Children.Add(localFolder);
        StorageField(localForm,"Folder on this PC",localFolderRow);
        AutomationProperties.SetName(localFolder,"Folder on this PC");
        localDefault.IsEnabled=defaultDestination!=null;
        if(defaultDestination==null)localDefault.IsChecked=false;
        localDefault.Checked+=(_,_)=>localFolder.Text=defaultDestination??"";
        localFolder.TextChanged+=(_,_) =>
        {
            if(!string.Equals(localFolder.Text,defaultDestination,StringComparison.OrdinalIgnoreCase))
                localDefault.IsChecked=false;
        };
        localForm.Children.Add(localDefault);
        var location=new DockPanel { LastChildFill=true };
        bool connected=source?.Connected??(visualFixture!=null);
        if(connectedSettings!=null)
        {
            var badge=SecurityStatusChip(connected?"Connected":"Not connected",connected);
            DockPanel.SetDock(badge,Dock.Right);location.Children.Add(badge);
        }
        var cloud=AssetIcons.Symbol(connectedSettings==null?"\uE7F4":"\uE753",20);
        var cloudBadge=new Border
        {
            Width=36,Height=36,CornerRadius=new(18),BorderThickness=new(1),
            Margin=new(0,0,12,0),VerticalAlignment=VerticalAlignment.Center,Child=cloud
        };
        cloudBadge.SetResourceReference(Border.BackgroundProperty,"CardBrush");
        cloudBadge.SetResourceReference(Border.BorderBrushProperty,"StrokeBrush");
        cloud.SetResourceReference(ForegroundProperty,"AccentBrush");
        DockPanel.SetDock(cloudBadge,Dock.Left);location.Children.Add(cloudBadge);
        var locationText=new StackPanel();
        locationText.Children.Add(T("Current location","Caption"));
        locationText.Children.Add(T(connectedSettings==null?"This PC (Local)":
            $"SFTP server · {connectedSettings.User}@{connectedSettings.Host}:{connectedSettings.Port}{connectedSettings.Directory}"));
        location.Children.Add(locationText);
        var activeLocation=Card(location,12);
        activeLocation.BorderThickness=new(0);activeLocation.Margin=new(0);
        activeLocation.SetResourceReference(Border.BackgroundProperty,"StorageLocationBrush");
        AutomationProperties.SetLiveSetting(activeLocation,AutomationLiveSetting.Polite);
        form.Children.Add(activeLocation);
        var options=StorageOptions(connectedSettings,source);
        options.Margin=new(0);
        form.Children.Add(options);

        var actions=new DockPanel { LastChildFill=true };
        var move=Compact(ActionButton("Move profile to SFTP",()=>{},true));
        move.SetResourceReference(StyleProperty,"FormDialogPrimary");
        move.Margin=new(0);
        DockPanel.SetDock(move,Dock.Right);actions.Children.Add(move);
        var cancel=Compact(ActionButton("Cancel",()=>closeFormDialog?.Invoke()));
        cancel.Margin=new(0,0,8,0);DockPanel.SetDock(cancel,Dock.Right);actions.Children.Add(cancel);
        var hint=T("","Caption");hint.VerticalAlignment=VerticalAlignment.Center;
        var hintIcon=AssetIcons.Symbol("\uEA18",12);
        hintIcon.SetResourceReference(ForegroundProperty,"SuccessBrush");
        hintIcon.Margin=new(0,0,6,0);
        var hintRow=new DockPanel{VerticalAlignment=VerticalAlignment.Center,Margin=new(0,0,6,0)};
        DockPanel.SetDock(hintIcon,Dock.Left);
        hintRow.Children.Add(hintIcon);
        hintRow.Children.Add(hint);
        actions.Children.Add(hintRow);
        actions.SetBinding(IsEnabledProperty, new System.Windows.Data.Binding(nameof(IsEnabled)) { Source = form });
        bool working=false;
        bool SelectRemote()=>remote.IsChecked==true;
        void UpdateLocation(bool useRemote)
        {
            remoteForm.Visibility=useRemote&&connectedSettings==null?Visibility.Visible:Visibility.Collapsed;
            bool currentLocation=useRemote==(connectedSettings!=null);
            localForm.Visibility=!useRemote&&!currentLocation?Visibility.Visible:Visibility.Collapsed;
            activeLocation.Visibility=currentLocation?Visibility.Visible:Visibility.Collapsed;
            string title=useRemote?"Move profile to SFTP":"Move profile to this PC";
            move.Content=title;AutomationProperties.SetName(move,title);
            move.Visibility=currentLocation?Visibility.Collapsed:Visibility.Visible;
            move.IsEnabled=visualFixture==null&&(useRemote||!string.IsNullOrWhiteSpace(localFolder.Text));
            cancel.Content=currentLocation?"Close":"Cancel";
            AutomationProperties.SetName(cancel,(string)cancel.Content);
            hint.Text=currentLocation&&useRemote?"The server key is confirmed and remembered for this profile.":
                !currentLocation&&!useRemote?"The server copy is downloaded, verified and kept.":string.Empty;
            hintIcon.Visibility=currentLocation&&useRemote?Visibility.Visible:Visibility.Collapsed;
        }
        localFolder.TextChanged+=(_,_)=>{if(!SelectRemote())UpdateLocation(false);};
        remote.Checked+=(_,_)=>UpdateLocation(true);
        local.Checked+=(_,_)=>UpdateLocation(false);
        var dialogCard=FormDialogCard("Profile Location","Choose where WalletVault keeps your encrypted profile. Your wallets, keys and protection mode stay the same.",
            body,()=>closeFormDialog?.Invoke(),actions);

        var trusted=profileStorageTrust ?? ReadProfileStorageTrust();
        if(source==null&&masterPasswordConfigured&&!testing&&File.Exists(SftpProfileSession.BootstrapPath))
            connectionStatus.Text="The server identity will be confirmed before sign-in.";
        void RememberTrust(SftpConnectionSettings settings)
        {
            RememberProfileStorageTrust(settings);
            trusted=profileStorageTrust;
        }
        void ConnectionChanged()
        {
            connectionStatus.Text="Test the connection before moving the profile.";
            connectionStatus.SetResourceReference(TextBlock.ForegroundProperty,"SecondaryTextBrush");
            connectionCard.SetResourceReference(Border.BackgroundProperty,"CardBrush");
            connectionError.Visibility=Visibility.Collapsed;
            testButton.Content="Test connection";
        }
        foreach(var field in new[]{host,port,user,directory})field.TextChanged+=(_,_)=>ConnectionChanged();
        accountPassword.PasswordChanged+=(_,_)=>ConnectionChanged();
        usePassword.Checked+=(_,_)=>ConnectionChanged();useKey.Checked+=(_,_)=>ConnectionChanged();

        SftpConnectionSettings Draft()
        {
            if(!int.TryParse(port.Text.Trim(),NumberStyles.None,CultureInfo.InvariantCulture,out int number))
                throw new SftpProfileFailure("SFTP_PORT_INVALID","Enter an SFTP port from 1 to 65535.");
            var draft=new SftpConnectionSettings { Host=host.Text.Trim(),Port=number,User=user.Text.Trim(),
                Directory=directory.Text.Trim(),Password=usePassword.IsChecked==true?accountPassword.Password:"",
                PrivateKey=useKey.IsChecked==true?(key.PrivateKey.Length!=0?key.PrivateKey:
                    savedConnection is {} saved && saved.Host==host.Text.Trim() && saved.Port==number && saved.User==user.Text.Trim()
                    ? saved.PrivateKey:""):"" };
            if(trusted is {} known&&!string.IsNullOrEmpty(known.Fingerprint)&&known.Port==number&&string.Equals(known.Host,draft.Host,StringComparison.OrdinalIgnoreCase))
            {
                draft.Fingerprint=known.Fingerprint;
                if(known.Classical)draft.ClassicalExchangeIdentity=draft.ExchangeIdentity;
            }
            draft.Validate(allowUnpinned:true);
            return draft;
        }
        if(source==null&&visualFixture==null&&File.Exists(SftpProfileSession.BootstrapPath))
            remoteForm.Children.Insert(1,Compact(AsyncButton("Use saved connection",async()=>
            {
                var pc=new PasswordBox();
                AutomationProperties.SetName(pc,WizardFlowPage.PcPasswordLabel);
                var reuse=new CheckBox{Content="Use this password for the storage move",IsChecked=true,Margin=new(0,8,0,0)};
                var fields=new StackPanel{Children={pc,reuse}};
                if(!await ShowModalPrompt("Use saved connection","Enter the PC password to open your saved SFTP connection.",pc,
                    false,true,"Use saved connection",PromptKind.Information,fields,()=>WizardFlowPage.HasPassword(pc)))return;
                try
                {
                    await SftpProfileSession.ConfigureAsync(pc.Password,settings=>savedConnection=new SftpConnectionSettings
                    {
                        Host=settings.Host,Port=settings.Port,User=settings.User,Directory=settings.Directory,
                        Fingerprint=settings.Fingerprint,ClassicalExchangeIdentity=settings.ClassicalExchangeIdentity,
                        Password=settings.Password,PrivateKey=settings.PrivateKey
                    },false);
                    if(savedConnection==null)return;
                    host.Text=savedConnection.Host;port.Text=savedConnection.Port.ToString();
                    user.Text=savedConnection.User;directory.Text=savedConnection.Directory;
                    useKey.IsChecked=savedConnection.PrivateKey.Length>0;usePassword.IsChecked=!useKey.IsChecked;
                    accountStatus.Text="Saved SSH key selected";
                    if(usePassword.IsChecked==true)accountPassword.Password=savedConnection.Password;
                    RememberTrust(savedConnection);
                    savedMovePassword?.Dispose();
                    savedMovePassword=reuse.IsChecked==true?pc.SecurePassword:null;
                }
                finally{pc.Clear();}
            })));
        async Task<SftpConnectionSettings?> GetConnection(string? pcPassword=null)
        {
            var draft=Draft();
            if(draft.Fingerprint.Length==0&&pcPassword!=null&&File.Exists(SftpProfileSession.BootstrapPath))
            {
                try
                {
                    await SftpProfileSession.ConfigureAsync(pcPassword,existing=>{
                        if(existing.Port!=draft.Port||!string.Equals(existing.Host,draft.Host,StringComparison.OrdinalIgnoreCase))return;
                        draft.Fingerprint=existing.Fingerprint;
                        if(existing.AllowsClassicalExchange)draft.ClassicalExchangeIdentity=draft.ExchangeIdentity;
                    },false);
                }
                catch(CryptographicException) { }
            }
            if(formEpoch!=storageEpoch||!await ConfirmSftpIdentity(draft,()=>formEpoch==storageEpoch)||formEpoch!=storageEpoch)
            {draft.Password=draft.PrivateKey="";return null;}
            RememberTrust(draft);
            return draft;
        }
        async Task<SftpProfileSession.Destination?> Inspect(SftpConnectionSettings settings,bool listing)
        {
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(45));
            try { return await SftpProfileSession.InspectDestinationAsync(settings,listing,createFolder.IsChecked==true,timeout.Token); }
            catch(SftpSshPolicy.HybridExchangeRequired)
            {
                if(!await ShowConfirmationPrompt("Allow classical key exchange?",
                    "This verified server could not negotiate hybrid key exchange. Allow classical exchange for this server only?",
                    "Allow classical for this server"))return null;
                settings.ClassicalExchangeIdentity=settings.ExchangeIdentity;
                RememberTrust(settings);
                return await SftpProfileSession.InspectDestinationAsync(settings,listing,createFolder.IsChecked==true,timeout.Token);
            }
        }
        async Task TestConnection(bool listFolders)
        {
            if(working)return;
            working=true;form.IsEnabled=false;
            if(form.Children.OfType<TextBlock>().FirstOrDefault(t=>Equals(t.Tag,"storage-move-cancelled")) is {} cancelled)
                form.Children.Remove(cancelled);
            SftpConnectionSettings? settings=null;
            try
            {
                connectionError.Visibility=Visibility.Collapsed;
                connectionStatus.Text=listFolders?"Reading server folders…":"Testing connection…";
                settings=await GetConnection();
                if(settings==null){ConnectionChanged();return;}
                var checkedFolder=await Inspect(settings,listFolders);
                if(checkedFolder is not {} check){ConnectionChanged();return;}
                if(listFolders)
                {
                    string current=check.Directory.TrimEnd('/');
                    string parentAt=current.LastIndexOf('/') is >0 and var slash?current[..slash]:"/";
                    var choices=(current.Length==0?Array.Empty<string>():new[]{parentAt})
                        .Append(check.Directory).Concat(check.Folders.Select(name=>current+"/"+name)).Distinct().ToArray();
                    var picker=new ListBox { ItemsSource=choices,SelectedItem=check.Directory,MinHeight=80,MaxHeight=220 };
                    if(await ShowModalPrompt("Choose server folder", "Select a folder. Browse again to enter a subfolder.",picker,
                        false,true,"Use folder",PromptKind.Information,picker,()=>picker.SelectedItem!=null))
                        directory.Text=(string)picker.SelectedItem;
                    return;
                }
                if(check.HasProfile){connectionStatus.Text="This folder already contains a WalletVault profile. Open it with Connect existing SFTP profile, or update your verified copy during a move.";return;}
                connectionStatus.Text=check.Hybrid?"✓ Connected · hybrid key exchange · server identity saved":"Connected · classical key exchange";
                connectionStatus.SetResourceReference(TextBlock.ForegroundProperty,check.Hybrid?"SuccessBrush":"WarningBrush");
                connectionCard.SetResourceReference(Border.BackgroundProperty,check.Hybrid?"SecurityPositiveChipBrush":"SecurityRecoverySurfaceBrush");
                testButton.Content="Test again";
            }
            catch(Exception error)when(error is not OutOfMemoryException)
            {
                ConnectionChanged();
                var failure=SafeActivityFailure("sftp_test",error);
                activityHub?.RecordRecordFailure(Guid.NewGuid(),"sftp_test",failure);
                ShowFormValidation(connectionError, error is SftpProfileFailure or ProfileStorageTransfer.OccupiedLocalFolder ? error.Message : $"{failure.Message} {failure.Fix}");
            }
            finally
            {
                if(settings!=null)settings.Password=settings.PrivateKey="";
                working=false;form.IsEnabled=true;
            }
        }
        testButton.Click+=async(_,_)=>await TestConnection(false);
        var browse=Compact(AsyncButton("Browse…",()=>TestConnection(true)));
        browse.Margin=new(3,2,2,2);
        browse.MinHeight=28;
        DockPanel.SetDock(browse,Dock.Right);serverFolder.Children.Insert(0,browse);
        move.Click+=async(_,_)=>
        {
            if(working)return;
            working=true;form.IsEnabled=false;
            if(form.Children.OfType<TextBlock>().FirstOrDefault(t=>Equals(t.Tag,"storage-move-cancelled")) is {} cancelled)
                form.Children.Remove(cancelled);
            SftpConnectionSettings? settings=null;
            try
            {
                if(source==null&&!SelectRemote())
                {
                    if(string.Equals(LocalProfileLocationStore.Canonical(localFolder.Text),LocalProfileLocationStore.Canonical(originalLocal),StringComparison.OrdinalIgnoreCase))
                    { working=false;closeFormDialog?.Invoke();return; }
                    await MoveWithinThisPc(localFolder.Text);
                    working=false;closeFormDialog?.Invoke();
                    return;
                }
                if(source==null)
                {
                    string password;
                    if(savedMovePassword!=null)
                    {
                        if(!await ShowConfirmationPrompt("Confirm the storage move","Encrypt the server copy with your PC password and move this profile?","Continue"))return;
                        if(savedMovePassword==null||formEpoch!=storageEpoch||sftpLocked)return;
                        var pointer=System.Runtime.InteropServices.Marshal.SecureStringToGlobalAllocUnicode(savedMovePassword);
                        try{password=System.Runtime.InteropServices.Marshal.PtrToStringUni(pointer)??"";}
                        finally{System.Runtime.InteropServices.Marshal.ZeroFreeGlobalAllocUnicode(pointer);savedMovePassword.Dispose();savedMovePassword=null;}
                    }
                    else
                    {
                        var auth=new StackPanel();
                        var pw=SecretField(auth,WizardFlowPage.PcPasswordLabel);
                        try
                        {
                            if(!await ShowModalPrompt("Confirm the storage move","Enter your PC password to encrypt the server copy.",pw,
                                false,true,"Continue",fields:auth,allowAccept:()=>WizardFlowPage.HasPassword(pw)))return;
                            password=pw.Password;
                        }
                        finally { pw.Clear();secrets.Remove(pw); }
                    }
                    settings=await GetConnection(password);
                    if(settings==null||formEpoch!=storageEpoch||sftpLocked)return;
                    bool makeFolder=createFolder.IsChecked==true;
                    await RunStorageMove(dialogCard,form,true,settings,makeFolder,password,null,()=>Inspect(settings,false));
                    if(core.RemoteRequired)settings=null;
                }
                else await RunStorageMove(dialogCard,form,false,null,false,null,localFolder.Text);
            }
            catch(Exception error)when(error is not OutOfMemoryException)
            {
                if(formEpoch==storageEpoch&&!sftpLocked)
                {
                    string action=SelectRemote()?"move_profile_sftp":"move_profile_local";
                    var failure=SafeActivityFailure(action,error);
                    activityHub?.RecordRecordFailure(Guid.NewGuid(),action,failure);
                    await ShowErrorPrompt("Profile Location",error is CoreOperationException?WizardFlowPage.PcPasswordRejected:StorageConnectionError(error,failure));
                }
            }
            finally
            {
                if(settings!=null)settings.Password=settings.PrivateKey="";
                working=false;form.IsEnabled=true;
            }
        };
        (connectedSettings!=null||reopenProfileStorage&&profileStorageDraft!=null ? remote : local).IsChecked=true;
        reopenProfileStorage=false;
        profileStorageFormOpen=true;
        try { await ShowFormDialog(dialogCard,remote.IsChecked==true?remote:local,canClose:()=>{if(profileStorageMove is {} running){running.Cancel();return false;}return !working;},
            width:(double)FindResource("ProfileStorageDialogWidth")); }
        finally
        {
            savedMovePassword?.Dispose();
            if(source==null&&sftpLocked&&reopenProfileStorage)
                profileStorageDraft=(host.Text,port.Text,user.Text,directory.Text,createFolder.IsChecked==true,useKey.IsChecked==true);
            else profileStorageDraft=null;
            profileStorageFormOpen=false;
            accountPassword.Clear();secrets.Remove(accountPassword);
        }
        if(!sftpLocked&&page=="phone")ShowSecurityWorkspace();
        RefreshNavigationState();
    }

    private async Task RunStorageMove(Border dialogCard, VerticalBlockPanel form, bool toSftp,
        SftpConnectionSettings? settings, bool createFolder, string? password, string? destination,
        Func<Task<SftpProfileSession.Destination?>>? inspect=null)
    {
        var progressBody=new VerticalBlockPanel();
        var bar=new ProgressBar { Height=6, Maximum=4, IsIndeterminate=true };
        progressBody.Children.Add(bar);
        var steps=toSftp
            ? new [] { "Connect to the verified server", "Upload the encrypted profile", "Read back and verify the server copy", "Switch storage to SFTP" }
            : new [] { "Read the verified server revision", "Write the profile to this PC", "Verify the copied files", "Switch storage to this PC" };
        var labels=steps.Select(step=>T(step)).ToArray();
        foreach(var label in labels) progressBody.Children.Add(label);
        var explanation=T(toSftp?"Your current profile stays on this PC until the server copy is verified.":
            "Your current profile stays on SFTP until the local copy is verified.","Caption");
        explanation.Margin=new(0,7,0,0);
        var row=new DockPanel();
        using var cancellation=new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var cancel=Compact(ActionButton("Cancel",cancellation.Cancel));
        DockPanel.SetDock(cancel,Dock.Right);row.Children.Add(cancel);row.Children.Add(explanation);
        progressBody.Children.Add(row);
        void Paint(int completed)
        {
            bar.Value=completed;
            bar.IsIndeterminate=completed==0;
            for(int i=0;i<steps.Length;i++)
            {
                labels[i].Text=(i<completed?"✓   ":i==completed?"○   ":"·   ")+steps[i];
                labels[i].FontWeight=i==completed?FontWeights.SemiBold:FontWeights.Normal;
                labels[i].SetResourceReference(TextBlock.ForegroundProperty,i<completed?"SuccessBrush":i==completed?"TextBrush":"SecondaryTextBrush");
            }
        }
        Paint(0);
        var currentDialog=FormDialogCard(toSftp?"Moving profile to SFTP…":"Moving profile to this PC…",
            "Keep WalletVault open while the copy is verified.",progressBody,cancellation.Cancel);
        FormDialogHost.Content=currentDialog;
        cancel.Focus();
        profileStorageMove=cancellation;
        var completedMove=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        profileStorageMoveFinished=completedMove;
        storageBusy=localLocationChanging=true;
        CancelReadOperations();
        long epoch=storageEpoch;
        int keyCount=records.Count;
        string action=toSftp?"move_profile_sftp":"move_profile_local";
        Guid? activity=activityHub?.Start(action);
        SftpProfileSession? created=null,removed=null;
        string? staged=null,previousLocalCopy=null,cleanupPending=null;
        bool switched=false;
        try
        {
            var token=cancellation.Token;
            var progress=new Progress<int>(Paint);
            await Dispatcher.InvokeAsync(()=>{},System.Windows.Threading.DispatcherPriority.ContextIdle,token);
            var remoteDestination=inspect==null?null:await inspect();
            if(inspect!=null&&remoteDestination==null)
            {
                if(activity is {} declined)activityHub?.Finish(declined,ActivityOutcome.Cancelled);
                FormDialogHost.Content=dialogCard;
                return;
            }
            bool replacing=remoteDestination?.HasProfile==true;

            await activityReferenceGate.WaitAsync(token);activityReferenceGate.Release();
            await guideSaveGate.WaitAsync(token);
            try
            {
                await coreGate.WaitAsync(token);
                try
                {
                    if(toSftp)
                    {
                        string root=CoreClient.DataRoot;
                        await core.ExecuteAsync(new(){["action"]="storage_password_check",["password"]=password},cancellation:token);
                        bool lockEnabled=AppLockEnabled;
                        int lockMinutes=AppLockMinutes;
                        LocalProfileLocationStore.Remember(root,records.Keys);
                        LocalProfileLocationStore.RejectLinkedAncestors(root);
                        using var lockFile=new FileStream(Path.Combine(root,"profile.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
                        byte[] appearance=AppearanceSnapshot();
                        byte[] snapshot=await Task.Run(()=>ProfileStorageTransfer.Capture(root,appearance,lockEnabled,lockMinutes,token),token);
                        try
                        {
                            created=replacing
                                ? await SftpProfileSession.ReplaceOwnedAsync(settings!,password!,snapshot,token,progress,ConfirmUpdate)
                                : await SftpProfileSession.CreateAsync(settings!,password!,snapshot,token,
                                    migrating:true,createDirectory:createFolder,stages:progress);
                        }
                        finally { CryptographicOperations.ZeroMemory(snapshot); }
                        RequireCurrentMove();
                        // A missing mode file falls back to bootstrap presence on
                        // older profiles. Record Local before creating the final bootstrap.
                        StorageModeStore.Save(false);
                        created.ActivateMigrationBootstrap();
                        StorageModeStore.Save(true,retainsLocalCopy:true);
                        core.Remote=created;core.RemoteRequired=true;

                        missingLocalProfile=null;
                        created=null;
                        remoteAppLock=lockEnabled;
                        remoteLockMinutes=lockMinutes;
                    }
                    else
                    {
                        var active=core.Remote??throw new IOException("Unlock the SFTP profile first.");
                        destination=LocalProfileLocationStore.Canonical(destination!);
                        var transfer=new Progress<double>(fraction=>
                        {
                            if(!ReferenceEquals(FormDialogHost.Content,currentDialog)||bar.Value>=1)return;
                            bar.IsIndeterminate=false;
                            bar.Value=fraction;
                            labels[0].Text=$"○   {steps[0]} · {fraction:P0}";
                        });
                        if(!StorageModeStore.RetainsLocalCopy ||
                            !string.Equals(LocalProfileLocationStore.Current.Directory,destination,StringComparison.OrdinalIgnoreCase))
                            await Task.Run(()=>ProfileStorageTransfer.ValidateEmptyLocalDestination(destination),token);
                        var snapshot=await active.DownloadVerifiedSnapshotAsync(token,transfer);
                        Paint(1);
                        string? previous=string.Equals(LocalProfileLocationStore.Current.Directory,destination,StringComparison.OrdinalIgnoreCase)
                            &&StorageModeStore.RetainsLocalCopy?ProfileStorageTransfer.RecognizeRetainedCopy(snapshot,destination):null;
                        if(previous!=null)
                        {
                            bool preserveOtherFiles=ProfileStorageTransfer.PreviousHasOtherFiles(previous);
                            string detail=$"WalletVault will write the verified server profile to {destination}. Today's local profile will replace the previous copy at {previous}.";
                            if(preserveOtherFiles)detail+=" The older folder contains additional files, so WalletVault will rename and keep that full folder.";
                            if(!await ShowConfirmationPrompt("Replace the previous local profile?",detail,"Replace previous copy"))
                                throw new OperationCanceledException();
                        }
                        previousLocalCopy=previous;
                        staged=await Task.Run(()=>ProfileStorageTransfer.PrepareLocalSnapshot(snapshot,destination,token,previous!=null),token);
                        Paint(3);
                        RequireCurrentMove();
                        var ids=records.Keys.Select(id=>"vaults/"+Guid.Parse(id)+".wvlt").ToList();
                        foreach(string name in new[]{"vault.credential","phone.pairing"})
                            if(File.Exists(Path.Combine(staged,name)))ids.Add(name);
                        var location=LocalProfileLocationStore.At(new(true,LocalProfileLocationStore.DefaultDirectory,
                            LocalProfileLocationStore.Identity(staged,LocalProfileLocationStore.Marker,"id"),
                            LocalProfileLocationStore.Identity(staged,"vault.credential","id"),ids.ToArray()),destination);
                        if(LocalProfileLocationStore.Missing(location with { Directory=staged }) is {} missing)
                            throw new IOException(missing);
                        long bytes=new DirectoryInfo(staged).EnumerateFiles("*",SearchOption.AllDirectories).Sum(file=>file.Length);
                        var oldLocation=LocalProfileLocationStore.Current;
                        await Task.Run(()=>active.RememberMigrationAnchor(token),token);
                        RememberProfileStorageTrust(active.Settings);
                        string prepared=staged;
                        await Task.Run(()=>ProfileSaveAudit.SaveLocal("profile_move",destination,bytes,()=>
                        {
                            cleanupPending=ProfileStorageTransfer.PublishLocalSnapshot(prepared,destination,previous,snapshot,()=>
                            {
                                try
                                {
                                    LocalProfileLocationStore.Save(location);
                                    StorageModeStore.Save(false);
                                }
                                catch
                                {
                                    LocalProfileLocationStore.Save(oldLocation);
                                    throw;
                                }
                            });
                        }));
                        staged=null;
                        removed=active;core.Remote=null;core.RemoteRequired=false;
                        CoreClient.DataRoot=destination;missingLocalProfile=null;
                    }
                    switched=true;
                    storageEpoch++;
                    storageInteraction=Environment.TickCount64;
                    Paint(4);
                }
                finally{coreGate.Release();}
            }
            finally{guideSaveGate.Release();}

            async Task<bool> ConfirmUpdate(long revision,long bytes,DateTime updated)
            {
                return await ShowModalPrompt("Update server copy",
                    $"This is the same WalletVault profile. Server revision {revision} · {updated.ToLocalTime():yyyy-MM-dd HH:mm zzz} · {bytes:N0} bytes. Confirm to upload this PC's copy. To keep the server copy, cancel this move.",
                    null,false,true,"Update server copy",PromptKind.Warning);
            }

            void RequireCurrentMove()
            {
                token.ThrowIfCancellationRequested();
                if(epoch!=storageEpoch||sftpLocked)throw new OperationCanceledException(token);
            }

            if(removed!=null)await Task.Run(removed.Dispose);
            if(!sftpLocked)
            {
                if(toSftp){LoadRemoteProviders();LoadRemoteAppearance(core.Remote!);}
                else { FluentTheme.Initialize(this,testing);providers=ProviderSettingsStore.Load(providerFile); }
            }
            await RefreshRecords(preserveFormDialog:true);
            if(activity is {} success)activityHub?.Finish(success,ActivityOutcome.Completed);
            activityHub?.ResolveStorageMoveFailures(action);
            if(FormDialogOverlay.IsVisible&&!sftpLocked)
            {
                var server=core.Remote?.Settings;
                string location=toSftp?$"{server!.Host}:{server.Port}{server.Directory}":destination!;
                ShowStorageMoveResult(toSftp,location,keyCount,
                    toSftp?CoreClient.DataRoot:previousLocalCopy,cleanupPending);
            }
        }
        catch(OperationCanceledException)
        {
            if(activity is {} cancelled)activityHub?.Finish(cancelled,ActivityOutcome.Cancelled,ActivityError.FromCode("USER_CANCELLED"));
            if(FormDialogOverlay.IsVisible&&!sftpLocked)
            {
                FormDialogHost.Content=dialogCard;
                var outcome=T("Move cancelled. The original profile is still active.","Caption");
                AutomationProperties.SetLiveSetting(outcome,AutomationLiveSetting.Polite);
                if(form.Children.OfType<TextBlock>().FirstOrDefault(t=>Equals(t.Tag,"storage-move-cancelled")) is {} old)
                    form.Children.Remove(old);
                outcome.Tag="storage-move-cancelled";
                form.Children.Add(outcome);
            }
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            var failure=SafeActivityFailure(action,error);
            if(activity is {} failed)activityHub?.Finish(failed,ActivityOutcome.Failed,failure);
            if(FormDialogOverlay.IsVisible)FormDialogHost.Content=dialogCard;
            if(!sftpLocked)await ShowErrorPrompt(switched?"Profile moved · check settings":"Profile was not moved",error is CoreOperationException?WizardFlowPage.PcPasswordRejected:StorageConnectionError(error,failure));
        }
        finally
        {
            if(created!=null)await Task.Run(created.Dispose);
            if(staged!=null)await Task.Run(()=>ProfileStorageTransfer.RemoveStage(staged));
            profileStorageMove=null;profileStorageMoveFinished=null;
            storageBusy=localLocationChanging=false;
            completedMove.TrySetResult();
            if(switched&&!sftpLocked)_ = ReloadActivityReferences();
            RefreshNavigationState();_ = StartupBalances();_ = StartBackgroundHistory();
            form.IsEnabled=true;
        }
    }

    private void ShowStorageMoveResult(bool toSftp,string location,int keyCount,string? localCopy,string? cleanupPending)
    {
        var body=new StackPanel();
        var facts=new Grid();
        facts.ColumnDefinitions.Add(new(){Width=new(106)});
        facts.ColumnDefinitions.Add(new());
        void AddFact(string label,string value)
        {
            int row=facts.RowDefinitions.Count;
            facts.RowDefinitions.Add(new(){Height=GridLength.Auto});
            var name=T(label,"Caption");
            name.Margin=new(0,3,6,3);
            Grid.SetRow(name,row);facts.Children.Add(name);
            var text=T(value);
            text.TextWrapping=TextWrapping.Wrap;
            text.Margin=new(0,3,0,3);
            Grid.SetRow(text,row);Grid.SetColumn(text,1);facts.Children.Add(text);
        }
        AddFact(toSftp?"Server":"Folder",location);
        AddFact("Keys",$"{keyCount} · {(standardProtection?"Standard":"Maximum")} protection");
        if(localCopy!=null)AddFact("Local copy",localCopy);
        if(!toSftp)AddFact("Server copy","Kept on SFTP");
        body.Children.Add(facts);
        string guidance=toSftp?"The local copy was kept. Use Profile Location to move back to this PC.":
            localCopy==null?"The verified local copy is now active.":"WalletVault keeps this previous local copy until the next successful move into this folder. For longer retention, create a full backup.";
        if(cleanupPending!=null)guidance+=$" The older copy was retained at {cleanupPending}.";
        var note=T(guidance,"Caption");note.TextWrapping=TextWrapping.Wrap;
        note.Margin=new(0,8,0,10);body.Children.Add(note);
        void Done()=>dismissFormDialog?.Invoke();
        var done=ActionButton("OK",Done,true);
        done.SetResourceReference(StyleProperty,"FormDialogPrimary");
        done.Margin=new(0);
        done.HorizontalAlignment=HorizontalAlignment.Right;
        body.Children.Add(done);
        FormDialogHost.Content=FormDialogCard(toSftp?"Profile moved to SFTP":"Profile moved to this PC",
            "The destination was verified and is now active.",body,Done);
        done.Focus();
    }

    private async Task MoveWithinThisPc(string destination)
    {
        storageBusy=localLocationChanging=true;
        CancelReadOperations();
        try
        {
            await guideSaveGate.WaitAsync();
            try
            {
                await coreGate.WaitAsync();
                try
                {
                    string root=CoreClient.DataRoot;
                    LocalProfileLocationStore.Remember(root,records.Keys);
                    using var held=new FileStream(Path.Combine(root,"profile.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
                    await Task.Run(()=>LocalProfileLocationStore.Move(root,destination));
                }
                finally{coreGate.Release();}
            }
            finally{guideSaveGate.Release();}
            CoreClient.DataRoot=LocalProfileLocationStore.Current.Directory;
            missingLocalProfile=null;
            storageEpoch++;
            FluentTheme.Initialize(this,testing);providers=ProviderSettingsStore.Load(providerFile);
            await RefreshRecords();
        }
        finally{storageBusy=localLocationChanging=false;RefreshNavigationState();}
    }
}
