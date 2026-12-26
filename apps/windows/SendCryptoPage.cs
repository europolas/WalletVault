using System.Numerics;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
namespace WalletVault;
public partial class MainWindow
{
    private SavedRecipient? initialRecipient;
    private bool sendFromAddressBook;
    private SendCryptoView? sendView;
    private sealed record SendDraft(string Id,long Epoch,string Recipient,string Amount,string Unit,bool Offline,SavedRecipient? Saved,bool FromBook,string NonceAccount,RegisteredMove? Move=null,bool FreshChange=false,MoveOffer? VaultOffer=null);
    private SendDraft? pendingSendDraft;
    private SendDraft? sendProviderDraft;
    private Task RestoreSendDraft(){Navigate("send");return navigationTask;}

    private Task OpenSendCrypto(SavedRecipient? recipient = null)
    {
        initialRecipient = recipient; sendFromAddressBook = recipient != null;
        Navigate("send"); return navigationTask;
    }
    internal static BigInteger? ExactUnits(string text, int decimals)
    {
        if (text.Length > 80 || text.Length == 0 || text.Any(c => c != '.' && c is not (>= '0' and <= '9'))) return null;
        var parts = text.Split('.');
        if (parts.Length > 2 || parts[0].Length == 0 || parts.Length == 2 && (parts[1].Length == 0 || parts[1].Length > decimals)) return null;
        return BigInteger.TryParse(parts[0] + (parts.Length == 2 ? parts[1].PadRight(decimals, '0') : new string('0', decimals)), out var value) ? value : null;
    }
    private static string UnitAmount(BigInteger value, int decimals)
    {
        var digits = value.ToString().PadLeft(decimals + 1, '0');
        return decimals == 0 ? digits : (digits[..^decimals] + "." + digits[^decimals..]).TrimEnd('0').TrimEnd('.');
    }
    private Task sendFeeTask = Task.CompletedTask,sendMaxTask=Task.CompletedTask,sendRecipientTask=Task.CompletedTask;
    private async Task ShowSendCrypto()
    {
        Header("Send Crypto", "Choose a recipient, enter the amount, and review the transaction."); BackButton.Visibility = Visibility.Visible;
        returnPage = sendFromAddressBook ? "address_book" : "wallets";
        if (Selected is not { } selected) { ContentHost.Content = Card(T("Choose a wallet first.")); return; }
        var file = (JsonObject)selected.DeepClone(); var id = selectedId!; var asset = AssetOf(file); var n = asset.Network;
        var restored=pendingSendDraft;pendingSendDraft=null;if(restored?.Id!=id||restored.Epoch!=storageEpoch)restored=null;
        var provider = providers.TryGetValue(n, out var configured) && configured.ProviderId != "disabled" ? configured.Copy() : null;
        var view = new SendCryptoView(); sendView = view; ContentHost.Content = view;guideDraftViewed=true;
        view.SourceIcon.Source = AssetIcons.Image(asset.Symbol, 20).Source;
        view.SourceNetwork.Text = NetworkLabel(n) + " (" + NativeAsset(n).Symbol + ")";
        var role=PaymentRole(id,file);
        view.SourceWallet.Text = WalletNameOf(file) + " / " + RecordNameOf(file) + (role==""?"":" · "+role);
        view.SourceAddress.Address = Text(Record(file)["address"]);
        view.SourceBalance.Text = "—";
        string fiat=FluentTheme.FiatCurrency;
        string cryptoUnit=asset.Symbol==fiat?asset.Symbol+" (crypto)":asset.Symbol;
        view.AmountUnit.ItemsSource = new[] { cryptoUnit, fiat };
        view.RefreshQuote.ToolTip="Refresh "+fiat+" quote";System.Windows.Automation.AutomationProperties.SetName(view.RefreshQuote,"Refresh "+fiat+" quote"); view.AmountUnit.SelectedIndex = 0;
        view.OfflineSigning.Content="Sign offline / export payment file";view.OfflineSigning.Visibility=!standardProtection&&SupportsOfflineSigning(n)?Visibility.Visible:Visibility.Collapsed;view.OfflineSigning.IsEnabled=SupportsOfflineFiles(n)||!core.RemoteRequired&&core.Remote==null;if(core.RemoteRequired||core.Remote!=null)view.OfflineSigning.Content="Export payment for an offline Local PC";view.OfflineSigning.ToolTip="Local profile required. Prepare online, disconnect this PC, authorize and sign, then reconnect to broadcast. SOL requires a durable nonce account; TRON expires after 10 minutes. Monero signs offline only on this PC; no Monero file export/import.";
        view.CompatibleHint.Text = NetworkLabel(n) + " · " + asset.Symbol;
        view.RecipientHint.Text = "Enter " + (n == "ethereum" ? "an " : "a ") + NetworkLabel(n) + " address…";
        ProtectRecipientPaste(view.RecipientAddress);
        view.CopySource.IsEnabled=!IsReserveEntry(file);
        view.CopySource.Click += (_, _) => { CopyPublicAddress(view.SourceAddress.Address,"Sender address copied."); };
        view.NetworkIcon!.Source=AssetIcons.Image(n=="base"?"BASE":n=="arbitrum"?"ARBITRUM":NativeAsset(n).Symbol,16).Source;
        AddSendNetworkBadge(n);
        var copyMenu=new ContextMenu();var copy=new MenuItem{Header="Copy full sender address",IsEnabled=view.CopySource.IsEnabled};copy.Click+=(_,_)=>CopyPublicAddress(view.SourceAddress.Address,"Sender address copied.");copyMenu.Items.Add(copy);view.SourceAddress.ContextMenu=copyMenu;
        SavedRecipient? picked = restored?.Saved??initialRecipient; initialRecipient = null;
        if (picked != null && asset.Matches(picked.Asset)) { view.RecipientAddress.Text = picked.Address; view.SelectedName.Text = picked.Name; view.SelectedName.Visibility = Visibility.Visible; }
        else picked = null;
        BigInteger? available=null,units=BigInteger.Zero,estimatedFee=null;
        string feeSymbol=NativeAsset(n).Symbol;bool networkVerified=false,recipientValid=false;long recipientRevision=0;
        PriceQuote? nativeQuote=prices.Cached(NativeAsset(n))??prices.LastKnown(NativeAsset(n));
        PriceQuote? quote = prices.Cached(asset)??prices.LastKnown(asset);
        string unit = restored?.Unit is {} savedUnit&&new[]{cryptoUnit,fiat}.Contains(savedUnit)?savedUnit:cryptoUnit;
        if(restored!=null){view.AmountUnit.SelectedItem=unit;view.RecipientAddress.Text=restored.Recipient;view.Amount.Text=restored.Amount;view.OfflineSigning.IsChecked=restored.Offline;view.NonceAccount.Text=restored.NonceAccount;}
        var move=restored?.Move;
        var vaultOffer=restored?.VaultOffer;
        var proposal=move?.Offer??vaultOffer;
        bool amountEdited=false;
        if(vaultOffer!=null)
        {
            view.RecipientAddress.IsReadOnly=true;
            view.OpenBook.IsEnabled=false;
            view.OfflineSigning.Visibility=Visibility.Collapsed;
            view.SelectedName.Text="Verified Vault · separate approval";
            view.SelectedName.Visibility=Visibility.Visible;
        }
        if(n=="bitcoin" && move==null && vaultOffer==null && Monitoring && !IsReserveEntry(file))
        {
            view.ChangeOptions.Visibility=Visibility.Visible;
            view.FreshChange.IsChecked=restored?.FreshChange==true;
            void SyncOptions()
            {
                view.FreshChange.IsEnabled=view.OfflineSigning.IsChecked!=true;
                view.OfflineSigning.IsEnabled=view.FreshChange.IsChecked!=true && SupportsOfflineFiles(n);
            }
            view.FreshChange.Checked+=(_,_)=>SyncOptions();
            view.FreshChange.Unchecked+=(_,_)=>SyncOptions();
            view.OfflineSigning.Checked+=(_,_)=>SyncOptions();
            view.OfflineSigning.Unchecked+=(_,_)=>SyncOptions();
            SyncOptions();
        }
        if(move!=null)
        {
            view.RecipientAddress.IsReadOnly=true;
            view.OpenBook.IsEnabled=false;
            view.OfflineSigning.Visibility=Visibility.Collapsed;
            view.SelectedName.Text="Verified Transfer reserve · "+move.Progress;
            if(move.Step=="Activate")
            {
                view.Amount.IsReadOnly=true;
                view.AmountUnit.IsEnabled=false;
            }
            view.SelectedName.Visibility=Visibility.Visible;
        }
        bool FreshFiat()=>quote is {Fresh:true} q && q.Price(fiat)>0;
        bool formatting=false,feeReady=false,currentBalance=false,checkingFee=false,checkingBalance=false;
        long revision = 0;
        CancellationTokenSource? feeCancel = null;
        // The async initialization returns while this live view remains active.
        var active = new CancellationTokenSource();
        view.Unloaded += (_, _) => Dispatcher.BeginInvoke(new Action(()=>{if(!ReferenceEquals(ContentHost.Content,view)){active.Cancel();feeCancel?.Cancel();}}));
        bool Current() => ReferenceEquals(ContentHost.Content, view) && !active.IsCancellationRequested;
        Dictionary<string, object?> Request(string action, string? recipient = null, BigInteger? amount = null)
        {
            var request = new Dictionary<string, object?> { ["action"] = action, ["vault_id"] = id, ["endpoint"] = provider!.ResolveEndpoint(), ["tron_api_key"] = provider.TronHeader ? provider.ApiKey : null };
            if(action=="prepare_transfer" && (move!=null || vaultOffer!=null))request["protected_move"]=true;
            if (action == "prepare_transfer") { request["recipient"] = recipient; request["amount"] = UnitAmount(amount!.Value, asset.Decimals); }
            if(action=="prepare_transfer"&&n=="solana"&&view.OfflineSigning.IsChecked==true){request["action"]="prepare_offline_transfer";request["nonce_account"]=view.NonceAccount.Text.Trim();}
            return request;
        }
        void Problem(string? message) {
            view.Problem.Text=message??"";view.Problem.Visibility=message==null?Visibility.Collapsed:Visibility.Visible;
            view.Continue.ToolTip=message??(view.ProviderProblem.Text.Length>0?view.ProviderProblem.Text:"Review the exact payment before phone approval");
        }
        void SetProviderIssue(string? message)
        {
            view.ProviderProblem.Text=message??"";
            view.ProviderIssue.Visibility=message==null?Visibility.Collapsed:Visibility.Visible;
            view.RetryProviderRead.Visibility=provider==null?Visibility.Collapsed:Visibility.Visible;
        }
        BigInteger? MaximumWithFee(BigInteger fee) => available is {} balance
            ? asset.Contract == null ? balance - fee : balance
            : null;
        void UpdateMax()
        {
            string? reason = provider == null ? "Choose a network provider before sending."
                : checkingBalance ? "Checking wallet balance…"
                : view.ProviderProblem.Text.Length>0 ? view.ProviderProblem.Text
                : !currentBalance ? "Max needs a current balance."
                : available <= 0 ? "There is no available balance to send."
                : !recipientValid ? "Enter a valid recipient to estimate the fee."
                : unit != cryptoUnit && !FreshFiat() ? "Max needs a current conversion rate."
                : checkingFee ? "Checking the network fee…"
                : feeReady && estimatedFee is {} cost && MaximumWithFee(cost) <= 0 ? "The balance does not cover the network fee." : null;
            string help = reason ?? "Check the network fee and fill the maximum amount";
            view.Max.IsEnabled = reason == null && move?.Step!="Activate";
            view.Max.ToolTip = help;
            System.Windows.Automation.AutomationProperties.SetHelpText(view.Max, help);
        }
        string FiatText(BigInteger? value,RecipientAsset currency,PriceQuote? price)=>value is not {} amount?"—":amount==0?PriceQuotes.Money(BigInteger.Zero,fiat):price is {} rate&&rate.Price(fiat)>0?"≈ "+PriceQuotes.Money(PriceQuotes.ToCents(amount,currency.Decimals,rate.Price(fiat)),fiat):"—";
        void Overview()
        {
            var native=NativeAsset(n);string crypto=units is {} amount?UnitAmount(amount,asset.Decimals)+" "+asset.Symbol:"—";
            view.SetOverview("network",NetworkLabel(n)+" ("+native.Symbol+")");view.SetOverview("asset",asset.Symbol);view.SetOverview("from",WalletNameOf(file)+" / "+RecordNameOf(file),tooltip:view.SourceAddress.Address);
            view.SetOverview("balance",available is {} balance?UnitAmount(balance,asset.Decimals)+" "+asset.Symbol:"—",FiatText(available,asset,quote));
            view.SetOverview("to",recipientValid?view.RecipientAddress.Text.Trim():"—");view.SetOverview("amount",crypto,FiatText(units,asset,quote));
            view.SetOverview("fee",estimatedFee is {} cost?UnitAmount(cost,native.Decimals)+" "+feeSymbol:"—",FiatText(estimatedFee,native,nativeQuote));
            view.SetOverview("received",crypto,FiatText(units,asset,quote));
            view.SetSignal("network",networkVerified);view.SetSignal("recipient",recipientValid);view.SetSignal("amount",currentBalance&&recipientValid&&feeReady&&units is {} requested&&available is {} funds&&requested>0&&requested<=funds&&(asset.Contract!=null||estimatedFee is {} budget&&requested+budget<=funds));
            UpdateMax();
            view.ArrangeForViewport();
        }
        void Equivalents()
        {
            view.CryptoEquivalent.Text = units is { } u ? UnitAmount(u, asset.Decimals) + " " + asset.Symbol : unit!=cryptoUnit && !FreshFiat() ? "Waiting for conversion rate…" : "Enter a valid amount";
            if (quote is {} q && q.Price(fiat)>0 && units is { } value)
            {
                view.FiatEquivalent.Text = "≈ " + PriceQuotes.Money(PriceQuotes.ToCents(value, asset.Decimals, q.Price(fiat)), fiat);
                view.FiatEquivalent.ToolTip = "Indicative "+q.Source+" quote · " + FluentTheme.FormatDateTime(q.UpdatedAt) + ". Network fee is additional.";
            }
            else { view.FiatEquivalent.Text = "—"; view.FiatEquivalent.ToolTip = "Crypto entry remains available. Fiat entry requires a fresh quote."; }
            Overview();
        }
        void FormatUnits()
        {
            formatting = true;
            view.Amount.Text = units is not { } value ? "" : unit == cryptoUnit ? UnitAmount(value, asset.Decimals) : quote is { Fresh: true } q && q.Price(fiat)>0 ? UnitAmount(PriceQuotes.ToCents(value, asset.Decimals, q.Price(unit)), 2) : "";
            formatting = false; Equivalents();
        }
        BigInteger ReadFee(JsonObject result)
        {
            var summary = result["summary"];
            if (Text(summary?["fee_symbol"]) != feeSymbol || ExactUnits(Text(summary?["fee"]), NativeAsset(n).Decimals) is not {} fee)
                throw new InvalidOperationException("The provider did not return a usable network fee.");
            if(move!=null || vaultOffer!=null)
            {
                if(ExactUnits(Text(result["supplement"]?["extra_fee"]),NativeAsset(n).Decimals) is not {} extra)
                    throw new InvalidOperationException("The fee breakdown is incomplete.");
                fee+=extra;
            }
            return fee;
        }
        bool CheckProposal(JsonObject result)
        {
            if(proposal?.Pair.AfterPayment!="Prepare")return true;
            if(CurrentOffer(proposal) && WithinOfferLimits(proposal,move?.Step=="Activate",asset,result))return true;
            feeReady=false;estimatedFee=null;view.Continue.IsEnabled=false;
            Problem("Transfer on hold. Refresh USD prices and check your minimum transfer value and fee limits in Vault and spending.");
            Overview();
            return false;
        }
        void ShowFee(BigInteger fee)
        {
            view.FeeHint.Text = "Network fee: " + UnitAmount(fee,NativeAsset(n).Decimals) + " " + feeSymbol + " · updated " + FluentTheme.FormatTime(DateTimeOffset.Now);
            feeReady=true;networkVerified=recipientValid=true;estimatedFee=fee;view.Continue.IsEnabled=true;Problem(null);
            Equivalents();
        }
        void FeeUnavailable(Exception error)
        {
            view.FeeHint.Text = "Fee unavailable · check recipient, amount and connection";
            feeReady=false;estimatedFee=null;view.Continue.IsEnabled=false;
            if(error is CoreOperationException failure&&ActivityError.IsProviderFailure(failure.Code))
            {
                currentBalance=networkVerified=false;available=null;
                view.SourceBalance.Text="—";
                view.SourceBalance.ToolTip="A current balance is unavailable.";
                var reason=ActivityError.FromCode(failure.Code,"rpc");
                SetProviderIssue(reason.Title+". "+reason.Fix);Problem(null);
            }
            else Problem(UserFacingFailure(error.Message));
            Overview();
        }
        async Task Estimate(long expected, BigInteger amount, string recipient, CancellationToken token)
        {
            try
            {
                await Task.Delay(450, token);
                var result = await ReadCore(Request("prepare_transfer", recipient, amount), token);
                if (!Current() || expected != revision || token.IsCancellationRequested) return;
                if(CheckProposal(result))ShowFee(ReadFee(result));
            }
            catch (OperationCanceledException) { }
            catch (Exception e)
            {
                if (!Current() || expected != revision || token.IsCancellationRequested) return;
                FeeUnavailable(e);
            }
            finally
            {
                if(Current()&&expected==revision&&!token.IsCancellationRequested)
                {
                    checkingFee=false;
                    view.FeeHint.Visibility=Visibility.Collapsed;
                    UpdateMax();
                }
            }
        }
        void Changed(bool parse)
        {
            if (formatting) return;
            string amountText=view.Amount.Text.Trim();
            if(System.Globalization.CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator=="," && !amountText.Contains('.'))amountText=amountText.Replace(',','.');
            if (parse) units = unit == cryptoUnit ? ExactUnits(amountText, asset.Decimals) : quote is { Fresh: true } q && q.Price(fiat)>0 && ExactUnits(amountText, 2) is { } cents ? PriceQuotes.FromFiat(cents, asset.Decimals, q.Price(unit)) : null;
            view.RecipientHint.Visibility = view.RecipientAddress.Text.Length == 0 && !view.RecipientAddress.IsKeyboardFocusWithin ? Visibility.Visible : Visibility.Collapsed;
            if (picked != null && view.RecipientAddress.Text != picked.Address) { picked = null; view.SelectedName.Visibility = Visibility.Collapsed; }
            feeReady=false;estimatedFee=null;checkingFee=false;
            view.FeeHint.Visibility=Visibility.Collapsed;
            feeCancel?.Cancel();feeCancel?.Dispose();feeCancel=null;
            view.Continue.IsEnabled = false; revision++;
            string recipient = view.RecipientAddress.Text.Trim();
            Problem(amountText.Length>0 && units==null ? unit!=cryptoUnit && !FreshFiat()?"A current conversion rate is needed for fiat entry.":
                $"Enter a positive amount with up to {(unit==cryptoUnit?asset.Decimals:2)} decimal places." :
                units>available && role=="Spending" ? "Insufficient Spending balance. Top up this address or reduce the amount. Vault funds are never used automatically." :
                units>available ? "Insufficient balance for this amount." : null);
            Equivalents();
            sendFeeTask = Task.CompletedTask;
            if (provider == null || !currentBalance || units is not { } amount || amount <= 0 || units>available || !recipientValid) { view.FeeHint.Text = "Enter an amount or select Max to estimate the fee."; return; }
            checkingFee=true;UpdateMax();
            view.FeeHint.Text = "Updating network fee…";
            feeCancel = CancellationTokenSource.CreateLinkedTokenSource(active.Token);
            sendFeeTask = Estimate(revision, amount, recipient, feeCancel.Token);
        }
        view.RecipientAddress.IsKeyboardFocusWithinChanged+=(_,_)=>view.RecipientHint.Visibility=view.RecipientAddress.Text.Length==0&&!view.RecipientAddress.IsKeyboardFocusWithin?Visibility.Visible:Visibility.Collapsed;
        view.Amount.TextChanged += (_, _) => {if(!formatting)amountEdited=true;Changed(true);};
        void OfflineChanged(){view.NonceFields.Visibility=n=="solana"&&view.OfflineSigning.IsChecked==true?Visibility.Visible:Visibility.Collapsed;Changed(false);view.ArrangeForViewport();}
        view.OfflineSigning.Checked+=(_,_)=>OfflineChanged();view.OfflineSigning.Unchecked+=(_,_)=>OfflineChanged();view.NonceAccount.TextChanged+=(_,_)=>Changed(false);
        view.NonceFields.Visibility=n=="solana"&&view.OfflineSigning.IsChecked==true?Visibility.Visible:Visibility.Collapsed;
        CancellationTokenSource? addressCancel=null;
        async Task CheckRecipient(){
            addressCancel?.Cancel();addressCancel?.Dispose();addressCancel=CancellationTokenSource.CreateLinkedTokenSource(active.Token);var token=addressCancel.Token;long check=++recipientRevision;recipientValid=false;
            view.RecipientProblem.Visibility=Visibility.Collapsed;Changed(false);
            string address=view.RecipientAddress.Text.Trim();if(address.Length==0)return;
            try
            {
                await Task.Delay(180,token);
                var result=await ReadCore(new(){["action"]="validate_address",["network"]=n,["address"]=address,["recipient"]=true},token);
                if(!Current()||check!=recipientRevision)return;
                bool self=string.Equals(address,Text(Record(file)["address"]),
                    n is "ethereum" or "base" or "arbitrum" ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
                recipientValid=result["valid"]?.GetValue<bool>()==true&&!self;
                if(!recipientValid)
                {
                    view.RecipientProblem.Text=self ? "Choose a recipient address that differs from the source wallet." :
                        Text(result["code"])=="RECIPIENT_BURN_ADDRESS" ?
                        "This is a recognized burn address. Check the recipient." : $"Enter a valid {NetworkLabel(n)} recipient address.";
                    view.RecipientProblem.Visibility=Visibility.Visible;
                }
                Changed(false);
            }
            catch(OperationCanceledException){}catch(Exception){if(Current()&&check==recipientRevision){recipientValid=false;Overview();}}
        }
        view.Unloaded+=(_,_)=>Dispatcher.BeginInvoke(new Action(()=>{if(!ReferenceEquals(ContentHost.Content,view))addressCancel?.Cancel();}));
        view.RecipientAddress.TextChanged += async (_, _) => {sendRecipientTask=CheckRecipient();await sendRecipientTask;};

        view.AmountUnit.SelectionChanged += async (_, _) =>
        {
            if (formatting || view.AmountUnit.SelectedItem is not string next) return;
            amountEdited=true;
            if (next != cryptoUnit && !FreshFiat())
            {
                await Quote();if(!Current())return;if(!FreshFiat()){formatting = true; view.AmountUnit.SelectedItem = unit; formatting = false;await ShowErrorPrompt("Conversion rate unavailable","A current "+fiat+" rate is needed for fiat entry. Your input was kept; use "+asset.Symbol+" or try again later.",kind:PromptKind.Warning);return;}
            }
            unit = next; FormatUnits(); Changed(false);
        };
        async Task Quote()
        {
            view.SetQuoteLoading(true);
            try
            {
                quote = (testing ? prices.Cached(asset) : await prices.Get(asset, active.Token,force:true)) ?? quote;
                nativeQuote=asset.Contract==null?quote:testing?prices.Cached(NativeAsset(n)):await prices.Get(NativeAsset(n),active.Token);
                if (!Current()) return;
                if(unit!=cryptoUnit)Changed(true);else Equivalents();
                if(unit!=cryptoUnit&&!FreshFiat())Problem("A current conversion rate is needed. Your entered amount is kept; refresh the rate to continue.");

            }
            catch (OperationCanceledException) { }
            finally { if (Current()) view.SetQuoteLoading(false); }
        }
        view.RefreshQuote.Click += async (_, _) =>
        {
            await Quote();
            if(Current() && proposal?.Pair.AfterPayment=="Prepare" && unit==cryptoUnit)Changed(false);
        };
        var freshness = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        freshness.Tick += async (_, _) =>
        {
            if(!FreshFiat()){if(unit!=cryptoUnit){feeReady=false;view.Continue.IsEnabled=false;}Overview();await Quote();}else Equivalents();
        };
        freshness.Start(); view.Unloaded += (_, _) => Dispatcher.BeginInvoke(new Action(()=>{if(!ReferenceEquals(ContentHost.Content,view))freshness.Stop();}));
        void Filter()
        {
            view.SearchHint.Visibility = view.Search.Text.Length == 0 && !view.Search.IsKeyboardFocusWithin ? Visibility.Visible : Visibility.Collapsed;
            var matches = recipients.Entries.Where(e => e.Asset.Matches(asset) && (e.Name.Contains(view.Search.Text, StringComparison.OrdinalIgnoreCase) || e.Address.Contains(view.Search.Text, StringComparison.OrdinalIgnoreCase))).ToArray();
            view.Contacts.ItemsSource = matches; view.Contacts.SelectedItem = matches.FirstOrDefault(e => e.Id == picked?.Id) ?? matches.FirstOrDefault(); view.Empty.Visibility = matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        view.Search.IsKeyboardFocusWithinChanged += (_,_) => view.SearchHint.Visibility = view.Search.Text.Length==0 && !view.Search.IsKeyboardFocusWithin ? Visibility.Visible : Visibility.Collapsed;
        view.Search.TextChanged += (_, _) => Filter(); view.Contacts.SelectionChanged += (_, _) => view.UseAddress.IsEnabled = view.Contacts.SelectedItem != null;
        view.OpenBook.Click += (_, _) => { view.SetPickerVisible(true); Filter(); view.Search.Focus(); };
        view.CancelPicker.Click += (_, _) => view.SetPickerVisible(false);
        void ChooseRecipient()
        {
            if (view.Contacts.SelectedItem is not SavedRecipient entry || !entry.Asset.Matches(asset)) return;
            view.RecipientAddress.Text = entry.Address; picked = entry; view.SelectedName.Text = entry.Name; view.SelectedName.Visibility = Visibility.Visible;
            view.SetPickerVisible(false); view.Amount.Focus(); Changed(false);
        }
        view.UseAddress.Click += (_,_)=>ChooseRecipient();
        view.Contacts.MouseDoubleClick += (_,e)=>{if(e.ChangedButton==System.Windows.Input.MouseButton.Left && e.OriginalSource is System.Windows.DependencyObject source && ItemsControl.ContainerFromElement(view.Contacts,source)!=null)ChooseRecipient();};
        SendDraft CaptureDraft() => new(id,storageEpoch,view.RecipientAddress.Text,view.Amount.Text,unit,view.OfflineSigning.IsChecked==true,picked,sendFromAddressBook,view.NonceAccount.Text,move,view.FreshChange.IsChecked==true,vaultOffer);
        view.Continue.Click += async (_, _) =>
        {
            if (busy || provider == null || !feeReady || units is not { } amount || amount <= 0) return;
            if (unit != cryptoUnit && !FreshFiat()) { Problem("Quote expired. Refresh before continuing."); return; }
            pendingSendDraft=CaptureDraft();
            await CompletePayment(file, id, provider, view.RecipientAddress.Text.Trim(), UnitAmount(amount, asset.Decimals),view.OfflineSigning.IsChecked==true,active.Token,picked!=null,view.NonceAccount.Text.Trim(),move,view.FreshChange.IsChecked==true,vaultOffer);
        };
        (BigInteger Amount, string Text) MaximumInput(BigInteger limit)
        {
            if(unit==cryptoUnit)return (limit,UnitAmount(limit,asset.Decimals));
            decimal price=quote!.Price(fiat);
            var cents=PriceQuotes.ToCents(limit,asset.Decimals,price);
            while(cents>0&&PriceQuotes.FromFiat(cents,asset.Decimals,price)>limit)cents--;
            return (PriceQuotes.FromFiat(cents,asset.Decimals,price),UnitAmount(cents,2));
        }
        async Task Maximum()
        {
            if(!Current()||busy||!view.Max.IsEnabled||available is not {} balance||unit!=cryptoUnit&&!FreshFiat())return;
            string recipient=view.RecipientAddress.Text.Trim();
            BigInteger? fee=feeReady?estimatedFee:null;
            long expected=revision;
            feeCancel?.Dispose();
            using var request=CancellationTokenSource.CreateLinkedTokenSource(active.Token);
            feeCancel=request;
            var token=request.Token;
            checkingFee=true;feeReady=false;view.Continue.IsEnabled=false;Overview();
            view.FeeHint.Text="Checking network fee…";
            view.FeeHint.Visibility=Visibility.Visible;
            try
            {
                if(asset.Contract==null&&(fee==null||n=="bitcoin"))
                {
                    // A prior amount can use fewer BTC inputs. Price all confirmed
                    // outputs against the displayed balance before subtracting fees.
                    var draft=Request("prepare_transfer",recipient,n=="bitcoin"?balance:BigInteger.One);
                    if(n=="bitcoin")draft["maximum_bitcoin"]=true;
                    var probe=await ReadCore(draft,token);
                    if(!Current()||revision!=expected||token.IsCancellationRequested)return;
                    if(unit!=cryptoUnit&&!FreshFiat())throw new InvalidOperationException("The conversion rate expired. Refresh the rate before trying Max again.");
                    fee=ReadFee(probe);
                }
                // Validate the actual maximum. Some fees depend on the amount,
                // and token sends must still cover the fee in the native asset.
                for(int attempt=0;attempt<3;attempt++)
                {
                    if(MaximumWithFee(fee??BigInteger.Zero) is not {} limit||limit<=0)break;
                    var candidate=MaximumInput(limit);
                    if(candidate.Amount<=0)break;
                    var result=await ReadCore(Request("prepare_transfer",recipient,candidate.Amount),token);
                    if(!Current()||revision!=expected||token.IsCancellationRequested)return;
                    if(unit!=cryptoUnit&&!FreshFiat())throw new InvalidOperationException("The conversion rate expired. Refresh the rate before trying Max again.");
                    var actualFee=ReadFee(result);
                    fee=actualFee;
                    if(MaximumWithFee(actualFee) is not {} revised||revised<=0||candidate!=MaximumInput(revised))continue;
                    if(!CheckProposal(result))return;
                    units=candidate.Amount;
                    formatting=true;view.Amount.Text=candidate.Text;formatting=false;
                    ShowFee(actualFee);
                    return;
                }
                throw new InvalidOperationException("A maximum amount could not be verified with the current fee. Enter a smaller amount to check the fee.");
            }
            catch(OperationCanceledException){}
            catch(Exception error){if(Current()&&revision==expected&&!token.IsCancellationRequested)FeeUnavailable(error);}
            finally
            {
                if(ReferenceEquals(feeCancel,request))feeCancel=null;
                if(Current()&&revision==expected){checkingFee=false;view.FeeHint.Visibility=Visibility.Collapsed;UpdateMax();}
            }
        }
        view.Max.Click+=async(_,_)=>{amountEdited=true;sendMaxTask=Maximum();await sendMaxTask;};
        async Task RefreshBalance()
        {
            if(!Current()||provider==null||checkingBalance)return;
            if(n=="monero"&&balanceJobs.TryGetValue(id,out var scan)&&scan.Running)
            {
                SetProviderIssue("Monero scan is in progress. Return to Wallets to follow it before sending.");
                Changed(false);return;
            }
            checkingBalance=true;currentBalance=networkVerified=false;available=null;
            SetProviderIssue(null);
            view.SourceBalance.Text="Checking balance…";
            view.SourceBalance.ToolTip="Checking the current wallet balance.";
            Changed(false);
            try
            {
                var result=await ReadCore(Request("balance"),active.Token);
                if(!Current())return;
                if(n=="monero"&&result["balance_complete"]?.GetValue<bool>()!=true)
                    throw new InvalidOperationException("Monero balance scan is incomplete.");
                var value=Text(result["amount"]);
                available=ExactUnits(value,asset.Decimals)??throw new InvalidOperationException("The provider did not return a usable balance.");
                currentBalance=networkVerified=true;
                view.SourceBalance.Text=value+" "+asset.Symbol;
                view.SourceBalance.ToolTip="Available balance · "+FluentTheme.FormatTime(DateTimeOffset.Now);
            }
            catch(OperationCanceledException) { }
            catch(Exception error)
            {
                if(!Current())return;
                view.SourceBalance.Text="—";
                view.SourceBalance.ToolTip="A current balance is unavailable.";
                if(error is CoreOperationException failure&&ActivityError.IsProviderFailure(failure.Code))
                {
                    var reason=ActivityError.FromCode(failure.Code,"rpc");
                    SetProviderIssue(reason.Title+". "+reason.Fix);
                }
                else SetProviderIssue(UserFacingFailure(error.Message));
            }
            finally{if(Current()){checkingBalance=false;Changed(false);}}
        }
        view.RetryProviderRead.Click+=async(_,_)=>await RefreshBalance();
        view.ManageProviders.Click+=(_,_)=>{
            if(!Current()||busy)return;
            var draft=CaptureDraft();
            NavigateTo("providers",n);
            if(page=="providers")sendProviderDraft=draft;
        };
        Changed(restored!=null);var firstRecipient=sendRecipientTask=CheckRecipient();
        if (!await LoadRecipients() || !Current()) return;
        Filter();var quoteTask=Quote();
        if (!Current()) return;
        if(provider==null){SetProviderIssue("Choose a network provider before sending.");Changed(false);}
        else await RefreshBalance();
        await quoteTask;
        // A suggestion may fill a draft only. Never replace an edit or spend the fee
        // asset implicitly when tokens, activation or a sequence are involved.
        if(proposal!=null && restored?.Amount=="" && (move==null || move.Order.Length==1 && move.Step!="Activate"))
        {
            await firstRecipient;
            if(Current() && !amountEdited && view.Amount.Text.Length==0 && unit==cryptoUnit &&
                CurrentOffer(proposal) && CanEstimateRemainder(proposal,file))
            {
                sendMaxTask=Maximum();
                await sendMaxTask;
            }
        }
    }
}
