using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
namespace WalletVault;

public partial class MainWindow
{
    private void ShowImport()
    {
        var body = FormBody(Ui.Get("Ui_PaymentPages_001"), Ui.Get("Ui_PaymentPages_002"));
        object? importView = null;
        body.MaxWidth=1000;
        if (!masterPasswordConfigured || (!paired && !standardProtection) || !offlineCreationAvailable)
        {
            ShowKeySetupRequired(body, false);
            return;
        }
        var wallets = records.Values.GroupBy(f => WalletIdOf(f)).Select(g => g.First()).ToArray();
        var wallet = new AccessibleComboBox { ItemsSource = new[] { Ui.Get("Ui_PaymentPages_005") }.Concat(wallets.Select(f => WalletNameOf(f))).ToArray(), SelectedIndex = 0 };
        Field(body, Ui.Get("Ui_PaymentPages_006"), wallet);
        var name = TextField(body, Ui.Get("Ui_Label_011"), Ui.Get("Ui_PaymentPages_007"));
        var label = TextField(body, Ui.Get("Ui_PaymentPages_008"), Ui.Get("Ui_Label_012"));
        var network = NetworkSelector();
        Field(body, Ui.Get("Ui_Label_006"), network);
        var assetChoice=new AccessibleComboBox();Field(body,"Asset",assetChoice);
        var symbol = TextField(body, Ui.Get("Ui_Label_005"), "ETH");
        var contract = TextField(body, Ui.Get("Ui_PaymentPages_009"));
        var decimals = TextField(body, Ui.Get("Ui_PaymentPages_010"), "18");
        var origin = new AccessibleComboBox();
        Field(body, Ui.Get("Ui_PaymentPages_011"), origin);
        var key = SecretField(body, Ui.Get("Ui_PaymentPages_012"));
        var passphrase = SecretField(body, Ui.Get("Ui_PaymentPages_013"));
        var height = TextField(body, Ui.Get("Ui_PaymentPages_014"), "0");
        var password = SecretField(body, WizardFlowPage.PcPasswordLabel);
        PasswordBox? repeat = null;
        var nameLabel=body.Children[body.Children.IndexOf(name)-1];
        wallet.SelectionChanged += (_,_) => { name.IsEnabled=wallet.SelectedIndex==0; name.Visibility=nameLabel.Visibility=wallet.SelectedIndex==0?Visibility.Visible:Visibility.Collapsed; if(wallet.SelectedIndex>0)name.Text=WalletNameOf(wallets[wallet.SelectedIndex-1]); };
        void Source()
        {
            key.IsEnabled = origin.SelectedIndex != 0;
            passphrase.IsEnabled = origin.SelectedIndex == 2 && (string)network.SelectedValue != "monero";
            FieldVisible(body,key,key.IsEnabled);FieldVisible(body,passphrase,passphrase.IsEnabled);
            if(!key.IsEnabled)key.Clear();if(!passphrase.IsEnabled)passphrase.Clear();
            height.Text = "0";
        }
        void AssetChanged(){
            if(assetChoice.SelectedItem is not TokenAsset selected)return;
            symbol.Text=selected.Symbol;contract.Text=selected.Contract??"";decimals.Text=selected.Decimals.ToString();
            bool custom=selected.Symbol=="Custom token";
            FieldVisible(body,symbol,custom);FieldVisible(body,contract,custom);FieldVisible(body,decimals,custom);
        }
        assetChoice.SelectionChanged+=(_,_)=>AssetChanged();
        void NetworkChanged()
        {
            string n = (string)network.SelectedValue;
            var choices=TokenAssets.ForNetwork(n).AsEnumerable();
            if(n is not ("bitcoin" or "monero"))choices=choices.Append(new TokenAsset(n,"Custom token","",6));
            assetChoice.ItemsSource=choices.ToArray();assetChoice.SelectedIndex=0;AssetChanged();
            origin.ItemsSource = new[] { Ui.Get("Ui_PaymentPages_021"), n == "monero" ? Ui.Get("Ui_PaymentPages_022") : Ui.Get("Ui_PaymentPages_023"), n == "monero" ? Ui.Get("Ui_PaymentPages_024") : Ui.Get("Ui_PaymentPages_025") };
            origin.SelectedIndex = 1;
            key.Clear();
            passphrase.Clear();
            height.IsEnabled = n == "monero";FieldVisible(body,height,height.IsEnabled);
            Source();
        }
        network.SelectionChanged += (_, _) => NetworkChanged();
        origin.SelectionChanged += (_, _) => Source();
        NetworkChanged();
        var form=new Grid{Margin=new Thickness(0,4,0,0)};form.ColumnDefinitions.Add(new());form.ColumnDefinitions.Add(new(){Width=new GridLength(12)});form.ColumnDefinitions.Add(new());
        var details=new StackPanel();var secrets=new StackPanel();
        foreach(var input in new FrameworkElement[]{wallet,name,label,network,assetChoice,symbol,contract,decimals,origin,key,passphrase,height,password}){
            int index=body.Children.IndexOf(input);var caption=body.Children[index-1];body.Children.Remove(caption);body.Children.Remove(input);var panel=input==origin||input==key||input==passphrase||input==height||input==password?secrets:details;panel.Children.Add(caption);panel.Children.Add(input);input.MinWidth=0;
        }
        var detailsCard=Card(details);var secretCard=Card(secrets);Grid.SetColumn(secretCard,2);form.Children.Add(detailsCard);form.Children.Add(secretCard);body.Children.Insert(0,form);
        var add = Compact(AsyncButton(standardProtection ? "Encrypt and authorize" : Ui.Get("Ui_PaymentPages_026"), async () =>
        {
            string? invalid = null;
            Control? invalidField = null;
            if (name.Text.Trim().Length==0 || System.Text.Encoding.UTF8.GetByteCount(name.Text.Trim())>128)
                (invalid,invalidField)=("Enter a wallet name of up to 128 UTF-8 bytes.",name);
            else if (label.Text.Trim().Length==0 || System.Text.Encoding.UTF8.GetByteCount(label.Text.Trim())>128)
                (invalid,invalidField)=("Enter a record label of up to 128 UTF-8 bytes.",label);
            else if (origin.SelectedIndex!=0 && key.Password.Trim().Length==0)
                (invalid,invalidField)=("Enter the private key or recovery words for the selected key source.",key);
            else if (password.Password.Length==0)
                (invalid,invalidField)=("Enter your existing PC password.",password);
            else if (assetChoice.SelectedItem is TokenAsset { Symbol: "Custom token" } &&
                     (symbol.Text.Trim().Length is <1 or >20 || symbol.Text.Trim().Any(c=>!char.IsAsciiLetterOrDigit(c) && c!='-')))
                (invalid,invalidField)=("Enter an asset symbol with 1 to 20 letters, digits or hyphens.",symbol);
            if (!int.TryParse(decimals.Text,out var precision) || precision is <0 or >30)
            {
                if (invalid==null) (invalid,invalidField)=("Token decimals must be a whole number from 0 to 30.",decimals);
            }
            if (!ulong.TryParse(height.Text,out var restoreHeight))
            {
                if (invalid==null) (invalid,invalidField)=("Monero restore height must be a non-negative whole block number.",height);
            }
            if (invalid!=null)
            {
                await ShowErrorPrompt("Check "+System.Windows.Automation.AutomationProperties.GetName(invalidField!),invalid,invalidField);
                return;
            }
            string n = (string)network.SelectedValue;
            string raw = n == "monero" && origin.SelectedIndex == 0 ? JsonSerializer.Serialize(new
            {
                kind = "monero_generate",
                restore_height = restoreHeight
            }) : origin.SelectedIndex switch
            {
                0 => "",
                2 when n == "monero" => JsonSerializer.Serialize(new { kind = "monero25", words = key.Password.Trim(), restore_height = restoreHeight }),
                2 => JsonSerializer.Serialize(new { kind = "bip39", words = key.Password.Trim(), passphrase = passphrase.Password }),
                _ => key.Password.Trim()
            };
            var request = new Dictionary<string, object?> { ["action"] = "create", ["wallet_id"] = wallet.SelectedIndex == 0 ? null : WalletIdOf(wallets[wallet.SelectedIndex - 1]), ["name"] = name.Text.Trim(), ["label"] = label.Text.Trim(), ["asset"] = new JsonObject { ["network"] = n, ["symbol"] = symbol.Text.Trim(), ["contract"] = string.IsNullOrWhiteSpace(contract.Text) ? null : contract.Text.Trim(), ["decimals"] = precision }, ["recovery_policy"] = "strict_pin", ["private_key"] = raw, ["password"] = password.Password };
            // Keep the existing masked controls for an in-place retry. Never snapshot keys to disk.
            PasswordBox[] retryInputs = repeat == null ? [key, passphrase, password] : [key, passphrase, password, repeat];
            raw = "";
            var result = await Run(request, retryInputs, notifyFailure: false);
            if (result == null)
            {
                if (!ReferenceEquals(ContentHost.Content, importView))
                {
                    ContentHost.Content = importView;
                    Header(Ui.Get("Ui_PaymentPages_001"), Ui.Get("Ui_PaymentPages_002"));
                    BackButton.Visibility = Visibility.Visible;
                    returnPage = "wallets";
                }
                if (lastOperationCancelled) return;
                string failure = lastOperationFailure ?? "Import did not complete.";
                var invalidInput = lastOperationCode switch
                {
                    "IMPORT_PRIVATE_KEY_INVALID" => ("Check the private key", (Control)key),
                    "IMPORT_RECOVERY_WORDS_INVALID" => ("Check the recovery words", (Control)key),
                    "IMPORT_ASSET_INVALID" => ("Check the asset fields", (Control)(contract.IsVisible ? contract : assetChoice)),
                    _ => ("Could not add key", (Control)password)
                };
                await ShowErrorPrompt(invalidInput.Item1, failure, invalidInput.Item2);
                return;
            }
            await RefreshRecords();
            ShowWallets();
            _ = EnsureNetworkProvider(n);
            await ShowErrorPrompt("Key added successfully","The encrypted key has been added to your wallet.",success:true);
        }, true));
        WizardFlowPage.BindPcPasswordConfirmation(password,add);
        SpaceFormAction(add);
        secrets.Children.Add(add);
        importView = FrameForm(body, () => { if (!busy) Navigate("wallets"); else CancelOperation(); },
            new("Choose chain and key", "Enter the key and its wallet label using the existing import form."),
            standardProtection ? new("Confirm second factor", "Use your authenticator app or security key.") : new("Approve on your phone", "Verify the request on the paired phone."),
            new("Save the encrypted key", "Review the wallet entry after both layers are verified."));
    }
    private async Task RefreshBalance()
    {
        if (Selected is not { } file)
            return;
        string id = selectedId!, n = Network(file);
        if (!providers.TryGetValue(n, out var provider) || provider.ProviderId == "disabled")
        {
            Notice(Ui.Get("Ui_PaymentPages_031"));
            return;
        }
        if(n=="monero"){
            // Refresh every key on this network; StartBalance joins active scans.
            var refresh=Task.WhenAll(records.Where(k=>Network(k.Value)==n&&k.Key!=id).Select(k=>RefreshKey(k.Key)));
            await ShowMoneroScan(file,id,provider);await refresh;return;
        }
        await RefreshNetworkBalances(n);
    }
    private Task SendCrypto() => OpenSendCrypto();
    private string? paymentApprovalSummary;
    private WizardFlowPage? paymentWizard;
    private async Task CompletePayment(JsonObject file, string id, ProviderConnection provider, string recipient, string paymentAmount,bool signOffline=false,CancellationToken preparationCancellation=default,bool savedRecipient=false,string? nonceAccount=null)
    {
        string n = Network(file);
            var preparationHost=ContentHost.Content as UIElement;JsonObject? prepared;
            var prepareRequest=new Dictionary<string,object?>
            {
                ["action"] = signOffline&&n=="solana"?"prepare_offline_transfer":"prepare_transfer",
                ["vault_id"] = id,
                ["endpoint"] = provider.ResolveEndpoint(),
                ["tron_api_key"] = provider.TronHeader ? provider.ApiKey : null,
                ["recipient"] = recipient,
                ["amount"] = paymentAmount
            };
            if(signOffline&&n=="solana")prepareRequest["nonce_account"]=nonceAccount;
            Guid? buildActivity=activityHub?.Start(signOffline?"prepare_offline_transfer":"prepare_transfer");if(buildActivity is {} build)SetActivityWallet(build,id);
            try{if(preparationHost!=null)preparationHost.IsEnabled=false;prepared=await ReadCore(prepareRequest,preparationCancellation);if(buildActivity is {} built)activityHub?.Finish(built,ActivityOutcome.Completed);}
            catch(OperationCanceledException){if(buildActivity is {} cancelled)activityHub?.Finish(cancelled,ActivityOutcome.Cancelled,ActivityError.FromCode("USER_CANCELLED"));return;}
            catch(Exception error){if(buildActivity is {} failed)activityHub?.Finish(failed,ActivityOutcome.Failed,SafeActivityFailure("prepare_transfer",error));if(ReferenceEquals(ContentHost.Content,preparationHost))await ShowErrorPrompt("Payment preparation failed",UserFacingFailure(error.Message));return;}
            finally{if(preparationHost!=null)preparationHost.IsEnabled=true;}
            if(!ReferenceEquals(ContentHost.Content,preparationHost))return;
            if (prepared == null)
                return;
            if (signOffline && standardProtection)
            {
                await ShowErrorPrompt("Online review required","Standard payment safeguards apply when WalletVault prepares and reviews an online payment.",kind:PromptKind.Information);
                return;
            }
            if(signOffline){await CompleteOfflinePayment(file,id,provider,prepared,savedRecipient);return;}
            bool approveAndSend = n == "solana" && Header(file)["version"]?.GetValue<int>() == 4;
            var s = prepared["summary"]!;
            string message = Ui.F("Ui_PaymentPages_041", (NetworkLabel(n)), (Text(s["recipient"])), (Text(s["amount"])), (Text(s["symbol"])), (Text(s["fee"])), (Text(s["fee_symbol"])));
            if (approveAndSend)
                message += "\n\nAfter phone approval, only the recent network blockhash may be refreshed immediately before signing. Recipient, amount, instructions and approved fee remain unchanged.";
            if (n == "tron")
                message += Ui.F("Ui_Tron_FeeDetails", s["energy_limit"], s["bandwidth_estimate"], s["activation_estimate"]);
            if (n == "base")
                message += Ui.Get("Ui_PaymentPages_043");
            if (n == "arbitrum")
                message += Ui.Get("Ui_Arbitrum_FeeDetails");
            if (!await Ask(approveAndSend ? "Approve and send this payment?" : Ui.Get("Ui_PaymentPages_044"), message + (standardProtection ? "\n\nCheck the full recipient address, amount and network fee before approving." : approveAndSend ? "\n\nAfter phone and PC authorization, WalletVault will sign and broadcast immediately. This avoids an extra wait while the recent blockhash expires." : Ui.Get("Ui_PaymentPages_045")),payment:true,keepPaymentWizard:true))
            {
                paymentWizard = null;
                GuideComplete(16,"A prepared payment draft was cancelled before phone authorization or signing.");
                if(ReferenceEquals(ContentHost.Content,preparationHost)){await RestoreSendDraft();Status.Text="";}else pendingSendDraft=null;
                return;
            }
            var wizard = paymentWizard!;
            long signedEpoch = storageEpoch;
            paymentApprovalSummary = "Network: " + NetworkLabel(n) + "\nAmount: " + Text(s["amount"]) + " " + Text(s["symbol"]) + "\nSender: " + Text(Record(file)["address"]) + "\nRecipient: " + Text(s["recipient"]) + "\nFee: " + Text(s["fee"]) + " " + Text(s["fee_symbol"]);
            JsonObject? signed;
            try { signed = await Run(new()
            {
                ["action"] = "sign_transfer",
                ["vault_id"] = id,
                ["endpoint"] = provider.ResolveEndpoint(),
                ["tron_api_key"] = provider.TronHeader ? provider.ApiKey : null,
                ["plan"] = prepared["plan"]!.DeepClone()
            }); } finally { paymentApprovalSummary = null; paymentWizard = null; wizard.CancelOverride = null; }
            if (signed == null)
            {
                if(!sftpLocked && (ReferenceEquals(ContentHost.Content,preparationHost) || ReferenceEquals(ContentHost.Content,wizard)))
                {
                    string messageText=lastOperationCancelled ? "Approval was cancelled. No payment was submitted." :
                        lastOperationFailure ?? "No payment was submitted.";
                    await RestoreSendDraft();
                    await ShowErrorPrompt(lastOperationCancelled ? "Payment cancelled" : "Payment was not approved",
                        messageText, kind:lastOperationCancelled?PromptKind.Warning:PromptKind.Error);
                }
                return;
            }
            if (sftpLocked || storageEpoch != signedEpoch) return;
            if (signed["pending"]?.GetValue<bool>() == true)
            {
                string available = FormatProtectionTime(signed["ready_at"]?.GetValue<long>() ?? 0);
                await RestoreSendDraft();
                string reason=PaymentDelayReason(signed["reasons"]);
                string heading=signed["created"]?.GetValue<bool>()==false ? "Payment already delayed" : "Payment delayed";
                await ShowErrorPrompt(heading, $"{reason} You can review and approve this payment again after {available}. Manage it in Security → Payment safeguards.".TrimStart(),kind:PromptKind.Information);
                return;
            }
            string txid = Text(signed["signed"]!["txid"]);
            wizard.SetTransport(null, false, false);
            wizard.ContainsApproval = false;
            PageHost.Content = wizard;
            if (!approveAndSend && !await ConfirmPaymentBroadcast(wizard, message, txid))
            {
                if (!sftpLocked && storageEpoch == signedEpoch && ReferenceEquals(PageHost.Content, wizard))
                {
                    var restored = RestoreSendDraft();
                    if (!sftpLocked && sendView is {} draft && ReferenceEquals(ContentHost.Content, draft))
                        await ShowErrorPrompt("Payment cancelled", "Nothing was sent.", kind: PromptKind.Information);
                    await restored;
                }
                return;
            }
            wizard.MoveTo(wizard.FinalStep, "Broadcasting…", true);
            var fiatSnapshot = await CaptureSubmissionFiat(AssetOf(file), Text(s["amount"]));
            if (sftpLocked || storageEpoch != signedEpoch || !ReferenceEquals(PageHost.Content, wizard)) return;
            var sent = await Run(new()
            {
                ["action"] = "broadcast_transfer",
                ["fiat"] = fiatSnapshot,
                ["vault_id"] = id,
                ["endpoint"] = provider.ResolveEndpoint(),
                ["tron_api_key"] = provider.TronHeader ? provider.ApiKey : null,
                ["signed"] = signed["signed"]!.DeepClone()
            });
            if(sent!=null&&savedRecipient)GuideFact("recipient-payment:"+RecipientPaymentProof(n,id,txid));
            pendingSendDraft=null;
            if(sent!=null && !sftpLocked) ShowSubmittedPayment(n,txid,wizard);
            else if (!sftpLocked) { ShowWallets(); await ShowErrorPrompt("Submission not confirmed", "Open Transactions to check the payment status before trying again."); }
    }

    private async Task<bool> ConfirmPaymentBroadcast(WizardFlowPage wizard, string review, string txid)
    {
        var choice = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Action cancel = () => choice.TrySetResult(false);
        wizard.CancelOverride = cancel;
        cancelInteraction = cancel;
        var body = new StackPanel { Tag = "form_body" };
        body.Children.Add(T(review));
        Field(body, "Transaction ID", new TextBox { Text = txid, IsReadOnly = true, TextWrapping = TextWrapping.Wrap });
        body.Children.Add(T("The signing process has exited. Broadcast sends the signed transaction to the network.", "Caption"));
        FinalActionRow(body, ActionButton("Broadcast payment", () => choice.TrySetResult(true), true));
        wizard.SetStepContent(wizard.FinalStep, body);
        wizard.MoveTo(wizard.FinalStep, "Ready to broadcast");
        wizard.RevealFinalStep();
        try { return await choice.Task; }
        finally
        {
            if (ReferenceEquals(wizard.CancelOverride, cancel)) wizard.CancelOverride = null;
            if (ReferenceEquals(cancelInteraction, cancel)) cancelInteraction = null;
            wizard.SetStepContent(wizard.FinalStep, null);
        }
    }

    private void ShowSubmittedPayment(string network, string txid, WizardFlowPage? existing = null)
    {
        Header("Payment sent", "The network accepted the payment. Follow its confirmation in Transactions.");
        var result = existing ?? OpenFlow("Payment sent", "The network accepted the payment.", () => Navigate("wallets"), PaymentSteps());
        result.Title.Text = "Payment sent";
        result.Subtitle.Text = "The network accepted the payment.";
        result.CancelOverride = () => Navigate("wallets");
        var detail = new StackPanel { Tag = "form_body" };
        Field(detail, "Transaction ID", new TextBox { Text = txid, IsReadOnly = true, TextWrapping = TextWrapping.Wrap });
        string? explorer = network switch
        {
            "bitcoin" => "https://mempool.space/tx/",
            "ethereum" => "https://etherscan.io/tx/",
            "base" => "https://basescan.org/tx/",
            "arbitrum" => "https://arbiscan.io/tx/",
            "solana" => "https://explorer.solana.com/tx/",
            "tron" => "https://tronscan.org/#/transaction/",
            "monero" => "https://xmrchain.net/tx/",
            _ => null
        };
        var history = ActionButton("Open Transactions", () => Navigate("history"), true);
        if (explorer != null && txid.Length > 0)
            FinalActionRow(detail, history, ActionButton("Open block explorer", () => System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo(explorer + Uri.EscapeDataString(txid)) { UseShellExecute = true })));
        else FinalActionRow(detail, history);
        result.SetStepContent(result.FinalStep, detail);
        result.MoveTo(result.FinalStep + 1, "Done");
        result.NavigationUnlocked = true;
        PageHeading.Visibility = Visibility.Collapsed;
        PageHost.Content = result;
        HoldWizardNavigation(result);
        result.RevealFinalStep();
    }

}
