namespace WalletVault;
// Public balance calls for the same host are paced across every wallet key,
// except Monero: its session-owned scanner retains the pre-0.3.36 read path.
// No fallback host, API key or address is sent anywhere else.
internal sealed class BalanceProviderQueue
{
    private sealed class Lane {internal readonly SemaphoreSlim Gate=new(1,1);internal long Next;}
    private readonly Dictionary<string,Lane> lanes=[];
    internal async Task<T> Read<T>(string network,string endpoint,Func<Task<T>> read,CancellationToken token,bool retryRateLimit=true)
    {
        token.ThrowIfCancellationRequested();
        if(network=="monero")return await read();
        string key=network+":"+new Uri(endpoint).Authority.ToLowerInvariant();
        if(!lanes.TryGetValue(key,out var lane))lanes[key]=lane=new();
        await lane.Gate.WaitAsync(token);
        try {
            for(int attempt=0;;attempt++){
                long wait=lane.Next-Environment.TickCount64;if(wait>0)await Task.Delay(TimeSpan.FromMilliseconds(wait),token);
                try{return await read();}
                catch(Exception e)when(retryRateLimit&&e is not OperationCanceledException&&attempt<3&&(e.Message.Contains("429")||e.Message.Contains("rate limit",StringComparison.OrdinalIgnoreCase))){lane.Next=Environment.TickCount64+(attempt+1)*3000;}
                finally{lane.Next=Math.Max(lane.Next,Environment.TickCount64+(network=="tron"?1300:150));}
            }
        }finally{lane.Gate.Release();}
    }
}
public partial class MainWindow
{
    private readonly BalanceProviderQueue balanceQueue=new();
    private bool startupBalancesStarted;
    private async Task StartupBalances()
    {
        if(testing)return;
        await StartStartupBalanceReads(RefreshKey);
    }
    private async Task StartStartupBalanceReads(Func<string,Task> refresh)
    {
        if(startupBalancesStarted||sftpLocked||core.RemoteRequired&&core.Remote==null)return;
        startupBalancesStarted=true;
        if(!System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable())return;
        // Finish revealing/unlocking the workspace before any scan starts.
        // Never route background reads through Run(), which disables navigation.
        await Task.Yield();
        await Task.WhenAll(records.Keys.Where(id=>!userPausedBalances.Contains(id)).ToArray().Select(refresh));
    }
}
