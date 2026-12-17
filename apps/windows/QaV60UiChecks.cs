using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace WalletVault;

public partial class MainWindow
{
    private async Task CheckQaV60(Action<string> capture,Action<string,FrameworkElement> captureVisual,int dpi)
    {
        var panel=activityPanel!;
        var hub=activityHub!;
        var hidden=panel.Preferences.HiddenStatusItems;
        bool timerRunning=activityTimer.IsEnabled;
        activityTimer.Stop();
        async Task Layout()=>await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ApplicationIdle);
        try
        {
            Navigate("wallets");await navigationTask;
            RefreshActivityStrip();await Layout();
            // Right click on blank bar surface, then on a segment.
            FooterArea.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice,0,MouseButton.Right)
                {RoutedEvent=MouseRightButtonUpEvent});
            var menu=statusVisibilityMenu??throw new InvalidOperationException("P272: empty status bar did not open its menu.");
            var boxes=menu.Items.OfType<MenuItem>().Where(item=>item.IsCheckable).ToDictionary(item=>item.Header.ToString()!);
            if(boxes.Count!=11||!boxes["Activity"].IsChecked||boxes["Activity"].IsEnabled||
                menu.Items[0] is not MenuItem {Header:"Reset to default"})
                throw new InvalidOperationException("P272: status menu rows are missing or Activity can be hidden.");
            var toggle=new MenuItemAutomationPeer(boxes["TPM"]).GetPattern(PatternInterface.Toggle) as IToggleProvider;
            if(toggle?.ToggleState!=ToggleState.On)throw new InvalidOperationException("P272: native menu did not expose a checked Toggle pattern.");
            toggle.Toggle();await Layout();
            if(toggle.ToggleState!=ToggleState.Off||priorityStrip.Children.Contains(statusButtons["tpm"])||
                ActivityPanelPreferences.Load().ShowsStatusItem("tpm")||!menu.IsOpen)
                throw new InvalidOperationException("P272: disabling TPM did not update and persist the setting.");
            if(dpi==168)capture("v60-status-tpm-hidden");
            menu.IsOpen=false;
            var lockButton=statusButtons["auto-lock"];
            lockButton.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(this)!,0,Key.Apps)
                {RoutedEvent=Keyboard.PreviewKeyDownEvent});
            menu=statusVisibilityMenu??throw new InvalidOperationException("P272: keyboard menu did not open.");
            if(menu.Items[0] is not MenuItem {Header:"Copy value (redacted)"} ||
                menu.Items[1] is not MenuItem {Header:"Lock now · Ctrl+Shift+L"} ||
                menu.Items[2] is not MenuItem {Header:"Application lock settings"} || menu.Items[3] is not Separator)
                throw new InvalidOperationException("P272: segment actions and visibility preferences are in the wrong order.");
            await Layout();menu.UpdateLayout();
            var scale=VisualTreeHelper.GetDpi(FooterArea);
            Point ToMonitor(Point pixels)=>new(pixels.X/scale.DpiScaleX,pixels.Y/scale.DpiScaleY);
            var topLeft=ToMonitor(menu.PointToScreen(new Point()));
            var bottomRight=ToMonitor(menu.PointToScreen(new Point(menu.ActualWidth,menu.ActualHeight)));
            var footerTop=ToMonitor(FooterArea.PointToScreen(new Point())).Y;
            var work=WindowWorkArea();
            const double tolerance=4;
            if(topLeft.Y<work.Top-tolerance || bottomRight.Y>Math.Min(footerTop,work.Bottom)+tolerance ||
                topLeft.X<work.Left-tolerance || bottomRight.X>work.Right+tolerance)
                throw new InvalidOperationException("P272: the keyboard menu escapes the monitor work area or overlaps the footer.");
            var reset=menu.Items.OfType<MenuItem>().Single(item=>Equals(item.Header,"Reset to default"));
            CheckStatusMenuBounds(menu);
            var resetPeer=new MenuItemAutomationPeer(reset);
            if(resetPeer.IsOffscreen())
                throw new InvalidOperationException("P276: Reset is not initially visible.");
            if(dpi==168)captureVisual("v65-status-menu-reset-visible",menu);
            ((IInvokeProvider)resetPeer.GetPattern(PatternInterface.Invoke)!).Invoke();
            await Layout();
            menu.IsOpen=false;await Layout();
            if(!priorityStrip.Children.Contains(statusButtons["tpm"])||!ActivityPanelPreferences.Load().ShowsStatusItem("tpm"))
                throw new InvalidOperationException("P272: reset did not restore the default.");

            var background=hub.Start("address_history");
            var active=hub.Start("update_record");
            RefreshActivityStrip();await Layout();
            if(focusedActivity!=active||!priorityStrip.Children.Contains(activityChip))
                throw new InvalidOperationException("P273: running operations lost their optional hint.");
            panel.Preferences.SetStatusItem("chip",false);
            RefreshActivityStrip();await Layout();
            if(priorityStrip.Children.Contains(activityChip))throw new InvalidOperationException("P272: operation hint cannot be hidden.");
            panel.Preferences.SetStatusItem("chip",true);
            hub.Finish(active,ActivityOutcome.Completed);
            RefreshActivityStrip();await Layout();
            if(priorityStrip.Children.Contains(activityChip)||hub.Items.All(item=>item.Id!=active||item.State!=ActivityOutcome.Completed))
                throw new InvalidOperationException("P273: a receipt or background transaction read stayed in the bar.");
            hub.Finish(background,ActivityOutcome.Info);
            panel.Preferences.HiddenStatusItems=ActivityPanelPreferences.StatusItems.Select(item=>item.Key).ToArray();
            panel.Preferences.Save();RefreshActivityStrip();await Layout();
            if(!activityToggle.IsVisible||statusButtons.Values.Any(button=>priorityStrip.Children.Contains(button))||statusOverflow.IsVisible)
                throw new InvalidOperationException("P272: hidden status items appeared in the bar or overflow.");
            ShowActivityPanel("Status");panel.FocusStatus("tpm");await Layout();
            if(!Descendants(panel).OfType<TextBlock>().Any(label=>label.IsVisible&&label.Text=="TPM"))
                throw new InvalidOperationException("P272: a hidden indicator disappeared from Status.");
            if(dpi==168)capture("v60-hidden-segments-in-status");
            CloseActivityPanel();
            await CheckHistoryWording(capture,dpi);
        }
        finally
        {
            if(statusVisibilityMenu is {} menu)menu.IsOpen=false;
            CloseActivityPanel();panel.Preferences.HiddenStatusItems=hidden;panel.Preferences.Save();RefreshActivityStrip();
            if(timerRunning)activityTimer.Start();
        }
    }

    private async Task CheckHistoryWording(Action<string> capture,int dpi)
    {
        var saved=providers;
        var savedFilter=historyFilter;
        try
        {
            historyFilter=null;
            providers=records.Values.Select(Network).Distinct().ToDictionary(network=>network,_=>new ProviderConnection{ProviderId="custom",Endpoint="http://127.0.0.1:1"});
            var affected=records.Keys.Take(2).ToArray();
            await ShowHistory((request,_)=>Task.FromResult(new JsonObject { ["entries"]=new JsonArray(),
                ["history_limited"]=request.GetValueOrDefault("vault_id") is string id && affected.Contains(id), ["scope"]="Synthetic public history" }));
            var view=transactionView!;
            string availability="2 key histories unavailable";
            if(!Equals(view.Issues.Header as string,availability)||AutomationProperties.GetName(view.Issues)!="Explain "+availability||
                !view.Empty.Text.StartsWith(availability,StringComparison.Ordinal))
                throw new InvalidOperationException("P274: history menu, accessible label and empty state do not agree.");
            await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ApplicationIdle);
            if(dpi==168)capture("v60-history-availability");
            view.Issues.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
            try
            {
                await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ApplicationIdle);
                if(!ErrorOverlay.IsVisible||ErrorPromptTitle.Text!=availability||
                    !ErrorPromptMessage.Text.Contains("provider",StringComparison.OrdinalIgnoreCase)||!ErrorPromptCancel.IsVisible)
                    throw new InvalidOperationException("P274: provider details dialog title does not match the footer.");
                if(dpi==168)capture("v61-history-explanation");
            }
            finally { if(ErrorOverlay.IsVisible) ErrorPromptCancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); }
            if(dpi==96)
            {
                view.Scope.SelectedValue=affected[0];
                await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ApplicationIdle);
                view.Issues.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
                try
                {
                    await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ApplicationIdle);
                    if(!Equals(view.Issues.Header as string,"1 key history unavailable")||ErrorPromptTitle.Text!="1 key history unavailable")
                        throw new InvalidOperationException("P274: the filtered title does not use the singular form.");
                }
                finally { if(ErrorOverlay.IsVisible) ErrorPromptCancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); }
            }
        }
        finally {ResetHistory();providers=saved;historyFilter=savedFilter;Navigate("wallets");await navigationTask;}
    }
}
