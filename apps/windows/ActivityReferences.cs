using System.Security.Cryptography;
using System.Text.Json;
namespace WalletVault;

public partial class MainWindow
{
    private readonly SemaphoreSlim activityReferenceGate=new(1,1);
    private const int ActivityReferenceLimit = 500;
    private const int ActivityReferenceBudget = 900 * 1024;
    private const int ActivityReferenceFileLimit = 1024 * 1024;
    private const string ActivityReferenceFile = "desktop/activity-references.dpapi";
    private long activityReferenceGeneration;
    private bool activityReferenceLimitReported;
    private sealed record SavedActivityReference(Guid Id,string Kind,string Value,IncomingPaymentDetails? Payment=null);
    private sealed record SavedActivityProfile(SavedActivityReference?[] References,DateTimeOffset? LastBackup);
    private void AttachActivityReferences()
    {
        if(activityHub is {} hub)
            hub.PersonalReferencePersistence = (_,_) => { if(!ActivityLocked) _ = SaveActivityReferences(); };
    }
    private void ClearActivityReferences()
    {
        Dispatcher.VerifyAccess();
        activityReferenceGeneration++;
        activityReferenceLimitReported=false;
        if(activityHub==null)return;
        foreach(var item in activityHub.Items){item.Reference=null;item.Payment=null;item.Notify();}
        lastArchiveAt=lastArchiveCheckAt=null;lastArchiveFailed=lastArchiveCheckFailed=false;publicReadStatus.Clear();providerReadsInProgress.Clear();providerOutages.Clear();historyWarnings.Clear();awaitingPaymentFinality.Clear();ClearMoveOffers();
    }
    private Func<bool> CurrentActivityReferenceProfile(ActivityHub hub, SftpProfileSession? session, string root)
    {
        long epoch=storageEpoch, generation=activityReferenceGeneration;
        return () => epoch==storageEpoch && generation==activityReferenceGeneration && !ActivityLocked &&
            ReferenceEquals(hub,activityHub) && ReferenceEquals(session,core.Remote) &&
            (session!=null||!core.RemoteRequired) && string.Equals(root,CoreClient.DataRoot,StringComparison.OrdinalIgnoreCase);
    }
    private void ReportActivityReferenceLimit()
    {
        if(activityReferenceLimitReported)return;
        activityReferenceLimitReported=true;
        RecordActivity("operation","ACTIVITY_REFERENCES_LIMIT",ActivityOutcome.Warning);
    }
    private async Task LoadActivityReferences()
    {
        Dispatcher.VerifyAccess();
        if(activityHub is not {} hub || ActivityLocked)return;
        var session=core.Remote;
        string root=CoreClient.DataRoot;
        var current=CurrentActivityReferenceProfile(hub,session,root);
        await activityReferenceGate.WaitAsync();
        byte[]? encrypted=null, plain=null;
        try
        {
            if(!current())return;
            string path=Path.Combine(root,ActivityReferenceFile);
            if(session!=null)encrypted=session.ReadDesktop(ActivityReferenceFile);
            else if(File.Exists(path))
            {
                LocalProfileLocationStore.RejectLinks(Path.GetDirectoryName(path)!);
                await using var stream=File.OpenRead(path);
                if(stream.Length>ActivityReferenceFileLimit){ReportActivityReferenceLimit();return;}
                encrypted=new byte[stream.Length];
                await stream.ReadExactlyAsync(encrypted);
            }
            if(!current()||encrypted==null)return;
            if(encrypted.Length>ActivityReferenceFileLimit){ReportActivityReferenceLimit();return;}
            plain=ProtectedData.Unprotect(encrypted,null,DataProtectionScope.CurrentUser);
            using var document=JsonDocument.Parse(plain);
            var profile=document.RootElement.ValueKind==JsonValueKind.Array
                ?new SavedActivityProfile(document.RootElement.Deserialize<SavedActivityReference?[]>()??[],null)
                :document.RootElement.Deserialize<SavedActivityProfile>();
            if(profile?.References is not {} saved)return;
            var boundIds=new HashSet<Guid>();
            var byId=saved.OfType<SavedActivityReference>().ToLookup(entry=>entry.Id);
            // The journal orders operations newest first. Ignore obsolete and
            // malformed references before applying its retention limit.
            foreach(var item in hub.Items.Take(ActivityReferenceLimit).ToArray())
            {
                foreach(var entry in byId[item.Id])
                {
                    if(entry.Kind==null||entry.Value is not {Length: <=4096})continue;
                    ActivityReference reference;
                    try{reference=ActivityReference.Rehydrate(entry.Kind,entry.Value);}
                    catch(ArgumentException){continue;}
                    var payment=item.Action=="transaction_received" && entry.Payment is {} detail && ValidPaymentDetails(detail)
                        ?detail:null;
                    if(item.Reference==null)hub.SetReference(item.Id,reference,payment,persist:false);
                    boundIds.Add(item.Id);
                    break;
                }
            }
            var legacyBackups=hub.Items.Where(i=>boundIds.Contains(i.Id)&&i.Reference?.Kind=="file"&&i.Action=="backup_full");
            var backup=legacyBackups.FirstOrDefault(i=>i.State is ActivityOutcome.Completed or ActivityOutcome.Failed);
            var check=hub.Items.FirstOrDefault(i=>boundIds.Contains(i.Id)&&i.Reference!=null&&i.Action=="check_backup"&&i.State is ActivityOutcome.Completed or ActivityOutcome.Failed);
            lastArchiveAt=profile.LastBackup??legacyBackups.Where(i=>i.State==ActivityOutcome.Completed||i.Error?.Code=="BACKUP_AUDIT_PARTIAL").Max(i=>i.Finished);
            lastArchiveFailed=backup?.State==ActivityOutcome.Failed;
            lastArchiveCheckAt=check?.Finished;lastArchiveCheckFailed=check?.State==ActivityOutcome.Failed;
            if(saved.Length>ActivityReferenceLimit)ReportActivityReferenceLimit();
        }
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or CryptographicException or JsonException or ArgumentException or InvalidOperationException)
        {if(current())hub.LogCode("STORAGE_UNAVAILABLE");}
        finally
        {
            if(plain!=null)CryptographicOperations.ZeroMemory(plain);
            if(encrypted!=null)CryptographicOperations.ZeroMemory(encrypted);
            activityReferenceGate.Release();
        }
    }
    private static bool ValidPaymentDetails(IncomingPaymentDetails detail) =>
        Guid.TryParse(detail.WalletId,out _) && detail.RowProof is { Length:64 } && detail.RowProof.All(Uri.IsHexDigit) &&
        detail.Asset is { Length: >0 and <=20 } && detail.Asset.All(c=>char.IsAsciiLetterOrDigit(c)||c=='-') &&
        detail.Amount is { Length: >0 and <=80 } && ExactUnits(detail.Amount,30) > 0 &&
        detail.Network is "Bitcoin" or "Ethereum" or "Base" or "Arbitrum" or "Solana" or "Tron" or "Monero" &&
        detail.Timestamp >= 0 && detail.Timestamp <= DateTimeOffset.UtcNow.ToUnixTimeSeconds()+300 && detail.Confirmations > 0;

    private async Task SaveActivityReferences()
    {
        Dispatcher.VerifyAccess();
        if(activityHub is not {} hub||ActivityLocked)return;
        var session=core.Remote;
        string root=CoreClient.DataRoot;
        var current=CurrentActivityReferenceProfile(hub,session,root);
        await activityReferenceGate.WaitAsync();
        byte[]? plain=null,encrypted=null;
        try
        {
            if(!current())return;
            var references=hub.Items.Where(i=>i.Reference!=null).Take(ActivityReferenceLimit)
                .Select(i=>new SavedActivityReference(i.Id,i.Reference!.Kind,i.Reference.Value,i.Payment)).ToArray();
            // The JSON length grows with each entry. Find the largest prefix
            // that fits, preserving the newest references and backup timestamp.
            int lower=0, upper=references.Length;
            int count=upper;
            plain=JsonSerializer.SerializeToUtf8Bytes(new SavedActivityProfile(references,lastArchiveAt));
            if(plain.Length>ActivityReferenceBudget)
            {
                while(lower<upper)
                {
                    int middle=(lower+upper+1)/2;
                    CryptographicOperations.ZeroMemory(plain);
                    plain=JsonSerializer.SerializeToUtf8Bytes(new SavedActivityProfile(references[..middle],lastArchiveAt));
                    if(plain.Length<=ActivityReferenceBudget)lower=middle;
                    else upper=middle-1;
                }
                count=lower;
                CryptographicOperations.ZeroMemory(plain);
                plain=JsonSerializer.SerializeToUtf8Bytes(new SavedActivityProfile(references[..count],lastArchiveAt));
            }
            if(session!=null)await session.WriteDesktopAsync(ActivityReferenceFile,plain,protectForWindowsUser:true);
            else
            {
                encrypted=ProtectedData.Protect(plain,null,DataProtectionScope.CurrentUser);
                string path=Path.Combine(root,ActivityReferenceFile);
                var folder=Path.GetDirectoryName(path)!;
                Directory.CreateDirectory(folder);
                LocalProfileLocationStore.RejectLinks(folder);
                RemoteProfileCrypto.AtomicLocal(path,encrypted);
            }
            if(current())
            {
                if(count<references.Length)ReportActivityReferenceLimit();
                else activityReferenceLimitReported=false;
            }
        }
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or CryptographicException or InvalidOperationException)
        {if(current())hub.LogCode("STORAGE_UNAVAILABLE");}
        finally
        {
            if(plain!=null)CryptographicOperations.ZeroMemory(plain);
            if(encrypted!=null)CryptographicOperations.ZeroMemory(encrypted);
            activityReferenceGate.Release();
        }
    }
}
