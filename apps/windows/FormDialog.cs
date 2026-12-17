using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace WalletVault;

public partial class MainWindow
{
    private Action? closeFormDialog;
    private Action? dismissFormDialog;

    private async Task ShowFormDialog(FrameworkElement content, Control? initialFocus = null, Func<bool>? canClose = null, double? width = null)
    {
        if (closeFormDialog != null || ErrorOverlay.IsVisible || sftpLocked) return;
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var previousFocus = Keyboard.FocusedElement;
        var popout = activityPopout is { IsVisible: true } ? activityPopout : null;
        bool enablePage = AppContent.IsEnabled, enableNav = NavigationPane.IsEnabled;
        bool enableFooter = FooterArea.IsEnabled, enableActivity = ActivityPaneHost.IsEnabled;
        Action? previousCancel = cancelInteraction;
        Action finish = () => completed.TrySetResult();
        closeFormDialog = () => { if (canClose?.Invoke() ?? true) finish(); };
        dismissFormDialog = finish;
        cancelInteraction = finish;
        FormDialogHost.SetCurrentValue(WidthProperty, width ?? (double)FindResource("DialogWidth"));
        FormDialogHost.Content = content;
        FormDialogOverlay.Visibility = Visibility.Visible;
        AppContent.IsEnabled = NavigationPane.IsEnabled = FooterArea.IsEnabled = ActivityPaneHost.IsEnabled = false;
        popout?.Hide();
        UpdateLayout();
        if (initialFocus?.Focus()!=true)
        {
            if(!content.MoveFocus(new TraversalRequest(FocusNavigationDirection.First)))
            {
                content.Focusable=true;
                content.Focus();
            }
        }
        try { await completed.Task; }
        finally
        {
            FormDialogOverlay.Visibility = Visibility.Collapsed;
            FormDialogHost.Content = null;
            AppContent.IsEnabled = enablePage&&!sftpLocked;
            NavigationPane.IsEnabled = enableNav&&!sftpLocked;
            FooterArea.IsEnabled = enableFooter;
            ActivityPaneHost.IsEnabled = enableActivity;
            if (ReferenceEquals(cancelInteraction, finish)) cancelInteraction = previousCancel;
            closeFormDialog = null;
            dismissFormDialog = null;
            if (popout != null && ReferenceEquals(popout, activityPopout) && activityPanelOpen && !ActivityLocked)
                PopOutActivityPanel();
            if (previousFocus is UIElement { IsVisible:true, IsEnabled:true }) Keyboard.Focus(previousFocus);
        }
    }

    private Border FormDialogCard(string title, string description, Panel body, Action close)
    {
        var root = new StackPanel();
        var header = new DockPanel { LastChildFill = true };
        var dismiss = ActionButton("Close", close);
        dismiss.Content = AssetIcons.Glyph("\uE711", 14);
        dismiss.Width = 26;
        dismiss.Height = 26;
        dismiss.MinHeight = dismiss.MinWidth = 0;
        dismiss.Margin = new Thickness(0);
        dismiss.Padding = new Thickness(0);
        dismiss.BorderThickness = new Thickness(0);
        dismiss.Background = Brushes.Transparent;
        ToolTipService.SetToolTip(dismiss, "Close");
        TableDetails.SetCloseTooltipOnClick(dismiss,true);
        ToolTipService.SetInitialShowDelay(dismiss,650);
        ToolTipService.SetShowsToolTipOnKeyboardFocus(dismiss,false);
        DockPanel.SetDock(dismiss, Dock.Right);
        header.Children.Add(dismiss);
        var heading = T(title, "Subtitle");
        heading.FontWeight = FontWeights.SemiBold;
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level1);
        header.Children.Add(heading);
        root.Children.Add(header);
        if (description.Length>0)
        {
            var detail = T(description, "Caption");
            detail.Margin = new(0, 2, 0, VerticalBlockPanel.Gap);
            root.Children.Add(detail);
        }
        else header.Margin = VerticalBlockPanel.After;
        root.Children.Add(body);
        var card = Card(root);
        card.Margin = new Thickness(0);
        if (!SystemParameters.HighContrast)
            card.Effect = new DropShadowEffect { BlurRadius = 28, ShadowDepth = 8, Direction = 270, Opacity = .22 };
        AutomationProperties.SetName(card, title);
        return card;
    }
}
