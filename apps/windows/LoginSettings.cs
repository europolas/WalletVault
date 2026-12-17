using System.Security.Cryptography;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Path = System.IO.Path;

namespace WalletVault;

public partial class MainWindow
{
    private Action? closeLoginSettings;
    private static string LoginThemePath => SftpProfileSession.BootstrapPath + ".login-theme";
    private string? pendingLoginTheme;
    private string LoginProfileLabel() => core.RemoteRequired ? "SFTP" : "Local";

    private void ApplySavedLoginTheme()
    {
        if (pendingLoginTheme == null)
        {
            try
            {
                if (new FileInfo(LoginThemePath) is { Exists: true, Length: >0 and <=6 })
                    pendingLoginTheme=File.ReadAllText(LoginThemePath);
            }
            catch(Exception error)when(error is IOException or UnauthorizedAccessException) { }
        }
        if(pendingLoginTheme is "light" or "dark" or "system")
            FluentTheme.SetMode(this,pendingLoginTheme,false);
    }

    private void OpenLoginSettingsClick(object sender,RoutedEventArgs e) => OpenLoginSettings();
    private void CancelLoginSettings() => closeLoginSettings?.Invoke();

    private void ExitLoginSettings()
    {
        var close=closeLoginSettings;
        closeLoginSettings=null;
        close?.Invoke();
        LoginSettingsHost.Content=null;
        LoginSettingsHost.Visibility=Visibility.Collapsed;
        PrivacyScroll.Visibility=Visibility.Visible;
    }

    private Button LoginButton(string text, Action action, bool primary=false)
    {
        var button=new Button { Content=text, MinWidth=0, MinHeight=32, FontSize=12*TextScale.Factor,
            HorizontalAlignment=HorizontalAlignment.Left };
        button.SetResourceReference(StyleProperty,primary?"LoginPrimary":"LoginSecondary");
        AutomationProperties.SetName(button,text);
        button.Click+=(_,_)=>action();
        return button;
    }

    private sealed class LoginContentWidth : System.Windows.Data.IValueConverter
    {
        public object Convert(object value,Type type,object parameter,System.Globalization.CultureInfo culture) =>
            Math.Max(0,(double)value-32);
        public object ConvertBack(object value,Type type,object parameter,System.Globalization.CultureInfo culture) =>
            System.Windows.Data.Binding.DoNothing;
    }

    private void OpenLoginSettings()
    {
        if (LoginSettingsHost.IsVisible || !PrivacyOverlay.IsVisible || storageBusy || dismissErrorPrompt != null) return;
        ClearSecrets();
        PrivacyScroll.Visibility=Visibility.Collapsed;
        LoginSettingsHost.Visibility=Visibility.Visible;
        long epoch=storageEpoch;
        bool inFlight=false, editing=false;
        Button? backToUnlock=null;
        var root=new DockPanel();
        root.PreviewKeyDown+=(_,e)=>
        {
            if(e.Key!=Key.Escape)return;
            e.Handled=true;
            CancelLoginSettings();
        };
        var scroll=new ScrollViewer { VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled,HorizontalContentAlignment=HorizontalAlignment.Stretch };
        var body=new StackPanel { MaxWidth=680, HorizontalAlignment=HorizontalAlignment.Left, Margin=new(16) };
        body.SetBinding(WidthProperty,new System.Windows.Data.Binding(nameof(ScrollViewer.ViewportWidth))
        {
            Source=scroll,
            Converter=new LoginContentWidth()
        });
        scroll.Content=body;root.Children.Add(scroll);LoginSettingsHost.Content=root;
        AutomationProperties.SetName(root,"WalletVault Settings");
        bool Current()=>epoch==storageEpoch && ReferenceEquals(LoginSettingsHost.Content,root) && LoginSettingsHost.IsVisible;

        closeLoginSettings=()=>
        {
            if((inFlight||storageBusy) && closeLoginSettings!=null)return;
            closeLoginSettings=null;
            ClearFields();
            LoginSettingsHost.Content=null;
            LoginSettingsHost.Visibility=Visibility.Collapsed;
            PrivacyScroll.Visibility=Visibility.Visible;
            if(PrivacyOverlay.IsVisible)Descendants(PrivacyContent).OfType<PasswordBox>().FirstOrDefault()?.Focus();
        };

        void ClearFields()
        {
            foreach(var pass in Descendants(body).OfType<PasswordBox>()) {pass.Clear();secrets.Remove(pass);}
        }
        void UpdateActions()
        {
            body.IsEnabled=!inFlight;
        }
        async Task WithPassword(string title,string message,Func<string,Task> run)
        {
            if(inFlight||!Current())return;
            var pass=new PasswordBox { MinHeight=36 };
            secrets.Add(pass);
            AutomationProperties.SetName(pass,WizardFlowPage.PcPasswordLabel);
            var prompt=new StackPanel();
            Field(prompt,WizardFlowPage.PcPasswordLabel,pass);

            inFlight=true;UpdateActions();
            try
            {
                if(await ShowModalPrompt(title,message,pass,false,true,"Continue",PromptKind.Information,prompt,
                        ()=>WizardFlowPage.HasPassword(pass)) && Current())
                    await run(pass.Password);
            }
            catch(OperationCanceledException){}
            catch(Exception error)when(error is not OutOfMemoryException)
            {
                if(Current())await ShowErrorPrompt("SFTP action could not be completed",LockedConnectionError(error));
            }
            finally{pass.Clear();secrets.Remove(pass);inFlight=false;UpdateActions();}
        }
        static string LockedConnectionError(Exception error)
        {
            if(error is CryptographicException)return "The PC password was not accepted.";
            var issue=SafeActivityFailure("sftp_connect",error);
            return string.Join(" ",new[]{issue.Title,issue.Fix}.Where(value=>value.Length>0));
        }

        TextBlock TextLabel(string value,double size,bool bold=false,bool secondary=false)
        {
            var label=T(value);label.FontSize=size*TextScale.Factor;label.FontWeight=bold?FontWeights.SemiBold:FontWeights.Normal;
            label.SetResourceReference(TextBlock.ForegroundProperty,secondary?"SecondaryTextBrush":"TextBrush");
            return label;
        }
        void Header(string title)
        {
            var header=new DockPanel { Margin=VerticalBlockPanel.After };
            var back=new Button
            {
                Content=AssetIcons.Symbol("\uE72B",16), Style=(Style)FindResource("HeaderBack"),
                ToolTip="Back to unlock"
            };
            AutomationProperties.SetName(back,"Back to unlock");
            back.Click+=(_,_)=>CancelLoginSettings();
            DockPanel.SetDock(back,Dock.Left);
            header.Children.Add(back);
            var heading=T(title,"Title");
            back.VerticalAlignment=VerticalAlignment.Top;
            AutomationProperties.SetHeadingLevel(heading,AutomationHeadingLevel.Level1);
            header.Children.Add(heading);
            body.Children.Add(header);
            backToUnlock=back;
        }
        Border Outline(FrameworkElement content,double radius,string background,string stroke)
        {
            var border=new Border { Child=content,CornerRadius=new(radius),BorderThickness=new(1) };
            border.SetResourceReference(Border.BackgroundProperty,background);border.SetResourceReference(Border.BorderBrushProperty,stroke);
            return border;
        }
        void AddSettingsRows(Panel contents,params FrameworkElement[] rows)
        {
            foreach(var row in rows)
            {
                if(contents.Children.Count>0)
                {
                    var rule=new Border { Height=1 };rule.SetResourceReference(Border.BackgroundProperty,"UnlockStrokeBrush");
                    contents.Children.Add(rule);
                }
                contents.Children.Add(row);
            }
        }
        Grid Row(string title,string? subtitle,FrameworkElement right,bool danger=false)
        {
            var row=new Grid { MinHeight=40,Margin=new(15,0,15,0) };
            row.ColumnDefinitions.Add(new());row.ColumnDefinitions.Add(new() { Width=GridLength.Auto });
            var labels=new StackPanel { VerticalAlignment=VerticalAlignment.Center,Margin=new(0,0,8,0) };
            var name=TextLabel(title,13,true);if(danger)name.SetResourceReference(TextBlock.ForegroundProperty,"ErrorBrush");
            labels.Children.Add(name);
            if(subtitle!=null)
            {
                var note=TextLabel(subtitle,11.5,secondary:true);note.Margin=new(0,1,0,0);labels.Children.Add(note);
            }
            right.VerticalAlignment=VerticalAlignment.Center;right.Margin=new(0,7,0,7);
            Grid.SetColumn(right,1);row.Children.Add(labels);row.Children.Add(right);
            return row;
        }
        StackPanel Buttons(params Button[] buttons)
        {
            var row=new StackPanel { Orientation=Orientation.Horizontal };
            foreach(var button in buttons)
            {
                if(row.Children.Count>0)button.Margin=new(8,0,0,0);
                row.Children.Add(button);
            }
            return row;
        }
        TextBlock connectionResult=TextLabel("",11.5,secondary:true);
        connectionResult.Margin=new(15,0,15,8);
        AutomationProperties.SetLiveSetting(connectionResult,AutomationLiveSetting.Polite);
        void SetConnectionResult(string text)
        {
            connectionResult.Text=text;
            connectionResult.Visibility=text.Length==0?Visibility.Collapsed:Visibility.Visible;
        }
        async Task TestSaved()
        {
            await WithPassword("Test connection","Confirm the PC password to test the saved connection.",async password=>
            {
                using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(45));
                SftpConnectionSettings? candidate=null;
                await SftpProfileSession.ConfigureAsync(password,stored=>candidate=CopyConnection(stored),false);
                try
                {
                    if(!Current())return;
                    var result=await SftpProfileSession.InspectDestinationAsync(candidate!,false,false,limit.Token,readOnly:true);
                    if(Current())SetConnectionResult(result.HasProfile?"The saved connection is reachable.":"No WalletVault profile was found in the saved folder.");
                }
                finally{candidate!.Password=candidate.PrivateKey="";}
            });
        }
        SftpConnectionSettings CopyConnection(SftpConnectionSettings stored)=>new()
        {
            Host=stored.Host,Port=stored.Port,User=stored.User,Directory=stored.Directory,
            Password=stored.Password,PrivateKey=stored.PrivateKey,Fingerprint=stored.Fingerprint,
            ClassicalExchangeIdentity=stored.ClassicalExchangeIdentity,Revision=stored.Revision,HeadHash=stored.HeadHash
        };
        Grid ConnectionEditor()
        {
            var box=new Grid { Margin=new(15,9,15,8) };
            box.RowDefinitions.Add(new() {Height=GridLength.Auto});
            box.RowDefinitions.Add(new() {Height=GridLength.Auto});
            box.RowDefinitions.Add(new() {Height=GridLength.Auto});
            box.RowDefinitions.Add(new() {Height=GridLength.Auto});
            var heading=TextLabel("New SFTP connection",13,true);heading.Margin=new(0,0,0,6);box.Children.Add(heading);
            var fields=new Grid();Grid.SetRow(fields,1);box.Children.Add(fields);
            for(int i=0;i<7;i++)
                fields.ColumnDefinitions.Add(new() {Width=i%2==1?new(12):i==2?new(70):new(i==4?1.105:1,GridUnitType.Star)});
            var input=new TextBox[4];
            var labels=new[]{"Host","Port","User","Folder"};
            var examples=new[]{"sftp.example.com","22","username","/profile/name"};
            for(int i=0;i<labels.Length;i++)
            {
                var group=new StackPanel();Grid.SetColumn(group,i*2);fields.Children.Add(group);
                var label=TextLabel(labels[i],11.5,secondary:true);label.Margin=new(0,0,0,4);group.Children.Add(label);
                var field=new TextBox { MinHeight=30,BorderThickness=new(0),Padding=new(9,0,9,0),FontSize=12*TextScale.Factor,
                    VerticalContentAlignment=VerticalAlignment.Center, MaxLength=i switch {0=>253,1=>5,2=>128,_=>512}};
                field.SetResourceReference(BackgroundProperty,"InputBrush");
                AutomationProperties.SetLabeledBy(field,label);AutomationProperties.SetName(field,labels[i]);
                var holder=new Grid();holder.Children.Add(field);
                var hint=TextLabel(examples[i],12.5,secondary:true);hint.Opacity=.62;hint.Margin=new(9,0,6,0);
                hint.IsHitTestVisible=false;
                holder.Children.Add(hint);field.TextChanged+=(_,_)=>hint.Visibility=field.Text.Length==0?Visibility.Visible:Visibility.Collapsed;
                group.Children.Add(Outline(holder,6,"InputBrush","UnlockInputStrokeBrush"));input[i]=field;
            }
            async Task NewConnection(bool connect)
            {
                if(inFlight||!Current())return;
                var host=input[0].Text.Trim();
                var user=input[2].Text.Trim();
                var folder=input[3].Text.Trim();
                int port=22;
                if(host.Length==0||user.Length==0||folder.Length==0 ||
                    input[1].Text.Length>0&&(!int.TryParse(input[1].Text,out port)||port is <1 or >65535))
                {
                    SetConnectionResult("Enter a host, user and folder. Use a port from 1 to 65535.");
                    return;
                }
                bool hasSaved=core.RemoteRequired&&File.Exists(SftpProfileSession.BootstrapPath);
                if(!hasSaved)
                {
                    Subpage("Connect existing SFTP profile");
                    ShowExistingSftpProfile(body,Render,ExitLoginSettings,(host,port,user,folder));
                    return;
                }
                await WithPassword(connect?"Connect to server":"Test connection",
                    "Confirm the PC password to use the saved SFTP credentials. All connection settings stay hidden.",async password=>
                {
                    SftpConnectionSettings? candidate=null;
                    await SftpProfileSession.ConfigureAsync(password,stored=>
                    {
                        var draft=CopyConnection(stored);
                        if(!string.Equals(draft.Host,host,StringComparison.OrdinalIgnoreCase)||draft.Port!=port)
                            draft.Fingerprint="";
                        draft.Host=host;draft.Port=port;draft.User=user;draft.Directory=folder;
                        draft.Validate(allowUnpinned:true);candidate=draft;
                    },false);
                    var settings=candidate!;
                    try
                    {
                        if(!await ConfirmSftpIdentity(settings,Current)||!Current())return;
                        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(45));
                        var result=await SftpProfileSession.InspectDestinationAsync(settings,false,false,limit.Token,readOnly:true);
                        if(!Current())return;
                        if(!result.HasProfile)
                        {
                            SetConnectionResult("No WalletVault profile was found in the entered folder.");
                            return;
                        }
                        if(!connect){SetConnectionResult("The verified server and profile folder are reachable.");return;}
                        await SftpProfileSession.VerifyConnectionRevisionAsync(settings,password,limit.Token);
                        if(!Current()||!await ShowConfirmationPrompt("Use this connection?",
                            "WalletVault verified the same server profile. The saved connection will use the details you entered.","Use connection")||!Current())return;
                        await SftpProfileSession.ConfigureAsync(password,stored=>
                        {
                            if(!Current()||stored.Revision!=settings.Revision||stored.HeadHash!=settings.HeadHash)
                                throw new OperationCanceledException();
                            stored.Host=host;stored.Port=port;stored.User=user;stored.Directory=folder;stored.Fingerprint=settings.Fingerprint;
                        });
                        if(Current()) ExitLoginSettings();
                    }
                    finally{settings.Password=settings.PrivateKey="";}
                });
            }
            var buttons=Buttons(LoginButton("Test connection",async()=>await RunUiAction(()=>NewConnection(false))),
                LoginButton("Connect…",async()=>await RunUiAction(()=>NewConnection(true)),true));
            buttons.HorizontalAlignment=HorizontalAlignment.Right;buttons.Margin=new(0,8,0,0);
            Grid.SetRow(buttons,2);box.Children.Add(buttons);
            connectionResult.Margin=new(0,6,0,0);
            Grid.SetRow(connectionResult,3);box.Children.Add(connectionResult);
            return box;
        }
        void Subpage(string title)
        {
            ClearFields();body.Children.Clear();scroll.ScrollToTop();
            Header(title);
            var back=LoginButton("Back to settings",Render);back.Margin=new(0,10,0,12);body.Children.Add(back);
        }
        async Task ChangeLocal(bool create)
        {
            if(!await ShowConfirmationPrompt(create?"Create a new local profile?":"Switch to the local profile?",
                create?"WalletVault will use a new empty folder. Your existing profiles stay in their current locations.":
                    File.Exists(Path.Combine(CoreClient.DataRoot,"vault.credential"))
                        ?"WalletVault will use the saved local profile on this PC. The server profile stays on the server."
                        :"Set a PC password for a new empty local profile. Your encrypted profile stays on the server.",
                create?"Create new":"Switch to local")||!Current())return;
            string rootPath=CoreClient.DataRoot;
            if(create)
            {
                rootPath=NewLockedProfileFolder("data-");
                LocalProfileLocationStore.Save(new(false,rootPath,null,null,[]));
            }
            StorageModeStore.Save(false);
            core.RemoteRequired=false;storageEpoch++;CoreClient.DataRoot=rootPath;
            missingLocalProfile=create?null:LocalProfileLocationStore.Missing(LocalProfileLocationStore.Current);
            ExitLoginSettings();
            if(missingLocalProfile!=null||File.Exists(Path.Combine(rootPath,"vault.credential")))ShowLocalUnlock();
            else
            {
                masterPasswordConfigured=standardProtection=paired=sftpLocked=false;
                DisplayUnlockedStorage();Navigate("phone");ShowSecurityWorkspace("password");
            }
        }
        string NewLockedProfileFolder(string prefix)
        {
            string parent=testing?fixtureRoot!:Path.GetDirectoryName(LocalProfileLocationStore.DefaultDirectory)!;
            string path=Path.Combine(parent,prefix+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return path;
        }
        void ShowRecovery()
        {
            Subpage("Recovery");
            body.Children.Add(LoginButton("Restore from backup",async()=>
            {
                if(!await ShowConfirmationPrompt("Use a separate local profile?",
                    "Recovery will use a new empty folder. Your existing profiles stay in their current locations.","Continue")||!Current())return;
                string path=NewLockedProfileFolder("recovery-");
                LocalProfileLocationStore.Save(new(false,path,null,null,[]));CoreClient.DataRoot=path;
                StorageModeStore.Save(false);core.RemoteRequired=sftpLocked=masterPasswordConfigured=paired=standardProtection=false;storageEpoch++;
                missingLocalProfile=null;ExitLoginSettings();DisplayUnlockedStorage();ShowRestoreExistingProfile();
            }));
            if(missingLocalProfile!=null)
            {
                AddRecoveryAction("Locate existing profile",LocateLockedLocalProfile);
                if(File.Exists(Path.Combine(CoreClient.DataRoot,"reset.authorized")))
                    AddRecoveryAction("Resume approved PC reset",async()=>
                    {
                        var pass=SecretField(body,"PC password for approved reset");
                        var resume=LoginButton("Resume reset",async()=>
                        {
                            localLocationChanging=true;
                            try
                            {
                                var result=await Run(new(){["action"]="app_reset",["mode"]="resume",["password"]=pass.Password},[pass],false);
                                if(result!=null){missingLocalProfile=null;await FinishApplicationReset(result["phone_reset"]?.GetValue<bool>()==true,result["monero_blocks_deleted"]?.GetValue<bool>()==true);}
                            }
                            finally{localLocationChanging=false;}
                        });
                        WizardFlowPage.BindPcPasswordConfirmation(pass,resume,isDefault:false);body.Children.Add(resume);
                        await Task.CompletedTask;
                    });
            }
            if(core.RemoteRequired)
            {
                AddRecoveryAction("Clear stale lock…",()=>WithPassword("Inspect server lock",
                    "Confirm the PC password to check the saved profile's lock.",password=>ClearUnlockStaleLock(password,Current)));
                AddRecoveryAction("Restore local SFTP backup",()=>WithPassword("Restore local SFTP backup",
                    "Enter the PC password used to create the local backup.",async password=>
                    {
                        ExitLoginSettings();
                        await RestoreLocalSftpBackup(password,_=>{});
                    }));
                AddRecoveryAction("Show saved public SSH key",()=>WithPassword("Saved public SSH key",
                    "Confirm the PC password to show the public SSH key.",async password=>
                    {
                        string value="";
                        await SftpProfileSession.ConfigureAsync(password,stored=>value=stored.PrivateKey.Length>0?
                            SftpProfileSession.PublicFromPrivate(stored.PrivateKey):"This profile uses SFTP password authentication.",false);
                        if(Current())body.Children.Add(new TextBox { Text=value,IsReadOnly=true,TextWrapping=TextWrapping.Wrap,Margin=new(0,12,0,0) });
                    }));
                var empty=new CheckBox { Content=T("The destination is empty and I will restore my independent full backup."),Margin=new(0,12,0,4) };
                body.Children.Add(empty);
                var create=LoginButton("Create empty SFTP recovery destination",()=>_=WithPassword("Create the recovery destination",
                    "Confirm the PC password to create an empty destination for your backup.",async password=>
                    {
                        var recovered=await SftpProfileSession.StartRecoveryDestinationAsync(password);
                        if(!Current()){recovered.Dispose();return;}
                        core.Remote=recovered;core.RemoteRequired=true;sftpLocked=false;StorageModeStore.Save(true);
                        ExitLoginSettings();await RefreshRecords();Navigate("backups");DisplayUnlockedStorage();
                    }));
                create.IsEnabled=false;empty.Checked+=(_,_)=>create.IsEnabled=true;empty.Unchecked+=(_,_)=>create.IsEnabled=false;
                body.Children.Add(create);
            }
            AddRecoveryAction("Server setup and recovery help",()=>{ShowSftpServerInstructions();return Task.CompletedTask;});
        }
        void AddRecoveryAction(string text,Func<Task> run)
        {
            var button=LoginButton(text,async()=>await RunUiAction(run));
            button.Margin=new(0,8,0,0);body.Children.Add(button);
        }
        async Task ResetCaches()
        {
            var typed=new TextBox { MinHeight=32 };
            AutomationProperties.SetName(typed,"Type RESET to confirm");
            if(!await ShowModalPrompt("Reset local data",
                "This removes the local encrypted SFTP cache. Your wallet keys, local profiles, backups and server profile are kept. Type RESET to confirm.",
                typed,false,true,"Reset",PromptKind.Warning,typed,()=>typed.Text=="RESET")||!Current())return;
            try
            {
                string parent=Path.GetDirectoryName(SftpProfileSession.BootstrapPath)!;
                LocalProfileLocationStore.RejectLinkedAncestors(parent);
                string prefix=Path.GetFileName(SftpProfileSession.BootstrapPath)+".";
                if(Directory.Exists(parent))
                    foreach(var file in Directory.EnumerateFiles(parent,prefix+"*.cache"))
                    {
                        string name=Path.GetFileName(file);
                        if(Guid.TryParseExact(name[prefix.Length..^6],"N",out _) && (File.GetAttributes(file)&FileAttributes.ReparsePoint)==0)
                            File.Delete(file);
                    }
                await ShowErrorPrompt("Local cache reset","WalletVault will read the server profile again when you unlock.",success:true);
            }
            catch(Exception error)when(error is IOException or UnauthorizedAccessException)
            { await ShowErrorPrompt("Cannot reset local data","Check that this Windows account can access the WalletVault cache folder."); }
        }

        void Render()
        {
            ClearFields();
            if(connectionResult.Parent is Panel panel)panel.Children.Remove(connectionResult);
            body.Children.Clear();scroll.ScrollToTop();SetConnectionResult("");
            Header("Settings");
            var pill=Outline(TextLabel(LoginProfileLabel(),12.5,true),13,"LoginPillBrush","UnlockStrokeBrush");
            pill.Padding=new(11,0,11,0);pill.Height=26;
            var savedTest=LoginButton("Test connection",()=>_=TestSaved());savedTest.IsEnabled=core.RemoteRequired;
            var change=LoginButton("Change connection…",()=>{editing=true;Render();});
            var connection=new StackPanel();
            connection.Children.Add(Row("Connection",null,Buttons(savedTest,change)));
            connectionResult.Margin=new(15,0,15,8);
            if(!editing)connection.Children.Add(connectionResult);
            var switchLocal=LoginButton("Switch to local",async()=>await RunUiAction(()=>ChangeLocal(false)));switchLocal.IsEnabled=core.RemoteRequired;
            var connectionPanel=new StackPanel();
            connectionPanel.Children.Add(editing?ConnectionEditor():connection);
            if(!core.RemoteRequired&&File.Exists(SftpProfileSession.BootstrapPath))
                connectionPanel.Children.Add(Row("Saved server profile",null,LoginButton("Reconnect saved SFTP profile",
                    async()=>await RunUiAction(ReconnectSavedSftpProfile))));
            var settingsRows=new StackPanel();
            AddSettingsRows(settingsRows,Row("Current profile",null,pill),connectionPanel,
                Row("Local profile","Stored on this PC only.",Buttons(switchLocal,
                    LoginButton("Create new",async()=>await RunUiAction(()=>ChangeLocal(true))))));
            var reset=LoginButton("Reset…",()=>_=ResetCaches());
            reset.SetResourceReference(ForegroundProperty,"ErrorBrush");
            reset.SetResourceReference(BorderBrushProperty,"LoginDangerStrokeBrush");
            AddSettingsRows(settingsRows,
                Row("Recover with 24-word phrase","Restore access to an existing profile.",LoginButton("Recover…",ShowRecovery)),
                Row("Reset local data","Removes this PC's local profile cache. Server data is not touched.",reset,true));
            var selector=new StackPanel { Orientation=Orientation.Horizontal,Margin=new(2) };
            foreach(string choice in new[]{"System","Light","Dark"})
            {
                var toggle=new RadioButton { GroupName="LoginTheme",Content=choice,MinHeight=28,Padding=new(16,0,16,0),
                    FontSize=12*TextScale.Factor,IsChecked=choice.Equals(FluentTheme.Mode,StringComparison.OrdinalIgnoreCase) };
                toggle.SetResourceReference(StyleProperty,"LoginThemeChoice");
                AutomationProperties.SetName(toggle,choice);
                toggle.Checked+=async(_,_)=>await RunUiAction(async()=>
                {
                    string mode=choice.ToLowerInvariant();
                    if(mode==FluentTheme.Mode)return;
                    try
                    {
                        RemoteProfileCrypto.AtomicLocal(LoginThemePath,System.Text.Encoding.UTF8.GetBytes(mode),trackSave:false);
                        pendingLoginTheme=mode;
                        FluentTheme.SetMode(this,mode,false);
                    }
                    catch(Exception error)when(error is IOException or UnauthorizedAccessException)
                    {
                        Render();
                        await ShowErrorPrompt("Settings could not be saved","This Windows account could not save the selected theme.");
                    }
                });
                selector.Children.Add(toggle);
            }
            var theme=new Border { Child=selector,CornerRadius=new(7) };theme.SetResourceReference(Border.BackgroundProperty,"LoginThemeTrackBrush");
            AddSettingsRows(settingsRows,Row("Theme","Follows Windows by default.",theme));
            body.Children.Add(Outline(settingsRows,8,"UnlockCardBrush","UnlockStrokeBrush"));
            UpdateActions();
        }
        Render();
        LoginSettingsHost.UpdateLayout();
        FocusBack();
        Dispatcher.InvokeAsync(FocusBack,System.Windows.Threading.DispatcherPriority.Loaded);
        void FocusBack()
        {
            if(Current() && backToUnlock is {IsVisible:true, IsEnabled:true} back && !root.IsKeyboardFocusWithin)
            {
                FocusManager.SetFocusedElement(PrivacyOverlay,back);
                Keyboard.Focus(back);
            }
        }
    }
}
