using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Threading;
namespace WalletVault;
public partial class MainWindow
{
    private SystemTray? systemTray;
    private TransactionToast? transactionToast;
    private bool trayExit,hiddenInTray,notificationPolling;
    private bool notificationSuppressionReported;
    private readonly DispatcherTimer transactionNotificationTimer=new(){Interval=TimeSpan.FromMinutes(2)};
    private CancellationTokenSource? notificationCancellation;
    private string? notificationScope;
    private sealed class NotificationEvidence {
        public int Version{get;set;}=1;
        public Dictionary<string,long> Initialized{get;set;}=[];
        public List<string> Seen{get;set;}=[];
        public List<string> ActivityRecorded{get;set;}=[];
    }
    private NotificationEvidence notificationEvidence=new();
    private sealed record NewTransaction(string Key,string WalletId,string Wallet,string Network,string Amount,string Symbol,bool Incoming,
        string RowProof,long Timestamp,long Confirmations);
    private const string NotificationFile="transaction-notifications.json";
    private void InitializeBackgroundFeatures(){
        transactionNotificationTimer.Tick+=async(_,_)=>await PollTransactionNotifications();
        SessionEndingCancelEventHandler ending=(_,_)=>trayExit=true;Application.Current.SessionEnding+=ending;
        Closed+=(_,_)=>{Application.Current.SessionEnding-=ending;transactionNotificationTimer.Stop();notificationCancellation?.Cancel();transactionToast?.Dispose();systemTray?.Dispose();};
        if(!testing)ConfigureBackgroundFeatures();
    }
    private bool EnsureSystemTray()
    {
        systemTray??=new SystemTray(this,RequestTrayOpen,RequestApplicationExit,
            ()=>Dispatcher.InvokeAsync(OpenTransactionNotification))
            {NativeShown=()=>{if(hiddenInTray)OpenFromTray();}};
        return systemTray.Visible;
    }
    private void OpenTransactionNotification()
    {
        OpenFromTray();
        if(!busy&&!ActivityLocked)Navigate("history");
    }
    internal void RequestTransactionNotificationOpen()=>Dispatcher.InvokeAsync(OpenTransactionNotification,DispatcherPriority.Loaded);
    internal void RequestTrayOpen()=>Dispatcher.InvokeAsync(OpenFromTray,DispatcherPriority.Loaded);
    private void OpenFromTray()
    {
        if(trayExit||Dispatcher.HasShutdownStarted)return;
        bool restore=hiddenInTray;
        hiddenInTray=false;
        // Explorer may have exposed the HWND without showing its WPF content.
        // Give WPF a hidden native window to show in that case.
        if(restore&&!IsVisible)systemTray?.HideNativeWindowIfVisible();
        if(!IsVisible)Show();
        if(WindowState==WindowState.Minimized)WindowState=WindowState.Normal;
        if(restore)
        {
            if(Content is UIElement root)root.InvalidateMeasure();
            UpdateLayout();
        }
        Activate();
        if(dismissErrorPrompt==null&&activityPanelOpen&&activityPanel?.Preferences.Mode=="popout"&&activityPopout?.IsVisible!=true)PopOutActivityPanel();
        else LayoutActivityPanel();
    }
    private void RequestApplicationExit() => Dispatcher.InvokeAsync(async () =>
    {
        if(trayExit)return;
        trayExit=true;
        if(profileStorageMove is {} move && profileStorageMoveFinished is {} completion)
        {
            move.Cancel();
            await completion.Task;
        }
        Close();
    });
    private bool CloseIntoTray(){
        if(trayExit||!FluentTheme.CloseToTray)return false;
        if(!EnsureSystemTray())return false;
        SaveWindowSize();ClearSecrets();hiddenInTray=true;
        // CloseIntoTray runs inside Closing. Hide after WPF processes its
        // cancellation, and hide the owned window through WPF as well.
        Dispatcher.InvokeAsync(()=>{
            if(!hiddenInTray||trayExit)return;
            activityPopout?.Hide();
            Hide();
        });
        return true;
    }
    private void ConfigureBackgroundFeatures(){
        if(FluentTheme.CloseToTray||FluentTheme.NotifyTransactions)EnsureSystemTray();else{systemTray?.Dispose();systemTray=null;}
        transactionNotificationTimer.Start();
        if(!FluentTheme.NotifyTransactions) transactionToast?.Withdraw();
        if(!testing) _=PollTransactionNotifications();
    }
    private static string NotificationHash(string value)=>Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    // The initial successful page establishes a baseline. Later confirmations
    // are deduplicated by network/address/asset/txid/direction across restarts.
    private static int ObserveNotifications(NotificationEvidence evidence,RecipientAsset asset,string address,JsonObject result,long now,string providerScope=""){
        return ObserveNotifications(evidence,asset,address,result,now,providerScope,"","").Count;
    }
    private static List<NewTransaction> ObserveNotifications(NotificationEvidence evidence,RecipientAsset asset,string address,JsonObject result,long now,string providerScope,string walletId,string wallet){
        // A failed/mismatched history must not establish the first successful
        // baseline. Changing the configured source establishes a new baseline
        // instead of presenting its previously unseen old history as new money.
        if(result["mainnet_verified"] is not JsonValue verified||!verified.TryGetValue<bool>(out bool mainnet)||!mainnet||result["network"] is not JsonValue network||!network.TryGetValue<string>(out string? n)||n!=asset.Network||result["address"] is not JsonValue owner||!owner.TryGetValue<string>(out string? a)||a!=address||result["symbol"] is not JsonValue symbol||!symbol.TryGetValue<string>(out string? s)||s!=asset.Symbol)return [];
        string scope=NotificationHash(asset.Network+"|"+(asset.Network is "ethereum" or "base" or "arbitrum"?address.ToLowerInvariant():address)+"|"+asset.Symbol+"|"+asset.Contract+"|"+providerScope);
        bool baseline=!evidence.Initialized.TryGetValue(scope,out long enabledAt);var seen=evidence.Seen.ToHashSet();
        var fresh=new List<NewTransaction>();
        if(result["entries"] is not JsonArray entries)return fresh;
        foreach(var entry in entries.OfType<JsonObject>()){
            if(StarterGuideContent.ConfirmedTransfer(result,entry,asset.Network,address,asset.Symbol,asset.Decimals)==null)continue;
            string transactionId=Text(entry["txid"]);if(asset.Network!="solana")transactionId=transactionId.ToLowerInvariant();
            string key=NotificationHash(scope+"|"+transactionId+"|"+Text(entry["direction"]));
            if(!seen.Add(key))continue;evidence.Seen.Add(key);
            long stamp=entry["time"] is JsonValue time&&time.TryGetValue<long>(out var unix)?unix:0;
            if(!baseline&&(stamp==0||stamp>=enabledAt&&stamp<=now+300))
                fresh.Add(new(key,walletId,wallet,asset.Network,Text(entry["amount"]),asset.Symbol,Text(entry["direction"])=="Received",
                    PaymentActivityKey(walletId,transactionId),stamp,entry["confirmations"]!.GetValue<long>()));
        }
        if(baseline){evidence.Initialized[scope]=now;while(evidence.Initialized.Count>512)evidence.Initialized.Remove(evidence.Initialized.MinBy(p=>p.Value).Key);}
        if(evidence.Seen.Count>50000)evidence.Seen.RemoveRange(0,evidence.Seen.Count-50000);
        return fresh;
    }
    private async Task PollTransactionNotifications(Func<Dictionary<string,object?>,CancellationToken,Task<JsonObject>>? readForTest=null,Action<int>? notifyForTest=null,Func<string,string,string,CancellationToken,Task<NotificationDelivery>>? deliverForTest=null){
        Dispatcher.VerifyAccess();
        if(readForTest!=null&&!testing)throw new InvalidOperationException("Synthetic notification reads require test mode.");
        // Leave the dispatcher available to reveal the workspace and queue its
        // initial balances before an optional history poll claims a source lane.
        await Dispatcher.Yield(DispatcherPriority.Background);
        if(notificationPolling||busy||storageBusy||ActivityLocked||offlineSigning||sessionReadPaused||powerReadPaused||missingLocalProfile!=null||records.Count==0)return;
        if(!testing&&!System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable())return;
        notificationPolling=true;notificationCancellation?.Dispose();notificationCancellation=new();var token=notificationCancellation.Token;
        long epoch=storageEpoch;string scope=GuideScope;var remote=core.Remote;
        bool Current()=>!token.IsCancellationRequested&&epoch==storageEpoch&&GuideScope==scope&&!ActivityLocked&&!busy&&!storageBusy&&!offlineSigning&&!sessionReadPaused&&!powerReadPaused;
        try{
            if(notificationScope!=scope){
                notificationEvidence=new();byte[]? bytes=null;
                if(remote!=null)bytes=remote.ReadDesktop("desktop/"+NotificationFile);else{string path=Path.Combine(CoreClient.DataRoot,"desktop",NotificationFile);if(File.Exists(path)&&new FileInfo(path).Length<=8*1024*1024){LocalProfileLocationStore.RejectLinks(Path.GetDirectoryName(path)!);bytes=await File.ReadAllBytesAsync(path,token);}}
                if(bytes is {Length:<=8*1024*1024})try{var parsed=await Task.Run(()=>JsonSerializer.Deserialize<NotificationEvidence>(bytes),token);if(parsed is {Version:1,Initialized:not null,Seen:not null,ActivityRecorded:not null}&&parsed.Initialized.Count<=512&&parsed.Seen.Count<=50000&&parsed.ActivityRecorded.Count<=50000&&parsed.Initialized.All(p=>p.Key.Length==64&&p.Key.All(Uri.IsHexDigit)&&p.Value>0&&p.Value<=DateTimeOffset.UtcNow.ToUnixTimeSeconds()+300)&&parsed.Seen.Concat(parsed.ActivityRecorded).All(v=>v is {Length:64}&&v.All(Uri.IsHexDigit)))notificationEvidence=parsed;}catch(JsonException){}
                if(!Current())return;notificationScope=scope;
            }
            var observed=new NotificationEvidence{Version=notificationEvidence.Version,Initialized=new(notificationEvidence.Initialized),
                Seen=[..notificationEvidence.Seen],ActivityRecorded=[..notificationEvidence.ActivityRecorded]};
            var pending=new List<NewTransaction>();
            async Task<(JsonObject Data,string Id,JsonObject Record,string ProviderScope)?> ReadWallet(KeyValuePair<string,JsonObject> pair)
            {
                if(!Current())return null;
                string n=Network(pair.Value);
                if(!providers.TryGetValue(n,out var provider)||provider.ProviderId=="disabled")return null;
                if(n=="monero"&&balanceJobs.TryGetValue(pair.Key,out var scan)&&scan.Running)return null;
                using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);deadline.CancelAfter(TimeSpan.FromSeconds(15));
                try{
                    var data=await ReadHistoryForKey(pair.Key,pair.Value,provider,null,TimeSpan.FromSeconds(30),deadline.Token,readForTest,observeGuide:false);
                    if (Current() && !testing) ObserveTransferValues(pair.Value,data);
                    return (data,pair.Key,pair.Value,provider.ProviderId+"|"+provider.Endpoint);
                }catch(Exception e)when(e is not OutOfMemoryException){return null;}
            }
            foreach(var batch in records.ToArray().Chunk(8))
            {
                var views=await Task.WhenAll(batch.Select(ReadWallet));
                if(!Current())return;
                foreach(var view in views.OfType<(JsonObject Data,string Id,JsonObject Record,string ProviderScope)>())
                {
                    var asset=AssetOf(view.Record);
                    string address=Text(Record(view.Record)["address"]), wallet=WalletNameOf(view.Record)+" / "+RecordNameOf(view.Record);
                    if(address.Length>0)wallet=wallet.Replace(address,"[address]",StringComparison.OrdinalIgnoreCase);
                    var arrivals=await Task.Run(()=>ObserveNotifications(observed,asset,address,view.Data,DateTimeOffset.UtcNow.ToUnixTimeSeconds(),view.ProviderScope,view.Id,wallet),token);
                    if (!Current()) return;
                    if (arrivals.Count>0 && !testing) updateObservedHistory?.Invoke(view.Id,view.Data);
                    pending.AddRange(arrivals);
                }
            }
            if(!Current())return;
            if(pending.Count>0)
            {
                if(notifyForTest!=null)notifyForTest(pending.Count);
                else if(!testing||deliverForTest!=null)
                {
                    var recorded=observed.ActivityRecorded.ToHashSet();
                    foreach(var payment in pending.Where(payment=>payment.Incoming&&recorded.Add(payment.Key)))
                    {
                        if(RecordActivity("transaction_received","TRANSACTION_RECEIVED",ActivityOutcome.Info,"transactions") is not {} id)continue;
                        observed.ActivityRecorded.Add(payment.Key);
                        SetActivityWallet(id,payment.WalletId,new(payment.WalletId,payment.RowProof,payment.Amount,payment.Symbol,
                            NetworkLabel(payment.Network),payment.Timestamp,payment.Confirmations),persist:false);
                    }
                    if(observed.ActivityRecorded.Count>50000)observed.ActivityRecorded.RemoveRange(0,observed.ActivityRecorded.Count-50000);
                }
                else observed.Seen.RemoveAll(pending.Select(payment=>payment.Key).ToHashSet().Contains);
            }
            if(!Current())return;
            if(pending.Count==0 && observed.Initialized.Count==notificationEvidence.Initialized.Count &&
                observed.Seen.SequenceEqual(notificationEvidence.Seen))return;
            if(observed.ActivityRecorded.Count!=notificationEvidence.ActivityRecorded.Count||
                !observed.ActivityRecorded.SequenceEqual(notificationEvidence.ActivityRecorded))
            {
                await SaveActivityReferences();
                if(activityHub is {} hub)await hub.FlushAsync();
            }
            if(!Current())return;
            var output=await Task.Run(()=>JsonSerializer.SerializeToUtf8Bytes(observed),token);if(!Current())return;
            if(remote!=null){if(ReferenceEquals(core.Remote,remote))await remote.WriteDesktopAsync("desktop/"+NotificationFile,output);}
            else{string folder=Path.Combine(CoreClient.DataRoot,"desktop");Directory.CreateDirectory(folder);LocalProfileLocationStore.RejectLinks(folder);string path=Path.Combine(folder,NotificationFile),temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";try{await File.WriteAllBytesAsync(temp,output,token);if(!Current())return;File.Move(temp,path,true);}finally{if(File.Exists(temp))File.Delete(temp);}}
            if(!Current())return;notificationEvidence=observed;
            // Save deduplication before asking Windows to alert. If neither
            // delivery route is available, Activity remains the durable record.
            if(pending.Count>0 && notifyForTest==null && (!testing||deliverForTest!=null) && FluentTheme.NotifyTransactions)
            {
                var first=pending.FirstOrDefault(payment=>payment.Incoming)??pending[0];
                string title=first.Incoming?"WalletVault · Payment received":"WalletVault · Payment confirmed";
                string message=ActivityRedaction.MaskPersonal(first.Wallet)+" · "+NetworkLabel(first.Network)+"\n"+
                    first.Amount+" "+first.Symbol;
                if(pending.Count>1)message+=" · +"+(pending.Count-1)+" more";
                string tag=NotificationHash(string.Join('|',pending.Select(payment=>payment.Key).Order(StringComparer.Ordinal)))[..16];
                var delivery=await (deliverForTest?.Invoke(tag,title,message,token)??DeliverTransactionNotification(tag,title,message,token));
                if(!Current()||!FluentTheme.NotifyTransactions)return;
                if(delivery!=NotificationDelivery.Shown&&!notificationSuppressionReported&&activityHub!=null)
                {
                    notificationSuppressionReported=true;
                    string code=delivery==NotificationDelivery.Suppressed?"WINDOWS_NOTIFICATION_SUPPRESSED":"WINDOWS_NOTIFICATION_NOT_DELIVERED";
                    if(!activityHub.Items.Any(item=>!item.Cleared&&item.Error?.Code==code))
                        RecordActivity("operation",code,ActivityOutcome.Warning,"transactions");
                }
            }
        }catch(Exception e)when(e is not OutOfMemoryException){/* Background failures keep the interface and the existing history available. */}
        finally{notificationPolling=false;}
    }

    private async Task<NotificationDelivery> DeliverTransactionNotification(string tag,string title,string message,CancellationToken cancel,TransactionToast? sender=null)
    {
        if(cancel.IsCancellationRequested||!FluentTheme.NotifyTransactions)return NotificationDelivery.Suppressed;
        sender??=transactionToast??=new(Dispatcher,OpenTransactionNotification);
        var result=await sender.TryShow(tag,title,message,cancel);
        activityHub?.LogCode(result.Delivery switch
        {
            NotificationDelivery.Shown=>"WINDOWS_TOAST_SHOWN",
            NotificationDelivery.Suppressed=>"WINDOWS_TOAST_SUPPRESSED",
            _=>"WINDOWS_TOAST_UNAVAILABLE",
        },"transactions",hresult:result.HResult);
        if(cancel.IsCancellationRequested||!FluentTheme.NotifyTransactions)return NotificationDelivery.Suppressed;
        return await TryTrayNotification(result.Delivery,()=>EnsureSystemTray()?systemTray!.NotifyWhenShown(title,message,cancel):Task.FromResult(false));
    }

    private static async Task<NotificationDelivery> TryTrayNotification(NotificationDelivery delivery,Func<Task<bool>> showTray)
    {
        if(delivery!=NotificationDelivery.Unavailable)return delivery;
        return await showTray()?NotificationDelivery.Shown:delivery;
    }
}
