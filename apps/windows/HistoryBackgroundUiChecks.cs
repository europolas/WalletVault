using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Windows;
namespace WalletVault;
public partial class MainWindow
{
    private async Task CheckSubmittedSolanaHistory(Action<string> save)
    {
        var sender = records.First(p=>Network(p.Value)=="solana"&&AssetOf(p.Value).Symbol=="SOL");
        const string recipientId = "b8e3a9ac-4a05-497b-890b-b2be610b589f";
        const string recipient = "11111111111111111111111111111111";
        var receiver = sender.Value.DeepClone().AsObject();
        Header(receiver)["vault_id"]=recipientId;
        Record(receiver)["address"]=recipient;
        records.Add(recipientId,receiver);
        var oldProviders=providers;
        var oldFilter=historyFilter;
        var oldDirection=historyDirection;
        long time=DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeSeconds();
        const string endpoint="http://127.0.0.1:1";
        var pending=Enumerable.Range(0,8).ToDictionary(i=>"sol-submission-"+i,i=>new JsonObject{
            ["id"]="sol-submission-"+i,["network"]="solana",["vault_id"]=sender.Key,["txid"]="sol-signature-"+i,
            ["state"]="submitted",["created_unix"]=time-i-1,["amount"]=i<3?"":"0.001",["symbol"]="SOL"});
        long legacyTime=time-36*86400;
        for(int i=0;i<3;i++)
        {
            var entry=pending["sol-submission-"+i];
            entry["state"]="finalized";
            entry["symbol"]="";
            entry["created_unix"]=legacyTime-i-1;
        }
        var checkedIds=new HashSet<string>();
        var pages=new List<string>();
        bool historyAvailable=true;
        Task<JsonObject> Read(Dictionary<string,object?> request,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if((string)request["action"]! == "transfer_history")
                return Task.FromResult(new JsonObject{["entries"]=new JsonArray(pending.Values.Select(e=>e.DeepClone()).ToArray())});
            if((string)request["action"]! == "refresh_transfer")
            {
                var id=(string)request["id"]!;
                if(!historyAvailable||!checkedIds.Add(id)||request["endpoint"] as string!=endpoint||request["include_receipt"] is not true)
                    throw new InvalidOperationException("The saved SOL signature was repeated or checked through the wrong provider.");
                var entry=pending[id];
                entry["state"]="finalized";
                entry["symbol"]="SOL";
                int number=int.Parse(id[^1..]);
                entry["solana_receipt"]=new JsonObject{["recipient"]=recipient,["lamports"]=1_000_000UL,
                    ["block_time"]=(number<3?legacyTime:time)-number};
                if(id=="sol-submission-7")entry.Remove("solana_receipt");
                return Task.FromResult(new JsonObject{["entry"]=entry.DeepClone()});
            }
            string vaultId=(string)request["vault_id"]!;
            var file=records[vaultId];
            var cursor=request["cursor"] as string;
            var response=new JsonObject{["scope"]="Synthetic SOL history",["entries"]=new JsonArray(),
                ["network"]=Network(file),["mainnet_verified"]=true,["address"]=Text(Record(file)["address"]),["symbol"]=AssetOf(file).Symbol};
            if(historyAvailable&&vaultId==sender.Key)
                response["entries"]=new JsonArray(new JsonObject{["txid"]="sol-signature-0",["direction"]="Sent",
                    ["amount"]="—",["state"]="Confirming",["time"]=time-1});
            if(historyAvailable&&vaultId==recipientId)
            {
                pages.Add(cursor??"head");
                response["next"]=cursor switch{null=>"page-2","page-2"=>"page-3",_=>null};
                if(cursor==null)
                    response["entries"]=new JsonArray(new JsonObject{["txid"]="sol-signature-0",["direction"]="Received",
                        ["amount"]="0.002",["state"]="Confirmed",["confirmations"]=1L,["time"]=time+1});
                if(cursor=="page-3")
                    response["entries"]=new JsonArray(new JsonObject{["txid"]="sol-signature-7",["direction"]="Received",
                        ["amount"]="0.001",["state"]="Confirmed",["confirmations"]=1L,["time"]=time-7});
            }
            return Task.FromResult(response);
        }
        try
        {
            providers=records.Values.Select(Network).Distinct().ToDictionary(n=>n,_=>new ProviderConnection{ProviderId="custom",Endpoint=endpoint});
            historyDirection="Received";
            historyFilter=recipientId;
            await ShowHistory(Read);
            if(checkedIds.Count!=8||!pages.SequenceEqual(new[]{"head","page-2","page-3"})||historyRows?.Count!=16||
                historyRows.Any(row=>row.State!="Confirmed"||row.Amount!="0.001")||
                historyRows.Where(row=>row.Txid=="sol-signature-0").Any(row=>row.Timestamp!=legacyTime)||
                historyRows.Where(row=>row.Txid!="sol-signature-7").GroupBy(row=>row.Txid)
                    .Any(pair=>pair.Count()!=2||pair.Select(row=>row.Timestamp).Distinct().Count()!=1))
                throw new InvalidOperationException("Legacy finalized SOL submissions, same-day submissions, or paired receipts were left out of reconciliation.");
            transactionView!.Direction.SelectedItem="All";
            transactionView.Scope.SelectedValue="all";
            await Dispatcher.InvokeAsync(UpdateLayout,System.Windows.Threading.DispatcherPriority.ContextIdle);
            save("sol-confirmed-pairs");
            pending["sol-submission-7"]["solana_receipt"]=new JsonObject{["recipient"]=recipient,["lamports"]=1_000_000UL,["block_time"]=time-7};
            historyAvailable=false;
            checkedIds.Clear();
            await ShowHistory(Read);
            if(checkedIds.Count!=0||historyRows?.Count!=16||historyRows.Any(row=>row.State!="Confirmed"||row.Amount!="0.001")||
                historyRows.GroupBy(row=>row.Txid).Any(pair=>pair.Count()!=2||pair.Select(row=>row.Timestamp).Distinct().Count()!=1))
                throw new InvalidOperationException("Persisted SOL receipts and states did not survive reloading the saved journal.");
        }
        finally
        {
            ResetHistory();records.Remove(recipientId);providers=oldProviders;historyFilter=oldFilter;historyDirection=oldDirection;Navigate("wallets");
        }
    }

    private async Task CheckSolanaHistoryAvailability(Action<string> save)
    {
        if(!testing)throw new InvalidOperationException("Isolated UI mode required.");
        var oldProviders=providers;
        var oldFilter=historyFilter;
        var oldDirection=historyDirection;
        string id=records.First(p=>Network(p.Value)=="solana").Key;
        string endpoint="http://127.0.0.1:1";
        const string archiveState="provider_history_unavailable";
        string state="not_found_or_pending";
        string statusOnRefresh=archiveState;
        int checks=0;
        var timestamp=DateTimeOffset.UtcNow.AddDays(-14).ToUnixTimeSeconds();
        JsonObject Entry()=>new(){["id"]="synthetic-submission",["vault_id"]=id,["txid"]=new string('A',88),
            ["state"]=state,["network"]="solana",["created_unix"]=timestamp,["amount"]="1",["symbol"]="SOL"};
        Task<JsonObject> Read(Dictionary<string,object?> request,CancellationToken _)
        {
            string? action=request["action"] as string;
            if(action=="transfer_history")return Task.FromResult(new JsonObject{["entries"]=new JsonArray(Entry())});
            if(action=="refresh_transfer")
            {
                if(request["endpoint"] as string!=endpoint)
                    throw new InvalidOperationException("Older SOL lookup escaped the configured provider.");
                checks++;
                state=statusOnRefresh;
                return Task.FromResult(new JsonObject{["entry"]=Entry()});
            }
            string vaultId=(string)request["vault_id"]!;
            var file=records[vaultId];
            return Task.FromResult(new JsonObject{["network"]=Network(file),["mainnet_verified"]=true,["address"]=Text(Record(file)["address"]),
                ["symbol"]=AssetOf(file).Symbol,["scope"]="Synthetic older SOL history",["entries"]=new JsonArray()});
        }
        try
        {
            providers=records.Values.Select(Network).Distinct().ToDictionary(n=>n,_=>new ProviderConnection{ProviderId="custom",Endpoint=endpoint});
            historyFilter=id;historyDirection="All";
            await ShowHistory(Read);
            if(checks!=1||historyRows?.Single().State!=SolanaHistoryUnavailable||transactionView?.Issues.Header as string!="1 key history unavailable")
                throw new InvalidOperationException("Old SOL history with two null RPC results was displayed as pending or had no provider help.");
            save("ui-wpf-solana-provider-history-unavailable.png");
            statusOnRefresh="finalized";
            await ShowHistory(Read);
            if(checks!=2||historyRows?.Single().State!="Confirmed"||transactionView?.Issues.IsEnabled!=false)
                throw new InvalidOperationException("A previous SOL history gap could not be refreshed into confirmed status.");
        }
        finally{ResetHistory();providers=oldProviders;historyFilter=oldFilter;historyDirection=oldDirection;Navigate("wallets");}
    }

    private async Task CheckSubmittedTronHistory()
    {
        string id=records.First(p=>Network(p.Value)=="tron").Key;
        var oldProviders=providers;
        var oldFilter=historyFilter;
        var oldDirection=historyDirection;
        var entry=new JsonObject{
            ["id"]="saved-tron-submission",["network"]="tron",["vault_id"]=id,["txid"]=new string('a',64),
            ["state"]="submitted",["created_unix"]=DateTimeOffset.UtcNow.ToUnixTimeSeconds(),["amount"]="1",["symbol"]="TRX"};
        int checks=0;
        Task<JsonObject> Read(Dictionary<string,object?> request,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            switch(request["action"])
            {
                case "transfer_history":
                    return Task.FromResult(new JsonObject{["entries"]=new JsonArray(entry.DeepClone())});
                case "refresh_transfer":
                    if(request["id"] as string!="saved-tron-submission"||request["tron_api_key"] as string!="synthetic-grid-key"
                       ||request["include_receipt"] is not false)
                        throw new InvalidOperationException("TRON journal refresh did not use the selected provider credentials.");
                    checks++;
                    entry["state"]="solidified_success";
                    return Task.FromResult(new JsonObject{["entry"]=entry.DeepClone()});
                default:
                    throw new CoreOperationException("RPC_UNAVAILABLE","Synthetic address history unavailable.");
            }
        }
        try
        {
            providers=new(){["tron"]=new(){ProviderId="trongrid",Endpoint="https://api.trongrid.io",ApiKey="synthetic-grid-key",TronHeader=true}};
            historyDirection="All";historyFilter=id;
            await ShowHistory(Read);
            if(checks!=1||historyRows?.Single().State!="Confirmed")
                throw new InvalidOperationException("TRON submission did not reconcile independently of address history.");
            await ShowHistory(Read);
            if(checks!=1||historyRows?.Single().State!="Confirmed")
                throw new InvalidOperationException("Reopening history lost the saved solidified TRON status.");
        }
        finally{ResetHistory();providers=oldProviders;historyFilter=oldFilter;historyDirection=oldDirection;Navigate("wallets");}
    }

    private async Task CheckHistoryBackground0342(Action<string> save)
    {
        if(!testing)throw new InvalidOperationException("Isolated UI mode required.");
        var oldProviders=providers;bool oldNotify=FluentTheme.NotifyTransactions,oldClose=FluentTheme.CloseToTray;var oldEvidence=notificationEvidence;string? oldNotificationScope=notificationScope,oldFilter=historyFilter;long oldEpoch=storageEpoch;
        bool oldBusy=busy,oldStorageBusy=storageBusy,oldOffline=offlineSigning,oldSessionPause=sessionReadPaused,oldPowerPause=powerReadPaused,oldLocked=sftpLocked;var oldPrivacy=PrivacyOverlay.Visibility;
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var solEntered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var calls=new Dictionary<string,int>();
        string sol=records.First(p=>Network(p.Value)=="solana").Key,eth=records.First(p=>Network(p.Value)=="ethereum").Key;
        async Task Until(Func<bool> ready){var time=Stopwatch.StartNew();while(!ready()){if(time.Elapsed>TimeSpan.FromSeconds(8))throw new InvalidOperationException("Background-history progress check timed out.");await Task.Delay(20);}}
        async Task<JsonObject> Read(Dictionary<string,object?> request,CancellationToken token){
            if(request["action"]?.ToString()=="transfer_history")return new(){["entries"]=new JsonArray()};
            string id=(string)request["vault_id"]!;calls[id]=calls.GetValueOrDefault(id)+1;
            if(id==sol&&calls[id]==1){solEntered.TrySetResult();await release.Task;}
            var asset=AssetOf(records[id]);return new(){["network"]=Network(records[id]),["mainnet_verified"]=true,["address"]=Text(Record(records[id])["address"]),["symbol"]=asset.Symbol,["scope"]="Synthetic startup history",["entries"]=new JsonArray(new JsonObject{["txid"]="startup-"+id,["direction"]="Received",["amount"]="1",["symbol"]=asset.Symbol,["state"]="Confirmed",["confirmations"]=1L,["time"]=DateTimeOffset.UtcNow.ToUnixTimeSeconds()})};
        }
        try{
            ResetHistory();historyFilter=null;providers=records.Values.Select(Network).Distinct().ToDictionary(n=>n,_=>new ProviderConnection{ProviderId="custom",Endpoint="http://127.0.0.1:1"});
            Navigate("wallets");var wallet=ContentHost.Content;var background=StartBackgroundHistory(Read);await solEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));await Until(()=>historyRows?.Any(r=>r.Key.StartsWith(eth+":"))==true);
            if(!ReferenceEquals(ContentHost.Content,wallet)||busy||!NavigationPane.IsEnabled||background.IsCompleted)throw new InvalidOperationException("Startup history replaced or blocked Wallets while SOL was pending.");
            var cached=transactionView!;Navigate("history");await navigationTask.WaitAsync(TimeSpan.FromSeconds(2));UpdateLayout();
            if(!ReferenceEquals(ContentHost.Content,cached)||!cached.Rows.IsEnabled||cached.Loading.IsVisible||cached.Rows.Items.Count==0||calls[sol]!=1)throw new InvalidOperationException("Transactions did not immediately show progressive cached rows.");
            save("ui-wpf-history-background-progress.png");Navigate("wallets");Navigate("history");await navigationTask;if(!ReferenceEquals(transactionView,cached)||calls[sol]!=1)throw new InvalidOperationException("Navigation restarted an active background history.");
            FluentTheme.SetBackgroundOptions(oldClose,true,false);notificationEvidence=new();notificationScope=GuideScope;var polling=PollTransactionNotifications(Read,_=>{});await Until(()=>notificationPolling);
            if(calls[sol]!=1)throw new InvalidOperationException("Notifications duplicated startup SOL history.");
            PauseBackgroundHistory();notificationCancellation?.Cancel();release.TrySetResult();await Task.WhenAll(background,polling).WaitAsync(TimeSpan.FromSeconds(5));
            if(historyRows?.Any(r=>r.Key.StartsWith(sol+":"))==true||historyRows?.Any(r=>r.Key.StartsWith(eth+":"))!=true)throw new InvalidOperationException("A paused late history replaced completed cache or published its stale result.");
            await StartBackgroundHistory(Read);if(calls[sol]!=2||calls[eth]!=1||historyRows?.Any(r=>r.Key.StartsWith(sol+":"))!=true)throw new InvalidOperationException("History resume repeated completed networks or lost the cancelled source.");
            await PollTransactionNotifications(Read,_=>{});if(calls.Any(p=>p.Value!=(p.Key==sol?2:1))||calls[eth]!=1)throw new InvalidOperationException("Notification polling did not reuse fresh head reads.");
            // An OS unlock without optional app lock keeps the page visible.
            // Its new epoch must attach the rebuilt cache to that same page.
            var beforeResume=transactionView;sessionReadPaused=true;storageEpoch++;PauseBackgroundHistory();
            int beforePaused=calls.Values.Sum();await StartBackgroundHistory(Read);
            if(calls.Values.Sum()!=beforePaused)throw new InvalidOperationException("A session lock resumed public history.");
            sessionReadPaused=false;await StartBackgroundHistory(Read);UpdateLayout();
            if(ReferenceEquals(transactionView,beforeResume)||!ReferenceEquals(ContentHost.Content,transactionView)||transactionView?.Rows.Items.Count==0)throw new InvalidOperationException("OS unlock left visible Transactions attached to its cleared old cache.");
            var beforeProvider=transactionView;providers["solana"]=new ProviderConnection{ProviderId="custom",Endpoint="http://127.0.0.1:2"};ResetHistory();await StartBackgroundHistory(Read);UpdateLayout();
            if(ReferenceEquals(transactionView,beforeProvider)||!ReferenceEquals(ContentHost.Content,transactionView)||transactionView?.Rows.Items.Count==0)throw new InvalidOperationException("Provider change left visible Transactions attached to an old cache.");
            foreach(var guard in new (string Name,Action<bool> Set)[]{("protected operation",value=>busy=value),("storage change",value=>storageBusy=value),("offline signing",value=>offlineSigning=value),("session lock",value=>sessionReadPaused=value),("power suspend",value=>powerReadPaused=value),("profile lock",value=>sftpLocked=value)}){
                ResetHistory();guard.Set(true);int before=calls.Values.Sum();try{await StartBackgroundHistory(Read);if(calls.Values.Sum()!=before||transactionView!=null)throw new InvalidOperationException("Background history bypassed "+guard.Name+".");}finally{guard.Set(false);}
            }
            ResetHistory();PrivacyOverlay.Visibility=Visibility.Visible;int beforePrivacy=calls.Values.Sum();await StartBackgroundHistory(Read);
            if(calls.Values.Sum()!=beforePrivacy||transactionView!=null)throw new InvalidOperationException("Privacy unlock overlay permitted background history.");
            PrivacyOverlay.Visibility=oldPrivacy;await StartBackgroundHistory(Read);UpdateLayout();
            if(!ReferenceEquals(ContentHost.Content,transactionView)||transactionView?.Rows.Items.Count==0)throw new InvalidOperationException("Deferred histories did not return to the current Transactions page.");
            save("ui-wpf-history-background-resumed.png");
        }finally{release.TrySetResult();notificationCancellation?.Cancel();ResetHistory();providers=oldProviders;storageEpoch=oldEpoch;historyFilter=oldFilter;notificationEvidence=oldEvidence;notificationScope=oldNotificationScope;busy=oldBusy;storageBusy=oldStorageBusy;offlineSigning=oldOffline;sessionReadPaused=oldSessionPause;powerReadPaused=oldPowerPause;sftpLocked=oldLocked;PrivacyOverlay.Visibility=oldPrivacy;FluentTheme.SetBackgroundOptions(oldClose,oldNotify,false);Navigate("wallets");}
    }
}
