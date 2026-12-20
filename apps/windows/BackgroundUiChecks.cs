using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
namespace WalletVault;
public partial class MainWindow
{
    private async Task CheckTransactionNotificationDelivery()
    {
        string previousRoot=CoreClient.DataRoot;
        var oldProviders=providers;
        var oldEvidence=notificationEvidence;
        var oldScope=notificationScope;
        var oldHub=activityHub;
        bool oldSuppression=notificationSuppressionReported;
        bool oldClose=FluentTheme.CloseToTray,oldNotify=FluentTheme.NotifyTransactions;
        string tron=records.First(p=>Network(p.Value)=="tron").Key,sol=records.First(p=>Network(p.Value)=="solana").Key;
        int revision=0,attempts=0;
        string? nativeTag=null;
        var nativeDelivery=NotificationDelivery.Unavailable;
        using var native=new TransactionToast(Dispatcher,()=>{},test:true);
        Task Layout()=>Dispatcher.InvokeAsync(UpdateLayout,System.Windows.Threading.DispatcherPriority.ContextIdle).Task;
        Task<JsonObject> Read(Dictionary<string,object?> request,CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            string id=(string)request["vault_id"]!;
            var file=records[id];var asset=AssetOf(file);
            var entries=new JsonArray();
            if((id==tron&&revision>=1)||(id==sol&&revision>=2))
                entries.Add(new JsonObject{["txid"]=id==tron?new string('a',64):new string('1',63)+"2",
                    ["amount"]="0.001",["symbol"]=asset.Symbol,["state"]="Confirmed",["direction"]="Received",
                    ["time"]=DateTimeOffset.UtcNow.ToUnixTimeSeconds(),["confirmations"]=1L});
            if(id==tron&&revision>=3)
                entries.Add(new JsonObject{["txid"]=new string('b',64),["amount"]="0.002",["symbol"]=asset.Symbol,
                    ["state"]="Confirmed",["direction"]="Received",["time"]=DateTimeOffset.UtcNow.ToUnixTimeSeconds(),["confirmations"]=1L});
            if(id==tron)
                foreach(int batch in Enumerable.Range(4,Math.Max(0,revision-3)))
                    entries.Add(new JsonObject{["txid"]=new string(batch==4?'c':'d',64),["amount"]="0.003",["symbol"]=asset.Symbol,
                        ["state"]="Confirmed",["direction"]="Received",["time"]=DateTimeOffset.UtcNow.ToUnixTimeSeconds(),["confirmations"]=1L});
            return Task.FromResult(new JsonObject{["network"]=asset.Network,["mainnet_verified"]=true,["symbol"]=asset.Symbol,
                ["address"]=Text(Record(file)["address"]),["entries"]=entries});
        }
        async Task<NotificationDelivery> Track(string tag,string title,string message,CancellationToken cancel)
        {
            attempts++;
            if(!title.Contains("Payment received")||message.Contains(Text(Record(records[revision==2?sol:tron])["address"])))
                throw new InvalidOperationException("Notification content was missing or exposed a full address.");
            if(revision==1)return NotificationDelivery.Unavailable;
            if(revision>=4)return NotificationDelivery.Suppressed;
            nativeTag=tag;
            nativeDelivery=await DeliverTransactionNotification(tag,title,message,cancel,native);
            return nativeDelivery;
        }
        int ActivityCount()=>activityHub!.Items.Count(item=>item.Action=="transaction_received");
        try
        {
            CoreClient.DataRoot=Path.Combine(fixtureRoot!,"notification-delivery");
            Directory.CreateDirectory(CoreClient.DataRoot);
            notificationSuppressionReported=false;
            string journal=Path.Combine(CoreClient.DataRoot,"activity");
            activityHub=new ActivityHub(journal);
            AttachActivityReferences();
            await LoadActivityReferences();
            int FailedDeliveryCount()=>activityHub!.Logs.Count(l=>l.Code=="WINDOWS_NOTIFICATION_NOT_DELIVERED");
            if(TransactionToast.DeliveryForSetting(Windows.UI.Notifications.NotificationSetting.DisabledByManifest)!=NotificationDelivery.Unavailable||
                TransactionToast.DeliveryForSetting(Windows.UI.Notifications.NotificationSetting.DisabledForApplication)!=NotificationDelivery.Suppressed||
                TransactionToast.DeliveryForSetting(Windows.UI.Notifications.NotificationSetting.DisabledForUser)!=NotificationDelivery.Suppressed||
                TransactionToast.DeliveryForSetting(Windows.UI.Notifications.NotificationSetting.DisabledByGroupPolicy)!=NotificationDelivery.Suppressed)
                throw new InvalidOperationException("Fallback eligibility overrides user settings or ignores a registration failure.");
            int trayCalls=0;
            Task<bool> Tray(bool shown){trayCalls++;return Task.FromResult(shown);}
            if(await TryTrayNotification(NotificationDelivery.Suppressed,()=>Tray(false))!=NotificationDelivery.Suppressed||
                await TryTrayNotification(NotificationDelivery.Shown,()=>Tray(true))!=NotificationDelivery.Shown||
                trayCalls!=0||
                await TryTrayNotification(NotificationDelivery.Unavailable,()=>Tray(false))!=NotificationDelivery.Unavailable||
                await TryTrayNotification(NotificationDelivery.Unavailable,()=>Tray(true))!=NotificationDelivery.Shown||trayCalls!=2)
                throw new InvalidOperationException("Unexpected notification route or tray delivery result.");
            providers=new(){["tron"]=new(){ProviderId="custom",Endpoint="http://127.0.0.1:1"},
                ["solana"]=new(){ProviderId="custom",Endpoint="http://127.0.0.1:1"}};
            notificationScope=null;
            FluentTheme.SetBackgroundOptions(true,true,false);
            ConfigureBackgroundFeatures();
            int before=ActivityCount();
            await PollTransactionNotifications(Read,deliverForTest:Track);
            if(attempts!=0||ActivityCount()!=before)throw new InvalidOperationException("Baseline emitted an incoming notification.");
            revision=1;historyReadCache.Clear();
            await PollTransactionNotifications(Read,deliverForTest:Track);
            if(attempts!=1||ActivityCount()!=before+1||notificationEvidence.Seen.Count!=1||FailedDeliveryCount()!=1)
                throw new InvalidOperationException("A failed Windows delivery did not preserve the payment and log one warning.");
            await SaveActivityReferences();
            await activityHub!.FlushAsync();
            activityHub.Dispose();
            activityHub=new ActivityHub(journal);
            if(activityHub.Items.Any(item=>item.Payment!=null))
                throw new InvalidOperationException("The plain Activity journal contains personal payment details.");
            AttachActivityReferences();
            await LoadActivityReferences();
            if(activityHub.Items.Single(item=>item.Action=="transaction_received").Payment is not
                {Amount:"0.001",Network:"Tron",Confirmations:1})
                throw new InvalidOperationException("The incoming payment did not survive reloading its encrypted profile.");
            notificationScope=null;
            notificationSuppressionReported=false;
            for(int poll=0;poll<3;poll++)await PollTransactionNotifications(Read,deliverForTest:Track);
            if(attempts!=1||ActivityCount()!=before+1||notificationEvidence.Seen.Count!=1||FailedDeliveryCount()!=1)
                throw new InvalidOperationException("Repeated checks after reload duplicated the payment or retried a failed banner.");
            Close();await Layout();
            if(IsVisible||!hiddenInTray)throw new InvalidOperationException("WalletVault did not hide to tray.");
            revision=2;historyReadCache.Clear();
            int priorBanners=systemTray!.NativeBannerShown;
            await PollTransactionNotifications(Read,deliverForTest:Track);
            if(IsVisible||attempts!=2||ActivityCount()!=before+2||nativeTag==null)
                throw new InvalidOperationException("Incoming SOL was not delivered through the hidden application.");
            if(notificationEvidence.Seen.Count!=2)throw new InvalidOperationException("The hidden application did not acknowledge the incoming transaction.");
            bool accepted=nativeDelivery==NotificationDelivery.Shown;
            bool stored=false;
            if(accepted)
            {
                for(int attempt=0;attempt<15&&!stored;attempt++)
                {
                    await Task.Delay(200);
                    try{stored=native.IsInNotificationCenter(nativeTag);}catch(System.Runtime.InteropServices.COMException){}
                }
            }
            double? remainingHours = stored ? (native.NotificationExpiryForTest(nativeTag) - DateTimeOffset.UtcNow)?.TotalHours : null;
            if (stored && remainingHours is not (>71 and <=72))
                throw new InvalidOperationException("The delivered toast did not retain the three-day expiration.");
            FluentTheme.SetBackgroundOptions(true,false,false);
            revision=3;historyReadCache.Clear();
            await PollTransactionNotifications(Read,deliverForTest:Track);
            if(attempts!=2||ActivityCount()!=before+3||!activityHub!.Logs.Any(log=>log.Code=="TRANSACTION_RECEIVED"&&log.Source=="transactions")||
                !activityHub.Items.Any(item=>item.Payment is {Amount:"0.002",Network:"Tron"})||
                activityHub.ExportRedacted().Contains(Text(Record(records[tron])["address"])))
                throw new InvalidOperationException("Incoming Activity and safe Log must work with Windows notifications off.");
            FluentTheme.SetBackgroundOptions(true,true,false);
            int bannersBeforeSuppression=systemTray!.NativeBannerShown;
            for(revision=4;revision<=5;revision++)
            {
                historyReadCache.Clear();
                await PollTransactionNotifications(Read,deliverForTest:Track);
            }
            if(attempts!=4||ActivityCount()!=before+5||FailedDeliveryCount()!=1||
                activityHub!.Items.Count(item=>item.Error?.Code=="WINDOWS_NOTIFICATION_SUPPRESSED")!=1||
                systemTray!.NativeBannerShown!=bannersBeforeSuppression)
                throw new InvalidOperationException("Suppressed Windows alerts retried, delivered a tray alert or omitted the Activity warning.");
            var oldArchiveAt=lastArchiveAt;
            try{await CheckActivityReferenceLimits();}
            finally{lastArchiveAt=oldArchiveAt;}
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory,"disclosure-notification-delivery.json"),
                JsonSerializer.Serialize(new{tray_hidden=true,activity_entries=5,activity_with_toasts_off=true,transaction_log=true,suppression_warnings=1,
                    suppressed_toasts_skip_tray=true,reference_retention_verified=true,
                    failed_delivery_attempts=1,failed_delivery_warnings=FailedDeliveryCount(),activity_persistence_verified=true,duplicate_activity=false,native_api_accepted=accepted,
                    tray_banners_shown=systemTray!.NativeBannerShown-priorBanners,notification_center_contains_toast=stored,
                    expiry_hours_remaining=remainingHours,windows_setting=native.Setting?.ToString(),native_error=native.TestFailure}));
            RequestTrayOpen();await Layout();
        }
        finally
        {
            notificationCancellation?.Cancel();
            notificationSuppressionReported=oldSuppression;
            if(activityHub!=oldHub){await SaveActivityReferences();activityHub?.Dispose();activityHub=oldHub;}
            CoreClient.DataRoot=previousRoot;providers=oldProviders;notificationEvidence=oldEvidence;notificationScope=oldScope;
            FluentTheme.SetBackgroundOptions(oldClose,oldNotify,false);ConfigureBackgroundFeatures();
            if(!IsVisible)OpenFromTray();
            historyReadCache.Clear();
        }
    }

    private async Task CheckActivityReferenceLimits()
    {
        var hub=activityHub!;
        var payment=hub.Items.First(item=>item.Payment!=null);
        var saved=new SavedActivityReference(payment.Id,payment.Reference!.Kind,payment.Reference.Value,payment.Payment);
        string path=Path.Combine(CoreClient.DataRoot,ActivityReferenceFile);
        var stale=Enumerable.Range(0,501).Select(_=>saved with {Id=Guid.NewGuid()}).Append(saved).ToArray();
        File.WriteAllBytes(path,ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(stale),null,DataProtectionScope.CurrentUser));
        payment.Reference=null;payment.Payment=null;
        await activityReferenceGate.WaitAsync();
        Task load=LoadActivityReferences();
        bool blocked=!load.IsCompleted;
        activityReferenceGate.Release();
        await load;
        if(!blocked||payment.Payment!=saved.Payment)
            throw new InvalidOperationException("A legacy profile with over 500 references lost its active payment or bypassed the storage gate.");
        payment.Reference=null;payment.Payment=null;
        await activityReferenceGate.WaitAsync();
        Task staleLoad=LoadActivityReferences();
        activityReferenceGeneration++;
        activityReferenceGate.Release();
        await staleLoad;
        if(payment.Payment!=null)throw new InvalidOperationException("An obsolete load restored personal details after the profile changed.");
        await LoadActivityReferences();

        var desktop=Path.Combine(CoreClient.DataRoot,"desktop");
        var recent=hub.Items.First(item=>item.Id==saved.Id);
        bool notifiedOnUi=false;
        recent.PropertyChanged+=(_,_)=>notifiedOnUi=Dispatcher.CheckAccess();
        await Task.Run(()=>hub.SetReference(recent.Id,ActivityReference.Rehydrate(saved.Kind,saved.Value),saved.Payment,persist:false));
        await Dispatcher.InvokeAsync(()=>{},System.Windows.Threading.DispatcherPriority.ContextIdle);
        if(!notifiedOnUi)throw new InvalidOperationException("Payment metadata did not update on the UI dispatcher.");

        // Put valid, long file references ahead of the historical payment.
        // Their escaped JSON exceeds the byte limit before the item limit.
        string longName=Path.Combine(desktop,new string('ž',3400));
        for(int i=0;i<80;i++)
        {
            var item=new ActivityItem(Guid.NewGuid(),"backup_full","Backup",DateTimeOffset.UtcNow){Reference=ActivityReference.FromFilePath(longName)};
            hub.Items.Insert(0,item);
        }
        var newest=hub.Items[0];
        var backupDate=DateTimeOffset.UtcNow.AddMinutes(-1);
        lastArchiveAt=backupDate;
        await SaveActivityReferences();
        await SaveActivityReferences();
        var bytes=ProtectedData.Unprotect(File.ReadAllBytes(path),null,DataProtectionScope.CurrentUser);
        try
        {
            var snapshot=JsonSerializer.Deserialize<SavedActivityProfile>(bytes)!;
            if(bytes.Length>ActivityReferenceBudget||snapshot.References.Length is <=0 or >=80||
                snapshot.References[0]?.Id!=newest.Id||snapshot.LastBackup!=backupDate||
                hub.Items.Count(item=>item.Error?.Code=="ACTIVITY_REFERENCES_LIMIT")!=1)
                throw new InvalidOperationException("Oversized Activity details did not retain the newest fitting entries and a single warning.");
        }
        finally{CryptographicOperations.ZeroMemory(bytes);}
    }

    [System.Runtime.InteropServices.DllImport("user32.dll",EntryPoint="ShowWindow")]
    private static extern bool ShowTrayWindowForQa(IntPtr handle,int command);
    private async Task CheckBackground0339(Action<string> save){
        bool oldClose=FluentTheme.CloseToTray,oldNotify=FluentTheme.NotifyTransactions;string oldMode=FluentTheme.Mode;string root=CoreClient.DataRoot;var previousProviders=providers;var previousScope=notificationScope;var previousEvidence=notificationEvidence;
        string sandbox=Path.Combine(fixtureRoot!,"notifications0339");Directory.CreateDirectory(sandbox);
        try{
            FluentTheme.SetBackgroundOptions(false,false,false);Navigate("settings");UpdateLayout();
            CheckBox Choice(string name)=>Descendants(ContentHost).OfType<CheckBox>().Single(c=>AutomationProperties.GetName(c)==name);
            if(Choice("Close to system tray").IsChecked==true||Choice("Notify about new transactions").IsChecked==true)throw new InvalidOperationException("Background options are not opt-in.");
            Choice("Close to system tray").IsChecked=true;Choice("Notify about new transactions").IsChecked=true;await Dispatcher.InvokeAsync(()=>UpdateLayout());
            if(systemTray?.Visible!=true||!transactionNotificationTimer.IsEnabled||transactionNotificationTimer.Interval!=TimeSpan.FromMinutes(2))throw new InvalidOperationException("Native tray / periodic notifications did not start.");
            using(var snapshot=JsonDocument.Parse(AppearanceSnapshot()))if(!snapshot.RootElement.GetProperty("close_to_tray").GetBoolean()||!snapshot.RootElement.GetProperty("notify_transactions").GetBoolean())throw new InvalidOperationException("Background preferences missing from profile persistence.");
            foreach(bool dark in new[]{false,true}){FluentTheme.SetMode(this,dark?"dark":"light",false);Navigate("settings");UpdateLayout();save("ui-wpf-settings-background-"+(dark?"dark":"light")+".png");}
            string monero=records.First(k=>Network(k.Value)=="monero").Key;balanceJobs.TryGetValue(monero,out var previousJob);var backgroundJob=new BalanceJob();balanceJobs[monero]=backgroundJob;
            try{
                var handle=new System.Windows.Interop.WindowInteropHelper(this).Handle;
                foreach(var destination in new[]{"wallets","settings"}){
                    Navigate(destination);UpdateLayout();
                    var before=ContentHost.Content;
                    for(int attempt=0;attempt<3;attempt++){
                        Close();await Dispatcher.InvokeAsync(()=>{},System.Windows.Threading.DispatcherPriority.ContextIdle);
                        if(IsVisible||trayExit||backgroundJob.Cancel.IsCancellationRequested||!backgroundJob.Running)throw new InvalidOperationException("Close did not hide to tray while preserving background scan.");
                        if(attempt==1)ShowTrayWindowForQa(handle,4); // Explorer showing the HWND without updating WPF.
                        else RequestTrayOpen();
                        await Dispatcher.InvokeAsync(()=>UpdateLayout(),System.Windows.Threading.DispatcherPriority.ContextIdle);
                        if(!IsVisible||!NavigationPane.IsEnabled||!ContentHost.IsVisible||ContentHost.ActualHeight<=0||!ReferenceEquals(ContentHost.Content,before)
                            ||new System.Windows.Interop.WindowInteropHelper(this).Handle!=handle)
                            throw new InvalidOperationException("Tray restore did not return the existing interactive content and HWND.");
                    }
                    save("ui-wpf-qa0346-tray-"+destination+".png");
                }
            }
            finally{if(previousJob!=null)balanceJobs[monero]=previousJob;else balanceJobs.Remove(monero);backgroundJob.Cancel.Dispose();}

            var asset=NativeAsset("ethereum");string address=Text(Record(records.First(k=>Network(k.Value)=="ethereum").Value)["address"]);long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            JsonObject Entry(string id,string state="Confirmed",string amount="1",string direction="Received")=>new(){["txid"]=id,["state"]=state,["confirmations"]=state=="Confirmed"?1L:0L,["amount"]=amount,["symbol"]="ETH",["direction"]=direction,["time"]=now};
            JsonObject History(params JsonObject[] entries)=>new(){["mainnet_verified"]=true,["network"]="ethereum",["address"]=address,["symbol"]="ETH",["entries"]=new JsonArray(entries.Select(e=>(JsonNode)e).ToArray())};
            var evidence=new NotificationEvidence();string first="0x"+new string('a',64),second="0x"+new string('b',64);
            if(ObserveNotifications(evidence,asset,address,History(Entry(first)),now)!=0)throw new InvalidOperationException("Existing history generated an alert.");
            if(ObserveNotifications(evidence,asset,address,History(Entry(first),Entry(second,"Pending")),now)!=0)throw new InvalidOperationException("Pending transaction generated a confirmed alert.");
            if(ObserveNotifications(evidence,asset,address,History(Entry(first),Entry(second)),now)!=1||ObserveNotifications(evidence,asset,address,History(Entry(second)),now)!=0)throw new InvalidOperationException("New confirmation missing or duplicate notification emitted.");
            evidence=JsonSerializer.Deserialize<NotificationEvidence>(JsonSerializer.Serialize(evidence))!;if(ObserveNotifications(evidence,asset,address,History(Entry(second)),now)!=0)throw new InvalidOperationException("Restart replayed notifications.");
            if(ObserveNotifications(evidence,asset,address,History(Entry("0x"+new string('B',64))),now)!=0)throw new InvalidOperationException("Hex transaction ID casing replayed a notification.");
            if(ObserveNotifications(evidence,asset,address,History(Entry("0x"+new string('e',64),direction:"Sent")),now)!=1)throw new InvalidOperationException("New outgoing confirmation was not recognized.");
            var untimed=Entry("0x"+new string('f',64));untimed["time"]=0L;if(ObserveNotifications(evidence,asset,address,History(untimed),now)!=1)throw new InvalidOperationException("A newly observed confirmed token transfer without an RPC timestamp was ignored.");
            var wrong=History(Entry("0x"+new string('c',64)));wrong["mainnet_verified"]=false;if(ObserveNotifications(evidence,asset,address,wrong,now)!=0||ObserveNotifications(evidence,asset,address,History(Entry("0x"+new string('d',64),amount:"0")),now)!=0)throw new InvalidOperationException("Unverified / zero-value result generated a notification.");
            var uninitialized=new NotificationEvidence();ObserveNotifications(uninitialized,asset,address,wrong,now);if(uninitialized.Initialized.Count!=0||ObserveNotifications(uninitialized,asset,address,History(Entry(first)),now)!=0)throw new InvalidOperationException("Unverified history consumed the notification baseline.");
            if(ObserveNotifications(evidence,asset,address,History(Entry(first)),now,"new-provider")!=0||ObserveNotifications(evidence,asset,address,History(Entry(second)),now,"new-provider")!=1)throw new InvalidOperationException("A changed history source replayed old transactions or lost later confirmations.");
            CoreClient.DataRoot=sandbox;notificationScope=null;providers=new(){["ethereum"]=new ProviderConnection{ProviderId="custom",Endpoint="http://127.0.0.1:1"}};int calls=0,alerts=0;var entered=new TaskCompletionSource();var release=new TaskCompletionSource();
            async Task<JsonObject> Hold(Dictionary<string,object?> request,CancellationToken token){calls++;entered.TrySetResult();await release.Task.WaitAsync(token);return new(){["entries"]=new JsonArray()};}
            var poll=PollTransactionNotifications(Hold,n=>alerts+=n);await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));await PollTransactionNotifications(Hold,n=>alerts+=n);Navigate("wallets");if(calls!=1||busy||!NavigationPane.IsEnabled)throw new InvalidOperationException("Notification polling overlaps or blocks navigation.");release.SetResult();await poll;if(alerts!=0)throw new InvalidOperationException("Synthetic empty histories generated alerts.");
            int previousCalls=calls;notificationScope=null;await PollTransactionNotifications(Hold,n=>alerts+=n);if(calls!=previousCalls||alerts!=0)throw new InvalidOperationException("Notification ledger reload did not reuse its fresh shared public-history result.");
            var blocked=new TaskCompletionSource();async Task<JsonObject> Cancelled(Dictionary<string,object?> request,CancellationToken token){blocked.TrySetResult();await Task.Delay(Timeout.Infinite,token);return new();}var cancellable=PollTransactionNotifications(Cancelled,n=>alerts+=n);await blocked.Task.WaitAsync(TimeSpan.FromSeconds(3));CancelReadOperations();await cancellable.WaitAsync(TimeSpan.FromSeconds(3));if(alerts!=0)throw new InvalidOperationException("Cancelled notification read produced an alert.");
            if(!systemTray!.Notify("WalletVault notification test","Synthetic interface check — no funds were moved."))throw new InvalidOperationException("Windows rejected the native notification API.");
            await Task.Delay(1000);File.WriteAllText(Path.Combine(AppContext.BaseDirectory,"ui-native-notification.json"),JsonSerializer.Serialize(new{version="0.4.41-dev",native_api_accepted=true,banner_show_events=systemTray.NativeBannerShown,synthetic=true,real_funds_moved=false,tray_close_and_restore=true,scan_preserved=true,baseline_and_restart_deduplication=true}));save("ui-wpf-tray-restored.png");
            FluentTheme.SetBackgroundOptions(false,false,false);ConfigureBackgroundFeatures();if(systemTray!=null||!transactionNotificationTimer.IsEnabled)throw new InvalidOperationException("Disabling options retained tray UI or stopped background activity.");
        }finally{
            notificationCancellation?.Cancel();CoreClient.DataRoot=root;providers=previousProviders;notificationScope=previousScope;notificationEvidence=previousEvidence;FluentTheme.SetMode(this,oldMode,false);FluentTheme.SetBackgroundOptions(oldClose,oldNotify);ConfigureBackgroundFeatures();if(!IsVisible)OpenFromTray();Navigate("wallets");
        }
    }
}
