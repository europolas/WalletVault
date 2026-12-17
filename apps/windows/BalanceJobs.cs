using System.Text.Json.Nodes;
namespace WalletVault;
public partial class MainWindow
{
    // Session-owned reads: navigation detaches observers, never the scan itself.
    private sealed class BalanceJob
    {
        internal readonly CancellationTokenSource Cancel=new();
        internal Task Task=Task.CompletedTask;
        internal JsonObject? Result;
        internal string? Error;
        internal long Saved,Chain,Height,NodeHeight,NodeTarget;
        internal bool WaitingForNode;
        internal bool Running=true;
    }
    private readonly Dictionary<string,BalanceJob> balanceJobs=[];
    private readonly Dictionary<string,DateTimeOffset> balanceAttempts=[];
    private readonly HashSet<string> userPausedBalances=[];
    private event Action<string>? BalanceChanged;
    private void CancelBalanceJobs(){foreach(var job in balanceJobs.Values.ToArray())if(job.Running)job.Cancel.Cancel();}
    private void NotifyBalance(string id)
    {
        if(dashboard is {} view&&ReferenceEquals(ContentHost.Content,view)) {
            if(records.TryGetValue(id,out var file)&&view.Records.Items.OfType<WalletRow>().FirstOrDefault(r=>r.Id==id) is {} row){row.Balance=BalanceDisplay(file);row.FiatBalance=FiatBalanceOf(file);}
            if(selectedId==id)FillInspector();UpdateWalletTotals();
            if(balanceJobs.TryGetValue(id,out var job)&&job.Error!=null)Status.Text=job.Error;
        }
        BalanceChanged?.Invoke(id);
    }
    private BalanceJob StartBalance(string id,ProviderConnection provider,Func<CancellationToken,Action<JsonObject>,Task<JsonObject>>? readForTest=null)
    {
        if(readForTest!=null&&!testing)throw new InvalidOperationException("Synthetic scan source is unavailable.");
        if(balanceJobs.TryGetValue(id,out var existing)&&existing.Running&&!existing.Cancel.IsCancellationRequested){
            if(existing.WaitingForNode){balances[id]=existing.NodeTarget>existing.NodeHeight?$"Syncing node {existing.NodeHeight}/{existing.NodeTarget}":"Syncing node — waiting for Monero peers";NotifyBalance(id);}
            else if(existing.Chain>0&&existing.Result?["balance_complete"]?.GetValue<bool>()!=true){balances[id]=$"Scanning {existing.Height}/{existing.Chain}";NotifyBalance(id);}
            return existing;
        }
        if(existing?.Error is {} previousError&&Status.Text==previousError)Status.Text="";
        userPausedBalances.Remove(id);
        var job=new BalanceJob{WaitingForNode=existing?.WaitingForNode==true,NodeHeight=existing?.NodeHeight??0,NodeTarget=existing?.NodeTarget??0};balanceJobs[id]=job;balanceAttempts[id]=DateTimeOffset.UtcNow;
        if(job.WaitingForNode){balances[id]=job.NodeTarget>job.NodeHeight?$"Syncing node {job.NodeHeight}/{job.NodeTarget}":"Syncing node — waiting for Monero peers";NotifyBalance(id);}
        job.Task=ExecuteBalance(id,provider,job,readForTest);return job;
    }
    private async Task ExecuteBalance(string id,ProviderConnection provider,BalanceJob job,Func<CancellationToken,Action<JsonObject>,Task<JsonObject>>? readForTest)
    {
        long epoch=storageEpoch;var token=job.Cancel.Token;
        bool Current()=>storageEpoch==epoch&&!sftpLocked&&records.ContainsKey(id)&&balanceJobs.TryGetValue(id,out var current)&&ReferenceEquals(current,job);
        bool monero=records.TryGetValue(id,out var file)&&Network(file)=="monero";
        void Live(JsonObject message){
            if(!Current())return;
            if(Text(message["event"])=="monero_node_sync"){
                long height=message["height"]?.GetValue<long>()??0,target=message["target_height"]?.GetValue<long>()??0;
                job.WaitingForNode=true;job.NodeHeight=height;job.NodeTarget=target;
                balances[id]=target>height?$"Syncing node {height}/{target}":"Syncing node — waiting for Monero peers";balanceTimes.Remove(id);NotifyBalance(id);return;
            }
            if(Text(message["event"])!="monero_scan_progress")return;
            job.WaitingForNode=false;
            job.Saved=message["saved_height"]?.GetValue<long>()??job.Saved;job.Chain=message["chain_height"]?.GetValue<long>()??job.Chain;job.Height=message["scan_height"]?.GetValue<long>()??job.Saved;
            balances[id]=$"{(Text(message["phase"])=="headers"?"Syncing headers":"Scanning")} {job.Height}/{job.Chain}";balanceTimes.Remove(id);NotifyBalance(id);
        }
        try {
            do {
                token.ThrowIfCancellationRequested();if(!Current())return;
                var data=readForTest!=null?await readForTest(token,Live):await balanceQueue.Read(Network(records[id]),provider.ResolveEndpoint(),()=>ReadCore(new(){["action"]="balance",["vault_id"]=id,["endpoint"]=provider.ResolveEndpoint(),["tron_api_key"]=provider.TronHeader?provider.ApiKey:null},token,monero?Live:null,background:true),token);
                token.ThrowIfCancellationRequested();if(!Current())return;job.Result=data;
                if(monero&&data["balance_complete"]?.GetValue<bool>()!=true){
                    job.Saved=job.Height=data["scan_height"]?.GetValue<long>()??job.Saved;job.Chain=data["chain_height"]?.GetValue<long>()??job.Chain;
                    bool approval=data["needs_view_initialization"]?.GetValue<bool>()==true||data["scan_complete"]?.GetValue<bool>()==true;
                    balances[id]=approval?"Approval needed":$"Scanning {job.Height}/{job.Chain}";balanceTimes.Remove(id);NotifyBalance(id);
                    if(approval)break;
                    await Task.Delay(100,token);continue;
                }
                balances[id]=Text(data["amount"])+" "+AssetOf(records[id]).Symbol;balanceTimes[id]=DateTimeOffset.UtcNow;
                NotifyBalance(id);break;
            }while(Current());
            if(Current()&&!testing){await prices.Get(AssetOf(records[id]),token);if(Current())NotifyBalance(id);}
        }catch(OperationCanceledException){
            if(Current()&&monero&&job.Result?["balance_complete"]?.GetValue<bool>()!=true){balances[id]=job.WaitingForNode&&!userPausedBalances.Contains(id)?job.NodeTarget>job.NodeHeight?$"Syncing node {job.NodeHeight}/{job.NodeTarget}":"Syncing node — waiting for Monero peers":job.Chain>0?$"Scan paused {job.Saved}/{job.Chain}":"Scan paused";balanceTimes.Remove(id);}
        }catch(Exception e)when(e is not OutOfMemoryException){
            job.Error=UserFacingFailure(e.Message);
            if(Current()&&!balanceTimes.ContainsKey(id))balances[id]=monero&&job.Chain>0?$"Scan paused {job.Saved}/{job.Chain}":"Unavailable";
        }finally{job.Running=false;if(Current())NotifyBalance(id);job.Cancel.Dispose();}
    }
    private Task RefreshNetworkBalances(string network)=>Task.WhenAll(records.Where(k=>Network(k.Value)==network).Select(k=>RefreshKey(k.Key)));
    private Task RefreshKey(string id)=>records.TryGetValue(id,out var file)&&providers.TryGetValue(Network(file),out var provider)&&provider.ProviderId!="disabled"?StartBalance(id,provider).Task:Task.CompletedTask;
    private string[] InvalidateAfterPayment(string sender, string recipient)
    {
        ResetHistory();
        if (!records.TryGetValue(sender, out var source)) return [];
        string network = Network(source);
        var comparison = network is "ethereum" or "base" or "arbitrum" ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var affected = records.Where(pair => Network(pair.Value) == network &&
            (pair.Key == sender || recipient.Length != 0 && Text(Record(pair.Value)["address"]).Equals(recipient, comparison)))
            .Select(pair => pair.Key).ToArray();
        foreach (string id in affected)
        {
            if (balanceJobs.TryGetValue(id, out var inFlight) && inFlight.Running && !inFlight.Cancel.IsCancellationRequested)
                inFlight.Cancel.Cancel();
            balanceTimes.Remove(id);
            balanceAttempts.Remove(id);
            NotifyBalance(id);
        }
        return affected;
    }

    private void RefreshAfterPayment(string[] affected, long epoch)
    {
        if (epoch != storageEpoch || sftpLocked) return;
        foreach (string id in affected) _ = RefreshSubmittedBalance(id, epoch);
        if (page == "history") _ = ShowHistory();
        else _ = StartBackgroundHistory();
    }

    private async Task RefreshSubmittedBalance(string id, long epoch)
    {
        // A node may accept a broadcast before its balance endpoint reflects it.
        // Recheck the affected address during the next few confirmation windows.
        if (paymentBalanceRefreshes.TryGetValue(id, out var previous)) previous.Cancel();
        using var lifetime = new CancellationTokenSource();
        paymentBalanceRefreshes[id] = lifetime;
        try
        {
            foreach (int delaySeconds in new[] { 0, 4, 12, 24 })
            {
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), lifetime.Token);
                if (epoch != storageEpoch || sftpLocked || !records.TryGetValue(id, out var record)) return;
                await RefreshKey(id).WaitAsync(lifetime.Token);
                if (Network(record) == "monero") return;
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (paymentBalanceRefreshes.GetValueOrDefault(id) == lifetime) paymentBalanceRefreshes.Remove(id);
        }
    }

    private readonly Dictionary<string, CancellationTokenSource> paymentBalanceRefreshes = [];
    private async Task ResumeMoneroBalances()
    {
        if(testing||busy||storageBusy||sftpLocked||offlineSigning||PrivacyOverlay.Visibility==System.Windows.Visibility.Visible)return;
        long epoch=storageEpoch;
        foreach(string id in records.Where(p=>Network(p.Value)=="monero").Select(p=>p.Key).ToArray())
        {
            if(userPausedBalances.Contains(id)||!balanceJobs.TryGetValue(id,out var previous))continue;
            if(previous.Cancel.IsCancellationRequested)await previous.Task;
            if(epoch!=storageEpoch||busy||storageBusy||sftpLocked||offlineSigning)return;
            if(previous.Running||previous.Result?["balance_complete"]?.GetValue<bool>()==true)continue;
            if(providers.TryGetValue("monero",out var provider)&&provider.ProviderId!="disabled")StartBalance(id,provider);
        }
    }
}
