using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace WalletVault;

public partial class MainWindow
{
    private async Task CheckQaV71(Action<string> capture,Action<string,FrameworkElement> captureVisual,int requestedDpi,bool referenceSize=false)
    {
        var measurements=new List<object>();
        if(PriceQuotes.Money(500,"USD")!="$5.00"||PriceQuotes.Money(0,"USD")!="$0.00"||
            PriceQuotes.Money(500,"EUR")!="€5.00"||PriceQuotes.Money(500,"AED")!="AED 5.00"||
            PriceQuotes.Money(-5,"USD")!="−$0.05")
            throw new InvalidOperationException("v71 fiat formatting.");
        bool previousDark=FluentTheme.Dark;
        var previousProviders=providers;
        bool timerRunning=activityTimer.IsEnabled;
        activityTimer.Stop();
        var original=ContentHost.Content;
        double scale=VisualTreeHelper.GetDpi(Workspace).DpiScaleY;
        string config="";
        async Task Layout()=>await Dispatcher.InvokeAsync(UpdateLayout,System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        static Rect Bounds(FrameworkElement element,FrameworkElement root)=>
            element.TransformToAncestor(root).TransformBounds(new Rect(element.RenderSize));
        void Near(double actual,double expected,string check)
        {
            if(Math.Abs(actual-expected)*scale>1.01)
                throw new InvalidOperationException($"v71 {config}: {check}, rendered {actual:F2} DIP, expected {expected:F2}.");
        }
        void FitQaWindow(int width,int height)
        {
            var handle=new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if(!SizingWindowRect(handle,out var bounds)||
                !SetQaWindowBounds(handle,IntPtr.Zero,bounds.Left,bounds.Top,(int)Math.Round(width*scale),(int)Math.Ceiling(height*scale),0x0014))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }
        CoreClient.SmokeTestCore fixture=(_,_,_,_)=>Task.FromResult(new JsonObject());
        core.ExecuteForSmokeTest=fixture;
        try
        {
            foreach(bool dark in new[]{false,true})
            {
                FluentTheme.Apply(this,dark,false);
                config=$"{(dark?"dark":"light")}-dpi{requestedDpi}"+(referenceSize?"-reference":"");
                if(Math.Abs(scale-requestedDpi/96d)>.01)
                    throw new InvalidOperationException($"v71 viewport DPI mismatch: {scale*96:F0}, requested {requestedDpi}.");
                FitQaWindow(referenceSize?1200:960,referenceSize?960:610);
                await Layout();

                var click=new Point(FooterArea.ActualWidth-42,FooterArea.ActualHeight/2);
                OpenStatusVisibilityMenu(statusButtons["auto-lock"],false,click);
                await Layout();
                if(statusVisibilityMenu is not {} statusMenu||!statusMenu.IsOpen)
                    throw new InvalidOperationException("v71 status context menu did not open.");
                try
                {
                    statusMenu.UpdateLayout();
                    var menuTop=statusMenu.PointToScreen(new Point());
                    var menuBottom=statusMenu.PointToScreen(new Point(statusMenu.ActualWidth,statusMenu.ActualHeight));
                    var footer=FooterArea.PointToScreen(new Point());
                    var workArea=WindowWorkArea();
                    double gap=(footer.Y-menuBottom.Y)/scale;
                    double expectedBottom=Math.Min(footer.Y/scale,workArea.Bottom)-4;
                    if(Math.Abs(menuBottom.Y/scale-expectedBottom)>4)
                        throw new InvalidOperationException($"v71 {config}: menu bottom at {menuBottom.Y/scale:F2} DIP, expected {expectedBottom:F2}.");
                    double hit=FooterArea.PointToScreen(click).X;
                    double right=workArea.Right*scale;
                    double onScreen=Math.Min(hit,right);
                    if(menuBottom.X<onScreen-6*scale||menuTop.X>onScreen+6*scale)
                        throw new InvalidOperationException($"v71 {config}: status menu [{menuTop.X:F1},{menuBottom.X:F1}] is displaced from click {hit:F1}, screen edge {right:F1}.");

                    measurements.Add(new {config,name="Status menu",footerGap=gap,maxHeight=statusMenu.MaxHeight});
                    captureVisual("v71-status-menu-"+config,statusMenu);
                }
                finally{statusMenu.IsOpen=false;}

                if(!referenceSize)
                {
                    Navigate("phone");await navigationTask;ShowSecurityWorkspace("password");await Layout();
                    var change=ContentHost.Content as WizardFlowPage;
                    if(change==null||change.Title.Text!="Change PC password"||!change.Back.IsVisible)
                        throw new InvalidOperationException("v71 Change PC password header.");
                    capture("v71-change-password-"+config);
                    Navigate("phone");await navigationTask;

                    foreach(var option in new[]{"pin","phrase","replace"})
                    {
                        Navigate("phone");await navigationTask;ShowSecurityWorkspace(option);await Layout();
                        if(ContentHost.Content is not WizardFlowPage session||!session.WizardHeader.Session.IsVisible||
                            !session.PhoneCard.IsVisible||!session.DeviceSlot.Children.OfType<Control>().Any(c=>c.IsVisible))
                            throw new InvalidOperationException("v71 shared phone session missing for "+option);
                        capture("v71-session-"+option+"-"+config);
                    }
                    Navigate("wallets");await navigationTask;
                    var batch=new VerifyBatchAuthorization(15);
                    PageHeading.Visibility=Visibility.Collapsed;
                    ContentHost.Content=batch;await Layout();
                    if(!batch.WizardHeader.Session.IsVisible||!batch.PhoneCard.IsVisible)
                        throw new InvalidOperationException("v71 Verify all shared phone session.");
                    capture("v71-session-batch-"+config);
                    Navigate("wallets");await navigationTask;
                    var priorStandard=standardProtection;
                    try
                    {
                        standardProtection=true;
                        core.ExecuteForSmokeTest=(request,_,_,_)=>request.GetValueOrDefault("action")?.ToString()=="verify_batch"
                            ?Task.FromResult(new JsonObject{["verified"]=new JsonArray(records.Keys.Select(id=>(JsonNode?)JsonValue.Create(id)).ToArray()),["total"]=records.Count})
                            :fixture(request,null,null,CancellationToken.None);
                        int count=records.Count;
                        var verify=VerifyAllRecords();
                        await Layout();
                        if(!ErrorOverlay.IsVisible||ErrorPromptTitle.Text!="Addresses verified"||
                            ErrorPromptMessage.Text!=$"{count} of {count} addresses verified.")
                            throw new InvalidOperationException("v71 verification completion text.");
                        capture("v71-verified-"+config);
                        ErrorPromptOk.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        await verify;
                    }
                    finally{standardProtection=priorStandard;core.ExecuteForSmokeTest=fixture;}
                }

                if(!referenceSize)
                {
                    int oldPeriod=ProviderSettingsStore.AutoCheckMinutes;
                    var oldDraft=providers;
                    byte[]? providerBytes=File.Exists(providerFile)?File.ReadAllBytes(providerFile):null;
                    var gate=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    providerSaveDelayForSmokeTest=()=>gate.Task;
                    try
                    {
                        Navigate("providers");await navigationTask;await Layout();
                        var period=Descendants(ContentHost).OfType<ComboBox>().Single(c=>c.SelectedValue is int);
                        var providerSave=Descendants(ContentHost).OfType<Button>().Single(b=>Equals(b.Content,"Save"));
                        int next=oldPeriod==30?20:30;
                        period.SelectedValue=next;
                        if(!providerSave.IsEnabled)throw new InvalidOperationException("v71 changed provider period cannot be saved.");
                        providerSave.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await Layout();
                        if(!providerSavePending||providerSave.IsEnabled||!Equals(providerSave.Content,"Saving…")||!period.IsEnabled)
                            throw new InvalidOperationException("v71 provider save did not preserve an interactive form.");
                        capture("v71-networks-saving-"+config);
                        Navigate("wallets");Navigate("providers");await navigationTask;await Layout();
                        period=Descendants(ContentHost).OfType<ComboBox>().Single(c=>c.SelectedValue is int);
                        if(!Equals(period.SelectedValue,next))throw new InvalidOperationException("v71 reopening providers returned the old period.");
                        providerSave=Descendants(ContentHost).OfType<Button>().Single(b=>Equals(b.Content,"Saving…"));
                        gate.TrySetResult();
                        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(5));
                        while(providerSavePending||!Equals(providerSave.Content,"Saved"))await Task.Delay(20,timeout.Token);
                        await Layout();
                        if(providerSave.IsEnabled)throw new InvalidOperationException("v71 Saved is enabled with no edits.");
                        capture("v71-networks-saved-"+config);
                    }
                    finally
                    {
                        gate.TrySetResult();
                        providerSaveDelayForSmokeTest=null;
                        providers=oldDraft;
                        ProviderSettingsStore.AutoCheckMinutes=oldPeriod;
                        if(providerBytes==null)File.Delete(providerFile);
                        else File.WriteAllBytes(providerFile,providerBytes);
                    }
                }

                Navigate("fiat");await navigationTask;await Layout();
                Near(Bounds(BackButton,AppContent).Top,0,"Settings back top");
                var choice=Descendants(ContentHost).OfType<ComboBox>().Single();
                var save=Descendants(ContentHost).OfType<Button>().Single(b=>Equals(b.Content,"Save display currency"));
                if(save.IsEnabled)throw new InvalidOperationException("v71 unchanged display currency allows Save.");
                string before=FluentTheme.FiatCurrency;
                choice.SelectedValue=before=="EUR"?"USD":"EUR";
                if(!save.IsEnabled)throw new InvalidOperationException("v71 changed display currency cannot be saved.");
                save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await Layout();
                if(save.IsEnabled||!Equals(save.Content,"Saved"))throw new InvalidOperationException("v71 display currency confirmation.");
                capture("v71-fiat-saved-"+config);
                if(requestedDpi==96&&!referenceSize)
                {
                    await Task.Delay(TimeSpan.FromSeconds(3.1));await Layout();
                    if(save.IsEnabled||!Equals(save.Content,"Save display currency"))
                        throw new InvalidOperationException("v71 display currency is editable without changes after Saved.");
                    capture("v71-fiat-unchanged-"+config);
                }
                FluentTheme.SetFiatCurrency(before,false);

                Navigate("phone");await navigationTask;await Layout();
                var storage=ShowProfileStorageDialog(new SftpConnectionSettings{Host="sftp.example.test",Directory="/profile/qa"});
                await Layout();
                capture("v71-profile-storage-"+config);
                var storageCard=(Border)FormDialogHost.Content;
                try
                {
                    if(System.Windows.Input.Keyboard.FocusedElement is not ToggleButton {IsChecked:true})
                        throw new InvalidOperationException("v71 storage focus is not on the selected option.");
                    var shell=(Grid)storageCard.Child;
                    var root=(StackPanel)shell.Children[0];
                    var header=(FrameworkElement)root.Children[0];
                    var subtitle=(FrameworkElement)root.Children[1];
                    var form=(VerticalBlockPanel)((StackPanel)((ScrollViewer)shell.Children[1]).Content).Children[0];
                    var visible=form.Children.OfType<FrameworkElement>().Where(x=>x.IsVisible).Append((FrameworkElement)shell.Children[2]).ToArray();
                    var steps=new[]{subtitle,visible[0],visible[1],visible[2],visible[3]};
                    var gaps=steps.Zip(steps.Skip(1),(upper,lower)=>Bounds(lower,storageCard).Top-Bounds(upper,storageCard).Bottom).ToArray();
                    Near(Bounds(subtitle,storageCard).Top-Bounds(header,storageCard).Bottom,2,"Storage title gap");
                    foreach(double gap in gaps)Near(gap,VerticalBlockPanel.Gap,"Storage vertical gap");
                    var buttons=Descendants(visible[3]).OfType<Button>().Where(b=>b.IsVisible).ToArray();
                    if(buttons.Length!=1||buttons[0].Content as string!="Close")
                        throw new InvalidOperationException("v71 storage footer must show Close.");
                    measurements.Add(new {config,name="Profile storage",titleGap=Bounds(subtitle,storageCard).Top-Bounds(header,storageCard).Bottom,gaps});
                }
                finally
                {
                    var dismiss=Descendants(storageCard).OfType<Button>()
                        .Single(b=>Equals(b.ToolTip,"Close"));
                    var tooltip=new ToolTip{Content="Close",PlacementTarget=dismiss};
                    dismiss.ToolTip=tooltip;
                    tooltip.IsOpen=true;
                    dismiss.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    bool dismissed=!tooltip.IsOpen;
                    closeFormDialog?.Invoke();
                    await storage;
                    if(!dismissed)throw new InvalidOperationException("v71 storage tooltip remained open after clicking.");
                }

                bool donorChecked=false;
                Exception? donorError=null;
                var donate=CreateDonationDialog();
                donate.Loaded+=async(_,_) =>
                {
                    try
                    {
                        await Layout();
                        captureVisual("v71-donate-"+config,donate);
                        donorChecked=true;
                    }
                    catch(Exception failure){donorError=failure;}
                    finally{closeFormDialog?.Invoke();}
                };
                await ShowDonation(donate);
                if(donorError!=null)throw donorError;
                if(!donorChecked)throw new InvalidOperationException("v71 Donate was not rendered.");

                bool wasRemote=core.RemoteRequired;
                try
                {
                    core.RemoteRequired=false;sftpLocked=true;
                    ShowLocalUnlock();await Layout();
                    var password=Descendants(PrivacyContent).OfType<PasswordBox>().Single();
                    var unlock=Descendants(PrivacyContent).OfType<Button>().Single(b=>AutomationProperties.GetName(b)=="Unlock");
                    try
                    {
                        core.ExecuteForSmokeTest=(request,_,_,_)=>request.GetValueOrDefault("action")?.ToString()=="storage_password_check"
                            ?Task.FromException<JsonObject>(new CoreOperationException("PASSWORD_NOT_ACCEPTED","Synthetic rejection"))
                            :Task.FromResult(new JsonObject());
                        unlockRetryDelay.Succeeded();
                        password.Password="Synthetic invalid input";
                        unlock.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        await Layout();
                        if(password.Tag is not TextBlock {IsVisible:true,Text:"Incorrect password. Try again."} error||
                            AutomationProperties.GetLiveSetting(error)!=AutomationLiveSetting.Polite||!password.IsKeyboardFocused||
                            !Equals(password.BorderBrush,FindResource("ErrorBrush")))
                            throw new InvalidOperationException("v71 wrong-password feedback.");
                        capture("v71-unlock-error-"+config);
                        password.Password="Another synthetic input";
                        if(error.IsVisible)throw new InvalidOperationException("v71 incorrect-password feedback did not clear on edit.");
                        OpenLoginSettings();await Layout();
                        capture("v71-locked-settings-"+config);
                    }
                    finally{core.ExecuteForSmokeTest=fixture;}
                }
                finally{core.RemoteRequired=wasRemote;sftpLocked=false;DisplayUnlockedStorage();Navigate("wallets");await navigationTask;}
            }
            if(requestedDpi==96&&!referenceSize)
            {
                foreach(string key in new[]{"create","import"})
                {
                    Navigate(key);await navigationTask;await Layout();
                    if(!Descendants(ContentHost).OfType<PasswordBox>().Any(box=>AutomationProperties.GetName(box)=="PC password"))
                        throw new InvalidOperationException("v71 password label is missing from "+key);
                }
                if(AutomationProperties.GetName(new VerifyBatchAuthorization(1).Password)!="PC password")
                    throw new InvalidOperationException("v71 Verify all PC password label.");
            }
        }
        finally
        {
            core.ExecuteForSmokeTest=null;
            providers=previousProviders;
            addressBookView=null;
            ResetHistory();
            ContentHost.Content=original;
            FluentTheme.Apply(this,previousDark,false);
            if(timerRunning)activityTimer.Start();
        }
        File.WriteAllText(Path.Combine(AppContext.BaseDirectory,$"disclosure-v71-measurements-{requestedDpi}"+(referenceSize?"-reference":"")+".json"),
            JsonSerializer.Serialize(measurements));
    }
}
