using System.Text.Json;
using System.Text.Json.Nodes;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace WalletVault;

public partial class MainWindow
{
    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendDpiChange(IntPtr handle, uint message, IntPtr value, ref SizingRect bounds);
    [DllImport("user32.dll", EntryPoint = "SetWindowPos", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetQaWindowBounds(IntPtr handle, IntPtr insertAfter,
        int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")]
    private static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);

    private static void CheckSftpExchangeScope()
    {
        var settings = new SftpConnectionSettings { Host = "EXAMPLE.TEST", Port = 2222, Fingerprint = "SHA256:fixture" };
        if (settings.AllowsClassicalExchange) throw new InvalidOperationException("Classical SFTP was allowed by default.");
        settings.ClassicalExchangeIdentity = settings.ExchangeIdentity;
        settings.Host = "example.test";
        if (!settings.AllowsClassicalExchange) throw new InvalidOperationException("SFTP host case changed the identity.");
        settings.Port = 22;
        if (settings.AllowsClassicalExchange) throw new InvalidOperationException("SFTP exception survived a port change.");
        settings.Port = 2222;
        settings.Host = "different.test";
        if (settings.AllowsClassicalExchange) throw new InvalidOperationException("SFTP exception survived a host change.");
        settings.Host = "example.test";
        settings.Fingerprint = "SHA256:other-fixture";
        if (settings.AllowsClassicalExchange) throw new InvalidOperationException("SFTP exception survived a host key change.");
        var key = new Renci.SshNet.NoneAuthenticationMethod("fixture");
        var connection = SftpSshPolicy.Connection(settings, key);
        if (!SftpSshPolicy.IsHybrid(connection.KeyExchangeAlgorithms.First().Key))
            throw new InvalidOperationException("SSH library has no preferred hybrid key exchange.");
    }

    private async Task CheckHybridQrEnrollment(Action<string> capture)
    {
        using var cancel = new CancellationTokenSource();
        operation = cancel;
        setupWizardActive = true;
        try
        {
            const string publicKey = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
            string inner = JsonSerializer.Serialize(new { protocol = "WalletVault/ManualPair/5", desktop_public = publicKey });
            var bytes = System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                protocol = "WalletVault/USBRequest/1", request = inner,
            }));
            string checksum = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
            string session = Guid.NewGuid().ToString();
            var frames = new JsonArray();
            int split = bytes.Length / 2;
            frames.Add($"WVQR1|{session}|0|2|{checksum}|{Convert.ToBase64String(bytes[..split])}");
            frames.Add($"WVQR1|{session}|1|2|{checksum}|{Convert.ToBase64String(bytes[split..])}");
            var approval = ShowQr(new JsonObject
            {
                ["purpose"] = "pair", ["response_transport"] = "encrypted_usb_file",
                ["response_expected"] = true, ["file_comparison_required"] = true,
                ["qr_enrollment"] = true, ["remaining_ms"] = 60000,
                ["frames"] = frames
            });
            try
            {
                UpdateLayout();
                var view = Descendants(PageHost).OfType<PhoneAuthorization>().Single();
                if (view.Qr.Source == null || !view.ImportResponse.IsVisible || view.Response.IsVisible ||
                    view.UsbPage.IsVisible || view.Submit.IsEnabled)
                    throw new InvalidOperationException("Hybrid enrollment did not show QR and a response-file import with comparison pending.");
                // Reset the carousel before checking Next, since it is allowed
                // to advance while a loaded QA desktop is applying layout.
                view.RestartQr.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                view.Next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (!view.FrameCaption.Text.Contains("2 of 2", StringComparison.Ordinal))
                    throw new InvalidOperationException("Hybrid enrollment QR frame did not advance.");
                capture("p177-hybrid-enrollment");
            }
            finally
            {
                cancel.Cancel();
                try { await approval; } catch (OperationCanceledException) { }
            }
        }
        finally
        {
            setupWizardActive = false;
            operation = null;
        }
    }

    private void CheckProtectionChoiceLayout()
    {
        if (!ShowingProtectionChoice || !BackButton.IsVisible || returnPage != "wallets" ||
            Math.Abs(BackButton.ActualHeight - PageTitle.ActualHeight) > 1 ||
            Math.Abs(PageSubtitleRow.TranslatePoint(new Point(), PageTitle).Y - PageTitle.ActualHeight - 2) > 1 ||
            Math.Abs(PageTitle.TranslatePoint(new Point(), BackButton).Y) > 1 ||
            Descendants(PageHost).OfType<Button>().Any(b => b.IsVisible && AutomationProperties.GetName(b) == "Cancel"))
            throw new InvalidOperationException("Protection selection must use the shared page heading and Back button.");

        if (PageHost.Content is not ScrollViewer { Content: StackPanel body } ||
            body.Children.Count != 2 || body.Children[0] is not Grid modes || modes.Children.Count != 2 ||
            body.Children[1] is not Border recovery || recovery.Margin != VerticalBlockPanel.Before ||
            modes.Children.OfType<Border>().Append(recovery).Any(card => card.Padding != (Thickness)FindResource("StandardCardPadding")))
            throw new InvalidOperationException("Protection selection cards lost their standard padding or gap.");
    }

    private async Task CheckProtectionModeScreens(Action<string> capture)
    {
        bool old=standardProtection, wasPaired=paired, wasConfigured=masterPasswordConfigured;
        double width=Width,height=Height;
        try
        {
            Width=960;Height=610;
            paired=masterPasswordConfigured=standardProtection=false;
            Navigate("wallets");
            ShowProtectionChoice();
            RefreshActivityStrip();
            await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ContextIdle);
            var choices=Descendants(PageHost).OfType<Button>().Where(b=>(b.Content as TextBlock)?.Text is "Choose Maximum" or "Choose Standard").ToArray();
            if (choices.Length!=2 || choices.Any(b=>!b.IsVisible || b.ActualWidth<=1))
                throw new InvalidOperationException("The protection-mode wizard did not show both choices.");
            if (Math.Abs(choices[0].PointToScreen(new Point()).Y - choices[1].PointToScreen(new Point()).Y) > 1)
                throw new InvalidOperationException("The protection-mode cards do not align at the minimum window width.");
            if(!Descendants(PageHost).OfType<Button>().Any(b=>AutomationProperties.GetName(b)=="Connect existing SFTP")
                || !priorityStrip.Children.Contains(setupNeeded) || PageHost.Content is WizardFlowPage)
                throw new InvalidOperationException("The startup recovery actions or Setup needed state are missing.");
            bool originalTheme=FluentTheme.Dark;
            foreach(bool dark in new[]{false,true})
            {
                FluentTheme.Apply(this,dark,false);
                Width=980;
                await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ContextIdle);
                Width=960;
                await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ContextIdle);
                CheckProtectionChoiceLayout();
                if (Math.Abs(Workspace.NavigationWidth - 150) > 1)
                    throw new InvalidOperationException("The compact first-run layout did not survive a resize or theme change.");
                capture(dark?"v47-first-run-dark":"v47-first-run-light");
            }
            FluentTheme.Apply(this,originalTheme,false);
            capture("p178-onboarding");
            standardProtection=masterPasswordConfigured=true;
            Navigate("phone");
            await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ContextIdle);
            if (!Descendants(PageHost).OfType<TextBlock>().Any(x=>x.Text=="Second factor") ||
                !Descendants(PageHost).OfType<TextBlock>().Any(x=>x.Text=="Payment safeguards"))
                throw new InvalidOperationException("Standard Security is missing its second factor or payment settings.");
            capture("p178-security-standard");
        }
        finally
        {
            Width=width;Height=height;
            standardProtection=old;paired=wasPaired;masterPasswordConfigured=wasConfigured;
            Navigate("wallets");
        }
    }

    private async Task CheckUsbStepsV48(Action<string> capture)
    {
        Navigate("phone");
        using var owner=new CancellationTokenSource();
        operation=owner;
        var approval=ShowQr(new JsonObject{["purpose"]="rebind_tpm_records",["frames"]=new JsonArray(),
            ["desktop_public"]=new string('0',64),["response_transport"]="encrypted_usb_file",
            ["remaining_ms"]=60000,["response_expected"]=true,["file_comparison_required"]=true});
        try
        {
            await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ContextIdle);
            var wizard=(WizardFlowPage)PageHost.Content;
            var send=(FrameworkElement)wizard.GetStepContent(0)!;
            var reply=(FrameworkElement)wizard.GetStepContent(1)!;
            if(!send.IsVisible||reply.IsVisible||wizard.ActiveStep!=0)
                throw new InvalidOperationException("Only the active USB send step should be expanded.");
            CheckWizardStepLabels(wizard);
            capture("v48-change-phone-waiting");
            wizard.MoveTo(1,"Waiting for approval",true);
            UpdateLayout();
            if(send.IsVisible||!reply.IsVisible||wizard.ActiveStep!=1)
                throw new InvalidOperationException("Phone acknowledgement should open only the approval step.");
            CheckWizardStepLabels(wizard);
            capture("v48-change-phone-approval");
        }
        finally
        {
            owner.Cancel();
            try{await approval;}catch(OperationCanceledException){}
            operation=null;
        }
    }

    private async Task CheckStandardFactorRetry(Action<string> capture)
    {
        if (operation != null) throw new InvalidOperationException("Another QA operation is active.");
        using var owner = new CancellationTokenSource();
        operation = owner;
        try
        {
            foreach (string purpose in new[] { "setup", "verify_batch", "manage_factors" })
            {
                string field = purpose == "setup" ? "pc_totp_enrollment" : "pc_factor";
                var response = PromptPcProtection(new JsonObject
                {
                    ["field"] = field, ["purpose"] = purpose, ["totp"] = true,
                    ["credential_ids"] = new JsonArray(), ["retry"] = true, ["remaining_ms"] = 10000L,
                    ["uri"] = "fixture", ["manual"] = "Synthetic fixture",
                });
                UpdateLayout();
                if (response.IsCompleted) await response;
                string retryText = field == "pc_totp_enrollment" ? "The code did not match" : "The code or security key was not accepted";
                if (ErrorOverlay.Visibility != Visibility.Visible || !ErrorPromptMessage.Text.StartsWith(retryText, StringComparison.Ordinal))
                    throw new InvalidOperationException($"Standard retry did not explain how to enter a fresh code ({field}, overlay {ErrorOverlay.Visibility}, title {ErrorPromptTitle.Text}).");
                if (AutomationProperties.GetName(PromptSuccessIcon) != "Warning")
                    throw new InvalidOperationException("The Standard retry does not have a warning icon.");
                if (field == "pc_totp_enrollment" &&
                    (Descendants(PromptFields).OfType<PixelQrImage>().SingleOrDefault() is not { Source: BitmapSource } qr ||
                     RenderOptions.GetBitmapScalingMode(qr) != BitmapScalingMode.NearestNeighbor))
                    throw new InvalidOperationException("Authenticator QR must render whole modules without interpolation.");
                if (purpose == "verify_batch") capture("p178-verify-factor-retry");
                if (purpose == "manage_factors") capture("v38-safeguards-factor-retry");
                ErrorPromptCancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                try { await response; throw new InvalidOperationException("Cancelled approval was returned."); }
                catch (OperationCanceledException) { }
            }
        }
        finally
        {
            owner.Cancel();
            operation = null;
        }
    }

    private async Task CheckImportFieldFeedback(Action<string> capture)
    {
        Navigate("import");
        UpdateLayout();
        var form = ContentHost.Content;
        var key = Descendants(ContentHost).OfType<PasswordBox>().Single(box =>
            AutomationProperties.GetName(box) == Ui.Get("Ui_PaymentPages_012"));
        var password = Descendants(ContentHost).OfType<PasswordBox>().Single(box =>
            AutomationProperties.GetName(box) == WizardFlowPage.PcPasswordLabel);
        var submit = Descendants(ContentHost).OfType<Button>().Single(button =>
            AutomationProperties.GetName(button) == Ui.Get("Ui_PaymentPages_026"));
        const string message = "Enter a 32-byte private key as 64 hexadecimal characters. An optional 0x prefix is accepted.";
        const string code = "IMPORT_PRIVATE_KEY_INVALID";
        core.ExecuteForSmokeTest = (request, _, _, _) => request["action"]?.ToString() == "create"
            ? Task.FromException<JsonObject>(new CoreOperationException(code,message))
            : Task.FromResult(new JsonObject());
        try
        {
            foreach (string invalid in new[] { "abc", new string('a',62) })
            {
                key.Password = invalid;
                password.Password = "Synthetic import password";
                submit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ContextIdle);
                var result = activityHub!.Items.FirstOrDefault(item=>item.Action=="create");
                if (!ErrorOverlay.IsVisible || ErrorPromptTitle.Text!="Check the private key" ||
                    ErrorPromptMessage.Text!=message || key.Password!=invalid ||
                    result?.Error?.Code!=code || !result.Error.Fix.Contains("Private key or recovery words") ||
                    activityHub.ExportRedacted().Contains(new string('a',62),StringComparison.Ordinal) ||
                    !ReferenceEquals(ContentHost.Content,form))
                    throw new InvalidOperationException("Private key field failure was not shown safely in both the form and Activity.");
                capture("v38-import-field-error-"+invalid.Length);
                ErrorPromptOk.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ContextIdle);
                if (ErrorOverlay.IsVisible || !key.IsKeyboardFocusWithin)
                    throw new InvalidOperationException("Import did not return focus to the invalid field.");
            }
        }
        finally
        {
            core.ExecuteForSmokeTest = null;
            dismissErrorPrompt?.Invoke();
            ClearSecrets();
            Navigate("wallets");
        }
    }

    private async Task CheckEvmHistoryWarning(Action<string> capture)
    {
        var record = records.First(pair => Network(pair.Value) == "ethereum");
        var oldProviders = providers;
        var provider = new ProviderConnection { ProviderId = "custom", Endpoint = "http://127.0.0.1:1" };
        var hub = activityHub!;
        try
        {
            providers = new(oldProviders) { ["ethereum"] = provider };
            core.ExecuteForSmokeTest = (request, _, _, _) => request["action"]?.ToString() == "address_history"
                ? Task.FromException<JsonObject>(new CoreOperationException("RPC_RESPONSE_TOO_LARGE", "Synthetic history limit"))
                : Task.FromResult(new JsonObject());
            await ReadCore(new() { ["action"] = "balance", ["vault_id"] = record.Key, ["endpoint"] = provider.Endpoint }, CancellationToken.None);
            try
            {
                await ReadCore(new() { ["action"] = "address_history", ["vault_id"] = record.Key, ["endpoint"] = provider.Endpoint }, CancellationToken.None);
                throw new InvalidOperationException("Expected the synthetic history limit.");
            }
            catch (CoreOperationException error) when (error.Code == "RPC_RESPONSE_TOO_LARGE") { }

            var limited = ActivityError.FromCode("EVM_HISTORY_LIMITED", "rpc");
            for (int attempt = 0; attempt < 3; attempt++)
                ObserveHistoryWarning(record.Key, "ethereum", provider, limited);
            var warning = hub.Items.Single(item => item.Error?.Code == limited.Code && !item.Resolved);
            UpdateStatusSnapshots();
            if (warning.RepeatCount != 3 || warning.State != ActivityOutcome.Info
                || hub.Logs.Count(log => log.OperationId == warning.Id && log.Code == limited.Code) != 1
                || Segment("other-rpc").Severity != StatusSeverity.Healthy
                || Segment("other-rpc").Facts.Single(f=>f.Name=="Ethereum").Value != "OK"
                || !publicReadStatus["ethereum"].Ok || ProviderCoolingDown("ethereum", provider.Endpoint)
                || hub.Items.Any(item => item.Action == "rpc_ethereum" && item.State == ActivityOutcome.Failed))
                throw new InvalidOperationException("A repeated Ethereum history limit created an RPC outage or duplicate activity.");
            ShowActivityPanel("Activity");
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ContextIdle);
            if (!Descendants(activityPanel!).OfType<TextBlock>().Any(x=>
                    x.Text.Contains(RecordNameOf(record.Value), StringComparison.Ordinal) &&
                    x.Text.Contains("3 occurrences", StringComparison.Ordinal)))
                throw new InvalidOperationException("The merged history warning lost its wallet or occurrence count.");
            capture("p179-ethereum-activity-merged");
            ShowActivityPanel("Status");
            activityPanel!.FocusStatus("other-rpc");
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ContextIdle);
            capture("p179-ethereum-history-limited");
            CloseActivityPanel();

            ObserveHistoryWarning(record.Key, "ethereum", provider, null);
            if (HistoryLimited("ethereum") || !warning.Resolved)
                throw new InvalidOperationException("Successful history did not resolve its warning.");
        }
        finally
        {
            core.ExecuteForSmokeTest = null;
            publicReadStatus.Remove("ethereum");
            providers = oldProviders;
            CloseActivityPanel();
        }
    }

    private async Task CheckMaskedActivityReferences(Action<string> capture)
    {
        async Task Layout() => await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ContextIdle);
        const string evm = "0x1234567890abcdef1234567890abcdef1234abcd";
        const string solana = "11111111111111111111111111111111";
        var hub = activityHub!;
        var history = hub.Start("address_history");
        hub.SetReference(history, ActivityReference.Rehydrate("wallet", "Example EVM · " + evm));
        hub.Finish(history, ActivityOutcome.Warning, ActivityError.FromCode("RPC_UNAVAILABLE", "rpc"));
        var transfer = hub.Start("transfer_finalized");
        hub.SetReference(transfer, ActivityReference.FromPublicWallet("Example SOL", solana));
        hub.Finish(transfer, ActivityOutcome.Completed);

        ShowActivityPanel("Log");
        await Layout();
        var panel = activityPanel!;
        var mask = Descendants(panel).OfType<CheckBox>().Single(c =>
            AutomationProperties.GetName(c) == "Mask addresses and transaction IDs");
        var originalMask = mask.IsChecked;
        try
        {
            foreach (bool maskLogs in new[] {true, false})
            {
                mask.IsChecked = maskLogs;
                ShowActivityPanel("Activity");
                await Layout();
                void CheckSubjects()
                {
                    bool ContainsAddress(string? text) => text?.Contains(evm,StringComparison.OrdinalIgnoreCase) == true ||
                        text?.Contains(solana,StringComparison.Ordinal) == true;
                    var elements = Descendants(panel).OfType<FrameworkElement>().Where(e => e.IsVisible).ToArray();
                    var labels = elements.OfType<TextBlock>().Select(t => t.Text).ToArray();
                    if (!labels.Contains("Example EVM · 0x1234…abcd") || !labels.Contains("Example SOL · 1111…1111"))
                        throw new InvalidOperationException("The Activity list did not show both abbreviated wallet references.");
                    foreach (var element in elements)
                    {
                        var peer = UIElementAutomationPeer.CreatePeerForElement(element);
                        if (ContainsAddress((element as TextBlock)?.Text) || ContainsAddress(element.ToolTip as string) ||
                            ContainsAddress(AutomationProperties.GetName(element)) || ContainsAddress(AutomationProperties.GetHelpText(element)) ||
                            ContainsAddress(peer?.GetName()) || ContainsAddress(peer?.GetHelpText()))
                            throw new InvalidOperationException("An Activity wallet address escaped display redaction.");
                    }
                    if (new[] {hub.SafeDetails(hub.Items.Single(item => item.Id == history)),
                        hub.SafeDetails(hub.Items.Single(item => item.Id == transfer)), hub.ExportRedacted(), hub.ExportText()}.Any(ContainsAddress))
                        throw new InvalidOperationException("An Activity wallet address escaped copy or export redaction.");
                }
                CheckSubjects();
                panel.FocusOperation(history);
                await Layout();
                CheckSubjects();
                if (maskLogs) capture("activity-masked-wallet-address");
                ShowActivityPanel("Log");
            }
        }
        finally
        {
            mask.IsChecked = originalMask;
            CloseActivityPanel();
        }
    }

    private async Task CheckStatusAndBackupAccessibility(Action<string> capture)
    {
        async Task Layout() => await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ContextIdle);
        Navigate("wallets");
        var operation = Guid.NewGuid();
        activityHub!.LogCode("RPC_UNAVAILABLE", "rpc", operation);
        ShowActivityPanel("Log");
        await Layout();
        var list = Descendants(activityPanel!).OfType<ListView>()
            .Single(e => AutomationProperties.GetName(e).StartsWith("Activity log", StringComparison.Ordinal));
        if (list.Items.Count == 0) throw new InvalidOperationException("The Activity Log test row was not displayed.");
        list.ScrollIntoView(list.Items[0]); await Layout();
        var row = (ListViewItem)list.ItemContainerGenerator.ContainerFromIndex(0);
        string name = UIElementAutomationPeer.CreatePeerForElement(row)?.GetName() ?? "";
        var automationRows = UIElementAutomationPeer.CreatePeerForElement(list)?.GetChildren();
        if (!name.Contains("ERROR, rpc") || !name.Contains("RPC_UNAVAILABLE") || name.Contains(operation.ToString()) ||
            name.Contains("LogRow") || name.Contains("SafeLogLine") || name.Contains("LevelBrush") ||
            automationRows?.Any(peer => peer.GetName() == name) != true)
            throw new InvalidOperationException("Activity Log UIA did not expose the redacted readable name: " + name);
        capture("activity-log");
        CloseActivityPanel();

        Navigate("backups");
        ShowPortableBackupForm();
        await Layout();
        T FieldNamed<T>(string name) where T : FrameworkElement => Descendants(PageHost).OfType<T>()
            .Single(element => AutomationProperties.GetName(element) == name);
        var destination = FieldNamed<ComboBox>("Destination");
        var password = FieldNamed<PasswordBox>(WizardFlowPage.PcPasswordLabel);
        var create = FieldNamed<Button>("Create encrypted backup");
        password.Password = "Synthetic backup password 0365!";
        foreach (int mode in new[] {0, 2, 1})
        {
            destination.SelectedIndex = mode;
            await Layout();
            int activityCount = activityHub.Items.Count;
            create.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Layout();
            var message = Descendants(PageHost).OfType<TextBlock>().SingleOrDefault(e => e.IsVisible &&
                (mode == 1 ? e.Text.Contains("host", StringComparison.OrdinalIgnoreCase) && e.Foreground == FindResource("ErrorBrush")
                           : e.Text.StartsWith("Choose a new local archive filename", StringComparison.Ordinal)));
            if (message == null || password.Password.Length == 0 || activityHub.Items.Count != activityCount)
                throw new InvalidOperationException($"Backup destination {mode} did not show a validation message before any backup operation.");
            var viewport = Descendants(PageHost).OfType<ScrollViewer>().First(e => e.IsVisible);
            var point = message.TranslatePoint(new Point(), viewport);
            if (point.Y < 0 || point.Y + message.ActualHeight > viewport.ActualHeight + 1)
                throw new InvalidOperationException($"Backup destination {mode} validation is outside the viewport.");
            if (mode == 2) capture("backup-missing-destination");
        }
        password.Clear();
        Navigate("wallets");
    }

    private async Task CheckEmptyWallets(Action<string> capture, Action<int, int> resize)
    {
        var originalRecords = records.ToArray();
        bool originalPairing = paired, originalPassword = masterPasswordConfigured, originalStandard = standardProtection;
        bool originalDark = FluentTheme.Dark;
        double originalScale = TextScale.SystemFactor;
        var originalSearch = search;
        try
        {
            includeFreshProfileStripForUiCheck = true;
            records.Clear();
            paired = masterPasswordConfigured = standardProtection = false;
            search = "";
            foreach (bool dark in new[] { false, true })
            {
                FluentTheme.Apply(this, dark, false);
                foreach (double scale in new[] { 1, 1.5, 2.25 })
                {
                    TextScale.Apply(this, scale);
                    Navigate("wallets");
                    RefreshActivityStrip();
                    await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ContextIdle);
                    resize(dark || scale != 1 ? 610 : 714, 168);
                    await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ContextIdle);
                    var view = dashboard!;
                    var texts = Descendants(view.EmptyWorkspace).OfType<TextBlock>()
                        .Where(text => text.IsVisible).Select(text => text.Text);
                    string[] expected = ["No wallets yet", "Connect existing SFTP", "Restore from backup"];
                    if (!texts.SequenceEqual(expected) || view.WorkspaceColumns.IsVisible || view.InspectorCard.IsVisible ||
                        !view.CreateKey.IsVisible || !view.AddKeys.IsVisible || !priorityStrip.Children.Contains(setupNeeded))
                        throw new InvalidOperationException("The empty Wallets screen does not match the approved content.");
                    var actions = view.EmptyRecoveryActions.Children.OfType<Button>().ToArray();
                    var group = view.EmptyWorkspace;
                    var card = view.WorkspaceSurface;
                    Point center = group.TranslatePoint(new Point(group.ActualWidth / 2, group.ActualHeight / 2), card);
                    if (Math.Abs(center.X - card.ActualWidth / 2) > 1 ||
                        Math.Abs(center.Y - card.ActualHeight / 2) > 1 ||
                        Math.Abs(actions[0].TranslatePoint(new Point(), card).Y -
                                 actions[1].TranslatePoint(new Point(), card).Y) > 1)
                        throw new InvalidOperationException("The two Wallets recovery actions no longer align around the center.");
                    if (scale == 1) capture($"empty-wallets-{(dark ? "dark" : "light")}");
                    if (dark && scale == 1)
                    {
                        for (int action = 0; action < actions.Length; action++)
                        {
                            var button = actions[action];
                            button.Focus();
                            var peer = new ButtonAutomationPeer(button);
                            if (peer.GetName() != expected[action + 1] || !button.Focusable ||
                                peer.GetPattern(PatternInterface.Invoke) is not IInvokeProvider invoke)
                                throw new InvalidOperationException("A recovery action is unavailable to keyboard or automation.");
                            invoke.Invoke();
                            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ContextIdle);
                            string title = action == 0 ? "Connect existing SFTP profile" : "Restore from backup";
                            if (PageTitle.Text != title)
                                throw new InvalidOperationException($"The Wallets action did not open {title}.");
                            Navigate("wallets");
                            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ContextIdle);
                            actions = dashboard!.EmptyRecoveryActions.Children.OfType<Button>().ToArray();
                        }
                    }
                }
            }
        }
        finally
        {
            includeFreshProfileStripForUiCheck = false;
            foreach (var record in originalRecords) records.Add(record.Key, record.Value);
            paired = originalPairing;
            masterPasswordConfigured = originalPassword;
            standardProtection = originalStandard;
            search = originalSearch;
            FluentTheme.Apply(this, originalDark, false);
            TextScale.Apply(this, originalScale);
            Navigate("wallets");
            RefreshActivityStrip();
        }
    }

    private async Task CheckFreshProfileActivityStrip(Action<string> capture)
    {
        bool wasPaired=paired,wasConfigured=masterPasswordConfigured,wasStandard=standardProtection;
        var saved=records.ToArray();
        records.Clear();
        try
        {
            paired=masterPasswordConfigured=standardProtection=false;
            ShowProtectionChoice();
            RefreshActivityStrip();
            await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ContextIdle);
            var position=activityToggle.TranslatePoint(new Point(),FooterArea);
            double contentTop=FooterArea.BorderThickness.Top;
            if(activityToggle.BorderThickness!=new Thickness(0)||
                Math.Abs(position.X+activityToggle.ActualWidth-FooterArea.ActualWidth)>1||
                Math.Abs(position.Y-contentTop)>1||
                Math.Abs(position.Y+activityToggle.ActualHeight-FooterArea.ActualHeight)>1)
                throw new InvalidOperationException("Activity does not touch the inner edges of the status bar.");
            ToggleActivityPanel();
            RefreshActivityStrip();
            await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ContextIdle);
            if(!activityPanelOpen||!priorityStrip.Children.Contains(setupNeeded)||
                AutomationProperties.GetItemStatus(activityToggle)!="Open"||
                !Equals(activityToggle.Background,FindResource("SelectedBrush")))
                throw new InvalidOperationException("The keyboard toggle did not mark Activity open in the fresh profile.");
            capture("activity-fresh-open");
            ToggleActivityPanel();
            RefreshActivityStrip();
            await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ContextIdle);
            if(activityPanelOpen||AutomationProperties.GetItemStatus(activityToggle)!="Closed")
                throw new InvalidOperationException("The Activity button retained its active state after close.");
        }
        finally
        {
            if(activityPanelOpen)CloseActivityPanel();
            foreach(var record in saved)records.Add(record.Key,record.Value);
            paired=wasPaired;masterPasswordConfigured=wasConfigured;standardProtection=wasStandard;
            Navigate("wallets");
            RefreshActivityStrip();
        }
    }

    private async Task CheckActivityStripVisuals(Action<string> capture)
    {
        async Task Layout() => await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ContextIdle);
        bool dark = FluentTheme.Dark;
        double width = priorityStrip.MaxWidth;
        var savedPointer = GetCursorPos(out var cursor);
        try
        {
            foreach (bool useDark in new[] { false, true })
            {
                FluentTheme.Apply(this, useDark, false);
                var operationId = activityHub!.Start("update_record");
                RefreshActivityStrip();
                await Layout();
                var expected = ActivityHub.OperationName("update_record");
                double compactWidth = priorityStrip.LastAvailableWidth;
                while (activityChip.Level < 2 && compactWidth > 420)
                {
                    compactWidth -= 8;
                    priorityStrip.MaxWidth = compactWidth;
                    await Layout();
                }
                if (!activityChip.IsVisible || activityChip.Level != 2 || activityChip.VisibleLabel != expected ||
                    !activityToggle.IsVisible || !AutomationProperties.GetName(activityChip).Contains(expected, StringComparison.Ordinal))
                    throw new InvalidOperationException("The compact result lost its operation name or accessible state.");
                foreach (var button in new[] { activityChip, activityToggle })
                {
                    if (button.BorderThickness != new Thickness(0) ||
                        button.Template.FindName("StatusSurface", button) is not Border { BorderThickness: var border } ||
                        border != new Thickness(0))
                        throw new InvalidOperationException("Activity controls have a visible border.");
                }
                ShowActivityPanel();
                RefreshActivityStrip();
                await Layout();
                capture("v51-activity-compact-" + (useDark ? "dark" : "light"));
                activityHub.Finish(operationId, ActivityOutcome.Completed);
                CloseActivityPanel();
                priorityStrip.MaxWidth = width;
                await Layout();
            }

            activityToggle.PointerFocus=false;
            var style = activityToggle.FocusVisualStyle;
            var template = style?.Setters.OfType<Setter>().SingleOrDefault(setter => setter.Property == TemplateProperty)?.Value as ControlTemplate;
            if (template?.LoadContent() is not Border { Name: "StatusKeyboardFocusRing", CornerRadius.TopLeft: > 0 })
                throw new InvalidOperationException("Activity still uses the default focus adorner.");

            Activate();
            await Layout();
            if (QaForegroundWindow0343() == new System.Windows.Interop.WindowInteropHelper(this).Handle)
            {
                var point = activityToggle.PointToScreen(new Point(activityToggle.ActualWidth / 2, activityToggle.ActualHeight / 2));
                SetCursorPos((int)point.X, (int)point.Y);
                mouse_event(2, 0, 0, 0, UIntPtr.Zero);
                mouse_event(4, 0, 0, 0, UIntPtr.Zero);
                await Task.Delay(150);
                var layer = System.Windows.Documents.AdornerLayer.GetAdornerLayer(activityToggle);
                bool HasFocusAdorner() => layer?.GetAdorners(activityToggle)?.Length > 0;
                if (!activityPanelOpen || HasFocusAdorner())
                    throw new InvalidOperationException("Clicking Activity left a focus outline or did not open the panel.");
                capture("v51-activity-pointer");
                Keyboard.Focus(activityChip);
                keybd_event(0x27, 0, 0, UIntPtr.Zero);
                keybd_event(0x27, 0, 2, UIntPtr.Zero);
                await Task.Delay(150);
                if (!activityToggle.IsKeyboardFocused || !HasFocusAdorner())
                    throw new InvalidOperationException("Keyboard navigation did not reveal the Activity focus ring.");
                capture("v51-activity-keyboard");
            }
        }
        finally
        {
            if (savedPointer) SetCursorPos(cursor.X, cursor.Y);
            if (activityPanelOpen) CloseActivityPanel();
            priorityStrip.MaxWidth = width;
            FluentTheme.Apply(this, dark, false);
            RefreshActivityStrip();
        }
    }

    private async Task CheckSecurityActionWidths(int dpi, Action<string> capture)
    {
        bool oldDark = FluentTheme.Dark, oldStandard = standardProtection, oldScheduled = standardSwitchScheduled;
        double oldScale = TextScale.SystemFactor;
        try
        {
            standardProtection = standardSwitchScheduled = false;
            foreach (bool dark in new[] { false, true })
            foreach (double scale in new[] { 1, 1.5, 2.25 })
            {
                FluentTheme.Apply(this, dark, false);
                TextScale.Apply(this, scale);
                Navigate("phone");
                await navigationTask;
                await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ContextIdle);
                var actions = new[] { "Switch mode", "Configure delay", "Show recovery phrase" };
                var buttons = actions.Select(name => Descendants(PageHost).OfType<Button>()
                    .Single(button => AutomationProperties.GetName(button) == name)).ToArray();
                double right = buttons[0].TranslatePoint(new Point(buttons[0].ActualWidth, 0), Workspace).X;
                foreach (var button in buttons)
                {
                    if (Math.Abs(button.ActualWidth - buttons[0].ActualWidth) > 1 ||
                        Math.Abs(button.TranslatePoint(new Point(button.ActualWidth, 0), Workspace).X - right) > 1 ||
                        button.Content is not TextBlock label || button.ActualWidth <= button.Padding.Left + button.Padding.Right ||
                        label.ActualWidth + button.Padding.Left + button.Padding.Right > button.ActualWidth + 1 ||
                        label.FontSize < 14 * TextScale.Factor - 1)
                        throw new InvalidOperationException($"Security text actions failed width, right alignment or label layout at {dpi} DPI and {scale:P0} ({(dark ? "dark" : "light")}).");
                }
                if (dpi == 168)
                {
                    if (scale > 1) buttons[^1].BringIntoView();
                    await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ContextIdle);
                    capture($"v50-security-{(dark ? "dark" : "light")}-{scale * 100:0}");
                }
            }
        }
        finally
        {
            standardProtection = oldStandard;
            standardSwitchScheduled = oldScheduled;
            FluentTheme.Apply(this, oldDark, false);
            TextScale.Apply(this, oldScale);
            Navigate("wallets");
            await navigationTask;
        }
    }

    private async Task CheckDisabledVerifyNavigation(Action<string> capture)
    {
        var navigation = new[] { NavWallets, NavAddressBook, NavTransactions, NavBackups, NavPhone, NavStarter, NavAbout, NavHelp, NavSettings };
        Point[] Positions() => navigation.Select(button => ((UIElement)button.Content).TranslatePoint(new Point(), Workspace)).ToArray();
        async Task Layout() => await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ContextIdle);
        bool oldDark = FluentTheme.Dark;
        using var lifetime = new CancellationTokenSource();
        operation = lifetime;
        var verification = activityHub!.Start("verify_batch");
        try
        {
            foreach (bool dark in new[] { false, true })
            {
                FluentTheme.Apply(this, dark, false);
                Navigate("wallets");
                await Layout();
                var enabled = Positions();
                SetNavigationEnabled(false);
                RefreshActivityStrip();
                await Layout();
                if(ActualWidth<=961 && priorityStrip.Hidden.Count!=0)
                    throw new InvalidOperationException("Verify progress pushed status buttons into overflow at minimum width.");
                foreach (var button in navigation)
                {
                    if (button.IsEnabled || button.Template.FindName("NavigationDisabledSurface", button) is not Border
                        { BorderBrush: SolidColorBrush stroke, Background: SolidColorBrush background }
                        || stroke.Color.A != 0 || background.Color.A != 0)
                        throw new InvalidOperationException("Protected Verify navigation showed disabled button chrome.");
                    if (button.Template.FindName("NavigationDisabledSelection", button) is not Border marker ||
                        marker.IsVisible != ReferenceEquals(button, NavWallets) ||
                        marker.IsVisible && (!Equals(marker.Background, FindResource("SelectedBrush")) || marker.Opacity >= 1))
                        throw new InvalidOperationException("Protected Verify lost the muted active-page marker or marked the wrong page.");
                    if (Descendants(button).OfType<ContentPresenter>().All(presenter => presenter.Opacity >= 1))
                        throw new InvalidOperationException("Protected Verify did not dim the navigation content.");
                }
                if (Positions().Where((point, index) => (point - enabled[index]).Length > 1).Any())
                    throw new InvalidOperationException("Disabled navigation moved when Verify started.");
                capture("v55-verify-navigation-" + (dark ? "dark" : "light") + "-" +
                    (int)VisualTreeHelper.GetDpi(this).PixelsPerInchY);
                if(dashboard is {} wallets && wallets.AddKeys.Style!=wallets.CreateKey.Style)
                    throw new InvalidOperationException("Create key and Add keys must share the standard style.");
                SetNavigationEnabled(true);
            }
        }
        finally
        {
            operation = null;
            SetNavigationEnabled(true);
            FluentTheme.Apply(this, oldDark, false);
            activityHub.Finish(verification, ActivityOutcome.Cancelled);
        }
    }

    private async Task CheckWholeWalletRows(Action<string> capture)
    {
        bool oldDark = FluentTheme.Dark;
        Navigate("wallets");
        var table = dashboard!.Records;
        var seed = table.Items.OfType<WalletRow>().First();
        var rows = Enumerable.Range(1, 15).Select(n => seed with { Id = "v56-row-" + n, Label = $"Fixture {n:00}" }).ToArray();
        async Task Layout() => await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ApplicationIdle);
        try
        {
            table.Items.Clear();
            foreach (var row in rows) table.Items.Add(row);
            foreach (bool dark in new[] { false, true })
            {
                FluentTheme.Apply(this, dark, false);
                await Layout();
                var scroll = (ScrollViewer)table.Template.FindName("DG_ScrollViewer", table);
                var presenter = (ScrollContentPresenter)scroll.Template.FindName("PART_ScrollContentPresenter", scroll);
                scroll.ScrollToTop();
                await Layout();
                int expected = Math.Min(15,(int)Math.Ceiling(presenter.ActualHeight / table.RowHeight - 0.02));
                void CheckVisibleRows()
                {
                    var visible = Descendants(table).OfType<DataGridRow>()
                        .Select(row => row.TransformToAncestor(presenter).TransformBounds(new Rect(row.RenderSize)))
                        .Where(rect => rect.Bottom > 0.6 && rect.Top < presenter.ActualHeight - 0.6).ToArray();
                    if (visible.Length < expected || visible.Any(rect => rect.Height <= 0))
                        throw new InvalidOperationException($"Wallet viewport {presenter.ActualHeight:F2} DIP has missing rows: {string.Join("; ", visible.Select(rect => rect.ToString()))}");
                }
                CheckVisibleRows();
                string suffix = (dark ? "dark-" : "light-") + (int)VisualTreeHelper.GetDpi(this).PixelsPerInchY;
                capture("v56-wallet-rows-top-" + suffix);
                table.ScrollIntoView(rows[^1]);
                await Layout();
                CheckVisibleRows();
                if (table.ItemContainerGenerator.ContainerFromItem(rows[^1]) is not DataGridRow last ||
                    last.TransformToAncestor(presenter).TransformBounds(new Rect(last.RenderSize)).Bottom > presenter.ActualHeight + 0.6)
                    throw new InvalidOperationException("The final wallet row is cut off after scrolling.");
                capture("v56-wallet-rows-bottom-" + suffix);
            }
        }
        finally
        {
            FluentTheme.Apply(this, oldDark, false);
            Navigate("wallets");
        }
    }

    private async Task CheckActivityHeaderIcons(Action<string> capture)
    {
        bool oldDark = FluentTheme.Dark;
        try
        {
            FluentTheme.Apply(this, true, false);
            CloseActivityPanel();
            activityToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ContextIdle);
            var pin = Descendants(activityPanel!).OfType<Button>().Single(button=>AutomationProperties.GetName(button)=="Pin panel");
            if (pin.IsEnabled || pin.Template.FindName("StatusSurface",pin) is not Border
                { Background: SolidColorBrush { Color.A: 0 } })
                throw new InvalidOperationException("The unavailable pin button should dim without a background at minimum width.");
            foreach (var button in Descendants(activityPanel!).OfType<Button>().Where(b =>
                AutomationProperties.GetName(b) is "Pin panel" or "Pop out panel" or "Close Activity panel"))
                if (button.Content is not TextBlock icon || !Equals(icon.Foreground, FindResource("TextBrush")))
                    throw new InvalidOperationException("An Activity header icon lost its theme foreground.");
            capture("v56-activity-pin-dark");
        }
        finally
        {
            CloseActivityPanel();
            FluentTheme.Apply(this, oldDark, false);
        }
    }

    private async Task CheckActivityButtonOpensActivity(Action<string> capture)
    {
        var panel = activityPanel ?? throw new InvalidOperationException("Activity panel is missing.");
        string previousTab = panel.Preferences.Tab;
        try
        {
            foreach (string tab in new[] { "status", "log" })
            {
                CloseActivityPanel();
                panel.SelectTab(tab);
                activityToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ContextIdle);
                if (!activityPanelOpen || panel.Preferences.Tab != "activity")
                    throw new InvalidOperationException("The status-bar Activity button reused the last tab.");
                capture("v52-activity-from-" + tab);
                var close=Descendants(panel).OfType<Button>().Single(button=>AutomationProperties.GetName(button)=="Close Activity panel");
                close.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ContextIdle);
                if(activityPanelOpen||!activityToggle.PointerFocus||activityToggle.FocusVisualStyle!=null||
                    !Equals(activityToggle.Background,FindResource("CanvasBrush")))
                    throw new InvalidOperationException("Closing Activity with its X kept the selected background or focus ring.");
            }
        }
        finally
        {
            if (activityPanelOpen) CloseActivityPanel();
            panel.SelectTab(previousTab);
        }
    }

    private async Task CheckOlderHistoryPaging(Action<string> capture)
    {
        var oldProviders=providers;
        var oldFilter=historyFilter;
        var oldDirection=historyDirection;
        var keys=records.Keys.Take(3).ToArray();
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        if(keys.Length!=3)throw new InvalidOperationException("P251 requires three synthetic keys.");
        var requested=new List<string>();
        var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task Layout()=>Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ContextIdle).Task;
        async Task<JsonObject> Read(Dictionary<string,object?> request,CancellationToken token)
        {
            if(request["action"] as string!="address_history")return new(){["entries"]=new JsonArray()};
            string id=(string)request["vault_id"]!;
            var cursor=request["cursor"] as string;
            if(cursor==null)return new(){["entries"]=new JsonArray(),["next"]=keys.Contains(id)?"older-page":null};
            requested.Add(id);
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            if(id==keys[1])throw new CoreOperationException("RPC_ACCESS_DENIED","The provider rejected access.");
            var entry=new JsonObject { ["txid"]="synthetic-v54-old",["direction"]="Received",["amount"]="1",["time"]=1_000L,["state"]="confirmed" };
            return new(){["entries"]=id==keys[0]?new JsonArray(entry):new JsonArray(),["next"]=id==keys[0]?null:"older-page"};
        }
        try
        {
            providers=records.Values.Select(Network).Distinct().ToDictionary(network=>network,_=>new ProviderConnection{ProviderId="custom",Endpoint="http://127.0.0.1:1"});
            historyFilter=null;historyDirection="All";
            await ShowHistory(Read);
            var view=transactionView!;
            await Layout();
            view.Older.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await entered.Task.WaitAsync(limit.Token);
            await Layout();
            if(view.Older.IsEnabled||!Equals(view.Older.Content,"Loading…")||!view.Rows.IsEnabled)
                throw new InvalidOperationException("P251 did not show non-blocking page progress.");
            capture("v54-load-older-progress");
            release.TrySetResult();
            while(!Equals(view.Older.Content,"Check RPC"))await Task.Delay(20,limit.Token);
            if(view.Older.IsEnabled||!view.Progress.Text.Contains("+1 loaded",StringComparison.Ordinal)||
                view.Progress.Text.Contains("unavailable",StringComparison.Ordinal)||
                !Equals(view.Issues.Header as string,"2 key histories unavailable")||requested.Count!=3)
                throw new InvalidOperationException("P251 did not stop denied and repeated pages or report the result.");
            view.Older.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if(requested.Count!=3)throw new InvalidOperationException("P251 retried a stopped cursor.");
            capture("v54-load-older-result");
        }
        finally
        {
            release.TrySetResult();ResetHistory();providers=oldProviders;historyFilter=oldFilter;historyDirection=oldDirection;
            Navigate("wallets");
        }
    }

    private async Task CheckQuietProfileSave(Action<string> capture)
    {
        var hub = activityHub!;
        var now = DateTimeOffset.UtcNow;
        hub.RecordProfileSave(new(now, "update_record", "", "Synthetic folder", 1, 200));
        var receipt = hub.Items.First(item => item.Action == "profile_save");
        RefreshActivityStrip();
        await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ContextIdle);
        if (receipt.State != ActivityOutcome.Completed || focusedActivity == receipt.Id)
            throw new InvalidOperationException("Profile save succeeded without an Activity receipt or remained in the footer.");
        capture("v57-quiet-profile-save");
        ShowActivityPanel("Activity");
        activityPanel!.FocusOperation(receipt.Id);
        await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ContextIdle);
        capture("v57-profile-save-in-activity");
        CloseActivityPanel();
    }

    private async Task CheckMoneroFirewallStartup(Action<string> capture)
    {
        string runtime = Path.Combine(fixtureRoot!, "monero-firewall-fixture");
        string expected = Path.Combine(runtime, MoneroNode.BinaryHash, "monerod.exe");
        bool Policy(string executable, int rpc, int p2p) =>
            executable == expected && rpc == 18089 && p2p == 18090;
        try
        {
            await MoneroNode.CheckFirewallBeforeStart(runtime, 18089, false, Policy, CancellationToken.None);
            throw new InvalidOperationException("A fresh path with notification risk was allowed to start in the background.");
        }
        catch (CoreOperationException error) when (error.Code == MoneroNode.StartRequiresAttention) { }
        await MoneroNode.CheckFirewallBeforeStart(runtime, 18089, true,
            (_, _, _) => throw new InvalidOperationException("An explicitly requested launch was deferred."), CancellationToken.None);
        await MoneroNode.CheckFirewallBeforeStart(runtime, 18089, false, (_, _, _) => false, CancellationToken.None);
        // Query the actual local policy read-only as well. This isolated VPS
        // does not generate Windows Firewall prompts.
        _ = await Task.Run(() => MoneroFirewallPolicy.MayNotify(expected, 18089, 18090));
        var previousFailure = managedMoneroFailure;
        var previousProviders = providers;
        try
        {
            providers = new(providers) { ["monero"] = ProviderCatalog.DefaultMonero() };
            managedMoneroFailure = ActivityError.FromCode(MoneroNode.StartRequiresAttention);
            UpdateStatusSnapshots();
            OpenStatusSegment("monero-node");
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ContextIdle);
            if (!Descendants(activityPanel!).OfType<Button>().Any(b => Equals(b.Content, "Start node") && b.IsVisible))
                throw new InvalidOperationException("The first-start state has no visible Monero action.");
            capture("v57-monero-start-needed");
        }
        finally
        {
            CloseActivityPanel();
            managedMoneroFailure = previousFailure;
            providers = previousProviders;
            UpdateStatusSnapshots();
        }
    }

    private async Task CheckStableMoneroRuntime()
    {
        // The smoke runner removes this isolated profile after the process
        // exits, when Windows has released its executable image handles.
        string sandbox = Path.Combine(fixtureRoot!, "monero-runtime-v56");
        Directory.CreateDirectory(sandbox);
        string anotherBundle = Path.Combine(sandbox, "another-release");
        Directory.CreateDirectory(anotherBundle);
        string bundled = Path.Combine(AppContext.BaseDirectory, "monerod.exe");
        string copy = Path.Combine(anotherBundle, "monerod.exe");
        File.Copy(bundled, copy);
        string runtime = Path.Combine(sandbox, "runtime");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(50));
        var token = timeout.Token;
        string first = await MoneroNode.VerifiedExecutable(AppContext.BaseDirectory, runtime, token);
        string second = await MoneroNode.VerifiedExecutable(anotherBundle, runtime, token);
        if (first != second || first == bundled || first == copy)
            throw new InvalidOperationException("The same Monero daemon used a different firewall program path in another release.");
        File.WriteAllText(first, "damaged executable");
        await MoneroNode.VerifiedExecutable(anotherBundle, runtime, token);
        using (var file = File.OpenRead(first))
        {
            if (Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(file, token))
                .ToLowerInvariant() != MoneroNode.BinaryHash)
                throw new InvalidOperationException("The copied Monero executable was not repaired.");
        }
        File.WriteAllText(copy, "wrong executable");
        try
        {
            await MoneroNode.VerifiedExecutable(anotherBundle, runtime, token);
            throw new InvalidOperationException("An invalid bundle was accepted when the runtime copy already existed.");
        }
        catch (CoreOperationException error) when (error.Code == "MONERO_BINARY_INVALID") { }
        using var node = new MoneroNode(Path.Combine(sandbox, "node"), 19689);
        if ((await node.Probe(token))["restricted"]?.GetValue<bool>() != true ||
            !node.LaunchArguments.Contains("--offline") ||
            !node.LaunchArguments.SkipWhile(arg => arg != "--check-updates").Take(2).SequenceEqual(new[] { "--check-updates", "disabled" }))
            throw new InvalidOperationException("The installed Monero executable did not start restricted loopback RPC.");
        await node.Stop();
        if (node.Running)
            throw new InvalidOperationException("The Monero QA process was not stopped.");
    }

    private async Task RunDisclosureChecks(bool baseline)
    {
        var bindingErrors = new UiBindingTrace();
        System.Diagnostics.PresentationTraceSources.DataBindingSource.Switch.Level = System.Diagnostics.SourceLevels.Error;
        System.Diagnostics.PresentationTraceSources.DataBindingSource.Listeners.Add(bindingErrors);
        var captures = new List<string>();
        var navigation = new List<object>();
        var disclosures = new List<string>();
        async Task Layout() => await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ContextIdle);
        void Capture(string name)=>CaptureVisual(name,(FrameworkElement)Content);
        void CaptureVisual(string name,FrameworkElement visual)
        {
            name=$"disclosure-{name}.png";
            var dpi=VisualTreeHelper.GetDpi(visual);
            var bitmap=new RenderTargetBitmap((int)Math.Ceiling(visual.ActualWidth*dpi.DpiScaleX),
                (int)Math.Ceiling(visual.ActualHeight*dpi.DpiScaleY),dpi.PixelsPerInchX,dpi.PixelsPerInchY,PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var encoder=new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var output=File.Create(Path.Combine(AppContext.BaseDirectory,name));
            encoder.Save(output);
            captures.Add(name);
        }
        try
        {
            storageTimer.Stop();
            paired = masterPasswordConfigured = offlineCreationAvailable = true;
            if (Environment.GetCommandLineArgs().Contains("--ui-login-v3-focus"))
            {
                var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                if (!SizingWindowRect(handle,out var original))throw new InvalidOperationException("Window bounds unavailable.");
                foreach(int dpi in new[]{96,120,144,168})
                {
                    var bounds=original;
                    bounds.Right=bounds.Left+(int)Math.Round(960*dpi/96d);
                    bounds.Bottom=bounds.Top+(int)Math.Ceiling(610*dpi/96d);
                    SendDpiChange(handle,0x02E0,(IntPtr)(dpi | dpi<<16),ref bounds);
                    if(!SetQaWindowBounds(handle,IntPtr.Zero,bounds.Left,bounds.Top,bounds.Right-bounds.Left,
                            bounds.Bottom-bounds.Top,0x0014))
                        throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                    await Layout();
                    if(Environment.GetCommandLineArgs().Contains("--ui-qa-v59"))await CheckQaV59(Capture,dpi);
                    if(Environment.GetCommandLineArgs().Contains("--ui-qa-v60"))await CheckQaV60(Capture,CaptureVisual,dpi);
                    if(Environment.GetCommandLineArgs().Contains("--ui-qa-v65"))await CheckQaV65(Capture,CaptureVisual,dpi);
                    if(Environment.GetCommandLineArgs().Contains("--ui-qa-v66"))await CheckQaV66(Capture,dpi);
                    if(Environment.GetCommandLineArgs().Contains("--ui-qa-v71"))await CheckQaV71(Capture,CaptureVisual,dpi);
                    await CheckUnlockLayout(name=>{Capture(name);return Task.CompletedTask;},dpi);
                    if (Environment.GetCommandLineArgs().Any(arg=>arg is "--ui-qa-v59" or "--ui-qa-v60" or "--ui-qa-v65" or "--ui-qa-v66" or "--ui-qa-v71"))
                    {
                        sftpLocked=false;
                        DisplayUnlockedStorage();
                    }
                }
                if(Environment.GetCommandLineArgs().Contains("--ui-qa-v71"))
                {
                    var bounds=original;
                    bounds.Right=bounds.Left+1200;
                    bounds.Bottom=bounds.Top+960;
                    SendDpiChange(handle,0x02E0,(IntPtr)(96 | 96<<16),ref bounds);
                    if(!SetQaWindowBounds(handle,IntPtr.Zero,bounds.Left,bounds.Top,1200,960,0x0014))
                        throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                    await Layout();
                    await CheckQaV71(Capture,CaptureVisual,96,true);
                }
                if(Environment.GetEnvironmentVariable("WV_SFTP_LEASE_FIXTURE") is {Length:>0} leaseFixture)
                    await CheckSftpOwnedLease(leaseFixture);
                File.WriteAllText(Path.Combine(AppContext.BaseDirectory,"disclosure-result.json"),
                    JsonSerializer.Serialize(new{passed=true,baseline,captures,bindingErrors=bindingErrors.Errors.Count}));
                Application.Current.Shutdown(0);
                return;
            }
            bool statusFocus = Environment.GetCommandLineArgs().Contains("--ui-status-strip-focus");
            if (!baseline && !statusFocus)
            {
                await CheckSubmittedSolanaHistory(Capture);
                await CheckSubmittedTronHistory();
                await CheckTransactionNotificationDelivery();
                CheckSftpExchangeScope();
                await CheckHybridQrEnrollment(Capture);
                await CheckProtectionModeScreens(Capture);
                await CheckStandardFactorRetry(Capture);
                await CheckImportFieldFeedback(Capture);
                await CheckEvmHistoryWarning(Capture);
                await CheckMaskedActivityReferences(Capture);
                await CheckStatusAndBackupAccessibility(Capture);
            }
            Width = 1120; Height = 720;
            await Layout();

            if(!baseline)
            {
                var storageActivity=activityHub??throw new InvalidOperationException("Activity was not initialized.");
                var time=DateTimeOffset.UtcNow;
                storageActivity.RecordProfileSave(new(time,"update_record","192.0.2.14","/synthetic",
                    12,5242880,Removed:5));
                var saved=storageActivity.Items.First(i=>i.Action=="profile_save");
                ShowActivityPanel("Activity");
                activityPanel!.FocusOperation(saved.Id);
                await Layout();
                if(!Descendants(activityPanel).OfType<TextBlock>().Any(t=>t.IsVisible&&t.Text.Contains("5 old revisions removed")))
                    throw new InvalidOperationException("The profile-save Activity details were not shown.");
                if(Descendants(activityPanel).OfType<TextBlock>().Any(t=>t.IsVisible&&t.Text.Contains("192.0.2.14")))
                    throw new InvalidOperationException("The shareable Activity view exposed a storage host.");
                Capture("p191-activity");
                var reveal=Descendants(activityPanel).OfType<Button>().Single(b=>Equals(b.Content,"Show storage location"));
                reveal.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Layout();
                if(!Descendants(activityPanel).OfType<TextBlock>().Any(t=>t.IsVisible&&t.Text.Contains("192.0.2.14")))
                    throw new InvalidOperationException("The protected Activity storage location could not be revealed.");
                reveal.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                ShowActivityPanel("Log");
                await Layout();
                Capture("p191-log");
                CloseActivityPanel();
            }

            Int32Rect Bounds(FrameworkElement element)
            {
                var origin = ((FrameworkElement)Content).PointToScreen(new Point());
                var corners = new[] { new Point(), new Point(element.ActualWidth, 0), new Point(0, element.ActualHeight),
                    new Point(element.ActualWidth, element.ActualHeight) }.Select(point => element.PointToScreen(point) - origin).ToArray();
                var left = (int)Math.Round(corners.Min(p => p.X));
                var top = (int)Math.Round(corners.Min(p => p.Y));
                return new(left, top, (int)Math.Round(corners.Max(p => p.X)) - left,
                    (int)Math.Round(corners.Max(p => p.Y)) - top);
            }
            Button[] menu = [NavWallets, NavAddressBook, NavTransactions, NavBackups, NavPhone, NavStarter, NavAbout, NavHelp, NavSettings];
            var navBounds = new Dictionary<string, Int32Rect[]>();
            foreach (var size in statusFocus ? [] : new[] { (960d, 610d), (1120d, 720d), (1280d, 840d) })
            {
                Width = size.Item1; Height = size.Item2;
                await Layout();
                Int32Rect[]? first = null;
                string[] pages = menu.Select(b => (string)b.Tag).ToArray();
                foreach (string target in pages.Concat(pages.Reverse()).Concat(pages.Skip(3)).Append(pages[0]))
                {
                    Navigate(target);
                    await navigationTask;
                    await Layout();
                    var bounds = menu.SelectMany(b =>
                    {
                        var panel = (StackPanel)b.Content;
                        return new[] { Bounds(b), Bounds((FrameworkElement)panel.Children[0]), Bounds((FrameworkElement)panel.Children[1]) };
                    }).Append(Bounds(FooterArea)).ToArray();
                    first ??= bounds;
                    if (!baseline && !first.SequenceEqual(bounds))
                        throw new InvalidOperationException($"Navigation moved on {target} at {size}: {JsonSerializer.Serialize(bounds)}.");
                    navBounds[target] = bounds;
                    if (size.Item1 == 1120 && (target is "wallets" or "backups" or "phone" or "about") &&
                        !captures.Contains($"disclosure-nav-{target}.png")) Capture($"nav-{target}");
                }
                navigation.Add(new { width = ActualWidth, height = ActualHeight, dpi = VisualTreeHelper.GetDpi(this).PixelsPerInchX,
                    measurements = navBounds.ToDictionary(x => x.Key, x => x.Value) });
            }
            if (!baseline)
            {
                var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                var originalDpi = (int)VisualTreeHelper.GetDpi(Workspace).PixelsPerInchY;
                if (!SizingWindowRect(handle, out var originalBounds)) throw new InvalidOperationException("Window bounds unavailable.");
                var dpiMeasurements = new List<object>();
                var statusMeasurements = new List<object>();
                void SetDpi(int dpi, SizingRect bounds)
                {
                    SendDpiChange(handle, 0x02E0, (IntPtr)(dpi | dpi << 16), ref bounds);
                    const uint preserveActivationAndOrder = 0x0014;
                    if (!SetQaWindowBounds(handle, IntPtr.Zero, bounds.Left, bounds.Top,
                        bounds.Right - bounds.Left, bounds.Bottom - bounds.Top, preserveActivationAndOrder))
                        throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                }
                try
                {
                    foreach (int dpi in new[] {96,120,144,168})
                    {
                        var suggested = originalBounds;
                        suggested.Right = suggested.Left + (int)Math.Ceiling(960 * dpi / 96d);
                        suggested.Bottom = suggested.Top + (int)Math.Ceiling(610 * dpi / 96d);
                        SetDpi(dpi, suggested);
                        await Layout();
                        Workspace.InvalidateMeasure();
                        await Layout();
                        var measured = VisualTreeHelper.GetDpi(Workspace);
                        if (measured.PixelsPerInchY != dpi)
                            throw new InvalidOperationException($"WPF did not apply {dpi} DPI (measured {measured.PixelsPerInchY}).");
                        if (!SizingWindowRect(handle, out var actual) ||
                            actual.Right - actual.Left != suggested.Right - suggested.Left ||
                            actual.Bottom - actual.Top != suggested.Bottom - suggested.Top)
                            throw new InvalidOperationException($"The window was not 960 × 610 DIP at {dpi} DPI (physical bounds {actual.Right - actual.Left} × {actual.Bottom - actual.Top}).");
                        if(statusFocus)
                        {
                            statusMeasurements.Add(await CheckStatusBarAtMinimum(dpi, Capture));
                            await CheckWholeWalletRows(Capture);
                            if (dpi == 168) await CheckActivityHeaderIcons(Capture);
                            if (dpi is 96 or 168) await CheckSecurityActionWidths(dpi, Capture);
                            if (dpi is 96 or 168)
                            {
                                await CheckDisabledVerifyNavigation(Capture);
                                await CheckActivityButtonOpensActivity(Capture);
                            }
                            if(Environment.GetCommandLineArgs().Contains("--ui-storage-v40"))
                            {
                                const double unlockMinimumHeight = 610;
                                MinHeight=unlockMinimumHeight;
                                SetDpi(dpi,suggested);
                                await Layout();
                                await CheckUnlockLayout(name=>{Capture(name);return Task.CompletedTask;},dpi);
                                DisplayUnlockedStorage();
                            }
                            dpiMeasurements.Add(new {dpi, widthPixels=actual.Right-actual.Left,
                                heightPixels=actual.Bottom-actual.Top});
                            continue;
                        }
                        string[] pages = ["wallets","address_book","history","backups","phone","starter","about","help","settings"];
                        Int32Rect[]? expected = null;
                        var measurements = new Dictionary<string, Int32Rect[]>();
                        void Record(string page)
                        {
                            var bounds = menu.Select(Bounds).Append(Bounds(FooterArea)).ToArray();
                            expected ??= bounds;
                            if (!bounds.SequenceEqual(expected))
                                throw new InvalidOperationException($"Chrome moved on {page} at {dpi} DPI: {JsonSerializer.Serialize(bounds)} (expected {JsonSerializer.Serialize(expected)}).");
                            measurements[page] = bounds;
                        }
                        foreach (var target in pages.Concat(pages.Reverse()))
                        {
                            Navigate(target);
                            await navigationTask;
                            await Layout();
                            Record(target);
                            if (dpi == 168 && (target is "wallets" or "backups" or "phone" or "about") &&
                                !captures.Contains($"disclosure-dpi168-{target}.png")) Capture($"dpi168-{target}");
                        }
                        ShowOfflineTransferFiles();
                        await Layout(); Record("offline-help-closed");
                        var help = Descendants(PageHost).OfType<Expander>().First(e => e.IsVisible);
                        help.IsExpanded = true;
                        await Layout(); Record("offline-help-open");
                        help.IsExpanded = false;
                        await Layout(); Record("offline-help-closed-again");
                        if (!statusFocus)
                        {
                            if (dpi is 96 or 168) await CheckSecurityHandoffLayout(dpi, Capture);
                            await CheckStandardPrompts(dpi, Capture, Bounds);
                            if (dpi == 96) await CheckSecurityB3("min", Capture);
                            if (dpi == 168) await CheckSecurityB3("min-175", Capture);
                        }
                        statusMeasurements.Add(await CheckStatusBarAtMinimum(dpi, Capture));
                        dpiMeasurements.Add(new {dpi, widthPixels=actual.Right-actual.Left,
                            heightPixels=actual.Bottom-actual.Top, measurements});
                    }
                    var wide = originalBounds;
                    wide.Right = wide.Left + 1440;
                    wide.Bottom = wide.Top + 900;
                    SetDpi(96, wide);
                    await Layout();
                    if (!statusFocus) await CheckSecurityB3("wide", Capture);
                    await CheckPriorityStripAlertFit0343(new());
                    if(statusFocus && Environment.GetCommandLineArgs().Contains("--ui-storage-v40"))
                    {
                        await CheckActivityStripVisuals(Capture);
                        await CheckOlderHistoryPaging(Capture);
                        wide.Right=wide.Left+1120;
                        wide.Bottom=wide.Top+720;
                        SetDpi(96,wide);
                        await Layout();
                        await CheckEmptyWallets(Capture,(height,dpi)=>
                        {
                            var bounds=originalBounds;
                            bounds.Right=bounds.Left+1680;
                            bounds.Bottom=bounds.Top+(int)Math.Round(height*dpi/96d);
                            SetDpi(dpi,bounds);
                        });
                        SetDpi(96,wide);
                        await Layout();
                        await CheckProtectionModeScreens(Capture);
                        await CheckFreshProfileActivityStrip(Capture);
                        await CheckUsbStepsV48(Capture);
                        await CheckSecurityV40(Capture);
                        await CheckStorageV45(Capture);
                        await CheckEvmHistoryWarning(Capture);
                    }
                }
                finally
                {
                    SetDpi(originalDpi, originalBounds);
                    await Layout();
                }
                File.WriteAllText(Path.Combine(AppContext.BaseDirectory,"disclosure-dpi-measurements.json"),
                    JsonSerializer.Serialize(new { method = "WM_DPICHANGED test on Windows QA VPS", measurements = dpiMeasurements }));
                File.WriteAllText(Path.Combine(AppContext.BaseDirectory,"disclosure-v39-status-measurements.json"),
                    JsonSerializer.Serialize(statusMeasurements));
            }
            if (statusFocus)
            {
                await CheckQuietProfileSave(Capture);
                await CheckMoneroFirewallStartup(Capture);
                await CheckStableMoneroRuntime();
                File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "disclosure-result.json"),
                    JsonSerializer.Serialize(new { passed = true, baseline, captures, stableMoneroRuntime = true, bindingErrors = bindingErrors.Errors.Count }));
                return;
            }
            Width = 1120; Height = 720;
            if (!baseline) await CheckClearActivityConfirmation(Capture);
            Navigate("address_book");
            ShowRecipientEditor(null);
            await Layout();
            ComboBox Choice(string name) => Descendants(ContentHost).OfType<ComboBox>().Single(c => AutomationProperties.GetName(c) == name);
            var network = Choice("Network");
            var asset = Choice("Asset");
            var address = Descendants(ContentHost).OfType<TextBox>().Single(c => AutomationProperties.GetName(c) == "Full recipient address");
            var label = (FrameworkElement)AutomationProperties.GetLabeledBy(address);
            double Gap() => Bounds(label).Y - Bounds(asset).Y - Bounds(asset).Height;
            var emptyGap = Gap();
            Capture("recipient-no-network");
            network.SelectedValue = "solana";
            await Layout();
            var nativeGap = Gap();
            Capture("recipient-solana");
            network.SelectedValue = "ethereum";
            if (asset.Items.Cast<RecipientAssetChoice>().FirstOrDefault(option => option.Asset.Contract != null) is {} token)
                asset.SelectedItem = token;
            else
                asset.ItemsSource = new[] { new RecipientAssetChoice(new RecipientAsset("ethereum", "USDC",
                    "0x0000000000000000000000000000000000000001", 6), "Synthetic token") };
            if (asset.SelectedIndex < 0) asset.SelectedIndex = 0;
            await Layout();
            var tokenGap = Gap();
            network.SelectedIndex = -1;
            await Layout();
            if (!baseline && (emptyGap != nativeGap || Gap() != nativeGap || tokenGap <= nativeGap))
                throw new InvalidOperationException($"Recipient spacing was {emptyGap}/{nativeGap}/{tokenGap}/{Gap()} physical px.");
            string brushKey = "SecondaryTextBrush";
            string glyph = (string)FindResource("ComboBoxChevronDownGlyph");
            double glyphSize = (double)FindResource("ComboBoxChevronSize");
            var nativeChevron = Descendants(network).OfType<TextBlock>().Single(t => t.Name == "ChevronIcon");
            if (!baseline && (nativeChevron.Text != glyph || nativeChevron.FontSize != glyphSize ||
                !Equals(nativeChevron.Foreground, network.Foreground) || Bounds(nativeChevron).X < Bounds(network).X + Bounds(network).Width / 2))
                throw new InvalidOperationException("The Network ComboBox did not use the Fluent down chevron on the right.");

            Navigate("settings"); await Layout();
            var settingsText = Descendants(ContentHost).OfType<TextBlock>().Select(t => t.Text).ToArray();
            if (!baseline && (settingsText.Any(t => t.Contains("standalone") || t.Contains("Check confirmed transaction history every")) ||
                Descendants(ContentHost).OfType<CheckBox>().Count() != 2))
                throw new InvalidOperationException("Settings text or checkboxes are incorrect.");
            if (!baseline)
            {
                var right = Descendants(ContentHost).OfType<TextBlock>()
                    .Where(t => ReferenceEquals(t.Style, FindResource("NativeRightChevron"))).ToArray();
                if (right.Length != 6 || right.Any(t => t.Text != "\uE76C" || t.FontSize != glyphSize || t.FontFamily != nativeChevron.FontFamily ||
                    !Equals(t.Foreground, FindResource(brushKey))))
                    throw new InvalidOperationException("Settings links have inconsistent Fluent right chevrons.");
            }
            Capture("settings");
            Navigate("help"); await Layout();
            if (!baseline && Descendants(ContentHost).OfType<Button>().Any(b => AutomationProperties.GetName(b) == "Phone component licenses"))
                throw new InvalidOperationException("The phone licenses action survived in Windows Help.");
            Capture("help");
            Navigate("about"); await Layout();
            if (!baseline && !Descendants(ContentHost).OfType<TextBlock>().Any(t => t.Text.StartsWith("WalletVault ") && t.Text.Contains("Compatible Phone ")))
                throw new InvalidOperationException("About lost the Windows release version.");

            async Task Exercise(Expander item, string name)
            {
                await Layout();
                item.IsExpanded = false;
                item.BringIntoView();
                await Layout();
                item.ApplyTemplate();
                var header = Descendants(item).OfType<ToggleButton>().First();
                if (baseline)
                {
                    Capture(name + "-closed");
                    item.IsExpanded = true;
                    await Layout();
                    Capture(name + "-open");
                    return;
                }
                header.ApplyTemplate();
                if (header.Name != "HeaderSite" || header.Template.FindName("DisclosureChevron", header) is not TextBlock chevron ||
                    header.Template.FindName("HeaderSurface", header) is not Border surface)
                    throw new InvalidOperationException("Incorrect shared disclosure template: " + name);
                if (!item.IsVisible || header.ActualWidth <= 0 || header.ActualHeight <= 0 ||
                    !ReferenceEquals(chevron.Style, FindResource("NativeDropdownChevron")) ||
                    Math.Abs(header.ActualWidth - item.ActualWidth) > 1 ||
                    chevron.Text != glyph || chevron.FontSize != glyphSize ||
                    !Equals(chevron.FontFamily, FindResource("SymbolThemeFontFamily")) ||
                    !Equals(chevron.Foreground, FindResource(brushKey)) ||
                    (header.Padding != item.Padding || header.ActualHeight < item.MinHeight))
                    throw new InvalidOperationException($"Incorrect disclosure layout: {name}; width {header.ActualWidth}/{item.ActualWidth}, height {header.ActualHeight}, glyph {chevron.Text}, brush {chevron.Foreground}.");
                var closed = Bounds(chevron);
                var closedHeader = Bounds(header);
                if (closed.X < closedHeader.X + closedHeader.Width / 2 ||
                    chevron.LayoutTransform is RotateTransform { Angle: 180 })
                    throw new InvalidOperationException("Incorrect collapsed chevron: " + name);
                Capture(name + "-closed");
                item.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
                await Layout();
                // Native focus assertions are run on the visible approval fixtures.
                // Some in-app navigation targets restore their own focus asynchronously.
                bool verifyKeyboard = name == "wizard-manual";
                if (verifyKeyboard && (!header.IsKeyboardFocused || !Equals(surface.BorderBrush, FindResource("AccentBrush"))))
                    throw new InvalidOperationException("Keyboard focus ring missing: " + name);
                void KeyPress(Key key, RoutedEvent routedEvent) => header.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,
                    PresentationSource.FromVisual(header)!, 0, key) { RoutedEvent = routedEvent });
                if (verifyKeyboard) KeyPress(Key.Enter, Keyboard.KeyDownEvent);
                else
                {
                    if (UIElementAutomationPeer.CreatePeerForElement(header)?.GetPattern(PatternInterface.Toggle)
                        is not IToggleProvider toggle)
                        throw new InvalidOperationException("Header toggle pattern is missing: " + name);
                    toggle.Toggle();
                }
                await Layout();
                if (!item.IsExpanded) throw new InvalidOperationException("Header did not expand " + name);
                var expanded = Bounds(chevron);
                var expandedHeader = Bounds(header);
                if (chevron.LayoutTransform is not RotateTransform { Angle: 180 } ||
                    expanded.X - expandedHeader.X != closed.X - closedHeader.X ||
                    expanded.Y - expandedHeader.Y != closed.Y - closedHeader.Y ||
                    (expanded.Width, expanded.Height) != (closed.Width, closed.Height) ||
                    (expandedHeader.Width, expandedHeader.Height) != (closedHeader.Width, closedHeader.Height) ||
                    item.Template.FindName("DisclosureContent", item) is not FrameworkElement opened || !opened.IsVisible)
                    throw new InvalidOperationException($"Chevron moved or failed to rotate: {name}; {closed}/{closedHeader} → {expanded}/{expandedHeader}.");
                if (UIElementAutomationPeer.CreatePeerForElement(item)?.GetPattern(PatternInterface.ExpandCollapse)
                    is not IExpandCollapseProvider automation || automation.ExpandCollapseState != ExpandCollapseState.Expanded)
                    throw new InvalidOperationException("Disclosure did not expose its expanded state through UIA.");
                if (FluentTheme.Dark && item.Content is Panel panel &&
                    panel.Children.OfType<TextBlock>().FirstOrDefault() is {} bodyText &&
                    !Equals(bodyText.Foreground, FindResource("TextBrush")))
                    throw new InvalidOperationException("Expanded text is not legible in dark mode: " + name);
                if (FluentTheme.Dark && !Equals(header.Foreground, FindResource("TextBrush")))
                    throw new InvalidOperationException("Header text is not legible in dark mode: " + name);
                Capture(name + "-open");
                if (verifyKeyboard)
                {
                    KeyPress(Key.Space, Keyboard.KeyDownEvent);
                    KeyPress(Key.Space, Keyboard.KeyUpEvent);
                }
                else automation.Collapse();
                await Layout();
                if (item.IsExpanded) throw new InvalidOperationException("Disclosure did not close: " + name);
                item.IsEnabled = false;
                await Layout();
                if (!Equals(chevron.Foreground, FindResource("DisabledTextBrush")))
                    throw new InvalidOperationException("Incorrect disabled chevron: " + name);
                item.IsEnabled = true;
                disclosures.Add(name);
            }

            // These are the real controls in the shipping views, with no request or response data attached.
            Navigate("settings");
            var wizard = new WizardFlowPage();
            wizard.Configure("Phone approval · layout test", "Synthetic display for the USB fallback controls.", "USB files", false, true,
                new WizardStep("Approve on your phone", "Use the connected phone or open a response file."));
            wizard.UsbDevices.SetTargets([new UsbTarget("Synthetic phone", "synthetic", false)]);
            wizard.UsbDevices.SelectedItem = new UsbTarget("Synthetic phone", "synthetic", false);
            ContentHost.Content = wizard;
            await Exercise(wizard.Manual, "wizard-manual");
            var cardHeight = wizard.PhoneCard.ActualHeight;
            wizard.UsbDevices.IsDropDownOpen = true;
            await Layout();
            if (!wizard.UsbDevices.IsDropDownOpen || wizard.PhoneCard.ActualHeight != cardHeight ||
                Math.Abs(wizard.UsbDevices.ActualHeight - wizard.Refresh.ActualHeight) > 1)
                throw new InvalidOperationException("Wizard USB selector changed the device row.");
            wizard.UsbDevices.IsDropDownOpen = false;
            var phone = new PhoneAuthorization();
            phone.FileReturn.Visibility = Visibility.Visible;
            phone.Identity.Visibility = phone.IdentityLabel.Visibility = Visibility.Collapsed;
            phone.QrButton.Visibility = phone.QrHint.Visibility = phone.Paging.Visibility = Visibility.Collapsed;
            ContentHost.Content = phone;
            await Exercise(phone.ManualImport, "authorization-import");
            phone.UseUsbLayout();
            var phoneTarget = new UsbTarget("Synthetic phone", "synthetic", false);
            phone.SetUsbTargets([phoneTarget]);
            phone.UsbDevices.SelectedItem = phoneTarget;
            await Layout();
            phone.UsbDevices.IsDropDownOpen = true;
            await Layout();
            phone.SetUsbTargets([phoneTarget, new UsbTarget("USB drive", "test", false)]);
            if (!phone.UsbDevices.IsDropDownOpen || phone.UsbDevices.SelectedItem as UsbTarget != phoneTarget ||
                phone.UsbState.IsVisible || Math.Abs(phone.UsbDevices.ActualHeight - phone.RefreshUsb.ActualHeight) > 1)
                throw new InvalidOperationException("USB device refresh changed the active selector.");
            phone.UsbDevices.IsDropDownOpen = false;
            await Exercise(phone.ManualExport, "authorization-export");

            async Task ExercisePage(string name, Action open)
            {
                Navigate("settings"); open(); await Layout();
                await Exercise(Descendants(PageHost).OfType<Expander>().First(e => e.IsVisible && e.ActualWidth > 0), name);
            }
            await ExercisePage("offline-payment", ShowOfflineTransferFiles);
            await ExercisePage("offline-monero", () => ShowMoneroExchange());

            await ExercisePage("setup-options", () => ShowSetupWizard());
            await ExercisePage("phone-security-details", () => ShowConnectionSettings());
            Navigate("backups");
            var connection = new SftpConnectionSettings
            {
                Host = "backup.example.invalid", Password = "synthetic-ui-fixture",
                Fingerprint = "SHA256:" + Convert.ToBase64String(new byte[32]).TrimEnd('=')
            };
            // Construct a disconnected session only to expose the existing connection editor.
            using (var session = (SftpProfileSession)Activator.CreateInstance(typeof(SftpProfileSession),
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, null,
                [connection, new byte[32], new byte[16]], null)!)
            {
                core.Remote = session;
                try
                {
                    ShowPortableBackupForm(initialDestination:1); await Layout();
                    await Exercise(Descendants(PageHost).OfType<Expander>()
                        .Single(e => Equals(e.Header, "Use a different backup connection")), "backup-connection");
                }
                finally { core.Remote = null; }
            }
            core.RemoteRequired = true;
            sftpLocked = true;
            try
            {
                ShowSftpUnlock(); await Layout();
                await Exercise(Descendants(PrivacyContent).OfType<Expander>()
                    .Single(e => Equals(e.Header, "Connection settings and server-loss recovery")), "sftp-repair");
            }
            finally
            {
                core.RemoteRequired = sftpLocked = false;
                DisplayUnlockedStorage();
            }

            if (!baseline)
            {
                Navigate("starter"); await Layout();
                var firstSection = Descendants(ContentHost).OfType<Expander>().First();
                await Exercise(firstSection, "starter-chapter");
            }
            else
            {
                Navigate("starter"); await Layout(); Capture("starter-chapter-open");
            }
            if (!baseline)
            {
                Width = 960; Height = 610;
                FluentTheme.Apply(this, true, false);
                await ExercisePage("offline-payment-dark-min", ShowOfflineTransferFiles);
            }
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "disclosure-result.json"),
                JsonSerializer.Serialize(new { passed = true, baseline, captures, disclosures, emptyGap, nativeGap, tokenGap, navigation,
                    bindingErrors = bindingErrors.Errors.Count }));
            Application.Current.Shutdown(0);
        }
        catch (Exception error)
        {
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "disclosure-error.txt"), error.ToString());
            Application.Current.Shutdown(1);
        }
        finally { System.Diagnostics.PresentationTraceSources.DataBindingSource.Listeners.Remove(bindingErrors); }
    }
}
