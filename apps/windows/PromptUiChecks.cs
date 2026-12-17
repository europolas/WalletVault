using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;

namespace WalletVault;

public partial class MainWindow
{
    private async Task CheckStandardPrompts(int dpi, Action<string> capture, Func<FrameworkElement, Int32Rect> bounds)
    {
        Navigate("wallets");
        await navigationTask;
        int width = (int)Math.Round((double)FindResource("DialogWidth") * dpi / 96d);
        int shortHeight = 0;
        foreach (var prompt in new (string Title, string Message, PromptKind Kind, string? Capture)[]
        {
            ("Payment cancelled", "Nothing was sent.", PromptKind.Information, "payment-cancelled"),
            ("Payment was not approved", "USB approval on the phone was interrupted. Reconnect your phone in File transfer mode, then select Retry approval. The original request expires at its original deadline.", PromptKind.Error, "usb-interrupted"),
            ("Payment sent", "Open Transactions to follow confirmation.", PromptKind.Success, null),
            ("Recovery saved", string.Join("\n\n", Enumerable.Repeat("Restart WalletVault to finish loading the restored profile.", 32)), PromptKind.Warning, null)
        })
        {
            var showing = ShowErrorPrompt(prompt.Title, prompt.Message, kind: prompt.Kind);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ContextIdle);
            var card = bounds(ErrorPromptCard);
            var ok = bounds(ErrorPromptOk);
            if (!ErrorOverlay.IsVisible || card.Width != width || ok.Y + ok.Height > card.Y + card.Height
                || PromptMessageScroll.ActualHeight > 240.5 || Math.Abs(2 * card.X + card.Width - bounds(ErrorOverlay).Width) > 2)
                throw new InvalidOperationException($"Standard prompt geometry is invalid at {dpi} DPI for {prompt.Title}.");
            if (prompt.Kind == PromptKind.Information) shortHeight = card.Height;
            if ((prompt.Kind is PromptKind.Error or PromptKind.Warning) && card.Height <= shortHeight)
                throw new InvalidOperationException($"Long prompt did not grow vertically at {dpi} DPI.");
            if (prompt.Kind == PromptKind.Warning && PromptMessageScroll.ScrollableHeight <= 0)
                throw new InvalidOperationException("Long prompt has no message scrolling.");
            if (prompt.Capture is { } name && dpi is 96 or 168)
                capture($"p175-dpi{dpi}-{name}");
            ErrorPromptOk.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await showing;
        }
    }

    private async Task CheckClearActivityConfirmation(Action<string> capture)
    {
        async Task Layout() => await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ContextIdle);
        var hub = activityHub!;
        var running = hub.Start("operation");
        var done = hub.Start("operation");
        hub.Finish(done, ActivityOutcome.Completed);
        var panel = activityPanel!;
        ShowActivityPanel("Activity");
        await Layout();
        var clear = Descendants(panel).OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Clear all");
        void Open() => clear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        bool DoneWasCleared() => hub.Items.Single(item => item.Id == done).Cleared;
        Open();
        await Layout();
        if (!ErrorOverlay.IsVisible || ActivityPaneHost.IsEnabled || FooterArea.IsEnabled || DoneWasCleared()
            || ErrorPromptOk.Content as string != "Clear" || !ErrorPromptCancel.IsVisible
            || Math.Abs(ErrorPromptCard.ActualWidth - (double)FindResource("DialogWidth")) > .5)
            throw new InvalidOperationException("Clear Activity did not wait for confirmation in the standard modal.");
        capture("p175-clear-activity");
        ErrorPromptCancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Layout();
        if (DoneWasCleared() || ErrorOverlay.IsVisible || !ActivityPaneHost.IsEnabled)
            throw new InvalidOperationException("Cancelling Clear Activity changed the list or drawer state.");

        PopOutActivityPanel();
        await Layout();
        if (activityPopout is not { IsVisible: true } popout)
            throw new InvalidOperationException("Activity pop-out was not available for the confirmation test.");
        int logs = hub.Logs.Count;
        Open();
        await Layout();
        if (popout.IsVisible || !ErrorOverlay.IsVisible || DoneWasCleared())
            throw new InvalidOperationException("Activity pop-out was not suspended behind the confirmation.");
        ErrorPromptOk.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Layout();
        if (!DoneWasCleared() || hub.Items.Single(item => item.Id == running).Cleared ||
            hub.Logs.Count != logs || !ActivityPopoutHasContent(popout))
            throw new InvalidOperationException("Clear Activity did not retain the running entry and logs or restore its pop-out.");
        hub.Finish(running, ActivityOutcome.Cancelled);
        CloseActivityPanel();
    }
}
