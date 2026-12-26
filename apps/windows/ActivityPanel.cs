using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace WalletVault;

internal sealed class ActivityPanel : UserControl, IDisposable
{
    private readonly ActivityHub hub;
    private readonly ObservableCollection<StatusSegment> segments;
    private readonly Action<string> navigate;
    private readonly Grid shell = new(), pages = new();
    private readonly StackPanel activityStack = new();
    private readonly AccessibleComboBox activityFilter = new()
    {
        DisplayMemberPath = nameof(FilterChoice.Label), SelectedValuePath = nameof(FilterChoice.Key),
        IsSynchronizedWithCurrentItem = false, MinWidth = 0
    };
    private Grid logActions = null!;
    private readonly ScrollViewer activityScroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    private readonly ScrollViewer statusScroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    private readonly Grid statusCards = new();
    private readonly Grid activityPage = new(), statusPage = new(), logPage = new();
    private readonly TextBox activitySearch = new(), logSearch = new();
    private readonly AccessibleComboBox logLevel = new();
    private readonly AccessibleComboBox logSource = new();
    private Grid logFilters = null!;
    private readonly CheckBox mask = new() { Content = "Mask addresses & txids", IsChecked = true };
    private readonly ListView logList = new();
    private readonly TextBlock footer = new(), statusUpdated = new();
    private readonly Button pin, popOut, clearAll;
    private readonly TextBlock panelTitle;
    private readonly Border shortcutHint;
    private readonly Button exportAll;
    private Button logExport = null!, logCopy = null!;
    private Button statusCopy = null!;
    private readonly Dictionary<string, Button> tabs = [];
    private readonly Dictionary<string, TextBlock> counts = [];
    private readonly Dictionary<string, Border> tabRules = [];
    private sealed class FilterChoice(string key, string caption) : INotifyPropertyChanged
    {
        public string Key => key;
        private int? count;
        public string Label => count.HasValue ? $"{caption} {count}" : caption;
        public override string ToString() => Label;
        public event PropertyChangedEventHandler? PropertyChanged;
        internal void SetCount(int value)
        {
            if (count == value) return;
            count = value;
            PropertyChanged?.Invoke(this, new(nameof(Label)));
        }
    }

    private readonly FilterChoice runningFilter = new("running", "Running");
    private readonly FilterChoice failedFilter = new("failed", "Failed");
    private readonly FilterChoice warningFilter = new("warnings", "Warnings");
    private readonly Dictionary<Guid, ActivityCard> cards = [];
    private readonly Dictionary<string, FrameworkElement> statusControls = [];
    private readonly Dictionary<string, string> statusStamps = [];
    private readonly Dictionary<string, TextBlock> groupHeaders = [];
    private readonly List<(WeakReference<TextBlock> Text, double Size)> textSizes = [];
    private readonly HashSet<Guid> expanded = [];
    private readonly DispatcherTimer tick = new() { Interval = TimeSpan.FromSeconds(1) };
    private string tab = "activity", filter = "all", source = "all";
    private bool locked, canPin = true, refreshing, refreshQueued, scrollRestoreQueued, disposed;
    private string logStamp = "";
    private string logColumnsStamp = "";
    private double PanelWidth => ActualWidth > 0 ? ActualWidth : Preferences.Width;
    internal ActivityPanelPreferences Preferences { get; }
    internal event Action<bool>? CloseRequested;
    internal event EventHandler? PinRequested;
    internal event EventHandler? PopOutRequested;
    internal void SetPopoutMode(bool poppedOut)
    {
        var name = poppedOut ? "Dock back" : "Pop out panel";
        popOut.ToolTip = name;
        AutomationProperties.SetName(popOut, name);
        popOut.Content = HeaderGlyph(poppedOut ? "\uE72B" : "\uE8A7");
    }
    internal event Action<Guid, string>? ContextActionRequested;
    internal bool Locked { get => locked; set { if (locked == value) return; locked = value; if (locked) { activitySearch.Clear(); logSearch.Clear(); expanded.Clear(); } Refresh(); } }
    internal bool CanPin => canPin;
    internal void UpdatePin(bool enabled, bool pinned)
    {
        canPin = enabled;
        var name = pinned ? "Unpin panel" : "Pin panel";
        if (AutomationProperties.GetName(pin) != name)
            pin.Content = HeaderGlyph(pinned ? "\uE77A" : "\uE718");
        pin.IsEnabled = enabled;
        pin.ToolTip = enabled ? name : "Docking needs a window at least 1200 DIP wide and 560 DIP of working space.";
        AutomationProperties.SetName(pin, name);
        AutomationProperties.SetItemStatus(pin, pinned ? "Pinned" : "Unpinned");
    }

    internal ActivityPanel(ActivityHub hub, ObservableCollection<StatusSegment> segments, Action<string> navigate, Func<Task> confirmClear)
    {
        this.hub = hub; this.segments = segments; this.navigate = navigate;
        Preferences = ActivityPanelPreferences.Load(); filter = Preferences.ActivityFilter; source = Preferences.LogSource; mask.IsChecked = Preferences.MaskAddresses;
        MinWidth = 420; Focusable = true;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        UseLayoutRounding = true;
        SetResourceReference(FontSizeProperty, "BodyFontSize");
        SetResourceReference(ForegroundProperty, "TextBrush");
        AutomationProperties.SetName(this, "Activity and status panel");
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.Continue);
        var surface = Box(shell, 8, "ControlBrush", "StrokeBrush", 1);
        surface.Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 20, ShadowDepth = 5, Opacity = .14 };
        Content = surface;
        shell.RowDefinitions.Add(new() { Height = GridLength.Auto });
        shell.RowDefinitions.Add(new() { Height = GridLength.Auto });
        shell.RowDefinitions.Add(new());
        shell.RowDefinitions.Add(new() { Height = GridLength.Auto });

        var heading = new Grid { Margin = new(16, 10, 12, 4) };
        heading.ColumnDefinitions.Add(new()); heading.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var title = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var pulse = AssetIcons.Glyph("\uE9D9",12);
        pulse.Margin = new(0,0,10,0);
        pulse.SetResourceReference(TextBlock.ForegroundProperty,"AccentBrush");
        title.Children.Add(pulse);
        title.Children.Add(panelTitle = Text("Activity & status", 16, true));
        var shortcut = shortcutHint = Box(Text("Ctrl+L", 11, mono: true), 3, "ControlBrush", "StrokeBrush", 1); shortcut.Padding = new(4, 0, 4, 0); shortcut.Margin = new(12, 0, 0, 0); shortcut.VerticalAlignment = VerticalAlignment.Center; title.Children.Add(shortcut);
        panelTitle.ToolTip = "Activity & status · Ctrl+L"; AutomationProperties.SetHelpText(this, "Open or close with Ctrl+L. F6 moves between the main area, status bar and panel.");
        heading.Children.Add(title);
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        pin = IconButton("\uE718", "Pin panel", () => PinRequested?.Invoke(this, EventArgs.Empty));
        ToolTipService.SetShowOnDisabled(pin, true);
        popOut = IconButton("\uE8A7", "Pop out panel", () => PopOutRequested?.Invoke(this, EventArgs.Empty));
        actions.Children.Add(pin); actions.Children.Add(popOut); actions.Children.Add(IconButton("\uE711", "Close Activity panel", () => CloseRequested?.Invoke(false)));
        Grid.SetColumn(actions, 1); heading.Children.Add(actions); shell.Children.Add(heading);

        var tabStrip = new StackPanel { Orientation = Orientation.Horizontal, Margin = new(16, 0, 16, 0) };
        foreach (var pair in new[] { ("activity", "Activity"), ("status", "Status"), ("log", "Log") })
        {
            var stack = new StackPanel { Margin = new(0, 0, 8, 0) }; var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(Text(pair.Item2, 14));
            var count = Text("0", 11); counts[pair.Item1] = count;
            var badge = Box(count, 9, "HoverBrush"); badge.Padding = new(6, 0, 6, 0); badge.Margin = new(6, 0, 0, 0); row.Children.Add(badge);
            var button = Button(row, () => SelectTab(pair.Item1), "Open " + pair.Item2 + " tab"); button.Padding = new(5, 7, 5, 9); button.BorderThickness = new(0); button.Background = Brushes.Transparent;
            tabs[pair.Item1] = button; stack.Children.Add(button);
            var rule = new Border { Height = 2, CornerRadius = new(1) }; rule.SetResourceReference(Border.BackgroundProperty, "AccentBrush"); tabRules[pair.Item1] = rule; stack.Children.Add(rule); tabStrip.Children.Add(stack);
        }
        var tabBorder = Box(tabStrip, 0, null, "StrokeBrush", 0); tabBorder.BorderThickness = new(0, 0, 0, 1); Grid.SetRow(tabBorder, 1); shell.Children.Add(tabBorder);
        Grid.SetRow(pages, 2); shell.Children.Add(pages);
        pages.ClipToBounds = true;

        BuildActivityPage(); BuildStatusPage(); BuildLogPage();
        pages.Children.Add(activityPage); pages.Children.Add(statusPage); pages.Children.Add(logPage);
        var footerGrid = new StackPanel { Margin = new(16, 8, 16, 8) };
        footer.TextWrapping = TextWrapping.Wrap;
        footer.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush"); footer.FontSize = 12;
        footerGrid.Children.Add(footer);
        var footerActions = new DockPanel { LastChildFill = false, Margin = new(0, 6, 0, 0) };
        clearAll = Button("Clear all", async () => await confirmClear(), "Clear all");
        clearAll.ToolTip = "Clear all finished Activity entries, including errors and warnings. Running operations and the diagnostic log are kept.";
        AutomationProperties.SetHelpText(clearAll, clearAll.ToolTip.ToString());
        DockPanel.SetDock(clearAll, Dock.Left); footerActions.Children.Add(clearAll);
        exportAll = Button(ButtonLabel("\uE896","Export redacted…"), Export, "Export redacted Activity log");
        DockPanel.SetDock(exportAll, Dock.Right); footerActions.Children.Add(exportAll);
        footerGrid.Children.Add(footerActions);
        var footerBorder = Box(footerGrid, 0, null, "StrokeBrush", 0); footerBorder.BorderThickness = new(0, 1, 0, 0); Grid.SetRow(footerBorder, 3); shell.Children.Add(footerBorder);
        hub.Changed += Changed; segments.CollectionChanged += SegmentsChanged;
        foreach (var segment in segments) segment.PropertyChanged += SegmentChanged;
        SizeChanged += (_, _) => Refresh();
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { if (!CloseOpenFilter()) CloseRequested?.Invoke(true); e.Handled = true; } };
        tick.Tick += (_, _) => { if (IsVisible && !disposed) Refresh(); };
        Loaded += (_, _) => { tick.Start(); Refresh(); };
        Unloaded += (_, _) => tick.Stop();
        SelectTab(Preferences.Tab, save: false);
    }

    private TextBlock Text(string value, double size = 14, bool bold = false, bool mono = false)
    {
        var text = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, FontSize = size * TextScale.Factor, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, VerticalAlignment = VerticalAlignment.Center };
        textSizes.Add((new(text), size));
        text.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        if (mono) text.FontFamily = new FontFamily("Consolas");
        return text;
    }
    private static Border Box(UIElement? content, double radius, string? background = null, string? stroke = null, double border = 0)
    {
        var box = new Border { Child = content, CornerRadius = new(radius), BorderThickness = new(border) };
        if (background != null) box.SetResourceReference(Border.BackgroundProperty, background);
        if (stroke != null) box.SetResourceReference(Border.BorderBrushProperty, stroke);
        return box;
    }
    private Button Button(object content, Action action, string? name = null)
    {
        var button = new Button { Content = content, MinWidth = 0, HorizontalContentAlignment = HorizontalAlignment.Center };
        button.SetResourceReference(StyleProperty, "ActionSecondary");
        if (name != null) AutomationProperties.SetName(button, name);
        button.Click += (_, _) =>
        {
            try { action(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.ExternalException)
            {
                var id = hub.Start("operation");
                hub.Finish(id, ActivityOutcome.Failed, ActivityError.FromCode(e is System.Runtime.InteropServices.ExternalException ? "CLIPBOARD_UNAVAILABLE" : "FILE_WRITE_FAILED"));
                FocusOperation(id);
            }
        };
        return button;
    }
    private Button IconButton(string glyph, string name, Action action)
    {
        var button = Button(HeaderGlyph(glyph), action, name);
        button.SetResourceReference(StyleProperty, "ActivityHeaderIcon");
        button.ToolTip = name;
        return button;
    }
    private static TextBlock HeaderGlyph(string glyph)
    {
        var icon = AssetIcons.Glyph(glyph, 14);
        icon.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        return icon;
    }

    private StackPanel ButtonLabel(string glyph, string label)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        var icon = AssetIcons.Symbol(glyph, 13); icon.Margin = new(0, 0, 6, 0); row.Children.Add(icon); row.Children.Add(new TextBlock { Text=label, VerticalAlignment=VerticalAlignment.Center }); return row;
    }
    private void MaskToggleStyle()
    {
        // The selected reference uses a switch. Retain CheckBox keyboard and
        // UIA Toggle behaviour; only this control receives the local template.
        var row = new FrameworkElementFactory(typeof(DockPanel)); row.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        var track = new FrameworkElementFactory(typeof(Border), "Track"); track.SetValue(WidthProperty, 26d); track.SetValue(HeightProperty, 16d); track.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center); track.SetValue(Border.CornerRadiusProperty, new CornerRadius(8)); track.SetResourceReference(Border.BackgroundProperty, "StrokeBrush"); track.SetResourceReference(Border.BorderBrushProperty, "SecondaryTextBrush"); track.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        var thumb = new FrameworkElementFactory(typeof(Border), "Thumb"); thumb.SetValue(WidthProperty, 12d); thumb.SetValue(HeightProperty, 12d); thumb.SetValue(Border.CornerRadiusProperty, new CornerRadius(6)); thumb.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Left); thumb.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center); thumb.SetValue(MarginProperty, new Thickness(1, 0, 1, 0)); thumb.SetResourceReference(Border.BackgroundProperty, "SecondaryTextBrush"); track.AppendChild(thumb); row.AppendChild(track);
        var content = new FrameworkElementFactory(typeof(ContentPresenter)); content.SetValue(ContentPresenter.ContentProperty, new TemplateBindingExtension(ContentProperty)); content.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center); content.SetValue(MarginProperty, new Thickness(6, 0, 0, 0)); row.AppendChild(content);
        var template = new ControlTemplate(typeof(CheckBox)) { VisualTree = row };
        var on = new Trigger { Property = ToggleButton.IsCheckedProperty, Value = true }; on.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("AccentBrush"), "Track")); on.Setters.Add(new Setter(Border.BorderBrushProperty, new DynamicResourceExtension("AccentBrush"), "Track")); on.Setters.Add(new Setter(HorizontalAlignmentProperty, HorizontalAlignment.Right, "Thumb")); on.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("OnAccentBrush"), "Thumb")); template.Triggers.Add(on);
        var focus = new Trigger { Property = IsKeyboardFocusedProperty, Value = true }; focus.Setters.Add(new Setter(Border.BorderThicknessProperty, new Thickness(2), "Track")); template.Triggers.Add(focus);
        var disabled = new Trigger { Property = IsEnabledProperty, Value = false }; disabled.Setters.Add(new Setter(OpacityProperty, .45)); template.Triggers.Add(disabled);
        mask.Template = template; AutomationProperties.SetName(mask, "Mask addresses and transaction IDs");
    }
    private Brush StateBrush(ActivityOutcome state) => Resource(state switch { ActivityOutcome.Running => "AccentBrush", ActivityOutcome.Completed => "SuccessBrush", ActivityOutcome.Failed => "ErrorBrush", ActivityOutcome.Warning => "WarningBrush", _ => "SecondaryTextBrush" });
    private Brush Resource(string key) => TryFindResource(key) as Brush ?? SystemColors.WindowTextBrush;
    private Brush Tint(string key, byte alpha)
    {
        if (SystemParameters.HighContrast) return SystemColors.WindowBrush;
        return Resource(key) is SolidColorBrush brush ? new SolidColorBrush(Color.FromArgb(alpha, brush.Color.R, brush.Color.G, brush.Color.B)) : Brushes.Transparent;
    }
    private static string Symbol(ActivityOutcome state) => state switch { ActivityOutcome.Running => "◌", ActivityOutcome.Completed => "✓", ActivityOutcome.Failed => "×", ActivityOutcome.Warning => "!", ActivityOutcome.Cancelled => "−", _ => "i" };
    private static string DurationText(TimeSpan time) => time.TotalHours >= 1 ? $"{(int)time.TotalHours} h {time.Minutes:00} m" : time.TotalMinutes >= 1 ? $"{(int)time.TotalMinutes} m {time.Seconds:00} s" : $"{time.TotalSeconds:0.#} s";
    private static string StepDurationText(TimeSpan time) => time.TotalMilliseconds < 1000 ? $"{time.TotalMilliseconds:0} ms" : DurationText(time);
    private static string DisplaySubject(ActivityItem item)
    {
        string value = item.Subject;
        if (item.Reference?.Kind == "wallet")
        {
            int separator = value.LastIndexOf(" · ", StringComparison.Ordinal);
            if (separator < 0) return "";
            string address = value[(separator + 3)..];
            string abbreviated = address[..(address.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? 6 : 4)] + "…" + address[^4..];
            string label = ActivityRedaction.MaskPersonal(value[..separator].Replace(address, abbreviated, StringComparison.OrdinalIgnoreCase));
            return (item.Payment is {} payment ? payment.Asset + " " + payment.Amount + " · " : "") + label + " · " + abbreviated;
        }
        if (item.Reference?.Kind != "file") return value;
        foreach (var folder in new[] { (Environment.SpecialFolder.LocalApplicationData, "%LOCALAPPDATA%"), (Environment.SpecialFolder.ApplicationData, "%APPDATA%"), (Environment.SpecialFolder.UserProfile, "%USERPROFILE%") })
        {
            string prefix = Environment.GetFolderPath(folder.Item1).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (prefix.Length == 0) continue;
            if (string.Equals(value, prefix, StringComparison.OrdinalIgnoreCase)) return folder.Item2;
            if (value.StartsWith(prefix + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || value.StartsWith(prefix + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return folder.Item2 + value[prefix.Length..];
        }
        return value;
    }

    private void BuildActivityPage()
    {
        activityPage.RowDefinitions.Add(new() { Height = GridLength.Auto }); activityPage.RowDefinitions.Add(new());
        var tools = new Grid { Margin = new(16, 9, 16, 9) }; tools.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); tools.ColumnDefinitions.Add(new());
        activityFilter.SetResourceReference(WidthProperty, "TableFilterWidth");
        activityFilter.SetResourceReference(MarginProperty, "TableControlGap");
        AutomationProperties.SetName(activityFilter, "Activity filters");
        activityFilter.ItemsSource = new FilterChoice[] { new("all", "All"), runningFilter, failedFilter, warningFilter, new("completed", "Completed") };
        activityFilter.SelectedValue = filter;
        activityFilter.SelectionChanged += (_, _) =>
        {
            if (activityFilter.SelectedValue is not string key || key == filter) return;
            filter = Preferences.ActivityFilter = key;
            Preferences.Save();
            Refresh();
        };
        tools.Children.Add(activityFilter);
        activitySearch.MinWidth = 70;
        activitySearch.ToolTip = "Filter activity";
        AutomationProperties.SetName(activitySearch, "Filter activity");
        activitySearch.TextChanged += (_, _) => Refresh(); var search = Search(activitySearch, "Filter activity…"); Grid.SetColumn(search, 1); tools.Children.Add(search);
        var toolBorder = Box(tools, 0, null, "StrokeBrush", 0); toolBorder.BorderThickness = new(0, 0, 0, 1); activityPage.Children.Add(toolBorder);
        activityScroll.Content = activityStack; Grid.SetRow(activityScroll, 1); activityPage.Children.Add(activityScroll);
    }
    private void BuildStatusPage()
    {
        statusPage.RowDefinitions.Add(new() { Height = GridLength.Auto }); statusPage.RowDefinitions.Add(new());
        var tools = new Grid { Margin = new(16, 10, 16, VerticalBlockPanel.Gap) }; tools.ColumnDefinitions.Add(new()); tools.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); tools.RowDefinitions.Add(new() { Height = GridLength.Auto }); tools.RowDefinitions.Add(new() { Height = GridLength.Auto });
        statusUpdated.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush"); statusUpdated.FontSize = 12 * TextScale.Factor; statusUpdated.VerticalAlignment = VerticalAlignment.Center; tools.Children.Add(statusUpdated);
        var copy = statusCopy = Button(ButtonLabel("\uE8C8", "Copy status (redacted)"), CopyStatus, "Copy status redacted"); Grid.SetColumn(copy, 1); tools.Children.Add(copy);
        statusPage.Children.Add(tools); statusCards.Margin = new(16, 0, 16, 16); statusScroll.Content = statusCards; Grid.SetRow(statusScroll, 1); statusPage.Children.Add(statusScroll);
    }
    private void BuildLogPage()
    {
        logPage.RowDefinitions.Add(new() { Height = GridLength.Auto }); logPage.RowDefinitions.Add(new() { Height = GridLength.Auto }); logPage.RowDefinitions.Add(new());
        var filters = logFilters = new Grid { Margin = new(16, 9, 16, VerticalBlockPanel.Gap) };
        filters.ColumnDefinitions.Add(new());
        filters.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        filters.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        filters.RowDefinitions.Add(new() { Height = GridLength.Auto });
        filters.RowDefinitions.Add(new() { Height = GridLength.Auto });
        logSearch.MinWidth = 70;
        AutomationProperties.SetName(logSearch, "Search log");
        filters.Children.Add(Search(logSearch, "Search log…"));

        logLevel.ItemsSource = new[] { "DEBUG", "INFO", "WARN", "ERROR" }.Select(level => "Level: " + level).ToArray();
        logLevel.SelectedItem = "Level: " + Preferences.MinimumLogLevel;
        logLevel.Margin = new(8, 0, 0, 0);
        AutomationProperties.SetName(logLevel, "Minimum log level");
        Grid.SetColumn(logLevel, 1); filters.Children.Add(logLevel);
        logSource.ItemsSource = new[] { "All sources", "App", "CLI", "TPM", "Monerod", "SFTP", "RPC", "Phone", "Transactions" };
        logSource.SelectedItem = ((IEnumerable<string>)logSource.ItemsSource).FirstOrDefault(name =>
            name.Equals(source, StringComparison.OrdinalIgnoreCase)) ?? "All sources";
        AutomationProperties.SetName(logSource, "Log source");
        logSource.SelectionChanged += (_, _) =>
        {
            source = (logSource.SelectedItem as string) is { } selected && selected != "All sources" ? selected.ToLowerInvariant() : "all";
            Preferences.LogSource = source; Preferences.Save(); RefreshLogs();
        };
        filters.Children.Add(logSource);
        logPage.Children.Add(filters);

        var actions = logActions = new Grid { Margin = new(16, 0, 16, VerticalBlockPanel.Gap) };
        actions.RowDefinitions.Add(new());
        actions.RowDefinitions.Add(new() { Height = GridLength.Auto });
        actions.ColumnDefinitions.Add(new());
        actions.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        actions.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var maskText = Text("Mask addresses & txids", 12);
        maskText.TextWrapping = TextWrapping.Wrap;
        mask.Content = maskText;
        mask.Margin = new(0, 0, 8, 0);
        mask.VerticalContentAlignment = VerticalAlignment.Center;
        MaskToggleStyle(); actions.Children.Add(mask);
        logCopy = Button(ButtonLabel("\uE8C8", "Copy"), CopyLogs, "Copy selected redacted log entries");
        logCopy.Margin = new(0, 0, 8, 0); Grid.SetColumn(logCopy, 1); actions.Children.Add(logCopy);
        logExport = Button(ButtonLabel("\uE896", "Export redacted…"), Export, "Export redacted log");
        Grid.SetColumn(logExport, 2); actions.Children.Add(logExport);
        Grid.SetRow(actions, 1); logPage.Children.Add(actions);
        logLevel.SelectionChanged += (_, _) => { Preferences.MinimumLogLevel = (logLevel.SelectedItem as string)?[7..] ?? "INFO"; Preferences.Save(); RefreshLogs(); };
        logSearch.TextChanged += (_, _) => RefreshLogs();
        void MaskChanged() { Preferences.MaskAddresses = mask.IsChecked == true; Preferences.Save(); RefreshLogs(); }
        mask.Checked += (_, _) => MaskChanged(); mask.Unchecked += (_, _) => MaskChanged();
        logList.BorderThickness = new(0); logList.Padding = new(8, 0, 8, 0); logList.Background = Brushes.Transparent; logList.SelectionMode = SelectionMode.Extended; logList.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        ScrollViewer.SetHorizontalScrollBarVisibility(logList, ScrollBarVisibility.Disabled); ScrollViewer.SetVerticalScrollBarVisibility(logList, ScrollBarVisibility.Auto);
        VirtualizingPanel.SetIsVirtualizing(logList, true); VirtualizingPanel.SetVirtualizationMode(logList, VirtualizationMode.Recycling); VirtualizingPanel.SetScrollUnit(logList, ScrollUnit.Pixel);
        var style = new Style(typeof(ListViewItem)); style.Setters.Add(new Setter(HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch)); style.Setters.Add(new Setter(PaddingProperty, new Thickness(0))); style.Setters.Add(new Setter(MarginProperty, new Thickness(0)));
        style.Setters.Add(new Setter(AutomationProperties.NameProperty, new Binding(nameof(LogRow.AccessibleName))));
        var failed = new DataTrigger { Binding = new Binding("Line.Level"), Value = "ERROR" }; failed.Setters.Add(new Setter(BackgroundProperty, Tint("ErrorBrush", 9))); style.Triggers.Add(failed); logList.ItemContainerStyle = style;
        Grid.SetRow(logList, 2); logPage.Children.Add(logList);
        logList.MouseDoubleClick += (_, _) => { if (logList.SelectedItem is LogRow { Line.OperationId: { } id }) FocusOperation(id); };
        logList.KeyDown += (_, e) => { if (e.Key == Key.Enter && logList.SelectedItem is LogRow { Line.OperationId: { } id }) { FocusOperation(id); e.Handled = true; } };
        AutomationProperties.SetName(logList, "Activity log. Activate an entry to open its operation.");
    }

    private Grid Search(TextBox input, string placeholder)
    {
        var grid = new Grid(); grid.Children.Add(input); input.MinHeight = 32; input.Padding = new(26, 4, 6, 4);
        input.BorderThickness = new(1); input.SetResourceReference(BorderBrushProperty, "StrokeBrush");
        var icon = AssetIcons.Symbol("\uE721", 12); icon.IsHitTestVisible = false; icon.HorizontalAlignment = HorizontalAlignment.Left; icon.Margin = new(8, 0, 0, 0); grid.Children.Add(icon);
        var hint = Text(placeholder, 12); hint.IsHitTestVisible = false; hint.Margin = new(27, 0, 7, 0); hint.TextWrapping = TextWrapping.NoWrap; hint.TextTrimming = TextTrimming.CharacterEllipsis; hint.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush"); grid.Children.Add(hint);
        void Update() => hint.Visibility = input.Text.Length == 0 && !input.IsKeyboardFocusWithin ? Visibility.Visible : Visibility.Collapsed;
        input.TextChanged += (_, _) => Update(); input.GotKeyboardFocus += (_, _) => Update(); input.LostKeyboardFocus += (_, _) => Update(); Update();
        return grid;
    }
    internal bool CloseOpenFilter()
    {
        foreach (var combo in new[] { activityFilter, logLevel, logSource })
        {
            if (!combo.IsDropDownOpen) continue;
            combo.IsDropDownOpen = false;
            return true;
        }
        return false;
    }

    private void Changed(object? sender, EventArgs e)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.InvokeAsync(() => Changed(sender, e)); return; }
        if (disposed || refreshQueued) return;
        refreshQueued = true;
        Dispatcher.InvokeAsync(() => { refreshQueued = false; Refresh(); }, DispatcherPriority.Render);
    }
    private void SegmentChanged(object? sender, PropertyChangedEventArgs e) => Changed(sender, EventArgs.Empty);
    private void SegmentsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems != null) foreach (StatusSegment s in e.OldItems) s.PropertyChanged -= SegmentChanged;
        if (e.NewItems != null) foreach (StatusSegment s in e.NewItems) s.PropertyChanged += SegmentChanged;
        Refresh();
    }
    internal void SelectTab(string value) => SelectTab(value, save: true);
    private void SelectTab(string value, bool save)
    {
        value = value.ToLowerInvariant();
        tab = value is "status" or "log" ? value : "activity"; Preferences.Tab = tab; if (save) Preferences.Save();
        activityPage.Visibility = tab == "activity" ? Visibility.Visible : Visibility.Collapsed;
        statusPage.Visibility = tab == "status" ? Visibility.Visible : Visibility.Collapsed;
        logPage.Visibility = tab == "log" ? Visibility.Visible : Visibility.Collapsed;
        foreach (var pair in tabs) { pair.Value.FontWeight = pair.Key == tab ? FontWeights.SemiBold : FontWeights.Normal; if (pair.Value.Content is StackPanel row && row.Children[0] is TextBlock label) label.FontWeight = pair.Value.FontWeight; tabRules[pair.Key].Visibility = pair.Key == tab ? Visibility.Visible : Visibility.Hidden; }
        Refresh();
    }
    internal void FocusOperation(Guid id)
    {
        if (!hub.Items.Any(i=>i.Id==id&&!i.Cleared)) return;
        expanded.Add(id); activityFilter.SelectedValue = "all"; activitySearch.Clear(); SelectTab("activity"); hub.MarkSeen(id);
        Dispatcher.BeginInvoke(new Action(() => { if (cards.TryGetValue(id, out var card)) { card.Root.BringIntoView(); card.Header.Focus(); } }), DispatcherPriority.Loaded);
    }
    internal void FocusStatus(string key)
    {
        SelectTab("status"); Dispatcher.BeginInvoke(new Action(() => { if (statusControls.TryGetValue(key, out var card)) { card.BringIntoView(); card.Focus(); } }), DispatcherPriority.Loaded);
    }
    private void Refresh()
    {
        if (disposed || refreshing) return; refreshing = true;
        try
        {
            for (int i = textSizes.Count - 1; i >= 0; i--)
                if (textSizes[i].Text.TryGetTarget(out var label)) { double size = textSizes[i].Size * TextScale.Factor; if (Math.Abs(label.FontSize - size) > .01) label.FontSize = size; }
                else textSizes.RemoveAt(i);
            footer.FontSize = 12 * TextScale.Factor;
            counts["activity"].Text = hub.Items.Count(i=>!i.Cleared).ToString(CultureInfo.InvariantCulture); counts["status"].Text = segments.Count.ToString(CultureInfo.InvariantCulture); counts["log"].Text = hub.Logs.Count.ToString("N0", CultureInfo.CurrentCulture);
            exportAll.IsEnabled = logCopy.IsEnabled = logExport.IsEnabled = !locked;
            clearAll.IsEnabled = !locked && hub.Items.Any(i=>i.CanClear);
            clearAll.Visibility = tab == "activity" ? Visibility.Visible : Visibility.Collapsed;
            activityFilter.IsEnabled = activitySearch.IsEnabled = logSearch.IsEnabled = !locked;
            RefreshActivities(); RefreshStatus(); RefreshLogs(); RefreshLayout(); RefreshFooter();
        }
        finally { refreshing = false; }
    }
    private void RefreshActivities()
    {
        if (!scrollRestoreQueued && activityScroll.VerticalOffset > 1)
        {
            var anchor = cards.Values.Where(c => ReferenceEquals(c.Root.Parent, activityStack) && c.Root.IsVisible)
                .Select(c => new { Card = c, Y = c.Root.TranslatePoint(new Point(), activityScroll).Y })
                .Where(c => c.Y + c.Card.Root.ActualHeight > 0).OrderBy(c => c.Y).FirstOrDefault();
            if (anchor != null)
            {
                scrollRestoreQueued = true;
                Dispatcher.InvokeAsync(() =>
                {
                    scrollRestoreQueued = false;
                    if (disposed || !ReferenceEquals(anchor.Card.Root.Parent, activityStack)) return;
                    activityStack.UpdateLayout();
                    double delta = anchor.Card.Root.TranslatePoint(new Point(), activityScroll).Y - anchor.Y;
                    if (Math.Abs(delta) > .5) activityScroll.ScrollToVerticalOffset(activityScroll.VerticalOffset + delta);
                }, DispatcherPriority.Render);
            }
        }
        string search = activitySearch.Text.Trim();
        var items = hub.Items.Where(i => !i.Cleared && (filter switch { "running" => i.State == ActivityOutcome.Running, "failed" => i.State == ActivityOutcome.Failed, "warnings" => i.State == ActivityOutcome.Warning, "completed" => i.State == ActivityOutcome.Completed, _ => true }))
            .Where(i => search.Length == 0 || i.Name.Contains(search, StringComparison.OrdinalIgnoreCase) || (!locked && DisplaySubject(i).Contains(search, StringComparison.OrdinalIgnoreCase)) || (i.Error?.Code.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false))
            .OrderBy(i => i.State == ActivityOutcome.Running ? 0 : 1).ThenByDescending(i => i.Started).ToArray();
        var desired = new List<UIElement>(); string? group = null;
        foreach (var item in items)
        {
            string next = item.State == ActivityOutcome.Running ? "RUNNING" : item.Started.LocalDateTime.Date == DateTime.Today ? "TODAY · " + FluentTheme.FormatDate(item.Started) : FluentTheme.FormatDate(item.Started);
            if (group != next) { group = next; if (!groupHeaders.TryGetValue(group, out var label)) { label = Text(group, 11, true); label.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush"); label.Margin = new(16, 13, 16, 7); groupHeaders[group] = label; } desired.Add(groupHeaders[group]); }
            if (!cards.TryGetValue(item.Id, out var card)) { card = new ActivityCard(this, item); cards[item.Id] = card; }
            card.Update(item, expanded.Contains(item.Id), locked, PanelWidth < 480); desired.Add(card.Root);
        }
        if (desired.Count == 0) { var empty = Text(locked ? "Unlock to view operation details. Safe status and activity metadata remain available." : "No matching activity.", 13); empty.Margin = new(16); desired.Add(empty); }
        for (int i = 0; i < desired.Count; i++)
        {
            if (i < activityStack.Children.Count && ReferenceEquals(activityStack.Children[i], desired[i])) continue;
            if (activityStack.Children.Contains(desired[i])) activityStack.Children.Remove(desired[i]);
            activityStack.Children.Insert(i, desired[i]);
        }
        while (activityStack.Children.Count > desired.Count) activityStack.Children.RemoveAt(activityStack.Children.Count - 1);
        foreach (var id in cards.Keys.Where(id => !hub.Items.Any(i => i.Id == id && !i.Cleared)).ToArray()) { cards.Remove(id); expanded.Remove(id); }
    }

    private void RefreshStatus()
    {
        statusUpdated.Text = "Live · updated " + FluentTheme.FormatTime(DateTimeOffset.Now);
        statusCards.RowDefinitions.Clear(); statusCards.ColumnDefinitions.Clear();
        bool one = PanelWidth < 580 * TextScale.Factor; statusCards.ColumnDefinitions.Add(new()); if (!one) { statusCards.ColumnDefinitions.Add(new() { Width = new GridLength(8) }); statusCards.ColumnDefinitions.Add(new()); }
        int index = 0;
        // Keep the approved Status-card composition without reordering the shared
        // live segment collection used by the responsive footer.
        foreach (var segment in segments.OrderBy(s => s.Key switch
        {
            "profile" => 0, "phone" => 1, "tpm" => 2, "auto-lock" => 3,
            "monero-node" => 4, "monero-wallet" => 5, "sol-rpc" => 6,
            "other-rpc" => 7, "backups" => 8, "app" => 9, "verified" => 10, "protection" => 11,
            _ => int.MaxValue
        }))
        {
            int row = one ? index : index / 2, column = one ? 0 : index % 2 * 2; while (statusCards.RowDefinitions.Count <= row) statusCards.RowDefinitions.Add(new() { Height = GridLength.Auto });
            string stamp = locked + "|" + FluentTheme.Dark + "|" + TextScale.Factor + "|" + segment.FullText + "|" + segment.ShortText + "|" + segment.Severity + "|" + string.Join(";", segment.Facts.Select(f => f.Name + ":" + f.Value));
            if (statusControls.TryGetValue(segment.Key, out var existing) && statusStamps.GetValueOrDefault(segment.Key) == stamp)
            { Grid.SetRow(existing, row); Grid.SetColumn(existing, column); index++; continue; }
            var stack = new StackPanel(); var heading = new Grid(); heading.ColumnDefinitions.Add(new()); heading.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            var title = new StackPanel { Orientation = Orientation.Horizontal }; var dot = Text("●", 10); dot.Margin = new(0, 0, 7, 0); dot.Foreground = Resource(segment.Severity switch { StatusSeverity.Healthy => "SuccessBrush", StatusSeverity.Running => "AccentBrush", StatusSeverity.Warning => "WarningBrush", StatusSeverity.Error => "ErrorBrush", _ => "SecondaryTextBrush" }); title.Children.Add(dot); title.Children.Add(Text(segment.Name, 13, true)); heading.Children.Add(title);
            var pill = Text(segment.ShortText, 11, true); pill.Foreground = dot.Foreground; var badge = Box(pill, 9); badge.Background = Tint(segment.Severity switch { StatusSeverity.Healthy => "SuccessBrush", StatusSeverity.Running => "AccentBrush", StatusSeverity.Warning => "WarningBrush", StatusSeverity.Error => "ErrorBrush", _ => "SecondaryTextBrush" }, 24); badge.Padding = new(7, 1, 7, 1); Grid.SetColumn(badge, 1); heading.Children.Add(badge); stack.Children.Add(heading);
            int facts = 0;
            foreach (var fact in segment.Facts)
            {
                var field = new Grid { Margin = new(0, facts++ == 0 ? 6 : 2, 0, 0) }; field.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); field.ColumnDefinitions.Add(new() { Width = new GridLength(1.65, GridUnitType.Star) });
                var name = Text(fact.Name, 12); name.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush"); field.Children.Add(name);
                string shown = locked && fact.Name is not ("Storage" or "Policy" or "Helper" or "Version" or "App" or "Signature" or "State" or "Format" or "Sealed key" or "Chip" or "Log" or "Failed unlocks" or "Mode") ? "Unlock to view" : fact.Value;
                var value = Text(shown, 12, mono: true); Grid.SetColumn(value, 1); field.Children.Add(value); stack.Children.Add(field);
            }
            if (facts == 0) stack.Children.Add(Text(segment.FullText, 12));
            bool nodeNeedsStart = segment.Key == "monero-node" &&
                segment.Facts.Any(f => f.Name == "State" && f.Value == MoneroNode.StartNeededStatus);
            if (!locked && segment.Key == "monero-node" && (nodeNeedsStart || segment.Severity == StatusSeverity.Error))
            {
                var retry = Button(nodeNeedsStart ? "Start node" : "Retry node", () => navigate("retry-monero-node"));
                retry.HorizontalAlignment = HorizontalAlignment.Left;
                retry.Margin = new(0, 8, 0, 0);
                stack.Children.Add(retry);
            }
            var card = existing as Border ?? Box(null, 8, "CardBrush", "StrokeBrush", 1); card.Child = stack; card.Padding = new(12); card.Margin = VerticalBlockPanel.After; card.MinHeight = 92; card.Focusable = true;
            AutomationProperties.SetName(card, locked ? segment.Name + ", " + segment.ShortText + ". Unlock to view details." : segment.AccessibleText); card.Cursor = Cursors.Hand;
            void Open() { if (!locked) navigate(SettingsPage(segment.Key)); }
            if (existing == null) { card.MouseLeftButtonUp += (_, _) => Open(); card.KeyDown += (_, e) => { if (card.IsFocused && e.Key is (Key.Enter or Key.Space)) { Open(); e.Handled = true; } }; statusCards.Children.Add(card); }
            Grid.SetRow(card, row); Grid.SetColumn(card, column); statusControls[segment.Key] = card; statusStamps[segment.Key] = stamp; index++;
        }
        foreach (var key in statusControls.Keys.Where(k => !segments.Any(s => s.Key == k)).ToArray()) { statusCards.Children.Remove(statusControls[key]); statusControls.Remove(key); statusStamps.Remove(key); }
    }
    private static string SettingsPage(string key) => key switch { "address-protection" => "address-protection", "protection" => "protection", "profile" => "storage", "phone" or "tpm" => "phone", "auto-lock" or "autolock" or "lock" => "lock", "backups" or "backup" => "backups", "verified" => "wallets", "app" => "about", "monero-node" or "monero-wallet" => key, _ => "providers" };

    private void RefreshLogs()
    {
        if (disposed) return;
        RefreshLogColumns();
        string minimum = (logLevel.SelectedItem as string)?[7..] ?? "INFO", search = logSearch.Text.Trim();
        string current = hub.Logs.Count + "|" + hub.Logs.LastOrDefault()?.Time.ToString("O") + "|" + minimum + "|" + source + "|" + search + "|" + locked + "|" + (PanelWidth < 560) + "|" + mask.IsChecked + "|" + FluentTheme.Dark + "|" + TextScale.Factor;
        if (logStamp == current) return; logStamp = current;
        int Level(string name) => name switch { "DEBUG" => 0, "INFO" => 1, "WARN" => 2, "ERROR" => 3, _ => 1 };
        var lines = hub.Logs.Where(l => Level(l.Level) >= Level(minimum) && (source == "all" || l.Source == source) && (search.Length == 0 || l.Message.Contains(search, StringComparison.OrdinalIgnoreCase) || l.Code.Contains(search, StringComparison.OrdinalIgnoreCase))).Reverse().ToArray();
        double offset = FindScroll(logList)?.VerticalOffset ?? 0; var selected = logList.SelectedItems.OfType<LogRow>().Select(r => r.Line).ToHashSet();
        logList.ItemsSource = lines.Select(line => new LogRow(line, locked, mask.IsChecked == true)).ToArray();
        foreach (var row in logList.Items.OfType<LogRow>()) if (selected.Contains(row.Line)) logList.SelectedItems.Add(row);
        if (offset > 0) Dispatcher.BeginInvoke(new Action(() => FindScroll(logList)?.ScrollToVerticalOffset(offset)), DispatcherPriority.Loaded);
    }
    private void RefreshLogColumns()
    {
        bool narrow = PanelWidth < 560;
        double available = Math.Max(350, PanelWidth - 34), factor = TextScale.Factor;
        string stamp = Math.Round(available) + "|" + narrow + "|" + factor + "|" + FluentTheme.Dark;
        if (logColumnsStamp == stamp) return;
        logColumnsStamp = stamp;
        // GridView retains native virtualized list selection and exposes four
        // real columns. Wrapped message rows never borrow timestamp/source space.
        var view = new GridView { AllowsColumnReorder = false };
        var headerStyle = new Style(typeof(GridViewColumnHeader)); headerStyle.Setters.Add(new Setter(VisibilityProperty, Visibility.Collapsed)); view.ColumnHeaderContainerStyle = headerStyle;
        DataTemplate Cell(string property, string? brush = null, bool stateColor = false)
        {
            var text = new FrameworkElementFactory(typeof(TextBlock)); text.SetBinding(TextBlock.TextProperty, new Binding(property));
            text.SetValue(TextBlock.FontFamilyProperty, new FontFamily("Consolas")); text.SetValue(TextBlock.FontSizeProperty, 12d * factor); text.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap); text.SetValue(MarginProperty, new Thickness(0, 5, 0, 5)); text.SetValue(VerticalAlignmentProperty, VerticalAlignment.Top);
            if (stateColor) text.SetBinding(TextBlock.ForegroundProperty, new Binding(nameof(LogRow.LevelBrush)));
            else text.SetValue(TextBlock.ForegroundProperty, Resource(brush ?? "TextBrush"));
            return new DataTemplate(typeof(LogRow)) { VisualTree = text };
        }
        if (narrow)
        {
            var border = new FrameworkElementFactory(typeof(Border));
            border.SetResourceReference(Border.BorderBrushProperty, "StrokeBrush");
            border.SetValue(Border.BorderThicknessProperty, new Thickness(0,0,0,1));
            border.SetValue(Border.PaddingProperty, new Thickness(0,8,0,8));
            var row = new FrameworkElementFactory(typeof(StackPanel));
            var metadata = new FrameworkElementFactory(typeof(StackPanel));
            metadata.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
            FrameworkElementFactory Label(string path, double size, string? fill=null)
            {
                var label = new FrameworkElementFactory(typeof(TextBlock));
                label.SetBinding(TextBlock.TextProperty,new Binding(path));
                label.SetValue(TextBlock.FontSizeProperty,size*factor);
                label.SetResourceReference(TextBlock.ForegroundProperty,"SecondaryTextBrush");
                label.SetValue(MarginProperty,new Thickness(0,0,8,0));
                if(fill==null) return label;
                var chip = new FrameworkElementFactory(typeof(Border));
                chip.SetValue(Border.CornerRadiusProperty,new CornerRadius(5));
                chip.SetResourceReference(Border.BackgroundProperty,fill);
                chip.SetValue(Border.PaddingProperty,new Thickness(5,0,0,0));
                chip.SetValue(MarginProperty,new Thickness(0,0,8,0));
                if(path==nameof(LogRow.Level))
                {
                    label.SetBinding(TextBlock.ForegroundProperty,new Binding(nameof(LogRow.LevelBrush)));
                    label.SetValue(TextBlock.FontWeightProperty,FontWeights.SemiBold);
                }
                chip.AppendChild(label);
                return chip;
            }
            metadata.AppendChild(Label(nameof(LogRow.Time),11));
            metadata.AppendChild(Label(nameof(LogRow.Level),11,"HoverBrush"));
            metadata.AppendChild(Label(nameof(LogRow.Source),11,"CardBrush"));
            row.AppendChild(metadata);
            var message = new FrameworkElementFactory(typeof(TextBlock));
            message.SetBinding(TextBlock.TextProperty,new Binding(nameof(LogRow.Message)));
            message.SetValue(TextBlock.TextWrappingProperty,TextWrapping.Wrap);
            message.SetValue(TextBlock.FontSizeProperty,13d*factor);
            message.SetValue(MarginProperty,new Thickness(0,4,0,0));
            row.AppendChild(message);
            border.AppendChild(row);
            view.Columns.Add(new(){Header="Message",Width=available - 12,CellTemplate=new DataTemplate(typeof(LogRow)){VisualTree=border}});
        }
        else
        {
            double timeWidth=100*factor, levelWidth=52*factor, sourceWidth=78*factor;
            view.Columns.Add(new() { Header = "Time", Width = timeWidth, CellTemplate = Cell(nameof(LogRow.Time)) });
            view.Columns.Add(new() { Header = "Level", Width = levelWidth, CellTemplate = Cell(nameof(LogRow.Level), stateColor: true) });
            view.Columns.Add(new() { Header = "Source", Width = sourceWidth, CellTemplate = Cell(nameof(LogRow.Source), "AccentBrush") });
            view.Columns.Add(new() { Header = "Message", Width = Math.Max(92, available - timeWidth - levelWidth - sourceWidth - 24), CellTemplate = Cell(nameof(LogRow.Message)) });
        }
        logList.View = view;
    }
    private sealed record LogRow(SafeLogLine Line, bool Locked, bool Mask)
    {
        public string Time => FluentTheme.FormatTime(Line.Time);
        public string Level => Line.Level;
        public string Source => Line.Source;
        public string AccessibleName => Locked
            ? $"{Time}, {Level}, {Source}. Details hidden while locked."
            : $"{Time}, {Level}, {Source}. {ActivityRedaction.MaskPersonal(Line.Message)}. {Line.Code}";
        public override string ToString() => AccessibleName;
        public string Message => (Locked ? "Details hidden while locked" : (Mask ? ActivityRedaction.MaskPersonal(Line.Message) : Line.Message) + "  " + Line.Code + Line.HResultText + (Line.Attempt is { } attempt ? " attempt=" + attempt : "") + (Line.OperationId is { } id ? "  op=" + id.ToString("N")[..8] : ""));
        public Brush LevelBrush => SystemParameters.HighContrast ? SystemColors.WindowTextBrush : (Application.Current?.MainWindow?.TryFindResource(Line.Level == "ERROR" ? "ErrorBrush" : Line.Level == "WARN" ? "WarningBrush" : "SecondaryTextBrush") as Brush ?? SystemColors.WindowTextBrush);
    }
    private static ScrollViewer? FindScroll(DependencyObject root)
    {
        if (root is ScrollViewer viewer) return viewer;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++) if (FindScroll(VisualTreeHelper.GetChild(root, i)) is { } result) return result;
        return null;
    }
    private void RefreshLayout()
    {
        var titleMeasure = new FormattedText(panelTitle.Text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface(panelTitle.FontFamily, panelTitle.FontStyle, panelTitle.FontWeight, panelTitle.FontStretch), panelTitle.FontSize, panelTitle.Foreground, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        var hintMeasure = new FormattedText("Ctrl+L", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface("Consolas"), 11 * TextScale.Factor, panelTitle.Foreground, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        shortcutHint.Visibility = titleMeasure.WidthIncludingTrailingWhitespace + hintMeasure.WidthIncludingTrailingWhitespace + 22 > PanelWidth - 142 ? Visibility.Collapsed : Visibility.Visible;
        // Update captions without rebuilding the list or losing keyboard selection.
        runningFilter.SetCount(hub.Items.Count(i => i.State == ActivityOutcome.Running));
        failedFilter.SetCount(hub.FailureCount);
        warningFilter.SetCount(hub.Items.Count(i => !i.Cleared && i.State == ActivityOutcome.Warning));
        AutomationProperties.SetItemStatus(activityFilter, activityFilter.SelectedItem?.ToString() ?? "");
        exportAll.Visibility = tab == "log" ? Visibility.Collapsed : Visibility.Visible;
        bool narrowLog = PanelWidth < 590 * TextScale.Factor;
        Grid.SetColumnSpan(mask,narrowLog?3:1);
        Grid.SetRow(logCopy,narrowLog?1:0);
        Grid.SetRow(logExport,narrowLog?1:0);
        logActions.RowDefinitions[0].Height=narrowLog?GridLength.Auto:new GridLength(1,GridUnitType.Star);
        mask.Margin=narrowLog?VerticalBlockPanel.After:new(0,0,8,0);
        Grid.SetRow(logSource, narrowLog ? 1 : 0);
        Grid.SetColumn(logSource, narrowLog ? 0 : 2);
        Grid.SetColumnSpan(logSource, narrowLog ? 3 : 1);
        logSource.Margin = narrowLog ? VerticalBlockPanel.Before : new(8, 0, 0, 0);
        logFilters.ColumnDefinitions[2].Width = narrowLog ? new GridLength(0) : GridLength.Auto;
        bool stackStatus = PanelWidth < 400 * TextScale.Factor;
        Grid.SetRow(statusCopy, stackStatus ? 1 : 0); Grid.SetColumn(statusCopy, stackStatus ? 0 : 1); Grid.SetColumnSpan(statusCopy, stackStatus ? 2 : 1); statusCopy.HorizontalAlignment = stackStatus ? HorizontalAlignment.Left : HorizontalAlignment.Stretch; statusCopy.Margin = stackStatus ? new(0, 6, 0, 0) : new(0);
    }
    private void RefreshFooter()
    {
        footer.Text = locked ? "Locked · personal operation details are hidden." : tab switch { "status" => "Select a status card to open its settings.", "log" => "Logs are retained for 14 days, up to 5 files of 10 MB each.", _ => "Retained for 30 days, up to 500 operations." };
        footer.ToolTip = footer.Text;
    }
    private void CopyStatus()
    {
        var text = new StringBuilder("WalletVault status (redacted)\n");
        foreach (var segment in segments) { text.AppendLine(segment.Name + ": " + ActivityRedaction.MaskPersonal(segment.FullText)); if (!locked) foreach (var fact in segment.Facts) text.AppendLine("  " + fact.Name + ": " + ActivityRedaction.MaskPersonal(fact.Value)); }
        CopySafeText(() => text.ToString(), allowLocked: true);
    }
    private void CopyLogs()
    {
        if (locked) return;
        var selected = logList.SelectedItems.OfType<LogRow>().Select(r => r.Line).ToArray();
        string text = selected.Length == 0 ? hub.ExportText() : hub.ExportSelectedText(selected);
        CopySafeText(() => text);
    }
    private void CopySafeText(Func<string> text, bool allowLocked = false)
    {
        if (locked && !allowLocked) return;
        var id = hub.Start("activity_copy");
        try { Clipboard.SetText(text()); hub.Finish(id, ActivityOutcome.Completed); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.ExternalException)
        { hub.Finish(id, ActivityOutcome.Failed, ActivityError.FromCode("CLIPBOARD_UNAVAILABLE")); FocusOperation(id); }
    }
    private void Export()
    {
        if (locked) return;
        var id = hub.Start("activity_export");
        try
        {
            var dialog = new SaveFileDialog { Title = "Export redacted activity log", FileName = "WalletVault-activity-redacted.jsonl", Filter = "Redacted JSON lines (*.jsonl)|*.jsonl|Redacted text (*.txt)|*.txt", OverwritePrompt = false };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true || locked) { hub.Finish(id, ActivityOutcome.Cancelled); return; }
            string text = dialog.FilterIndex == 2 ? hub.ExportText() : hub.ExportRedacted();
            // Hub exports reapply the safe catalog to each field. Display
            // masking has a bounded input and must not truncate a whole file.
            PrivateFile.WriteUtf8New(dialog.FileName, text.AsSpan());
            hub.Finish(id, ActivityOutcome.Completed);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.ExternalException)
        { hub.Finish(id, ActivityOutcome.Failed, ActivityError.FromCode("FILE_WRITE_FAILED")); FocusOperation(id); }
    }
    private void Toggle(ActivityItem item)
    {
        if (expanded.Contains(item.Id)) expanded.Remove(item.Id); else { expanded.Add(item.Id); hub.MarkSeen(item.Id); }
        Refresh();
    }
    private void Action(ActivityItem item, string key)
    {
        if (locked) return;
        if (item.Action == "activity_export" && key == "retry") { Export(); return; }
        if (item.Action is "activity_copy" or "activity_export") { SelectTab("log"); return; }
        if (ContextActionRequested != null) ContextActionRequested.Invoke(item.Id, key);
        else navigate(item.Action.Contains("backup", StringComparison.Ordinal) || item.Action == "restore_full" ? "backups" : item.Action.Contains("phone", StringComparison.Ordinal) || item.Action == "pair" ? "phone" : "settings");
    }
    private sealed class ActivityCard
    {
        private readonly ActivityPanel owner;
        internal readonly Border Root;
        internal readonly Button Header;
        private readonly Grid header = new();
        private readonly StackPanel body = new(), labels = new(), time = new();
        private readonly TextBlock title, subject, stamp, duration, progressText, icon, narrowTime;
        private readonly ProgressBar progress = new() { Minimum = 0, Maximum = 100, Height = 4, Width = 260, HorizontalAlignment = HorizontalAlignment.Left };
        private readonly Border detail, iconBadge;
        private ActivityItem item;
        private string detailStamp = "";
        internal ActivityCard(ActivityPanel owner, ActivityItem item)
        {
            this.owner = owner; this.item = item;
            var stack = new StackPanel(); Root = Box(stack, 0); Root.BorderThickness = new(2, 0, 0, 0); Root.BorderBrush = Brushes.Transparent;
            header.ColumnDefinitions.Add(new() { Width = new GridLength(32) }); header.ColumnDefinitions.Add(new()); header.ColumnDefinitions.Add(new() { Width = new GridLength(92) });
            icon = owner.Text("", 12, true); icon.HorizontalAlignment = HorizontalAlignment.Center; icon.VerticalAlignment = VerticalAlignment.Center;
            iconBadge = Box(icon, 10); iconBadge.Width = 18; iconBadge.Height = 18; iconBadge.HorizontalAlignment = HorizontalAlignment.Left; iconBadge.VerticalAlignment = VerticalAlignment.Top; iconBadge.Margin = new(0, 1, 0, 0); header.Children.Add(iconBadge);
            title = owner.Text("", 14, true); subject = owner.Text("", 12); subject.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush"); subject.Margin = new(0, 3, 0, 0); labels.Children.Add(title); labels.Children.Add(subject);
            narrowTime = owner.Text("", 11, mono: true); narrowTime.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush"); narrowTime.Margin = new(0, 3, 0, 0); labels.Children.Add(narrowTime); Grid.SetColumn(labels, 1); header.Children.Add(labels);
            stamp = owner.Text("", 11, mono: true); duration = owner.Text("", 11, mono: true); stamp.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush"); duration.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush"); time.Children.Add(stamp); time.Children.Add(duration); time.HorizontalAlignment = HorizontalAlignment.Right; time.VerticalAlignment = VerticalAlignment.Top; Grid.SetColumn(time, 2); header.Children.Add(time);
            Header = owner.Button(header, () => owner.Toggle(this.item), item.Name); Header.HorizontalContentAlignment = HorizontalAlignment.Stretch; Header.Padding = new(14, 9, 16, 9); Header.BorderThickness = new(0); Header.Background = Brushes.Transparent; stack.Children.Add(Header);
            body.Margin = new(16, 0, 16, 14); progressText = owner.Text("", 11, mono: true); progressText.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
            // The chosen widget uses a four-DIP determinate meter. The Fluent
            // default paints only two DIP inside a four-DIP control. Retain the
            // ProgressBar's range/UIA implementation with the standard parts.
            var meter = new FrameworkElementFactory(typeof(Grid));
            var track = new FrameworkElementFactory(typeof(Border), "PART_Track"); track.SetValue(Border.CornerRadiusProperty, new CornerRadius(2)); track.SetResourceReference(Border.BackgroundProperty, "StrokeBrush"); meter.AppendChild(track);
            var indicator = new FrameworkElementFactory(typeof(Border), "PART_Indicator"); indicator.SetValue(Border.CornerRadiusProperty, new CornerRadius(2)); indicator.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Left); indicator.SetResourceReference(Border.BackgroundProperty, "AccentBrush"); meter.AppendChild(indicator);
            progress.Template = new ControlTemplate(typeof(ProgressBar)) { VisualTree = meter };
            body.Children.Add(progress); body.Children.Add(progressText);
            var details = new StackPanel(); detail = Box(details, 8, "ControlBrush", "StrokeBrush", 1); detail.Padding = new(12); detail.Margin = new(0); body.Children.Add(detail);
            stack.Children.Add(body);
        }
        internal void Update(ActivityItem value, bool open, bool locked, bool narrow)
        {
            item = value;
            bool unseenFailure = value.IsNewSessionFailure;
            title.Text = value.Name + (unseenFailure ? " · New" : "");
            string shownSubject = DisplaySubject(value);
            if(value.RepeatCount>1)
            {
                string count=$"{value.RepeatCount} {(value.State == ActivityOutcome.Failed ? "failed attempts" : "occurrences")} · Last attempt {(value.Finished is {} finished ? FluentTheme.FormatTime(finished) : "—")}";
                shownSubject=locked || shownSubject.Length==0 ? count : shownSubject+" · "+count;
            }
            subject.Text = locked && value.RepeatCount<=1 ? "Unlock to view operation details" : shownSubject;
            subject.ToolTip = locked || shownSubject.Length == 0 ? null : shownSubject;
            subject.Visibility = subject.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            stamp.Text = (value.State == ActivityOutcome.Running ? "since " : "") + FluentTheme.FormatTime(value.Started); duration.Text = value.RepeatCount>1 ? "" : DurationText(value.Duration);
            bool incoming = value.Action=="transaction_received";
            icon.Text = incoming ? "↓" : Symbol(value.State);
            icon.Foreground = incoming ? owner.Resource("AccentBrush") : owner.StateBrush(value.State);
            iconBadge.Background = owner.Tint(incoming ? "AccentBrush" : value.State switch { ActivityOutcome.Running => "AccentBrush", ActivityOutcome.Completed => "SuccessBrush", ActivityOutcome.Failed => "ErrorBrush", ActivityOutcome.Warning => "WarningBrush", _ => "SecondaryTextBrush" }, 22);
            bool wrapTime = narrow; // §9.4: timestamps move below titles below 480 DIP.
            Grid.SetColumnSpan(labels, wrapTime ? 2 : 1); time.Visibility = wrapTime ? Visibility.Collapsed : Visibility.Visible;
            narrowTime.Text = duration.Text.Length==0 ? stamp.Text : stamp.Text + " · " + duration.Text; narrowTime.Visibility = wrapTime ? Visibility.Visible : Visibility.Collapsed;
            Root.BorderBrush = open && value.State == ActivityOutcome.Failed ? owner.Resource("ErrorBrush") : Brushes.Transparent;
            Root.SetResourceReference(Border.BackgroundProperty, open && value.State == ActivityOutcome.Failed ? "CardBrush" : "ControlBrush");
            AutomationProperties.SetName(Header, title.Text + ", " + value.State + ", " + stamp.Text); AutomationProperties.SetItemStatus(Header, open ? "Expanded" : "Collapsed");
            progress.Visibility = value.State == ActivityOutcome.Running && value.Progress != null ? Visibility.Visible : Visibility.Collapsed; progress.Value = value.Progress ?? 0;
            AutomationProperties.SetName(progress, value.Name + " progress");
            progressText.Text = value.ProgressText; progressText.Margin = new(0, 5, 0, open ? 8 : 0); progressText.Visibility = value.State == ActivityOutcome.Running && progressText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            detail.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            body.Visibility = open || value.State == ActivityOutcome.Running ? Visibility.Visible : Visibility.Collapsed;
            if (!open) return;
            string nextDetailStamp = locked + "|" + FluentTheme.Dark + "|" + TextScale.Factor + "|" + (owner.PanelWidth < 580) + "|" + value.State + "|" + value.Error + "|" + string.Join(";", value.Steps.Select(s => s.Name + ":" + s.State + ":" + s.Duration.Ticks));
            if (detailStamp == nextDetailStamp) return;
            detailStamp = nextDetailStamp;
            var content = (StackPanel)detail.Child; content.Children.Clear();
            if (locked) { content.Children.Add(owner.Text("Unlock WalletVault to view steps and operation details.", 12)); return; }
            foreach (var step in value.Steps)
            {
                var row = new Grid { Margin = new(0, 0, 0, 4) }; row.ColumnDefinitions.Add(new() { Width = new GridLength(24) }); row.ColumnDefinitions.Add(new()); row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                var symbol = owner.Text(Symbol(step.State), 13, true); symbol.Foreground = owner.StateBrush(step.State); row.Children.Add(symbol);
                var name = owner.Text(step.Name, 12); Grid.SetColumn(name, 1); row.Children.Add(name);
                var duration = owner.Text(StepDurationText(step.Duration), 11, mono: true); duration.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush"); duration.Margin = new(8, 0, 0, 0); Grid.SetColumn(duration, 2); row.Children.Add(duration); content.Children.Add(row);
            }
            if (value.Error is { } error)
            {
                string reasonBrush = value.State switch { ActivityOutcome.Failed => "ErrorBrush", ActivityOutcome.Warning => "WarningBrush", _ => "AccentBrush" };
                var message = owner.Text("", 13);
                var code = owner.Text(error.Code, 12, mono: true); code.SetResourceReference(TextBlock.ForegroundProperty, reasonBrush); var chip = Box(code, 3, "CardBrush"); chip.Padding = new(5, 0, 5, 0); chip.BorderThickness = new(1); chip.BorderBrush = owner.Tint(reasonBrush, 70); chip.MaxWidth = Math.Max(140, owner.PanelWidth - 180); message.Inlines.Add(new System.Windows.Documents.InlineUIContainer(chip) { BaselineAlignment = BaselineAlignment.Center }); message.Inlines.Add("  "); message.Inlines.Add(new System.Windows.Documents.Run(error.Title + ". ") { FontWeight = FontWeights.SemiBold }); message.Inlines.Add(error.Message);
                var box = Box(message, 6); box.Padding = new(10, 7, 10, 7); box.Margin = new(0, 8, 0, 8); box.Background = owner.Tint(reasonBrush, 12); box.BorderBrush = owner.Tint(reasonBrush, 50); box.BorderThickness = new(1); content.Children.Add(box);
                var fix = owner.Text("", 13); fix.Inlines.Add(new System.Windows.Documents.Run("What to do: ") { FontWeight = FontWeights.SemiBold }); fix.Inlines.Add(error.Fix + (error.SafeNote.Length > 0 ? " " + error.SafeNote : "")); fix.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
                var hint = Box(fix, 6); hint.Padding = new(10, 7, 10, 7); hint.Background = owner.Tint("AccentBrush", 12); hint.BorderBrush = owner.Tint("AccentBrush", 42); hint.BorderThickness = new(1); hint.Margin = new(0, 0, 0, 10); content.Children.Add(hint);
            }
            if(value.ProfileSave is {} save)
            {
                var parsed=owner.Text(save.Text,13);
                parsed.Margin=new Thickness(0,0,0,8);
                content.Children.Add(parsed);
                if(value.ProtectedFolder!=null)
                {
                    var location=owner.Text("",12);
                    location.Visibility=Visibility.Collapsed;
                    var reveal=owner.Button("Show storage location",()=>
                    {
                        bool visible=location.Visibility==Visibility.Visible;
                        location.Text=visible?"":ProfileSaveReceipt.ReadFolder(value.ProtectedFolder)??"Location is unavailable.";
                        location.Visibility=visible?Visibility.Collapsed:Visibility.Visible;
                    });
                    reveal.Click+=(_,_)=>reveal.Content=location.Visibility==Visibility.Visible?"Hide storage location":"Show storage location";
                    content.Children.Add(reveal);
                    content.Children.Add(location);
                }
            }
            if (value.Payment is {} payment)
            {
                string time = payment.Timestamp > 0 ? FluentTheme.FormatTimestamp(payment.Timestamp) + " · " : "";
                var detail = owner.Text(time + payment.Network + " · Confirmed · " + payment.Confirmations + "+", 13);
                detail.Margin = new Thickness(0,0,0,10);
                content.Children.Add(detail);
            }
            var actions = new WrapPanel();
            if (value.Error?.Retryable == true && (value.Action.StartsWith("rpc_",StringComparison.Ordinal) || value.Action is "address_history" or "check_backup" or "activity_export" or "prepare_offline_monero_pc")) { var retry = owner.Button(value.Action == "check_backup" ? "Choose another file…" : value.Action == "activity_export" ? "Choose export file…" : "Retry…", () => owner.Action(value, value.Action == "check_backup" ? "choose-file" : "retry")); retry.Margin = new(0, 0, 6, 6); actions.Children.Add(retry); }
            if (value.Reference?.Kind == "file") { var folder = owner.Button("Open folder", () => owner.Action(value, "open-folder")); folder.Margin = new(0, 0, 6, 6); actions.Children.Add(folder); }
            else
            {
                string destination = value.Action switch
                {
                    "activity_copy" or "activity_export" => "Open log",
                    "transaction_received" => "Open Transactions",
                    _ when value.Action.Contains("backup", StringComparison.Ordinal) => "Open Backups",
                    _ => "Open settings"
                };
                var button = owner.Button(destination, () => owner.Action(value, "settings"));
                button.Margin = new(0, 0, 6, 6);
                actions.Children.Add(button);
            }
            var copy = owner.Button(owner.ButtonLabel("\uE8C8", "Copy details"), () => owner.CopySafeText(() => owner.hub.SafeDetails(value)), "Copy redacted activity details"); copy.Margin = new(0, 0, 0, 6);
            actions.Children.Add(copy); content.Children.Add(actions);
        }
    }
    public void Dispose()
    {
        if (disposed) return; disposed = true; tick.Stop(); hub.Changed -= Changed; segments.CollectionChanged -= SegmentsChanged;
        foreach (var segment in segments) segment.PropertyChanged -= SegmentChanged;
    }
}
