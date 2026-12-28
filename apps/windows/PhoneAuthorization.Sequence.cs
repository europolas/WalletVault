using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace WalletVault;

public partial class PhoneAuthorization
{
    private WizardFlowPage? sequenceWizard;
    private readonly Button sequenceZoom = new()
    {
        MinWidth = 0, Width = 32, Height = 32, Padding = new Thickness(0),
        HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top
    };
    private bool sequenceEnlarged;
    private double previousOffset;

    // Share the actual QR, actions and file check in both sizes. Switching size
    // must not recreate the request, start a new timer or discard collected parts.
    internal void UseQrSequence(WizardFlowPage wizard, bool recovery)
    {
        sequenceWizard = wizard;
        var stack = (StackPanel)RequestCard.Child;
        stack.Children.Remove(QrButton);
        stack.Children.Remove(FrameCaption);
        var stage = new Grid();
        stack.Children.Insert(stack.Children.IndexOf(Paging), stage);
        QrButton.Visibility = FrameCaption.Visibility = Visibility.Visible;
        QrButton.HorizontalAlignment = HorizontalAlignment.Center;
        QrButton.VerticalAlignment = VerticalAlignment.Center;
        QrButton.MinHeight = QrButton.MinWidth = 0;
        Qr.FillAvailableArea = false;
        Qr.FitWholeModules = true;
        Qr.UseLayoutRounding = Qr.SnapsToDevicePixels = true;
        Qr.HorizontalAlignment = HorizontalAlignment.Center;
        Qr.VerticalAlignment = VerticalAlignment.Center;
        FrameCaption.ClearValue(StyleProperty);
        FrameCaption.Margin = new Thickness(0);
        FrameCaption.FontWeight = FontWeights.SemiBold;
        FrameCaption.VerticalAlignment = VerticalAlignment.Top;
        FrameCaption.HorizontalAlignment = HorizontalAlignment.Left;
        System.Windows.Documents.Typography.SetNumeralAlignment(FrameCaption, FontNumeralAlignment.Tabular);
        sequenceZoom.SetResourceReference(StyleProperty, "TableToolbarButton");
        sequenceZoom.Click += (_, _) => ToggleSequenceZoom();
        stage.Children.Add(QrButton);
        stage.Children.Add(FrameCaption);
        stage.Children.Add(sequenceZoom);
        Paging.HorizontalAlignment = HorizontalAlignment.Center;
        Paging.Margin = new Thickness(0, 4, 0, 0);
        foreach (Button button in Paging.Children)
            button.Margin = new Thickness(button == Previous ? 0 : VerticalBlockPanel.Gap, VerticalBlockPanel.Gap, 0, 0);
        LabelAction(Previous, "Previous", "\uE76B");
        LabelAction(Next, "Next", "\uE76C", after: true);
        LabelAction(RestartQr, "Restart", "\uE72C");
        PauseQr.Visibility = Visibility.Visible;
        PauseQr.ToolTip = "Pause or resume the QR sequence. The session timer keeps running.";
        ShowPlayback(false);
        // Keep the action width stable when the shorter Play label is shown.
        PauseQr.SizeChanged += (_, _) =>
        {
            if (AutomationProperties.GetName(PauseQr) == "Pause" && PauseQr.ActualWidth > 0 && PauseQr.MinWidth == 0)
                PauseQr.MinWidth = Math.Ceiling(PauseQr.ActualWidth);
        };

        ManualImport.Content = null;
        FileReturn.Children.Insert(0, ImportResponse);
        ImportResponse.Margin = new Thickness(0);
        ImportResponse.Content = "Open response file…";
        Instructions.SetResourceReference(StyleProperty, "Caption");
        Instructions.Margin = VerticalBlockPanel.After;
        Instructions.Text = recovery
            ? "Compare the PC identity and each address. Enter recovery words only on the paired phone. Open its .wvresponse file here and compare both codes."
            : "Copy the .wvresponse file from your phone to this PC. Open it and compare the code on both devices.";
        Instructions.Visibility = Visibility.Visible;
        FileCode.Visibility = FileCompared.Visibility = ApprovalActions.Visibility = Visibility.Collapsed;
        // The wizard already owns the scroll viewer for this step.
        ApprovalScroll.Content = null;
        ApprovalPanel.Children.Remove(ApprovalScroll);
        ApprovalPanel.Children.Add(ApprovalContent);
        SetZoomIcon();
        wizard.PageScroll.SizeChanged += ResizeSequence;
        stage.SizeChanged += (_, e) => { if (e.WidthChanged) FitSequence(); };
        Paging.SizeChanged += (_, _) => FitSequence();
        FrameCaption.SizeChanged += (_, _) => FitSequence();
        Qr.DpiChanged += (_, _) => FitSequence();
        Loaded += (_, _) => ResizeSequence(this, null);
        FitSequence();
    }

    private void ResizeSequence(object sender, SizeChangedEventArgs? e)
    {
        FitSequence();
        if (e?.HeightChanged == false) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (sequenceWizard is not { } wizard || sequenceEnlarged || !IsVisible || SelectedResponseFile != null) return;
            FitSequence();
            var scroll = wizard.PageScroll;
            var step = wizard.Steps.Children[wizard.ActiveStep];
            double y = step.TranslatePoint(new Point(), (UIElement)scroll.Content).Y;
            scroll.ScrollToVerticalOffset(Math.Max(0, y - 2));
        });
    }

    internal void FitSequence()
    {
        if (sequenceWizard == null || Qr.Source is not BitmapSource source) return;
        var scroll = sequenceWizard.PageScroll;
        double scale = VisualTreeHelper.GetDpi(Qr).DpiScaleX;
        double height = scroll.ViewportHeight;
        double width = ((Grid)QrButton.Parent).ActualWidth;
        double available = sequenceEnlarged
            ? Math.Min(530, height - 52 - Paging.ActualHeight)
            : Math.Min(314, Math.Max(196, height - 240));
        // At large text sizes put both corner controls above the square.
        double caption = FrameCaption.ActualWidth;
        double sideSpace = Math.Max(caption, sequenceZoom.Width);
        double square = Math.Floor(available * scale / source.PixelWidth) * source.PixelWidth / scale;
        // The card has a 16 DIP inset. In enlarged view a few DIP of
        // that inset can keep a long count clear of the white QR margin.
        double shift = Math.Max(0, sideSpace - (width - square) / 2);
        bool stacked = width > 0 && shift > (sequenceEnlarged ? 6 : 0);
        FrameCaption.Margin = new Thickness(width > 0 && !stacked ? -shift : 0, 0, 0, 0);
        double top = stacked ? Math.Max(32, FrameCaption.DesiredSize.Height) + 12 : 0;
        if (width > 0) available = Math.Min(available, width);
        if (sequenceEnlarged) available -= top;
        double modules = source.PixelWidth;
        double size = Math.Max(1, Math.Floor(available * scale / modules)) * modules / scale;
        QrButton.Margin = new Thickness(0, top, 0, 0);
        Qr.Width = Qr.Height = size;
    }

    private static void LabelAction(Button button, string label, string glyph, bool after = false)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var icon = AssetIcons.Symbol(glyph, 14);
        icon.Margin = after ? new Thickness(8, 0, 0, 0) : new Thickness(0, 0, 8, 0);
        if (!after) row.Children.Add(icon);
        row.Children.Add(new TextBlock { Text = label });
        if (after) row.Children.Add(icon);
        button.Content = row;
        AutomationProperties.SetName(button, label);
    }

    internal void ShowPlayback(bool paused)
    {
        LabelAction(PauseQr, paused ? "Play" : "Pause", paused ? "\uE768" : "\uE769");
        if (sequenceWizard != null && SelectedResponseFile == null && FileStatus.Visibility != Visibility.Visible)
            sequenceWizard.UpdateActive(paused ? "Paused" : "Ready to scan");
    }

    private void SetZoomIcon()
    {
        string label = sequenceEnlarged ? "Back to instructions" : "Enlarge QR code";
        sequenceZoom.ToolTip = QrButton.ToolTip = label;
        AutomationProperties.SetName(sequenceZoom, label);
        AutomationProperties.SetName(QrButton, label);
        sequenceZoom.Content = AssetIcons.Symbol(sequenceEnlarged ? "\uE73F" : "\uE8A3", 16);
    }

    private void ToggleSequenceZoom()
    {
        if (sequenceWizard is not { } wizard) return;
        var scroll = wizard.PageScroll;
        var host = (Panel)scroll.Content;
        sequenceEnlarged = !sequenceEnlarged;
        if (sequenceEnlarged)
        {
            previousOffset = scroll.VerticalOffset;
            AuthorizationColumns.Children.Remove(RequestCard);
            wizard.StepCard.Visibility = Visibility.Collapsed;
            host.Children.Add(RequestCard);
        }
        else
        {
            host.Children.Remove(RequestCard);
            wizard.StepCard.Visibility = Visibility.Visible;
            AuthorizationColumns.Children.Insert(0, RequestCard);
        }
        SetZoomIcon();
        FitSequence();
        sequenceZoom.Focus();
        scroll.ScrollToVerticalOffset(sequenceEnlarged ? 0 : previousOffset);
    }

    internal void EndSequence()
    {
        if (sequenceWizard == null) return;
        if (sequenceEnlarged) ToggleSequenceZoom();
        sequenceWizard.PageScroll.SizeChanged -= ResizeSequence;
        sequenceWizard = null;
    }
}
