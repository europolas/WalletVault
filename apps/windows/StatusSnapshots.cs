using System.Collections.ObjectModel;
using System.Windows;
namespace WalletVault;

public partial class MainWindow
{
    private readonly ObservableCollection<StatusSegment> statusSegments=[];
    private readonly Dictionary<string,(long Milliseconds,DateTimeOffset At,bool Ok)> publicReadStatus=[];
    private readonly Dictionary<(string Network,long Epoch),int> providerReadsInProgress=[];
    private static readonly string[] OtherRpcNetworks=["ethereum","base","arbitrum","tron","bitcoin"];
    private DateTimeOffset? lastArchiveAt,lastArchiveCheckAt;
    private bool lastArchiveFailed,lastArchiveCheckFailed;
    private NativeTpmSnapshot? nativeTpm;
    private bool ActivityLocked=>sftpLocked||PrivacyOverlay.Visibility==Visibility.Visible;
    private StatusSegment Segment(string key)=>statusSegments.Single(s=>s.Key==key);
    private void InitializeStatusSnapshots()
    {
        foreach(var item in new[]{("protection","Protection","\uE72E"),("profile","Profile","DRIVE"),("phone","Phone","\uE8EA"),("tpm","TPM","\uE950"),("monero-node","Monero node","\uE968"),("sol-rpc","Solana RPC","\uE753"),("backups","Backups","\uEA35"),("verified","Addresses verified","\uE73E"),("auto-lock","Auto-lock","\uE72E"),("monero-wallet","Monero wallet","\uE8D4"),("other-rpc","EVM / Tron / BTC RPC","\uE753"),("address-protection","Address protection","\uE72E"),("app","App","\uE946")})
            statusSegments.Add(new(item.Item1,item.Item2,item.Item3));
        UpdateStatusSnapshots();
    }
    private static string SafeLocalPath(string path)
    {
        string local=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),home=Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if(local.Length>0&&path.StartsWith(local,StringComparison.OrdinalIgnoreCase))return "%LOCALAPPDATA%"+path[local.Length..];
        if(home.Length>0&&path.StartsWith(home,StringComparison.OrdinalIgnoreCase))return "%USERPROFILE%"+path[home.Length..];
        return path;
    }
    private void UpdateStatusSnapshots()
    {
        if(statusSegments.Count==0)return;
        bool locked=ActivityLocked;string storage=core.RemoteRequired?core.Remote?.Settings.LocalBackupEnabled==true?"SFTP + Local":Ui.Get("StatusBar_Sftp_Short"):Ui.Get("StatusBar_Local_Short");
        MonitorStatus(locked);
        bool storageSaving=ProfileSaveState.State=="saving";
        bool storageError=ProfileSaveState.State=="error"||core.Remote is {Connected:false}||core.Remote?.LocalBackupError!=null||core.RemoteRequired&&!locked&&core.Remote==null;
        string profile=locked?"Locked":storageError?"Storage error":storageSaving?"Saving":storage;
        Segment("profile").Update("Profile "+profile,!locked&&!storageError&&!storageSaving&&core.RemoteRequired?Ui.Get("StatusBar_Sftp_Short"):profile,profile,"Profile, "+profile+(locked?". Unlock to view profile details.":". "+records.Count+" keys. "+(core.RemoteRequired?"Encrypted profile on the configured SFTP server.":SafeLocalPath(CoreClient.DataRoot))),storageError?StatusSeverity.Error:locked?StatusSeverity.Info:storageSaving?StatusSeverity.Running:StatusSeverity.Healthy,null,
            new StatusFact("Storage",storage),new StatusFact("SFTP key exchange",locked?"Hidden until unlock":core.Remote is {} remote ? remote.Settings.AllowsClassicalExchange?"Classical exchange allowed for this server":"Hybrid required":"Not applicable"),new StatusFact("Keys",locked?"Hidden until unlock":records.Count.ToString()),new StatusFact("Location",locked?"Hidden until unlock":core.RemoteRequired?"Encrypted server profile":SafeLocalPath(CoreClient.DataRoot)));
        string mode=FreshProfile?"Not set up":standardProtection?"Standard":"Maximum";
        string approval=FreshProfile?"Choose protection or reconnect an existing profile":standardProtection?"Local second factor":standardSwitchScheduled?StandardSwitchDeadline():"Paired phone";
        Segment("protection").Update(mode+" protection",standardProtection?"Standard":"Max","","Current profile protection: "+mode+". "+approval+".",
            standardProtection?StatusSeverity.Info:StatusSeverity.Healthy,null,new StatusFact("Mode",mode),new StatusFact("Approval",approval));
        string phone=paired?"Phone paired":"Phone not paired";
        if (standardProtection)
            Segment("phone").Update("Standard protection","Standard","","This profile uses a registered local second factor.",StatusSeverity.Healthy,null,
                new StatusFact("Protection mode","Standard"),new StatusFact("Approval","Authenticator app, Windows Hello or security key"));
        else if(paired&&phoneSetupMissing)
            Segment("phone").Update("Re-pair needed","Re-pair needed","","This phone is not paired with this profile. Open Security → Change phone.",StatusSeverity.Warning,null);
        else
        Segment("phone").Update(phone,paired?Ui.Get("StatusBar_Phone_Paired_Short"):Ui.Get("StatusBar_Phone_Unpaired_Short"),"",phone+". "+(busy?"Protected operation in progress.":"Pairing state belongs to the current profile."),paired?StatusSeverity.Healthy:StatusSeverity.Warning,null,
            new StatusFact("Protection mode",standardSwitchScheduled?StandardSwitchDeadline():"Maximum"),new StatusFact("Pairing",paired?Ui.Get("StatusBar_Phone_Paired_Short"):Ui.Get("StatusBar_Phone_Unpaired_Short")),new StatusFact("Connection",FluentTheme.UseUsbFiles?"USB approvals":"QR"),new StatusFact("Phone version","Not reported by the approval channel"));
        string tpm=nativeTpm==null?"TPM checking":!nativeTpm.Tpm2?"TPM unavailable":(tpmShortEnabled||standardProtection)?"TPM ready":"TPM setup needed";
        Segment("tpm").Update(tpm,nativeTpm is {Tpm2:false}?"No TPM":Ui.Get("StatusBar_Tpm_Short"), "",tpm+". Read-only native device discovery; protected operations still validate availability and authorization. No software bypass.",nativeTpm==null?StatusSeverity.Info:!nativeTpm.Tpm2?StatusSeverity.Error:(tpmShortEnabled||standardProtection)?StatusSeverity.Healthy:StatusSeverity.Warning,null,
            new StatusFact("Protection",standardProtection?"Standard ECC TPM configured":tpmShortEnabled?"TPM short approval configured":"Setup required"),new StatusFact("Device",nativeTpm==null?"Checking":nativeTpm.Tpm2?"TPM 2.0 reported":"TPM 2.0 not reported"),new StatusFact("Native result",nativeTpm==null?"Pending":"0x"+nativeTpm.NativeError.ToString("X8")),new StatusFact("Policy","Native TPM 2.0 required"));
        bool customMonero=providers.TryGetValue("monero",out var moneroProvider)&&moneroProvider.ProviderId!="disabled"&&moneroProvider.ResolveEndpoint()!=MoneroNode.Endpoint;
        var nodeJob=balanceJobs.Values.FirstOrDefault(j=>j.WaitingForNode&&j.Running);
        long height=moneroNode?.LastHeight??nodeJob?.NodeHeight??0,target=moneroNode?.LastTarget??nodeJob?.NodeTarget??0;
        bool syncing=!customMonero&&(nodeJob!=null||moneroNode is {Running:true,IsSynchronized:false});
        double? percent=syncing&&target>height?Math.Clamp(100d*height/target,0,99.9):null;
        string node=syncing?percent is {} value?$"Syncing {value:0.0}%":"Starting":moneroNode is {Running:true,IsSynchronized:true}?"Synced":records.Values.Any(f=>Network(f)=="monero")?"Not running":"Not needed";
        var nodeState=syncing?StatusSeverity.Running:moneroNode is {Running:true,IsSynchronized:true}?StatusSeverity.Healthy:StatusSeverity.Info;
        if(moneroStatusDelayed&&moneroNode is {Running:true}&&!customMonero)nodeState=StatusSeverity.Warning;
        if(customMonero){height=target=0;node=publicReadStatus.TryGetValue("monero",out var remoteRead)?remoteRead.Ok?"Remote read OK":"Remote read failed":"Custom node · not checked";nodeState=remoteRead.At!=default?remoteRead.Ok?StatusSeverity.Healthy:StatusSeverity.Error:StatusSeverity.Info;}
        var nodeFailure=customMonero?null:managedMoneroFailure;
        if(nodeFailure!=null)
        {
            syncing=false;percent=null;
            bool waiting=nodeFailure.Code==MoneroNode.StartRequiresAttention;
            node=waiting?MoneroNode.StartNeededStatus:"Start failed";
            nodeState=waiting?StatusSeverity.Warning:StatusSeverity.Error;
        }
        TrackNodeSync(syncing,height,target);
        string nodeShort=percent is {} p?Ui.Get("StatusBar_Xmr_Short")+$" {p:0.0}%":Ui.Get("StatusBar_Xmr_Short")+" "+node;
        string chainHeight=height<=0?"Not observed":target>height?$"{height:N0} / {target:N0}":$"{height:N0}";
        Segment("monero-node").Update(nodeShort+(height>0?$" #{height:N0}":""),nodeShort,percent is {} q?$"{Math.Floor(q):0}%":"XMR",nodeFailure!=null?nodeFailure.Title+". "+nodeFailure.Fix:"Monero node, "+node+". Height: "+chainHeight+". Wallet balance becomes available after node sync and wallet scanning."+(moneroStatusDelayed&&!customMonero?" Local status refresh is delayed; the last observed height is retained.":""),nodeState,percent,
            new StatusFact("State",node),new StatusFact("Height",chainHeight),new StatusFact("Peers",!customMonero&&moneroNode?.RestrictedRpc==true?"Hidden by restricted RPC":"Not reported"),new StatusFact("Node",customMonero?"Custom provider · see Networks & providers":"monerod v0.18.5.4 · "+MoneroNode.Endpoint),new StatusFact("ETA","Not estimated"));
        string scan=locked?"Hidden until unlock":syncing?"Waiting for node":balanceJobs.Any(pair=>pair.Value.Running&&records.TryGetValue(pair.Key,out var record)&&Network(record)=="monero")?"Scanning":moneroNode is {Running:true}||customMonero?"Idle":"Not running";
        Segment("monero-wallet").Update(scan,scan,"", "Monero wallet helper, "+scan,scan=="Scanning"?StatusSeverity.Running:StatusSeverity.Info,null,new StatusFact("Helper",scan),new StatusFact("Balance",locked?"Hidden":"Shown after completed scan"),new StatusFact("Checkpoint","Preserved; restore height unchanged"));
        if(publicReadStatus.TryGetValue("solana",out var sol))
        {
            const int slowAfterMs=1500;
            bool slow=sol.Ok&&sol.Milliseconds>slowAfterMs;
            string result=!sol.Ok?"Failed":slow?$"Slow response · {sol.Milliseconds/1000d:0.0} s":"Completed";
            string detail=$"Solana RPC. {result}. Round trip includes local processing and validation.";
            if(slow)detail+=" A completed read is marked slow above 1.5 s.";
            Segment("sol-rpc").Update(sol.Ok?$"SOL {sol.Milliseconds} ms":"SOL failing",Ui.Get("StatusBar_Solana_Short"),
                "",detail,!sol.Ok?StatusSeverity.Error:slow?StatusSeverity.Warning:StatusSeverity.Healthy,null,
                new StatusFact("Last read",FluentTheme.FormatTime(sol.At)),new StatusFact("Round trip",sol.Milliseconds+" ms"),
                new StatusFact("Result",result));
        }
        else Segment("sol-rpc").Update("SOL not checked",Ui.Get("StatusBar_Solana_Short"),"","Solana RPC, no public read observed in this session.",StatusSeverity.Info,null,new StatusFact("State","Not checked"));
        var included=OtherRpcNetworks.Where(n=>providers.TryGetValue(n,out var p)&&p.ProviderId!="disabled").ToArray();
        const string uncheckedExplanation="Not checked yet · no public read this session. Open Transactions or refresh balances.";
        string NetworkStatus(string network)
        {
            bool observed=publicReadStatus.TryGetValue(network,out var read);
            if(observed&&!read.Ok)return "Failed";
            if(HistoryLimited(network))return "OK";
            if(providerReadsInProgress.ContainsKey((network,storageEpoch)))return "Checking";
            return observed?"OK":uncheckedExplanation;
        }
        var providerFacts=included.Select(network=>new StatusFact(NetworkLabel(network),NetworkStatus(network))).ToArray();
        bool otherFailed=providerFacts.Any(fact=>fact.Value=="Failed");
        bool otherChecking=providerFacts.Any(fact=>fact.Value=="Checking");
        bool otherOk=providerFacts.Any(fact=>fact.Value=="OK");
        string otherState=otherFailed?"Failed":otherChecking?"Checking":otherOk?"OK":included.Length==0?"Disabled":"Not checked";
        string otherDetail=string.Join(" · ",providerFacts.Select(fact=>fact.Name+": "+fact.Value));
        Segment("other-rpc").Update("RPC "+otherState,otherState,"RPC",
            "EVM / Tron / BTC RPC · "+(otherDetail.Length>0?otherDetail:otherState),
            otherFailed?StatusSeverity.Error:otherChecking?StatusSeverity.Running:otherOk?StatusSeverity.Healthy:StatusSeverity.Info,
            null,[new StatusFact("State",otherState),..providerFacts]);
        var backup=BackupHealth();
        Segment("backups").Update(backup.Title,backup.Caption,"",backup.Detail,backup.Severity,null,
            new StatusFact("Last create",backup.Created is {} created?FluentTheme.FormatDateTime(created):"No confirmation recorded"),
            new StatusFact("Last check",lastArchiveCheckAt is {} checkedAt?FluentTheme.FormatDateTime(checkedAt):"Not recorded"),
            new StatusFact("Copy",backup.Detail),new StatusFact("Recovery","Separate empty-profile acceptance required"));
        int count=verified.Count(id=>records.ContainsKey(id));
        bool verifying = activityHub?.Items.Any(item=>item.Action=="verify_batch"&&item.State==ActivityOutcome.Running)==true;
        string verification = locked ? "Verified · locked" : verifying ? $"Verifying · {count}/{records.Count}" : $"Verified {count}/{records.Count}";
        Segment("verified").Update(verification,locked?"Locked":$"{count}/{records.Count}",locked?"":$"{count}/{records.Count}",
            verification+". Successful verifications in this session.",
            verifying?StatusSeverity.Running:records.Count>0&&count==records.Count?StatusSeverity.Healthy:StatusSeverity.Info,null,
            new StatusFact("Session",locked?"Locked":$"{count} / {records.Count}"));
        bool lockEnabled=AppLockEnabled;int lockMinutes=AppLockMinutes;
        long left=Math.Max(0,lockMinutes*60_000L-(Environment.TickCount64-storageInteraction));var remaining=TimeSpan.FromMilliseconds(left);string time=$"{(int)remaining.TotalMinutes}:{remaining.Seconds:00}";
        if(phoneApprovalOpen)time="On hold";
        string auto=locked?"Locked":!lockEnabled?"Auto-lock off":phoneApprovalOpen?"Auto-lock after phone approval":left<60_000?"Locks in "+time:"Auto-lock "+time;
        Segment("auto-lock").Update(auto,locked?"Locked":lockEnabled?time:"Off",locked?"Locked":lockEnabled?time:"Off",auto+". Select to lock now. Ctrl+Shift+L also locks WalletVault.",!lockEnabled||!locked&&left<60_000?StatusSeverity.Warning:locked?StatusSeverity.Info:StatusSeverity.Healthy,null,
            new StatusFact("Policy",lockEnabled?lockMinutes+" min idle":"Disabled"),new StatusFact("Lock now","Ctrl+Shift+L"),new StatusFact("Remaining",locked?"Locked":time));
        Segment("app").Update("0.4.45-dev","App","","WalletVault 0.4.45-dev, development candidate. Publisher signature not verified by this status view.",StatusSeverity.Info,null,new StatusFact("Version","0.4.45-dev"),new StatusFact("Signature","Development candidate; see package verification"),new StatusFact("UI language","English"));
    }
}
