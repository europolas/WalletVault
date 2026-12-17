using System.Net.NetworkInformation;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Threading;
namespace WalletVault;
public partial class MainWindow
{
    private readonly HistoryReadCache historyReadCache=new();
    private readonly DispatcherTimer historyBackgroundTimer=new(){Interval=TimeSpan.FromSeconds(15)};
    private string? historySourceScope;
    private bool CanReadBackgroundHistory()=>!busy&&!storageBusy&&!sftpLocked&&!offlineSigning&&!sessionReadPaused&&!powerReadPaused&&missingLocalProfile==null&&records.Count>0&&(!core.RemoteRequired||core.Remote!=null)&&PrivacyOverlay.Visibility!=Visibility.Visible;
    private void InitializeHistoryBackground()
    {
        historyBackgroundTimer.Tick+=(_,_)=>{if(!testing)_=StartBackgroundHistory();};
        if(!testing)historyBackgroundTimer.Start();
        Closed+=(_,_)=>{historyBackgroundTimer.Stop();ResetHistory();};
    }
    private string HistorySourceScope()=>NotificationHash(GuideScope+"|"+storageEpoch+"|"+string.Join(";",records.OrderBy(p=>p.Key).Select(p=>p.Key+"|"+Header(p.Value)["revision"]?.ToJsonString()+"|"+Record(p.Value).ToJsonString()+"|"+(providers.TryGetValue(Network(p.Value),out var provider)?provider.ProviderId+"|"+provider.Endpoint+"|"+provider.ApiKey:"disabled"))));
    private async Task StartBackgroundHistory(Func<Dictionary<string,object?>,CancellationToken,Task<JsonObject>>? readForTest=null)
    {
        if(readForTest!=null&&!testing)throw new InvalidOperationException("Synthetic background history requires test mode.");
        if(testing&&readForTest==null)return;
        if(!CanReadBackgroundHistory()||readForTest==null&&!NetworkInterface.GetIsNetworkAvailable())return;
        try{
            await Task.Yield();if(!CanReadBackgroundHistory())return;
            if(historySourceScope!=null&&historySourceScope!=HistorySourceScope())ResetHistory();
            historyPaused=false;
            if(transactionView==null)await ShowHistory(readForTest,preload:page!="history"||ContentHost.Content is not TransactionsView);
            else if(historyNeedsResume&&resumeHistory!=null)await resumeHistory();
        }catch(OperationCanceledException){}
        catch(Exception error)when(error is not OutOfMemoryException){/* Preserve successful rows; background failures are shown per source. */}
    }
    private sealed record HistoryWarning(Guid ActivityId, string Network, string Provider, string Code);
    private readonly Dictionary<string, HistoryWarning> historyWarnings = new(StringComparer.Ordinal);

    private bool HistoryLimited(string network)
    {
        if (!providers.TryGetValue(network, out var current)) return false;
        string identity = HistoryProviderIdentity(current);
        return historyWarnings.Any(item => item.Value.Network == network && IsHistoryLimitation(item.Value.Code)
            && records.ContainsKey(item.Key) && item.Value.Provider == identity);
    }

    private static string HistoryProviderIdentity(ProviderConnection? provider) =>
        provider == null ? "" : NotificationHash(System.Text.Json.JsonSerializer.Serialize(new
        { provider.ProviderId, provider.Endpoint, provider.ApiKey, provider.TronHeader }));

    private static bool IsHistoryLimitation(string code) =>
        code is "EVM_HISTORY_LIMITED" or "RPC_RESPONSE_TOO_LARGE" or "RPC_LOG_RANGE_TOO_LARGE";

    private void ObserveHistoryWarning(string id, string network, ProviderConnection? provider, ActivityError? error)
    {
        if (activityHub is not {} hub) return;
        string identity = HistoryProviderIdentity(provider);
        if (historyWarnings.TryGetValue(id, out var previous))
        {
            if (error?.Code == previous.Code
                && previous.Provider == identity
                && hub.RepeatHistoryNotice(previous.ActivityId)) return;
            hub.ResolveProviderFailure(previous.ActivityId);
            historyWarnings.Remove(id);
        }
        if (error == null) return;
        if (historyWarnings.Count >= 512)
        {
            var oldest = historyWarnings.First();
            hub.ResolveProviderFailure(oldest.Value.ActivityId);
            historyWarnings.Remove(oldest.Key);
        }
        var activity = hub.Start("address_history");
        SetActivityWallet(activity, id, persist:core.Remote==null);
        hub.Finish(activity, IsHistoryLimitation(error.Code) ? ActivityOutcome.Info : ActivityOutcome.Warning, error);
        historyWarnings[id] = new(activity, network, identity, error.Code);
    }
    private async Task<JsonObject> ReadHistoryForKey(string id,JsonObject file,ProviderConnection? selected,string? cursor,TimeSpan maximumAge,CancellationToken token,Func<Dictionary<string,object?>,CancellationToken,Task<JsonObject>>? readForTest=null,bool observeGuide=true)
    {
        var provider=selected?.Copy();string network=Network(file),endpoint=provider?.ResolveEndpoint()??"";
        string source=NotificationHash(GuideScope+"|"+storageEpoch+"|"+network+"|"+provider?.ProviderId+"|"+endpoint+"|"+provider?.ApiKey+"|"+(readForTest==null?"production":RuntimeHelpers.GetHashCode(readForTest.Target??readForTest.Method)+":"+readForTest.Method.MetadataToken));
        string key=source+"|"+id+"|"+Header(file)["revision"]?.ToJsonString()+"|"+Record(file).ToJsonString()+"|"+cursor;
        var request=new Dictionary<string,object?>{["action"]="address_history",["vault_id"]=id,["endpoint"]=endpoint,["tron_api_key"]=provider?.TronHeader==true?provider.ApiKey:null,["cursor"]=cursor};
        try{return await historyReadCache.Read(key,source,maximumAge,jobToken=>readForTest!=null?readForTest(request,jobToken):balanceQueue.Read(network,endpoint,()=>ReadCore(new(request),jobToken,background:true,observeGuide:observeGuide),jobToken,retryRateLimit:false),token,retain:cursor==null);}
        catch(OperationCanceledException)when(!token.IsCancellationRequested&&!historyPaused){throw new TimeoutException("The history source did not finish within three minutes. Completed histories remain available; select Refresh to retry.");}
    }
}
