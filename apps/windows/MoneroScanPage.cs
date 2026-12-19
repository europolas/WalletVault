using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
namespace WalletVault;
public partial class MainWindow
{
    private async Task ShowMoneroScan(JsonObject file,string id,ProviderConnection provider,Func<CancellationToken,Action<JsonObject>,Task<JsonObject>>? readForTest=null)
    {
        page="monero_scan";
        var body=FormBody("Monero balance","Scan the blockchain locally. Your private view key is never sent to the provider.");
        returnPage="wallets";var view=PageHost.Content;var generation=navigationGeneration;var epoch=storageEpoch;
        body.Children.Add(Card(T("Completed blocks are saved automatically. Stop scan preserves completed blocks. A partial scan is not a zero balance.")));
        var status=T("Preparing scan…","Subtitle");body.Children.Add(status);
        var progress=new ProgressBar{Minimum=0,Maximum=100,Height=4,Margin=new Thickness(0,12,0,12)};body.Children.Add(progress);
        var detail=T("","Caption");body.Children.Add(detail);
        BalanceJob? job=null;
        bool CanResume()=>job is {Running:false} && job.Result?["balance_complete"]?.GetValue<bool>()!=true
            && balances.GetValueOrDefault(id)?.StartsWith("Scan paused",StringComparison.Ordinal)==true;
        bool NeedsApproval()=>job is {Running:false} && balances.GetValueOrDefault(id)=="Approval needed";
        Button action=null!;
        action=AsyncButton("Stop scan",async()=>{
            if(!Current()||job==null||!ReferenceEquals(balanceJobs.GetValueOrDefault(id),job))return;
            if(job.Running){
                userPausedBalances.Add(id);
                job.Cancel.Cancel();
                Update(id);
            }
            else if(CanResume()||NeedsApproval())await ShowMoneroScan(file,id,provider,readForTest);
        });
        ActionRow(body,action);
        bool Active()=>navigationGeneration==generation&&storageEpoch==epoch&&!sftpLocked;
        bool Current()=>Active()&&ReferenceEquals(PageHost.Content,view);
        void Update(string key){
            if(key!=id||!Current()||job==null)return;
            string value=balances.GetValueOrDefault(id,"Preparing scan…");
            status.Text=job.Error!=null?"Balance unavailable":value=="Approval needed"?"Phone approval needed":value;
            detail.Text=job.Error??$"Official Monero wallet2 · Saved through {job.Saved:N0} / {job.Chain:N0} blocks.";
            if(CanResume())detail.Text+=" Choose Resume to continue from the last saved block.";
            else if(NeedsApproval())detail.Text="The balance is incomplete. Choose Retry approval to continue.";
            else if(job.Running && job.WaitingForNode)detail.Text="Synchronizing the local pruned blockchain directly with Monero peers. Wallet scanning starts when the node is synchronized. Other pages remain available.";
            else if(job.Result?["scan_elapsed_ms"]?.GetValue<long>() is long elapsed&&elapsed>0&&job.Result["blocks_scanned"]?.GetValue<long>() is long blocks)detail.Text+=$" Last batch: {blocks*1000d/elapsed:N1} blocks/s.";
            if(job.Running && !job.WaitingForNode && !userPausedBalances.Contains(id))detail.Text+=" Scanning continues across pages.";
            progress.IsIndeterminate=job.Running&&job.WaitingForNode&&job.NodeTarget<=job.NodeHeight;
            progress.Value=job.WaitingForNode&&job.NodeTarget>0?100d*job.NodeHeight/job.NodeTarget:job.Result?["balance_complete"]?.GetValue<bool>()==true?100:job.Chain>0?100d*job.Height/job.Chain:0;
            action.IsEnabled=job.Running&&!job.Cancel.IsCancellationRequested;
        }
        // This token only detaches this observer; it never cancels a session job.
        using var observer=new CancellationTokenSource();
        void Unload(object sender,RoutedEventArgs e){if(!Active())observer.Cancel();}
        if(view is FrameworkElement element)element.Unloaded+=Unload;
        BalanceChanged+=Update;
        try{
            while(Current()){
                userPausedBalances.Remove(id);job=StartBalance(id,provider,readForTest);Update(id);
                await job.Task.WaitAsync(observer.Token);if(!Current())return;Update(id);
                if(job.Result is not {} result||balances.GetValueOrDefault(id)!="Approval needed")break;
                bool init=result["needs_view_initialization"]?.GetValue<bool>()==true;
                if(!await Ask(init?"Initialize Monero balance scanning":"Complete Monero balance check",init?"Approve local view-state initialization on your phone and enter your PC password. The view key stays on this PC.":"The scan found outputs. Approve on your phone to calculate their spent status locally. Until then the balance remains incomplete."))break;
                if(!Current())return;
                var approved=await Run(new(){["action"]="monero_refresh",["vault_id"]=id,["endpoint"]=provider.ResolveEndpoint()},notifyFailure:false);
                if(!Active()||!ReferenceEquals(balanceJobs.GetValueOrDefault(id),job))return;
                PageHost.Content=view;Header("Monero balance","Scan the blockchain locally. Your private view key is never sent to the provider.");BackButton.Visibility=Visibility.Visible;returnPage="wallets";
                if(approved==null){status.Text="Phone approval needed";detail.Text=lastOperationFailure??"The balance remains incomplete. Choose Retry approval to continue.";break;}
                if(approved["balance_complete"]?.GetValue<bool>()==true){
                    job.Result=approved;
                    job.WaitingForNode=false;
                    job.Saved=job.Height=approved["scan_height"]?.GetValue<long>()??job.Saved;
                    job.Chain=approved["chain_height"]?.GetValue<long>()??job.Chain;
                    balances[id]=Text(approved["amount"])+" XMR";
                    balanceTimes[id]=DateTimeOffset.UtcNow;
                    NotifyBalance(id);
                    status.Text="Balance: "+balances[id];
                    progress.Value=100;
                    detail.Text="Scan complete. Spent status was checked with the selected daemon.";
                    break;
                }
            }
        }catch(OperationCanceledException){}
        finally{
            BalanceChanged-=Update;
            if(view is FrameworkElement element2)element2.Unloaded-=Unload;
            if(Current()){
                action.IsEnabled=CanResume()||NeedsApproval();
                if(action.IsEnabled){
                    var label=NeedsApproval()?"Retry approval":"Resume";
                    action.Content=label;
                    System.Windows.Automation.AutomationProperties.SetName(action,label);
                }else action.Visibility=Visibility.Collapsed;
            }
        }
    }
}
