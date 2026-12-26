using System.Text.Json.Nodes;
namespace WalletVault;
public partial class MainWindow
{
    private readonly SemaphoreSlim coreGate = new(1, 1);
    private readonly HashSet<CancellationTokenSource> readOperations = [];
    private readonly PriceQuotes prices = new();
    private void CancelReadOperations(bool includeBalances=true)
    {
        // Unloaded is not raised if navigation beats the first layout/load.
        if(includeBalances){PauseBackgroundHistory();notificationCancellation?.Cancel();}
        if(includeBalances)CancelBalanceJobs();
        foreach (var request in readOperations.ToArray()) request.Cancel();
    }
    private async Task<JsonObject> ReadCore(Dictionary<string, object?> request, CancellationToken token,Action<JsonObject>? progress=null,bool background=false,bool observeGuide=true)
    {
        if (request["action"]?.ToString() is not ("validate_address" or "list_recipients" or "balance" or "prepare_transfer" or "prepare_offline_transfer" or "inspect_offline_transfer" or "probe_provider" or "address_history" or "transfer_history" or "refresh_transfer")) throw new InvalidOperationException("Only supported read operations are allowed here.");
        if(request["action"]?.ToString()=="balance"&&records.TryGetValue(request.GetValueOrDefault("vault_id")?.ToString()??"",out var file)&&Network(file)=="monero")request["_monero_scan"]=true;
        string action=request["action"]?.ToString()??"";
        bool snapshot=action is "validate_address" or "list_recipients" or "transfer_history" or "address_history" or "probe_provider" or "inspect_offline_transfer" || action=="balance"&&!request.ContainsKey("_monero_scan") || action is "prepare_transfer" or "prepare_offline_transfer"&&records.TryGetValue(request.GetValueOrDefault("vault_id")?.ToString()??"",out var draftRecord)&&Network(draftRecord)!="monero";
        if(snapshot)request["_snapshot_read"]=true;
        request.Remove("_read_network",out var networkHint);
        string readNetwork=records.TryGetValue(request.GetValueOrDefault("vault_id")?.ToString()??"",out var readRecord)?Network(readRecord):request.GetValueOrDefault("network")?.ToString()??networkHint as string??"";
        string endpoint=request.GetValueOrDefault("endpoint")?.ToString()??"";
        if(background&&action!="refresh_transfer"&&readNetwork!="monero"&&ProviderCoolingDown(readNetwork,endpoint))
        {
            token.ThrowIfCancellationRequested();
            throw new CoreOperationException("RPC_UNAVAILABLE","Provider temporarily unavailable. Background reads will retry after the cooldown.");
        }
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        if(!background)readOperations.Add(cancel);
        bool held = false;
        long readEpoch=storageEpoch;
        bool networkRead=action is "balance" or "probe_provider" or "prepare_transfer" or "prepare_offline_transfer" or "address_history" or "refresh_transfer";
        bool trackProviderRead=networkRead&&OtherRpcNetworks.Contains(readNetwork);
        var readKey=(readNetwork,readEpoch);
        if(trackProviderRead)
        {
            providerReadsInProgress[readKey]=providerReadsInProgress.GetValueOrDefault(readKey)+1;
            QueueActivityRefresh();
        }
        bool evmHistory = action == "address_history" && readNetwork is ("ethereum" or "base" or "arbitrum");
        var readClock=System.Diagnostics.Stopwatch.StartNew();
        try {
            if(action=="probe_provider"&&IsManagedMoneroRequest(request)){
                if(testing)throw new InvalidOperationException("A production node probe requires an isolated test.");
                moneroNode??=new MoneroNode();JsonObject info;
                try{info=await moneroNode.Probe(cancel.Token);managedMoneroFailure=null;QueueActivityRefresh();}
                catch(CoreOperationException error) when(IsManagedNodeStartIssue(error.Code)){ObserveManagedMoneroFailure(error);throw;}
                return new(){["reachable"]=true,["network"]="monero",["height"]=info["height"]?.DeepClone(),["synchronized"]=info["synchronized"]?.DeepClone()};
            }
            await EnsureManagedMonero(request,cancel.Token,progress); if(!snapshot){await coreGate.WaitAsync(cancel.Token); held = true;} var result=await core.ExecuteAsync(request, progress:progress,cancellation: cancel.Token);if(!cancel.IsCancellationRequested&&readEpoch==storageEpoch&&action is ("address_history" or "transfer_history"))
            {
                try { ObserveMonitorRead(request,result); }
                catch(Exception ex) when(ex is not OutOfMemoryException){MonitorCheckFailed(request.GetValueOrDefault("vault_id")?.ToString()??"");}
            }
            if(observeGuide)GuideObserveRead(request,result);if(action=="address_history"&&readEpoch==storageEpoch)ObserveActivityFinality(request.GetValueOrDefault("vault_id")?.ToString()??"",result);if(networkRead&&!evmHistory&&readEpoch==storageEpoch&&result["needs_view_initialization"]?.GetValue<bool>()!=true)RecordPublicRead(readNetwork,endpoint,readClock.ElapsedMilliseconds,true);return result; }
        catch(OperationCanceledException){throw;}
        catch(CoreOperationException failure) when(networkRead&&!evmHistory&&ActivityError.IsProviderFailure(failure.Code))
        {
            if(readEpoch==storageEpoch && action=="address_history") MonitorCheckFailed(request.GetValueOrDefault("vault_id")?.ToString()??"");
            if(readEpoch==storageEpoch)RecordPublicRead(readNetwork,endpoint,readClock.ElapsedMilliseconds,false,failure.Code);
            throw;
        }
        catch(Exception) when(readEpoch==storageEpoch && action=="address_history")
        {
            MonitorCheckFailed(request.GetValueOrDefault("vault_id")?.ToString()??"");
            throw;
        }
        finally
        {
            if(trackProviderRead)
            {
                int count=providerReadsInProgress.GetValueOrDefault(readKey);
                if(count<=1)providerReadsInProgress.Remove(readKey);
                else providerReadsInProgress[readKey]=count-1;
                if(readEpoch==storageEpoch)QueueActivityRefresh();
            }
            if (held) coreGate.Release();
            readOperations.Remove(cancel);
            if(core.Remote is {} disconnected&&!disconnected.Connected) await LockSftp();
        }
    }
}
