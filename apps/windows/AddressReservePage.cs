using System.Globalization;
using System.Text.Json.Nodes;
using System.Windows.Controls;

namespace WalletVault;

public partial class MainWindow
{
    // This marker can only restrict shortcuts. It never grants ownership,
    // release or allocation rights, which always require the registry.
    private sealed record ReserveSlot(string Purpose, Guid Id, int Index, int Count);
    private static ReserveSlot? ParseReserve(JsonObject file)
    {
        if (Text(Record(file)["label"]).Split(' ') is not ["Reserve",var use,var batch,var item] ||
            use is not ("Receive" or "Change" or "Transfer") || !Guid.TryParseExact(batch,"D",out var id) ||
            id==Guid.Empty || !item.StartsWith('#'))return null;
        var parts=item[1..].Split('/');
        if(!int.TryParse(parts[0],NumberStyles.None,CultureInfo.InvariantCulture,out int i) || i is <1 or >512)return null;
        // A legacy label carries no trusted batch length. Keep its shortcuts
        // blocked and allow only an individual recovery rehearsal.
        int count=parts.Length==2 && int.TryParse(parts[1],NumberStyles.None,CultureInfo.InvariantCulture,out int n)
            && n>=i && n<=10 && item==$"#{i}/{n}" ? n : 0;
        return new(use,id,i,count);
    }
    private static bool IsReserveEntry(JsonObject file) => ParseReserve(file)!=null ||
        Text(Record(file)["label"]).StartsWith("Transfer asset ",StringComparison.Ordinal);

    private string[]? ReserveMembers(ReserveSlot selected, JsonObject file)
    {
        if(selected.Count==0)return null;
        var members=new string[selected.Count];
        foreach(var (id,other) in records)
        {
            if(ParseReserve(other) is not {} slot || slot.Id!=selected.Id)continue;
            if(slot.Count!=selected.Count || slot.Purpose!=selected.Purpose || members[slot.Index-1]!=null ||
                recordsWithIntegrityErrors.Contains(id) || Network(other)!=Network(file) || AssetOf(other).Contract!=null ||
                Text(Header(other)["wallet_id"])!=Text(Header(file)["wallet_id"]) ||
                Text(Header(other)["credential_id"])!=Text(Header(file)["credential_id"]) ||
                Text(Header(other)["vault_id"])!=id)return null;
            members[slot.Index-1]=id;
        }
        return members.All(id=>id!=null) ? members : null;
    }

    private bool ReserveShortcut(System.Text.Json.Nodes.JsonObject file)
    {
        bool reserved=IsReserveEntry(file);
        if (!reserved && Monitoring && Network(file)=="bitcoin" && !testing && !previewRunning &&
            Guid.TryParse(Text(Header(file)["credential_id"]),out var profile) &&
            Guid.TryParse(WalletIdOf(file),out var wallet))
        {
            // An enrolled BTC wallet always starts with its inventory. No new
            // request is made just by opening the page or pressing Copy.
            try { reserved=AddressRegistryClient.Load(profile,wallet)!=null; }
            catch(Exception e) when (e is not OutOfMemoryException) { reserved=true; }
        }
        if(!reserved)return false;
        void Back()=>Navigate("wallets");
        if(Network(file)=="bitcoin" && !testing && !previewRunning && Monitoring &&
            selectedId is {} id && records.GetValueOrDefault(id)==file)
        {
            OpenReceiveRegistry(id,Back);
            return true;
        }
        var body=ProtectionPage("Address reserve","Direct receiving is unavailable for this key.",Back);
        body.Children.Add(ProtectionCard(ProtectionTitle("Receiving request required"),
            T("Use a verified Bitcoin receiving request from the address reserve. Change and transfer keys cannot be shared as receiving addresses."),
            ProtectionActions(ActionButton("Back to Wallets",Back))));
        return true;
    }

    // Use the ordinary create_offline path. A label helps reconstruct a batch
    // after interruption. It is never a certificate or an allocation.
    private void PrepareReserve(string? source, Action back)
    {
        bool demo=source==null;
        if(!Monitoring || (demo ? !CanRehearseProtection : testing || previewRunning))return;
        var file=source==null ? null : records.GetValueOrDefault(source);
        if(!demo && (file==null || !AddressMonitor.Supported(Network(file)) || AssetOf(file).Contract!=null))return;
        string network=file==null ? "bitcoin" : Network(file);
        string wallet=file==null ? "Savings" : Text(Header(file)["metadata"]!["name"]);
        string walletId=file==null ? "" : Text(Header(file)["wallet_id"]);
        var asset=TokenAssets.ForNetwork(network).Single(a=>a.Contract==null);
        var body=ProtectionPage("Prepare addresses",demo?"Synthetic preview · Key creation is locked.":
            wallet+" · "+NetworkLabel(network)+" · Each address uses a separate key.",back);
        if (!demo && (!masterPasswordConfigured || !offlineCreationAvailable || monitorWriteFailed ||
            recordsWithIntegrityErrors.Contains(source!) || !Guid.TryParse(walletId,out var id) || id==Guid.Empty ||
            WalletIdOf(file!)!=walletId || WalletNameOf(file!)!=wallet))
        {
            body.Children.Add(ProtectionCard(ProtectionTitle("Preparation unavailable"),
                T("Check profile protection, storage and the original wallet identity before creating a reserve."),
                ProtectionActions(ActionButton("Back",back))));
            return;
        }
        int used=records.Count;
        int slots=TokenAssets.ForNetwork(network).Length;
        int maximum=Math.Min(10,(512-used)/slots);
        if(maximum<=0)
        {
            body.Children.Add(ProtectionCard(ProtectionTitle("No key slots available"),T("There is not enough room for a complete address and its asset entries.")));
            return;
        }
        var batch=Guid.NewGuid();
        var purpose=new AccessibleComboBox{ItemsSource=network=="bitcoin" ? new[]{"Receive","Change","Transfer destination"} :
            new[]{"Transfer destination"},SelectedIndex=demo?1:0,TrimSelection=true};
        var quantity=new TextBox{Text=Math.Min(4,maximum).ToString(CultureInfo.InvariantCulture),MaxLength=4};
        var left=new StackPanel{Tag="form_body"};
        var right=new StackPanel{Tag="form_body"};
        Field(left,"Purpose",purpose);
        Field(right,"Number of addresses",quantity);
        purpose.Margin=quantity.Margin=new(0);
        var fields=ProtectionColumns(left,right);
        fields.Margin=VerticalBlockPanel.After;
        body.Children.Add(fields);
        if(slots>1)
        {
            var linked=T("Each new address also gets "+string.Join(" and ",TokenAssets.ForNetwork(network).Where(a=>a.Contract!=null).Select(a=>a.Symbol))+
                " entries. They use the same key on this network. Verify all entries before transferring tokens.","Caption");
            linked.Margin=VerticalBlockPanel.After;
            body.Children.Add(linked);
        }
        var note=T("","Caption");
        note.Margin=VerticalBlockPanel.After;
        body.Children.Add(note);
        int Count()=>int.TryParse(quantity.Text,NumberStyles.None,CultureInfo.InvariantCulture,out int n) &&
            n>0 && n<=maximum ? n : 0;
        var password=new PasswordBox{IsEnabled=!demo};
        if(!demo)secrets.Add(password);
        var scope=monitor;
        long epoch=storageEpoch;
        bool Current()=>!demo && !ActivityLocked && Monitoring && !monitorWriteFailed && epoch==storageEpoch &&
            monitor==scope && records.GetValueOrDefault(source!)==file && records.Count==used;
        var create=AsyncButton("Create keys",async()=>{
            int n=Count();
            if(n==0 || !Current() || purpose.SelectedItem is not string use)return;
            string kind=use=="Transfer destination"?"Transfer":use;
            string prefix=$"Reserve {kind} {batch:D}";
            var request=new Dictionary<string,object?>{
                ["action"]="create_offline",["wallet_id"]=walletId,["name"]=wallet,["label"]=prefix,
                ["password"]=password.Password,["recovery_policy"]="strict_pin",["_reserve_batch"]=true,
                ["_batch_assets"]=new[]{asset},["_batch_quantity"]=n
            };
            if(slots>1)request["transfer_tokens"]=true;
            var result=await Run(request,[password],false,progress:m=>{
                if(Text(m["event"])=="key_batch_progress")note.Text=$"Saved {m["completed"]} of {n} keys.";
            });
            password.Clear();
            if(epoch!=storageEpoch || ActivityLocked || scope!=monitor)return;
            await RefreshRecords();
            if(epoch!=storageEpoch || ActivityLocked || scope!=monitor)return;
            var saved=records.Values.Where(r=>Network(r)==network && Text(Header(r)["wallet_id"])==walletId &&
                Text(Record(r)["label"]).StartsWith(prefix+" #",StringComparison.Ordinal)).ToArray();
            if(result?["created"] is JsonArray created)
            {
                var ids=created.OfType<JsonObject>().Select(k=>Text(k["vault_id"])).ToHashSet();
                foreach(var key in saved.Where(r=>ids.Contains(Text(Header(r)["vault_id"]))))
                    monitor.Get(MonitorId(key)).Generated=true;
                await SaveMonitor();
            }
            if(epoch!=storageEpoch || ActivityLocked || scope!=monitor)return;
            var page=ProtectionPage(saved.Length==n?"Keys created":"Check saved keys",
                $"{saved.Length} of {n} visible in this profile · {NetworkLabel(network)} · {use}",()=>Navigate("wallets"));
            var actions=new List<Button>{ActionButton("Open Wallets",()=>Navigate("wallets"),true),ActionButton("Open Backups",()=>Navigate("backups"))};
            if(saved.Length==n)
                actions.Add(ActionButton("Test reserve recovery",()=>ShowAddressAudit(Text(Header(saved[0])["vault_id"]),back)));
            page.Children.Add(ProtectionCard(ProtectionTitle("Allocation locked"),T("Batch "+batch.ToString("D")),
                T(saved.Length==n?"Verify every address and make a full backup. The independent registry must confirm recovery before use.":
                    "Check Wallets before creating any more keys. This partial batch cannot be issued."),
                ProtectionActions(actions.ToArray())));
        },true);
        WizardFlowPage.AddPcPasswordRow(body,password,create);
        var update=WizardFlowPage.BindPcPasswordConfirmation(password,create,()=>Count()>0 && Current());
        void Refresh()
        {
            int n=Count();
            note.Text=n>0 ? $"After creation, {used+n*slots} of 512 key slots would be used. New keys remain unverified." :
                $"Choose between 1 and {maximum} keys. Existing keys will be retained.";
            note.SetResourceReference(ForegroundProperty,n>0?"SecondaryTextBrush":"ErrorBrush");
            update();
        }
        quantity.TextChanged+=(_,_)=>Refresh();
        Refresh();
        FrameForm(body,back,new WizardStep("Choose a reserve",wallet+" · "+NetworkLabel(network)),
            new WizardStep("Verify ownership","Confirm the addresses and their purpose."),
            new WizardStep("Back up and test recovery","Only independently verified keys can be issued."));
    }
}
