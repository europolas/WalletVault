using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
namespace WalletVault;

public partial class MainWindow
{
    private string? fixtureRoot;
    private void InitializeUiFixture()
    {
        var args=Environment.GetCommandLineArgs();
        int option=Array.IndexOf(args,"--ui-fixture");
        if(!args.Contains("--ui-smoke-test")||option<0||option+1>=args.Length||Array.LastIndexOf(args,"--ui-fixture")!=option||!Path.IsPathFullyQualified(args[option+1]))
            throw new InvalidOperationException("UI smoke tests require --ui-fixture with an explicit absolute path to the external synthetic fixture. No user profile was opened.");
        using var resource=File.OpenRead(args[option+1]);
        if(resource.Length is <2 or >1048576)throw new InvalidDataException("The external UI fixture exceeds its size limit.");
        var files=JsonNode.Parse(resource)?.AsArray()??throw new InvalidDataException("Invalid external UI fixture.");
        if(files.Count is <1 or >64)throw new InvalidDataException("Invalid external UI fixture record count.");
        var ids=new HashSet<Guid>();
        foreach(var file in files)
            if(!Guid.TryParse(Text(file?["header"]?["vault_id"]),out var id)||id==Guid.Empty||!ids.Add(id))throw new InvalidDataException("Invalid external UI fixture record identity.");
        fixtureRoot = Path.Combine(Path.GetTempPath(), "WalletVault-ui-fixture-" + Guid.NewGuid().ToString("N"));
        CoreClient.DataRoot = fixtureRoot;
        SftpProfileSession.BootstrapPath=Path.Combine(fixtureRoot,"sftp-storage.json");
        var vaults = Path.Combine(fixtureRoot, "vaults");
        Directory.CreateDirectory(vaults);
        foreach (var file in files)
            File.WriteAllText(Path.Combine(vaults, Guid.Parse(Text(file!["header"]!["vault_id"])).ToString("D") + ".wvlt"), file.ToJsonString());
        Closed += (_, _) => { if (Directory.Exists(fixtureRoot)) Directory.Delete(fixtureRoot, true); };
    }
    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var nested in Descendants(child))
                yield return nested;
        }
    }
    private static void CheckNavigationLabel(Button button)
    {
        var label = ((StackPanel)button.Content).Children.OfType<TextBlock>().Single();
        var presenter = Descendants(button).OfType<ContentPresenter>().First();
        var text = new System.Windows.Media.FormattedText(label.Text, System.Globalization.CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight, new Typeface(label.FontFamily, label.FontStyle, label.FontWeight, label.FontStretch),
            label.FontSize, Brushes.Black, VisualTreeHelper.GetDpi(label).PixelsPerDip);
        var origin = label.TransformToAncestor(presenter).Transform(new Point());
        if (origin.X < -.5 || origin.X + text.WidthIncludingTrailingWhitespace > presenter.ActualWidth + .5)
            throw new InvalidOperationException("Navigation label clipped: " + label.Text);
    }
    // Public deterministic payload with no secret material, matching the Rust transcription format.
    private static string SyntheticResponse(int size)
    {
        var bytes = new List<byte> { 3, (byte)size, 0 };
        bytes.AddRange(Enumerable.Range(0, size).Select(i => (byte)i));
        if (size == 113)
            bytes[3] = 1;
        uint crc = 0xffffffff;
        foreach (byte b in bytes)
        {
            crc ^= b;
            for (int j = 0; j < 8; j++)
                crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0u : 0xedb88320u);
        }
        crc = ~crc;
        for (int i = 0; i < 4; i++)
            bytes.Add((byte)(crc >> (8 * i)));
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var text = new System.Text.StringBuilder();
        uint buffer = 0;
        int bits = 0;
        foreach (byte b in bytes)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                bits -= 5;
                text.Append(alphabet[(int)((buffer >> bits) & 31)]);
            }
            buffer &= (1u << bits) - 1;
        }
        if (bits > 0)
            text.Append(alphabet[(int)(buffer << (5 - bits))]);
        return text.ToString();
    }
    private async Task RunUiChecks()
    {
        try
        {
            await Task.Delay(250);
            if (records.Count != 7 || FluentTheme.Dark)
                throw new InvalidOperationException("Seven synthetic records and fresh light theme required.");
            if (WindowStyle != WindowStyle.SingleBorderWindow || System.Windows.Shell.WindowChrome.GetWindowChrome(this) != null)
                throw new InvalidOperationException("Native system caption required.");
            var bindingErrors = new UiBindingTrace();
            System.Diagnostics.PresentationTraceSources.DataBindingSource.Listeners.Add(bindingErrors);
            System.Diagnostics.PresentationTraceSources.DataBindingSource.Switch.Level = System.Diagnostics.SourceLevels.Error;
            Program.UiStage("quote checks");await CheckQuoteFailures0330();
            Program.UiStage("security checks");await RunSecurityUiChecks();
            // Programmatic clicks do not produce physical input. Exercise lock
            // explicitly in its own checks instead of racing the three-minute idle timer.
            storageTimer.Stop();
            void Save(string name)
            {
                UpdateLayout();
                SaveView(name, (FrameworkElement)Content);
            }
            void SaveView(string name, FrameworkElement target)
            {
                var bitmap = new RenderTargetBitmap((int)target.ActualWidth, (int)target.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(target);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var file = File.Create(Path.Combine(AppContext.BaseDirectory, name));
                encoder.Save(file);
            }
            Program.UiStage("Grok QA state/security regressions");await CheckGrokQa0343(Save);await CheckSftpQaUi(Save);
            Program.UiStage("Activity statusbar and panel checks");await CheckActivityStatus0343(Save,SaveView);
            Program.UiStage("network and status checks");await CheckNetworkAndStatus0334(Save);
            Program.UiStage("startup background balance and window size checks");await CheckStartupBalances0337(Save);
            Program.UiStage("auto checks, custom/local Monero and Help revision checks");await CheckProviderAndHelp0338(Save);await CheckOfflineSigningUi0338(Save);
            Program.UiStage("portable backup and payment files");await CheckPortableBackupUi(Save);
            Program.UiStage("persisted backup confirmation and shared dropdown automation");
            await CheckBackupStatusAfterReload(Save);await CheckSharedComboBoxes(Save);
            Program.UiStage("Monero encrypted cross-PC exchange UI");await CheckMoneroExchangeUi(Save);
            Program.UiStage("profile maintenance checks");await CheckProfileMaintenance0336(Save);
            Program.UiStage("background notification checks");await CheckBackground0339(Save);
            Program.UiStage("startup background history and offline guidance");await CheckHistoryBackground0342(Save);await CheckSolanaHistoryAvailability(Save);await CheckOfflineWorkflow0342(Save);
            Program.UiStage("starter and batch checks");await CheckStarter0335(Save);
            Program.UiStage("layout checks");await CheckPolish0332(Save);
            void CheckInspector()
            {
                UpdateLayout();
                foreach (var button in new[] { NavWallets, NavAddressBook, NavTransactions, NavBackups, NavPhone, NavStarter, NavAbout, NavHelp, NavSettings })
                {
                    if (button.Content is not StackPanel row || row.Children[0] is not FrameworkElement icon)
                        throw new InvalidOperationException("Navigation icon missing.");
                    CheckNavigationLabel(button);
                    var presenter = Descendants(button).OfType<ContentPresenter>().First();
                    var bounds = icon.TransformToAncestor(presenter).TransformBounds(new Rect(0, 0, icon.ActualWidth, icon.ActualHeight));
                    if (bounds.Left < -.5 || bounds.Right > presenter.ActualWidth + .5)
                        throw new InvalidOperationException("Compact navigation clips its icon.");
                }
                foreach (var header in Descendants(recordList!).OfType<System.Windows.Controls.Primitives.DataGridColumnHeader>().Where(h => h.ActualWidth > 0 && h.IsVisible && h.Column != null))
                    if (header.SeparatorVisibility != Visibility.Collapsed || header.BorderThickness != new Thickness(0,0,0,1) || Math.Abs(header.FontSize-recordList!.FontSize)>.1)
                        throw new InvalidOperationException($"Record heading style: {header.Column?.Header}, separator={header.SeparatorVisibility}, border={header.BorderThickness}, font={header.FontSize}/{recordList!.FontSize}");
                if ((CornerRadius)dashboard!.Records.GetValue(Border.CornerRadiusProperty) != new CornerRadius(0))
                    throw new InvalidOperationException("Inner table must remain square under the rounded outer surface clip.");
                if(dashboard.WorkspaceSurface.Clip is not RectangleGeometry {RadiusX:7,RadiusY:7})throw new InvalidOperationException("Wallet table rounded surface clip missing.");
                if (dashboard.Records.ActualWidth > 450 && dashboard.Records.Columns.Where(c=>c.Visibility==Visibility.Visible).Sum(c => c.ActualWidth) < dashboard.Records.ActualWidth - SystemParameters.VerticalScrollBarWidth - 2)
                    throw new InvalidOperationException("Record headings/rows must fill the available table width.");
                if(dashboard.WalletSelector.ActualWidth<120 || dashboard.Records.Columns.Count!=7 || dashboard.Records.Columns[0].Header?.ToString()!="Label" || ScrollViewer.GetHorizontalScrollBarVisibility(dashboard.Records)!=ScrollBarVisibility.Disabled)
                    throw new InvalidOperationException("Wallet selector or five-column fitted table missing.");
                if (inspector == null || moreButton == null || dashboard == null || !Descendants(inspector).OfType<ScrollViewer>().Any())
                    throw new InvalidOperationException("Details scrolling viewport missing.");
                foreach (var b in new[] { sendButton!, refreshButton!, moreButton! })
                {
                    if (b.Content is not Grid row || !row.Children.OfType<TextBlock>().Any(t => Grid.GetColumn(t) == 1 && t.TextAlignment == TextAlignment.Left))
                        throw new InvalidOperationException("Left-aligned action label required.");
                    var pos = b.TransformToAncestor(inspector).Transform(new Point());
                    if (pos.Y < 0 || pos.Y + b.ActualHeight > inspector.ActualHeight + 1 || b.ActualWidth < 120)
                        throw new InvalidOperationException("Inspector action is clipped.");
                }
                var bottom = moreButton.TransformToAncestor(inspector).Transform(new Point(0, moreButton.ActualHeight));
                if (Math.Abs(bottom.Y - inspector.ActualHeight) > 1)
                    throw new InvalidOperationException("Actions must be pinned to the bottom.");
                if (Selected != null && dashboard.RecordMetadata.Visibility != Visibility.Visible)
                    throw new InvalidOperationException("Compact wallet inspector hid its metadata at a supported size.");
                if (dashboard.RecordMetadata.Visibility == Visibility.Visible && Selected != null)
                {
                    var infoBottom = dashboard.InspectorInfo.TransformToAncestor(inspector).Transform(new Point(0, dashboard.InspectorInfo.ActualHeight));
                    var actionsTop = dashboard.RecordActions.TransformToAncestor(inspector).Transform(new Point());
                    if (infoBottom.Y > actionsTop.Y + 1)
                        {
                        Save("ui-wpf-inspector-overlap.png");
                        throw new InvalidOperationException($"Record details overlap actions: scale={TextScale.Factor}, window={Width}x{Height}, card={dashboard.InspectorCard.ActualHeight}, inspector={inspector.ActualHeight}, infoBottom={infoBottom.Y}, actionsTop={actionsTop.Y}, desiredInfo={dashboard.InspectorInfo.DesiredSize.Height}, desiredActions={dashboard.RecordActions.DesiredSize.Height}, label={dashboard.RecordLabel.Visibility}, padding={dashboard.InspectorCard.Padding}.");
                    }
                }
            }
            async Task WaitForDashboardVisuals()
            {
                // Native Fluent templates can materialize their headers on a
                // later dispatcher turn after theme, navigation or text-size
                // changes. Check actual readiness, not an arbitrary short sleep.
                var clock = System.Diagnostics.Stopwatch.StartNew();
                while (clock.Elapsed < TimeSpan.FromSeconds(2))
                {
                    await Dispatcher.InvokeAsync(() => UpdateLayout(), System.Windows.Threading.DispatcherPriority.ContextIdle);
                    if(dashboard?.WalletSelector.IsVisible==true && dashboard.WalletSelector.ActualWidth>0){SetWalletInspector(true);UpdateLayout();return;}
                    await Task.Delay(16);
                }
                Save("ui-wpf-readiness-error.png");
                throw new InvalidOperationException($"Wallet header not ready: page={page}, busy={busy}, currentDashboard={ReferenceEquals(dashboard, ContentHost.Content)}, content={ContentHost.Content?.GetType().Name}, records={records.Count}, view={dashboard?.IsVisible}/{dashboard?.ActualWidth}/{dashboard?.ActualHeight}, workspace={dashboard?.WorkspaceColumns.Visibility}, scale={TextScale.Factor}.");
            }
            await CheckFormActionsUi(Save);
            await CheckFormPolishUi(Save);
            await CheckImportRetryUi(Save);

            foreach (double textScale in new[] { 1d, 1.5, 2.25 })
            {
                TextScale.Apply(this, textScale);
                Width = 900;
                Height = 640;
                Navigate("wallets");
                await Task.Delay(50);
                await Dispatcher.InvokeAsync(() => UpdateLayout(), System.Windows.Threading.DispatcherPriority.ContextIdle);
                UpdateLayout();
                await WaitForDashboardVisuals();
                CheckInspector();
                Save("ui-wpf-minimum-text-" + textScale.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".png");
                foreach (double height in new[] { 680d, 700, 720 })
                {
                    Height = height;
                    await Dispatcher.InvokeAsync(() => UpdateLayout(), System.Windows.Threading.DispatcherPriority.ContextIdle);
                    CheckInspector();
                }
            }
            TextScale.Apply(this, 1); Width = 1120; Height = 720;
            CheckPortfolioAndToolbar(Save);
            await CheckProfileFooterUi(Save);
            await CheckReceiveCryptoUi(Save);
            Program.UiStage("list checks");await CheckPolish0329Ui(Save);
            Program.UiStage("transaction checks");await CheckTransactions0332(Save);

            await CheckAddressBookUi(Save);
            Navigate("wallets");
            UpdateLayout();
            if (recordList?.FontSize != 14 || pageSearch?.MinHeight > 36 || Workspace.NavigationWidth > 208)
                throw new InvalidOperationException("Compact native density was not applied.");
            var gridPeer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(recordList!);
            if (gridPeer?.GetPattern(System.Windows.Automation.Peers.PatternInterface.Grid) == null)
                throw new InvalidOperationException("Native grid accessibility missing.");
            var walletScopes=dashboard!.WalletSelector.Items.OfType<WalletScope>().ToArray();
            if(walletScopes.Length!=4||!walletScopes.Any(s=>s.Id=="status:unverified"))throw new InvalidOperationException("Wallet selector missing groups or the session-verification filter.");
            dashboard.WalletSelector.SelectedValue=walletScopes.Single(s=>s.Name=="Personal").Id;UpdateLayout();
            if(recordList!.Items.Count!=4)throw new InvalidOperationException("Personal filter failed.");
            dashboard.WalletSelector.SelectedValue=walletScopes.Single(s=>s.Name=="Reserve").Id;UpdateLayout();
            if(recordList.Items.Count!=3)throw new InvalidOperationException("Reserve filter failed.");
            var filterSize = dashboard.WalletSelector.RenderSize;
            var searchSize = dashboard.SearchBox.RenderSize;
            dashboard.WalletSelector.SelectedValue="status:unverified";UpdateLayout();
            if (dashboard.WalletSelector.RenderSize != filterSize || dashboard.SearchBox.RenderSize != searchSize ||
                !Descendants(dashboard.WalletSelector).OfType<TextBlock>().Any(label =>
                    label.Text == "Not verified this session" && label.TextWrapping == TextWrapping.NoWrap &&
                    label.TextTrimming == TextTrimming.CharacterEllipsis))
                throw new InvalidOperationException("Long wallet filters must stay on one line without resizing the toolbar.");
            Save("ui-wpf-wallet-filter-long.png");
            if(recordList.Items.Count!=records.Keys.Count(id=>!verified.Contains(id)))throw new InvalidOperationException("Session-verification filter did not match key approval state.");
            dashboard.WalletSelector.SelectedValue="all";UpdateLayout();
            if(recordList.Items.Count!=7)throw new InvalidOperationException("All-wallet filter failed.");
            recordList.SelectedItem=recordList.Items.Cast<WalletRow>().Single(f=>f.Network=="Monero");UpdateLayout();
            if(Selected==null||Network(Selected)!="monero")throw new InvalidOperationException("Row selection failed.");
            pageSearch!.Text = "no-such-record";
            UpdateLayout();
            if (recordList.Items.Count != 0 || sendButton!.IsEnabled || moreButton!.IsEnabled)
                throw new InvalidOperationException("Empty-result actions must be disabled.");
            pageSearch.Text = "";
            UpdateLayout();
            Width = Math.Min(1280, SystemParameters.WorkArea.Width);
            Height = Math.Min(800, SystemParameters.WorkArea.Height);
            foreach (bool dark in new[] { false, true })
            {
                FluentTheme.Apply(this, dark, false);
                Navigate("wallets");
                UpdateLayout();
                await WaitForDashboardVisuals();
                CheckInspector();
                Save("ui-wpf-" + (dark ? "dark" : "light") + ".png");
                Topmost = true;
                Activate();
                await Task.Delay(150);
                ScreenCapture.Save(this, Path.Combine(AppContext.BaseDirectory, "ui-wpf-actual-" + (dark ? "dark" : "light") + ".png"));
                ShowMore();
                await Task.Delay(100);
                if (moreButton?.ContextMenu is not { IsOpen: true } menu || menu.Items.Count < 4)
                    throw new InvalidOperationException("More menu failed.");
                ScreenCapture.Save(this, Path.Combine(AppContext.BaseDirectory, "ui-wpf-more-" + (dark ? "dark" : "light") + ".png"));
                menu.IsOpen = false;
                // Changing native window Z-order can asynchronously dismiss a
                // context popup. Restore it after the popup interaction, not
                // between opening the menu and observing its native state.
                Topmost = false;
                foreach (string target in new[] { "backups", "phone", "settings", "storage", "connection", "appearance", "providers", "about", "help", "import", "create", "history" })
                {
                    Navigate(target);
                    if (target == "history")
                    {
                        // Await the full page render, not just the core process's
                        // busy flag; its UI continuation can still be queued.
                        await navigationTask.WaitAsync(TimeSpan.FromSeconds(15));
                    }
                    UpdateLayout();
                    if (target == "help")
                    {
                        double previousHeight = Height;
                        Height = 640; UpdateLayout();
                        var helpIndex = Descendants(ContentHost).OfType<ListBox>().Single();
                        helpIndex.SelectedItem = helpIndex.Items.Cast<ListBoxItem>().OrderByDescending(i => ((JsonElement)i.Tag).ToString().Length).First();
                        System.Windows.Controls.Primitives.ScrollBar[] helpBars = [];
                        var idleWait = System.Diagnostics.Stopwatch.StartNew();
                        do
                        {
                            await Task.Delay(100);
                            UpdateLayout();
                            helpBars = Descendants(ContentHost).OfType<System.Windows.Controls.Primitives.ScrollBar>().Where(b => b.Orientation == Orientation.Vertical && b.Visibility == Visibility.Visible).ToArray();
                            if (helpBars.Length == 2 && helpBars.All(b => b.Opacity == 0)) break;
                        } while (idleWait.Elapsed < TimeSpan.FromSeconds(4));
                        Save("ui-wpf-help-idle-check.png");
                        if (helpBars.Length != 2 || helpBars.Any(b => b.Opacity != 0)) throw new InvalidOperationException("Help scrollbars must hide while idle: " + string.Join(", ", helpBars.Select(b => $"{b.Name}:{b.Opacity}:hover={b.IsMouseOver}:focus={b.IsKeyboardFocusWithin}")));
                        var helpSearch = Descendants(ContentHost).OfType<TextBox>().Single();
                        if (System.Windows.Automation.AutomationProperties.GetName(helpSearch) != "Search help") throw new InvalidOperationException("Placeholder search must retain its accessible name.");
                        helpSearch.Text = "no topic matches this synthetic filter"; UpdateLayout();
                        if (Descendants(ContentHost).OfType<TextBlock>().Any(t => t.Text == "Search help..." && t.IsVisible)) throw new InvalidOperationException("Help placeholder did not hide on input.");
                        helpSearch.Clear(); UpdateLayout();
                        helpIndex.SelectedItem = helpIndex.Items.Cast<ListBoxItem>().OrderByDescending(i => ((JsonElement)i.Tag).ToString().Length).First();
                        UpdateLayout();
                        var articleScroll = Descendants(ContentHost).OfType<ScrollViewer>().Last();
                        articleScroll.ScrollToVerticalOffset(60);
                        await Task.Delay(50); UpdateLayout();
                        if (!helpBars.Any(b => b.Opacity == 1)) throw new InvalidOperationException("Native help scrollbar must reappear while scrolling.");
                        Save("ui-wpf-help-scrolling-" + (dark ? "dark" : "light") + ".png");
                        articleScroll.ScrollToTop(); helpIndex.SelectedIndex = 0; Height = previousHeight; await Task.Delay(1700); UpdateLayout();
                    }
                    Save("ui-wpf-" + target + (dark ? "-dark" : "-light") + ".png");
                    if (Application.Current.Windows.OfType<Window>().Count(w=>w.IsVisible) != 1)
                        throw new InvalidOperationException("Navigation opened another window.");
                }
            }
            FluentTheme.Apply(this, false, false);
            foreach (var setting in new[] { ("App theme", "App theme") })
            {
                Navigate("settings"); UpdateLayout();
                Descendants(ContentHost).OfType<Button>().Single(b => System.Windows.Automation.AutomationProperties.GetName(b) == setting.Item1).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                UpdateLayout();
                if (PageTitle.Text != setting.Item2 || !BackButton.IsVisible || Application.Current.Windows.OfType<Window>().Count(w=>w.IsVisible) != 1) throw new InvalidOperationException("Setting did not open inside Content with a Back action.");
                BackButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); UpdateLayout();
                if (PageTitle.Text != "Settings") throw new InvalidOperationException("Settings Back action did not return to Settings.");
            }
            TextScale.Apply(this, 1);
            Width = Math.Min(1280, SystemParameters.WorkArea.Width);
            Height = Math.Min(800, SystemParameters.WorkArea.Height);
            {
                bool oldPaired = paired, oldCompiled = tpmShortCompiled, oldEnabled = tpmShortEnabled, oldMaster=masterPasswordConfigured;
                try
                {
                    paired = false; tpmShortCompiled = true; tpmShortEnabled = false;masterPasswordConfigured=true;
                    Navigate("phone"); UpdateLayout();
                    if (!Descendants(ContentHost).OfType<Button>().Any(b => System.Windows.Automation.AutomationProperties.GetName(b) == "Connect phone")) throw new InvalidOperationException("Unified setup wizard is missing its start action.");
                    Save("ui-wpf-setup-start.png");
                    paired = true; Navigate("phone"); UpdateLayout();
                    if (!Descendants(ContentHost).OfType<Button>().Any(b => System.Windows.Automation.AutomationProperties.GetName(b) == "Connect phone")) throw new InvalidOperationException("Existing pair must resume setup without re-pairing.");
                    Save("ui-wpf-setup-resume.png");
                    ShowSetupWizard(error: "Cancelled or expired. Create a new request."); UpdateLayout();
                    Save("ui-wpf-setup-retry.png");
                    bool savedOfflineCreation = offlineCreationAvailable;
                    offlineCreationAvailable = false;
                    Navigate("create"); UpdateLayout(); Save("ui-wpf-create-setup-required.png");
                    Navigate("import"); UpdateLayout(); Save("ui-wpf-import-setup-required.png");
                    offlineCreationAvailable = savedOfflineCreation;
                    Navigate("phone");
                    ShowSetupWizard(true); UpdateLayout();
                    if (!Descendants(ContentHost).OfType<TextBlock>().Any(t => t.Text == "Your phone is ready")) throw new InvalidOperationException("Setup completion must be explicit.");
                    var actions = Descendants(ContentHost).OfType<Button>().Select(System.Windows.Automation.AutomationProperties.GetName).ToArray();
                    if (actions.Contains("Create a wallet") || !actions.Contains("Go to wallets"))
                        throw new InvalidOperationException("Completed phone setup must lead to Wallets.");
                    Save("ui-wpf-setup-done.png");
                    operation = new CancellationTokenSource(); setupWizardActive = true;
                    var fixture = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "setup-unified-fixture.public.json")))!;
                    if (fixture["crypto_roundtrip_verified"]?.GetValue<bool>() != true) throw new InvalidOperationException("Unified setup fixture was not verified by the core.");
                    var request = fixture["event"]!.AsObject();
                    string hash = Text(request["request_hash"]);
                    var frames = request["frames"]!.AsArray().Select(f => f!.GetValue<string>()).ToArray();
                    if (ReadPairIdentity(frames) != FormatPcIdentity(Text(fixture["desktop_public"]))) throw new InvalidOperationException("Unified USB identity does not match actual Rust challenge.");
                    var corrupted = (string[])frames.Clone(); corrupted[0] += "x";
                    bool rejected = false;
                    try { ReadPairIdentity(corrupted); } catch (Exception e) when (e is InvalidDataException or System.Text.Json.JsonException) { rejected = true; }
                    if (!rejected) throw new InvalidOperationException("Corrupted pairing frame was accepted.");
                    // A valid checksum must not make an unsupported protocol or bad identity acceptable.
                    string[] FrameIdentity(string protocol, string publicKey)
                    {
                        var body = System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { protocol, desktop_public = publicKey }));
                        string checksum = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(body));
                        return ["WVQR1|" + Guid.NewGuid() + "|0|1|" + checksum + "|" + Convert.ToBase64String(body)];
                    }
                    foreach (var bad in new[] { FrameIdentity("WalletVault/ManualPair/7", Text(fixture["desktop_public"])), FrameIdentity("WalletVault/ManualPair/6", "not-a-public-key"), new[] { frames[0], frames[0] } })
                    {
                        rejected = false;
                        try { ReadPairIdentity(bad); } catch (InvalidDataException) { rejected = true; }
                        if (!rejected) throw new InvalidOperationException("Invalid pairing identity/envelope accepted.");
                    }
                    var pending = ShowQr(request);
                    var view = Descendants(PageHost).OfType<PhoneAuthorization>().Single(); UpdateLayout();
                    var setupFlow = (WizardFlowPage)PageHost.Content;
                    setupFlow.MoveTo(1, "Waiting for approval", true);
                    UpdateLayout();
                    if (view.Visibility != Visibility.Collapsed || view.RequestCard.IsVisible)
                        throw new InvalidOperationException("Pending USB pairing must not reserve an empty request card.");
                    string synthetic = Text(fixture["response_file"]);
                    if (!view.LoadResponseFile(System.Text.Encoding.UTF8.GetBytes(synthetic), hash)) throw new InvalidOperationException("Setup comparison fixture was not accepted.");
                    view.ShowSetupComparison(); UpdateLayout();
                    if (view.RequestCard.IsVisible || !view.FileCode.IsVisible || !view.Submit.IsVisible)
                        throw new InvalidOperationException("USB pairing must show the comparison without an empty request card.");
                    Save("ui-wpf-setup-compare.png");
                    if (view.FileCompared.IsChecked == true || pending.IsCompleted || !view.Submit.IsEnabled || view.Identity.IsVisible || view.ManualImport.IsVisible || view.ManualExport.IsVisible) throw new InvalidOperationException($"Setup must require explicit comparison without technical clutter: checked={view.FileCompared.IsChecked}, completed={pending.IsCompleted}, enabled={view.Submit.IsEnabled}, identity={view.Identity.IsVisible}, import={view.ManualImport.IsVisible}, export={view.ManualExport.IsVisible}.");
                    view.Submit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    if (JsonNode.Parse(await pending)!["file_compared"]?.GetValue<bool>() != true) throw new InvalidOperationException("The user's setup comparison was not passed to cryptographic verification.");
                }
                finally { setupWizardActive = false; operation?.Dispose(); operation = null; paired = oldPaired; tpmShortCompiled = oldCompiled; tpmShortEnabled = oldEnabled;masterPasswordConfigured=oldMaster; }
            }
            Navigate("wallets");
            UpdateLayout();
            Navigate("phone");
            var beforeConfirmation = PageHost.Content;
            var confirmationTask = Ask("Synthetic confirmation", "No data will be changed.");
            UpdateLayout();
            var cancelChoice = Descendants(ContentHost).OfType<Button>().Single(b => System.Windows.Automation.AutomationProperties.GetName(b) == Ui.Get("Ui_ServicePages_053"));
            cancelChoice.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (await confirmationTask || !ReferenceEquals(beforeConfirmation, PageHost.Content) || PageTitle.Text != "Security")
                throw new InvalidOperationException("Cancelling an inline confirmation did not restore its page.");
            offlineCreationAvailable = true;
            masterPasswordConfigured = false;
            paired = true;
            Navigate("create");
            UpdateLayout();
            if(Descendants(ContentHost).OfType<PasswordBox>().Any())throw new InvalidOperationException("Key creation must require explicit PC password onboarding first.");
            masterPasswordConfigured = true;
            Navigate("create");
            UpdateLayout();
            if (Descendants(ContentHost).OfType<PasswordBox>().Count() != 1)
                throw new InvalidOperationException("Existing vault must request one common password, never a new per-record password.");
            var creationName=Descendants(ContentHost).OfType<TextBox>().Single(c=>System.Windows.Automation.AutomationProperties.GetName(c)=="Wallet name");
            var creationWallet=Descendants(ContentHost).OfType<ComboBox>().First();creationName.Text="New wallet draft";
            creationWallet.SelectedIndex=1;UpdateLayout();if(creationName.Visibility!=Visibility.Collapsed||creationName.IsEnabled)throw new InvalidOperationException("Existing wallet shows an editable Wallet name field.");
            creationWallet.SelectedIndex=0;UpdateLayout();if(!creationName.IsVisible||creationName.Text!="New wallet draft")throw new InvalidOperationException("New wallet name or draft was lost on selection change.");
            var createButton=Descendants(ContentHost).OfType<Button>().Single(b=>System.Windows.Automation.AutomationProperties.GetName(b)=="Create selected keys");if(createButton.HorizontalAlignment!=HorizontalAlignment.Left)throw new InvalidOperationException("Create key action still occupies the full form width.");
            Save("ui-wpf-create-form.png");
            ShowPasswordChange();
            UpdateLayout();
            if (Descendants(ContentHost).OfType<PasswordBox>().Count() != 3)
                throw new InvalidOperationException("Whole-vault password change form missing.");
            Save("ui-wpf-change-common-password.png");
            Navigate("backups");
            UpdateLayout();
            var backupButtons = Descendants(ContentHost).OfType<Button>().Select(b => System.Windows.Automation.AutomationProperties.GetName(b)).ToArray();
            if (!backupButtons.SequenceEqual(new[]{"Create full backup","Restore full backup","Restore full backup from SFTP","Check backup structure"}))
                throw new InvalidOperationException("Only full-profile backup may be offered.");
            Save("ui-wpf-full-backup.png");
            var backupActions = Descendants(ContentHost).OfType<Button>().ToArray();
            for (int i = 1; i < backupActions.Length; i++)
            {
                var previous = backupActions[i - 1];
                var offset = backupActions[i].TranslatePoint(new Point(), previous);
                if (Math.Abs(offset.Y) < 1 && Math.Abs(offset.X - previous.ActualWidth - VerticalBlockPanel.Gap) > 1)
                    throw new InvalidOperationException("Backup actions lost their standard horizontal gap.");
            }
            if (activityHub is { } backupHub)
            {
                var request = backupHub.Start("backup_readiness");
                backupHub.Finish(request, ActivityOutcome.Cancelled);
                Navigate("settings");
                OpenActivityContext(request, "settings");
                UpdateLayout();
                if (page != "backups") throw new InvalidOperationException("Backup activity opened the wrong page.");
            }
            var previousSetup = (paired, masterPasswordConfigured);
            paired = masterPasswordConfigured = true;
            Descendants(ContentHost).OfType<Button>().First().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            UpdateLayout();
            if (busy || !Descendants(ContentHost).OfType<ComboBox>().Any(box => Equals(box.SelectedItem, "Local file")))
                throw new InvalidOperationException("Backup destination did not open immediately.");
            (paired, masterPasswordConfigured) = previousSetup;
            Navigate("backups");
            // Standard caption is owned by the OS; maximize/restore uses system commands.
            SystemCommands.MaximizeWindow(this);
            await Task.Delay(100);
            if (WindowState != WindowState.Maximized)
                throw new InvalidOperationException("Native maximize failed.");
            SystemCommands.RestoreWindow(this);
            await Task.Delay(100);
            if (WindowState != WindowState.Normal)
                throw new InvalidOperationException("Native restore failed.");
            var shortEditor = new ManualResponseInput { ShortCode = true };
            FormBody("Short response test", "Synthetic 12-character response; no financial key.").Children.Add(shortEditor);
            shortEditor.CodeBox.Text = "WV3CABCDEFGH";
            if (shortEditor.CodeBox.Text != "WV3C ABCD EFGH" || !shortEditor.TryGetResponse(out var shortValue) || shortValue != "WV3CABCDEFGH" || shortEditor.EncodingChoice.Visibility != Visibility.Collapsed) throw new InvalidOperationException("Short response omitted code bytes or exposed a prefix selector.");
            shortEditor.CodeBox.Text = "WV3C ABC0 EFGH";
            if (shortEditor.TryGetResponse(out _)) throw new InvalidOperationException("Invalid short-code digit accepted.");
            shortEditor.CodeBox.Text = "WV3C ABCD EFGH";
            UpdateLayout(); Save("ui-wpf-short-response.png");
            var editor = new ManualResponseInput { Pairing = true };
            FormBody("Transcription test", "Public deterministic test response; no key.").Children.Add(editor);
            string code = SyntheticResponse(48);
            // Emulate typing through native selection insertion, including group-boundary caret moves.
            foreach (char character in code)
            {
                editor.CodeBox.SelectedText = character.ToString();
                editor.CodeBox.CaretIndex = editor.CodeBox.Text.Length;
            }
            if (editor.CodeBox.Text != ManualResponseCode.Group(code))
                throw new InvalidOperationException("Character-by-character grouping changed the response.");
            editor.CodeBox.Select(5, 1);
            editor.CodeBox.SelectedText = "Z";
            if (ManualResponseCode.Body(editor.CodeBox.Text)[4] != 'Z')
                throw new InvalidOperationException("Editing an individual group changed the wrong character.");
            editor.CodeBox.Text = "WV3C " + code.ToLowerInvariant();
            UpdateLayout();
            if (editor.CodeBox.Text != ManualResponseCode.Group(code) || !editor.TryGetResponse(out var response) || response != "WV3C " + ManualResponseCode.Group(code))
                throw new InvalidOperationException("Visible grouped response normalization failed.");
            editor.CodeBox.Text = code[..^1];
            if (editor.TryGetResponse(out _))
                throw new InvalidOperationException("Incomplete response accepted.");
            editor.CodeBox.Text = (code[0] == 'A' ? "B" : "A") + code[1..];
            if (editor.TryGetResponse(out _))
                throw new InvalidOperationException("Mistyped response accepted.");
            if (!editor.EntryRules.Text.Contains("Do not type WV3C") || !editor.EntryRules.Text.Contains("0 (zero)") || !editor.EntryRules.Text.Contains("O and I are letters"))
                throw new InvalidOperationException("Response entry rules are not visible before typing.");
            editor.CodeBox.Text = "0" + code[1..];
            if (editor.TryGetResponse(out _))
                throw new InvalidOperationException("Invalid alphabet accepted.");
            if (ManualResponseCode.Validate(SyntheticResponse(80), 80) != null || ManualResponseCode.Validate(SyntheticResponse(145), 145) != null)
                throw new InvalidOperationException("Action response length unsupported.");
            editor.Clear();
            if (editor.CodeBox.Text.Length != 0)
                throw new InvalidOperationException("Response did not clear.");
            string oldRoot = CoreClient.DataRoot, tempRoot = Path.Combine(Path.GetTempPath(), "WalletVault-ui034-" + Guid.NewGuid().ToString("N"));
            try
            {
                CoreClient.DataRoot = tempRoot;
                await core.ExecuteAsync(new(){["action"]="set_pc_password",["password"]="Synthetic native pairing password 0320"});
                FluentTheme.SetFileTransport(false);
                paired = false; // Only the synthetic fixture is marked paired for dashboard rendering.
                var attempt = Pair();
                var limit = System.Diagnostics.Stopwatch.StartNew();
                while (!Descendants(PageHost).OfType<PhoneAuthorization>().Any() && !attempt.IsCompleted && limit.Elapsed < TimeSpan.FromSeconds(30))
                    await Task.Delay(50);
                if (Descendants(PageHost).OfType<PhoneAuthorization>().SingleOrDefault() is not {} approval || !busy || NavWallets.IsEnabled)
                    throw new InvalidOperationException($"Actual CLI inline pairing page missing: state={attempt.Status}, busy={busy}, failure={lastOperationFailure}, status={Status.Text}, info={InfoText.Text}.");
                if (approval.Identity.Text.Replace(" ", "").Replace("\n", "").Length != 64)
                    throw new InvalidOperationException("Comparable PC identity missing.");
                if (!System.Windows.Automation.AutomationProperties.GetName(approval.Identity).Contains(approval.Identity.Text,StringComparison.Ordinal))
                    throw new InvalidOperationException("The whole comparable PC identity must be available to UI Automation.");
                FluentTheme.SetFileTransport(false);
                string modernCode = SyntheticResponse(80);
                if (approval.Response.PayloadLength != 80)
                    throw new InvalidOperationException("Offline creation public-key enrollment length missing.");
                approval.Response.CodeBox.Text = modernCode[..^1];
                approval.Submit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (attempt.IsCompleted || approval.Response.EntryError.Visibility != Visibility.Visible)
                    throw new InvalidOperationException("Transcription error must retain the same active QR.");
                Save("ui-wpf-pair-entry.png");
                approval.Response.CodeBox.Text = modernCode;
                approval.Submit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); // Valid CRC, invalid authentication.
                await attempt.WaitAsync(TimeSpan.FromSeconds(30));
                UpdateLayout();
                if (ErrorOverlay.Visibility != Visibility.Visible || !ErrorPromptMessage.Text.Contains("Phone was not paired") || !ErrorPromptMessage.Text.Contains("authenticated"))
                    throw new InvalidOperationException("Pairing failure was lost during refresh.");
                if (File.Exists(Path.Combine(tempRoot, "phone.pairing")) || File.Exists(Path.Combine(tempRoot, "pair.pending")))
                    throw new InvalidOperationException("Invalid response changed pairing state.");
                Save("ui-wpf-pair-failure.png");
                ErrorPromptOk.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await Task.Delay(30);
            }
            finally { CoreClient.DataRoot = oldRoot; if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); }
            {
                InfoBar.Visibility = Visibility.Collapsed;
                Status.Text = "Ready";
                operation = new CancellationTokenSource();
                string hash = new string('a', 64);
                var fileTask = ShowQr(new JsonObject { ["frames"] = new JsonArray("public-test-frame"), ["purpose"] = "verify", ["file_comparison_required"] = true, ["response_transport"] = "encrypted_usb_file", ["request_file"] = "public-test-request", ["request_hash"] = hash, ["remaining_ms"] = 600000 });
                UpdateLayout();
                var fileWizard = (WizardFlowPage)PageHost.Content;
                var fileView = Descendants(fileWizard).OfType<PhoneAuthorization>().Single();
                if (fileView.QrButton.Visibility != Visibility.Collapsed || fileView.Response.Visibility != Visibility.Collapsed || fileWizard.ManualCard.Visibility != Visibility.Visible || fileView.FileReturn.Visibility != Visibility.Visible || fileView.Submit.IsEnabled)
                    throw new InvalidOperationException("USB-only authorization unexpectedly requires QR or typed code.");
                Save("ui-wpf-usb-request.png");
                string synthetic = JsonSerializer.Serialize(new
                {
                    protocol = "WalletVault/USBResponse/1",
                    request_hash = hash,
                    kem_ciphertext = "synthetic-display-only",
                    nonce = "synthetic-display-only",
                    ciphertext = "synthetic-display-only"
                });
                if (fileView.LoadResponseFile(System.Text.Encoding.UTF8.GetBytes(synthetic), new string('b', 64)) || fileView.SelectedResponseFile != null)
                    throw new InvalidOperationException("Different-session response accepted by file chooser.");
                if (fileView.LoadResponseFile(new byte[2097153], hash))
                    throw new InvalidOperationException("Oversized response accepted.");
                if (!fileView.LoadResponseFile(System.Text.Encoding.UTF8.GetBytes(synthetic), hash) || fileView.FileCode.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length != 8 || fileView.Submit.IsEnabled)
                    throw new InvalidOperationException("USB response comparison guard missing.");
                fileView.FileCompared.IsChecked = true;
                if (!fileView.Submit.IsEnabled)
                    throw new InvalidOperationException("Compared response could not be submitted.");
                Save("ui-wpf-usb-response.png");
                fileView.Submit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var returned = JsonNode.Parse(await fileTask)!;
                if (returned["file_compared"]?.GetValue<bool>() != true || returned["response"]?.GetValue<string>() != synthetic)
                    throw new InvalidOperationException("USB response changed between selection and import.");
                FluentTheme.SetFileTransport(true);
                Navigate("phone");
                UpdateLayout();
                Save("ui-wpf-transport-choice.png");
                FluentTheme.SetFileTransport(false);
                operation.Dispose();
                operation = null;
            }
            {
                string usbTest = Path.Combine(Path.GetTempPath(), "WalletVault-auto-usb-test-" + Guid.NewGuid().ToString("N"));
                string usbFolder = Path.Combine(usbTest, "Download", "WalletVault");
                Directory.CreateDirectory(usbFolder);
                string wait = Guid.NewGuid().ToString();
                var fixture = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "setup-unified-fixture.public.json")))!;
                string request = Text(fixture["event"]!["request_file"]);
                byte[] expected = System.Text.Encoding.UTF8.GetBytes(Text(fixture["response_file"]));
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                using var bridge = new UsbExchange();
                var target = new UsbTarget("Synthetic phone storage", usbTest, false);
                var phone = Task.Run(async () =>
                {
                    long tick = 0;
                    try
                    {
                        while (true)
                        {
                            stop.Token.ThrowIfCancellationRequested();
                            string ready = JsonSerializer.Serialize(new
                            {
                                protocol = "WalletVault/USBReady/1",
                                state = "waiting",
                                wait_id = wait,
                                tick = ++tick
                            });
                            File.WriteAllText(Path.Combine(usbFolder, "ready.tmp"), ready);
                            // The synthetic phone publishes public heartbeat metadata.
                            // Windows file scanners may briefly deny replacement even
                            // though our reader permits delete sharing. Bound this mock
                            // writer retry; never retry TPM authorization operations.
                            for (int retry = 0; ; retry++)
                            {
                                try { File.Move(Path.Combine(usbFolder, "ready.tmp"), Path.Combine(usbFolder, "WalletVault.ready"), true); break; }
                                catch (Exception e) when ((e is IOException or UnauthorizedAccessException) && retry < 9)
                                { await Task.Delay(25, stop.Token); }
                            }
                            string incoming = Path.Combine(usbFolder, "WV-" + wait + ".wvrequest");
                            if (File.Exists(incoming))
                            {
                                var parcel = JsonNode.Parse(File.ReadAllText(incoming))!;
                                if (parcel["wait_id"]!.GetValue<string>() != wait || parcel["request"]!.GetValue<string>() != request)
                                    throw new InvalidOperationException("Automatic request was altered.");
                                File.WriteAllBytes(Path.Combine(usbFolder, "WV-" + wait + ".wvresponse"), expected);
                                return;
                            }
                            await Task.Delay(100, stop.Token);
                        }
                    }
                    catch (OperationCanceledException) { }
                });
                try
                {
                    var received = await bridge.Exchange(target, request, null, stop.Token);
                    if (!received.SequenceEqual(expected))
                        throw new InvalidOperationException("Automatic USB response was altered.");
                    await phone;
                    File.Delete(Path.Combine(usbFolder, "WalletVault.ready"));
                    foreach (var f in Directory.GetFiles(usbFolder, "WV-*"))
                        File.Delete(f);
                    using var cancel = new CancellationTokenSource(250);
                    bool cancelled = false;
                    try
                    {
                        await bridge.Exchange(target, request, null, cancel.Token);
                    }
                    catch (OperationCanceledException) { cancelled = true; }
                    if (!cancelled || Directory.GetFiles(usbFolder, "*.wvrequest").Length != 0)
                        throw new InvalidOperationException("USB wrote to a phone that was not waiting.");
                    string hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(request)));
                    File.WriteAllText(Path.Combine(usbFolder, "WalletVault.ready"), JsonSerializer.Serialize(new
                    {
                        protocol = "WalletVault/USBReady/1",
                        state = "response_ready",
                        wait_id = wait,
                        tick = 1,
                        request_hash = hash
                    }));
                    File.WriteAllBytes(Path.Combine(usbFolder, "WV-" + wait + ".wvresponse"), expected);
                    var resumed = await bridge.Exchange(target, request, null, stop.Token);
                    if (!resumed.SequenceEqual(expected) || Directory.GetFiles(usbFolder, "*.wvrequest").Length != 0)
                        throw new InvalidOperationException("An exact live USB response could not resume without resending.");
                    File.Delete(Path.Combine(usbFolder, "WV-" + wait + ".wvresponse"));
                    File.WriteAllText(Path.Combine(usbFolder, "WalletVault.ready"), JsonSerializer.Serialize(new { protocol = "WalletVault/USBReady/1", state = "setup_required", wait_id = wait, tick = 2, request_hash = hash, error_code = "PHONE_SETUP_REQUIRED" }));
                    bool missingSetup = false;
                    try { await bridge.Exchange(target, request, null, stop.Token); }
                    catch (PhoneSetupRequiredException) { missingSetup = true; }
                    if (!missingSetup || Directory.GetFiles(usbFolder, "*.wvrequest").Length != 0)
                        throw new InvalidOperationException("Missing phone store must stop waiting without an authorization or new request.");
                    File.WriteAllText(Path.Combine(usbFolder, "WalletVault.ready"), JsonSerializer.Serialize(new { protocol = "WalletVault/USBReady/1", state = "processing", wait_id = wait, tick = 3, request_hash = hash }));
                    var changedWait = bridge.Exchange(target, request, null, stop.Token);
                    await Task.Delay(100);
                    File.WriteAllText(Path.Combine(usbFolder, "WalletVault.ready"), JsonSerializer.Serialize(new { protocol = "WalletVault/USBReady/1", state = "waiting", wait_id = Guid.NewGuid().ToString(), tick = 1 }));
                    bool changed = false;
                    try { await changedWait; } catch (PhoneWaitChangedException) { changed = true; }
                    if (!changed) throw new InvalidOperationException("Restarted phone waiting slot must ask for a fresh Windows session.");
                }
                finally { stop.Cancel(); await phone; Directory.Delete(usbTest, true); }
            }
            // Optional cross-platform optical fixture contains only a synthetic encrypted request.
            var opticalPath = Path.Combine(AppContext.BaseDirectory, "optical-fixture.public.json");
            if (File.Exists(opticalPath))
            {
                InfoBar.Visibility = Visibility.Collapsed;
                Status.Text = "Ready";
                var optical = JsonNode.Parse(File.ReadAllText(opticalPath))!.AsObject();
                operation = new CancellationTokenSource();
                try
                {
                    var pending = ShowQr(new JsonObject { ["frames"] = optical["frames"]!.DeepClone(), ["purpose"] = "confirm_pair", ["response_expected"] = false, ["comparison_code"] = optical["comparison_code"]!.DeepClone(), ["remaining_ms"] = 600000 });
                    var approval = Descendants(PageHost).OfType<PhoneAuthorization>().Single();
                    UpdateLayout();
                    if(approval.Response.ShortCode&&approval.Response.IsVisible){
                        UpdateLayout();
                        var responseBounds=approval.Response.TransformToAncestor(approval.ApprovalContent).TransformBounds(new Rect(approval.Response.RenderSize));
                        var actions=approval.ApprovalActions.TransformToAncestor(approval.ApprovalContent).TransformBounds(new Rect(approval.ApprovalActions.RenderSize));
                        if(Math.Abs(actions.Top-responseBounds.Bottom-12)>1)throw new InvalidOperationException("QR actions are not 12 DIP below the response input group");
                        if(approval.Submit.Parent!=approval.ApprovalActions||approval.Cancel.Parent!=approval.ApprovalActions)throw new InvalidOperationException("QR actions left the response column");
                    }
                    if (!((WizardFlowPage)PageHost.Content).WizardHeader.Countdown.Text.Contains("10:00") && !((WizardFlowPage)PageHost.Content).WizardHeader.Countdown.Text.Contains("09:59"))
                        throw new InvalidOperationException("Ten-minute UI deadline missing.");
                    if (optical["frames"]!.AsArray().Count > 1)
                    {
                        approval.Next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        if (!approval.FrameCaption.Text.StartsWith("QR 2 of "))
                            throw new InvalidOperationException("Initial pairing next part missing.");
                        approval.RestartQr.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        // DispatcherTimer runs below normal-priority continuations.
                        // Wait for the observed transition, not a 250 ms scheduling margin.
                        var advanceWait = System.Diagnostics.Stopwatch.StartNew();
                        while (approval.FrameCaption.Text.StartsWith("QR 1 of ") && advanceWait.Elapsed < TimeSpan.FromSeconds(8))
                        {
                            await Task.Delay(50);
                            await Dispatcher.InvokeAsync(() => UpdateLayout(), System.Windows.Threading.DispatcherPriority.ContextIdle);
                        }
                        if (!approval.FrameCaption.Text.StartsWith("QR 2 of "))
                            throw new InvalidOperationException("Initial pairing carousel must advance automatically.");
                        approval.RestartQr.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        if (!approval.FrameCaption.Text.StartsWith("QR 1 of ") || ((WizardFlowPage)PageHost.Content).WizardHeader.Countdown.Text.Contains("10:00"))
                            throw new InvalidOperationException("Initial pairing restart must preserve session deadline.");
                    }
                    int index = 0;
                    foreach (var frame in optical["frames"]!.AsArray())
                    {
                        approval.Qr.Source = QrImage(frame!.GetValue<string>());
                        UpdateLayout();
                        var image = new RenderTargetBitmap((int)Math.Ceiling(approval.Qr.ActualWidth), (int)Math.Ceiling(approval.Qr.ActualHeight), 96, 96, PixelFormats.Pbgra32);
                        image.Render(approval.Qr);
                        var encoder = new PngBitmapEncoder();
                        encoder.Frames.Add(BitmapFrame.Create(image));
                        using var output = File.Create(Path.Combine(AppContext.BaseDirectory, $"ui-wpf-optical-frame-{index++}.png"));
                        encoder.Save(output);
                    }
                    Save("ui-wpf-confirm-qr.png");
                    approval.QrButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    UpdateLayout();
                    if (approval.ZoomPanel.Visibility != Visibility.Visible || approval.AuthorizationColumns.IsEnabled || approval.ZoomQr.ActualWidth <= approval.Qr.ActualWidth)
                        throw new InvalidOperationException("Inline QR enlargement missing.");
                    Save("ui-wpf-confirm-qr-expanded.png");
                    if (!approval.CloseEnlargedQr() || approval.ZoomPanel.Visibility != Visibility.Collapsed || !approval.AuthorizationColumns.IsEnabled)
                        throw new InvalidOperationException("Closing QR enlargement must retain the approval session.");
                    approval.Submit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await pending;
                }
                finally { operation.Dispose(); operation = null; }
            }
            var tpmOpticalPath = Path.Combine(AppContext.BaseDirectory, "tpm-fixture.public.json");
            if (File.Exists(tpmOpticalPath))
            {
                var optical = JsonNode.Parse(File.ReadAllText(tpmOpticalPath))!.AsObject();
                operation = new CancellationTokenSource();
                try
                {
                    Navigate("wallets");Width=900;Height=640;UpdateLayout();
                    paymentApprovalSummary = "Network: Solana\nAmount: 0.01 SOL\nSender: synthetic-public-sender\nRecipient: synthetic-public-recipient\nFee: 0.000005 SOL";
                    var pending = ShowQr(new JsonObject { ["frames"] = optical["frames"]!.DeepClone(), ["purpose"] = "sign", ["response_expected"] = true, ["response_characters"] = 12, ["remaining_ms"] = 600000 });
                    var approval = Descendants(PageHost).OfType<PhoneAuthorization>().Single();
                    UpdateLayout();
                    if (!approval.ZoomPanel.IsVisible || approval.AuthorizationColumns.IsVisible)
                        throw new InvalidOperationException("Daily compact QR must open in the enlarged view.");
                    Save("ui-wpf-tpm-approval-default-enlarged.png");
                    var singleSource = approval.Qr.Source;
                    var enter = approval.CloseZoom.TranslatePoint(new Point(), approval.ZoomQr);
                    if (approval.ZoomTitle.Text != "Scan QR" || approval.ZoomPanel.Padding != (Thickness)FindResource("StandardCardPadding") ||
                        Math.Abs(enter.Y - approval.ZoomQr.ActualHeight - 16) > 1 ||
                        Math.Abs(enter.X * 2 + approval.CloseZoom.ActualWidth - approval.ZoomQr.ActualWidth) > 2)
                        throw new InvalidOperationException("The response action must be centered under the QR.");
                    approval.CloseZoom.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    UpdateLayout();
                    if (!approval.ShowQrCode.IsVisible || approval.QrButton.IsVisible || approval.QrHint.IsVisible ||
                        approval.ZoomQr.IsVisible || !approval.Response.CodeBox.IsVisible ||
                        approval.RequestCard.ActualHeight > approval.ShowQrCode.ActualHeight + 36)
                        throw new InvalidOperationException("Only Show QR code should remain in the scan card.");
                    if (!approval.PaymentSummary.IsVisible || approval.PaymentSummaryText.Text != paymentApprovalSummary) throw new InvalidOperationException("PC payment QR is missing comparison details.");
                    if (!approval.Response.ShortCode || !approval.Instructions.Text.Contains("12-character response"))
                        throw new InvalidOperationException("Short TPM response instructions missing.");
                    if (optical["frames"]!.AsArray().Count != 1 || approval.Paging.Visibility != Visibility.Collapsed || approval.FrameCaption.Text.Length!=0)
                        throw new InvalidOperationException("Daily approval must have exactly one QR, no sequence.");
                    approval.Response.CodeBox.Text = "ABCD";
                    approval.ShowQrCode.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    UpdateLayout();
                    if (!approval.ZoomQr.IsVisible || approval.Response.IsVisible)
                        throw new InvalidOperationException("Show QR code must return to the same scan.");
                    await Task.Delay(3250);
                    if (!ReferenceEquals(singleSource, approval.Qr.Source))
                        throw new InvalidOperationException("The single daily QR must stay still.");
                    var qr = approval.ZoomQr;
                    var image = new RenderTargetBitmap((int)Math.Ceiling(qr.ActualWidth), (int)Math.Ceiling(qr.ActualHeight), 96, 96, PixelFormats.Pbgra32);
                    image.Render(qr);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(image));
                    using (var output = File.Create(Path.Combine(AppContext.BaseDirectory, "ui-wpf-tpm-frame-0.png"))) encoder.Save(output);
                    Save("ui-wpf-tpm-payment-zoom.png");
                    approval.CloseEnlargedQr();
                    if (approval.Response.CodeBox.Text.Trim() != "ABCD") throw new InvalidOperationException("Scan toggle cleared the response.");
                    await Dispatcher.InvokeAsync(()=>UpdateLayout(),System.Windows.Threading.DispatcherPriority.ContextIdle);
                    if(Descendants(approval.PaymentFields).OfType<Button>().Where(b=>System.Windows.Automation.AutomationProperties.GetName(b)=="Copy").Any(b=>b.MinWidth!=0||b.HorizontalAlignment!=HorizontalAlignment.Left))throw new InvalidOperationException("Payment address copy buttons must autosize.");
                    if(approval.ApprovalScroll.ScrollableHeight>1||!approval.Submit.IsVisible)throw new InvalidOperationException("Minimum payment QR cannot scroll or hide Submit.");
                    var submitBounds=approval.Submit.TransformToAncestor(approval).TransformBounds(new Rect(approval.Submit.RenderSize));
                    if(submitBounds.Bottom>approval.ActualHeight+1)throw new InvalidOperationException("Minimum payment QR clips its Submit action.");
                    Save("ui-wpf-tpm-approval.png");
                    operation.Cancel();
                    try { await pending; } catch (TaskCanceledException) { }
                }
                finally { paymentApprovalSummary = null; operation.Dispose(); operation = null; }
            }
            await RefreshRecords(); // The earlier real-CLI negative test used an empty temporary profile.
            var savedRecords = records.ToArray();
            if (savedRecords.Length != 7) throw new InvalidOperationException("The populated-profile reset guard needs the seven real fixture records.");
            string savedSummary = Summary.Text;
            records.Clear();
            selectedId = null;
            phoneSetupMissing = true;
            Summary.Text = "0 wallets · 0 keys";
            ShowSetupWizard(); UpdateLayout();
            if (!Descendants(ContentHost).OfType<Button>().Any(b => System.Windows.Automation.AutomationProperties.GetName(b) == "Start new setup"))
                throw new InvalidOperationException("Reinstalled phone requires an explicit new-setup action on an empty profile.");
            Save("ui-wpf-reinstalled-phone-empty.png");
            var restart = RestartEmptyPhoneSetup(); UpdateLayout();
            var cancelRestart = Descendants(ContentHost).OfType<Button>().Single(b => System.Windows.Automation.AutomationProperties.GetName(b) == Ui.Get("Ui_ServicePages_053"));
            cancelRestart.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await restart;
            foreach (var record in savedRecords) records.Add(record.Key, record.Value);
            Summary.Text = savedSummary;
            ShowSetupWizard(); UpdateLayout();
            if (Descendants(ContentHost).OfType<Button>().Any(b => System.Windows.Automation.AutomationProperties.GetName(b) is "Start new setup" or "Set up a reinstalled or different phone" or "Restart incomplete setup"))
                throw new InvalidOperationException("A profile with records must never offer a pairing reset.");
            Save("ui-wpf-reinstalled-phone-records.png");
            phoneSetupMissing = false; records.Clear();
            Navigate("wallets");
            UpdateLayout();
            if (dashboard!.WorkspaceColumns.Visibility != Visibility.Collapsed || dashboard.EmptyWorkspace.Visibility != Visibility.Visible || dashboard.InspectorCard.IsVisible || Grid.GetColumnSpan(dashboard.WalletWorkspace) != 2)
                throw new InvalidOperationException("Empty wallet workspace must be one full-width panel without tree, headers or inspector.");
            var center = dashboard.EmptyWorkspace.TransformToAncestor(walletWorkspace!).Transform(new Point(dashboard.EmptyWorkspace.ActualWidth / 2, dashboard.EmptyWorkspace.ActualHeight / 2));
            if (Math.Abs(center.X - walletWorkspace!.ActualWidth / 2) > 1 || Math.Abs(center.Y - walletWorkspace.ActualHeight / 2) > 1)
                throw new InvalidOperationException("The empty Wallets state must be centered in both directions.");
            Summary.Text = "0 wallets · 0 keys";
            InfoBar.Visibility = Visibility.Collapsed;
            Status.Text = "Ready";
            if (sendButton!.IsEnabled || refreshButton!.IsEnabled || moreButton!.IsEnabled)
                throw new InvalidOperationException("Empty vault actions must all remain disabled.");
            Save("ui-wpf-empty-light.png");
            foreach (var record in savedRecords)
                records.Add(record.Key, record.Value);
            Summary.Text = savedSummary;
            ShowWallets();
            recordList!.SelectedIndex = 0;
            operation = new CancellationTokenSource();
            try
            {
                bool expired = false;
                var pending = ShowQr(new JsonObject { ["frames"] = new JsonArray("synthetic-expiry-test"), ["remaining_ms"] = 150, ["purpose"] = "verify", ["response_expected"] = true });
                UpdateLayout();
                var expiryView = Descendants(PageHost).OfType<PhoneAuthorization>().Single();
                expiryView.Response.CodeBox.Text = "ABCD EFGH";
                try
                {
                    await pending;
                }
                catch (OperationCanceledException) { expired = true; }
                if (!expired || expiryView.Response.CodeBox.Text.Length != 0 || responseInputs.Count != 0)
                    throw new InvalidOperationException("QR expiry retained the visible response.");
                expired = false;
                var prompt = PromptPassword(new JsonObject { ["remaining_ms"] = 150, ["field"] = "password" });
                secrets.Last().Password = "Synthetic-not-a-wallet-password";
                try
                {
                    await prompt;
                }
                catch (OperationCanceledException) { expired = true; }
                if (!expired || secrets.Any(p => p.Password.Length != 0))
                    throw new InvalidOperationException("Expired password not cleared.");
            }
            finally { operation.Dispose(); operation = null; ClearSecrets(); }
            if (bindingErrors.Errors.Count != 0)
                throw new InvalidOperationException("Binding errors: " + bindingErrors.Errors.Count);
            FluentTheme.SetMode(this, "dark");
            FluentTheme.Initialize(this, true);
            if (!FluentTheme.Dark)
                throw new InvalidOperationException("Theme persistence failed.");
            FluentTheme.SetMode(this, "light");
            await RefreshRecords();
            Navigate("wallets");
            bool realSftpUi=await RunStorageUiChecks();
            if(bindingErrors.Errors.Count!=0)throw new InvalidOperationException("SFTP/security binding errors: "+bindingErrors.Errors.Count);
            await CheckResetEndToEnd0336(Save);
            var report = new
            {
                sftp_settings_and_copyable_server_recipes = true,
                sftp_local_backup_checkbox_default_off_and_folder_selector = true,
                sftp_local_backup_native_save_and_reopen = realSftpUi,
                sftp_desktop_settings_survive_reopen_without_plaintext_local_settings = realSftpUi,
                sftp_failed_settings_save_locks_immediately = realSftpUi,
                sftp_actual_server_windows_ram_reopen_and_lock = realSftpUi,
                address_book_toolbar_matches_wallets_and_has_no_transient_back = true,
                send_crypto_default_fits_and_large_text_controls_are_reachable = true,
                payment_qr_displays_comparison_summary = true,
                send_fiat_units_preserve_exact_crypto_amount = true,
                send_fee_reestimated_on_amount_and_recipient_changes = true,
                wallet_network_nodes_group_all_keys = true,
                wallet_totals_deduplicate_addresses_and_mark_partial = true,
                import_wrong_password_preserves_every_field_and_uses_modal = true,
                private_key_export_requires_distinct_phone_approval_and_pc_password = true,
                private_key_reveal_hide_save_no_overwrite_and_navigation_cleanup = true,
                import_correct_retry_requires_phone_commits_once_and_clears_secrets = true,
                security_selected_reference_C = true,
                explicit_pc_password_precedes_phone_and_keys = true,
                local_app_lock_wrong_password_rejected = true,
                local_unlock_navigation_restored = true,
                startup_monero_scan_background_navigation_and_refresh_join = true,
                monero_bypasses_shared_queue_and_retry = true,
                monero_official_local_default_and_explicit_custom_provider = true,
                automatic_period_help_revision_and_owned_daemon_lifecycle = true,
                window_size_persist_restore_and_screen_clamp = true,
                unlock_selected_reference_wide_form = true,
                unlock_single_heading_and_description = true,
                unlock_minimum_window_and_enlarged_text_reachable = true,
                unlock_light_and_dark_native_captures = true,
                sftp_unlock_recovery_controls_preserved_and_collapsed = true,
                local_app_lock_optional_and_default_enabled = true,
                security_edits_stay_in_right_block = true,
                security_summary_has_no_visible_scrollbars = true,
                security_progress_beside_page_heading = true,
                security_pc_separators_and_no_pin_action_separator = true,
                security_right_scrollbar_at_card_edge = true,
                security_actions_content_width = true,
                app_lock_and_phone_pin_actions_single_row = true,
                phone_pin_title_updated = true,
                backups_single_information_card_and_action_row = true,
                backups_recovery_phrase_action_removed = true,
                pin_change_always_visible_disabled_when_unpaired = true,
                settings_security_duplicates_removed = true,
                create_wallet_name_only_for_new_wallet = true,
                create_action_content_width = true,
                import_lock_and_navigation_clear_retained_inputs = true,
                unified_usb_actual_rust_v6_frames_and_encrypted_mailbox = true,
                shared_chrome_metrics_unchanged_on_navigation = true,
                address_book_empty_single_card = true,
                address_book_inspector_always_right = true,
                compact_wallet_and_recipient_inspectors_without_scrollbars = true,
                initial_window_dip = new[] { 1120, 610 },
                minimum_height_measured_from_complete_pc_phone_cards = true,
                security_minimum_bottom_padding_dip = 16,
                pc_phone_minimum_checked_at_100_150_225_percent = true,
                disabled_dark_table_pixels_and_reenabled_theme_checked = true,
                page_navigation_tables_font_pairs_and_reset_checked = true,
                receive_changed_amount_white_30_percent_generate_overlay_checked = true,
                address_book_crud_filters_persistence_and_network_asset_matching = true,
                address_book_delete_cancel_and_max_fee_checked = true,
                narrow_layout_full_sender_and_recipient_actions_reachable = true,
                independent_card_scrollers_removed = true,
                dropdown_arrows_use_native_combo_resources = true,
                send_balance_regular_font_size_bold = true,
                address_book_shortcut_icon_only_accessible = true,
                address_book_and_send_minimum_text_factors = new[] { 1d, 1.5, 2.25 },
                send_source_full_address_asset_network_and_current_balance = true,
                native_close_to_tray_and_periodic_transaction_notifications = true,
                send_review_back_cancel_preserve_exact_inputs = true,
                send_max_preserves_fiat_unit_and_independent_security_signals = true,
                send_approved_layout_no_conversion_total_or_extra_lines = true,
                transactions_time_scrolls_with_full_value = true,
                wallet_plain_numeric_stale_opacity = true,
                starter_address_book_practice_and_wallet_exploration = true,
                saved_recipients_keep_standard_payment_approval = true,
                initialization_runs = initializationRuns,
                asynchronous_history_navigation_awaited = true,
                transaction_columns_historical_fiat_pagination_and_cancel_tested = true,
                transaction_native_styles_all_rows_and_light_dark_100_150_225 = true,
                unified_usb_setup_wizard = true,
                setup_code_requires_explicit_user_confirmation = true,
                list_inspectors_initially_hidden_and_toggle = true,
                wallet_and_recipient_inspector_widths_identical = true,
                native_scrollbar_hover_shrink_and_three_second_idle = nativeScrollbarHoverVerified,
                public_address_remasks_after_width_reduction = true,
                monero_scan_survives_navigation_and_refresh_joins = true,
                balance_refresh_network_scope_and_security_cancel = true,
                transactions_direction_filter_and_footer_actions = true,
                transaction_details_in_right_inspector_only = true,
                native_row_double_click_cases = nativeRowDoubleClickCases,
                routed_row_double_click_cases = routedRowDoubleClickCases,
                native_pointer_checks_unavailable = nativePointerChecksUnavailable,
                native_pointer_limit = nativePointerChecksUnavailable?"Disconnected interactive desktop has no foreground HWND; physical mouse/hover acceptance is not claimed.":null,
                public_reads_bypass_active_scan_and_native_profile_lock = true,
                provider_save_refreshes_only_changed_network_and_fiat = true,
                unrelated_interface_error_preserves_monero_scan = true,
                status_explanation_modal_and_profile_location_shortcut = true,
                date_time_preferences_local_and_sftp_snapshot = true,
                transaction_inspector_never_resizes_window = true,
                transaction_cache_loading_overlay_and_precise_warnings = true,
                full_transaction_time_first_and_fixed_fiat_width = true,
                transaction_headers_preserved_when_empty_and_loading = true,
                time_and_filler_header_borders_and_loading_backgrounds_both_themes = true,
                version = "0.4.42-dev",
                batch_network_asset_matrix = true,
                batch_quantity_per_asset_and_maximum_420 = true,
                batch_partial_save_and_cancellation = true,
                batch_password_cleanup_and_capacity_preflight = true,
                create_minimum_900_610_no_scroll = true,
                create_scaled_layout_150_225 = true,
                local_profile_move_missing_relocation_identity_checks = true,
                native_pc_reset_end_to_end = true,
                balance_provider_queue_and_429_retry = true,
                starter_essential_count = StarterGuideContent.Steps.Count(s=>!s.Optional),
                starter_optional_count = StarterGuideContent.Steps.Count(s=>s.Optional),
                monero_encrypted_exchange_ui_states_and_secret_boundaries = true,
                starter_profile_progress_persistence_and_isolation = true,
                starter_mainnet_transfer_proof_negative_cases = true,
                starter_synthetic_funds_never_credited = true,
                full_english_guide_modeless_main_navigation = true,
                gui_dll_sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "WalletVault.dll")))),
                windows_cli_sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "walletvault-cli.exe")))),
                automatic_usb_folder_roundtrip = true,
                automatic_usb_waiting_gate_cancellation_and_resume = true,
                missing_phone_store_diagnostic_stops_waiting = true,
                restarted_phone_wait_slot_stops_old_session = true,
                new_pairing_requires_explicit_confirmation_and_empty_profile = true,
                physical_mtp_phone_tested = false,
                usb_files_and_qr_modes = true,
                compact_pairing_groups = 35,
                tpm_daily_qr_rendered = File.Exists(tpmOpticalPath),
                initial_pairing_qr_interval_seconds = 3,
                daily_qr_count = 1,
                daily_qr_stays_still = File.Exists(tpmOpticalPath),
                usb_no_qr_or_manual_code = true,
                usb_comparison_required = true,
                usb_chooser_rejects_wrong_session_and_oversize = true,
                one_common_vault_password_ui = true,
                record_migration_ui = false,
                record_move_rename_delete_ui = true,
                content_autosize_balance_largest_and_currency_unclipped = true,
                native_scrollbar_overlays_without_reserved_strip = true,
                typography_local_persistence_and_remote_snapshot_checked = true,
                about_donation_qr_exact_address_and_help_refresh_checked = true,
                compact_send_and_minimal_receive_checked = true,
                saved_wallet_column_visibility_order_and_middle_address_checked = true,
                monero_live_progress_stop_resume_geometry_checked = true,
                profile_footer_save_state_and_location_checked = true,
                wallet_table_rounded_surface_checked = true,
                receive_address_and_amount_qr_checked = true,
                address_book_loading_skeleton_removed = true,
                form_action_gap_dip = 12,
                pictured_form_action_spacing_checked = true,
                send_selected_fiat_and_missing_quote_checked = true,
                qr_actions_below_response_checked = true,
                password_only_delete_tested = true,
                configurable_inactivity_timeout_and_timer_tested = true,
                no_cell_focus_border_and_full_row_surface = true,
                table_horizontal_scrollbar_disabled = true,
                framework = "WPF",
                synthetic_records = records.Count,
                core_profile = "manual_noise_kn_psk0",
                native_system_caption = true,
                app_owned_control_templates = 1,
                compact_body_font_dip = 14,
                standard_fluent_accent_button = true,
                fresh_default_light = true,
                light_and_dark = true,
                theme_persistence = true,
                uia_native_grid_pattern = true,
                data_binding_errors = bindingErrors.Errors.Count,
                one_application_window = true,
                navigation_inside_content = true,
                inspector_no_scrollbars = true,
                actions_bottom_aligned = true,
                action_labels_aligned_left = true,
                compact_footer_states_and_wallet_selector = true,
                wallet_selector_with_all_and_created_wallets = true,
                visible_four_character_response_groups = true,
                prefix_skip_and_excluded_digits_rules_visible = true,
                compact_navigation_icons_not_clipped = true,
                reference_table_headers_and_horizontal_row_rules = true,
                empty_workspace_centered = true,
                empty_workspace_one_full_width_panel = true,
                settings_connection_and_theme_content_pages = true,
                help_search_placeholder_accessible = true,
                help_scrollbars_idle_hidden_and_scroll_visible = true,
                all_wallets_header_left_aligned = true,
                forms_spacing_auth_visibility_fingerprint_info_and_tokens = true,
                local_unlock_enter = true,
                single_fiat_currency = true,
                success_prompt_icon = true,
                optical_fixture_rendered = File.Exists(opticalPath),
                qr_full_width_and_inline_enlargement = File.Exists(opticalPath),
                session_deadline_seconds = 600,
                full_and_omitted_prefix_accepted = true,
                local_checksum_catches_transcription = true,
                incomplete_response_keeps_session = true,
                actual_cli_invalid_authentication_leaves_pairing_inactive = true,
                pairing_failure_visible_after_refresh = true,
                inline_qr_and_password_deadlines_clear_inputs = true,
                windows_text_size_layout = new[] { 100, 150, 225 },
                native_maximize_restore = true,
                editable_xaml_dashboard = true,
                inline_confirmation_cancel_restores_page = true,
                physical_device_tested = false,
                actual_monitor_dpi = VisualTreeHelper.GetDpi(this).PixelsPerInchX,
                tested_pages = new[] { "wallets", "backups", "phone", "settings", "storage", "connection", "appearance", "providers", "about", "help", "import", "create", "history" }
            };
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "ui-wpf-report.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            Application.Current.Shutdown(0);
        }
        catch (Exception error) { try{ScreenCapture.Save(this,Path.Combine(AppContext.BaseDirectory,"ui-wpf-failure-native.png"));}catch{} File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "ui-wpf-error.txt"), error.ToString()); Application.Current.Shutdown(2); }
    }
}
