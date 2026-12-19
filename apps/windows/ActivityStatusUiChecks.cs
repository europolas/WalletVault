using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
namespace WalletVault;

public partial class MainWindow
{
    [System.Runtime.InteropServices.DllImport("user32.dll",EntryPoint="GetForegroundWindow")]
    private static extern IntPtr QaForegroundWindow0343();
    private async Task CheckActivityStatus0343(Action<string> save,Action<string,FrameworkElement> saveView)
    {
        if(!testing||activityHub==null||activityPanel==null)throw new InvalidOperationException("Activity QA requires the isolated external fixture.");
        double width=Width,height=Height,panelWidth=activityPanel.Preferences.Width;string mode=activityPanel.Preferences.Mode;
        var evidence=new List<object>();
        async Task Settle(){UpdateLayout();await Dispatcher.InvokeAsync(()=>UpdateLayout(),DispatcherPriority.ContextIdle);}
        try
        {
            CloseActivityPanel();Navigate("wallets");Width=1600;Height=960;await Settle();
            await CheckPriorityStripAlertFit0343(evidence);
            using(var diagnostics=new ActivityHub())
            {
                var outage=diagnostics.RecordProviderFailure("ethereum",null);
                for(int retry=0;retry<6;retry++)diagnostics.RecordProviderFailure("ethereum",outage);
                if(diagnostics.FailureCount!=1||diagnostics.UnseenFailureCount!=1||diagnostics.Items.Single().RepeatCount!=7||diagnostics.Logs.Count!=1)
                    throw new InvalidOperationException("Repeated attempts inflated Activity rows, badge or log.");
                diagnostics.MarkSeen(outage);
                diagnostics.RecordProviderFailure("ethereum",outage);
                if(diagnostics.UnseenFailureCount!=0||diagnostics.FailureCount!=1)throw new InvalidOperationException("A seen outage was marked as new by a retry.");
                diagnostics.RecordProviderFailure("ethereum",null);
                if(diagnostics.UnseenFailureCount!=1||diagnostics.FailureCount!=2)throw new InvalidOperationException("A fresh outage was not recorded after recovery.");
            }
            foreach(var prior in activityHub.Items.Where(i=>i.State==ActivityOutcome.Failed).ToArray())activityHub.MarkSeen(prior.Id);
            var background=activityHub.Start("monero_node_sync");var completed=activityHub.Start("public_address_copy");activityHub.Finish(completed,ActivityOutcome.Completed);RefreshActivityStrip();
            if(focusedActivity==completed || priorityStrip.Children.Contains(activityChip))throw new InvalidOperationException("A completed action or background node changed the status strip.");
            activityHub.Finish(background,ActivityOutcome.Info);
            string folder=Path.Combine(fixtureRoot!,"activity-negatives");Directory.CreateDirectory(folder);
            var cases=new[]{("incomplete.wvbackup","{\"magic\":", "BACKUP_INCOMPLETE_JSON"),("wrong-type.wvbackup","{}","BACKUP_NOT_WALLETVAULT"),("bad-magic.wvbackup","{\"header\":{\"magic\":\"other\",\"version\":1}}","BACKUP_MAGIC_MISMATCH"),("missing.wvbackup",(string?)null,"FILE_NOT_FOUND")};
            foreach(var (name,content,expected) in cases)
            {
                string path=Path.Combine(folder,name);if(content!=null)File.WriteAllText(path,content);
                var result=await Run(new(){["action"]="check_backup",["input"]=path});
                var item=activityHub.Items.First(i=>i.Action=="check_backup");
                if(result!=null||item.Error?.Code!=expected||item.State!=ActivityOutcome.Failed)throw new InvalidOperationException("Activity backup classification differs: "+expected+" / "+item.Error?.Code);
                string details=activityHub.SafeDetails(item);if(details.Contains("transaction ID")||details.Contains("on-chain"))throw new InvalidOperationException("Backup activity contains unrelated payment guidance.");
                evidence.Add(new{expected,title=item.Error.Title});
            }
            var failed=activityHub.Items.First(i=>i.Action=="check_backup");
            ShowActivityPanel("Activity");activityPanel.FocusOperation(failed.Id);await Settle();
            if(ErrorOverlay.IsVisible||!AppContent.IsEnabled||!NavigationPane.IsEnabled)throw new InvalidOperationException("Activity panel blocked the main window.");
            save("ui-wpf-activity0343-wide-activity.png");
            ShowActivityPanel("Status");await Settle();if(activityPanel.Preferences.Tab!="status")throw new InvalidOperationException("Status tab selection was lost.");save("ui-wpf-activity0343-wide-status.png");
            ShowActivityPanel("Log");await Settle();save("ui-wpf-activity0343-wide-log.png");CloseActivityPanel();ShowActivityPanel();
            if(activityPanel.Preferences.Tab!="log")throw new InvalidOperationException("Last Activity tab was not restored.");CloseActivityPanel();
            foreach(double size in new[]{1920d,1536,1280,1200,1100,1000,960})
            {
                Width=size;await Settle();
                foreach(var button in priorityStrip.Children.OfType<AdaptiveStatusButton>().Where(b=>b.IsVisible))
                {
                    var point=button.TranslatePoint(new Point(0,0),priorityStrip);
                    if(point.X<-.5||point.X+button.ActualWidth>priorityStrip.ActualWidth+.5)throw new InvalidOperationException("Status segment exceeds viewport: "+size+" / "+button.Key);
                    if(string.IsNullOrEmpty(AutomationProperties.GetName(button)))throw new InvalidOperationException("Status segment has no full UIA name.");
                }
                foreach(string key in new[]{"protection","profile","phone"})if(!statusButtons[key].IsVisible)throw new InvalidOperationException("Required segment was hidden.");
                bool combined=!activityChip.IsVisible&&activityChip.Failure;
                if(!activityToggle.IsVisible||(combined&&!AutomationProperties.GetName(activityToggle).Contains("Latest unseen failure"))||statusOverflow.FullLabel.Contains("•••"))throw new InvalidOperationException("Activity or status overflow does not have the expected responsive controls.");
                evidence.Add(new{requested_width=size,actual_width=ActualWidth,bar_width=priorityStrip.ActualWidth,hidden=priorityStrip.Hidden.Select(b=>b.Key).ToArray()});
                if(size is 1280 or 960)save($"ui-wpf-activity0343-bar-{size:0}.png");
            }
            // Use an intentionally tighter component when real labels all fit.
            double previousLimit=priorityStrip.MaxWidth;
            if(!statusOverflow.IsVisible){priorityStrip.MaxWidth=470;await Settle();}
            // Match keyboard invocation: the owner and the menu button are
            // active before opening; native popup creation is asynchronous.
            Activate();statusOverflow.Focus();await Settle();statusOverflow.Open();await Task.Delay(150);await Settle();
            var firstOverflow=statusOverflow.ContextMenu?.Items.OfType<MenuItem>().FirstOrDefault(item=>item.Focusable);
            bool popupKeyboardFocus=firstOverflow?.IsKeyboardFocusWithin==true;
            bool disconnectedPopupFocus=QaForegroundWindow0343()==IntPtr.Zero&&firstOverflow!=null&&ReferenceEquals(System.Windows.Input.FocusManager.GetFocusedElement(statusOverflow.ContextMenu!),firstOverflow);
            if(statusOverflow.ContextMenu?.IsOpen!=true||!popupKeyboardFocus&&!disconnectedPopupFocus)throw new InvalidOperationException("Status overflow did not open with its first row focused. Open="+statusOverflow.ContextMenu?.IsOpen+", rows="+statusOverflow.ContextMenu?.Items.Count+", focus="+System.Windows.Input.Keyboard.FocusedElement?.GetType().Name);
            evidence.Add(new{popup_keyboard_focus=popupKeyboardFocus,popup_logical_focus=firstOverflow!=null&&ReferenceEquals(System.Windows.Input.FocusManager.GetFocusedElement(statusOverflow.ContextMenu!),firstOverflow),disconnected_desktop_focus_limit=disconnectedPopupFocus&&!popupKeyboardFocus});
            var peer=System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(statusOverflow);
            if(peer?.GetAutomationControlType()!=System.Windows.Automation.Peers.AutomationControlType.SplitButton||peer.GetPattern(System.Windows.Automation.Peers.PatternInterface.ExpandCollapse)==null)throw new InvalidOperationException("Status overflow does not expose its menu-button UIA pattern.");
            statusOverflow.ContextMenu.IsOpen=false;
            priorityStrip.MaxWidth=previousLimit;await Settle();
            statusButtons["profile"].Focus();var arrow=new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,System.Windows.PresentationSource.FromVisual(this)!,0,System.Windows.Input.Key.Right){RoutedEvent=System.Windows.Input.Keyboard.KeyDownEvent};StatusArrowKey(statusButtons["profile"],arrow);
            if(!arrow.Handled||!statusButtons["phone"].IsKeyboardFocusWithin)throw new InvalidOperationException("Status arrow navigation did not focus the next visible segment.");
            ShowActivityPanel("Activity");activityPanel.FocusOperation(failed.Id);await Settle();
            if(activityPanel.CanPin||Math.Abs(ActivityPaneHost.ActualWidth-Math.Clamp(ActualWidth*.45,420,640))>1)throw new InvalidOperationException("Narrow drawer geometry differs.");
            save("ui-wpf-activity0343-narrow-panel.png");
            Width=1600;await Settle();
            var pin=Descendants(activityPanel).OfType<Button>().Single(b=>AutomationProperties.GetName(b)=="Pin panel");
            var unpinnedGlyph=((TextBlock)pin.Content).Text;
            pin.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await Settle();
            if(pin.ToolTip as string!="Unpin panel"||AutomationProperties.GetName(pin)!="Unpin panel"||((TextBlock)pin.Content).Text==unpinnedGlyph)
                throw new InvalidOperationException("Pin did not change glyph, tooltip and UIA action.");
            foreach(string destination in new[]{"settings","backups","history"})
            {
                Navigate(destination);await Settle();
                if(!ActivityPaneHost.IsVisible||activityPanel.Preferences.Mode!="pinned"||AppContent.Margin.Right<=16)
                    throw new InvalidOperationException("Pinned panel lost its reserved space on "+destination);
            }
            save("ui-wpf-qa0345-activity-pinned-navigation.png");
            Width=960;LayoutActivityPanel();await Settle();if(AppContent.Margin.Right!=16)throw new InvalidOperationException("Pinned panel did not become overlay at narrow width.");
            Width=1600;LayoutActivityPanel();await Settle();if(AppContent.Margin.Right<=16)throw new InvalidOperationException("Pinned panel did not re-dock.");
            pin.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await Settle();
            if(pin.ToolTip as string!="Pin panel"||((TextBlock)pin.Content).Text!=unpinnedGlyph||AppContent.Margin.Right!=16)
                throw new InvalidOperationException("Unpin did not restore the floating layout and glyph.");
            save("ui-wpf-qa0345-activity-unpinned.png");
            var clearCompleted=activityHub.Start("operation");activityHub.Finish(clearCompleted,ActivityOutcome.Completed);
            var running=activityHub.Start("operation");
            var resolved=activityHub.RecordProviderFailure("tron",null);activityHub.ResolveProviderFailure(resolved);
            var warning=activityHub.Start("operation");activityHub.Finish(warning,ActivityOutcome.Warning);
            _=activityHub.RecordProviderFailure("solana",null);
            // Confirmation can append diagnostics. All prior entries must remain in order.
            var priorLogs=activityHub.Logs.ToArray();
            await Settle();
            var filter=Descendants(activityPanel).OfType<ComboBox>().Single(b=>AutomationProperties.GetName(b)=="Activity filters");
            bool HasCount(string label)=>filter.Items.Cast<object>().Any(item=>item.ToString()==label);
            if(!HasCount($"Failed {activityHub.FailureCount}")
                ||!HasCount($"Warnings {activityHub.Items.Count(i=>!i.Cleared&&i.State==ActivityOutcome.Warning)}"))
                throw new InvalidOperationException("Activity filters did not reflect the failure and warning before clearing.");
            var clear=Descendants(activityPanel).OfType<Button>().Single(b=>AutomationProperties.GetName(b)=="Clear all");
            clear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await Settle();
            if(!ErrorOverlay.IsVisible||activityHub.Items.Single(i=>i.Id==clearCompleted).Cleared)
                throw new InvalidOperationException("Clear all did not wait for confirmation.");
            ErrorPromptOk.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await Settle();
            if(!activityHub.Items.Where(i=>!i.Cleared).Select(i=>i.Id).SequenceEqual(new[]{running})
                ||activityHub.FailureCount!=0||activityHub.UnseenFailureCount!=0||!activityHub.Logs.Take(priorLogs.Length).SequenceEqual(priorLogs)
                ||!AutomationProperties.GetName(activityToggle).Contains("0 new failures this session. 0 unresolved in history",StringComparison.Ordinal)
                ||!HasCount("Failed 0")
                ||!HasCount("Warnings 0"))
                throw new InvalidOperationException("Clear all did not leave only the running row, reset counts and retain diagnostic logs.");
            save("ui-wpf-qa0346-activity-cleared.png");
            activityHub.Finish(running,ActivityOutcome.Cancelled);
            var pop=Descendants(activityPanel).OfType<Button>().Single(b=>AutomationProperties.GetName(b)=="Pop out panel");
            pop.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await Settle();
            if(activityPopout is not {} window||!ActivityPopoutHasContent(window)||activityDrawer.Children.Contains(activityPanel))
                throw new InvalidOperationException("Pop-out content did not move from the drawer to the native window.");
            saveView("ui-wpf-qa0346-activity-popout.png",activityPanel);
            activityPopout.Width=activityPopout.MinWidth;await Settle();
            var popoutHandle=new System.Windows.Interop.WindowInteropHelper(activityPopout).Handle;
            if(!SizingClientRect(popoutHandle,out var client))throw new InvalidOperationException("Pop-out client geometry is unavailable.");
            double clientWidth=(client.Right-client.Left)/System.Windows.Media.VisualTreeHelper.GetDpi(activityPopout).DpiScaleX;
            if(clientWidth<419.5||activityPanel.ActualWidth>clientWidth+.5)throw new InvalidOperationException("Minimum pop-out clips the 420-DIP panel client.");
            evidence.Add(new{popout_minimum_client_width=clientWidth,popout_panel_width=activityPanel.ActualWidth});
            activityPopout.Close();await Settle();if(activityPopout.IsVisible||activityPanelOpen)throw new InvalidOperationException("Closing the pop-out did not release its panel.");
            ToggleActivityPanel();await Settle();if(!ActivityPaneHost.IsVisible||!activityPanel.IsVisible||activityPanel.ActualWidth<=0)throw new InvalidOperationException("Activity did not paint in the main window after the pop-out closed.");
            PopOutActivityPanel();await Settle();PopOutActivityPanel(toggle:true);await Settle();
            if(activityPopout.IsVisible||!ActivityPaneHost.IsVisible)throw new InvalidOperationException("Dock back did not return to the drawer.");
            activityPanel.Preferences.Width=panelWidth;LayoutActivityPanel();await Settle();
            activityPanel.Locked=true;await Settle();
            if(Descendants(activityPanel).OfType<TextBlock>().Any(t=>t.IsVisible&&t.Text.Contains("activity-negatives")))throw new InvalidOperationException("Locked panel exposed a personal file reference.");
            activityPanel.Locked=false;
            await CheckActivityReferenceLock0343(save,evidence);
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory,"ui-wpf-activity0343-evidence.json"),JsonSerializer.Serialize(evidence,new JsonSerializerOptions{WriteIndented=true}));
        }
        finally{CloseActivityPanel();Width=width;Height=height;activityPanel.Preferences.Mode=mode;activityPanel.Preferences.Width=panelWidth;activityPanel.Locked=false;Navigate("wallets");}
    }

    private async Task<object> CheckStatusBarAtMinimum(int dpi, Action<string> save)
    {
        Navigate("wallets");
        await navigationTask;
        await Dispatcher.InvokeAsync(() => UpdateLayout(), DispatcherPriority.ContextIdle);
        var fixture = new[]
        {
            ("protection","Maximum protection","Max"),("profile","Profile SFTP","SFTP"),
            ("phone","Phone paired","Paired"),("tpm","TPM ready","TPM"),
            ("monero-node","XMR Synced","XMR"),("sol-rpc","RPC OK","RPC"),
            ("backups","Backup 20 h ago","Backup 20h"),("verified","Verified 15/15","15/15"),
            ("auto-lock","Auto-lock 29:45","29:45"),
        };
        bool oldProtection=standardProtection,oldPaired=paired,timerRunning=activityTimer.IsEnabled;
        activityTimer.Stop();
        double previousLimit=priorityStrip.MaxWidth;
        try
        {
            standardProtection=false;paired=true;
            RefreshActivityStrip();
            priorityStrip.Children.Remove(activityChip);
            foreach(var (key,full,caption) in fixture)
                statusButtons[key].Update(full,caption,caption,full,StatusSeverity.Healthy);
            activityToggle.SetBadge(2);
            UpdateLayout();
            void VerifyGeometry()
            {
                double pixel = 1 / VisualTreeHelper.GetDpi(priorityStrip).DpiScaleY;
                foreach(var button in priorityStrip.Children.OfType<AdaptiveStatusButton>().Where(b=>b.IsVisible))
                {
                    double x=button.TranslatePoint(new Point(),priorityStrip).X;
                    if((button.Padding!=new Thickness(11,0,11,0)&&button.Padding!=new Thickness(5,0,5,0))||x<-.5||x+button.ActualWidth>priorityStrip.ActualWidth+.5)
                        throw new InvalidOperationException($"P206 {dpi} DPI: {button.Key} at {x:0.##}, width {button.ActualWidth:0.##}, strip {priorityStrip.ActualWidth:0.##}, padding {button.Padding}.");
                    if (button.Template.FindName("StatusSurface", button) is not Border surface ||
                        button.Template.FindName("FocusRing", button) != null ||
                        Math.Abs(surface.ActualHeight - priorityStrip.ActualHeight) > pixel ||
                        Math.Abs(surface.TranslatePoint(new Point(), priorityStrip).Y) > pixel)
                        throw new InvalidOperationException($"P249 {dpi} DPI: {button.Key} does not fill the status row.");
                    var content = (StackPanel)button.Content;
                    foreach (var visual in content.Children.OfType<FrameworkElement>().Where(child => child.IsVisible))
                    {
                        double middle = visual.TranslatePoint(new Point(0, visual.ActualHeight / 2), priorityStrip).Y;
                        if (Math.Abs(middle - priorityStrip.ActualHeight / 2) > pixel / 2 + .01)
                            throw new InvalidOperationException($"P249 {dpi} DPI: {button.Key} content center {middle:0.##} differs from row center {priorityStrip.ActualHeight / 2:0.##}.");
                    }
                    if (button.Key is not ("activity" or "chip") &&
                        !content.Children.OfType<ContentControl>().Any(icon => icon.Name == "StatusIcon" && icon.IsVisible && icon.ActualWidth > 0))
                        throw new InvalidOperationException($"P249 {dpi} DPI: {button.Key} has no status icon.");
                }
            }
            if(priorityStrip.Hidden.Count!=0 || fixture.Any(s=>!statusButtons[s.Item1].IsVisible||statusButtons[s.Item1].VisibleLabel!=s.Item3))
                throw new InvalidOperationException($"P206: compact statuses did not fit at {dpi} DPI, width {priorityStrip.LastAvailableWidth}.");
            VerifyGeometry();
            save($"v45-status-wide-{dpi}");
            if (dpi == 168)
            {
                bool oldDark = FluentTheme.Dark;
                try
                {
                    foreach (bool dark in new[] { false, true })
                    {
                        FluentTheme.Apply(this, dark, false);
                        UpdateLayout();
                        VerifyGeometry();
                        var template = activityToggle.Template;
                        var hover = template.Triggers.OfType<Trigger>().Single();
                        var hoverSetter = hover.Setters.OfType<Setter>().Single();
                        if (hover.Property != IsMouseOverProperty || !Equals(hover.Value, true) ||
                            hoverSetter.TargetName != "StatusSurface" || hoverSetter.Property != Border.BackgroundProperty ||
                            priorityStrip.Children.OfType<AdaptiveStatusButton>().Where(b => b.IsVisible).Any(b => b.Template != template))
                            throw new InvalidOperationException("P249 status hover must use the shared full-height background only.");
                        save("v53-status-bar-" + (dark ? "dark" : "light"));
                    }
                }
                finally { FluentTheme.Apply(this, oldDark, false); }
            }
            var fixtureModels=new[]
            {
                (Segment("tpm"),new StatusFact("Device","TPM 2.0 reported"),"TPM ready","TPM"),
                (Segment("monero-node"),new StatusFact("State","Synced"),"XMR Synced","XMR"),
                (Segment("backups"),new StatusFact("Last create","20 h ago"),"Backup 20 h ago","20 h ago"),
                (Segment("auto-lock"),new StatusFact("Remaining","29:45"),"Auto-lock 29:45","29:45")
            };
            foreach(var (model,fact,full,shortValue) in fixtureModels)
                model.Update(full,shortValue,"",full,StatusSeverity.Healthy,null,fact);
            // Exercise the reference layout in a deliberately width-constrained host.
            for(double width=660;width>=400;width-=4)
            {
                priorityStrip.MaxWidth=width;UpdateLayout();
                if(priorityStrip.Hidden.Count==4)break;
            }
            VerifyGeometry();
            string[] hidden=priorityStrip.Hidden.Select(b=>b.Key).ToArray();
            if(hidden.Length!=4||hidden.Contains("auto-lock")||statusOverflow.VisibleLabel!="+4")
                throw new InvalidOperationException($"P206: overflow at {dpi} DPI has {string.Join(", ",hidden)}.");
            save($"v45-status-narrow-{dpi}");
            statusOverflow.Open();
            await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ContextIdle);
            var menu=statusOverflow.ContextMenu!;
            try
            {
                if(!menu.IsOpen||menu.Items.OfType<MenuItem>().Count(item=>item.Focusable)!=4)
                    throw new InvalidOperationException("P206 overflow did not open with four actionable statuses.");
                if(dpi==96)
                {
                    var bitmap=new System.Windows.Media.Imaging.RenderTargetBitmap(
                        (int)Math.Ceiling(menu.ActualWidth),(int)Math.Ceiling(menu.ActualHeight),96,96,System.Windows.Media.PixelFormats.Pbgra32);
                    bitmap.Render(menu);
                    var encoder=new System.Windows.Media.Imaging.PngBitmapEncoder();
                    encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                    using var file=File.Create(Path.Combine(AppContext.BaseDirectory,"disclosure-v45-status-overflow.png"));
                    encoder.Save(file);
                }
            }
            finally{menu.IsOpen=false;}
            priorityStrip.MaxWidth=previousLimit;
            await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ContextIdle);
            statusButtons["sol-rpc"].Update("SOL unavailable","RPC","RPC","Solana RPC unavailable",StatusSeverity.Error);
            activityChip.Update("Solana RPC unavailable","RPC unavailable","Failed","Solana RPC unavailable. Open Details.",StatusSeverity.Error,action:"Details");
            priorityStrip.Children.Insert(priorityStrip.Children.IndexOf(activityToggle),activityChip);
            await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ContextIdle);VerifyGeometry();
            if(!statusButtons["sol-rpc"].IsVisible||!statusButtons["sol-rpc"].Failure||!activityToggle.IsVisible||statusButtons["sol-rpc"].VisibleLabel!="RPC")
                throw new InvalidOperationException("P206 hid the provider failure or Activity action.");
            save($"v45-status-failure-{dpi}");
            standardProtection=true;UpdateStatusSnapshots();RefreshActivityStrip();
            priorityStrip.Children.Remove(activityChip);
            foreach(var (key,full,caption) in fixture.Where(item=>item.Item1 is not ("protection" or "phone")))
                statusButtons[key].Update(full,caption,caption,full,StatusSeverity.Healthy);
            activityToggle.SetBadge(2);
            UpdateLayout();VerifyGeometry();
            if(priorityStrip.Children.Contains(statusButtons["phone"])||statusButtons["protection"].VisibleLabel!="Standard")
                throw new InvalidOperationException("P206 Standard suppressed the wrong status.");
            save($"v45-status-standard-{dpi}");
            return new {dpi,padding_dip=11,hidden,failure_reachable=true,standard_hides_phone=true};
        }
        finally
        {
            priorityStrip.MaxWidth=previousLimit;
            standardProtection=oldProtection;paired=oldPaired;
            UpdateStatusSnapshots();RefreshActivityStrip();
            if(timerRunning)activityTimer.Start();
        }
    }

    private async Task CheckPriorityStripAlertFit0343(List<object> evidence)
    {
        double scale=TextScale.SystemFactor;var shell=(Panel)Content;
        var probe=new PriorityStripPanel{HorizontalAlignment=HorizontalAlignment.Left,VerticalAlignment=VerticalAlignment.Bottom};
        shell.Children.Add(probe);
        try
        {
            foreach(double factor in new[]{1d,1.25,1.5,2})
            {
                TextScale.Apply(this,factor);probe.Children.Clear();
                var values=new[]{
                    ("profile","Profile storage error","SFTP","Error",StatusSeverity.Error),
                    ("phone","Phone not paired","Not paired","",StatusSeverity.Warning),
                    ("tpm","TPM unavailable","TPM","",StatusSeverity.Error),
                    ("monero-node","XMR 99.9% #3541870","XMR","99%",StatusSeverity.Running),
                    ("sol-rpc","SOL failing","RPC","",StatusSeverity.Error),
                    ("backups","Backup failed","Backup","",StatusSeverity.Error),
                    ("verified","Verified 0/15","0/15","0/15",StatusSeverity.Info),
                    ("auto-lock","Locks in 0:48","0:48","0:48",StatusSeverity.Warning),
                    ("overflow","••• 1","••• 1","••• 1",StatusSeverity.Info),
                    ("chip","Backup check failed: incomplete file","Backup check failed","Failed",StatusSeverity.Error),
                    ("activity","Activity","Activity","",StatusSeverity.Info)};
                foreach(var (key,full,shortValue,minimum,severity) in values)
                {
                    var button=new AdaptiveStatusButton(key,"\uE9D9"){FontFamily=FontFamily};
                    button.Update(full,shortValue,minimum,full,severity,key=="monero-node"?99.9:null,key=="chip"?"Details":"");
                    probe.Children.Add(button);
                }
                foreach(double viewport in new[]{1896d,1512,1256,1176,1076,976,936})
                {
                    // Settle the inherited styles and DPI on the attached controls
                    // before measuring the selected width in isolation.
                    probe.Width=viewport;
                    await Dispatcher.InvokeAsync(()=>UpdateLayout(),DispatcherPriority.ContextIdle);
                    probe.Measure(new Size(viewport,30));
                    probe.Arrange(new Rect(0,0,viewport,30));
                    foreach(var button in probe.Children.OfType<AdaptiveStatusButton>())
                    {
                        if(button.Alert&&!button.IsVisible&&button.Key!="chip")throw new InvalidOperationException("Actionable status alert was hidden at enlarged text.");
                        if(button.Visibility!=Visibility.Visible)continue;
                        var point=button.TranslatePoint(new Point(0,0),probe);
                        if(point.X<-.5||point.X+button.ActualWidth>viewport+.5)
                            throw new InvalidOperationException($"Alert status exceeds component viewport at {factor:0.##}x / {viewport:0}: {button.Key}, bar {probe.ActualWidth:0.##}, x {point.X:0.##}, actual {button.ActualWidth:0.##}, desired {button.DesiredSize.Width:0.##}, level {button.Level}.");
                    }
                    var controls=probe.Children.OfType<AdaptiveStatusButton>().ToDictionary(b=>b.Key);
                    if(!controls["activity"].IsVisible||controls["overflow"].FullLabel.Contains("•••")||
                        controls["overflow"].IsVisible!=(probe.Hidden.Count>0))
                        throw new InvalidOperationException("The status strip has a redundant overflow caption or an unreachable Activity control.");
                    evidence.Add(new{component_only=true,text_factor=factor,viewport,simultaneous_alerts_fit=true});
                }
            }
        }
        finally{shell.Children.Remove(probe);TextScale.Apply(this,scale);QueueActivityRefresh();}
    }

    private async Task CheckActivityReferenceLock0343(Action<string> save,List<object> evidence)
    {
        if(!testing||fixtureRoot==null||activityHub==null||activityPanel==null||core.Remote!=null||core.RemoteRequired||ActivityLocked)throw new InvalidOperationException("Activity lock QA requires the unlocked synthetic local fixture.");
        string previousRoot=CoreClient.DataRoot,root=Path.Combine(fixtureRoot,"activity-reference-lock");
        bool previousPaired=paired,previousOffline=offlineCreationAvailable,previousMaster=masterPasswordConfigured,timerRunning=storageTimer.IsEnabled,created=false;
        var previousProviders=providers;
        const string password="Synthetic activity reference lock password 0343!";
        const string marker="activity-lock-reference.wvbackup";
        async Task Settle(){UpdateLayout();await Dispatcher.InvokeAsync(()=>UpdateLayout(),DispatcherPriority.ContextIdle);}
        async Task Until(Func<bool> condition){var watch=System.Diagnostics.Stopwatch.StartNew();while(!condition()){if(watch.Elapsed>TimeSpan.FromSeconds(40))throw new InvalidOperationException("Activity lock fixture did not settle.");await Task.Delay(50);}}
        bool ContainsMarker(string? value)=>value?.Contains(marker,StringComparison.Ordinal)==true;
        try
        {
            if(Directory.Exists(root))throw new InvalidOperationException("Activity lock fixture destination must be new.");
            await SaveActivityReferences();storageTimer.Stop();storageEpoch++;ClearActivityReferences();
            Directory.CreateDirectory(root);created=true;CoreClient.DataRoot=root;
            await coreGate.WaitAsync();try{await core.ExecuteAsync(new(){["action"]="set_pc_password",["password"]=password});}finally{coreGate.Release();}
            await RefreshRecords();
            string reference=Path.Combine(root,marker);var id=activityHub.Start("backup_full");activityHub.SetFileReference(id,reference);activityHub.Finish(id,ActivityOutcome.Completed);
            await SaveActivityReferences();await activityHub.FlushAsync();
            if(!File.Exists(Path.Combine(root,"desktop","activity-references.dpapi")))throw new InvalidOperationException("Activity reference was not persisted in the synthetic profile.");
            ShowActivityPanel("Activity");activityPanel.FocusOperation(id);await Settle();
            var searches=Descendants(activityPanel).OfType<TextBox>().Where(t=>AutomationProperties.GetName(t) is "Filter activity" or "Search log").ToArray();
            if(searches.Length!=2||!Descendants(activityPanel).OfType<TextBlock>().Any(t=>t.IsVisible&&ContainsMarker(t.Text)))throw new InvalidOperationException("Unlocked activity fixture does not expose its expected synthetic reference.");
            foreach(var search in searches)search.Text=marker;
            await LockSftp();await Settle();
            if(!ActivityLocked||!activityPanel.Locked||PrivacyOverlay.Visibility!=Visibility.Visible||activityHub.Items.Any(i=>i.Reference!=null)||lastArchiveAt!=null||lastArchiveCheckAt!=null)throw new InvalidOperationException("Actual app lock did not clear personal activity RAM/status.");
            ShowActivityPanel("Activity");
            if(FooterArea.IsVisible||FooterArea.ActualHeight!=0||ActivityPaneHost.IsVisible||activityPopout?.IsVisible==true)
                throw new InvalidOperationException("Locked profile exposed the status strip or panel.");
            await LoadActivityReferences();
            if(activityHub.Items.Any(i=>i.Reference!=null)||searches.Any(t=>t.Text.Length!=0||t.IsEnabled))throw new InvalidOperationException("Locked activity references rehydrated or search context survived.");
            foreach(var element in Descendants(activityPanel).OfType<FrameworkElement>())
            {
                if(element.IsVisible&&(element is TextBlock text&&ContainsMarker(text.Text)||ContainsMarker(element.ToolTip as string)||element.ToolTip is ToolTip tip&&ContainsMarker(tip.Content as string)))throw new InvalidOperationException("Locked activity text or tooltip exposed its synthetic reference.");
                var peer=System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(element);
                if(ContainsMarker(AutomationProperties.GetName(element))||ContainsMarker(AutomationProperties.GetHelpText(element))||peer!=null&&(ContainsMarker(peer.GetName())||ContainsMarker(peer.GetHelpText())))throw new InvalidOperationException("Locked activity UI Automation exposed its synthetic reference.");
            }
            var exports=Descendants(activityPanel).OfType<Button>().Where(b=>AutomationProperties.GetName(b) is "Export redacted Activity log" or "Copy selected redacted log entries" or "Export redacted log").ToArray();
            if(exports.Length!=3||exports.Any(b=>b.IsEnabled))throw new InvalidOperationException("Locked activity copy/export commands remained enabled.");
            save("ui-wpf-activity0343-actual-locked.png");
            var input=Descendants(PrivacyContent).OfType<PasswordBox>().Single();var unlock=Descendants(PrivacyContent).OfType<Button>().Single(b=>AutomationProperties.GetName(b)=="Unlock");
            if(unlock.IsEnabled)throw new InvalidOperationException("The locked profile accepted an empty PC password.");
            input.Password=password;
            await Until(()=>unlock.IsEnabled&&!storageBusy);
            input.RaiseEvent(new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,PresentationSource.FromVisual(this)!,0,System.Windows.Input.Key.Enter){RoutedEvent=System.Windows.Input.Keyboard.KeyDownEvent});
            await Until(()=>!sftpLocked&&!storageBusy);await Settle();
            if(ActivityLocked||activityPanel.Locked||PrivacyOverlay.Visibility!=Visibility.Collapsed||AppContent.Visibility!=Visibility.Visible||input.Password.Length!=0||activityHub.Items.Count(i=>i.Reference!=null)!=1||activityHub.Items.Single(i=>i.Id==id).Subject!=reference||lastArchiveAt==null)throw new InvalidOperationException("Authenticated fixture unlock did not restore only this profile's activity reference.");
            ShowActivityPanel("Activity");activityPanel.FocusOperation(id);await Settle();
            if(!Descendants(activityPanel).OfType<TextBlock>().Any(t=>t.IsVisible&&ContainsMarker(t.Text)))throw new InvalidOperationException("Restored profile reference was not displayed after unlocking.");
            save("ui-wpf-activity0343-actual-unlocked.png");
            evidence.Add(new{actual_activity_lock_clears_references=true,locked_reference_load_blocked=true,locked_text_tooltip_uia_reference_hidden=true,locked_search_cleared_and_export_disabled=true,authenticated_fixture_unlock_restores_current_profile_only=true});
        }
        finally
        {
            CancelOperation();ClearSecrets();await activityReferenceGate.WaitAsync();activityReferenceGate.Release();
            storageEpoch++;ClearActivityReferences();CoreClient.DataRoot=previousRoot;core.Remote=null;core.RemoteRequired=false;sftpLocked=false;
            await RefreshRecords();paired=previousPaired;offlineCreationAvailable=previousOffline;masterPasswordConfigured=previousMaster;providers=previousProviders;
            DisplayUnlockedStorage();CloseActivityPanel();if(timerRunning)storageTimer.Start();else storageTimer.Stop();
            if(created&&Directory.Exists(root))Directory.Delete(root,true);
        }
    }
}
