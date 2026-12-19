using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
namespace WalletVault;
public partial class MainWindow
{
    private async Task RunSecurityUiChecks()
    {
        string originalRoot=CoreClient.DataRoot;bool oldPaired=paired,oldOffline=offlineCreationAvailable;double width=Width,height=Height;
        string root=Path.Combine(fixtureRoot!,"security-onboarding");Directory.CreateDirectory(root);storageTimer.Stop();
        const string password="Synthetic security onboarding password 0320!";
        async Task Until(Func<bool> condition, [System.Runtime.CompilerServices.CallerLineNumber] int line=0){var watch=System.Diagnostics.Stopwatch.StartNew();while(!condition()){if(watch.Elapsed>TimeSpan.FromSeconds(40))throw new InvalidOperationException($"Security UI operation did not finish at line {line}.");await Task.Delay(50);}}
        Button Button(string name){UpdateLayout();return Descendants(ContentHost).OfType<Button>().Single(b=>AutomationProperties.GetName(b)==name);}
        async Task Capture(string name){UpdateLayout();await Task.Delay(250);await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);ScreenCapture.Save(this,Path.Combine(AppContext.BaseDirectory,name));}
        try {
            CoreClient.DataRoot=root;await RefreshRecords();paired=false;offlineCreationAvailable=false;Width=1024;Height=683;Left=0;Top=0;
            Navigate("phone");await Capture("ui-wpf-security-reference.png");
            if(BackButton.Visibility!=Visibility.Collapsed||Button("Change phone PIN").IsEnabled||!Button("Change phone PIN").IsVisible)throw new InvalidOperationException("Password-first reference, right editor or permanent disabled PIN control is incorrect.");
            if(Button("Change pairing").IsEnabled||Button("Lock settings").IsEnabled)throw new InvalidOperationException("Phone or lock setup was enabled before password creation.");
            Button("Change password").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));UpdateLayout();
            var fields=Descendants(PageHost).OfType<PasswordBox>().ToArray();fields[0].Password=password;fields[1].Password=password+"mismatch";Button("Create PC password").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));await Until(()=>ErrorOverlay.Visibility==Visibility.Visible);
            if(fields[0].Password!=password||fields[1].Password!=password+"mismatch")throw new InvalidOperationException("Password validation destroyed the form.");ErrorPromptOk.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            fields[1].Password=password;Button("Create PC password").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));await Until(()=>masterPasswordConfigured&&PageTitle.Text=="Security"&&!busy);
            if(!ApplicationLockStore.Enabled||!Button("Change pairing").IsEnabled||fields.Any(f=>f.Password.Length>0))throw new InvalidOperationException("Creating the real PC credential did not enable privacy lock, enable pairing or clear passwords.");
            Navigate("create");if(Descendants(ContentHost).OfType<PasswordBox>().Any())throw new InvalidOperationException("A financial key was offered before phone protection setup.");
            Navigate("phone");Button("Lock settings").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            UpdateLayout();
            if(!FormDialogOverlay.IsVisible||PageHost.Content is WizardFlowPage||BackButton.IsVisible)
                throw new InvalidOperationException("Application lock did not open over Security.");
            await Capture("ui-wpf-security-lock-settings.png");
            await LockSftp();UpdateLayout();if(PrivacyModeTitle.Text!="Unlock"||records.Count!=0||AppContent.Visibility!=Visibility.Hidden||PrivacyOverlay.Visibility!=Visibility.Visible)throw new InvalidOperationException("Local app lock exposed content.");await CheckUnlockLayout(name=>Capture(name+".png"));await Capture("ui-wpf-security-local-locked.png");
            var unlock=Descendants(PrivacyContent).OfType<PasswordBox>().Single();unlock.Password="Incorrect synthetic PC password";
            var unlockButton=Descendants(PrivacyContent).OfType<Button>().Single(b=>AutomationProperties.GetName(b)=="Unlock");unlockButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            await Until(()=>!storageBusy && unlock.Tag is TextBlock { IsVisible:true, Text:"Incorrect password. Try again." });
            if(unlock.Password.Length!=0 || ErrorOverlay.IsVisible)throw new InvalidOperationException("Rejected unlock must clear the field and show an inline error.");
            if(!sftpLocked||PrivacyOverlay.Visibility!=Visibility.Visible)throw new InvalidOperationException("Incorrect PC password unlocked the app.");
            unlock.Password=password;await Until(()=>unlockButton.IsEnabled);unlock.RaiseEvent(new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,PresentationSource.FromVisual(this)!,0,System.Windows.Input.Key.Enter){RoutedEvent=System.Windows.Input.Keyboard.KeyDownEvent});await Until(()=>!sftpLocked&&!storageBusy);if(PrivacyOverlay.Visibility!=Visibility.Collapsed||AppContent.Visibility!=Visibility.Visible)throw new InvalidOperationException("Correct PC password did not restore the interface.");
            if(new[]{NavWallets,NavAddressBook,NavTransactions,NavBackups,NavPhone,NavStarter,NavAbout,NavHelp,NavSettings}.Any(b=>!b.IsEnabled))throw new InvalidOperationException("Local unlock left navigation disabled while background balances could run.");
            NavSettings.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));if(page!="settings")throw new InvalidOperationException("Navigation did not work after local unlock.");
            await coreGate.WaitAsync();var racingLock=LockSftp();UpdateLayout();
            var racingPassword=Descendants(PrivacyContent).OfType<PasswordBox>().Single();racingPassword.Password=password;
            var racingUnlock=Descendants(PrivacyContent).OfType<Button>().Single(b=>AutomationProperties.GetName(b)=="Unlock");racingUnlock.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            await Task.Delay(50);if(!sftpLocked||PrivacyOverlay.Visibility!=Visibility.Visible)throw new InvalidOperationException("Unlock raced past a finishing core operation.");
            coreGate.Release();await racingLock;await Until(()=>!sftpLocked&&!storageBusy);
            await SaveAppLock(true,10);if(ApplicationLockStore.TimeoutMinutes!=10||AppLockMinutes!=10)throw new InvalidOperationException("Inactivity timeout was not persisted.");
            await SaveAppLock(true,1);
            var previousInterval=storageTimer.Interval;
            storageTimer.Interval=TimeSpan.FromMilliseconds(50);
            operation=new CancellationTokenSource();
            try
            {
                var pending=ShowQr(new System.Text.Json.Nodes.JsonObject{
                    ["frames"]=new System.Text.Json.Nodes.JsonArray("synthetic-auto-lock-test"),
                    ["purpose"]="verify",["remaining_ms"]=4000});
                storageInteraction=Environment.TickCount64-61_000;
                storageTimer.Start();
                await Task.Delay(200);
                if(sftpLocked||pending.IsCompleted)throw new InvalidOperationException("Inactivity lock interrupted phone approval.");
                cancelInteraction?.Invoke();
                try { await pending; } catch(OperationCanceledException) { }
                if(phoneApprovalOpen||Environment.TickCount64-storageInteraction>5000)throw new InvalidOperationException("Inactivity timing did not resume after phone approval.");
            }
            finally { operation.Dispose();operation=null;storageTimer.Stop();storageTimer.Interval=previousInterval; }
            storageInteraction=Environment.TickCount64-61_000;storageTimer.Start();await Until(()=>sftpLocked&&Descendants(PrivacyContent).OfType<PasswordBox>().Any());storageTimer.Stop();
            var timedUnlock=Descendants(PrivacyContent).OfType<PasswordBox>().Single();timedUnlock.Password=password;
            Descendants(PrivacyContent).OfType<Button>().Single(b=>AutomationProperties.GetName(b)=="Unlock").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));await Until(()=>!sftpLocked&&!storageBusy);
            await SaveAppLock(false);if(ApplicationLockStore.Enabled)throw new InvalidOperationException("Optional local app lock could not be disabled.");await SaveAppLock(true);if(!ApplicationLockStore.Enabled)throw new InvalidOperationException("Optional local app lock could not be re-enabled.");
            Navigate("settings");var buttons=Descendants(ContentHost).OfType<Button>().Select(AutomationProperties.GetName).ToArray();if(buttons.Intersect(new[]{"Profile storage","Phone connection method","Change PC password","Security & recovery help"}).Any())throw new InvalidOperationException("Settings contains duplicate security actions.");
            // Configured layout has a permanently visible PIN action and every editor remains in the same workspace.
            paired=true;offlineCreationAvailable=true;Navigate("phone");Button("Change phone PIN").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));if(PageHost.Content is not WizardFlowPage { Title.Text: "Change phone PIN" })throw new InvalidOperationException("PIN utility replaced the security workspace.");await Capture("ui-wpf-security-pin.png");
            await CheckSecurityLayout(Capture);
        } finally {CancelOperation();core.Remote=null;core.RemoteRequired=false;sftpLocked=false;DisplayUnlockedStorage();CoreClient.DataRoot=originalRoot;Width=width;Height=height;await RefreshRecords();paired=oldPaired;offlineCreationAvailable=oldOffline;Navigate("wallets");storageTimer.Start();}
    }
    private async Task CheckUnlockLayout(Func<string,Task> capture, int? requestedDpi = null)
    {
        double scale=TextScale.SystemFactor;
        bool dark=FluentTheme.Dark,remote=core.RemoteRequired;
        var previousTheme=pendingLoginTheme;
        string originalMode=FluentTheme.Mode;
        string legacyDisplay=SftpProfileSession.BootstrapPath+".login-display";
        string[] oldValues=["hidden-host.example.test","19692","hidden-account","/hidden/path"];
        File.WriteAllBytes(legacyDisplay,System.Security.Cryptography.ProtectedData.Protect(
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { Host=oldValues[0],Port=19692,User=oldValues[2],Folder=oldValues[3] }),
            null,System.Security.Cryptography.DataProtectionScope.CurrentUser));
        Rect Bounds(FrameworkElement element,FrameworkElement parent) =>
            element.TransformToAncestor(parent).TransformBounds(new Rect(element.RenderSize));
        async Task Layout()=>await Dispatcher.InvokeAsync(UpdateLayout,System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        static void Click(Button button)=>button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        void AssertPrivate(DependencyObject root)
        {
            foreach(var element in Descendants(root))
            {
                string? value=element switch {TextBlock label=>label.Text,TextBox input=>input.Text,_=>null};
                string name=AutomationProperties.GetName(element);
                if(oldValues.Any(secret=>value?.Contains(secret,StringComparison.Ordinal)==true||name.Contains(secret,StringComparison.Ordinal)))
                    throw new InvalidOperationException("Locked UI exposed saved connection data.");
            }
        }
        try
        {
            core.RemoteRequired=true;
            foreach(bool useDark in new[]{false,true})
            {
                string theme=useDark?"dark":"light";
                pendingLoginTheme=theme;
                FluentTheme.SetMode(this,theme,false);
                TextScale.Apply(this,1);
                ShowSftpUnlock();
                await Layout();
                var password=Descendants(PrivacyContent).OfType<PasswordBox>().Single();
                var unlock=Descendants(PrivacyContent).OfType<Button>().Single(b=>AutomationProperties.GetName(b)=="Unlock");
                var card=Bounds(PrivacyCard,PrivacyOverlay);
                var field=Bounds(password,PrivacyOverlay);
                var action=Bounds(unlock,PrivacyOverlay);
                var gear=Bounds(LoginSettingsButton,PrivacyOverlay);
                var label=Bounds(PrivacyProfileName,PrivacyOverlay);
                var eye=Descendants(PrivacyContent).OfType<Button>().Single(b=>AutomationProperties.GetName(b)=="Hold to show PC password");
                if(Math.Abs(card.Width-437)>1 || Math.Abs(card.Left+card.Width/2-PrivacyScroll.ViewportWidth/2)>1 ||
                    Math.Abs(action.Width-field.Width)>1 || Math.Abs(action.Left-field.Left)>1 || Math.Abs(action.Top-field.Bottom-VerticalBlockPanel.Gap)>1 ||
                    Math.Abs(gear.Height-17)>1 || Math.Abs(gear.Right-field.Right)>1 ||
                    Math.Abs((gear.Top+gear.Height/2)-(label.Top+label.Height/2))>1 ||
                    PrivacyCard.BorderThickness!=new Thickness(0) || PrivacyCard.Effect!=null || PrivacyPasswordLabel.Text!="Password" ||
                    PrivacyProfileName.Text!="SFTP" ||
                    unlock.Content is not TextBlock { Text: "Unlock" } || !unlock.IsDefault || unlock.IsEnabled ||
                    AppContent.IsVisible || FooterArea.IsVisible || NavigationPane.IsVisible || activityPanel?.Locked!=true)
                    throw new InvalidOperationException($"Unlock v3 layout: card {card}; field {field}; button {action}; gear {gear}.");
                if(eye.Content is not TextBlock { Text: "\uE890" }) throw new InvalidOperationException("Unexpected password reveal icon.");
                if(Descendants(PrivacyContent).OfType<TextBlock>().Any(text=>text.IsVisible&&text!=unlock.Content&&text!=eye.Content))
                    throw new InvalidOperationException("Unlock contains status, error or other extra text.");
                AssertPrivate(PrivacyOverlay);
                password.Password="Fixture only";
                password.Focus();
                await Layout();
                if(!unlock.IsEnabled)throw new InvalidOperationException("The Unlock action rejected a filled password.");
                var passwordViewport=(ScrollViewer)password.Template.FindName("PART_ContentHost",password);
                if(Math.Abs(Bounds(passwordViewport,PrivacyOverlay).Left-field.Left-13)>1 || PrivacyPasswordLabel.FontWeight!=FontWeights.SemiBold)
                    throw new InvalidOperationException("P275: password mask or label does not use the v3 spacing and weight.");
                var glyph=(ContentPresenter)eye.Template.FindName("EyeGlyph",eye);
                var surface=(Border)eye.Template.FindName("EyeSurface",eye);
                string suffix=$"{theme}-dpi{requestedDpi ?? (int)VisualTreeHelper.GetDpi(this).PixelsPerInchY}";
                bool savedPointer=GetCursorPos(out var cursor);
                Activate();
                await Layout();
                try
                {
                    if(savedPointer)
                    {
                        var outside=PrivacyCard.PointToScreen(new Point(5,5));
                        SetCursorPos((int)outside.X,(int)outside.Y);
                        await Task.Delay(45);
                    }
                    if(Math.Abs(glyph.Opacity-.4)>.01 || surface.Background is not SolidColorBrush {Color.A:0})
                        throw new InvalidOperationException("The idle eye does not use a transparent surface and 40% opacity.");
                    await capture("login-v3-"+suffix);
                    if(savedPointer&&IsActive)
                    {
                        var point=eye.PointToScreen(new Point(eye.ActualWidth/2,eye.ActualHeight/2));
                        SetCursorPos((int)point.X,(int)point.Y);
                        await Task.Delay(60);
                        await Layout();
                        if(eye.IsMouseOver)
                        {
                            if(glyph.Opacity!=1||surface.Background is not SolidColorBrush {Color.A:0})
                                throw new InvalidOperationException("Hovered eye changed its background or did not reach full opacity.");
                            await capture("login-v3-eye-hover-"+suffix);
                        }
                    }
                    eye.Focus();
                    await Layout();
                    if(eye.IsKeyboardFocused&&(glyph.Opacity!=1||surface.Background is not SolidColorBrush {Color.A:0}))
                        throw new InvalidOperationException("Focused eye opacity or background did not match the hover treatment.");
                    await capture("login-v3-eye-focused-"+suffix);
                }
                finally{if(savedPointer)SetCursorPos(cursor.X,cursor.Y);}

                var gearPeer=new ButtonAutomationPeer(LoginSettingsButton);
                var invoke=(IInvokeProvider?)gearPeer.GetPattern(PatternInterface.Invoke)
                    ??throw new InvalidOperationException("The locked Settings gear does not expose Invoke.");
                invoke.Invoke();
                await Layout();
                if(FocusManager.GetFocusedElement(PrivacyOverlay) is not Button back || AutomationProperties.GetName(back)!="Back to unlock")
                    throw new InvalidOperationException("Opening Settings did not move focus to Back to unlock.");
                void Escape(UIElement source)=>source.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(this)!,0,Key.Escape)
                    {RoutedEvent=Keyboard.PreviewKeyDownEvent});
                var escapeTarget=Keyboard.FocusedElement as UIElement ?? back;
                Escape(escapeTarget);
                await Layout();
                if(LoginSettingsHost.IsVisible||!PrivacyCard.IsVisible)
                    throw new InvalidOperationException("First Escape did not return from Settings.");
                Click(LoginSettingsButton);
                await Layout();
                var root=(FrameworkElement)LoginSettingsHost.Content;
                if(!LoginSettingsHost.IsVisible || PrivacyCard.IsVisible || Window.GetWindow(root)!=this ||
                    !AppContent.Visibility.Equals(Visibility.Hidden) || password.Password.Length!=0)
                    throw new InvalidOperationException("Settings did not replace the Unlock card in the same window and clear its password.");
                Button Find(string name)=>Descendants(root).OfType<Button>().Single(b=>AutomationProperties.GetName(b)==name && b.IsVisible);
                TextBlock FindText(string name)=>Descendants(root).OfType<TextBlock>().Single(t=>t.Text==name && t.IsVisible);
                var settings=FindText("Settings");
                var profile=FindText("Current profile");
                if(Math.Abs(Bounds(Find("Back to unlock"),PrivacyOverlay).Top-16)>1 ||
                    Math.Abs(Bounds(settings,PrivacyOverlay).Top-16)>8 ||
                    !FindText("SFTP").IsVisible || !profile.IsVisible ||
                    Descendants(root).OfType<Button>().Any(b=>b.IsVisible&&AutomationProperties.GetName(b) is "Save changes" or "Cancel") ||
                    Descendants(root).OfType<TextBox>().Any())
                    throw new InvalidOperationException("Locked Settings did not match the v3 summary.");
                AssertPrivate(root);
                await capture("login-v3-settings-"+suffix);
                Click(Find("Change connection…"));
                await Layout();
                var inputs=Descendants(root).OfType<TextBox>().ToArray();
                string[] fields=["Host","Port","User","Folder"];
                if(!inputs.Select(AutomationProperties.GetName).SequenceEqual(fields) ||
                    inputs.Any(input=>input.Text.Length!=0) ||
                    inputs.Select(input=>Bounds(input,root).Y).Distinct().Count()!=1)
                    throw new InvalidOperationException("New connection fields must be blank in one row and cannot save unverified values.");
                foreach(string example in new[]{"sftp.example.com","22","username","/profile/name"})
                    _=FindText(example);
                AssertPrivate(root);
                await capture("login-v3-connection-"+suffix);
                inputs[0].Text="new-fixture.example.test";
                var other=Descendants(root).OfType<RadioButton>().Single(button=>AutomationProperties.GetName(button)==(useDark?"Light":"Dark"));
                other.IsChecked=true;
                await Layout();
                if(FluentTheme.Dark==useDark||File.ReadAllText(LoginThemePath)!=(useDark?"light":"dark"))
                    throw new InvalidOperationException("The selected theme was not applied and saved immediately.");
                File.Delete(LoginThemePath);
                inputs[0].Focus();
                Escape(inputs[0]);
                await Layout();
                if(LoginSettingsHost.IsVisible||!PrivacyCard.IsVisible)
                    throw new InvalidOperationException("Settings did not return to Unlock.");
                Click(LoginSettingsButton);
                await Layout();
                root=(FrameworkElement)LoginSettingsHost.Content;
                Click(Find("Change connection…"));
                await Layout();
                if(Descendants(root).OfType<TextBox>().Any(input=>input.Text.Length>0))
                    throw new InvalidOperationException("A previous connection draft reappeared.");
                Click(Find("Back to unlock"));
                core.RemoteRequired=false;
                pendingLoginTheme=theme;
                ShowLocalUnlock();
                await Layout();
                if(PrivacyProfileName.Text!="Local" || !LoginSettingsButton.IsVisible)
                    throw new InvalidOperationException("Local login did not use the short storage label.");
                await capture("login-v3-local-"+suffix);
                core.RemoteRequired=true;
            }
        }
        finally
        {
            File.Delete(legacyDisplay);
            ExitLoginSettings();
            core.RemoteRequired=remote;
            pendingLoginTheme=previousTheme;
            FluentTheme.SetMode(this,originalMode,false);
            FluentTheme.Apply(this,dark,false);
            TextScale.Apply(this,scale);
            ShowSftpUnlock();
        }
    }

    private async Task CheckSecurityLayout(Func<string,Task> capture)
    {
        bool usb=FluentTheme.UseUsbFiles;double width=Width,height=Height,factor=TextScale.Factor;
        System.Windows.Rect Bounds(FrameworkElement e,FrameworkElement parent)=>e.TransformToAncestor(parent).TransformBounds(new Rect(e.RenderSize));
        void RowButtons(FrameworkElement host,int expected)
        {
            UpdateLayout();var row=Descendants(host).OfType<WrapPanel>().Single(p=>p.Tag as string=="natural_action_row");var buttons=row.Children.OfType<Button>().ToArray();
            if(buttons.Length!=expected)throw new InvalidOperationException("Wrong number of actions in a shared button row.");
            double top=Bounds(buttons[0],row).Top;
            foreach(var button in buttons){var rect=Bounds(button,row);if(button.HorizontalAlignment!=HorizontalAlignment.Left||Math.Abs(rect.Top-top)>1||rect.Right>row.ActualWidth+1)throw new InvalidOperationException("Actions are stretched, wrapped or outside their shared row.");}
        }
        void SummaryAndHeader()
        {
            UpdateLayout();var summary=Descendants(ContentHost).OfType<ScrollViewer>().Single(s=>AutomationProperties.GetName(s)=="PC and Phone status");
            if(summary.ScrollableWidth>1 || summary.ScrollableHeight>1 && summary.VerticalScrollBarVisibility==ScrollBarVisibility.Disabled)throw new InvalidOperationException("PC/Phone summary has unreachable content.");
            if(Descendants(summary).OfType<TextBlock>().Any(t=>t.Text=="Your phone is paired."))throw new InvalidOperationException("Redundant phone pairing helper is still shown.");
            if (PageHeading.Children.OfType<FrameworkElement>().Any(e => AutomationProperties.GetName(e) == "Setup progress"))
                throw new InvalidOperationException("Security still shows the setup indicator.");
            var pc = (Grid)Descendants(summary).OfType<Border>().Single(b => AutomationProperties.GetName(b) == "PC summary").Child;
            var phone = (Grid)Descendants(summary).OfType<Border>().Single(b => AutomationProperties.GetName(b) == "Phone summary").Child;
            if (!pc.Children.OfType<Border>().Select(Grid.GetRow).SequenceEqual(new[] { 0, 1 }) ||
                !phone.Children.OfType<Border>().Select(Grid.GetRow).SequenceEqual(new[] { 0, 1 }))
                throw new InvalidOperationException("The Security row separators do not match the B3 groups.");
        }
        try {
            FluentTheme.SetFileTransport(true,false);
            foreach(double scale in new[]{1.0,1.5,2.25}) {
                TextScale.Apply(this,scale);Width=1120;Height=640;
                Navigate("phone");SummaryAndHeader();
                var dialog=EditApplicationLock();await Dispatcher.InvokeAsync(()=>UpdateLayout(),System.Windows.Threading.DispatcherPriority.ApplicationIdle);RowButtons(FormDialogHost,2);
                if(scale==1)await capture("ui-wpf-security-lock-row.png");
                closeFormDialog!.Invoke();await dialog;
                ShowSecurityWorkspace("pin");await Dispatcher.InvokeAsync(()=>UpdateLayout(),System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                if(PageHost.Content is not WizardFlowPage pinWizard || pinWizard.PhoneAction.Content is not Button pinAction || !pinAction.IsVisible || AutomationProperties.GetName(pinAction)!="Start")throw new InvalidOperationException("Missing USB PIN change Start button.");
                var pinBounds=Bounds(pinAction,PageHost);
                if(pinBounds.Left<-.5||pinBounds.Right>PageHost.ActualWidth+1)throw new InvalidOperationException("Authenticated PIN change action is stretched or clipped.");
                if(!Descendants(PageHost).OfType<TextBlock>().Any(t=>t.Text=="Verify the encrypted receipt"))throw new InvalidOperationException("PIN change does not explain authenticated completion.");
                if(!Descendants(PageHost).OfType<TextBlock>().Any(t=>t.Text=="Change phone PIN"))throw new InvalidOperationException("Phone PIN editor title was not updated.");
                if(scale==1)await capture("ui-wpf-security-pin-row.png");
                pinWizard.Back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Navigate("backups");await navigationTask;await Dispatcher.InvokeAsync(()=>UpdateLayout(),System.Windows.Threading.DispatcherPriority.ApplicationIdle);{
                    var actions=Descendants(ContentHost).OfType<WrapPanel>().Single(p=>p.Tag as string=="natural_action_row").Children.OfType<Button>().ToArray();
                    if(actions.Length!=4||actions.Any(b=>b.HorizontalAlignment!=HorizontalAlignment.Left||b.Content is not TextBlock label||label.TextWrapping!=TextWrapping.NoWrap))throw new InvalidOperationException("Backup actions must size to single-line labels.");
                }
                var body=(Panel)((ScrollViewer)ContentHost.Content).Content;
                if(body.Children.OfType<Border>().Count()!=1||Descendants(ContentHost).OfType<Button>().Any(b=>AutomationProperties.GetName(b)=="Show recovery phrase on phone")||PageHeading.Children.OfType<FrameworkElement>().Any(e=>AutomationProperties.GetName(e)=="Setup progress"))throw new InvalidOperationException("Backups retains duplicate information, phone action or security progress.");
                if(scale==1)await capture("ui-wpf-backups-single-information.png");
            }
        } finally {cancelInteraction?.Invoke();cancelInteraction=null;FluentTheme.SetFileTransport(usb,false);TextScale.Apply(this,factor);Width=width;Height=height;}
    }

}
