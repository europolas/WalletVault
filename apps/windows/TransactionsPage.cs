using System.Collections.ObjectModel;
using System.Numerics;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
namespace WalletVault;
public partial class MainWindow
{
    private string? historyFilter;
    private string historyDirection="All";
    private sealed record HistoryScope(string Id,string Name)
    {
        public override string ToString()=>Name;
    }
    private sealed record HistoryRow(string Key,string Txid,string Wallet,string Label,string Currency,string Network,string Direction,
        string Amount,string Fiat,string State,string Date,string Address,string Source,long Timestamp,ImageSource Icon,BigInteger? FiatCents,string FiatInfo,JsonObject? Snapshot,long Confirmations=0,bool ExactConfirmations=false)
    {
        public string VaultId => Key[..Key.IndexOf(':')];
        public override string ToString()=>$"{Date} · {Direction} · {Amount} {Currency} · {State}";
        public string StatusInfo=>State==SolanaHistoryUnavailable?SolanaHistoryHint:
            State.StartsWith("Confirmed",StringComparison.Ordinal)
                ? ExactConfirmations ? $"{Confirmations} {(Confirmations==1?"confirmation":"confirmations")}"
                    : $"{Math.Max(1,Confirmations)}+ confirmations"
                : State;
    }
    private const string SolanaHistoryUnavailable="Provider history unavailable";
    private const string SolanaHistoryHint="No archived result was returned for this signature. Its on-chain status remains unknown here. Choose a Solana provider with archival history in Networks & providers, then refresh Transactions.";
    private TransactionsView? transactionView;
    private ObservableCollection<HistoryRow>? historyRows;
    private Action? cancelHistory,pauseHistory,refreshHistorySummary;
    private Action<string,JsonObject>? updateObservedHistory;
    private Func<Task>? resumeHistory;
    private bool historyNeedsResume,historyPaused;
    private long historyEpoch=-1,historyGeneration;
    private bool historyStopped;
    private void ResetHistory(){updateObservedHistory=null;CancelValueReads();historyGeneration++;cancelHistory?.Invoke();cancelHistory=pauseHistory=null;resumeHistory=null;historyReadCache.Clear();historyRows?.Clear();transactionView=null;historyRows=null;refreshHistorySummary=null;historyEpoch=-1;historySourceScope=null;historyNeedsResume=false;}
    private void PauseBackgroundHistory(){CancelValueReads();historyPaused=true;pauseHistory?.Invoke();historyReadCache.CancelPending();}
    private void ReformatHistory()
    {
        if (historyRows == null) return;
        string currency = FluentTheme.FiatCurrency;
        for (int i=0; i<historyRows.Count; i++)
        {
            var row=historyRows[i];
            var snapshot=row.Snapshot;
            if (TransactionFiat.Cents(snapshot,currency)==null && records.TryGetValue(row.VaultId,out var file))
                snapshot=TransferValue(AssetOf(file),row.Address,row.Txid,row.Direction,row.Amount,row.Timestamp,
                    row.State.StartsWith("Confirmed",StringComparison.Ordinal)) ?? snapshot;
            var cents=TransactionFiat.Cents(snapshot,currency);
            historyRows[i]=row with {Date=FluentTheme.FormatTimestamp(row.Timestamp), Snapshot=snapshot, FiatCents=cents,
                Fiat=cents is {} value?PriceQuotes.Money(value,currency):"—",FiatInfo=TransactionFiat.Description(snapshot,currency)};
        }
        transactionView?.FitColumns();
    }
    private static string TransactionColumnLabel(string id)=>id switch {
        "wallet"=>"Wallet","label"=>"Label","currency"=>"Currency","network"=>"Network","direction"=>"Direction",
        "amount_crypto"=>"Amount (crypto)","amount_fiat"=>"Amount (historical fiat)","status"=>"Status",_=>"Time"};
    internal static void ConfigureTransactionColumns(TransactionsView view)
    {
        var choices=FluentTheme.TransactionColumns;
        for(int i=0;i<choices.Length;i++) {
            var column=view.Rows.Columns[Array.IndexOf(FluentTheme.TransactionColumnIds,choices[i].Id)];
            column.MinWidth=0;
            column.Visibility=choices[i].Visible?Visibility.Visible:Visibility.Collapsed;column.DisplayIndex=i;
        }
        view.Rows.Columns.Last().DisplayIndex=9;view.Rows.FrozenColumnCount=0;view.FitColumns();
    }
    private async Task OpenIncomingPayment(IncomingPaymentDetails? payment)
    {
        if (!CanNavigate) return;
        historyFilter = payment?.WalletId;
        historyDirection = "Received";
        Navigate("history");
        await navigationTask;
        if (page != "history" || payment == null || transactionView is not {} view) return;
        view.Direction.SelectedItem = "Received";
        var row = historyRows?.FirstOrDefault(candidate => candidate.Direction == "Received" &&
            candidate.Key.StartsWith(payment.WalletId + ":", StringComparison.Ordinal) &&
            PaymentActivityKey(payment.WalletId, candidate.Network == "Solana" ? candidate.Txid : candidate.Txid.ToLowerInvariant()) == payment.RowProof);
        if (row != null)
        {
            view.Rows.ScrollIntoView(row);
            view.Rows.SelectedItem = row;
        }
    }

    private async Task ShowHistory(Func<Dictionary<string,object?>,CancellationToken,Task<JsonObject>>? read=null,bool preload=false)
    {
        if(!preload){PageHeading.Visibility = Visibility.Collapsed;BackButton.Visibility=Visibility.Collapsed;}
        if(read==null&&transactionView is {} cached&&historyEpoch==storageEpoch&&!historyStopped){
            if(!preload){ContentHost.Content=cached;cached.Rows.SelectedItem=null;cached.SetInspector(false);cached.Scope.SelectedValue=historyFilter??"all";ReformatHistory();refreshHistorySummary?.Invoke();}return;
        }
        if(read!=null&&!testing)throw new InvalidOperationException("Synthetic history source is unavailable.");
        ResetHistory();historyStopped=false;historyPaused=false;historyEpoch=storageEpoch;historySourceScope=HistorySourceScope();
        var source=read;read??=(request,token)=>ReadCore(request,token,background:true);
        var view=new TransactionsView();transactionView=view;
        var rows=new ObservableCollection<HistoryRow>();historyRows=rows;view.Rows.ItemsSource=rows;
        var scopes=new[]{new HistoryScope("all","All wallet keys")}.Concat(records.OrderBy(k=>WalletNameOf(k.Value),StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(k=>NetworkLabel(Network(k.Value)),StringComparer.CurrentCultureIgnoreCase).ThenBy(k=>RecordNameOf(k.Value),StringComparer.CurrentCultureIgnoreCase)
            .Select(k=>new HistoryScope(k.Key,WalletNameOf(k.Value)+" / "+RecordNameOf(k.Value)+" · "+AssetOf(k.Value).Symbol+" · "+Short(Text(Record(k.Value)["address"]))))).ToArray();
        view.Scope.ItemsSource=scopes;view.Scope.SelectedValue=scopes.Any(s=>s.Id==historyFilter)?historyFilter:"all";
        var filtered=CollectionViewSource.GetDefaultView(rows);filtered.SortDescriptions.Add(new("Timestamp",System.ComponentModel.ListSortDirection.Descending));
        filtered.Filter=item=>item is HistoryRow row&&(historyFilter==null||row.Key.StartsWith(historyFilter+":"))&&(historyDirection=="All"||row.Direction==historyDirection);
        var paths=new[]{"Wallet","Label","Currency","Network","Direction","Amount","Fiat","State","Date"};
        for(int i=0;i<paths.Length;i++){
            string path=paths[i],id=FluentTheme.TransactionColumnIds[i],title=id=="amount_fiat"?"Fiat value":id=="amount_crypto"?"Amount":TransactionColumnLabel(id);
            var style=new Style(typeof(TextBlock),(Style)view.FindResource("GridValue"));style.Setters.Add(new Setter(ToolTipProperty,new Binding(path switch{"Fiat"=>"FiatInfo","State"=>"StatusInfo",_=>path})));
            if(path=="Currency"){
                var panel=new FrameworkElementFactory(typeof(StackPanel));panel.SetValue(StackPanel.OrientationProperty,Orientation.Horizontal);panel.SetResourceReference(MarginProperty,"RecordInset");panel.SetValue(VerticalAlignmentProperty,VerticalAlignment.Center);
                var icon=new FrameworkElementFactory(typeof(Image));icon.SetBinding(Image.SourceProperty,new Binding("Icon"));icon.SetResourceReference(WidthProperty,"RecordIconSize");icon.SetResourceReference(HeightProperty,"RecordIconSize");icon.SetResourceReference(MarginProperty,"RecordIconGap");panel.AppendChild(icon);
                var text=new FrameworkElementFactory(typeof(TextBlock));text.SetValue(StyleProperty,(Style)view.FindResource("TableText"));text.SetBinding(TextBlock.TextProperty,new Binding("Currency"));panel.AppendChild(text);
                view.Rows.Columns.Add(new DataGridTemplateColumn{Header=title,SortMemberPath=path,MinWidth=0,CellTemplate=new DataTemplate{VisualTree=panel}});
            }else view.Rows.Columns.Add(new DataGridTextColumn{Header=title,SortMemberPath=path,Binding=new Binding(path),ElementStyle=style,MinWidth=0});
        }
        HistoryRow? detailsRow=null;
        string? openedRow=null;
        void Toggle(object item){if(item is not HistoryRow row)return;bool close=view.Details.Visibility==Visibility.Visible&&openedRow==row.Key;view.Rows.SelectedItem=row;FillDetails(row);view.SetInspector(!close);openedRow=close?null:row.Key;}
        TableDetails.UseSharedRows(view.Rows);
        TableDetails.BindClose(view.CloseDetails,view.Rows,()=>view.SetInspector(false));
        view.Rows.Columns.Add(TableDetails.Column(view,Toggle));TableDetails.EnableRowToggle(view.Rows,Toggle);
        view.Direction.ItemsSource=new[]{"All","Sent","Received"};view.Direction.SelectedItem=historyDirection;
        if(!preload)ContentHost.Content=view;ConfigureTransactionColumns(view);
        view.ColumnSettings.Click+=(_,_)=>ShowColumnSettingsMenu(view.ColumnSettings,()=>FluentTheme.TransactionColumns,TransactionColumnLabel,next=>RunUiAction(async()=>{
            var remote=core.Remote;if(core.RemoteRequired&&remote==null)throw new IOException("Unlock the SFTP profile before saving columns.");var previous=FluentTheme.TransactionColumns;
            try{FluentTheme.SetTransactionColumns(next,remote==null);ConfigureTransactionColumns(view);if(remote!=null)await remote.WriteDesktopAsync("desktop/appearance.json",AppearanceSnapshot());}catch{FluentTheme.SetTransactionColumns(previous);ConfigureTransactionColumns(view);throw;}
        }),PlacementMode.Top);
        view.CopyTransactionId.Click+=(_,_)=>{if(detailsRow is {} row)CopyPublicAddress(row.Txid,"Transaction ID copied.");};
        view.AddressEvidence.Click+=(_,_)=>{
            if(detailsRow is {} row && !busy)
                ShowKeyProtection(row.VaultId, () =>
                {
                    Navigate("history");
                    // ReformatHistory may have replaced the row while the inspector was away.
                    if (transactionView is not {} current || current.Rows.Items.OfType<HistoryRow>()
                        .FirstOrDefault(candidate => candidate.Key == row.Key) is not {} restored) return;
                    current.Rows.SelectedItem = restored;
                    current.Rows.ScrollIntoView(restored);
                    current.SetInspector(true);
                });
        };
        view.CopyWalletAddress.Click+=(_,_)=>{if(detailsRow is {} row)CopyPublicAddress(row.Address,"Wallet public address copied.");};
        void FillDetails(HistoryRow row)
        {
            detailsRow=row;
            bool healthy=row.State.StartsWith("Confirmed",StringComparison.Ordinal);
            view.DetailStatus.Text=row.State;
            view.DetailStatusBadge.ToolTip=row.StatusInfo;
            view.DetailStatusBadge.SetResourceReference(Border.BackgroundProperty,healthy?"DetailsStatusBrush":"SecurityNeutralChipBrush");
            view.DetailStatus.SetResourceReference(ForegroundProperty,healthy?"SuccessBrush":"SecurityChipTextBrush");
            view.DetailStatusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty,healthy?"SuccessBrush":"SecurityChipTextBrush");
            view.DetailIcon.Source=row.Icon;
            view.DetailAmount.Text=(row.Amount=="—"?"":row.Direction=="Received"?"+":row.Direction=="Sent"?"−":"")+row.Amount+" "+row.Currency;
            view.DetailDirection.Text=row.Direction;
            view.DetailFiat.Text=row.Fiat;
            view.DetailFiat.ToolTip=row.FiatInfo;
            view.DetailWallet.Text=row.Wallet;
            view.DetailLabel.Text=row.Label;
            view.DetailNetwork.Text=row.Network;
            view.DetailTime.Text=row.Date;
            view.TransactionId.Text=TableDetails.Mask(row.Txid);
            view.WalletAddress.Text=TableDetails.Mask(row.Address);
            view.AddressEvidence.Visibility=Monitoring && records.ContainsKey(row.VaultId)?Visibility.Visible:Visibility.Collapsed;
            view.CopyTransactionId.IsEnabled=row.Txid.Length>0;
            view.CopyWalletAddress.IsEnabled=row.Address.Length>0;
        }
        view.Rows.SelectionChanged+=(_,_)=>{if(view.Rows.SelectedItem is HistoryRow row)FillDetails(row);else{detailsRow=null;view.SetInspector(false);}};
        var lifetime=new CancellationTokenSource();CancellationTokenSource? activeLoad=null;long epoch=storageEpoch;string scope=GuideScope;bool loading=false,pagingOlder=false,stopped=false;
        void Stop(){if(stopped)return;stopped=true;historyStopped=true;lifetime.Cancel();if(!loading)lifetime.Dispose();}
        cancelHistory=Stop;pauseHistory=()=>{if(loading)historyNeedsResume=true;activeLoad?.Cancel();};
        bool Current()=>!stopped&&storageEpoch==epoch&&GuideScope==scope&&!sftpLocked&&ReferenceEquals(transactionView,view);
        var cursors=new Dictionary<string,string?>();var issues=new Dictionary<string,string>();var limitedKeys=new HashSet<string>();var localEntries=new Dictionary<string,JsonObject>();
        var blockedPaging = new HashSet<string>();
        int completed=0,expected=0;bool firstLoad=true,journalLoaded=false;var loadedKeys=new HashSet<string>();string? pagingMessage=null;
        const string journalSource="Saved submission journal; on-chain coverage depends on the selected provider.";
        const string finalizedSolanaSource="Finalized on-chain SOL transfer by signature.";
        const string confirmed="Confirmed";
        var solanaReceipts=new Dictionary<string,(string SenderId,string Recipient,string Amount,long BlockTime)>(StringComparer.Ordinal);
        string Key(string id,string txid)=>id+":"+txid;
        string Describe(string id)=>records.TryGetValue(id,out var file)?WalletNameOf(file)+" / "+RecordNameOf(file)+" · "+AssetOf(file).Symbol+" · "+NetworkLabel(Network(file)):"Saved submission journal";
        string State(JsonObject entry){string state=Text(entry["state"]);return state switch{"submitted"=>"Submitted","submission_uncertain"=>"Submission uncertain","confirmed" or "finalized" or "included" or "included_success" or "solidified_success"=>"Confirmed","failed" or "included_failed" or "solidified_failed"=>"Failed","provider_history_unavailable"=>SolanaHistoryUnavailable,_=>state is "processed" or "not_found_or_pending"?"Pending / checking":state};}
        void Add(string id,JsonObject entry,string source,bool journal=false){
            if(!records.TryGetValue(id,out var file))return;string txid=Text(entry["txid"]),direction=journal?"Sent":Text(entry["direction"]),key=Key(id,txid)+":"+direction;if(txid.Length==0)return;
            var asset=AssetOf(file);var local=direction=="Sent"?localEntries.GetValueOrDefault(Key(id,txid)):null;
            string address=Text(Record(file)["address"]);
            bool useReceipt=solanaReceipts.TryGetValue(txid,out var receipt)&&asset.Network=="solana"&&asset.Symbol=="SOL"
                && (direction=="Sent"&&id==receipt.SenderId||direction=="Received"&&id!=receipt.SenderId&&address==receipt.Recipient);
            string amount=useReceipt?receipt.Amount:Text(local?["amount"]);
            if(amount is "" or "—")amount=Text(entry["amount"]);
            if(amount.Length==0)amount="—";
            long time=useReceipt?receipt.BlockTime:entry["time"]?.GetValue<long>()??local?["created_unix"]?.GetValue<long>()??entry["created_unix"]?.GetValue<long>()??0;
            string state=useReceipt?"Confirmed":State(entry);
            string currency=FluentTheme.FiatCurrency;
            var snapshot=local?["fiat"] as JsonObject;
            if (snapshot == null && useReceipt && direction=="Received")
                snapshot=localEntries.GetValueOrDefault(Key(receipt.SenderId,txid))?["fiat"] as JsonObject;
            if (TransactionFiat.Cents(snapshot,currency)==null)
                snapshot=TransferValue(asset,address,txid,direction,amount,time,state==confirmed) ?? snapshot;
            BigInteger? cents=TransactionFiat.Cents(snapshot,currency);
            long confirmations=entry["confirmations"]?.GetValue<long>()??0;
            if(state!=confirmed&&confirmations>0)state+=" · "+confirmations+"+";
            bool exact=confirmations>0 && asset.Contract==null && (asset.Network is "ethereum" or "base" or "arbitrum");
            if(useReceipt)source=finalizedSolanaSource;
            string sender = Text(entry["sender"]);
            if (!journal && asset.Network == "tron" && direction == "Received" && state.StartsWith("Confirmed", StringComparison.Ordinal) &&
                sender.Length > 0 && decimal.TryParse(amount, System.Globalization.NumberStyles.AllowDecimalPoint,
                    System.Globalization.CultureInfo.InvariantCulture, out var valueReceived) && valueReceived is > 0 and <= 0.00001m &&
                !recipients.Entries.Any(contact => contact.Asset.Network == "tron" && contact.Address == sender) &&
                !records.Values.Any(record => Network(record) == "tron" && Text(Record(record)["address"]) == sender))
                state += " · Possible address-poisoning dust";
            if(journal&&state is ("Submitted" or "Pending / checking" or "Submission uncertain")&&time>0&&time<DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeSeconds())state="Unconfirmed · check explorer";
            var row=new HistoryRow(key,txid,WalletNameOf(file),RecordNameOf(file),asset.Symbol,NetworkLabel(Network(file)),direction,amount,cents is {} value?PriceQuotes.Money(value,currency):"—",state,FluentTheme.FormatTimestamp(time),address,source,time,AssetIcons.Image(asset.Symbol,18).Source,cents,TransactionFiat.Description(snapshot,currency),snapshot?.DeepClone().AsObject(),confirmations,exact);
            int index=rows.ToList().FindIndex(r=>r.Key==key);if(index>=0){
                var previous=rows[index];
                if(journal&&!useReceipt&&previous.Source!=journalSource)
                    row=previous with{Fiat=row.FiatCents==null?previous.Fiat:row.Fiat,FiatCents=row.FiatCents??previous.FiatCents,
                        FiatInfo=row.FiatCents==null?previous.FiatInfo:row.FiatInfo,Snapshot=row.Snapshot??previous.Snapshot,
                        Amount=previous.Amount=="—"?row.Amount:previous.Amount,
                        Confirmations=Math.Max(row.Confirmations,previous.Confirmations),
                        State=(state==confirmed && !previous.State.StartsWith("Confirmed",StringComparison.Ordinal)
                            || state=="Failed"&&!previous.State.StartsWith("Failed",StringComparison.Ordinal))?state:previous.State};
                else if(previous.State.StartsWith("Confirmed",StringComparison.Ordinal) && !state.StartsWith("Failed",StringComparison.Ordinal)
                    && !state.StartsWith("Confirmed",StringComparison.Ordinal))
                    return;
                rows[index]=row;
            }else rows.Add(row);
        }
        void AddJournal(JsonObject entry)
        {
            string senderId=Text(entry["vault_id"]),txid=Text(entry["txid"]);
            if(Text(entry["state"])!="finalized"||Text(entry["network"])!="solana"||Text(entry["symbol"])!="SOL"||
                entry["solana_receipt"] is not JsonObject receipt||receipt["lamports"]?.GetValue<ulong>() is not ulong lamports||lamports==0||
                receipt["block_time"]?.GetValue<long>() is not long blockTime)
            {
                Add(senderId,entry,journalSource,true);
                return;
            }
            string recipient=Text(receipt["recipient"]);
            string amount=(lamports / 1_000_000_000m).ToString("0.#########",System.Globalization.CultureInfo.InvariantCulture);
            solanaReceipts[txid]=(senderId,recipient,amount,blockTime);
            Add(senderId,entry,journalSource,true);
            foreach(var pair in records.Where(pair=>pair.Key!=senderId&&Network(pair.Value)=="solana"
                &&AssetOf(pair.Value).Symbol=="SOL"&&Text(Record(pair.Value)["address"])==recipient))
                Add(pair.Key,new(){["txid"]=txid,["direction"]="Received"},finalizedSolanaSource);
        }
        var submissionChecked=new Dictionary<string,long>();
        var solanaHistoryProgress=new Dictionary<string,string?>();
        long submissionCheckSequence=0;
        bool NeedsSolanaStatus(JsonObject entry)=>Text(entry["network"])=="solana"&&Text(entry["state"]) is not ("finalized" or "failed");
        bool IsNativeSolanaSubmission(JsonObject entry)=>Text(entry["network"])=="solana"&&
            (Text(entry["symbol"])=="SOL"||Text(entry["symbol"]).Length==0&&records.TryGetValue(Text(entry["vault_id"]),out var wallet)
                &&AssetOf(wallet) is {Network:"solana",Symbol:"SOL",Contract:null});
        bool NeedsSolanaDetails(JsonObject entry)=>IsNativeSolanaSubmission(entry)
            &&Text(entry["state"])=="finalized"&&entry["solana_receipt"]==null;
        bool NeedsTronStatus(JsonObject entry)=>Text(entry["network"])=="tron"&&Text(entry["state"]) is not ("solidified_success" or "solidified_failed");
        async Task ReconcileSubmissions(string network,Func<JsonObject,bool> needsLookup,CancellationToken token)
        {
            if(!providers.TryGetValue(network,out var provider)||provider.ProviderId=="disabled")return;
            using var budget=CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(TimeSpan.FromMinutes(2));
            var targets=localEntries.Where(pair=>needsLookup(pair.Value))
                .OrderBy(pair=>submissionChecked.GetValueOrDefault(pair.Key))
                .ThenBy(pair=>NeedsSolanaDetails(pair.Value)&&Text(pair.Value["amount"]) is ("" or "—")?0:1).ToArray();
            foreach(var (key, previous) in targets)
            {
                string id=Text(previous["id"]),vaultId=Text(previous["vault_id"]),txid=Text(previous["txid"]);
                if(id.Length==0||!records.ContainsKey(vaultId))continue;
                try
                {
                    submissionChecked[key]=++submissionCheckSequence;
                    string endpoint=provider.ResolveEndpoint();
                    var request=new Dictionary<string,object?>{["action"]="refresh_transfer",["id"]=id,["_read_network"]=network,
                        ["endpoint"]=endpoint,["include_receipt"]=network=="solana",["tron_api_key"]=provider.TronHeader?provider.ApiKey:null};
                    var result=source==null
                        ?await balanceQueue.Read(network,endpoint,()=>Read(request,budget.Token),budget.Token,retryRateLimit:false)
                        :await Read(request,budget.Token);
                    if(!Current()||budget.IsCancellationRequested)return;
                    if(result["entry"] is JsonObject entry&&Text(entry["id"])==id&&Text(entry["vault_id"])==vaultId&&Text(entry["txid"])==txid)
                    {
                        localEntries[key]=entry;
                        AddJournal(entry);
                    }
                }
                catch(OperationCanceledException)when(budget.IsCancellationRequested&&!token.IsCancellationRequested){return;}
                catch(CoreOperationException error) when(ActivityError.IsProviderFailure(error.Code)){break;}
                catch(CoreOperationException){}
                catch(TimeoutException){break;}
            }
            if(network!="solana")return;
            // A node may expose an address history even when an individual
            // archived lookup is unavailable. Follow that history independently
            // of the UI filter and preserve the cursor between refreshes.
            var missing=localEntries.Values.Where(e=>(NeedsSolanaStatus(e)||NeedsSolanaDetails(e))&&IsNativeSolanaSubmission(e)).ToArray();
            if(missing.Length==0){solanaHistoryProgress.Clear();return;}
            var signatures=missing.Select(e=>Text(e["txid"])).ToHashSet(StringComparer.Ordinal);
            long oldest=missing.Min(e=>e["created_unix"]?.GetValue<long>()??0);
            foreach(var (vaultId,file) in records.Where(p=>Network(p.Value)=="solana"&&AssetOf(p.Value).Symbol=="SOL").ToArray())
            {
                string? cursor=solanaHistoryProgress.TryGetValue(vaultId,out var previousCursor)
                    ?previousCursor:cursors.GetValueOrDefault(vaultId);
                var visited=new HashSet<string>();
                for(int pages=0;pages<4&&cursor!=null&&visited.Add(cursor);pages++)
                {
                    if(!Current()||budget.IsCancellationRequested)return;
                    try
                    {
                        var data=await ReadHistoryForKey(vaultId,file,provider,cursor,TimeSpan.Zero,budget.Token,source);
                        if(!Current()||budget.IsCancellationRequested)return;
                        var entries=data["entries"]!.AsArray().OfType<JsonObject>().ToArray();
                        foreach(var entry in entries.Where(e=>signatures.Contains(Text(e["txid"]))))
                            Add(vaultId,entry,Text(data["scope"]));
                        cursor=data["next"]?.GetValue<string>();
                        if(oldest>0&&entries.Any(e=>e["time"]?.GetValue<long>() is long time&&time>0&&time<oldest))
                            cursor=null;
                        solanaHistoryProgress[vaultId]=cursor;
                    }
                    catch(OperationCanceledException)when(budget.IsCancellationRequested&&!token.IsCancellationRequested){return;}
                    catch(Exception error) when(error is not (OperationCanceledException or OutOfMemoryException)){break;}
                }
            }
        }
        string[] VisibleIssues()=>issues.Where(k=>historyFilter==null||k.Key=="journal"||k.Key==historyFilter).Select(k=>Describe(k.Key)+"\n"+k.Value).ToArray();
        bool InScope(string id) => historyFilter == null || historyFilter == id;
        bool CanPage(string id) => !blockedPaging.Contains(id) && cursors.GetValueOrDefault(id) is { Length: > 0 };
        (string Caption,int KeyCount,bool SolanaMissing) HistoryAvailability()
        {
            var missingSolana=filtered.Cast<HistoryRow>().Where(row=>row.State==SolanaHistoryUnavailable).Select(row=>row.VaultId).ToHashSet();
            int affected=issues.Keys.Where(id=>id!="journal").Concat(limitedKeys).Concat(missingSolana).Where(InScope).Distinct().Count();
            string caption=affected switch
            {
                0=>issues.ContainsKey("journal")?"Saved submission values unavailable":"",
                1=>"1 key history unavailable",
                _=>$"{affected} key histories unavailable"
            };
            return (caption,affected,missingSolana.Count>0);
        }
        void Summary(){
            string currency=FluentTheme.FiatCurrency;var visible=filtered.Cast<HistoryRow>().ToArray();var warnings=VisibleIssues();var known=visible.Where(r=>r.FiatCents!=null&&!r.State.Contains("failed",StringComparison.OrdinalIgnoreCase)).ToArray();
            view.Progress.Text=$"{visible.Length} transactions"+(loading?$" · {completed}/{expected} histories checked":pagingMessage==null?"":" · "+pagingMessage);
            view.Total.Text=known.Length==0?"":"Total "+PriceQuotes.Money(known.Aggregate(BigInteger.Zero,(sum,r)=>sum+r.FiatCents!.Value),currency);view.Total.Visibility=known.Length==0?Visibility.Collapsed:Visibility.Visible;
            view.Total.ToolTip=$"{known.Length} of {visible.Length} rows have a recorded {currency} value. Non-failed transaction volume, not a balance or net cash flow. Missing historical quotes are never replaced with today's price.";
            var availability=HistoryAvailability();
            view.Issues.IsEnabled=availability.Caption.Length>0;
            view.Issues.Header=availability.Caption;
            ContextMenuService.SetIsEnabled(view.Progress,view.Issues.IsEnabled);
            System.Windows.Automation.AutomationProperties.SetName(view.Issues,"Explain " + availability.Caption);
            view.Empty.Visibility=!loading&&visible.Length==0?Visibility.Visible:Visibility.Collapsed;
            view.Empty.Text=availability.KeyCount>0?availability.Caption+". Right-click the transaction count for details.":"No transactions in the loaded range.";
            bool more = cursors.Keys.Any(id => InScope(id) && CanPage(id));
            bool blocked = blockedPaging.Any(InScope);
            view.Older.Visibility = firstLoad || loading || journalLoaded || cursors.Count > 0 || blocked ? Visibility.Visible : Visibility.Collapsed;
            view.Older.Content = loading && pagingOlder ? "Loading…" : more ? "Load older" : blocked ? "Check RPC" : "No older pages";
            view.Older.IsEnabled = !loading && more;
            view.Older.ToolTip = blocked ? string.Join("\n\n", warnings) : more ? "Request the next available history page." : "No earlier page was offered for these keys.";
            view.LoadingText.Text=$"Loading transactions… {completed}/{expected}";view.FitColumns();
        }
        refreshHistorySummary=()=>{filtered.Refresh();Summary();};
        view.Issues.Click+=async(_,_)=>
        {
            var availability=HistoryAvailability();
            if(availability.Caption.Length==0)return;
            var details=VisibleIssues();
            if(availability.SolanaMissing)
            {
                if(await ShowConfirmationPrompt(availability.Caption,string.Join("\n\n",details.Prepend(SolanaHistoryHint)),"Open Networks & providers")&&Current())
                    NavigateTo("providers",providerNetwork:"solana");
            }
            else if (blockedPaging.FirstOrDefault(InScope) is {} blockedKey && records.TryGetValue(blockedKey, out var blockedRecord))
            {
                if (await ShowConfirmationPrompt(availability.Caption, string.Join("\n\n", details) +
                    "\n\nCheck the selected RPC provider or API key. After changing it, return to Transactions and select Refresh.", "Open Networks & providers") && Current())
                    NavigateTo("providers", providerNetwork:Network(blockedRecord));
            }
            else await ShowErrorPrompt(availability.Caption,string.Join("\n\n",details)+"\n\nOther loaded rows remain available. Check the named network in Settings → Network providers, then select Refresh. A history error does not mean funds are missing.");
        };
        async Task<JsonObject> Read(Dictionary<string,object?> request,CancellationToken token){using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);deadline.CancelAfter(TimeSpan.FromSeconds(45));try{return await read(request,deadline.Token);}catch(OperationCanceledException)when(!token.IsCancellationRequested){throw new TimeoutException("The provider did not finish this history request within 45 seconds. Check its availability or try another provider.");}}
        async Task Load(bool append,bool resume=false){
            if(!Current()||loading||historyPaused)return;
            if(append&&!cursors.Keys.Any(id=>InScope(id)&&CanPage(id)))return;
            loading=true;pagingOlder=append;historyNeedsResume=false;activeLoad=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);var token=activeLoad.Token;view.SetLoading(false);view.Refresh.IsEnabled=view.Older.IsEnabled=false;
            pagingMessage=null;int startingVisible=filtered.Cast<HistoryRow>().Count();
            var files=records.Where(k=>resume?!loadedKeys.Contains(k.Key):firstLoad||InScope(k.Key)).Where(k=>!append||CanPage(k.Key)).ToArray();expected=files.Length;completed=0;firstLoad=false;Summary();
            try{
                async Task Journal(){
                    if(resume&&journalLoaded)return;
                    try{var local=await Read(new(){["action"]="transfer_history"},token);if(!Current()||token.IsCancellationRequested)return;localEntries.Clear();solanaReceipts.Clear();issues.Remove("journal");foreach(var entry in local["entries"]!.AsArray().OfType<JsonObject>())localEntries.TryAdd(Key(Text(entry["vault_id"]),Text(entry["txid"])),entry);journalLoaded=true;foreach(var entry in localEntries.Values)AddJournal(entry);Summary();}
                    catch(OperationCanceledException){throw;}catch(Exception e)when(e is not OutOfMemoryException){if(Current())issues["journal"]="Saved submission values could not be read. "+UserFacingFailure(e.Message);}
                }
                // Each source is serialized by the shared coordinator. Different
                // networks and the local journal can complete independently.
                var reads=files.Select(async pair=>{
                    string id=pair.Key,network=Network(pair.Value);
                    var provider=providers.GetValueOrDefault(network);
                    try{
                        if(network!="monero"&&(provider==null||provider.ProviderId=="disabled"))throw new InvalidOperationException("No history provider is configured. Choose a provider for this network in Settings → Network providers.");
                        var requestedCursor=append?cursors.GetValueOrDefault(id):null;
                        var data=await ReadHistoryForKey(id,pair.Value,provider,requestedCursor,TimeSpan.Zero,token,source);
                        if(!Current()||token.IsCancellationRequested)return;var entries=data["entries"]!.AsArray().OfType<JsonObject>().ToArray();
                        if(!append)foreach(var row in rows.Where(r=>r.Key.StartsWith(id+":")).ToArray())rows.Remove(row);
                        foreach(var entry in entries)Add(id,entry,Text(data["scope"]));foreach(var local in localEntries.Values.Where(e=>Text(e["vault_id"])==id))Add(id,local,journalSource,true);issues.Remove(id);cursors[id]=data["next"]?.GetValue<string>();loadedKeys.Add(id);
                        bool limited = data["history_limited"]?.GetValue<bool>() == true;
                        bool repeated = requestedCursor != null && requestedCursor == cursors[id];
                        if (limited || repeated)
                        {
                            blockedPaging.Add(id);cursors[id]=null;limitedKeys.Add(id);
                            issues[id]=limited?ActivityError.FromCode("EVM_HISTORY_LIMITED","rpc").Fix:
                                "The provider returned the same page cursor. Select a provider with older history in Networks & providers.";
                        }
                        else { blockedPaging.Remove(id);limitedKeys.Remove(id); }
                        if (source == null)
                            ObserveHistoryWarning(id, network, provider, limited ? ActivityError.FromCode("EVM_HISTORY_LIMITED", "rpc") : null);
                    }catch(OperationCanceledException){throw;}
                    catch(Exception e)when(e is not OutOfMemoryException)
                    {
                        if(!Current()||token.IsCancellationRequested)return;
                        loadedKeys.Add(id);
                        var error=e is CoreOperationException coreError?ActivityError.FromCode(coreError.Code,"rpc")
                            :ActivityError.FromCode(e is TimeoutException?"HISTORY_READ_TIMEOUT":network=="tron"?"TRON_HISTORY_UNAVAILABLE":"KEY_HISTORY_UNAVAILABLE","rpc");
                        if(network=="tron"&&error.Code=="RPC_UNAVAILABLE")error=ActivityError.FromCode("TRON_HISTORY_UNAVAILABLE","rpc");
                        if (network is ("ethereum" or "base" or "arbitrum") && IsHistoryLimitation(error.Code))
                        {
                            error = ActivityError.FromCode("EVM_HISTORY_LIMITED", "rpc");
                            limitedKeys.Add(id);
                        }
                        else limitedKeys.Remove(id);
                        if(error.Code is "RPC_ACCESS_DENIED" or "EVM_HISTORY_LIMITED")
                        {
                            blockedPaging.Add(id);cursors[id]=null;
                        }
                        issues[id] = error.Message + " " + error.Fix;
                        if (source == null) ObserveHistoryWarning(id, network, provider, error);
                    }
                    finally{if(Current()){completed++;Summary();}}
                });
                await Task.WhenAll(append?reads:reads.Append(Journal()));
                if(!Current())return;
                foreach(var entry in localEntries.Values)AddJournal(entry);
                if(!append)await Task.WhenAll(
                    ReconcileSubmissions("solana",entry=>NeedsSolanaStatus(entry)||NeedsSolanaDetails(entry),token),
                    ReconcileSubmissions("tron",NeedsTronStatus,token));
                if(append)
                {
                    int added=Math.Max(0,filtered.Cast<HistoryRow>().Count()-startingVisible);
                    pagingMessage=added>0?$"+{added} loaded":files.Any(file=>CanPage(file.Key))?
                        "No matches in this page":"No additional transactions";
                }
            }catch(OperationCanceledException){if(Current())historyNeedsResume=true;}
            catch(Exception e)when(e is not OutOfMemoryException){if(Current())issues["journal"]=UserFacingFailure(e.Message);}
            finally{activeLoad?.Dispose();activeLoad=null;loading=pagingOlder=false;view.SetLoading(false);view.Refresh.IsEnabled=true;if(ReferenceEquals(transactionView,view))Summary();if(stopped)lifetime.Dispose();else if(historyNeedsResume&&!historyPaused&&CanReadBackgroundHistory())_ = Load(false,true);}
        }
        view.Direction.SelectionChanged+=(_,_)=>{pagingMessage=null;historyDirection=view.Direction.SelectedItem as string??"All";if(historyDirection!="All")GuideFact("history-filter");filtered.Refresh();Summary();};
        view.Scope.SelectionChanged+=(_,_)=>{pagingMessage=null;historyFilter=view.Scope.SelectedValue as string;if(historyFilter!=null&&historyFilter!="all")GuideFact("history-filter"); if(historyFilter=="all")historyFilter=null;filtered.Refresh();Summary();};
        updateObservedHistory=(id,history)=>
        {
            if (!Current() || history["entries"] is not JsonArray events || !records.TryGetValue(id,out var file)) return;
            var asset=AssetOf(file);
            foreach (var entry in events.OfType<JsonObject>())
                if (StarterGuideContent.ConfirmedTransfer(history,entry,asset.Network,Text(Record(file)["address"]),asset.Symbol,asset.Decimals)!=null)
                    Add(id,entry,Text(history["scope"]));
            Summary();
        };
        resumeHistory=()=>Load(false,true);
        view.Refresh.Click+=async(_,_)=>{historyPaused=false;await Load(false);};view.Older.Click+=async(_,_)=>{historyPaused=false;await Load(true);};
        await Load(false);
    }
}
