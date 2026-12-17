using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
namespace WalletVault;

public partial class MainWindow
{
    private async Task CheckGrokQa0343(Action<string> save)
    {
        if(!testing)throw new InvalidOperationException("Synthetic QA checks require the isolated UI fixture.");
        if(UserFacingFailure("Invalid input: EVM address checksum does not match","save_recipient").Contains("phone",StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Address checksum was misclassified as a phone response.");
        if(UserFacingFailure("Invalid input: Native TPM 2.0 storage is not available").StartsWith("Invalid input"))throw new InvalidOperationException("TPM capability was classified as typed input.");
        string wrong=UserFacingFailure("Invalid input: PC password is incorrect, or the vault credential is damaged","storage_password_check");
        if(wrong.Contains("damaged")||wrong.StartsWith("Invalid input"))throw new InvalidOperationException("Wrong password implies credential corruption.");
        if(CancellationResult("verify","USER_CANCELLED",false,true,true)!=(ActivityOutcome.Cancelled,"USER_CANCELLED")||CancellationResult("verify","APPROVAL_EXPIRED",false,true,true)!=(ActivityOutcome.Failed,"APPROVAL_EXPIRED")||CancellationResult("check_backup",null,false,false,true)!=(ActivityOutcome.Failed,"REQUEST_TIMED_OUT")||CancellationResult("broadcast_transfer","USER_CANCELLED",true,false,true)!=(ActivityOutcome.Warning,"BROADCAST_UNCERTAIN")||CancellationResult("broadcast_transfer","USER_CANCELLED",true,false,false)!=(ActivityOutcome.Cancelled,"USER_CANCELLED"))throw new InvalidOperationException("Cancellation, expiry or uncertain broadcast was misclassified.");
        var pacing=new UnlockRetryDelay();pacing.Failed(0);pacing.Failed(0);if(pacing.Remaining(0)!=TimeSpan.Zero)throw new InvalidOperationException("Ordinary typo unexpectedly delayed.");
        pacing.Failed(0);if(pacing.Remaining(0)!=TimeSpan.FromSeconds(2))throw new InvalidOperationException("Third failed unlock did not start backoff.");
        for(int i=0;i<12;i++)pacing.Failed(10_000);
        if(pacing.Remaining(10_000)!=TimeSpan.FromSeconds(30)||pacing.Remaining(40_001)!=TimeSpan.Zero)throw new InvalidOperationException("Unlock backoff is unbounded or permanent.");
        pacing.Succeeded();if(pacing.Remaining(0)!=TimeSpan.Zero)throw new InvalidOperationException("Successful unlock did not reset pacing.");
        bool priorBusy=busy,priorOffline=offlineSigning;int nodeStatusReads=0;
        try{busy=true;await PollOwnedMoneroStatus(_=>{nodeStatusReads++;return Task.CompletedTask;});offlineSigning=true;await PollOwnedMoneroStatus(_=>{nodeStatusReads++;return Task.CompletedTask;});if(nodeStatusReads!=1)throw new InvalidOperationException("Owned public node monitoring did not survive protected work or violated offline isolation.");}
        finally{busy=priorBusy;offlineSigning=priorOffline;}
        var failedBackup=activityHub!.Start("check_backup");activityHub.Finish(failedBackup,ActivityOutcome.Failed,ActivityError.FromCode("BACKUP_INCOMPLETE_JSON","cli"));
        await ExplainStatus();activityPanel!.FocusOperation(failedBackup);await Dispatcher.InvokeAsync(()=>UpdateLayout());
        if(ErrorOverlay.IsVisible||!activityPanelOpen||activityHub.SafeDetails(activityHub.Items.Single(i=>i.Id==failedBackup)).Contains("transaction ID"))throw new InvalidOperationException("Backup failure did not use specific nonblocking activity details.");
        save("ui-wpf-qa0343-backup-error.png");CloseActivityPanel();
        var handle=new WindowInteropHelper(this).Handle;
        CopyPublicAddress("QA-public-address-A");uint sequence=copiedAddressSequence;
        Clipboard.SetText("QA-other-application-copy");
        if(!ClipboardOwnership.TryClear(sequence,"QA-public-address-A",handle,out bool cleared)||cleared||Clipboard.GetText()!="QA-other-application-copy")throw new InvalidOperationException("Clipboard expiry erased another owner's content.");
        CopyPublicAddress("QA-public-address-B");
        if(!ClipboardOwnership.TryClear(copiedAddressSequence,"QA-public-address-B",handle,out cleared)||!cleared)throw new InvalidOperationException("Owned public address was not cleared atomically.");
        clipboardExpiry.Stop();copiedPublicAddress=null;
        var oldContent=ContentHost.Content;
        try
        {
            ContentHost.Content=new PhoneAuthorization();UpdateLayout();UpdateSensitiveCapture();
            if(!WindowCapturePolicy.GetWindowDisplayAffinity(handle,out uint affinity)||affinity!=WindowCapturePolicy.Exclude||captureProtectionError!=0)throw new InvalidOperationException("Sensitive surface capture policy was not installed.");
            save("ui-wpf-qa0343-sensitive-policy.png");
        }
        finally{ContentHost.Content=oldContent;UpdateLayout();UpdateSensitiveCapture();}
        var mono=records.First(p=>Network(p.Value)=="monero");string id=mono.Key;
        balances.TryGetValue(id,out var oldBalance);balanceJobs.TryGetValue(id,out var oldJob);bool paused=userPausedBalances.Contains(id);
        if(oldJob?.Running==true){oldJob.Cancel.Cancel();await oldJob.Task;}
        BalanceJob? job=null;
        try
        {
            int reads=0;
            async Task<JsonObject> Read(CancellationToken token,Action<JsonObject> progress)
            {reads++;progress(new(){["event"]="monero_node_sync",["height"]=97L,["target_height"]=100L});await Task.Delay(Timeout.Infinite,token);return new();}
            var provider=providers["monero"];
            job=StartBalance(id,provider,Read);await Dispatcher.InvokeAsync(()=>UpdateLayout());
            balances.Remove(id);
            if(!ReferenceEquals(StartBalance(id,provider,Read),job)||reads!=1||BalanceDisplay(mono.Value)!="Syncing node 97%")throw new InvalidOperationException("Joining node monitoring lost progress or duplicated a read.");
            job.Cancel.Cancel();await job.Task;
            if(BalanceDisplay(mono.Value)!="Syncing node 97%")throw new InvalidOperationException("A protected-operation pause became Unavailable.");
            job=StartBalance(id,provider,Read);await Dispatcher.InvokeAsync(()=>UpdateLayout());
            if(reads!=2||BalanceDisplay(mono.Value)!="Syncing node 97%")throw new InvalidOperationException("Cancelled monitoring could not restart from the known node progress.");
            userPausedBalances.Add(id);job.Cancel.Cancel();await job.Task;
            if(!BalanceDisplay(mono.Value).StartsWith("Scan paused"))throw new InvalidOperationException("Explicit Stop scan did not retain paused state.");
        }
        finally
        {
            if(job?.Running==true){job.Cancel.Cancel();await job.Task;}
            if(oldJob==null)balanceJobs.Remove(id);else balanceJobs[id]=oldJob;
            if(oldBalance==null)balances.Remove(id);else balances[id]=oldBalance;
            if(paused)userPausedBalances.Add(id);else userPausedBalances.Remove(id);
        }
        Navigate("wallets");Status.Text="QA error, retry, capture, clipboard and Monero state regressions passed.";
        save("ui-wpf-qa0343-state-regressions.png");
    }
}
