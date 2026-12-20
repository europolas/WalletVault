using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace WalletVault;

public partial class MainWindow
{
    private UsbTarget? approvalTargetForTest;

    private static void CheckInlinePassword(PasswordBox password, Button action)
    {
        if (password.Parent is not PasswordRevealField field || field.Parent is not Grid row ||
            !field.IsVisible || field.ActualWidth <= 0 ||
            Math.Abs(action.TranslatePoint(new Point(), field).X - field.ActualWidth - VerticalBlockPanel.Gap) > 1 ||
            Math.Abs(action.TranslatePoint(new Point(), field).Y) > 1 ||
            Math.Abs(action.TranslatePoint(new Point(action.ActualWidth, 0), row).X - row.ActualWidth) > 1)
            throw new InvalidOperationException("Password and action must fill one row with the standard gap.");
    }

    private static void CheckBlockSpacing(VerticalBlockPanel panel)
    {
        double bottom = 0;
        foreach (var block in panel.Children.OfType<FrameworkElement>().Where(item => item.IsVisible && item.ActualHeight > 0))
        {
            double top = block.TranslatePoint(new Point(), panel).Y;
            if (Math.Abs(top - bottom - (bottom > 0 ? 12 : 0)) > 1)
                throw new InvalidOperationException($"Unexpected gap before {block.Name} in {panel.Name}: {top - bottom} DIP.");
            bottom = top + block.ActualHeight;
        }
    }

    private void CheckPageCountdown()
    {
        var session = PageTitleRow.Children.OfType<SessionCountdown>().Single();
        if (!session.IsVisible || session.Countdown.Text == "—" ||
            Math.Abs(session.TranslatePoint(new Point(session.ActualWidth, 0), PageTitleRow).X - PageTitleRow.ActualWidth) > 1 ||
            Math.Abs(session.TranslatePoint(new Point(0, session.ActualHeight / 2), PageTitle).Y - PageTitle.ActualHeight / 2) > 1)
            throw new InvalidOperationException("The session timer must appear at the right of the page title.");
    }

    private static void CheckApprovalHeader(ApprovalHeader header)
    {
        double Center(FrameworkElement element) => element.TranslatePoint(new Point(0, element.ActualHeight / 2), header).Y;
        var title = header.Title;
        if (!header.Back.IsVisible || Math.Abs(header.Back.ActualHeight - title.ActualHeight) > 1 ||
            Math.Abs(Center(header.Back) - Center(title)) > 1 ||
            Math.Abs(header.Subtitle.TranslatePoint(new Point(), title).Y - title.ActualHeight - 2) > 1 ||
            header.TransportChip.IsVisible && (Math.Abs(Center(header.TransportChip) - Center(title)) > 1 ||
                Math.Abs(header.TransportChip.TranslatePoint(new Point(), title).X - title.ActualWidth - 8) > 1) ||
            header.Session.IsVisible && (Math.Abs(Center(header.Session) - Center(title)) > 1 ||
                Math.Abs(header.Session.TranslatePoint(new Point(header.Session.ActualWidth, 0), header).X - header.ActualWidth) > 1))
            throw new InvalidOperationException("Misaligned approval header for " + title.Text);
    }

    private static void CheckWizardStepLabels(WizardFlowPage wizard)
    {
        CheckBlockSpacing((VerticalBlockPanel)wizard.PageScroll.Content);
        CheckBlockSpacing(wizard.Steps);
        CheckApprovalHeader(wizard.WizardHeader);
        var header = wizard.WizardHeader;
        double gap = wizard.PageScroll.TranslatePoint(new Point(), header).Y - header.ActualHeight;
        if (header.TranslatePoint(new Point(), wizard).Y < -1 || Math.Abs(gap - VerticalBlockPanel.Gap) > 1)
            throw new InvalidOperationException("Wizard header or content gap moved outside the standard layout.");
        foreach (var layer in wizard.Steps.Children.OfType<Grid>())
        {
            var row = layer.Children.OfType<Grid>().Single();
            var labels = row.Children.OfType<StackPanel>().Single(panel => Grid.GetColumn(panel) == 1);
            if (labels.Children.Count != 2 || labels.Children[0] is not TextBlock title ||
                labels.Children[1] is not TextBlock subtitle || !title.IsVisible || !subtitle.IsVisible ||
                string.IsNullOrWhiteSpace(title.Text) || string.IsNullOrWhiteSpace(subtitle.Text) ||
                Math.Abs(subtitle.TranslatePoint(new Point(), title).Y - title.ActualHeight - 4) > 1)
                throw new InvalidOperationException("Each wizard step needs a title and a separate subtitle 4 DIP below it.");
        }
    }

    private async Task RunWizardFocusChecks()
    {
        try
        {
            storageTimer.Stop();
            Width = 1280;
            Height = 840;
            paired = masterPasswordConfigured = offlineCreationAvailable = true;
            async Task Capture(string name, bool disabledNavigation = true)
            {
                await Dispatcher.InvokeAsync(() => UpdateLayout(), DispatcherPriority.ContextIdle);
                if(name=="pairing-type")
                {
                    if(PageTitle.Text!="Change phone pairing type" || !BackButton.IsVisible ||
                        !Descendants(ContentHost).OfType<Button>().Any(b => AutomationProperties.GetName(b)=="Continue"))
                        throw new InvalidOperationException("Missing pairing type controls.");
                }
                else if(name=="providers")
                {
                    if(PageHost.Content is not ScrollViewer ||
                       !Descendants(ContentHost).OfType<ComboBox>().Any(c=>c.IsVisible && c.SelectedValue is string))
                        throw new InvalidOperationException("Missing provider network selection.");
                }
                else if(name=="application-lock")
                {
                    if(!FormDialogOverlay.IsVisible||PageHost.Content is WizardFlowPage)
                        throw new InvalidOperationException(name + " did not use the shared modal.");
                }
                else
                {
                    if (PageHost.Content is not WizardFlowPage wizard || !wizard.IsVisible)
                        throw new InvalidOperationException(name + " did not use the shared wizard.");
                    CheckWizardStepLabels(wizard);
                    if (!Descendants(wizard).OfType<Grid>().Any(row => AutomationProperties.GetName(row).StartsWith("Step 1 of ")))
                        throw new InvalidOperationException(name + " did not expose a numbered UIA step.");
                }
                if (disabledNavigation && (NavWallets.IsEnabled || NavHelp.IsEnabled))
                    throw new InvalidOperationException(name + " left navigation enabled.");
                if (!disabledNavigation && (!NavWallets.IsEnabled || !NavHelp.IsEnabled))
                    throw new InvalidOperationException(name + " blocked navigation after completion.");
                var root = (FrameworkElement)Content;
                var bitmap = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(root);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var output = File.Create(Path.Combine(AppContext.BaseDirectory, "wizard-" + name + ".png"));
                encoder.Save(output);
            }
            Navigate("phone");
            ShowVerifiedPinChange();
            await Capture("change-phone-pin");
            ShowSetupWizard();
            await Capture("pair-phone");
            ShowSecurityWorkspace("replace");
            ShowRebindTpmEditor(true);
            await Capture("change-phone");
            Navigate("create");
            await Capture("create-key");
            Navigate("import");
            await Capture("add-keys");
            Navigate("backups");
            ShowPortableBackupForm();
            await Capture("create-backup");
            var backup = (WizardFlowPage)PageHost.Content;
            var backupPassword = Descendants(backup).OfType<PasswordBox>()
                .Single(box => AutomationProperties.GetName(box) == WizardFlowPage.PcPasswordLabel);
            var createBackup = Descendants(backup).OfType<Button>()
                .Single(button => AutomationProperties.GetName(button) == "Create encrypted backup");
            if (createBackup.IsEnabled) throw new InvalidOperationException("Backup accepted an empty PC password.");
            backupPassword.Password = "synthetic-backup-password";
            if (!createBackup.IsEnabled) throw new InvalidOperationException("Backup stayed disabled after entering the password.");
            backupPassword.Clear();
            if (createBackup.IsEnabled) throw new InvalidOperationException("Backup stayed enabled after clearing the password.");
            var backupOutput = Descendants(backup).OfType<TextBox>()
                .Single(box => AutomationProperties.GetName(box) == "Local archive");
            backupOutput.Text = Path.Combine(CoreClient.DataRoot, "wizard-unused-backup.wvbackup");
            core.ExecuteForSmokeTest = (data, _, _, _) =>
            {
                if (!Equals(data["action"], "backup_full")) throw new InvalidOperationException("Unexpected backup fixture request.");
                throw new CoreOperationException("PASSWORD_NOT_ACCEPTED", WizardFlowPage.PcPasswordRejected);
            };
            try
            {
                bool ShowsBackupRejection() => Descendants(backup).OfType<TextBlock>().Any(t =>
                    t.IsVisible && t.Text == WizardFlowPage.PcPasswordRejected);
                backupPassword.Password = "wrong-synthetic-backup-password";
                createBackup.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitForWizardCondition(ShowsBackupRejection);
                backupPassword.Password = "edited-synthetic-backup-password";
                if (ShowsBackupRejection() || !createBackup.IsEnabled)
                    throw new InvalidOperationException("Editing a rejected backup password left its old error.");
                createBackup.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitForWizardCondition(ShowsBackupRejection);
                backupPassword.Clear();
                if (ShowsBackupRejection() || createBackup.IsEnabled || !backupOutput.Text.EndsWith("wizard-unused-backup.wvbackup"))
                    throw new InvalidOperationException("Clearing a rejected backup password did not reset its error and button.");
                await Capture("backup-password-cleared");
            }
            finally { core.ExecuteForSmokeTest = null; }
            var saved = records.ToArray();
            records.Clear();
            bool wasUsb = FluentTheme.UseUsbFiles;
            try
            {
                FluentTheme.SetFileTransport(false, false);
                Navigate("phone");
                ShowVerifiedPinChange();
                await Capture("pin-start-qr");
                CheckFirstAction("Start");
                ShowReplacePhoneEditor();
                await Capture("change-phone-qr");
                CheckFirstAction("Show replacement phone QR");
            }
            finally { FluentTheme.SetFileTransport(wasUsb, false); }
            void CheckFirstAction(string name)
            {
                var flow = (WizardFlowPage)PageHost.Content;
                var action = Descendants(flow).OfType<Button>().Single(b => AutomationProperties.GetName(b) == name);
                if (!action.IsVisible || flow.GetStepContent(0) is not UIElement first || !flow.StepCard.IsAncestorOf(first) ||
                    (first != action && !first.IsAncestorOf(action)))
                    throw new InvalidOperationException(name + " must be inside the first step.");
            }
            Navigate("backups");
            paired = masterPasswordConfigured = false;
            RestorePortableBackupFromServer();
            await Capture("restore-backup");
            foreach (var record in saved) records.Add(record.Key, record.Value);
            paired = masterPasswordConfigured = true;
            Navigate("wallets");
            var review = Ask("Approve and send this payment?", "Synthetic payment reviewed without signing.", payment:true);
            await Capture("send-review");
            ((WizardFlowPage)PageHost.Content).Back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (await review) throw new InvalidOperationException("Cancelling review authorized the payment.");
            await CheckOnlinePaymentWizard(Capture);
            var resultWizard = (WizardFlowPage)PageHost.Content;
            if (resultWizard.FinalStep != 5) throw new InvalidOperationException("Payment did not retain six steps.");
            Descendants(resultWizard).OfType<Button>().Single(button => AutomationProperties.GetName(button) == "Open Transactions")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (page != "history" || !NavWallets.IsEnabled) throw new InvalidOperationException("Transactions is blocked after payment.");
            NavWallets.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (page != "wallets") throw new InvalidOperationException("Left navigation does not leave Transactions.");
            await CheckOnlinePaymentWizard(Capture, "tron");
            await CheckPaymentUsbRetry(Capture);
            Navigate("phone");
            await Dispatcher.InvokeAsync(() => UpdateLayout(), DispatcherPriority.ContextIdle);
            if (PageHost.Content is WizardFlowPage || !NavWallets.IsEnabled || !NavHelp.IsEnabled)
                throw new InvalidOperationException("The Security overview unexpectedly blocked navigation.");
            Descendants(ContentHost).OfType<Button>().Single(button => AutomationProperties.GetName(button) == "Change pairing")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Capture("pairing-type", false);
            BackButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (PageHost.Content is WizardFlowPage || !NavWallets.IsEnabled)
                throw new InvalidOperationException("Cancelling the Pairing type wizard did not restore navigation.");
            await Dispatcher.InvokeAsync(() => UpdateLayout(), DispatcherPriority.ContextIdle);
            var applicationLock = Descendants(ContentHost).OfType<Button>()
                .Single(button => AutomationProperties.GetName(button) == "Lock settings");
            applicationLock.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Capture("application-lock");
            if(!FormDialogOverlay.IsVisible||PageHost.Content is WizardFlowPage||NavWallets.IsEnabled)
                throw new InvalidOperationException("Application lock did not open a modal over Security.");
            var lockPassword = Descendants(FormDialogHost).OfType<PasswordBox>().Single();
            var saveLock = Descendants(FormDialogHost).OfType<Button>()
                .Single(button => AutomationProperties.GetName(button) == "Save");
            if (saveLock.IsEnabled) throw new InvalidOperationException("Application lock accepted an empty PC password.");
            lockPassword.Password = "synthetic-lock-password";
            if (!saveLock.IsEnabled) throw new InvalidOperationException("Application lock stayed disabled after password entry.");
            lockPassword.Clear();
            if (saveLock.IsEnabled) throw new InvalidOperationException("Application lock stayed enabled after clearing.");
            closeFormDialog!.Invoke();
            await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ContextIdle);
            if (page != "phone" || !NavWallets.IsEnabled || PageHost.Content is WizardFlowPage)
                throw new InvalidOperationException("Application lock Cancel did not return to Security.");
            ShowPasswordChange();
            await Capture("pc-password");
            var passwordChange = (WizardFlowPage)PageHost.Content;
            var changeInputs = Descendants(passwordChange).OfType<PasswordBox>().ToArray();
            var change = Descendants(passwordChange).OfType<Button>()
                .Single(button => AutomationProperties.GetName(button) == "Change password for all records");
            foreach (var input in changeInputs)
            {
                if (change.IsEnabled) throw new InvalidOperationException("PC password change enabled with a required field empty.");
                input.Password = "synthetic-change-password";
            }
            if (!change.IsEnabled) throw new InvalidOperationException("PC password change stayed disabled after all three passwords were entered.");
            changeInputs[1].Clear();
            if (change.IsEnabled) throw new InvalidOperationException("PC password change stayed enabled after the new password was cleared.");
            Navigate("phone");
            await navigationTask;
            var storageDialog=ShowProfileStorageDialog();
            UpdateLayout();
            if(!FormDialogOverlay.IsVisible||NavWallets.IsEnabled)
                throw new InvalidOperationException("Profile storage did not open a modal over Security.");
            closeFormDialog!.Invoke();
            await storageDialog;
            ShowSecurityWorkspace("phrase");
            await Capture("recovery-phrase");
            Navigate("providers");
            await Capture("providers",false);
            Navigate("wallets");
            operation = new CancellationTokenSource();
            SetNavigationEnabled(false);
            var authorization = ShowQr(new JsonObject { ["purpose"]="change_pin", ["frames"]=new JsonArray(),
                ["remaining_ms"]=10000, ["response_transport"]="encrypted_usb_file" });
            await Capture("pin-authorization");
            lastOperationActionForPinChange = true;
            var pinWizard = (WizardFlowPage)PageHost.Content;
            var password = PromptWizardPassword(pinWizard, new JsonObject { ["remaining_ms"] = 10000 });
            if (!pinChangeReceiptVerified) throw new InvalidOperationException("The PC step did not retain the verified receipt state.");
            CheckPcPasswordConfirmation(pinWizard, "synthetic-pin-confirmation");
            pinWizard.Back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (!ErrorOverlay.IsVisible || !ErrorPromptMessage.Text.Contains("already saved", StringComparison.Ordinal))
                throw new InvalidOperationException("Cancelling after the phone saved its PIN did not show a warning.");
            ErrorPromptCancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.InvokeAsync(() => UpdateLayout(), DispatcherPriority.ContextIdle);
            if (password.IsCompleted || operation.IsCancellationRequested)
                throw new InvalidOperationException("Keeping PC confirmation open cancelled the operation.");
            pinWizard.Back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ErrorPromptOk.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            try { await password.WaitAsync(TimeSpan.FromSeconds(3)); } catch (OperationCanceledException) { }
            if (!operation.IsCancellationRequested) throw new InvalidOperationException("Leaving PC confirmation did not cancel its wait.");
            lastOperationActionForPinChange = pinChangeReceiptVerified = false;
            operation.Cancel();
            try { await authorization; } catch (OperationCanceledException) { }
            operation.Dispose();
            operation = null;
            await CheckVerifyRequestProgress(Capture);
            await CheckRecoveryPhraseRetry(Capture);
            await CheckVerifyBatchConfirm(Capture);
            Navigate("wallets");
            if (!NavWallets.IsEnabled || !NavHelp.IsEnabled) throw new InvalidOperationException("Navigation stayed disabled after leaving approval.");
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory,"wizard-focus-result.json"), JsonSerializer.Serialize(new { passed = true, screenshots = 25, physical = false }));
            Application.Current.Shutdown(0);
        }
        catch (Exception error)
        {
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory,"wizard-focus-error.txt"), error.ToString());
            Application.Current.Shutdown(2);
        }
    }

    private async Task CheckOnlinePaymentWizard(Func<string, bool, Task> capture, string network = "solana")
    {
        bool tron = network == "tron";
        var source = records.First(record => Network(record.Value) == network);
        var file = source.Value.DeepClone().AsObject();
        file["header"]!["version"] = 4;
        string recipient = tron ? "T9yD14Nj9j7xAB4dbGeiX9h8unkKHxuWwb" : "11111111111111111111111111111111";
        string symbol = tron ? "TRX" : "SOL";
        const string txid = "synthetic-transaction";
        const string phoneCode = "ABCD2345EFGH";
        const string passwordValue = "synthetic-wizard-password";
        const string recipientId = "b8e3a9ac-4a05-497b-890b-b2be610b589f";
        int signed = 0, broadcasts = 0;
        var recipientRecord = source.Value.DeepClone().AsObject();
        Header(recipientRecord)["vault_id"] = recipientId;
        Record(recipientRecord)["address"] = recipient;
        records.Add(recipientId, recipientRecord);
        var priorProvider = providers.GetValueOrDefault(network);
        var provider = new ProviderConnection { ProviderId = "custom", Endpoint = "http://127.0.0.1:1" };
        providers[network] = provider;
        var refreshed = new HashSet<string>();
        core.ExecuteForSmokeTest = async (request, optical, secret, token) =>
        {
            token.ThrowIfCancellationRequested();
            switch (request["action"])
            {
                case "prepare_transfer":
                    return new()
                    {
                        ["plan"] = new JsonObject { ["kind"]=network, ["to"]=recipient },
                        ["summary"] = new JsonObject { ["recipient"]=recipient, ["amount"]="0.001", ["symbol"]=symbol,
                            ["fee"]=tron ? "0.268" : "0.000005", ["fee_symbol"]=symbol, ["energy_limit"]="0",
                            ["bandwidth_estimate"]="0.268", ["activation_estimate"]="0" }
                    };
                case "sign_transfer":
                    var phone = await optical!(new JsonObject { ["purpose"]="sign", ["frames"]=new JsonArray("synthetic-public-approval"),
                        ["response_characters"]=12, ["remaining_ms"]=15000 });
                    if (Text(JsonNode.Parse(phone)?["response"]) != phoneCode)
                        throw new InvalidOperationException("The simulated phone reply did not reach signing.");
                    var password = await secret!(new JsonObject { ["field"]="password", ["remaining_ms"]=15000 });
                    if (Text(JsonNode.Parse(password)?["password"]) != passwordValue)
                        throw new InvalidOperationException("The PC password did not reach signing.");
                    signed++;
                    return new() { ["signed"]=new JsonObject { ["txid"]=txid, ["plan"]=((JsonObject)request["plan"]!).DeepClone() } };
                case "broadcast_transfer":
                    if (signed != (tron ? 3 : 1) || Text(((JsonObject)request["signed"]!)["txid"]) != txid ||
                        PageHost.Content is not WizardFlowPage { ActiveStep: 5 })
                        throw new InvalidOperationException("Broadcast did not follow both payment approvals.");
                    broadcasts++;
                    return new();
                case "balance":
                    string id = (string)request["vault_id"]!;
                    if (broadcasts == 1) refreshed.Add(id);
                    return new() { ["amount"] = id == recipientId ? "0.001" : "0.998995" };
                case "transfer_history":
                case "address_history":
                    return new() { ["entries"] = new JsonArray() };
                case "validate_address":
                    return new() { ["valid"] = true };
                case "list_recipients":
                    return new() { ["entries"] = new JsonArray(), ["recipients"] = new JsonArray() };
                default: return new();
            }
        };
        try
        {
            void Escape() => RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(this)!, 0, Key.Escape)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            foreach (string exit in tron ? new[] { "Escape from broadcast", "Back from broadcast", "Confirm" } : new[] { "Back", "Escape", "Confirm" })
            {
                Navigate("wallets");
                selectedId = source.Key;
                string draftUnit = tron ? FluentTheme.FiatCurrency : symbol;
                string draftAmount = tron ? "1.25" : "0.001";
                pendingSendDraft = new SendDraft(source.Key, storageEpoch, recipient, draftAmount, draftUnit, false, null, false, "");
                var payment = CompletePayment(file, source.Key, provider, recipient, "0.001");
                var wizard = (WizardFlowPage)PageHost.Content;
                await Dispatcher.InvokeAsync(() => UpdateLayout(), DispatcherPriority.ContextIdle);
                var proceed = Descendants(wizard.GetStepContent(0)!).OfType<Button>()
                    .Single(button => AutomationProperties.GetName(button) == Ui.Get("Ui_ServicePages_052"));
                proceed.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitForWizardCondition(() => wizard.ActiveStep == 2);
                var authorization = (PhoneAuthorization)wizard.GetStepContent(2)!;
                if (!ReferenceEquals(wizard, PageHost.Content) || !authorization.Response.CodeBox.IsEnabled || !authorization.Submit.IsEnabled)
                    throw new InvalidOperationException("The signing wizard blocked the simulated phone response.");
                authorization.Response.CodeBox.Text = phoneCode;
                authorization.Submit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitForWizardCondition(() => wizard.ActiveStep == 4);
                var (password, confirm) = CheckPcPasswordConfirmation(wizard, passwordValue);
                if (!ReferenceEquals(wizard, PageHost.Content) || !password.IsEnabled ||
                    !wizard.Back.IsEnabled || NavWallets.IsEnabled)
                    throw new InvalidOperationException("PC password confirmation or cancellation was blocked.");
                password.Password = passwordValue;
                if (!tron && exit == "Confirm") await capture("send-password", true);
                if (exit == "Escape") Escape();
                else (exit == "Back" ? wizard.Back : confirm).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (tron)
                {
                    await WaitForWizardCondition(() => wizard.ActiveStep == 5 && wizard.GetStepContent(5) != null);
                    await Dispatcher.InvokeAsync(() => UpdateLayout(), DispatcherPriority.ContextIdle);
                    var broadcast = Descendants(wizard.GetStepContent(5)!).OfType<Button>()
                        .Single(button => AutomationProperties.GetName(button) == "Broadcast payment");
                    if (broadcasts != 0 || !ReferenceEquals(wizard, PageHost.Content) || !broadcast.IsEnabled)
                        throw new InvalidOperationException("TRON did not wait for explicit broadcast in step six.");
                    if (exit == "Confirm")
                    {
                        await capture("tron-broadcast", true);
                        broadcast.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }
                    else
                    {
                        if (exit == "Escape from broadcast") Escape();
                        else wizard.Back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        await WaitForWizardCondition(() => ErrorOverlay.IsVisible);
                        if (ErrorPromptMessage.Text != "Nothing was sent." || sendView is not {} tronDraft ||
                            tronDraft.RecipientAddress.Text != recipient || tronDraft.Amount.Text != draftAmount ||
                            !Equals(tronDraft.AmountUnit.SelectedItem, draftUnit))
                            throw new InvalidOperationException("Stopping at Broadcast did not explain cancellation or restore the TRON draft.");
                        ErrorPromptOk.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        await payment.WaitAsync(TimeSpan.FromSeconds(8));
                        if (broadcasts != 0 || page != "send" || !NavWallets.IsEnabled)
                            throw new InvalidOperationException("Stopping at Broadcast submitted a TRON payment or left navigation locked.");
                        continue;
                    }
                }
                if (exit != "Confirm")
                {
                    await WaitForWizardCondition(() => ErrorOverlay.IsVisible);
                    if (!ErrorPromptMessage.Text.Contains("No payment was submitted", StringComparison.Ordinal))
                        throw new InvalidOperationException("The cancellation did not report that no payment was submitted.");
                    ErrorPromptOk.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                await payment.WaitAsync(TimeSpan.FromSeconds(8));
                if (exit != "Confirm" && (signed != 0 || broadcasts != 0 || page != "send" || !NavWallets.IsEnabled ||
                    sendView is not {} draft || draft.RecipientAddress.Text != recipient || draft.Amount.Text != "0.001" ||
                    !Equals(draft.AmountUnit.SelectedItem, "SOL")))
                    throw new InvalidOperationException("Stopping at PC confirmation did not safely return to Send.");
            }
            if (signed != (tron ? 3 : 1) || broadcasts != 1) throw new InvalidOperationException("The complete simulated payment was not submitted exactly once.");
            await WaitForWizardCondition(() => refreshed.SetEquals([source.Key, recipientId]) &&
                balances.GetValueOrDefault(source.Key) == "0.998995 " + symbol && balances.GetValueOrDefault(recipientId) == "0.001 " + symbol);
            await capture(tron ? "tron-send-complete" : "send-complete", false);
        }
        finally
        {
            foreach (string id in new[] { source.Key, recipientId })
                if (paymentBalanceRefreshes.TryGetValue(id, out var refresh)) refresh.Cancel();
            if (priorProvider == null) providers.Remove(network);
            else providers[network] = priorProvider;
            records.Remove(recipientId);
            core.ExecuteForSmokeTest = null;
        }
    }

    private async Task CheckPaymentUsbRetry(Func<string,bool,Task> capture)
    {
        var source=records.First(record=>Network(record.Value)=="solana");
        var file=source.Value.DeepClone().AsObject();
        file["header"]!["version"]=4;
        const string recipient="11111111111111111111111111111111";
        const string request="{\"protocol\":\"WalletVault/USBRequest/1\",\"fixture\":\"retry\"}";
        string hash=Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(request)));
        var encryptedReply=new JsonObject{["protocol"]="WalletVault/USBResponse/1",["request_hash"]=hash,
            ["kem_ciphertext"]="synthetic",["nonce"]="synthetic",["ciphertext"]="synthetic"};
        string root=Path.Combine(fixtureRoot!,"payment-usb-retry");
        string folder=Path.Combine(root,"Download","WalletVault");
        Directory.CreateDirectory(folder);
        var oldTarget=approvalTargetForTest;
        using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(35));
        int preparations=0,signs=0,broadcasts=0;
        const string passwordValue="synthetic-wizard-password";
        approvalTargetForTest=new UsbTarget("Synthetic phone",root,false);
        var provider=new ProviderConnection{ProviderId="custom",Endpoint="http://127.0.0.1:1"};
        core.ExecuteForSmokeTest=async (data,optical,secret,cancel)=>
        {
            switch(data["action"])
            {
                case "prepare_transfer":
                    preparations++;
                    return new(){["plan"]=new JsonObject{["kind"]="solana",["to"]=recipient},
                        ["summary"]=new JsonObject{["recipient"]=recipient,["amount"]="0.001",["symbol"]="SOL",["fee"]="0.000005",["fee_symbol"]="SOL"}};
                case "sign_transfer":
                    signs++;
                    string response=await optical!(new JsonObject{["purpose"]="sign",["frames"]=new JsonArray(),
                        ["response_transport"]="encrypted_usb_file",["request_file"]=request,["request_hash"]=hash,["remaining_ms"]=30000});
                    if(Text(JsonNode.Parse(response)?["response"])!=encryptedReply.ToJsonString())
                        throw new InvalidOperationException("The same encrypted reply did not reach signing.");
                    if(Text(JsonNode.Parse(await secret!(new JsonObject{["field"]="password",["remaining_ms"]=15000}))?["password"])!=passwordValue)
                        throw new InvalidOperationException("The approval retry skipped the PC password.");
                    return new(){["signed"]=new JsonObject{["txid"]="synthetic-retry",["plan"]=((JsonObject)data["plan"]!).DeepClone()}};
                case "broadcast_transfer":broadcasts++;return new();
                default:return new(){["entries"]=new JsonArray()};
            }
        };
        async Task PublishReady(string slot,string state,long tick)
        {
            string path=Path.Combine(folder,"WalletVault.ready");
            string data=JsonSerializer.Serialize(new{protocol="WalletVault/USBReady/1",wait_id=slot,state,tick,request_hash=hash});
            for(int attempt=0;;attempt++)
            {
                try{File.WriteAllText(path+".tmp",data);File.Move(path+".tmp",path,true);return;}
                catch(IOException)when(attempt<8){await Task.Delay(25,stop.Token);}
            }
        }
        async Task<string> ReadRequest(string slot)
        {
            string path=Path.Combine(folder,"WV-"+slot+".wvrequest");
            long tick=0;
            while(!File.Exists(path)){await PublishReady(slot,"waiting",++tick);await Task.Delay(100,stop.Token);}
            return Text(JsonNode.Parse(File.ReadAllText(path))?["request"]);
        }
        try
        {
            Navigate("wallets");selectedId=source.Key;
            var task=CompletePayment(file,source.Key,provider,recipient,"0.001");
            var wizard=(WizardFlowPage)PageHost.Content;
            Descendants(wizard.GetStepContent(0)!).OfType<Button>().Single(button=>AutomationProperties.GetName(button)==Ui.Get("Ui_ServicePages_052"))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            string firstSlot=Guid.NewGuid().ToString();
            if(await ReadRequest(firstSlot)!=request)throw new InvalidOperationException("The original USB request changed.");
            await PublishReady(firstSlot,"interrupted",1);
            Button? Retry()=>wizard.GetStepContent(2) is {} content?Descendants(content).OfType<Button>().SingleOrDefault(b=>AutomationProperties.GetName(b)=="Retry approval"):null;
            await WaitForWizardCondition(()=>Retry()!=null);
            if(signs!=1||broadcasts!=0||!wizard.Back.IsEnabled)throw new InvalidOperationException("Retry revived a completed payment or blocked cancellation.");
            await capture("payment-usb-retry",true);
            Retry()!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            // An Android force-stop can leave the original processing marker
            // intact. Do not treat its frozen tick as a fresh approval session.
            await PublishReady(firstSlot,"processing",1);
            await Task.Delay(2200,stop.Token);
            if (wizard.PhoneState.Text != "Waiting for phone" || Retry() != null
                || !wizard.Back.IsEnabled || signs != 1 || broadcasts != 0)
                throw new InvalidOperationException("Retry must show that it is waiting for a fresh phone heartbeat.");
            await capture("payment-usb-retry-waiting", true);
            string secondSlot=Guid.NewGuid().ToString();
            if(await ReadRequest(secondSlot)!=request)throw new InvalidOperationException("Retry changed the approval request.");
            // A response written in the old transport slot remains bound to
            // this one live request. A new review/signing operation is not run.
            File.WriteAllText(Path.Combine(folder,"WV-"+firstSlot+".wvresponse"),encryptedReply.ToJsonString());
            await WaitForWizardCondition(()=>wizard.ActiveStep==4);
            var (password,confirm)=CheckPcPasswordConfirmation(wizard,passwordValue);
            password.Password=passwordValue;
            confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await task.WaitAsync(TimeSpan.FromSeconds(8));
            if(preparations!=1||signs!=1||broadcasts!=1)throw new InvalidOperationException("USB retry duplicated preparation, signing or broadcast.");
        }
        finally
        {
            stop.Cancel();
            if(busy)CancelOperation();
            approvalTargetForTest=oldTarget;
            core.ExecuteForSmokeTest=null;
        }
    }

    private (PasswordBox Password, Button Confirm) CheckPcPasswordConfirmation(WizardFlowPage wizard, string syntheticPassword)
    {
        UpdateLayout();
        var step = wizard.GetStepContent(wizard.ActiveStep)!;
        var password = Descendants(step).OfType<PasswordBox>().Single();
        var confirm = Descendants(step).OfType<Button>().Single(button => AutomationProperties.GetName(button) == "Confirm");
        if (!wizard.StepCard.IsAncestorOf(step))
            throw new InvalidOperationException("Password confirmation must be inside the active wizard step.");
        CheckInlinePassword(password, confirm);
        if (confirm.IsEnabled || !confirm.IsDefault || AutomationProperties.GetName(password) != WizardFlowPage.PcPasswordLabel)
            throw new InvalidOperationException("An empty PC password could be confirmed or the field label was incorrect.");
        confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (ErrorOverlay.IsVisible || Descendants(wizard).OfType<Grid>()
            .Any(row => AutomationProperties.GetItemStatus(row) == "Failed"))
            throw new InvalidOperationException("An empty PC password set an approval error.");
        password.Password = syntheticPassword;
        if (!confirm.IsEnabled) throw new InvalidOperationException("Entering a PC password did not enable Confirm.");
        password.Clear();
        if (confirm.IsEnabled) throw new InvalidOperationException("Clearing the PC password kept Confirm enabled.");
        return (password, confirm);
    }

    private async Task CheckVerifyRequestProgress(Func<string, bool, Task> capture)
    {
        string folder = Path.Combine(CoreClient.DataRoot, "wizard-usb", "WalletVault");
        Directory.CreateDirectory(folder);
        string ready = Path.Combine(folder, "WalletVault.ready"), waitId = Guid.NewGuid().ToString();
        const string request = "synthetic-verify-request";
        string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(request)));
        void PhoneState(string state, int tick, string? requestHash = null) =>
            File.WriteAllText(ready, JsonSerializer.Serialize(new
            {
                protocol = "WalletVault/USBReady/1", wait_id = waitId, state, tick, request_hash = requestHash
            }));
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        operation = lifetime;
        approvalTargetForTest = new UsbTarget("Synthetic phone", folder, false);
        PhoneState("waiting", 1);
        var verify = ShowQr(new JsonObject { ["purpose"]="verify", ["frames"]=new JsonArray(), ["remaining_ms"]=15000,
            ["response_transport"]="encrypted_usb_file", ["request_file"]=request, ["request_hash"]=hash });
        try
        {
            await capture("verify-unlock", true);
            var wizard = (WizardFlowPage)PageHost.Content;
            PhoneState("waiting", 2);
            await WaitForWizardCondition(() => File.Exists(Path.Combine(folder, "WV-" + waitId + ".wvrequest")));
            PhoneState("processing", 3, new string('0', 64));
            await Task.Delay(1300, lifetime.Token);
            if (wizard.ActiveStep != 0) throw new InvalidOperationException("The Verify request accepted progress for a different request.");
            PhoneState("processing", 4, hash);
            await WaitForWizardCondition(() => wizard.ActiveStep == 1);
            if (verify.IsCompleted || !Descendants(wizard).OfType<Grid>()
                .Any(row => AutomationProperties.GetName(row).StartsWith("Step 1 of ") && AutomationProperties.GetItemStatus(row) == "Done"))
                throw new InvalidOperationException("The Verify request did not advance before the phone returned its reply.");
            await capture("verify-phone-received", true);
            var prompt = PromptWizardPassword(wizard, new JsonObject { ["remaining_ms"]=8000 });
            var (password, confirm) = CheckPcPasswordConfirmation(wizard, "synthetic-verify-password");
            password.Password = "synthetic-verify-password";
            confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (Text(JsonNode.Parse(await prompt)?["password"]) != "synthetic-verify-password")
                throw new InvalidOperationException("Verify unlock did not submit the entered password.");
        }
        finally
        {
            lifetime.Cancel();
            try { await verify; } catch (OperationCanceledException) { }
            operation = null;
            approvalTargetForTest = null;
            Directory.Delete(folder, recursive:true);
        }
    }

    private static async Task WaitForWizardCondition(Func<bool> ready)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!ready())
        {
            if (watch.Elapsed > TimeSpan.FromSeconds(8)) throw new TimeoutException("The expected wizard state was not reached.");
            await Task.Delay(25);
        }
    }

    private async Task CheckRecoveryPhraseRetry(Func<string, bool, Task> capture)
    {
        var saved = records.ToArray();
        records.Clear();
        paired = masterPasswordConfigured = false;
        Navigate("backups");
        string folder = Path.Combine(CoreClient.DataRoot, "wizard-recovery", "WalletVault");
        Directory.CreateDirectory(folder);
        string archive = Path.Combine(folder, "synthetic.wvbackup");
        await File.WriteAllTextAsync(archive, "{}");
        string wait = Guid.NewGuid().ToString();
        const string request = "synthetic-recovery-request";
        string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(request)));
        void WriteState(string state, int tick, string? code = null) =>
            File.WriteAllText(Path.Combine(folder, "WalletVault.ready"), JsonSerializer.Serialize(new
            {
                protocol = "WalletVault/USBReady/1", wait_id = wait, state, tick, request_hash = hash, error_code = code
            }));
        var restoreAttempts = 0;
        core.ExecuteForSmokeTest = async (data, optical, _, _) =>
        {
            if (Equals(data["action"], "check_backup")) return new() { ["usb_restore_required"]=true };
            restoreAttempts++;
            if (!Equals(data["password"], "synthetic-archive-password"))
                throw new CoreOperationException("BACKUP_PASSWORD_NOT_ACCEPTED", "The PC password was not accepted for this backup");
            await optical!(new JsonObject { ["purpose"]="restore_full", ["frames"]=new JsonArray(),
                ["response_transport"]="encrypted_usb_file", ["remaining_ms"]=20000, ["request_file"]=request,
                ["request_hash"]=hash, ["desktop_public"]=new string('0',64) });
            throw new InvalidOperationException("The diagnostic must never become an approval.");
        };
        approvalTargetForTest = new UsbTarget("Synthetic phone", folder, false);
        try
        {
            WriteState("processing", 1, "RECOVERY_PHRASE_INVALID");
            await RestoreBackupFromPath(archive);
            await Dispatcher.InvokeAsync(() => UpdateLayout(), DispatcherPriority.ContextIdle);
            var wizard = (WizardFlowPage)PageHost.Content;
            var password = Descendants(wizard).OfType<PasswordBox>().Single();
            var next = Descendants(wizard).OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Continue to phone recovery");
            bool ShowsRejection() => Descendants(wizard).OfType<TextBlock>().Any(t =>
                t.IsVisible && t.Text.Contains("was not accepted for this backup", StringComparison.Ordinal));
            next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (next.IsEnabled || restoreAttempts != 0 || busy)
                throw new InvalidOperationException("An empty PC password reached the full backup restore.");
            await capture("restore-empty-password", true);
            password.Password = "wrong-synthetic-archive-password";
            if (!next.IsEnabled) throw new InvalidOperationException("Restore did not enable after password entry.");
            next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForWizardCondition(() => !busy && ShowsRejection());
            if (wizard.ActiveStep != 0 || restoreAttempts != 1)
                throw new InvalidOperationException("A rejected PC password advanced to phone recovery.");
            password.Clear();
            if (next.IsEnabled || ShowsRejection())
                throw new InvalidOperationException("Clearing the restore password left an active button or its old error.");
            password.Password = "synthetic-archive-password";
            next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForWizardCondition(() => wizard.ActiveStep == 1 && Descendants(wizard).OfType<Grid>()
                .Any(r => AutomationProperties.GetName(r).Contains("Correct on phone")));
            if (WizardFlowPage.HasPassword(password) || !ReferenceEquals(wizard, PageHost.Content) || !wizard.Back.IsEnabled || !busy ||
                !Descendants(wizard).OfType<Grid>().Any(r => AutomationProperties.GetName(r).StartsWith("Step 1 of ") && AutomationProperties.GetItemStatus(r) == "Done"))
                throw new InvalidOperationException("The recovery warning interrupted the session or marked the backup check as failed.");
            UpdateLayout();
            var phone = (PhoneAuthorization)wizard.GetStepContent(1)!;
            var identity = phone.RequestCard;
            if (password.IsVisible || !identity.IsVisible || phone.ApprovalPanel.IsVisible ||
                identity.Padding != (Thickness)FindResource("StandardCardPadding") ||
                Math.Abs(identity.ActualHeight - identity.Child.DesiredSize.Height - identity.Padding.Top -
                    identity.Padding.Bottom - identity.BorderThickness.Top - identity.BorderThickness.Bottom) > 2 ||
                Math.Abs(identity.TranslatePoint(new Point(), phone).Y) > 1 || phone.Margin.Top != FormActionGap)
                throw new InvalidOperationException("Recovery must show only the naturally sized identity card while waiting.");
            await capture("restore-checksum-retry", true);
            WriteState("processing", 2);
            await WaitForWizardCondition(() => Descendants(wizard).OfType<Grid>()
                .Any(r => AutomationProperties.GetName(r).Contains("Waiting for phone")));
            wizard.Back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForWizardCondition(() => !busy);
            UpdateLayout();
            if (!password.IsVisible || next.IsEnabled)
                throw new InvalidOperationException("Cancelled recovery must restore the empty password form.");
            if (!lastOperationCancelled) throw new InvalidOperationException("Cancelling recovery did not stop the original phone request.");
        }
        finally
        {
            CancelOperation();
            await WaitForWizardCondition(() => !busy);
            core.ExecuteForSmokeTest = null;
            approvalTargetForTest = null;
            paired = masterPasswordConfigured = true;
            foreach (var record in saved) records.Add(record.Key, record.Value);
            Directory.Delete(folder, recursive:true);
        }
    }

    private async Task CheckVerifyBatchConfirm(Func<string, bool, Task> capture)
    {
        Navigate("wallets");
        using var lifetime = new CancellationTokenSource();
        operation = lifetime;
        SetNavigationEnabled(false);
        var view = new VerifyBatchAuthorization(3);
        view.WaitingForDevice("Test phone");
        view.RequestSent();
        view.Validating();
        PageHost.Content = view;
        var confirmation = PromptBatchPassword(view, new JsonObject { ["remaining_ms"]=15000, ["confirmed_count"]=3 });
        try
        {
            if (view.Confirm.IsEnabled || AutomationProperties.GetName(view.Password) != WizardFlowPage.PcPasswordLabel)
                throw new InvalidOperationException("Verify all confirmation enabled an empty password or exposed the wrong label.");
            view.Confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (confirmation.IsCompleted || ErrorOverlay.IsVisible)
                throw new InvalidOperationException("An empty password reached batch verification.");
            await capture("verify-batch-empty-password", true);
            if (view.GetStepContent(view.FinalStep) is not FrameworkElement body ||
                !view.StepCard.IsAncestorOf(body) || !body.IsAncestorOf(view.Password) ||
                !body.IsAncestorOf(view.Confirm))
                throw new InvalidOperationException("Batch confirmation must stay inside the final wizard step.");
            CheckInlinePassword(view.Password, view.Confirm);
            view.Password.Password = "synthetic-batch-password";
            if (!view.Confirm.IsEnabled) throw new InvalidOperationException("The batch password did not enable Confirm.");
            view.Password.Clear();
            if (view.Confirm.IsEnabled) throw new InvalidOperationException("Clearing the batch password left Confirm enabled.");
            view.Password.Password = "synthetic-batch-password";
            view.Confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (Text(JsonNode.Parse(await confirmation.WaitAsync(TimeSpan.FromSeconds(3)))?["password"]) != "synthetic-batch-password")
                throw new InvalidOperationException("The batch password did not reach the core callback.");
        }
        finally { lifetime.Cancel(); operation = null; }
    }
}
