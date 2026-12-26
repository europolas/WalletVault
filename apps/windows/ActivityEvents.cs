using System.Diagnostics;
using System.Text.Json.Nodes;
namespace WalletVault;

public partial class MainWindow
{
    private Guid? protectedActivity,nodeSyncActivity;
    private long observedNodeHeight=-1,observedNodeTarget=-1;
    private int rejectedUnlockAttempts;
    private bool awaitingPhoneApproval;
    private Stopwatch? phoneApprovalClock;
    private string? operationCancellationCode;
    private bool operationUsesPhoneApproval;
    private static (ActivityOutcome Outcome,string Code) CancellationResult(string action,string? reason,bool tokenCancelled,bool phone,bool started)
    {
        if(action=="broadcast_transfer"&&started)return(ActivityOutcome.Warning,"BROADCAST_UNCERTAIN");
        if(reason=="USER_CANCELLED"||tokenCancelled&&reason!="APPROVAL_EXPIRED")return(ActivityOutcome.Cancelled,"USER_CANCELLED");
        return(ActivityOutcome.Failed,reason=="APPROVAL_EXPIRED"||phone?"APPROVAL_EXPIRED":"REQUEST_TIMED_OUT");
    }
    private readonly HashSet<string> awaitingPaymentFinality=[];
    private static string PaymentActivityKey(string id,string txid)=>Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(id+"|"+txid)));
    private void ObserveActivityFinality(string id,JsonObject history)
    {
        if(!records.TryGetValue(id,out var record)||history["entries"] is not JsonArray entries)return;
        var asset=AssetOf(record);string address=Text(Record(record)["address"]);
        foreach(var entry in entries.OfType<JsonObject>())
        {
            if(StarterGuideContent.ConfirmedTransfer(history,entry,asset.Network,address,asset.Symbol,asset.Decimals)!=21||!awaitingPaymentFinality.Remove(PaymentActivityKey(id,Text(entry["txid"]))))continue;
            ConfirmMoveOffer(id,Text(entry["txid"]));
            if(RecordActivity("transfer_finalized","OPERATION_COMPLETED",ActivityOutcome.Completed,"rpc") is {} item)SetActivityWallet(item,id);
        }
    }
    private void SetActivityFile(Guid id,string path)
    {
        try{if(Path.IsPathFullyQualified(path))activityHub?.SetFileReference(id,path);}catch(ArgumentException){/* Diagnostic context never blocks the requested operation. */}
    }
    private void SetActivityWallet(Guid id,string recordId,IncomingPaymentDetails? payment=null,bool persist=true)
    {
        if(!records.TryGetValue(recordId,out var record))return;
        try{activityHub?.SetReference(id,ActivityReference.FromPublicWallet(RecordNameOf(record),Text(Record(record)["address"])),payment,persist);}catch(ArgumentException){}
    }
    private Guid? RecordActivity(string action,string code,ActivityOutcome outcome=ActivityOutcome.Info,string source="app",int? attempt=null)
    {
        if(activityHub==null)return null;
        var id=activityHub.Start(action);activityHub.Finish(id,outcome,ActivityError.FromCode(code,source),attempt:attempt);return id;
    }
    private sealed record ProviderOutage(Guid? Activity, int Attempts, DateTimeOffset RetryAfter);
    private readonly Dictionary<(string Network,string Endpoint),ProviderOutage> providerOutages=[];
    private readonly HashSet<string> providerRetries = [];
    private async Task RetryProvider(ActivityItem item)
    {
        var network = item.Action["rpc_".Length..];
        if (activityHub is not {} hub || !providerRetries.Add(network)) return;
        try
        {
            if (!hub.BeginProviderRetry(item.Id)) return;
            activityPanel?.FocusOperation(item.Id);
            if (!providers.TryGetValue(network, out var connection) || connection.ProviderId == "disabled")
            {
                hub.Finish(item.Id, ActivityOutcome.Failed, ActivityError.FromCode("PROVIDER_NOT_CONFIGURED", "rpc"));
                return;
            }
            string? endpoint = null;
            var elapsed = Stopwatch.StartNew();
            var epoch = storageEpoch;
            try
            {
                endpoint = connection.ResolveEndpoint();
                var reply = await ReadCore(new()
                {
                    ["action"] = "probe_provider",
                    ["network"] = network,
                    ["endpoint"] = endpoint,
                    ["tron_api_key"] = connection.TronHeader ? connection.ApiKey : null,
                    ["_managed_monero"] = connection.ProviderId == ProviderCatalog.MoneroOfficial.Id
                }, CancellationToken.None);
                if (epoch != storageEpoch || ActivityLocked) throw new OperationCanceledException();
                if (reply["reachable"]?.GetValue<bool>() != true)
                    throw new CoreOperationException("RPC_UNAVAILABLE", "No mainnet confirmation was returned.");
                publicReadStatus[network] = (elapsed.ElapsedMilliseconds, DateTimeOffset.UtcNow, true);
                if (providerOutages.Remove((network, endpoint), out var last) && last.Activity is {} duplicate && duplicate != item.Id)
                    hub.ResolveProviderFailure(duplicate);
                hub.Finish(item.Id, ActivityOutcome.Completed);
            }
            catch (OperationCanceledException)
            {
                hub.Finish(item.Id, ActivityOutcome.Cancelled);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (epoch == storageEpoch && !ActivityLocked)
                {
                    var now = DateTimeOffset.UtcNow;
                    publicReadStatus[network] = (elapsed.ElapsedMilliseconds, now, false);
                    if (endpoint != null)
                    {
                        var key = (network, endpoint);
                        if (!providerOutages.ContainsKey(key) && providerOutages.Count >= 32)
                            providerOutages.Remove(providerOutages.MinBy(entry => entry.Value.RetryAfter).Key);
                        providerOutages[key] = new(item.Id, 1, now.AddMinutes(1));
                    }
                }
                hub.Finish(item.Id, ActivityOutcome.Failed, SafeActivityFailure("probe_provider", error));
            }
        }
        finally
        {
            providerRetries.Remove(network);
            QueueActivityRefresh();
        }
    }
    private void RecordPublicRead(string network,string endpoint,long elapsed,bool ok,string failureCode="RPC_UNAVAILABLE")
    {
        if (providerRetries.Contains(network) ||
            network is not ("bitcoin" or "ethereum" or "base" or "arbitrum" or "solana" or "tron" or "monero")) return;
        var now=DateTimeOffset.UtcNow;
        publicReadStatus[network]=(elapsed,now,ok);
        var key=(network,endpoint);
        if(ok){if(providerOutages.Remove(key,out var recovered)&&recovered.Activity is {} id)activityHub?.ResolveProviderFailure(id);}
        else
        {
            providerOutages.TryGetValue(key,out var existing);
            int attempts=Math.Min(5,(existing?.Attempts??0)+1);
            if(existing==null&&providerOutages.Count>=32)
                providerOutages.Remove(providerOutages.MinBy(pair=>pair.Value.RetryAfter).Key);
            var id=activityHub?.RecordProviderFailure(network,existing?.Activity,failureCode);
            providerOutages[key]=new(id,attempts,now.AddSeconds(Math.Min(600,60*(1<<(attempts-1)))));
        }
        QueueActivityRefresh();
    }

    private bool ProviderCoolingDown(string network,string endpoint)=>
        providerOutages.TryGetValue((network,endpoint),out var outage)&&outage.RetryAfter>DateTimeOffset.UtcNow;
    private void TrackNodeSync(bool syncing,long height,long target)
    {
        if(activityHub==null)return;
        if(syncing)
        {
            nodeSyncActivity??=activityHub.Start("monero_node_sync");
            if(height!=observedNodeHeight||target!=observedNodeTarget){observedNodeHeight=height;observedNodeTarget=target;activityHub.Progress(nodeSyncActivity.Value,height,target,"Syncing node");}
        }
        else if(nodeSyncActivity is {} id)
        {
            activityHub.Finish(id,moneroNode?.IsSynchronized==true?ActivityOutcome.Completed:ActivityOutcome.Info);
            nodeSyncActivity=null;
            observedNodeHeight=observedNodeTarget=-1;
        }
    }
    private static ActivityError SafeActivityFailure(string action,Exception error)=>error is CoreOperationException coreError?ActivityError.FromCode(coreError.Code,"cli"):
        error is ProfileStorageTransfer.OccupiedLocalFolder?ActivityError.FromCode("LOCAL_PROFILE_DESTINATION_IN_USE","local"):
        error is SftpProfileFailure profileError?ActivityError.FromCode(profileError.Code,"sftp"):
        error is OperationCanceledException && action is "sftp_connect" or "sftp_test"?ActivityError.FromCode("SFTP_TIMEOUT","sftp"):
        error is SftpSshPolicy.HybridExchangeRequired?ActivityError.FromCode("SFTP_HYBRID_REQUIRED","sftp"):
        error is SftpArchiveStore.Failure archiveError?ActivityError.FromCode(archiveError.Code,"sftp"):
        error is Renci.SshNet.Common.SshOperationTimeoutException?ActivityError.FromCode("SFTP_TIMEOUT","sftp"):
        error is Renci.SshNet.Common.SftpPermissionDeniedException?ActivityError.FromCode("SFTP_PERMISSION_DENIED","sftp"):
        error is Renci.SshNet.Common.SftpPathNotFoundException?ActivityError.FromCode("SFTP_DIRECTORY_MISSING","sftp"):
        error is PhoneSetupRequiredException?ActivityError.FromCode("PHONE_NOT_PROVISIONED","phone"):
        error is PhoneRecoveryException recoveryError?ActivityError.FromCode(recoveryError.Code,"phone"):
        error is PhoneDisconnectedException?ActivityError.FromCode("PHONE_DISCONNECTED","phone"):
        error is PhoneWaitChangedException or PhoneApprovalInterruptedException?ActivityError.FromCode("PHONE_APPROVAL_INTERRUPTED","phone"):
        error is FileNotFoundException?ActivityError.FromCode("FILE_NOT_FOUND"):
        error is UnauthorizedAccessException?ActivityError.FromCode("FILE_UNREADABLE"):
        error is Renci.SshNet.Common.SshAuthenticationException?ActivityError.FromCode("SFTP_AUTH_FAILED","sftp"):
        error is Renci.SshNet.Common.SshConnectionException or System.Net.Sockets.SocketException?ActivityError.FromCode("SFTP_UNREACHABLE","sftp"):
        ActivityError.FromFailure(action,error.Message);
}
