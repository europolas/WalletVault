using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
namespace WalletVault;

public partial class MainWindow : Window
{
    private bool initialLoadStarted;
    private int initializationRuns;
    private long navigationGeneration;
    private Task navigationTask = Task.CompletedTask;
    private readonly CoreClient core = new();
    private readonly Dictionary<string, JsonObject> records = [];
    private readonly Dictionary<string, string> balances = [];
    private readonly Dictionary<string, DateTimeOffset> balanceTimes = [];
    private readonly HashSet<string> verified = [];
    private readonly HashSet<string> recordsWithIntegrityErrors = [];
    private Dictionary<string, ProviderConnection> providers = [];
    private string providerFile => testing ? Path.Combine(AppContext.BaseDirectory,"ui-test-providers.dpapi") : Path.Combine(CoreClient.DataRoot,"desktop","providers.dpapi");
    private readonly bool testing;
    private bool paired, busy, tpmShortCompiled, tpmShortEnabled;
    private string? lastOperationFailure;
    private string? lastOperationCode;
    private bool lastOperationCancelled;
    private readonly Windows.UI.ViewManagement.UISettings uiSettings = new();
    private TextBox? pageSearch;
    private string page = "wallets";
    private string returnPage = "wallets";
    private string? selectedId;
    private string? walletId;
    private string search = "";
    private double preferredNavigationWidth = 208;
    private CancellationTokenSource? operation;
    private Action? cancelInteraction,backInteraction;
    private readonly List<PasswordBox> secrets = [];
    private readonly List<ManualResponseInput> responseInputs = [];
    private DataGrid? recordList;
    private Grid? inspector;
    private FrameworkElement? actionGroup;
    private Button? sendButton, refreshButton, moreButton;
    private static string Text(JsonNode? value) => value?.GetValue<string>() ?? "";
    private JsonObject? Selected => selectedId != null ? records.GetValueOrDefault(selectedId) : null;
    private static JsonNode Header(JsonObject file) => file["header"]!;
    private static JsonNode Record(JsonObject file) => Header(file)["metadata"]!["records"]![0]!;
    private static string Network(JsonObject file) => Text(Record(file)["asset"]!["network"]);
    private static string NetworkLabel(string n) => n switch { "bitcoin" => "Bitcoin", "ethereum" => "Ethereum", "solana" => "Solana", "tron" => "Tron", "base" => "Base", "arbitrum" => "Arbitrum", "monero" => "Monero", _ => n };
    private sealed record NetworkChoice(string Id, string Label)
    {
        public override string ToString()=>Label;
    }
    private AccessibleComboBox NetworkSelector(string? selected = "ethereum") => new()
    {
        ItemsSource = NetworkNames.Values.Select(n => new NetworkChoice(n, NetworkLabel(n))).ToArray(),
        DisplayMemberPath = nameof(NetworkChoice.Label),
        SelectedValuePath = nameof(NetworkChoice.Id),
        SelectedValue = selected
    };
    private static string Short(string value) => value.Length > 18 ? value[..7] + "…" + value[^5..] : value;
    public MainWindow() : this([]) { }
    public MainWindow(string[] args)
    {
        if (System.ComponentModel.DesignerProperties.GetIsInDesignMode(this))
        {
            InitializeComponent();
            return;
        }
        testing = args.Contains("--ui-smoke-test");
        if (testing)
            InitializeUiFixture();
        InitializeLocalLocation();
        InitializeComponent();
        TrackWindowScale(this);
        ObserveNavigationHost(ContentHost);
        System.ComponentModel.DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty,typeof(TextBlock)).AddValueChanged(Status,(_,_)=>{if(Status.Text!=lastStatusFailure&&!Status.Text.Contains("Operation incomplete",StringComparison.OrdinalIgnoreCase)){lastStatusFailure=null;lastFailureAction=null;Status.ToolTip=null;}});
        ProfileLocationButton.Click+=(_,_)=>OpenProfileLocation();StatusDetailsButton.Click+=async(_,_)=>await ExplainStatus();
        preferredNavigationWidth = Workspace.NavigationWidth;
        BrandIcon.Source = AssetIcons.Image("SHIELD", 40).Source;
        TextScale.Apply(this, uiSettings.TextScaleFactor);
        uiSettings.TextScaleFactorChanged += TextScaleChanged;
        Closed += (_, _) => uiSettings.TextScaleFactorChanged -= TextScaleChanged;
        try { ApplyLegacyRestoredSettings(); }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or JsonException)
        { ShowFailure("Some restored settings could not be loaded. The recovery files were kept."); }
        FluentTheme.Initialize(this, testing);
        NavWallets.Content = NavContent("\uE8C7", Ui.Get("Ui_MainWindow_xaml_001"));
        NavTransactions.Content = NavContent("\uE8A5", "Transactions");
        NavAddressBook.Content = NavContent("\uE77B", "Address book");
        NavBackups.Content = NavContent("\uEA35", Ui.Get("Ui_MainWindow_xaml_002"));
        NavPhone.Content = NavContent("\uE8EA", Ui.Get("Ui_MainWindow_xaml_003"));
        NavSettings.Content = NavContent(AssetIcons.SettingsCog, Ui.Get("Ui_Label_001"));
        NavStarter.Content = NavContent("BOOK", "Starter guide");
        NavAbout.Content = NavContent("\uE946", "About");
        NavHelp.Content = NavContent("\uE897", Ui.Get("Ui_MainWindow_xaml_004"));
        InitializeStorage();
        try
        {
            if(!sftpLocked) providers = ProviderSettingsStore.Load(providerFile);
        }
        catch (Exception e) when (e is IOException or System.Security.Cryptography.CryptographicException or JsonException or InvalidDataException) { ShowFailure(Ui.Get("Ui_MainWindow_xaml_005")); }
        // Resolve placement before Show creates a visible HWND, including delayed profile loads.
        RestoreWindowSize(testing ? TestWindowPlacement(args) : WindowSizeStore.Load());
        Loaded += async (_, _) =>
        {
            // A native theme/template reconnect can raise Loaded again. Startup
            // must not start another core refresh or replace active content.
            if (initialLoadStarted) return;InitializeActivityStatus();Program.UiStage("window loaded");
            initialLoadStarted = true;
            await LoadActivityReferences();
            InitializeProfileFooter();
            initializationRuns++;
            FluentTheme.Apply(this, FluentTheme.Dark, false);
            AdaptNavigation();UpdateWindowMinimum(initial: !restoredWindowSize);
            if(!core.RemoteRequired&&missingLocalProfile!=null){ShowMissingLocalProfile();return;}
            if(sftpLocked) {ShowSftpUnlock();return;}
            await RefreshRecords();Program.UiStage("records refreshed");
            if (testing)
                paired = true; // Synthetic UI state only; no pairing file or spendable key exists.
            Navigate("wallets");
            if (!testing && !masterPasswordConfigured && !paired && records.Count == 0) ShowProtectionChoice();
            _=StartupBalances();
            UpdateWindowMinimum();
            if (testing)
            {
                if (args.Contains("--ui-qa-minimum")) await RunMinimumWindowChecks();
                else if (args.Contains("--ui-qa-table-restore")) await RunTableRestoreChecks();
                else if (args.Contains("--ui-qa-donate"))
                {
                    FluentTheme.SetMode(this, args.Contains("--ui-qa-donate-dark") ? "dark" : "light", false);
                    Navigate("about");
                    if (args.Contains("--ui-qa-donate-layout")) await RunDonationLayoutChecks();
                }
                else if(args.Contains("--ui-disclosure-focus"))await RunDisclosureChecks(args.Contains("--ui-disclosure-baseline"));
                else if(args.Contains("--ui-wizard-focus"))await RunWizardFocusChecks();
                else if(args.Contains("--ui-provider-focus"))await RunProviderFocusChecks();
                else if(args.Contains("--ui-send-focus"))await RunSendFocusChecks();
                else await RunUiChecks();
            }
        };
        InitializeBalanceAutoChecks();InitializeBackgroundFeatures();InitializeHistoryBackground();InitializePublicClipboard();
        LayoutUpdated+=(_,_)=>UpdateSensitiveCapture();
        Closed+=(_,_)=>moneroNode?.Dispose();
        SizeChanged += (_, _) => AdaptNavigation();
        PreviewKeyDown += (sender, e) =>
        {
            if (previewRunning && e.Key is not (Key.F2 or Key.F3 or Key.F4 or Key.Escape)) return;
            if(LoginSettingsButton.IsVisible && e.Key==Key.OemComma && Keyboard.Modifiers==ModifierKeys.Control)
            {e.Handled=true;OpenLoginSettings();return;}
            if(!FormDialogOverlay.IsVisible){ActivityShortcut(sender,e);if(e.Handled)return;}
            if(sftpLocked && e.Key is Key.F1 or Key.F6) {e.Handled=true;return;}
            if (ErrorOverlay.Visibility == Visibility.Visible)
            {
                if(e.Key==Key.Enter&&ErrorPromptCancel.IsVisible&&!ErrorPromptCancel.IsKeyboardFocusWithin){ErrorPromptOk.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));e.Handled=true;}
                else if (e.Key is Key.Escape or Key.Enter) { dismissErrorPrompt?.Invoke(); e.Handled = true; }
                else if (e.Key is Key.F1 or Key.F6 || e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control) e.Handled = true;
                return;
            }
            if (FormDialogOverlay.IsVisible)
            {
                if (e.Key == Key.Escape) { closeFormDialog?.Invoke(); e.Handled = true; }
                else if (e.Key is Key.F1 or Key.F6) e.Handled = true;
                return;
            }
            if (e.Key == Key.Escape && LoginSettingsHost.IsVisible)
            {
                e.Handled=true;
                CancelLoginSettings();
                return;
            }
            if (e.Key == Key.F1 && CanNavigate)
            {
                Navigate("help");
                e.Handled = true;
            }
            else if (e.Key == Key.Escape && (PageHost.Content is PhoneAuthorization qr && qr.CloseEnlargedQr() || PageHost.Content is WizardFlowPage wizard && Descendants(wizard).OfType<PhoneAuthorization>().Any(v => v.CloseEnlargedQr())))
            {
                e.Handled = true;
            }
            else if(e.Key==Key.Escape && Descendants(PageHost).OfType<ComboBox>().FirstOrDefault(box=>box.IsDropDownOpen) is {} openCombo)
            {
                openCombo.IsDropDownOpen=false;e.Handled=true;
            }
            else if (e.Key == Key.Escape && busy && PageHost.Content is WizardFlowPage { CancelOverride: {} confirmCancel })
            {
                confirmCancel();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape && busy)
            {
                CancelOperation();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape && PageHost.Content is ScrollViewer { Tag: "pairing_editor" } or WizardFlowPage { StableSteps: true })
            {
                LeaveSecurityWizard();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape && PageHost.Content is WizardFlowPage activeWizard)
            {
                activeWizard.Back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                e.Handled = true;
            }
            else if(e.Key==Key.Escape && ContentHost.Content is WalletDashboard walletDetails && walletDetails.InspectorCard.IsVisible)
            {
                SetWalletInspector(false);walletDetails.Records.Focus();e.Handled=true;
            }
            else if(e.Key==Key.Escape && ContentHost.Content is AddressBookView addressDetails && addressDetails.Details.IsVisible)
            {
                addressDetails.SetInspector(false);addressDetails.Contacts.Focus();e.Handled=true;
            }
            else if(e.Key==Key.Escape && ContentHost.Content is TransactionsView transactionDetails && transactionDetails.Details.IsVisible)
            {
                transactionDetails.SetInspector(false);transactionDetails.Rows.Focus();e.Handled=true;
            }
            else if (e.Key == Key.Escape && backInteraction is {} formBack && BackButton.IsVisible)
            {
                formBack(); e.Handled=true;
            }
            else if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control && pageSearch != null)
            {
                pageSearch.Focus();
                pageSearch.SelectAll();
                e.Handled = true;
            }
            else if (e.Key == Key.F6)
            {
                bool inContent = ContentHost.IsKeyboardFocusWithin;
                if (inContent)
                    NavWallets.Focus();
                else
                    ContentHost.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
                e.Handled = true;
            }
        };
        Closing += (_, e) => { if(e.Cancel)return;if(CloseIntoTray()){e.Cancel=true;return;}SaveWindowSize(); CancelOperation(); ClearSecrets(); };
        SystemEvents.SessionSwitch += SessionChanged;
        SystemEvents.PowerModeChanged += PowerChanged;
        Closed += (_, _) => { SystemEvents.SessionSwitch -= SessionChanged; SystemEvents.PowerModeChanged -= PowerChanged; };
        SystemParameters.StaticPropertyChanged += SystemSettingChanged;
        SystemEvents.UserPreferenceChanged += UserPreferenceChanged;
        Closed += (_, _) => { SystemParameters.StaticPropertyChanged -= SystemSettingChanged; SystemEvents.UserPreferenceChanged -= UserPreferenceChanged; };
    }
    private void TextScaleChanged(Windows.UI.ViewManagement.UISettings sender, object args) => Dispatcher.InvokeAsync(() =>
    {
        TextScale.Apply(this, sender.TextScaleFactor);
        ApplyPageLayout();
        AdaptNavigation();
        if (page == "wallets" && !busy)
            ShowWallets();
    });
    private void UserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (FluentTheme.Mode == "system")
            Dispatcher.InvokeAsync(() => FluentTheme.SetMode(this, "system", false));
    }
    private void SystemSettingChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.HighContrast))
            Dispatcher.InvokeAsync(() => FluentTheme.Apply(this, FluentTheme.Dark, false));
    }
    private bool sessionReadPaused,powerReadPaused;
    private void SessionChanged(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.SessionLogoff or SessionSwitchReason.RemoteDisconnect)
            Dispatcher.InvokeAsync(() => {sessionReadPaused=true;storageEpoch++;CancelOperation();if(AppLockEnabled)_=LockSftp();});
        else if(e.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.SessionLogon or SessionSwitchReason.RemoteConnect)
            Dispatcher.InvokeAsync(()=>{sessionReadPaused=false;_=StartBackgroundHistory();});
    }
    private void PowerChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
            Dispatcher.InvokeAsync(() => {powerReadPaused=true;storageEpoch++;CancelOperation();if(AppLockEnabled)_=LockSftp();});
        else if(e.Mode==PowerModes.Resume)
            Dispatcher.InvokeAsync(()=>{powerReadPaused=false;_=StartBackgroundHistory();});
    }
    private void CancelOperation()
    {
        operationCancellationCode??="USER_CANCELLED";
        CancelReadOperations();
        cancelInteraction?.Invoke();
        operation?.Cancel();
        ClearSecrets();
    }
    private void ClearSecrets(IReadOnlyCollection<PasswordBox>? retained = null)
    {
        var clearPrivateKey = clearRevealedPrivateKey; clearRevealedPrivateKey = null; clearPrivateKey?.Invoke();
        foreach (var p in secrets.ToArray())
            if (retained?.Contains(p) != true) { p.Clear(); secrets.Remove(p); }
        foreach (var response in responseInputs)
            response.Clear();
        responseInputs.Clear();
    }
    private void AdaptNavigation()
    {
        NavigationPane.Padding = new Thickness(8, 12, 8, 8);
        Brand.Visibility = BrandIcon.Visibility = Visibility.Visible;
        Brand.FontSize = 17; BrandIcon.Width = 24; BrandIcon.Height = 28;
        BrandCaption.Visibility = Visibility.Collapsed;
        foreach (var b in new[] { NavWallets, NavAddressBook, NavTransactions, NavBackups, NavPhone, NavStarter, NavAbout, NavHelp, NavSettings })
        {
            // TextBlock's implicit style overrides inherited Button.FontSize.
            // Keep the fixed navigation rail compact even with enlarged page text.
            double navigationFont = TextScale.NavigationSize;
            b.FontFamily=new System.Windows.Media.FontFamily(FluentTheme.NavigationFontFamilyName);
            b.MinHeight = 36; b.FontSize = navigationFont;
            b.Padding = new Thickness(8, 4, 6, 4);
            b.HorizontalContentAlignment = HorizontalAlignment.Left;
            if (b.Content is StackPanel panel)
                foreach (var t in panel.Children.OfType<TextBlock>()) { t.FontSize = navigationFont; t.FontFamily=b.FontFamily; t.Visibility = Visibility.Visible; t.Margin = new Thickness(7,0,0,0); }
        }
        double widest=0;
        foreach(var button in new[]{NavWallets,NavAddressBook,NavTransactions,NavBackups,NavPhone,NavStarter,NavAbout,NavHelp,NavSettings})
            if(button.Content is StackPanel row)foreach(var label in row.Children.OfType<TextBlock>()) {
                var measured=new System.Windows.Media.FormattedText(label.Text,System.Globalization.CultureInfo.InvariantCulture,FlowDirection.LeftToRight,
                    new Typeface(label.FontFamily,label.FontStyle,label.FontWeight,label.FontStretch),label.FontSize,Brushes.Black,System.Windows.Media.VisualTreeHelper.GetDpi(label).PixelsPerDip);
                widest=Math.Max(widest,measured.WidthIncludingTrailingWhitespace);
            }
        double minimumNavigationWidth = ShowingProtectionChoice ? 150 : 184;
        Workspace.NavigationWidth=Math.Ceiling(Math.Max(minimumNavigationWidth,widest+20+7+14+16+4));
        foreach (var caption in Descendants(FooterStates).OfType<TextBlock>().Append(ProfileLocationText))
            caption.FontSize = 12 * Math.Min(TextScale.Factor, 1.15);
        Summary.MaxWidth = Math.Max(100, ActualWidth * .20);
        FooterSummary.MaxWidth = Math.Max(140, ActualWidth * .62);
    }
    private UIElement NavContent(string glyph, string label)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        var icon = new Grid { Width = 20, Height = 24 };
        icon.Children.Add(AssetIcons.Symbol(glyph, 20));
        row.Children.Add(icon);
        row.Children.Add(new TextBlock { Text = label, Margin = new Thickness(8, 0, 0, 0) });
        return row;
    }
    private void NavigateClick(object sender, RoutedEventArgs e)
    {
        if (CanNavigate) { if((string)((Button)sender).Tag=="history")historyFilter=null;
            Navigate((string)((Button)sender).Tag); }
    }
    private void BackClick(object sender, RoutedEventArgs e)
    {
        if (!busy && backInteraction is {} back) { back(); return; }
        if (busy)
            CancelOperation();
        else if(page=="providers"&&sendProviderDraft is {} draft&&draft.Epoch==storageEpoch&&draft.Id==selectedId)
        {
            pendingSendDraft=draft;
            sendFromAddressBook=draft.FromBook;
            Navigate("send");
        }
        else
            Navigate(returnPage);
    }
    private void Navigate(string target) => NavigateTo(target);

    private void NavigateTo(string target,string? providerNetwork=null)
    {
        if (previewRunning && target != "wallets") return;
        if(missingLocalProfile!=null&&!core.RemoteRequired){ShowMissingLocalProfile();return;}
        if(sftpLocked) {ShowSftpUnlock();return;}
        if (busy)
            return;
        ClearTemporaryRecoveryArchive();
        sendProviderDraft=null;
        if(target!="send")pendingSendDraft=null;
        if(page=="send"&&target!="send"&&guideDraftViewed&&ContentHost.Content is SendCryptoView){guideDraftViewed=false;GuideComplete(16,"A payment draft form was opened and left before authorization or signing.");}
        if(target == "address_book" && page == target && addressBookView is {} currentBook && ReferenceEquals(ContentHost.Content,currentBook) && currentBook.Tag as string=="loaded") return;
        CancelReadOperations(false);
        navigationGeneration++;
        navigationTask = Task.CompletedTask;
        cancelInteraction?.Invoke();
        cancelInteraction = backInteraction = null;
        ClearSecrets();
        page = target;
        ApplyPageLayout();
        UpdateFooterStates();
        Summary.Text = $"{records.Values.Select(WalletIdOf).Distinct().Count()} wallets · {records.Count} keys";
        pageSearch = null;
        InfoBar.Visibility = Visibility.Collapsed;
        BackButton.Visibility = Visibility.Collapsed;
        foreach (var b in new[] { NavWallets, NavAddressBook, NavTransactions, NavBackups, NavPhone, NavStarter, NavAbout, NavHelp, NavSettings })
        {
            bool selected = (string)b.Tag == (target is "providers" or "connection" or "appearance" or "fiat" or "storage" or "reset" ? "settings" :
                target=="send"&&sendFromAddressBook?"address_book":target is "import" or "create" or "send" ? "wallets" : target);
            b.SetResourceReference(BackgroundProperty, selected ? "SelectedBrush" : "NavigationBrush");
            if (selected) b.SetResourceReference(BorderBrushProperty, "AccentBrush");
            else b.ClearValue(BorderBrushProperty);
            b.SetResourceReference(ForegroundProperty, selected ? SystemParameters.HighContrast ? "SelectionTextBrush" : "AccentBrush" : "TextBrush");
            DesignState.SetActive(b, selected);
            AutomationProperties.SetItemStatus(b, selected ? "Selected" : "");
        }
        switch (target)
        {
            case "starter": ShowStarterGuide();break;
            case "reset":ShowResetSettings();break;
            case "fiat": ShowFiatSettings();break;
            case "wallets":
                ShowWallets();
                break;
            case "address_book":
                navigationTask = ShowAddressBook();
                break;
            case "send":
                navigationTask = ShowSendCrypto();
                break;
            case "backups":
                ShowBackups();
                break;
            case "phone":
                ShowPhone();
                break;
            case "settings":
                ShowSettings();
                break;
            case "connection":
                ShowConnectionSettings();
                break;
            case "storage":
                ShowStorageSettings();
                break;
            case "appearance":
                ShowAppearanceSettings();
                break;
            case "about":
                ShowAbout();
                break;
            case "help":
                ShowHelp();
                break;
            case "providers":
                ShowProviders(preferredNetwork:providerNetwork);
                break;
            case "history":
                navigationTask = ShowHistory();
                break;
            case "create":
                ShowCreateKey();
                break;
            case "import":
                ShowImport();
                break;
        }
    }
    private void ApplyPageLayout()
    {
        if(page!="send")UpdateWindowMinimum();
        PageSubtitle.ClearValue(TextBlock.FontSizeProperty);
        LayoutActivityPanel();
        UpdateActivityPrivacy();
        FooterLock.Visibility = FooterCountDivider.Visibility = Visibility.Collapsed;
        FooterEncryption.Visibility=Visibility.Collapsed;
    }
    private SessionCountdown ShowPageCountdown(long remainingMilliseconds)
    {
        var session = new SessionCountdown
        {
            Tag = "page_action", Margin = new(VerticalBlockPanel.Gap, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        DockPanel.SetDock(session, Dock.Right);
        PageTitleRow.Children.Insert(0, session);
        session.SetCountdown(remainingMilliseconds);
        return session;
    }

    private void Header(string title, string subtitle)
    {
        foreach (var element in PageHeading.Children.OfType<FrameworkElement>().Where(e => e.Tag as string == "page_action").ToArray()) PageHeading.Children.Remove(element);
        foreach(var element in PageTitleRow.Children.OfType<FrameworkElement>().Where(e=>e.Tag as string=="page_action").ToArray())PageTitleRow.Children.Remove(element);
        while (PageSubtitleRow.Children.Count > 1) PageSubtitleRow.Children.RemoveAt(1);
        PageHeading.Visibility = Visibility.Visible;
        PageTitle.Text = title;
        PageSubtitle.Text = subtitle;
    }
    internal void ShowFailure(string message)
    {
        if(busy)CancelOperation();else{CancelReadOperations(false);cancelInteraction?.Invoke();ClearSecrets();}
        InfoBar.Visibility=Visibility.Collapsed;FailureStatus(message);
        var safeFailure=ActivityError.FromFailure("operation",message);
        if(activityHub!=null){var id=activityHub.Start("operation");activityHub.Finish(id,ActivityOutcome.Failed,safeFailure);}else if(deferredActivityErrors.Count<10)deferredActivityErrors.Add(safeFailure);
    }
    private void Notice(string message,PromptKind kind=PromptKind.Warning)
    {
        InfoBar.Visibility=Visibility.Collapsed;
        _=ShowErrorPrompt("WalletVault",message,kind:kind);
    }
    private Button ActionButton(string text, Action action, bool primary = false)
    {
        var caption = T(text);
        caption.TextAlignment = TextAlignment.Left;
        var b = new Button { Content = caption, MinWidth = 120, Margin = new Thickness(0, 0, 0, 8), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
        if (primary)
            b.Style = (Style)FindResource("Primary");
        if(page is "phone" or "backups")Compact(b);
        SpaceFormAction(b);
        AutomationProperties.SetName(b, text);
        b.Click += (_, _) => { try { action(); } catch (Exception e) when (e is not OutOfMemoryException) { ShowFailure(e.Message); } };
        return b;
    }
    private Button AsyncButton(string text, Func<Task> action, bool primary = false) => ActionButton(text, async () => await RunUiAction(action), primary);
    private async Task RunUiAction(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is not OutOfMemoryException) { ShowFailure(e.Message); }
        finally { if(core.Remote is {} disconnected&&!disconnected.Connected) await LockSftp(); }
    }
    private TextBlock T(string text, string? style = null)
    {
        var t = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        if (style != null)
            t.Style = (Style)FindResource(style);
        return t;
    }
    private Border Card(UIElement child, double? padding = null)
    {
        var card = new Border { Child = child, Style = (Style)FindResource("Card"), Margin = VerticalBlockPanel.After };
        if (padding is double amount) card.Padding = new Thickness(amount);
        return card;
    }
    private StackPanel FormBody(string title, string description)
    {
        ClearSecrets();
        returnPage = page is "providers" or "connection" or "appearance" or "fiat" or "storage" or "reset" ? "settings" : page is "import" or "create" or "record_edit" ? "wallets" : page;
        Header(title, description);
        BackButton.Visibility = page == "phone" ? Visibility.Collapsed : Visibility.Visible;
        var body = new StackPanel { Tag = "form_body", MaxWidth = 680, HorizontalAlignment = HorizontalAlignment.Left };
        ContentHost.Focusable = false;
        var scroll = new ScrollViewer { Content = body, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        scroll.PreviewMouseWheel+=ScrollFormWithMouseWheel;
        body.SetBinding(WidthProperty, new System.Windows.Data.Binding(nameof(ScrollViewer.ViewportWidth)) { Source = scroll });
        PageHost.Content = scroll;
        return body;
    }
    private void Field(Panel body, string title, FrameworkElement input)
    {
        var label = T(title);
        // Cards and preceding inputs already provide part or all of the field gap.
        var previous = body.Children.OfType<FrameworkElement>().LastOrDefault(child => child.Visibility == Visibility.Visible);
        double top = previous == null && body.Tag as string == "form_body" ? 0
            : Math.Max(0, VerticalBlockPanel.Gap - (previous?.Margin.Bottom ?? 0));
        label.Margin = new Thickness(0, top, 0, 4);
        body.Children.Add(label);
        input.Margin = new Thickness(0, 0, 0, 4);
        input.MinWidth = 280;
        AutomationProperties.SetLabeledBy(input, label);
        body.Children.Add(input);
        AutomationProperties.SetName(input, title);
    }
    private TextBlock FormValidationMessage(Panel body)
    {
        var message=T("","Caption");
        message.Visibility=Visibility.Collapsed;
        message.SetResourceReference(TextBlock.ForegroundProperty,"ErrorBrush");
        AutomationProperties.SetLiveSetting(message,AutomationLiveSetting.Polite);
        body.Children.Add(message);
        return message;
    }
    private static void ShowFormValidation(TextBlock message,string text)
    {
        message.Text=text;
        message.Visibility=Visibility.Visible;
        (System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(message))?
            .RaiseAutomationEvent(System.Windows.Automation.Peers.AutomationEvents.LiveRegionChanged);
    }
    private static void FieldVisible(Panel panel, FrameworkElement input, bool visible)
    {
        if(input.Parent is Panel actual)panel=actual;
        var state=visible?Visibility.Visible:Visibility.Collapsed;
        input.Visibility=state;
        var index=panel.Children.IndexOf(input);
        if(index>0) panel.Children[index-1].Visibility=state;
    }
    private TextBox PlaceholderField(Panel panel,string title,string placeholder,Action? info=null)
    {
        var input=new TextBox();
        var grid=new Grid();grid.Children.Add(input);
        var hint=T(placeholder,"Caption");hint.Margin=new Thickness(12,0,8,0);hint.IsHitTestVisible=false;grid.Children.Add(hint);
        input.TextChanged+=(_,_)=>hint.Visibility=input.Text.Length==0?Visibility.Visible:Visibility.Collapsed;
        Field(panel,title,grid);System.Windows.Automation.AutomationProperties.SetName(input,title);
        if(info!=null){
            var label=(TextBlock)panel.Children[panel.Children.Count-2];panel.Children.Remove(label);
            var heading=new DockPanel{Margin=label.Margin};label.Margin=new Thickness(0);
            var button=ActionButton("Info",info);button.Style=(Style)FindResource("InfoButton");button.MinWidth=0;button.Margin=new Thickness(8,0,0,0);button.Padding=new Thickness(8,0,0,0);button.MinHeight=0;
            DockPanel.SetDock(button,Dock.Right);heading.Children.Add(button);heading.Children.Add(label);panel.Children.Insert(panel.Children.Count-1,heading);
        }
        return input;
    }
    private PasswordBox NewSecretInput()
    {
        var p = new PasswordBox { MaxLength = 4096 };
        p.PasswordChanged += (_, _) => { if (p.Password.Length > 0 && !secrets.Contains(p)) secrets.Add(p); };
        secrets.Add(p);
        return p;
    }
    private PasswordBox SecretField(Panel body, string title)
    {
        var p = NewSecretInput();
        Field(body, title, p);
        return p;
    }
    private TextBox TextField(Panel body, string title, string value = "")
    {
        var t = new TextBox { Text = value };
        Field(body, title, t);
        return t;
    }
    private async Task<JsonObject?> Run(Dictionary<string, object?> request, IReadOnlyCollection<PasswordBox>? retryInputs = null, bool notifyFailure = true,Action<JsonObject>? progress=null,Guid? activityOverride=null,bool deferActivityCompletion=false,bool preserveFormDialog=false,bool pairingCheck=false)
    {
        if (busy)
            return null;
        if (request["action"]?.ToString() is "pair" or "create" or "verify" or "export" or "sign_transfer" or "recover_pending")
            request["host"] = "";
        bool wasPaired=paired;
        var guideContext=new Dictionary<string,object?> { ["id"]=request.GetValueOrDefault("id"), ["imported"]=request.GetValueOrDefault("private_key") is string imported && imported.Length>0 && !imported.Contains("monero_generate",StringComparison.Ordinal) };
        busy = true;
        bool completed = false, gateHeld = false, coreStarted=false;
        operationCancellationCode=null;operationUsesPhoneApproval=false;
        var operationHost = PageHost;
        var previousContent = operationHost.Content as UIElement;
        var previousBackVisibility = BackButton.Visibility;
        var previousHeading = PageHeading.Visibility;
        string previousTitle=PageTitle.Text,previousSubtitle=PageSubtitle.Text;
        string actionName=request["action"]?.ToString()??"unknown";
        // Signing and full recovery reuse the form for phone approval.
        // Freeze the initial controls while keeping approval and cancellation usable.
        var continuingWizard = previousContent is WizardFlowPage current &&
            (actionName is "restore_full" or "phone_maintenance" || actionName == "sign_transfer" && ReferenceEquals(current, paymentWizard)) ? current : null;
        var disabledContent = continuingWizard == null ? previousContent : continuingWizard.GetStepContent(0);
        bool contentWasEnabled = disabledContent?.IsEnabled ?? false;
        if (continuingWizard != null) continuingWizard.CancelOverride = CancelOperation;
        Guid? recordSave=(actionName is "update_record" or "delete_record")&&activityOverride==null?Guid.NewGuid():null;
        Guid? activityId=activityOverride??(actionName=="status"||recordSave!=null?null:activityHub?.Start(actionName));protectedActivity=activityId;
        if(activityId is {} referenced&&request.GetValueOrDefault("input") is string filePath)SetActivityFile(referenced,filePath);
        else if(activityId is {} walletActivity&&request.GetValueOrDefault("vault_id") is string recordId)SetActivityWallet(walletActivity,recordId);
        long operationEpoch=storageEpoch;
        if(request.GetValueOrDefault("action")?.ToString()=="broadcast_transfer" &&
            request.GetValueOrDefault("vault_id") is string sendingId && request.GetValueOrDefault("signed") is JsonObject sending)
            MonitorSigned(sendingId,Text(sending["txid"]),"Submission attempted");
        long operationNavigation=navigationGeneration;
        if (disabledContent != null)
            disabledContent.IsEnabled = false;
        SetNavigationEnabled(false);
        CancelReadOperations();
        operation = new CancellationTokenSource();
        InfoBar.Visibility = Visibility.Collapsed;
        Status.Text = Ui.Get("Ui_MainWindow_xaml_008");
        lastOperationFailure = null;
        lastOperationCode = null;
        lastStatusFailure = null;lastFailureAction=null;
        lastOperationCancelled = false;
        var actionClock=System.Diagnostics.Stopwatch.StartNew();bool backupOpened=false;
        try
        {
            if(actionName=="check_backup"&&request.GetValueOrDefault("input") is string backupPath)
            {
                var openClock=System.Diagnostics.Stopwatch.StartNew();
                try{using var opened=File.OpenRead(backupPath);backupOpened=true;if(activityId is {} openedActivity)activityHub?.RecordStage(openedActivity,ActivityStage.OpenFile,ActivityOutcome.Completed,openClock.Elapsed);}
                catch{if(activityId is {} failedOpen)activityHub?.RecordStage(failedOpen,ActivityStage.OpenFile,ActivityOutcome.Failed,openClock.Elapsed);throw;}
                actionClock.Restart();
            }
            await EnsureManagedMonero(request,operation.Token);
            await coreGate.WaitAsync(operation.Token); gateHeld = true;
            coreStarted=true;
            void Report(JsonObject message)
            {
                if (Text(message["event"]) == "standard_deadlines_recalculated")
                    RecordActivity("standard_deadlines","STANDARD_DEADLINES_RECALCULATED",ActivityOutcome.Info,"cli");
                else
                    progress?.Invoke(message);
            }
            var data = request.TryGetValue("_batch_assets",out var selection)&&selection is TokenAsset[] assets ? await ExecuteCreateBatch(request,assets,(int)request["_batch_quantity"]!,operation.Token,Report) : await core.ExecuteAsync(request, progress:Report,cancellation: operation.Token, optical: message => ShowQr(message, pairingCheck), secret: PromptPassword,saveOperation:recordSave);
            if (request["action"]?.ToString() is "pair" or "pair_qr_hybrid" or "setup_phone" or "enable_tpm" or "restore_full" or "rebind_tpm_records" or "replace_phone") phoneSetupMissing = false;
            if(request["action"]?.ToString() is "save_recipient" or "delete_recipient")addressBookView=null;
            bool incomplete=data["incomplete"]?.GetValue<bool>()==true;
            if (data["pending"] is JsonValue pendingPayment && pendingPayment.TryGetValue<bool>(out var isPending) && isPending
                && data["created"] is JsonValue createdNotice && createdNotice.TryGetValue<bool>(out var isNew) && isNew
                && data["ready_at"] is JsonValue readyValue
                && readyValue.TryGetValue<long>(out var readyAt))
                _ = ShowProtectionSystemNotice(actionName, readyAt);
            if (actionName == "broadcast_transfer" && !incomplete && request.GetValueOrDefault("vault_id") is string submittedId &&
                request.GetValueOrDefault("signed") is JsonObject submitted && Text(submitted["txid"]) is { Length: > 0 } submittedTxid)
            {
                if(operationEpoch==storageEpoch)MonitorSigned(submittedId,submittedTxid,"Submitted");
                while (awaitingPaymentFinality.Count >= 512) awaitingPaymentFinality.Remove(awaitingPaymentFinality.First());
                awaitingPaymentFinality.Add(PaymentActivityKey(submittedId, submittedTxid));
                var plan = submitted["plan"];
                if (Text(plan?["kind"]) == "solana_durable") plan = plan?["transfer"]?["payment"];
                string destination = Text(plan?["to"] ?? plan?["transfer"]?["to"]);
                if(operationEpoch==storageEpoch) TrackMoveOffer(submittedId,submittedTxid,destination);
                var affected = InvalidateAfterPayment(submittedId, destination);
                _ = Dispatcher.InvokeAsync(() => RefreshAfterPayment(affected, operationEpoch));
            }
            if(awaitingPhoneApproval&&!incomplete){activityHub?.LogCode("APPROVAL_ACCEPTED","phone",activityId);if(activityId is {} phoneItem&&phoneApprovalClock is {} phoneClock)activityHub?.RecordStage(phoneItem,ActivityStage.PhoneApproval,ActivityOutcome.Completed,phoneClock.Elapsed);awaitingPhoneApproval=false;phoneApprovalClock=null;}
            if(activityId is {} measured&&actionName is "check_backup" or "backup_full")activityHub?.RecordStage(measured,actionName=="check_backup"?ActivityStage.InspectBackup:ActivityStage.CreateArchive,incomplete?ActivityOutcome.Warning:ActivityOutcome.Completed,actionClock.Elapsed);
            if(!deferActivityCompletion&&activityId is {} doneActivity)activityHub?.Finish(doneActivity,incomplete?ActivityOutcome.Warning:ActivityOutcome.Completed,incomplete?ActivityError.FromFailure(actionName,Text(data["error"])):null);
            if(!incomplete&&actionName is "rebind_tpm_records" or "replace_phone" or "verify_batch")
            {
                phoneSetupMissing=false;
                activityHub?.ResolvePhoneRecoveryFailures(actionName=="verify_batch");
            }
            if(actionName=="check_backup"){lastArchiveCheckAt=DateTimeOffset.UtcNow;lastArchiveCheckFailed=incomplete;}
            if(!deferActivityCompletion)GuideObserveCore(actionName,guideContext,data,wasPaired);
            if(incomplete)FailureStatus(Text(data["error"]) is {Length:>0} detail?detail:"The operation did not complete. Review the confirmed results before retrying.",actionName);else Status.Text="Ready";
            if(!deferActivityCompletion)Audit(actionName,!incomplete);
            completed = true;
            return data;
        }
        catch (OperationCanceledException) { lastOperationCancelled = true; if(!deferActivityCompletion)Audit(actionName,false);var cancellation=CancellationResult(actionName,operationCancellationCode,operation.IsCancellationRequested,operationUsesPhoneApproval,coreStarted);var error=ActivityError.FromCode(cancellation.Code);FailureStatus(cancellation.Code=="USER_CANCELLED"?"Cancelled. No success was confirmed.":error.Message,actionName);if(activityId is {} cancelled)activityHub?.Finish(cancelled,cancellation.Outcome,error);return null; }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            var failure = SafeActivityFailure(actionName,e);
            lastOperationCode = failure.Code;
            if(failure.Code is "PHONE_PROFILE_MISMATCH" or "PHONE_NOT_PROVISIONED"){phoneSetupMissing=true;QueueActivityRefresh();}
            if(!deferActivityCompletion)Audit(actionName,false);
            FailureStatus(e is PhoneRecoveryException ? failure.Message : e.Message, actionName, alreadyDescribed:e is PhoneRecoveryException);
            if(activityId is {} failed)activityHub?.Finish(failed,ActivityOutcome.Failed,failure);
            else if(recordSave is {} saveId)activityHub?.RecordRecordFailure(saveId,actionName,failure);
            if(actionName=="check_backup"){lastArchiveCheckAt=DateTimeOffset.UtcNow;lastArchiveCheckFailed=true;}
            return null;
        }
        finally
        {
            if (gateHeld) coreGate.Release();
            if(!preserveFormDialog)
            {
                cancelInteraction?.Invoke();
                cancelInteraction = null;
            }
            if ((!completed || pairingCheck) && previousContent != null && operationEpoch == storageEpoch && operationNavigation==navigationGeneration && !sftpLocked && ReferenceEquals(operationHost,PageHost))
            {
                operationHost.Content=previousContent;
                PageTitle.Text=previousTitle;PageSubtitle.Text=previousSubtitle;PageHeading.Visibility=previousHeading;
            }
            if (actionName is "configure_pc_protection" or "monero_cross_pc" or "phone_maintenance" or "check_pairing_type" or "pair" or "pair_qr_hybrid" or "create" or "create_offline" or "verify" or "verify_batch" or "export" or "sign_transfer" or "rotate_pc" or "migrate_pc" or "recover_pending" or "monero_refresh" or "restore_full" or "backup_full" or "audit_backup" or "prepare_recovery" or "change_vault_password" or "app_reset")
                ClearSecrets(!completed && !lastOperationCancelled && !operation.IsCancellationRequested && ReferenceEquals(previousContent, operationHost.Content) ? retryInputs : null);
            if(backupOpened&&!completed&&activityId is {} inspectFailed)activityHub?.RecordStage(inspectFailed,ActivityStage.InspectBackup,lastOperationCancelled?ActivityOutcome.Cancelled:ActivityOutcome.Failed,actionClock.Elapsed);
            if (batchAuthorization != null)
            {
                batchAuthorization.Password.Clear();
                batchAuthorization = null;
                if (batchPreviousMinimumHeight is {} previousMinimum) MinHeight = previousMinimum;
                batchPreviousMinimumHeight = null;
                PageHeading.Visibility = previousHeading;
            }
            operation.Dispose(); operation = null; busy = false;protectedActivity=null;awaitingPhoneApproval=false;phoneApprovalClock=null;operationCancellationCode=null;operationUsesPhoneApproval=false;
            if (disabledContent != null) disabledContent.IsEnabled = contentWasEnabled;
            if (continuingWizard != null) continuingWizard.CancelOverride = null;
            if (ReferenceEquals(previousContent, operationHost.Content)) BackButton.Visibility = previousBackVisibility;
            RefreshNavigationState();
            foreach(string field in new[]{"recovery_phrase","password","old_password","new_password","private_key","tron_api_key"})request.Remove(field);
            if(core.Remote is {} disconnected && !disconnected.Connected) await LockSftp();
            if(actionName is not ("status" or "app_reset")){_=StartBackgroundHistory();_=ResumeMoneroBalances();}
        }
    }
    private void SetNavigationEnabled(bool enabled)
    {
        foreach (var button in new[] { NavWallets, NavAddressBook, NavTransactions, NavBackups, NavPhone, NavStarter, NavAbout, NavHelp, NavSettings })
        {
            button.IsEnabled = enabled;
            if (button.Content is not StackPanel row || row.Children[0] is not Grid icon) continue;
            bool selected = AutomationProperties.GetItemStatus(button) == "Selected";
            object brush = !enabled ? SystemColors.GrayTextBrushKey : selected
                ? SystemParameters.HighContrast ? "SelectionTextBrush" : "AccentBrush" : "TextBrush";
            foreach (var shape in Descendants(icon).OfType<System.Windows.Shapes.Path>())
                shape.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, brush);
            foreach (var glyph in Descendants(icon).OfType<TextBlock>())
                glyph.SetResourceReference(TextBlock.ForegroundProperty, brush);
        }
    }
    private async Task RefreshRecords(bool preserveFormDialog=false)
    {
        var loadedSession=core.Remote;
        long epoch = storageEpoch;
        var result = await Run(new()
        {
            ["action"] = "status"
        },preserveFormDialog:preserveFormDialog);
        if (result == null || epoch != storageEpoch || sftpLocked || core.RemoteRequired && !ReferenceEquals(core.Remote,loadedSession))
            return;
        // A validation mark and balance belong to the exact loaded file revision.
        ResetHistory();
        recordsWithIntegrityErrors.Clear();
        balances.Clear();
        balanceTimes.Clear();
        addressBookView=null;
        var verifiedFiles = verified.Where(records.ContainsKey).ToDictionary(id => id, id => records[id]);
        records.Clear();
        organization=result["organization"] as JsonObject ?? new();
        providers.TryAdd("monero",ProviderCatalog.DefaultMonero());
        foreach (var file in result["files"]!.AsArray().OfType<JsonObject>())
            records[Text(Header(file)["vault_id"])] = file;
        LoadMonitor();
        verified.RemoveWhere(id => !verifiedFiles.TryGetValue(id, out var previous) ||
            !records.TryGetValue(id, out var current) || !JsonNode.DeepEquals(previous, current));
        QueueActivityRefresh();
        paired = result["paired"]!.GetValue<bool>();
        standardProtection = Text(result["protection_mode"]) == "standard";
        standardSwitchScheduled = result["standard_switch_scheduled"]?.GetValue<bool>()==true;
        standardSwitchReady = result["standard_switch_ready"]?.GetValue<long>() ?? 0;
        maximumDelayDays = result["maximum_delay_days"]?.GetValue<int>() ?? 0;
        pendingMaximumDelayDays = result["maximum_delay_pending_days"]?.GetValue<int>();
        tpmShortCompiled = result["tpm_short_compiled"]?.GetValue<bool>() ?? false;
        tpmShortEnabled = result["tpm_short_enabled"]?.GetValue<bool>() ?? false;
        offlineCreationAvailable = standardProtection || (result["offline_create_available"]?.GetValue<bool>() ?? false) && (!tpmShortCompiled || tpmShortEnabled);
        masterPasswordConfigured = result["master_password_configured"]?.GetValue<bool>() ?? false;
        if(!testing&&!core.RemoteRequired&&!localLocationChanging)LocalProfileLocationStore.Remember(CoreClient.DataRoot,records.Keys);
        LoadGuideEvidence();if(masterPasswordConfigured)GuideComplete(1,"The common PC credential is configured.");if(paired&&offlineCreationAvailable)GuideComplete(2,"Phone pairing and native offline protection setup are configured.");
        Summary.Text = $"{records.Values.Select(WalletIdOf).Distinct().Count()} wallets · {records.Count} keys";
        if(!testing){_=StartupBalances();ConfigureBackgroundFeatures();_=StartBackgroundHistory();}
    }
    private void Audit(string action, bool success)
    {
        if (testing || core.RemoteRequired)
            return;
        AppendOperationAudit(CoreClient.DataRoot,action,success);
    }

    private static void AppendOperationAudit(string root,string action,bool success)
    {
        try
        {
            string dir = Path.Combine(root,"desktop","logs");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "operations.jsonl"), JsonSerializer.Serialize(new
            {
                time = DateTimeOffset.UtcNow,
                action,
                success
            }) + "\n");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

}
