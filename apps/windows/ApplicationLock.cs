using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
namespace WalletVault;

// A privacy lock for the Windows UI. Local public metadata remains on disk.
// Missing/corrupt preferences never disable an existing profile's lock.
internal static class ApplicationLockStore
{
    private static string Preference=>Path.Combine(CoreClient.DataRoot,"app-lock.dpapi");
    internal static bool HasCredential=>File.Exists(Path.Combine(CoreClient.DataRoot,"vault.credential"));
    internal static bool Enabled
    {
        get {
            if(!HasCredential)return Directory.Exists(Path.Combine(CoreClient.DataRoot,"vaults"))&&Directory.EnumerateFiles(Path.Combine(CoreClient.DataRoot,"vaults"),"*.wvlt").Any();
            if(!File.Exists(Preference))return true;
            try {
                byte[] plain=ProtectedData.Unprotect(File.ReadAllBytes(Preference),null,DataProtectionScope.CurrentUser);
                try {using var settings=JsonDocument.Parse(plain);using var credential=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(CoreClient.DataRoot,"vault.credential")));return settings.RootElement.GetProperty("credential").GetString()!=credential.RootElement.GetProperty("id").GetString()||settings.RootElement.GetProperty("enabled").GetBoolean();}
                finally{CryptographicOperations.ZeroMemory(plain);}
            } catch(Exception e)when(e is IOException or UnauthorizedAccessException or CryptographicException or JsonException or KeyNotFoundException or InvalidOperationException){return true;}
        }
    }
    internal static int TimeoutMinutes {
        get {try {if(!HasCredential||!File.Exists(Preference))return 3;byte[] plain=ProtectedData.Unprotect(File.ReadAllBytes(Preference),null,DataProtectionScope.CurrentUser);try {using var d=JsonDocument.Parse(plain);using var c=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(CoreClient.DataRoot,"vault.credential")));if(d.RootElement.GetProperty("credential").GetString()!=c.RootElement.GetProperty("id").GetString())return 3;return d.RootElement.TryGetProperty("minutes",out var m)&&m.TryGetInt32(out int n)&&n>=1&&n<=60?n:3;}finally{CryptographicOperations.ZeroMemory(plain);}}catch(Exception e)when(e is IOException or UnauthorizedAccessException or CryptographicException or JsonException or KeyNotFoundException or InvalidOperationException){return 3;}}
    }
    internal static void Save(bool enabled,int minutes=3)=>SaveAt(CoreClient.DataRoot,enabled,minutes,report:true);
    internal static void SaveAt(string root,bool enabled,int minutes,bool report=false)
    {
        using var credential=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root,"vault.credential")));
        byte[] plain=JsonSerializer.SerializeToUtf8Bytes(new{credential=credential.RootElement.GetProperty("id").GetString(),enabled,minutes=Math.Clamp(minutes,1,60)});
        string path=Path.Combine(root,"app-lock.dpapi");
        try
        {
            if(report && File.Exists(path) && Enabled==enabled && TimeoutMinutes==Math.Clamp(minutes,1,60))return;
            byte[] encrypted=ProtectedData.Protect(plain,null,DataProtectionScope.CurrentUser);
            if(report)ProfileSaveAudit.SaveLocal("application_lock_settings",root,encrypted.Length,
                ()=>RemoteProfileCrypto.AtomicLocal(path,encrypted));
            else RemoteProfileCrypto.AtomicLocal(path,encrypted);
        }
        finally {CryptographicOperations.ZeroMemory(plain);}
    }
}
public partial class MainWindow
{
    private bool remoteAppLock=true;
    private readonly UnlockRetryDelay unlockRetryDelay=new();
    private int remoteLockMinutes=3;
    private int AppLockMinutes=>core.RemoteRequired?remoteLockMinutes:ApplicationLockStore.TimeoutMinutes;
    private bool AppLockEnabled=>core.RemoteRequired?remoteAppLock:ApplicationLockStore.Enabled;
    private async Task SaveAppLock(bool enabled,int minutes=3)
    {
        if(core.Remote is {} session){await session.WriteDesktopAsync("desktop/app-lock.json",JsonSerializer.SerializeToUtf8Bytes(new{enabled,minutes=Math.Clamp(minutes,1,60)}));if(ReferenceEquals(core.Remote,session)){remoteAppLock=enabled;remoteLockMinutes=Math.Clamp(minutes,1,60);}}
        else {if(core.RemoteRequired)throw new IOException("Unlock the SFTP profile first.");ApplicationLockStore.Save(enabled,minutes);}
    }
    private void LoadRemoteAppLock(SftpProfileSession session)
    {
        remoteAppLock=true;remoteLockMinutes=3;byte[]? bytes=session.ReadDesktop("desktop/app-lock.json");if(bytes==null)return;
        try{using var doc=JsonDocument.Parse(bytes);remoteAppLock=doc.RootElement.GetProperty("enabled").GetBoolean();if(doc.RootElement.TryGetProperty("minutes",out var m)&&m.TryGetInt32(out int n)&&n>=1&&n<=60)remoteLockMinutes=n;}finally{CryptographicOperations.ZeroMemory(bytes);}
    }
    private void ShowApplicationLockEditor()=>_ = EditApplicationLock();

    private async Task EditApplicationLock()
    {
        if(!masterPasswordConfigured)
        {
            await ShowErrorPrompt("PC password required","Create your PC password first. Application lock turns on automatically.",kind:PromptKind.Information);
            return;
        }
        var body=new StackPanel { Tag="form_body" };
        if(core.RemoteRequired)
        {
            var note=T("The PC password is required to reconnect to SFTP, even if automatic locking is disabled.","Caption");
            note.Margin=new Thickness(0,0,0,12);
            body.Children.Add(note);
        }
        var enabled=new CheckBox{Content="Enable application lock",IsChecked=AppLockEnabled,Margin=new Thickness(0)};body.Children.Add(enabled);
        var timeout=new AccessibleComboBox{ItemsSource=new[]{1,3,5,10,15,30,60}.Append(AppLockMinutes).Distinct().Order().ToArray(),
            SelectedItem=AppLockMinutes,IsEnabled=enabled.IsChecked==true};
        Field(body,"Automatically lock after (minutes)",timeout);
        enabled.Checked+=(_,_)=>timeout.IsEnabled=true;enabled.Unchecked+=(_,_)=>timeout.IsEnabled=false;
        var password=SecretField(body,"Current PC password");
        bool saving=false;
        var save=AsyncButton("Save",async()=>{
            if(!WizardFlowPage.HasPassword(password)||saving)return;
            saving=true;body.IsEnabled=false;
            try
            {
                long epoch=storageEpoch;
                await coreGate.WaitAsync();
                try
                {
                    if(sftpLocked||epoch!=storageEpoch)return;
                    await core.ExecuteAsync(new(){["action"]="storage_password_check",["password"]=password.Password});
                }
                finally { coreGate.Release(); }
                if(sftpLocked||epoch!=storageEpoch)return;
                await SaveAppLock(enabled.IsChecked==true,(int)timeout.SelectedItem);
            }
            catch(Exception e)when(e is not OutOfMemoryException)
            {
                if(!sftpLocked)
                {
                    body.IsEnabled=true;
                    await ShowErrorPrompt("Lock setting was not changed",UserFacingFailure(e.Message,"storage_password_check"),password);
                }
                return;
            }
            finally { saving=false;body.IsEnabled=true; }
            closeFormDialog?.Invoke();
        },true);
        WizardFlowPage.BindPcPasswordConfirmation(password,save);
        var lockNow=AsyncButton("Lock now",async()=>{closeFormDialog?.Invoke();await LockSftp();});
        FinalActionRow(body,save,lockNow);
        try { await ShowFormDialog(FormDialogCard("Application lock","Hide wallet details when WalletVault locks.",body,()=>closeFormDialog?.Invoke()),
            password,()=>!saving); }
        finally { password.Clear();secrets.Remove(password); }
        if(!sftpLocked&&page=="phone")ShowSecurityWorkspace();
    }
    private StackPanel BeginUnlockForm()
    {
        ExitLoginSettings();
        ClearSecrets();
        ApplySavedLoginTheme();
        PrivacyProfileName.Text=LoginProfileLabel();
        page="storage_unlock";ApplyPageLayout();ContentHost.Content=null;
        BackButton.Visibility=Visibility.Collapsed;InfoBar.Visibility=Visibility.Collapsed;Summary.Text="";
        var body=new StackPanel();
        PrivacyContent.Content=body;PrivacyOverlay.Visibility=Visibility.Visible;AppContent.Visibility=Visibility.Hidden;NavigationPane.Visibility=Visibility.Collapsed;NavigationPane.IsEnabled=false;PrivacyScroll.ScrollToTop();UpdateActivityPrivacy();QueueActivityRefresh();
        return body;
    }
    private PasswordBox UnlockPassword(Panel body)
    {
        var password=new PasswordBox();
        secrets.Add(password);
        AutomationProperties.SetName(password,"Password");
        AutomationProperties.SetLabeledBy(password,PrivacyPasswordLabel);
        KeyboardNavigation.SetTabIndex(password,0);
        password.Margin=new Thickness(0);
        password.MinWidth=0;
        password.MinHeight=40;
        password.Padding=new Thickness(0);
        password.FontFamily=new FontFamily("Consolas");
        password.VerticalContentAlignment=VerticalAlignment.Center;
        password.PasswordChar='•';
        password.FontSize=13*TextScale.Factor;
        password.SetResourceReference(StyleProperty,"LoginPasswordField");
        password.SetResourceReference(ForegroundProperty,"TextBrush");
        password.SetResourceReference(BackgroundProperty,"InputBrush");
        password.SetResourceReference(BorderBrushProperty,"UnlockInputStrokeBrush");

        var field=new Grid();
        field.Children.Add(password);
        var focusLine=new Border { Height=2, VerticalAlignment=VerticalAlignment.Bottom,
            CornerRadius=new CornerRadius(0,0,6,6), Margin=new Thickness(1,0,1,0),
            IsHitTestVisible=false, Visibility=Visibility.Collapsed };
        focusLine.SetResourceReference(Border.BackgroundProperty,"UnlockActionBrush");
        field.Children.Add(focusLine);
        field.IsKeyboardFocusWithinChanged+=(_,_) =>
            focusLine.Visibility=field.IsKeyboardFocusWithin?Visibility.Visible:Visibility.Collapsed;
        var preview=new Border { Visibility=Visibility.Collapsed, IsHitTestVisible=false,
            VerticalAlignment=VerticalAlignment.Center, Margin=new Thickness(13,0,43,0), ClipToBounds=true };
        field.Children.Add(preview);
        var reveal=new Button { Width=40, MinWidth=0, MinHeight=0, Margin=new Thickness(0,1,8,2),
            Padding=new Thickness(0), BorderThickness=new Thickness(0), Background=Brushes.Transparent,
            HorizontalAlignment=HorizontalAlignment.Right, HorizontalContentAlignment=HorizontalAlignment.Center,
            Content=AssetIcons.Glyph("\uE890",16), ToolTip="Hold to show PC password" };
        AutomationProperties.SetName(reveal,"Hold to show PC password");
        KeyboardNavigation.SetTabIndex(reveal,1);
        reveal.SetResourceReference(StyleProperty,"LoginPasswordEye");
        var eye=(TextBlock)reveal.Content;
        eye.SetResourceReference(TextBlock.ForegroundProperty,"SecondaryTextBrush");
        field.Children.Add(reveal);
        body.Children.Add(field);
        var error=T("","Caption");
        error.Visibility=Visibility.Collapsed;
        error.Margin=new Thickness(0,6,0,0);
        error.SetResourceReference(TextBlock.ForegroundProperty,"ErrorBrush");
        AutomationProperties.SetLiveSetting(error,AutomationLiveSetting.Polite);
        body.Children.Add(error);
        password.Tag=error;
        password.PasswordChanged+=(_,_) =>
        {
            if(error.Visibility!=Visibility.Visible)return;
            error.Visibility=Visibility.Collapsed;
            password.SetResourceReference(BorderBrushProperty,"UnlockInputStrokeBrush");
            focusLine.SetResourceReference(Border.BackgroundProperty,"UnlockActionBrush");
        };
        error.IsVisibleChanged+=(_,_) => focusLine.SetResourceReference(Border.BackgroundProperty,
            error.IsVisible?"ErrorBrush":"UnlockActionBrush");

        void SetMaskOpacity(double opacity)
        {
            if(password.Template?.FindName("PART_ContentHost",password) is UIElement mask)
                mask.Opacity=opacity;
        }
        void HidePassword()
        {
            eye.Text="\uE890";
            preview.Background=null;
            preview.Visibility=Visibility.Collapsed;
            SetMaskOpacity(1);
        }
        void ShowPasswordWhileHeld()
        {
            if(!IsActive||!PrivacyOverlay.IsVisible||ErrorOverlay.IsVisible||storageBusy||
                !WizardFlowPage.HasPassword(password))return;
            var value=new FormattedText(password.Password,Language.GetSpecificCulture(),FlowDirection.LeftToRight,
                new Typeface(PrivacyPasswordLabel.FontFamily,password.FontStyle,password.FontWeight,password.FontStretch),
                password.FontSize,password.Foreground,VisualTreeHelper.GetDpi(password).PixelsPerDip)
                { MaxTextWidth=Math.Max(1,field.ActualWidth-56), MaxLineCount=1, Trimming=TextTrimming.CharacterEllipsis };
            var drawing=new DrawingGroup();
            using(var target=drawing.Open())
            {
                target.DrawRectangle(Brushes.Transparent,null,new Rect(0,0,value.MaxTextWidth,value.Height));
                target.DrawText(value,new Point());
            }
            preview.Height=value.Height;
            preview.Background=new DrawingBrush(drawing) { Stretch=Stretch.None,AlignmentX=AlignmentX.Left };
            preview.Visibility=Visibility.Visible;
            eye.Text="\uED1A";
            SetMaskOpacity(0);
        }

        // The reveal is a render-only, momentary preview. The PasswordBox
        // remains the only input and there is no plain text clipboard surface.
        reveal.PreviewMouseLeftButtonDown+=(_,e)=>
        {
            e.Handled=true;
            reveal.Focus();
            if(reveal.CaptureMouse())ShowPasswordWhileHeld();
        };
        reveal.PreviewMouseLeftButtonUp+=(_,e)=>
        {
            e.Handled=true;
            reveal.ReleaseMouseCapture();
            HidePassword();
        };
        reveal.PreviewKeyDown+=(_,e)=>
        {
            if(e.Key!=Key.Space)return;
            e.Handled=true;
            if(!e.IsRepeat)ShowPasswordWhileHeld();
        };
        reveal.PreviewKeyUp+=(_,e)=>
        {
            if(e.Key!=Key.Space)return;
            e.Handled=true;
            HidePassword();
        };
        EventHandler deactivated=(_,_)=>HidePassword();
        field.Loaded+=(_,_)=>Deactivated+=deactivated;
        field.Unloaded+=(_,_)=>{Deactivated-=deactivated;HidePassword();};
        reveal.LostMouseCapture+=(_,_)=>HidePassword();
        reveal.LostKeyboardFocus+=(_,_)=>HidePassword();
        field.IsVisibleChanged+=(_,_)=>{if(!field.IsVisible)HidePassword();};
        password.PasswordChanged+=(_,_)=>HidePassword();
        password.IsVisibleChanged+=(_,_)=>{if(password.IsVisible&&!secrets.Contains(password))secrets.Add(password);};
        return password;
    }

    private Button UnlockAction(Panel body,Func<Task> run)
    {
        var button=AsyncButton("Unlock",run,true);
        KeyboardNavigation.SetTabIndex(button,2);
        button.Margin=VerticalBlockPanel.Before;
        button.MinHeight=40;
        button.HorizontalContentAlignment=HorizontalAlignment.Center;
        var caption=(TextBlock)button.Content;
        caption.FontWeight=FontWeights.SemiBold;
        caption.FontSize=13.5*TextScale.Factor;
        caption.SetBinding(TextBlock.ForegroundProperty,new Binding(nameof(Foreground)){Source=button});
        button.SetResourceReference(StyleProperty,"UnlockAction");
        button.IsDefault=true;
        body.Children.Add(button);
        return button;
    }

    private void BindUnlockEnter(PasswordBox password,Button unlock)
    {
        password.KeyDown+=(_,e)=>{if(e.Key==System.Windows.Input.Key.Enter&&ErrorOverlay.Visibility!=Visibility.Visible&&!storageBusy&&unlock.IsEnabled){e.Handled=true;unlock.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));}};
    }
    private void ShowLocalUnlock()
    {
        var body=BeginUnlockForm();
        var password=UnlockPassword(body);
        var unlock=UnlockAction(body,async()=>{
            if(!WizardFlowPage.HasPassword(password)||storageBusy||unlockRetryDelay.Remaining(Environment.TickCount64)>TimeSpan.Zero)return;storageBusy=true;long epoch=storageEpoch;
            Guid? unlockActivity=activityHub?.Start("unlock");
            refreshUnlockDelay?.Invoke();
            try {
                if(missingLocalProfile!=null)
                {
                    if(LocalProfileLocationStore.Missing(LocalProfileLocationStore.Current)!=null)
                        throw new IOException("The configured local profile is unavailable.");
                    missingLocalProfile=null;
                }
                await coreGate.WaitAsync();
                try {await core.ExecuteAsync(new(){["action"]="storage_password_check",["password"]=password.Password});}
                finally {coreGate.Release();}
                if(epoch!=storageEpoch)return;
                unlockRetryDelay.Succeeded();password.Clear();providers=ProviderSettingsStore.Load(providerFile);sftpLocked=false;await RefreshRecords();
                if(epoch!=storageEpoch||sftpLocked)return;
                Navigate("wallets");DisplayUnlockedStorage();storageInteraction=Environment.TickCount64;
                rejectedUnlockAttempts=0;if(unlockActivity is {} success){activityHub?.LogCode("PROFILE_UNLOCKED","app",success);activityHub?.Finish(success,ActivityOutcome.Completed);}
            }catch(Exception e)when(e is not OutOfMemoryException){if(epoch!=storageEpoch)return;var safe=SafeActivityFailure("storage_password_check",e);if(safe.Code=="PASSWORD_NOT_ACCEPTED"){unlockRetryDelay.Failed(Environment.TickCount64);rejectedUnlockAttempts++;}if(unlockActivity is {} failure)activityHub?.Finish(failure,ActivityOutcome.Failed,safe,attempt:safe.Code=="PASSWORD_NOT_ACCEPTED"?rejectedUnlockAttempts:null);ShowUnlockFailure(password,safe.Code);}
            finally{storageBusy=false;RefreshNavigationState();refreshUnlockDelay?.Invoke();}
        });
        BindUnlockEnter(password,unlock);
        BindUnlockDelay(body,password,unlock);
        password.Focus();
    }
    private static void ShowUnlockFailure(PasswordBox password,string code)
    {
        password.Clear();
        if(!password.IsVisible)return;
        password.Focus();
        if(code!="PASSWORD_NOT_ACCEPTED"||password.Tag is not TextBlock error)return;
        error.Text="Incorrect password. Try again.";
        error.Visibility=Visibility.Visible;
        password.SetResourceReference(BorderBrushProperty,"ErrorBrush");
        if(System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(error) is {} peer)
            peer.RaiseAutomationEvent(System.Windows.Automation.Peers.AutomationEvents.LiveRegionChanged);
    }
    private Action? refreshUnlockDelay;
    private void BindUnlockDelay(FrameworkElement body,PasswordBox password,Button unlock)
    {
        var timer=new System.Windows.Threading.DispatcherTimer{Interval=TimeSpan.FromMilliseconds(250)};
        var update=WizardFlowPage.BindPcPasswordConfirmation(password,unlock,()=>!storageBusy&&unlockRetryDelay.Remaining(Environment.TickCount64)<=TimeSpan.Zero);
        void Tick()=>update();
        refreshUnlockDelay=Tick;timer.Tick+=(_,_)=>Tick();timer.Start();Tick();body.Unloaded+=(_,_)=>{timer.Stop();if(refreshUnlockDelay==Tick)refreshUnlockDelay=null;};
        body.Loaded+=(_,_)=>{refreshUnlockDelay=Tick;timer.Start();Tick();};
    }
}
