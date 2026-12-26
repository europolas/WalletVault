using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace WalletVault;

public partial class MainWindow
{
    private ActivityHub? activityHub;
    private ActivityPanel? activityPanel;
    private readonly Grid activityDrawer=new();
    private Window? activityPopout;
    private readonly PriorityStripPanel priorityStrip=new();
    private readonly Dictionary<string,AdaptiveStatusButton> statusButtons=[];
    private readonly StatusOverflowButton statusOverflow=new();
    private readonly AdaptiveStatusButton activityChip=new("chip","\uE9D9"),activityToggle=new("activity","\uE9D9");
    private readonly DispatcherTimer activityTimer=new(){Interval=TimeSpan.FromSeconds(1)};
    private bool activityRefreshQueued,activityPanelOpen;
    private Guid? focusedActivity;
    private string? activityStatusOpener;
    private string rpcStatusKey="sol-rpc";
    private readonly List<ActivityError> deferredActivityErrors=[];
    private void InitializeActivityStatus()
    {
        if(activityHub!=null)return;
        string folder=testing?Path.Combine(CoreClient.DataRoot,"qa-activity"):Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"WalletVault","activity");
        if(testing)ActivityPanelPreferences.PathOverride=Path.Combine(folder,"panel-settings.json");
        activityHub=new ActivityHub(folder);InitializeStatusSnapshots();
        var storageLog=activityHub;
        ProfileSaveAudit.Saved+=storageLog.RecordProfileSave;
        Closed+=(_,_)=>ProfileSaveAudit.Saved-=storageLog.RecordProfileSave;
        foreach(var failure in deferredActivityErrors){var id=activityHub.Start("operation");activityHub.Finish(id,ActivityOutcome.Failed,failure);}deferredActivityErrors.Clear();
        AttachActivityReferences();
        _=Task.Run(NativeTpmSnapshot.Read).ContinueWith(task=>Dispatcher.InvokeAsync(()=>{if(task.Status==TaskStatus.RanToCompletion){nativeTpm=task.Result;QueueActivityRefresh();}}));
        activityPanel=new ActivityPanel(activityHub,statusSegments,OpenActivityDestination,ConfirmClearActivity);
        activityPanel.CloseRequested+=CloseActivityPanel;
        activityPanel.PinRequested+=(_,_)=>{activityPanel.Preferences.Mode=activityPanel.Preferences.Mode=="pinned"?"floating":"pinned";activityPanel.Preferences.Save();LayoutActivityPanel();};
        activityPanel.PopOutRequested+=(_,_)=>Dispatcher.InvokeAsync(()=>
        {
            if(activityPanelOpen)PopOutActivityPanel(toggle:true);
        });
        activityPanel.ContextActionRequested+=(id,action)=>OpenActivityContext(id,action);
        var resize=new Thumb{Width=6,HorizontalAlignment=HorizontalAlignment.Left,Cursor=Cursors.SizeWE,Background=Brushes.Transparent};
        activityDrawer.Children.Add(activityPanel);activityDrawer.Children.Add(resize);
        resize.DragDelta+=(_,e)=>{if(activityPanel==null)return;activityPanel.Preferences.Width=Math.Clamp(activityPanel.ActualWidth-e.HorizontalChange,420,1000);LayoutActivityPanel();};
        resize.DragCompleted+=(_,_)=>activityPanel.Preferences.Save();ActivityPaneHost.Content=activityDrawer;
        foreach(string key in new[]{"protection","profile","phone","tpm","monero-node","sol-rpc","backups","verified","auto-lock"})
        {
            var model=Segment(key);var button=new AdaptiveStatusButton(key,model.IconGlyph);statusButtons.Add(key,button);
            button.Click+=async(_,_)=>
            {
                if(key=="auto-lock")await LockSftp();
                else OpenStatusSegment(key);
            };
            button.KeyDown+=StatusArrowKey;
            priorityStrip.Children.Add(button);
        }
        priorityStrip.Children.Add(statusOverflow);priorityStrip.Children.Add(activityChip);priorityStrip.Children.Add(activityToggle);
        statusOverflow.Click+=(_,_)=>statusOverflow.Open();statusOverflow.KeyDown+=StatusArrowKey;
        statusOverflow.BeforeOpen=RebuildStatusOverflow;
        priorityStrip.OverflowChanged+=RebuildStatusOverflow;
        activityChip.Click+=(_,_)=>{ShowActivityPanel("Activity");if(focusedActivity is {} id){activityHub.MarkSeen(id);activityPanel.FocusOperation(id);}};
        activityToggle.Click+=(_,_)=>{
            ToggleActivityPanel("Activity",returnKeyboardFocus:!activityToggle.PointerFocus&&activityToggle.IsKeyboardFocusWithin);
        };activityChip.KeyDown+=StatusArrowKey;activityToggle.KeyDown+=StatusArrowKey;
        ActivityFooterHost.Content=priorityStrip;
        InitializeStatusStripMenu();
        activityHub.Changed+=(_,_)=>QueueActivityRefresh();

        SizeChanged+=(_,_)=>{QueueActivityRefresh();LayoutActivityPanel();};
        activityTimer.Tick+=(_,_)=>{UpdateStatusSnapshots();RefreshActivityStrip();SyncActivityPopoutResources();if(++activityStatusTicks%5==0)_=PollOwnedMoneroStatus();};activityTimer.Start();
        Closed+=(_,_)=>{activityClosed=true;activityStatusLifetime.Cancel();activityStatusLifetime.Dispose();};
        Closed+=(_,_)=>{activityTimer.Stop();if(activityPanel!=null)activityPanel.Preferences.Save();if(activityHub!=null){var id=activityHub.Start("app_exit");activityHub.Finish(id,ActivityOutcome.Info);activityHub.Dispose();}};
        var started=activityHub.Start("app_start");activityHub.Finish(started,ActivityOutcome.Info);
        RefreshActivityStrip();
    }
    private async Task ConfirmClearActivity()
    {
        if (ActivityLocked || activityHub is not { } hub) return;
        var epoch = storageEpoch;
        if (await ShowConfirmationPrompt("Clear Activity?",
                "Clear finished entries from Activity? Running operations and the diagnostic log will be kept.", "Clear")
            && !ActivityLocked && storageEpoch == epoch)
            hub.ClearNonRunning();
    }

    private void QueueActivityRefresh()
    {
        if(activityRefreshQueued)return;activityRefreshQueued=true;
        Dispatcher.InvokeAsync(()=>{activityRefreshQueued=false;UpdateStatusSnapshots();RefreshActivityStrip();SyncActivityPopoutResources();},DispatcherPriority.Render);
    }
    private bool includeFreshProfileStripForUiCheck;
    private readonly AdaptiveStatusButton setupNeeded=new("setup","");
    private bool FreshProfile=>!masterPasswordConfigured&&!paired&&!standardProtection&&records.Count==0;

    private void RefreshActivityStrip()
    {
        if(activityHub==null)return;
        UpdateActivityPrivacy();
        if((FreshProfile&&(!testing||includeFreshProfileStripForUiCheck)) || PageTitle.Text=="Choose protection mode")
        {
            setupNeeded.Update("Setup needed","Setup needed","Setup needed","Set up or reconnect a WalletVault profile.",StatusSeverity.Warning);
            setupNeeded.BorderThickness=new(0);setupNeeded.IsHitTestVisible=false;setupNeeded.Focusable=false;
            SetStatusStripItems(setup:true,showOperation:false);
            UpdateActivityToggle("Activity & Status. Ctrl+L.",0);
            focusedActivity=null;
            priorityStrip.InvalidateMeasure();
            return;
        }
        rpcStatusKey=Segment("other-rpc").Severity>Segment("sol-rpc").Severity?"other-rpc":"sol-rpc";
        foreach(var pair in statusButtons)
        {
            var model=Segment(pair.Key=="sol-rpc"?rpcStatusKey:pair.Key);
            string caption=pair.Key switch
            {
                "profile"=>core.RemoteRequired?"SFTP":"Local",
                "phone"=>phoneSetupMissing&&paired?"Re-pair needed":paired?"Paired":"Not paired",
                "tpm"=>"TPM",
                "monero-node"=>"XMR",
                "sol-rpc"=>"RPC",
                "backups"=>model.ShortText,
                _=>model.ShortText
            };
            pair.Value.Update(model.FullText,caption,caption,model.AccessibleText+". "+model.Detail,model.Severity);
        }
        var live=activityHub.Items.FirstOrDefault(item=>item.State==ActivityOutcome.Running &&
            item.Action is not ("monero_node_sync" or "verify_batch" or "address_history"));
        focusedActivity=live?.Id;
        if(live is {} running)
        {
            string name=running.Name;
            string detail=running.ProgressText;
            string compact=running.Progress is {} progress?$"{progress:0}%":name;
            activityChip.Update(detail.Length==0?name:name+" · "+detail,name,compact,
                detail.Length==0?name:name+". "+detail,StatusSeverity.Running,running.Progress,"View");
        }
        SetStatusStripItems(setup:false,showOperation:live!=null);
        int unseen=activityHub.UnseenFailureCount;
        string activityDescription=$"Activity & Status, {unseen} new failures this session. {activityHub.FailureCount} unresolved in history. Ctrl+L.";
        UpdateActivityToggle(activityDescription,unseen);
        priorityStrip.InvalidateMeasure();
    }

    private void UpdateActivityToggle(string description,int unseen)
    {
        string label=Ui.Get("StatusBar_Activity_Short");
        activityToggle.Update(label,label,"",description,StatusSeverity.Info);
        activityToggle.SetBadge(unseen);
        activityToggle.SetResourceReference(Control.BackgroundProperty,activityPanelOpen?"SelectedBrush":"CanvasBrush");
        AutomationProperties.SetItemStatus(activityToggle,activityPanelOpen?"Open":"Closed");
    }

    private void RebuildStatusOverflow()
    {
        // A queued width change must not replace the menu while keyboard users
        // are inside it. Existing rows already bind to the live status models.
        if(statusOverflow.ContextMenu?.IsOpen==true)return;
        var menu=new ContextMenu { MinWidth=218 };
        menu.Items.Add(new MenuItem{Header=new TextBlock{Text="MORE STATUS",FontWeight=FontWeights.SemiBold},Focusable=false,IsHitTestVisible=false,IsTabStop=false});
        menu.Items.Add(new Separator());
        foreach(var button in priorityStrip.Hidden)
        {
            string modelKey=button.Key=="sol-rpc"?rpcStatusKey:button.Key;
            var model=Segment(modelKey);
            var row=new DockPanel{MinWidth=173,Margin=new(0,2,0,2)};
            var value=new TextBlock{HorizontalAlignment=HorizontalAlignment.Right,TextTrimming=TextTrimming.CharacterEllipsis,MaxWidth=132,Margin=new(10,0,0,0)};
            value.SetResourceReference(TextBlock.ForegroundProperty,"SecondaryTextBrush");
            value.SetBinding(TextBlock.TextProperty,new System.Windows.Data.Binding(nameof(StatusSegment.OverflowValue)){Source=model});
            DockPanel.SetDock(value,Dock.Right);row.Children.Add(value);
            row.Children.Add(new TextBlock{Text=button.Key switch{"monero-node"=>"XMR","sol-rpc"=>"RPC","verified"=>"Verified","backups"=>"Backup",_=>model.Name}});
            var item=new MenuItem{Header=row};
            item.SetBinding(AutomationProperties.NameProperty,new System.Windows.Data.Binding(nameof(StatusSegment.AccessibleText)){Source=model});
            item.SetBinding(ToolTipProperty,new System.Windows.Data.Binding(nameof(StatusSegment.Detail)){Source=model});
            var dot=new Border {Width=6,Height=6,CornerRadius=new(3),VerticalAlignment=VerticalAlignment.Center};
            void SetDot()=>dot.SetResourceReference(Border.BackgroundProperty,AdaptiveStatusButton.DotBrush(model.Severity));
            SetDot();
            var observer=new System.ComponentModel.PropertyChangedEventHandler((_,_)=>SetDot());
            menu.Opened+=(_,_)=>model.PropertyChanged+=observer;
            menu.Closed+=(_,_)=>model.PropertyChanged-=observer;
            item.Icon=dot;
            item.Click+=(_,_)=>OpenStatusSegment(button.Key);
            menu.Items.Add(item);
        }
        menu.PreviewKeyDown+=(_,e)=>
        {
            if(!double.IsPositiveInfinity(priorityStrip.MaxWidth) && IsStatusPreviewShortcut(e))
            {
                e.Handled=true;
                ToggleStatusOverflowPreview();
                activityToggle.Focus();
            }
        };
        menu.Closed+=(_,_)=>{if(statusOverflow.IsVisible)statusOverflow.Focus();};
        statusOverflow.ContextMenu=menu;
    }
    private void OpenStatusSegment(string key)
    {
        if(ActivityLocked||activityPanel==null)return;
        if(activityPanelOpen&&activityStatusOpener==key){CloseActivityPanel();return;}
        string segment=key=="sol-rpc"?rpcStatusKey:key;
        ShowActivityPanel(key=="monero-node"&&managedMoneroFailure==null?"Activity":"Status");
        activityStatusOpener=key;
        if(key=="monero-node"&&activityHub?.Items.FirstOrDefault(i=>i.Action=="monero_node_sync"&&i.State==ActivityOutcome.Running) is {} item)activityPanel?.FocusOperation(item.Id);
        else activityPanel?.FocusStatus(segment);
    }
    private void OpenActivityDestination(string key)
    {
        if(ActivityLocked)return;
        switch(key)
        {
            case "address-protection":Navigate("phone");ShowAddressProtection();break;
            case "protection":Navigate("phone");break;
            case "storage":case "profile":Navigate("phone");ShowSecurityWorkspace("storage");break;
            case "phone":case "tpm":Navigate("phone");ShowSecurityWorkspace(standardProtection?"pc-factors":"pairing");break;
            case "lock":case "auto-lock":Navigate("phone");ShowSecurityWorkspace("lock");break;
            case "backups":Navigate("backups");break;
            case "verified":walletId="status:unverified";Navigate("wallets");break;
            case "retry-monero-node":_=RetryManagedMoneroNode();break;
            case "monero-node":case "monero-wallet":Navigate("wallets");break;
            case "sol-rpc":case "other-rpc":Navigate("providers");break;
            case "about":case "app":Navigate("about");break;
            default:Navigate("wallets");break;
        }
    }
    private void OpenActivityContext(Guid id,string action)
    {
        if(ActivityLocked)return;
        if(activityHub?.Items.FirstOrDefault(i=>i.Id==id) is not {} item)return;
        if(item.Action=="transaction_received"){_ = OpenIncomingPayment(item.Payment);return;}
        if(item.Action=="address_history")
        {
            if(action=="retry")
            {
                Navigate("history");
                transactionView?.Refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            else if(action=="settings")Navigate("providers");
            return;
        }
        if (item.Action.StartsWith("rpc_", StringComparison.Ordinal))
        {
            if (action == "retry") _ = RetryProvider(item);
            else if (action == "settings") Navigate("providers");
            return;
        }
        if(item.Action=="prepare_offline_monero_pc")
        {
            if(action=="retry"&&lastOfflinePreparation is {} retry&&retry.Activity==id&&retry.Epoch==storageEpoch&&records.ContainsKey(retry.RecordId)&&!busy)
            {
                var ui=new MoneroExchangeUi{Id=retry.RecordId,Role="offline"};
                Navigate("settings");ShowMoneroExchange(ui);
                _=RunMoneroExchange(ui,new(){["step"]="initialize_view"},offline:true);
            }
            else if(action=="retry")Notice("Select the matching Monero key in Monero offline exchange, then choose Prepare this PC again.");
            else if(action=="settings") {Navigate("settings");ShowMoneroExchange();}
            return;
        }
        if(action=="choose-file"&&item.Action=="check_backup"){_=CheckBackup();return;}
        if(action=="open-folder"&&item.Reference is {Kind:"file"} reference)
        {
            string? folder=Path.GetDirectoryName(reference.Value);
            if(folder!=null&&Directory.Exists(folder))System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),"explorer.exe")){UseShellExecute=true,ArgumentList={folder}});
            return;
        }
        if(item.Action.Contains("backup", StringComparison.Ordinal) || item.Action == "restore_full")Navigate("backups");
        else if(item.Action is "unlock" or "storage_password_check" or "phone_maintenance" or "check_pairing_type" or "change_vault_password")Navigate("phone");
        else Navigate("settings");
    }
    private void UpdateActivityPrivacy()
    {
        bool locked=ActivityLocked;
        var footerVisibility=locked?Visibility.Collapsed:Visibility.Visible;
        if(FooterArea.Visibility!=footerVisibility)
        {
            FooterArea.Visibility=footerVisibility;
            Workspace.InvalidateMeasure();
            if(locked)transactionToast?.Withdraw();
        }
        if(activityPanel==null)return;
        if(locked){ActivityFooterHost.Content=null;priorityStrip.MaxWidth=double.PositiveInfinity;}
        else if(ActivityFooterHost.Content==null)ActivityFooterHost.Content=priorityStrip;
        activityPanel.Locked=locked;
        if(!locked)return;
        if(statusOverflow.ContextMenu is {} overflow)overflow.IsOpen=false;
        if(statusVisibilityMenu is {} menu)menu.IsOpen=false;
        if(activityPanelOpen)CloseActivityPanel();
    }
    private void ShowActivityPanel(string? tab=null)
    {
        if(activityPanel==null||ActivityLocked)return;activityPanelOpen=true;QueueActivityRefresh();activityPanel.SelectTab((tab??activityPanel.Preferences.Tab).ToLowerInvariant());
        foreach (var selector in Descendants(PageHost).OfType<ComboBox>().Where(c => c.IsDropDownOpen))
            selector.IsDropDownOpen = false;
        activityStatusOpener=null;
        if(activityPanel.Preferences.Mode=="popout"){PopOutActivityPanel();return;}
        ActivityPaneHost.Visibility=Visibility.Visible;LayoutActivityPanel();
    }
    private void ToggleActivityPanel(string? tab=null,bool returnKeyboardFocus=false)
    {if(activityPanelOpen)CloseActivityPanel(returnKeyboardFocus);else ShowActivityPanel(tab);}
    private void CloseActivityPanel(bool returnKeyboardFocus=false)
    {
        activityPanel?.CloseOpenFilter();
        bool focusWasInActivity=activityToggle.IsKeyboardFocusWithin||activityPanel?.IsKeyboardFocusWithin==true;
        activityPanelOpen=false;
        activityStatusOpener=null;
        activityToggle.PointerFocus=!returnKeyboardFocus;
        activityToggle.SetResourceReference(Control.BackgroundProperty,"CanvasBrush");
        if(focusWasInActivity&&!returnKeyboardFocus)Keyboard.ClearFocus();
        if(activityPanel?.Preferences.Mode=="popout")DockActivityPanel();
        QueueActivityRefresh();ActivityPaneHost.Visibility=Visibility.Collapsed;AppContent.Margin=new Thickness(16);activityPanel?.Preferences.Save();
        if(returnKeyboardFocus&&activityToggle.IsVisible)activityToggle.Focus();
    }
    private void DockActivityPanel()
    {
        if(activityPanel==null)return;
        activityPopout?.Hide();
        if(activityPopout?.Content==activityPanel)activityPopout.Content=null;
        if(!activityDrawer.Children.Contains(activityPanel))activityDrawer.Children.Insert(0,activityPanel);
        activityPanel.SetPopoutMode(false);
        activityPanel.Preferences.Mode="floating";
        activityPanel.Preferences.Save();
        ActivityPaneHost.Visibility=activityPanelOpen&&!ActivityLocked?Visibility.Visible:Visibility.Collapsed;
        LayoutActivityPanel();
    }
    private void LayoutActivityPanel()
    {
        if(activityPanel==null||!activityPanelOpen||ActivityLocked||activityPopout?.IsVisible==true)
        {
            AppContent.Margin=new Thickness(16);
            return;
        }
        double clientWidth = Content is FrameworkElement shell && shell.ActualWidth > 0
            ? shell.ActualWidth : Math.Max(0, ActualWidth - WindowFrameWidth());
        double available = clientWidth - NavigationPane.ActualWidth - 32;
        bool canPin=ActualWidth>=1200&&available-560-12>=420;
        bool pinned=activityPanel.Preferences.Mode=="pinned"&&canPin;
        activityPanel.UpdatePin(canPin,pinned);
        double width=ActualWidth<1200?Math.Clamp(ActualWidth*.45,420,640):Math.Clamp(activityPanel.Preferences.Width,420,Math.Max(420,Math.Min(1000,ActualWidth*.6)));
        if(pinned)width=Math.Min(width,available-560-12);
        ActivityPaneHost.Width=width;activityPanel.Width=double.NaN;
        AppContent.Margin=pinned?new Thickness(16,16,width+28,16):new Thickness(16);
    }
    private void PopOutActivityPanel(bool toggle=false)
    {
        if(activityPanel==null||ActivityLocked)return;activityPanelOpen=true;
        if(activityPopout?.IsVisible==true&&!toggle){activityPopout.Activate();return;}
        if(activityPopout?.IsVisible==true)
        {
            DockActivityPanel();return;
        }
        try{ShowActivityPopout();}
        catch(InvalidOperationException){RecoverActivityPopout();}
        catch(System.ComponentModel.Win32Exception){RecoverActivityPopout();}
    }
    private void RecoverActivityPopout()
    {
        DockActivityPanel();
        if(activityPopout is {} failedWindow)
        {
            activityPopout=null;
            failedWindow.Close();
        }
        RecordActivity("activity_popout","ACTIVITY_POPOUT_UNAVAILABLE",ActivityOutcome.Failed);
    }
    private void ShowActivityPopout()
    {
        if(activityPanel==null)return;
        if(activityPopout==null)
        {
            var prefs=activityPanel.Preferences;
            double frame=WindowFrameWidth();
            var popout=new Window{Title="Activity & status",Owner=this,MinWidth=420+frame,MinHeight=360,
                ResizeMode=ResizeMode.CanResize,SizeToContent=SizeToContent.Manual,UseLayoutRounding=true,
                HorizontalContentAlignment=HorizontalAlignment.Stretch,VerticalContentAlignment=VerticalAlignment.Stretch};
            activityPopout=popout;
            TrackWindowScale(popout);
            double PopoutFrame()
            {
                var handle=new System.Windows.Interop.WindowInteropHelper(popout).Handle;
                return handle!=IntPtr.Zero&&SizingWindowRect(handle,out var outer)&&SizingClientRect(handle,out var client)
                    ?Math.Max(0,((outer.Right-outer.Left)-(client.Right-client.Left))/VisualTreeHelper.GetDpi(popout).DpiScaleX):frame;
            }
            // The 420-DIP minimum belongs to the panel client area. Native
            // borders are outside it; otherwise the rightmost controls clip.
            popout.SourceInitialized+=(_,_)=>popout.MinWidth=420+PopoutFrame();
            popout.DpiChanged+=(_,_)=>popout.MinWidth=420+PopoutFrame();
            popout.SetResourceReference(Window.BackgroundProperty,"CanvasBrush");popout.SetResourceReference(Window.ForegroundProperty,"TextBrush");
            popout.PreviewKeyDown+=ActivityShortcut;
            popout.Closing+=(sender,e)=>{
                if(e.Cancel||!ReferenceEquals(sender,activityPopout))return;
                e.Cancel=true;
                Dispatcher.InvokeAsync(()=>{if(!activityClosed&&ReferenceEquals(sender,activityPopout))CloseActivityPanel();});
            };
            popout.LocationChanged+=(_,_)=>{if(popout.IsVisible&&popout.WindowState==WindowState.Normal){prefs.Left=popout.Left;prefs.Top=popout.Top;}};
            popout.SizeChanged+=(_,_)=>{if(popout.IsVisible&&popout.WindowState==WindowState.Normal&&popout.ActualWidth>=popout.MinWidth&&popout.ActualHeight>=popout.MinHeight){prefs.Width=Math.Clamp(popout.ActualWidth-PopoutFrame(),420,1000);prefs.Height=popout.ActualHeight;}};
        }
        var window=activityPopout;
        var preferences=activityPanel.Preferences;
        var work = WindowWorkArea();
        if (work.IsEmpty || work.Width < window.MinWidth || work.Height < window.MinHeight)
        {
            // A disconnected desktop can report zero bounds until Show creates
            // its presentation source. Use the owner's location in that case.
            work = new Rect(double.IsFinite(Left) ? Left : 0, double.IsFinite(Top) ? Top : 0,
                Math.Max(window.MinWidth, ActualWidth), Math.Max(window.MinHeight, ActualHeight));
        }
        window.WindowStartupLocation=WindowStartupLocation.Manual;
        window.WindowState=WindowState.Normal;
        double desiredWidth=double.IsFinite(preferences.Width)?preferences.Width:640;
        double desiredHeight=double.IsFinite(preferences.Height)?preferences.Height:800;
        window.Width=Math.Clamp(Math.Clamp(desiredWidth,420,1000)+WindowFrameWidth(),window.MinWidth,work.Width);
        window.Height=Math.Clamp(desiredHeight,window.MinHeight,work.Height);
        double left=preferences.Left is {} x&&double.IsFinite(x)?x:work.Left+(work.Width-window.Width)/2;
        double top=preferences.Top is {} y&&double.IsFinite(y)?y:work.Top+(work.Height-window.Height)/2;
        window.Left=Math.Clamp(left,work.Left,work.Right-window.Width);
        window.Top=Math.Clamp(top,work.Top,work.Bottom-window.Height);
        ActivityPaneHost.Visibility=Visibility.Collapsed;AppContent.Margin=new Thickness(16);
        if(activityDrawer.Children.Contains(activityPanel))activityDrawer.Children.Remove(activityPanel);
        if(!ReferenceEquals(window.Content,activityPanel))window.Content=activityPanel;
        SyncActivityPopoutResources();
        preferences.Mode="popout";activityPanel.UpdatePin(false,false);
        activityPanel.SetPopoutMode(true);
        window.Show();
        window.UpdateLayout();
        window.Activate();
        preferences.Save();
    }

    private bool ActivityPopoutHasContent(Window window)
    {
        if(activityPanel==null||!window.IsVisible||!activityPanel.IsVisible||ActivityPaneHost.IsVisible
            ||!ReferenceEquals(window.Content,activityPanel)||activityPanel.RenderSize.Width<=0||activityPanel.RenderSize.Height<=0)
            return false;
        if(PresentationSource.FromVisual(window) is not System.Windows.Interop.HwndSource source
            ||!ReferenceEquals(source,PresentationSource.FromVisual(activityPanel)))
            return false;
        return SizingClientRect(source.Handle,out var client)&&client.Right>client.Left&&client.Bottom>client.Top;
    }
    private void SyncActivityPopoutResources()
    {
        if(activityPopout==null)return;
        foreach(var key in Resources.Keys.Cast<object>().ToArray())activityPopout.Resources[key]=Resources[key];
        activityPopout.FontFamily=FontFamily;activityPopout.FontSize=FontSize;
    }
    private void ToggleStatusOverflowPreview()
    {
        bool preview=double.IsPositiveInfinity(priorityStrip.MaxWidth);
        priorityStrip.MaxWidth=preview?490:double.PositiveInfinity;
        UpdateLayout();
        if(preview&&statusOverflow.IsVisible)statusOverflow.Open();
        else if(statusOverflow.ContextMenu is {} menu)menu.IsOpen=false;
    }

    private static bool IsStatusPreviewShortcut(KeyEventArgs e)=>
        (e.Key==Key.M||e.SystemKey==Key.M)&&Keyboard.Modifiers==(ModifierKeys.Control|ModifierKeys.Alt);

    private void ActivityShortcut(object sender,KeyEventArgs e)
    {
        if(activityHub==null||ActivityLocked||dismissErrorPrompt!=null)return;
        if(IsStatusPreviewShortcut(e))
        {
            e.Handled=true;
            ToggleStatusOverflowPreview();
            return;
        }
        if(e.Key==Key.L&&Keyboard.Modifiers==ModifierKeys.Control){e.Handled=true;ToggleActivityPanel(returnKeyboardFocus:true);return;}
        if((e.Key==Key.M||e.SystemKey==Key.M)&&(Keyboard.Modifiers&ModifierKeys.Alt)!=0){e.Handled=true;statusOverflow.Open();return;}
        if (e.Key == Key.Escape && activityPanel?.CloseOpenFilter() == true) { e.Handled = true; return; }
        if(e.Key==Key.Escape&&(activityPanel?.IsKeyboardFocusWithin==true||ReferenceEquals(sender,activityPopout))){e.Handled=true;CloseActivityPanel(returnKeyboardFocus:true);return;}
        if(e.Key==Key.F6)
        {
            e.Handled=true;
            bool reverse=(Keyboard.Modifiers&ModifierKeys.Shift)!=0;
            var first=priorityStrip.Children.OfType<AdaptiveStatusButton>().FirstOrDefault(button=>button.IsVisible&&button.Focusable);
            if(priorityStrip.IsKeyboardFocusWithin){if(activityPanelOpen&&!reverse)activityPanel?.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));else (ActivityLocked?PrivacyContent:ContentHost).MoveFocus(new TraversalRequest(FocusNavigationDirection.First));}
            else if(activityPanel?.IsKeyboardFocusWithin==true){if(reverse)first?.Focus();else (ActivityLocked?PrivacyContent:ContentHost).MoveFocus(new TraversalRequest(FocusNavigationDirection.First));}
            else if(reverse&&activityPanelOpen)activityPanel?.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));else first?.Focus();
        }
    }
    private void StatusArrowKey(object sender,KeyEventArgs e)
    {
        if(e.Key is not (Key.Left or Key.Right))return;
        var visible=priorityStrip.Children.OfType<AdaptiveStatusButton>().Where(b=>b.IsVisible).ToArray();int index=Array.IndexOf(visible,sender);
        if(index<0)return;e.Handled=true;visible[(index+(e.Key==Key.Right?1:visible.Length-1))%visible.Length].Focus();
    }
}
