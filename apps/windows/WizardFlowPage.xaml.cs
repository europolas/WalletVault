using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Path = System.Windows.Shapes.Path;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace WalletVault;

public partial class WizardFlowPage : UserControl
{
    internal enum StepState { Complete, Active, Next, Failed }

    private sealed class StepRow : Grid
    {
        protected override AutomationPeer OnCreateAutomationPeer() => new StepPeer(this);
    }

    private sealed class StepPeer(StepRow owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override string GetClassNameCore() => "WizardStep";
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Group;
    }

    private sealed class Step
    {
        public readonly StepRow Row = new() { Margin = new Thickness(8) };
        public readonly ContentControl Content = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        public readonly Border Dot = new() { CornerRadius = new(12), VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Left };
        public readonly TextBlock Marker = new() { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.SemiBold };
        public readonly TextBlock Heading = new() { Focusable = true, HorizontalAlignment = HorizontalAlignment.Left, TextWrapping = TextWrapping.Wrap };
        public readonly TextBlock Description = new() { TextWrapping = TextWrapping.Wrap };
        public readonly TextBlock Status = new() { TextWrapping = TextWrapping.Wrap, MaxWidth = 135 };
        public readonly Path Spinner = new() { Width = 12, Height = 12, Stretch = Stretch.Uniform, StrokeThickness = 2,
            Data = Geometry.Parse("M 10,1 A 5,5 0 1 0 11,8"), VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0), RenderTransformOrigin = new(.5, .5) };
        public readonly Border Highlight = new() { CornerRadius = new(4) };
    }

    private Step[] steps = [];
    private IReadOnlyList<WizardStep> model = [];
    private int currentIndex = -1;
    internal Button Back => WizardHeader.Back;
    internal TextBlock Title => WizardHeader.Title;
    internal TextBlock Subtitle => WizardHeader.Subtitle;
    internal bool StableSteps { get; private set; }
    internal bool ContainsApproval { get; set; }
    internal bool ExpandOnlyActiveStep { get; set; }
    private bool navigationUnlocked;
    internal event Action? NavigationStateChanged;
    internal bool NavigationUnlocked
    {
        get => navigationUnlocked;
        set { if (navigationUnlocked == value) return; navigationUnlocked = value; NavigationStateChanged?.Invoke(); }
    }
    internal Action? CancelOverride { get; set; }
    internal int PasswordStep { get; set; } = -1;
    internal ScrollViewer? FormOrigin { get; set; }
    internal int ActiveStep => Math.Clamp(currentIndex, 0, FinalStep);
    internal int FinalStep => steps.Length - 1;

    public WizardFlowPage() => InitializeComponent();

    internal const string PcPasswordLabel = "PC password";
    internal const string PcPasswordRejected = "The PC password was not accepted. Check the password and try again.";

    internal static Action BindPcPasswordConfirmation(PasswordBox password, Button confirm, Func<bool>? available = null,
        bool isDefault = true, params PasswordBox[] additionalPasswords)
    {
        confirm.IsDefault = isDefault;
        void Update()
        {
            confirm.IsEnabled = HasPassword(password) && additionalPasswords.All(HasPassword) && (available?.Invoke() ?? true);
        }
        password.PasswordChanged += (_, _) => Update();
        foreach (var additional in additionalPasswords)
            additional.PasswordChanged += (_, _) => Update();
        Update();
        return Update;
    }

    internal static bool HasPassword(PasswordBox password)
    {
        using var entered = password.SecurePassword;
        return entered.Length != 0;
    }

    internal void Configure(string title, string subtitle, string? transport, bool countdown, bool manual, params WizardStep[] entries)
    {
        Title.Text = title;
        Subtitle.Text = subtitle;
        SetTransport(transport, countdown, manual);
        model = entries;
        currentIndex = -1;
        Steps.Children.Clear();
        steps = entries.Select(_ => new Step()).ToArray();
        for (int i = 0; i < steps.Length; i++)
        {
            AddStep(steps[i]);
            SetStep(i, StepState.Next, "Next");
        }
        TrackLastRow();
    }

    // Keep the active form and its validation state when the destination changes.
    internal void ReplaceFollowingSteps(params WizardStep[] following)
    {
        Steps.Children.RemoveRange(1, steps.Length - 1);
        model = [model[0], .. following];
        steps = [steps[0], .. following.Select(_ => new Step())];
        foreach (var step in steps.Skip(1)) AddStep(step);
        TrackLastRow();
        MoveTo(0, "Action needed");
    }

    internal void RevealFinalStep()
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (!IsLoaded || ActiveStep != FinalStep) return;
            UpdateLayout();
            var top = steps[^1].Row.TranslatePoint(new Point(), (UIElement)PageScroll.Content).Y;
            PageScroll.ScrollToVerticalOffset(Math.Max(0, top - 8));
        }, DispatcherPriority.ContextIdle);
    }

    private void TrackLastRow()
    {
        if (steps.LastOrDefault() is {} last)
            last.Row.SizeChanged += (_, _) => Connector.Margin = new Thickness(20, 14, 0, Math.Max(14, last.Row.ActualHeight - 4));
    }

    internal void KeepPinLayout()
    {
        StableSteps = true;
        ActiveControls.Visibility = Visibility.Visible;
        Refresh.IsEnabled = UsbDevices.IsEnabled = false;
        PhoneState.Visibility = Visibility.Collapsed;
    }

    internal void SetPhoneStart(Button start)
    {
        start.Margin = new Thickness(0);
        start.MinWidth = 80;
        PhoneHint.Visibility = Visibility.Visible;
        PhoneState.Visibility = Visibility.Collapsed;
        PhoneAction.Content = start;
        PhoneAction.Visibility = Visibility.Visible;
    }

    internal void SetSessionAction(FrameworkElement? controls)
    {
        if (controls is Button action) action.Margin = new Thickness(0);
        SessionButton.Content = controls as Button;
        SessionButton.Visibility = controls is Button ? Visibility.Visible : Visibility.Collapsed;
        ActiveContent.Content = controls is Button ? null : controls;
        ActiveControls.Visibility = StableSteps || ActiveContent.Content != null ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void SetStepContent(int index, FrameworkElement? content)
    {
        if (StableSteps)
        {
            SetSessionAction(content);
            return;
        }
        // Keep the gap on the body so collapsed or missing content consumes no space.
        if (content != null)
        {
            var margin = content.Margin;
            double inset = content is StackPanel { Orientation: Orientation.Vertical } panel
                ? panel.Children.OfType<FrameworkElement>().FirstOrDefault(child => child.Visibility == Visibility.Visible)?.Margin.Top ?? 0
                : 0;
            content.Margin = new Thickness(margin.Left, Math.Max(0, MainWindow.FormActionGap - inset), margin.Right, margin.Bottom);
        }
        steps[index].Content.Content = content;
    }

    internal Border DetachStepCard()
    {
        ((Panel)StepCard.Parent).Children.Remove(StepCard);
        StepCard.Margin = VerticalBlockPanel.After;
        return StepCard;
    }

    internal UIElement? GetStepContent(int index) =>
        (StableSteps ? SessionButton.Content ?? ActiveContent.Content : steps[index].Content.Content) as UIElement;

    internal void MoveTo(int index, string status, bool spinning = false)
    {
        for (int i = 0; i < steps.Length; i++)
            SetStep(i, i < index ? StepState.Complete : i == index ? StepState.Active : StepState.Next,
                i < index ? "Done" : i == index ? status : "Next", spinning && i == index);
        currentIndex = index;
        ActiveMessage.Visibility = Visibility.Collapsed;
    }

    internal void UpdateActive(string status, bool spinning = false) => SetStep(currentIndex, StepState.Active, status, spinning);
    internal void FailActive(string message)
    {
        SetStep(currentIndex, StepState.Failed, "Failed", description: StableSteps ? null : message);
        if (StableSteps) { ActiveMessage.Text = message; ActiveMessage.Visibility = Visibility.Visible; }
    }

    internal void SetStep(int index, StepState state, string status, bool spinning = false, string? heading = null, string? description = null)
    {
        if (index < 0 || index >= steps.Length) return;
        var step = steps[index];
        var title = string.IsNullOrWhiteSpace(heading) ? model[index].Title : heading;
        var subtitle = string.IsNullOrWhiteSpace(description) ? model[index].Description : description;
        bool expanded = !ExpandOnlyActiveStep || state is StepState.Active or StepState.Failed;
        step.Content.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(step.Row, $"Step {index + 1} of {steps.Length}: {title}, {status}");
        AutomationProperties.SetName(step.Heading, AutomationProperties.GetName(step.Row));
        SetStep(step, index + 1, state, title, subtitle, status, spinning);
        if (state == StepState.Active && currentIndex != index)
        {
            currentIndex = index;
            if (!StableSteps)
                Dispatcher.InvokeAsync(() => { if (IsLoaded && currentIndex == index && !step.Row.IsKeyboardFocusWithin) step.Heading.Focus(); }, DispatcherPriority.Loaded);
        }
    }

    internal void HideCountdown()
    {
        if (StableSteps) WizardHeader.Countdown.Text = "—";
        else WizardHeader.Session.Visibility = Visibility.Collapsed;
    }

    internal void SetTransport(string? transport, bool countdown, bool manual)
    {
        WizardHeader.SetTransport(transport, countdown);
        PhoneCard.Visibility = transport == "USB files" ? Visibility.Visible : Visibility.Collapsed;
        ManualCard.Visibility = manual ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void SetCountdown(long remainingMilliseconds) => WizardHeader.SetCountdown(remainingMilliseconds);

    private void AddStep(Step step)
    {
        step.Row.ColumnDefinitions.Add(new() { Width = new GridLength(36) });
        step.Row.ColumnDefinitions.Add(new());
        step.Row.ColumnDefinitions.Add(new() { Width = StableSteps ? new GridLength(154) : GridLength.Auto });
        step.Row.RowDefinitions.Add(new() { Height = GridLength.Auto });
        step.Row.RowDefinitions.Add(new() { Height = GridLength.Auto });
        step.Marker.SetResourceReference(TextBlock.FontSizeProperty, "CaptionFontSize");
        step.Dot.Child = step.Marker;
        step.Dot.Margin = new Thickness(2, 0, 0, 0);
        step.Row.Children.Add(step.Dot);

        var text = new StackPanel();
        step.Description.Margin = new Thickness(0, 4, 0, 0);
        step.Description.SetResourceReference(StyleProperty, "Caption");
        step.Status.SetResourceReference(StyleProperty, "Caption");
        text.Children.Add(step.Heading);
        text.Children.Add(step.Description);
        Grid.SetColumn(text, 1);
        step.Row.Children.Add(text);

        var status = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(8, 2, 0, 0) };
        step.Spinner.SetResourceReference(Shape.StrokeProperty, "AccentBrush");
        status.Children.Add(step.Spinner);
        status.Children.Add(step.Status);
        Grid.SetColumn(status, 2);
        step.Row.Children.Add(status);
        AutomationProperties.SetLiveSetting(step.Status, AutomationLiveSetting.Polite);
        Grid.SetRow(step.Content, 1);
        Grid.SetColumn(step.Content, 1);
        Grid.SetColumnSpan(step.Content, 2);
        step.Row.Children.Add(step.Content);
        var layer = new Grid();
        layer.Children.Add(step.Highlight);
        layer.Children.Add(step.Row);
        Steps.Children.Add(layer);
    }

    private void SetStep(Step step, int index, StepState state, string heading, string description, string status, bool spinning = false)
    {
        string accent = state switch { StepState.Complete => "SuccessBrush", StepState.Active => "AccentBrush", StepState.Failed => "ErrorBrush", _ => "SecondaryTextBrush" };
        step.Highlight.SetResourceReference(Border.BackgroundProperty, state is StepState.Active or StepState.Failed ? "SelectedBrush" : "CardBrush");
        step.Highlight.Visibility = state is StepState.Active or StepState.Failed ? Visibility.Visible : Visibility.Hidden;
        step.Dot.Width = step.Dot.Height = state == StepState.Complete ? 20 : 24;
        step.Dot.Margin = state == StepState.Complete ? new Thickness(2) : new Thickness(0);
        step.Dot.BorderThickness = state == StepState.Next ? new Thickness(1) : new Thickness(0);
        step.Dot.SetResourceReference(Border.BackgroundProperty, state == StepState.Next ? "CardBrush" : accent);
        step.Dot.SetResourceReference(Border.BorderBrushProperty, "StrokeBrush");
        step.Marker.SetResourceReference(TextBlock.ForegroundProperty, state == StepState.Next ? "SecondaryTextBrush" : "OnAccentBrush");
        if (state == StepState.Complete)
            step.Marker.SetResourceReference(TextBlock.FontFamilyProperty, "SymbolThemeFontFamily");
        else
            step.Marker.ClearValue(TextBlock.FontFamilyProperty);
        step.Marker.Text = state switch { StepState.Complete => "\uE73E", StepState.Failed => "×", _ => index.ToString(System.Globalization.CultureInfo.InvariantCulture) };
        step.Heading.Text = heading;
        step.Heading.FontWeight = state == StepState.Next ? FontWeights.Normal : FontWeights.SemiBold;
        step.Heading.SetResourceReference(TextBlock.ForegroundProperty, state == StepState.Next ? "SecondaryTextBrush" : "TextBrush");
        step.Description.Text = description;
        if (StableSteps)
        {
            step.Status.TextWrapping = TextWrapping.NoWrap;
            step.Status.TextTrimming = TextTrimming.CharacterEllipsis;
            step.Status.ToolTip = status;
        }
        bool statusChanged = step.Status.Text != status;
        step.Status.Text = status;
        AutomationProperties.SetItemStatus(step.Row, status);
        AutomationProperties.SetLiveSetting(step.Row, AutomationLiveSetting.Polite);
        if (statusChanged && UIElementAutomationPeer.FromElement(step.Row) is {} peer)
            peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        step.Status.SetResourceReference(TextBlock.ForegroundProperty, accent);
        step.Spinner.Visibility = spinning ? Visibility.Visible : StableSteps ? Visibility.Hidden : Visibility.Collapsed;
        if (spinning && SystemParameters.ClientAreaAnimation)
        {
            var rotation = new RotateTransform();
            step.Spinner.RenderTransform = rotation;
            rotation.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(875)) { RepeatBehavior = RepeatBehavior.Forever });
        }
        else step.Spinner.RenderTransform = Transform.Identity;
    }

}

internal sealed record WizardStep(string Title, string Description);
