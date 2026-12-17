using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace WalletVault;

public partial class MainWindow
{
    private async Task CheckQaV59(Action<string> capture,int dpi)
    {
        async Task Layout()=>await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ApplicationIdle);
        var hub=activityHub??throw new InvalidOperationException("Activity must be initialized.");
        ExitLoginSettings();
        PrivacyOverlay.Visibility=Visibility.Collapsed;
        PrivacyContent.Content=null;
        AppContent.Visibility=Visibility.Visible;
        NavigationPane.Visibility=Visibility.Visible;
        UpdateActivityPrivacy();
        var savedDate=FluentTheme.DateFormat;
        var savedTime=FluentTheme.TimeFormat;
        var savedCheck=lastArchiveCheckAt;
        var savedArchive=lastArchiveAt;
        var savedCheckFailed=lastArchiveCheckFailed;
        var savedVerified=verified.ToArray();
        var savedDark=FluentTheme.Dark;
        bool timerRunning=activityTimer.IsEnabled;
        activityTimer.Stop();
        try
        {
            var now=DateTimeOffset.UtcNow;
            FluentTheme.SetDateTimeFormats("dd.MM.yyyy","h:mm tt");
            lastArchiveAt=now.AddHours(-143);
            lastArchiveCheckAt=null;
            lastArchiveCheckFailed=false;
            verified.Clear();
            foreach(bool dark in new[]{false,true})
            {
                FluentTheme.Apply(this,dark,false);
                string suffix=$"{(dark ? "dark" : "light")}-dpi{dpi}";
                Navigate("wallets");await navigationTask;
                UpdateStatusSnapshots();RefreshActivityStrip();await Layout();
                var verify=statusButtons["verified"];
                var checkmark=Descendants(verify).OfType<ContentControl>().Single(control=>control.Name=="StatusIcon");
                if(PageTitle.Text!="Wallets"||!PageHeading.IsVisible||PageSubtitle.Text.Length==0||checkmark.IsVisible)
                    throw new InvalidOperationException("P269/P270: wallet heading or verification checkmark is incorrect.");
                double x=activityToggle.TranslatePoint(new Point(),priorityStrip).X;
                double width=activityToggle.ActualWidth;
                bool previousChip=priorityStrip.Children.Contains(activityChip);
                var active=hub.Start("verify_batch");
                try
                {
                    UpdateStatusSnapshots();RefreshActivityStrip();await Layout();
                    if(priorityStrip.Children.Contains(activityChip)!=previousChip||checkmark.IsVisible||Segment("verified").Severity!=StatusSeverity.Running||
                        Math.Abs(activityToggle.ActualWidth-width)>.5||Math.Abs(activityToggle.TranslatePoint(new Point(),priorityStrip).X-x)>.5)
                        throw new InvalidOperationException("P269: Verify all changed the status bar layout.");
                    capture("v59-verify-progress-"+suffix);
                }
                finally{hub.Finish(active,ActivityOutcome.Completed);}
                foreach(var id in records.Keys)verified.Add(id);
                UpdateStatusSnapshots();RefreshActivityStrip();await Layout();
                if(records.Count>0&&!checkmark.IsVisible)throw new InvalidOperationException("P269: full verification does not display its checkmark.");
                verified.Clear();

                OpenStatusSegment("backups");await Layout();
                var clear=Descendants(activityPanel!).OfType<Button>().Single(button=>AutomationProperties.GetName(button)=="Clear all");
                if(clear.IsVisible||Segment("backups").Severity!=StatusSeverity.Warning||
                    Segment("backups").Facts.Single(fact=>fact.Name=="Last create").Value!=FluentTheme.FormatDateTime(lastArchiveAt.Value))
                    throw new InvalidOperationException("P266–P268: Status action visibility, backup age or date format is incorrect.");
                capture("v59-status-"+suffix);
                activityPanel!.SelectTab("activity");await Layout();
                if(!clear.IsVisible)throw new InvalidOperationException("P267: Activity lost the Clear all action.");
                CloseActivityPanel();

                Navigate("address_book");await navigationTask;await Layout();
                var view=addressBookView!;
                if(!PageHeading.IsVisible||PageTitle.Text!="Address book"||view.Networks.TranslatePoint(new Point(),view).X>=view.Search.TranslatePoint(new Point(),view).X)
                    throw new InvalidOperationException("P270: Address book heading or toolbar order is incorrect.");
                capture("v59-address-book-"+suffix);
                Navigate("settings");await navigationTask;await Layout();
                var scroll=(ScrollViewer)ContentHost.Content;
                var reset=Descendants(scroll).OfType<Button>().Single(button=>AutomationProperties.GetName(button)=="Reset application");
                if(!AutoHideScrollbars.GetKeepVisible(scroll))throw new InvalidOperationException("P270: Settings scrollbar disappears when idle.");
                reset.BringIntoView();await Layout();
                if(reset.TranslatePoint(new Point(0,reset.ActualHeight),scroll).Y>scroll.ViewportHeight+1)
                    throw new InvalidOperationException("P270: Reset is still clipped after scrolling.");
                capture("v59-settings-"+suffix);
            }
        }
        finally
        {
            CloseActivityPanel();
            FluentTheme.Apply(this,savedDark,false);
            FluentTheme.SetDateTimeFormats(savedDate,savedTime);
            lastArchiveAt=savedArchive;lastArchiveCheckAt=savedCheck;lastArchiveCheckFailed=savedCheckFailed;
            verified.Clear();foreach(var id in savedVerified)verified.Add(id);
            if(timerRunning)activityTimer.Start();
        }
    }
}
