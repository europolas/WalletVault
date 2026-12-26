using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WalletVault;

public partial class MainWindow
{
    private const string MonitorFile = SftpProfileSession.StoredProfile.Monitor;
    private AddressMonitor monitor = new() { Enabled=false };
    private readonly SemaphoreSlim monitorGate = new(1,1);
    private string? monitorScope;
    // The fingerprint belongs to this loaded instance, never to a restored profile.
    private string? monitorFingerprint;
    private static string? MonitorFingerprint(byte[]? data) =>
        data==null ? null : Convert.ToHexStringLower(SHA256.HashData(data));

    private static byte[]? ReadLocalMonitor(string path)
    {
        LocalProfileLocationStore.RejectLinkedAncestors(Path.GetDirectoryName(path)!);
        try
        {
            if ((File.GetAttributes(path)&(FileAttributes.ReparsePoint|FileAttributes.Directory))!=0)
                throw new InvalidDataException("Invalid address history path.");
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        using var stream=File.OpenRead(path);
        if (stream.Length>AddressMonitor.Budget+4096) throw new InvalidDataException();
        byte[] encrypted=new byte[stream.Length];
        stream.ReadExactly(encrypted);
        return encrypted;
    }
    private bool monitorUnavailable, monitorWriteFailed;
    private static string MonitorId(JsonObject file) => AddressMonitor.Identity(Network(file),Text(Record(file)["address"]));
    private bool Monitoring => !ActivityLocked && !monitorUnavailable && monitor.Enabled && monitorScope==GuideScope;
    private KeyObservations Observations(JsonObject file) => monitor.Keys.GetValueOrDefault(MonitorId(file)) ?? new();
    private AddressIndicator? IndicatorFor(JsonObject file)
    {
        if (!Monitoring || !monitor.ShowIndicators) return null;
        return VisibilityOf(file);
    }
    private AddressIndicator VisibilityOf(JsonObject file) =>
        recordsWithIntegrityErrors.Contains(Text(Header(file)["vault_id"])) || monitorUnavailable
            ? new("Unknown","?","WarningBrush","Record or monitoring data unavailable.")
            : Observations(file).Indicator(Network(file),AddressMonitor.Now);

    private void ResetMonitor()
    {
        ClearMoveOffers();
        queuedMonitor=null;
        // Opt in per profile. Decode retains the saved choice, including older enabled profiles.
        monitor = new() { Enabled=false };
        monitorScope = null;
        monitorFingerprint = null;
        monitorWriteFailed = monitorUnavailable = false;
    }
    private void LoadMonitor()
    {
        if (ActivityLocked || (core.RemoteRequired && core.Remote==null) || monitorScope==GuideScope) return;
        ResetMonitor();
        monitorScope = GuideScope;
        if (testing && !IsMonitorFixture) return;
        byte[]? plain=null;
        try
        {
            var encrypted=core.Remote is {} session ? session.ReadDesktop(MonitorFile)
                : ReadLocalMonitor(Path.Combine(CoreClient.DataRoot,MonitorFile));
            monitorFingerprint=MonitorFingerprint(encrypted);
            if(encrypted==null)return;
            if(encrypted.Length>AddressMonitor.Budget+4096)throw new InvalidDataException();
            plain=ProtectedData.Unprotect(encrypted,null,DataProtectionScope.CurrentUser);
            monitor=AddressMonitor.Decode(plain);
        }
        catch(Exception ex) when(ex is not OutOfMemoryException){monitorUnavailable=true;}
        finally{if(plain!=null)CryptographicOperations.ZeroMemory(plain);}
    }

    private bool IsMonitorFixture => testing && fixtureRoot!=null && CoreClient.DataRoot==fixtureRoot &&
        core.Remote==null && Environment.GetCommandLineArgs().Contains("--ui-qa-protection");

    private async Task SaveMonitor(bool queued=false)
    {
        if (testing && !IsMonitorFixture || monitorUnavailable || monitorScope==null) return;
        var current=monitor;
        var remote=core.Remote;
        long epoch=storageEpoch;
        await monitorGate.WaitAsync();
        if(queued && queuedMonitor==current)queuedMonitor=null;
        byte[]? plain=null;
        try
        {
            if (epoch!=storageEpoch || current!=monitor || monitorScope!=GuideScope || remote!=core.Remote ||
                (remote==null && core.RemoteRequired)) return;
            plain=current.Encode();
            string fingerprint;
            if (remote!=null)
                fingerprint=await remote.WriteMonitorAsync(plain,monitorFingerprint);
            else
            {
                string path=Path.GetFullPath(Path.Combine(CoreClient.DataRoot,MonitorFile));
                using var gate=new Mutex(false,"Local\\WalletVaultMonitor-"+AddressMonitor.Identity("file",path.ToUpperInvariant()));
                bool held;
                try { held=gate.WaitOne(0); }
                catch(AbandonedMutexException) { held=true; }
                if (!held) throw new IOException("Address history is in use.");
                try
                {
                    if (MonitorFingerprint(ReadLocalMonitor(path))!=monitorFingerprint)
                        throw new InvalidDataException("Address history changed.");
                    var encrypted=ProtectedData.Protect(plain,null,DataProtectionScope.CurrentUser);
                    RemoteProfileCrypto.AtomicLocal(path,encrypted);
                    fingerprint=MonitorFingerprint(encrypted)!;
                }
                finally { gate.ReleaseMutex(); }
            }
            if (current==monitor) { monitorFingerprint=fingerprint; monitorWriteFailed=false; }
        }
        catch(Exception ex) when(ex is not OutOfMemoryException)
        {
            if(current==monitor) monitorWriteFailed=true;
        }
        finally
        {
            if(plain!=null)CryptographicOperations.ZeroMemory(plain);
            monitorGate.Release();
        }
    }

    // Persist the first change immediately. While a remote write is in flight,
    // a single queued writer takes the newest snapshot after it gets the gate.
    private AddressMonitor? queuedMonitor;
    private async Task QueueMonitorWrite()
    {
        var current=monitor;
        if(queuedMonitor==current)return;
        queuedMonitor=current;
        await SaveMonitor(queued:true);
    }
    private void RefreshMonitorIndicators()
    {
        if(page=="wallets" && dashboard!=null)
        {
            foreach(var row in dashboard.Records.Items.OfType<WalletRow>())
                if(records.TryGetValue(row.Id,out var record)) row.Indicator=IndicatorFor(record);
            if(Selected is {} file) SetInspectorVisibility(dashboard,file);
        }
        QueueActivityRefresh();
    }
    private void MonitorChanged(bool delayed=false)
    {
        RefreshMonitorIndicators();
        _=delayed?QueueMonitorWrite():SaveMonitor();
    }
    private void MonitorSigned(string id,string tx,string kind)
    {
        if(!Monitoring || !records.TryGetValue(id,out var file) || !AddressMonitor.Supported(Network(file)) ||
            recordsWithIntegrityErrors.Contains(id))return;
        if(monitor.Get(MonitorId(file)).Add(new(kind,Network(file),tx,
            AddressMonitor.Now,kind=="Submitted"?"Accepted":"Unconfirmed"))) MonitorChanged();
    }
    private void MonitorCheckFailed(string id)
    {
        if(!Monitoring || !records.TryGetValue(id,out var file))return;
        var data=Observations(file);
        if(data.Checks.TryGetValue(Network(file),out var check) && check.Complete)
        {
            data.Checks[Network(file)]=check with {Complete=false};
            MonitorChanged();
        }
    }

    private void ObserveMonitorRead(Dictionary<string,object?> request,JsonObject result)
    {
        if(!Monitoring)return;
        string? action=request.GetValueOrDefault("action")?.ToString();
        bool changed=false;
        if(action=="address_history" && request.GetValueOrDefault("vault_id")?.ToString() is {} id &&
            records.TryGetValue(id,out var file) && !recordsWithIntegrityErrors.Contains(id))
        {
            if(!AddressMonitor.Supported(Network(file))) return;
            var known = records.Values.Select(MonitorId).ToHashSet(StringComparer.Ordinal);
            changed=monitor.Observe(MonitorId(file),Network(file),Text(Record(file)["address"]),result,
                request.GetValueOrDefault("cursor")==null,AddressMonitor.Now,
                sender=>known.Contains(AddressMonitor.Identity(Network(file),sender)));
            if(!changed) MonitorChanged(delayed:core.Remote!=null);
        }
        if(action=="transfer_history" && result["entries"] is JsonArray entries)
        {
            foreach(var entry in entries.OfType<JsonObject>())
            {
                string vault=Text(entry["vault_id"]);
                if(!records.TryGetValue(vault,out var wallet) || recordsWithIntegrityErrors.Contains(vault) ||
                    Network(wallet)!=Text(entry["network"]) || !AddressMonitor.Supported(Network(wallet)))continue;
                // The journal is local metadata. It can record a signature but cannot
                // by itself prove a public transaction after a profile restore.
                changed|=monitor.Get(MonitorId(wallet)).Add(new("Signed locally",Network(wallet),Text(entry["txid"]),
                    entry["created_unix"]?.GetValue<long>()??0,"Unconfirmed"));
            }
        }
        if(changed)MonitorChanged(delayed:core.Remote!=null && !request.ContainsKey("check_signer"));
    }
}
