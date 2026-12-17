using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
namespace WalletVault;

internal sealed record StarterStep(int Id,string Chapter,string Title,string Description,string[] Instructions,string Proof,bool Optional);
internal sealed class StarterEvidence
{
    public int Version {get;set;}=2;
    public Dictionary<string,string> Facts {get;set;}=[];
    public Dictionary<int,string> Completed {get;set;}=[];
    public Dictionary<int,string> References {get;set;}=[];
}
internal static class StarterGuideContent
{
    internal static readonly StarterStep[] Steps=Load();
    private static StarterStep[] Load(){using var stream=typeof(StarterGuideContent).Assembly.GetManifestResourceStream("WalletVault.StarterGuideContent.json")!;return JsonSerializer.Deserialize<StarterStep[]>(stream,new JsonSerializerOptions{PropertyNameCaseInsensitive=true})!;}
    // Called only with output of the production history reader after it verifies
    // chain identity. Pending/journal/QR/draft/synthetic observations never count.
    internal static int? ConfirmedTransfer(JsonObject history,JsonObject entry,string network,string address,string symbol,int decimals)
    {
        if(history["mainnet_verified"]?.GetValue<bool>()!=true||history["network"]?.GetValue<string>()!=network||history["address"]?.GetValue<string>()!=address||history["symbol"]?.GetValue<string>()!=symbol)return null;
        string state=entry["state"]?.GetValue<string>()??"",amount=entry["amount"]?.GetValue<string>()??"",txid=entry["txid"]?.GetValue<string>()??"";
        if(state!="Confirmed"||(entry["confirmations"]?.GetValue<long>()??0)<1||txid.Length<32||entry["symbol"]?.GetValue<string>()!=symbol||decimals is <0 or >30||MainWindow.ExactUnits(amount,decimals) is not {} value||value<=0||!ValidTransactionId(network,txid))return null;
        return entry["direction"]?.GetValue<string>() switch{"Received"=>20,"Sent"=>21,_=>null};
    }
    private static bool ValidTransactionId(string network,string txid) {
        if(network=="solana"){const string alphabet="123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";if(txid.Length is <64 or >88||txid.Any(c=>!alphabet.Contains(c)))return false;System.Numerics.BigInteger n=0;foreach(char c in txid)n=n*58+alphabet.IndexOf(c);return txid.TakeWhile(c=>c=='1').Count()+n.GetByteCount(isUnsigned:true)==64;}
        string hex=txid.StartsWith("0x",StringComparison.Ordinal)?txid[2..]:txid;return new[]{"bitcoin","ethereum","base","arbitrum","tron","monero"}.Contains(network)&&hex.Length==64&&hex.All(Uri.IsHexDigit);
    }
}

public partial class MainWindow
{
    private StarterEvidence guideEvidence=new();
    private string? guideScope;
    private Action? refreshStarterGuide;
    private readonly SemaphoreSlim guideSaveGate=new(1,1);
    private bool guideSawLock,guideSawSftpLock,guideDraftViewed;
    private const string GuideFile="desktop/starter-guide.json";
    private string GuideScope=>core.Remote?.MemoryRoot??Path.GetFullPath(CoreClient.DataRoot);
    private void LoadGuideEvidence()
    {
        if(sftpLocked||core.RemoteRequired&&core.Remote==null)return;
        if(guideScope==GuideScope)return;guideScope=GuideScope;guideEvidence=new();
        try{
            byte[]? bytes;
            if(core.Remote is {} remote)bytes=remote.ReadDesktop(GuideFile);
            else{string p=Path.Combine(CoreClient.DataRoot,"desktop","starter-guide.json");bytes=File.Exists(p)&&new FileInfo(p).Length<=65536?File.ReadAllBytes(p):null;}
            if(bytes is {Length:<=65536}){var parsed=JsonSerializer.Deserialize<StarterEvidence>(bytes);if(parsed is {Version:1 or 2}&&parsed.Facts!=null&&parsed.Completed!=null&&parsed.References!=null&&parsed.Facts.Count<=200&&parsed.Completed.Count<=StarterGuideContent.Steps.Length){if(parsed.Version==1){if(new[]{"wallet-search","wallet-columns","wallet-open"}.All(parsed.Facts.ContainsKey))parsed.Completed.TryAdd(7,"Existing search, column and details evidence was reconciled after removing the undocumented close requirement.");if(parsed.Facts.ContainsKey("recipient-saved"))parsed.Completed.TryAdd(29,"Existing successful recipient creation evidence was retained.");if(parsed.Facts.ContainsKey("recipient-edited"))parsed.Completed.TryAdd(31,"Existing successful recipient editing evidence was retained.");parsed.Version=2;}guideEvidence=parsed;foreach(int id in parsed.Completed.Keys.Where(id=>!StarterGuideContent.Steps.Any(s=>s.Id==id)||(id is 20 or 21 or 30)&&(!parsed.References.TryGetValue(id,out var hash)||hash.Length!=64||!hash.All(Uri.IsHexDigit))).ToArray())parsed.Completed.Remove(id);}}
        }catch(Exception e)when(e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException){guideEvidence=new();}
    }
    private void GuideFact(string fact)
    {
        if(sftpLocked)return;LoadGuideEvidence();if(guideScope!=GuideScope )return;
        // Repeated background evidence describes the same completed action.
        // Payment references still need recency for their bounded history.
        if(!fact.StartsWith("recipient-payment:",StringComparison.Ordinal)&&guideEvidence.Facts.ContainsKey(fact))return;
        guideEvidence.Facts[fact]=DateTimeOffset.UtcNow.ToString("O");
        foreach(var old in guideEvidence.Facts.Where(p=>p.Key.StartsWith("recipient-payment:")).OrderByDescending(p=>p.Value).Skip(100).Select(p=>p.Key).ToArray())guideEvidence.Facts.Remove(old);
        bool Has(params string[] facts)=>facts.All(guideEvidence.Facts.ContainsKey);
        if(guideEvidence.Facts.Keys.Any(k=>k.StartsWith("provider-saved:")&&guideEvidence.Facts.ContainsKey("provider-tested:"+k[15..])))GuideComplete(12,"The same network provider settings were saved and its connection test passed.",persist:false);
        if(Has("wallet-search","wallet-columns","wallet-open","wallet-filter"))GuideComplete(7,"Wallet search, filtering, column ordering and row details were used.",persist:false);
        if(Has("recipient-saved","recipient-edited"))GuideComplete(15,"Recipient save and edit were confirmed.",persist:false);
        if(Has("history-loaded","history-filter"))GuideComplete(17,"A history result loaded and its filters were used.",persist:false);
        if(Has("appearance-saved","profile-location","help-viewed"))GuideComplete(18,"Appearance saved, profile location opened and Help viewed.",persist:false);
        if(Has("record-edited","record-deleted"))GuideComplete(24,"Record editing and explicit deletion completed.",persist:false);
        if(Has("portable-archive-uploaded"))GuideComplete(33,"Full archive uploaded and read-back checksum verified.",persist:false);
        if(Has("offline-file-inspected"))GuideComplete(34,"Typed payment package inspected against the local key; summary derived by the core.",persist:false);
        if(Has("offline-signed-exported"))GuideComplete(35,"Phone-authorized signed public bytes flushed to a new file, without broadcast.",persist:false);
        if(Has("monero-images-disclosed","monero-payment-inspected","monero-signed-file-exported"))GuideComplete(36,"A verified Monero disclosure, encrypted payment review and signed encrypted-file export completed; no broadcast or physical isolation inferred.",persist:false);
        SaveGuideEvidence();
    }
    private void GuideComplete(int id,string reason,string? reference=null,bool persist=true)
    {
        if(sftpLocked||!StarterGuideContent.Steps.Any(s=>s.Id==id))return;LoadGuideEvidence();if(guideScope!=GuideScope||guideEvidence.Completed.ContainsKey(id))return;
        if(id is 20 or 21 or 30&&reference==null)return;
        guideEvidence.Completed[id]=reason;if(reference!=null)guideEvidence.References[id]=reference;
        refreshStarterGuide?.Invoke();if(persist)SaveGuideEvidence();
    }
    private void SaveGuideEvidence()
    {
        if(guideScope!=GuideScope||sftpLocked||localLocationChanging)return;
        var bytes=JsonSerializer.SerializeToUtf8Bytes(guideEvidence);var remote=core.Remote;long epoch=storageEpoch;string scope=guideScope;
        _=Save();
        async Task Save(){await guideSaveGate.WaitAsync();try{
            if(epoch!=storageEpoch||sftpLocked||GuideScope!=scope)return;
            if(remote!=null){if(ReferenceEquals(core.Remote,remote))await remote.WriteDesktopAsync(GuideFile,bytes);}
            else{
                string dir=Path.Combine(CoreClient.DataRoot,"desktop");Directory.CreateDirectory(dir);if((File.GetAttributes(dir)&FileAttributes.ReparsePoint)!=0)throw new IOException("Linked guide directories are not supported.");
                string path=Path.Combine(dir,"starter-guide.json"),tmp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
                try{File.WriteAllBytes(tmp,bytes);File.Move(tmp,path,true);}finally{if(File.Exists(tmp))File.Delete(tmp);}
            }
        }catch(Exception e)when(e is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException){if(epoch==storageEpoch&&!sftpLocked){Status.Text="Starter guide progress could not be saved.";lastStatusFailure=SafeStorageError(e);}}finally{guideSaveGate.Release();}}
    }
    private void GuideObserveCore(string action,Dictionary<string,object?> request,JsonObject data,bool wasPaired)
    {
        switch(action){
            case "set_pc_password":GuideComplete(1,"The common PC credential was saved.");break;
            case "setup_phone":if(!wasPaired)GuideComplete(3,"Fresh USB setup completed its authenticated phone recovery acknowledgement. This does not verify where the words were stored.");break;
            case "verify_batch":case "verify":if(data["verified"] is JsonArray {Count:>0} || data["verified"] is JsonValue accepted&&accepted.TryGetValue<bool>(out var valid)&&valid){GuideComplete(6,"Phone and PC key verification succeeded without a transfer.");if(guideEvidence.Facts.ContainsKey("archive-restored"))GuideComplete(25,"An authenticated archive restoration and a subsequent key verification succeeded.");if(guideEvidence.Facts.ContainsKey("phone-replaced"))GuideComplete(28,"Replacement phone setup and a subsequent key verification succeeded. Old devices are not revoked.");}break;
            case "create_offline":if(data["created"] is JsonArray saved&&saved.Count>0||data["incomplete"]?.GetValue<bool>()!=true)GuideComplete(5,"Encrypted key creation was confirmed.");break;
            case "create":if(request.GetValueOrDefault("imported") is true)GuideComplete(19,"A key import was confirmed.");break;
            case "backup_full":GuideComplete(9,"The complete encrypted archive was written. Off-device storage is not automatically verified.");break;
            case "check_backup":GuideComplete(10,"The archive structure was accepted. Password/decryption restoration was not tested by this check.");break;
            case "restore_full":GuideFact("archive-restored");break;
            case "change_vault_password":GuideComplete(27,"The common PC password change succeeded. Existing archives retain their original password.");break;
            case "replace_phone":GuideFact("phone-replaced");break;
            case "save_recipient":bool created=request.GetValueOrDefault("id")==null;GuideFact(created?"recipient-saved":"recipient-edited");GuideComplete(created?29:31,created?"A saved recipient was created successfully.":"A saved recipient was edited successfully.");break;
            case "delete_recipient":GuideFact("recipient-deleted");GuideComplete(32,"A saved recipient was deleted after confirmation.");break;
            case "update_record":GuideFact("record-edited");break;
            case "delete_record":GuideFact("record-deleted");break;
        }
    }
    private static string RecipientPaymentProof(string network,string id,string txid)=>Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(network+"|"+id+"|"+txid)));
    private void GuideObserveRead(Dictionary<string,object?> request,JsonObject result)
    {
        string action=request.GetValueOrDefault("action")?.ToString()??"",id=request.GetValueOrDefault("vault_id")?.ToString()??"";
        if(action=="probe_provider"&&result["reachable"]?.GetValue<bool>()==true)GuideFact("provider-tested:"+request.GetValueOrDefault("network"));
        if(action=="balance"&&records.TryGetValue(id,out var file)&&(Network(file)!="monero"||result["balance_complete"]?.GetValue<bool>()==true)&&!string.IsNullOrEmpty(Text(result["amount"]))){GuideComplete(13,"A complete public balance response was received.");if(Network(file)=="monero")GuideComplete(22,"The Monero view scan returned a complete balance.");}
        if(action!="address_history")return;GuideFact("history-loaded");
        // Smoke fixtures and injected history never credit real-funds tasks.
        if(testing||!records.TryGetValue(id,out var owned)||result["entries"] is not JsonArray entries)return;
        var asset=AssetOf(owned);string address=Text(Record(owned)["address"]);
        foreach(var entry in entries.OfType<JsonObject>())if(StarterGuideContent.ConfirmedTransfer(result,entry,asset.Network,address,asset.Symbol,asset.Decimals) is int step){string proof=Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(asset.Network+"|"+id+"|"+Text(entry["txid"])+"|"+asset.Symbol)));GuideComplete(step,"Confirmed mainnet "+(step==20?"incoming":"outgoing")+" transfer with a positive amount of "+asset.Symbol+".",proof);if(step==21&&guideEvidence.Facts.ContainsKey("recipient-payment:"+RecipientPaymentProof(asset.Network,id,Text(entry["txid"]))))GuideComplete(30,"A positive mainnet payment selected from Address book was confirmed.",proof);}
    }
}
