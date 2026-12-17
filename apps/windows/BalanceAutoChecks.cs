using System.Windows.Threading;
namespace WalletVault;
public partial class MainWindow
{
    private readonly DispatcherTimer balanceAutoTimer=new(){Interval=TimeSpan.FromSeconds(15)};
    private TimeSpan BalanceAgeLimit=>TimeSpan.FromMinutes((ProviderSettingsStore.AutoCheckMinutes==0?20:ProviderSettingsStore.AutoCheckMinutes));
    private void InitializeBalanceAutoChecks()
    {
        balanceAutoTimer.Tick+=(_,_)=>CheckDueBalances(DateTimeOffset.UtcNow);
        if(!testing)balanceAutoTimer.Start();
        Closed+=(_,_)=>balanceAutoTimer.Stop();
    }
    private void CheckDueBalances(DateTimeOffset now,Func<string,Task>? readForTest=null)
    {
        if(readForTest!=null&&!testing)throw new InvalidOperationException("Synthetic auto-checks require test mode.");
        if(offlineSigning||PrivacyOverlay.Visibility==System.Windows.Visibility.Visible)return;
        if(!sftpLocked&&!busy&&!storageBusy&&System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable()){foreach(string id in offlinePausedBalances.ToArray()){offlinePausedBalances.Remove(id);_=(readForTest??RefreshKey)(id);}}
        int minutes=ProviderSettingsStore.AutoCheckMinutes;
        if(minutes==0||sftpLocked||busy||storageBusy||!System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable())return;
        foreach(string id in records.Keys.ToArray()){
            if(userPausedBalances.Contains(id))continue;
            if(!providers.TryGetValue(Network(records[id]),out var provider)||provider.ProviderId=="disabled")continue;
            if(balanceJobs.TryGetValue(id,out var job)&&job.Running)continue;
            if(balanceAttempts.TryGetValue(id,out var attempted)&&now-attempted<TimeSpan.FromMinutes(minutes))continue;
            _=(readForTest??RefreshKey)(id);
        }
    }
}
