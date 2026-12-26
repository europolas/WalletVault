using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;

namespace WalletVault;

public partial class MainWindow
{
    // A transfer is initiated only from a confirmed outgoing payment. Never
    // persist a private SSH key in a draft, the profile or its history.
    private sealed record RegisteredMove(MoveOffer Offer,Guid Profile,Guid Wallet,Guid Generation,
        Guid Batch,string Commitment,Guid Request,Guid Member,string Address,ulong Revision,uint FactorEpoch,
        string[] Order,string[] Previous)
    {
        internal string Step=>Order[Previous.Length];
        internal string Progress=>$"Step {Previous.Length+1} of {Order.Length} · "+string.Join(" → ",Order);
    }

    private string? SenderFor(string nativeId,string step)
    {
        if(!records.TryGetValue(nativeId,out var source) || !verified.Contains(nativeId) ||
           recordsWithIntegrityErrors.Contains(nativeId) || AssetOf(source).Contract!=null)return null;
        if(step==AssetOf(source).Symbol || step=="Activate" && Network(source)=="tron")return nativeId;
        var token=TokenAssets.ForNetwork(Network(source)).SingleOrDefault(a=>a.Symbol==step && a.Contract!=null);
        if(token==null)return null;
        // A shared symbol, a wallet name or a lookalike contract is not a key.
        var matches=records.Where(kv=>Network(kv.Value)==Network(source) && MonitorId(kv.Value)==MonitorId(source) &&
            AssetOf(kv.Value).Matches(RecipientToken(token))).Take(2).ToArray();
        if(matches.Length!=1)return null;
        var (id,file)=matches[0];
        bool related=ParseReserve(source) is {Purpose:"Transfer"}
            ? Text(Record(file)["label"])==$"Transfer asset {nativeId} {step}" : !IsReserveEntry(file);
        return verified.Contains(id) && !recordsWithIntegrityErrors.Contains(id) && related &&
            WalletIdOf(source)==WalletIdOf(file) && Text(Header(source)["credential_id"])==Text(Header(file)["credential_id"]) ? id : null;
    }

    private async Task OpenTransferStep(RegisteredMove move)
    {
        string id=SenderFor(move.Offer.Source,move.Step)??throw new InvalidDataException();
        selectedId=id;
        pendingSendDraft=new(id,storageEpoch,move.Address,move.Step=="Activate"?"0.000001":"",AssetOf(records[id]).Symbol,false,null,false,"",move);
        await OpenSendCrypto();
    }

    // Integer comparisons avoid rounding a fee down to the next cent.
    private static bool WithinLimits(System.Numerics.BigInteger amount,int decimals,decimal usd,
        System.Numerics.BigInteger fee,int nativeDecimals,decimal nativeUsd,int bps,int cents,bool activation,int minimumCents=0)
    {
        if(amount<=0 || usd<=0 || fee<=0 || nativeUsd<=0 || bps<=0 || cents<=0)return false;
        var (v,d)=PriceQuotes.Fraction(usd);
        if(minimumCents<0 || !activation && amount*v*100<minimumCents*d*System.Numerics.BigInteger.Pow(10,decimals))return false;
        var (f,q)=PriceQuotes.Fraction(nativeUsd);
        var scale=q*System.Numerics.BigInteger.Pow(10,nativeDecimals);
        return fee*f*100<=cents*scale && (activation ||
            fee*f*10000*d*System.Numerics.BigInteger.Pow(10,decimals)<=amount*v*bps*scale);
    }

    private bool WithinOfferLimits(MoveOffer offer,bool activation,RecipientAsset asset,JsonObject prepared)
    {
        if(offer.Pair.AfterPayment!="Prepare")return true;
        var native=NativeAsset(asset.Network);
        var s=prepared["summary"];
        return prices.Cached(asset) is {Fresh:true} price && prices.Cached(native) is {Fresh:true} gas &&
            ExactUnits(Text(s?["amount"]),asset.Decimals) is {} amount &&
            ExactUnits(Text(s?["fee"]),native.Decimals) is {} fee &&
            ExactUnits(Text(prepared["supplement"]?["extra_fee"]),native.Decimals) is {} extra &&
            WithinLimits(amount,asset.Decimals,price.Usd,fee+extra,native.Decimals,gas.Usd,
                offer.Pair.FeeBasisPoints??50,offer.Pair.FeeCents??250,activation,offer.Pair.MinimumCents??0);
    }

    private static bool SameMoveQuote(JsonObject reviewed,JsonObject latest,string network)
    {
        if(reviewed["summary"] is not JsonObject old || latest["summary"] is not JsonObject current ||
            reviewed["supplement"] is not JsonObject cost || !JsonNode.DeepEquals(cost,latest["supplement"]))return false;
        foreach(string name in new[]{"network","symbol","recipient","amount","contract","fee","fee_symbol","energy_limit","bandwidth_estimate","activation_estimate"})
            if(!JsonNode.DeepEquals(old[name],current[name]))return false;
        if(network=="tron")return (long?)old["expires_unix_ms"]>DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()+15000;
        return reviewed["plan"] is JsonObject plan && JsonNode.DeepEquals(plan,latest["plan"]);
    }

    private static string MoveTx(string tx)=>(tx.StartsWith("0x",StringComparison.OrdinalIgnoreCase) ? tx[2..] : tx).ToLowerInvariant();

    private AddressRegistryClient MoveRegistry(MoveOffer offer)
    {
        if (testing || previewRunning || !offer.Confirmed || !CurrentOffer(offer))throw new InvalidDataException();
        return TransferRegistry(offer.Source);
    }

    private AddressRegistryClient TransferRegistry(string id)
    {
        if(testing || previewRunning || !Monitoring || monitorWriteFailed || !records.TryGetValue(id,out var source) ||
            !RoleEligible(id,source))throw new InvalidDataException();
        var profile=Guid.Parse(Text(Header(source)["credential_id"]));
        var wallet=Guid.Parse(WalletIdOf(source));
        var client=AddressRegistryClient.Load(profile,wallet,Network(source)) ?? throw new InvalidDataException();
        if(client.Remote!=(core.Remote!=null) || (core.Remote==null && core.RemoteRequired) ||
            client.Mode!=(standardProtection?"Standard":"Maximum"))throw new InvalidDataException();
        return client;
    }

    private bool CurrentDestination(RegisteredMove move,AddressRegistryClient client)
    {
        string id=move.Member.ToString("D");
        if(client.Profile!=move.Profile || client.Wallet!=move.Wallet || client.Generation!=move.Generation ||
            client.Batch!=move.Batch || client.Commitment!=move.Commitment || client.Purpose!="Transfer" ||
            client.TransferId(Guid.Parse(move.Offer.Source),MoveTx(move.Offer.Tx))!=move.Request ||
            !records.TryGetValue(id,out var target) || !verified.Contains(id) ||
            ParseReserve(target) is not {Purpose:"Transfer",Count:>0} slot || slot.Id!=move.Batch ||
            ReserveMembers(slot,target)==null || Network(target)!=client.Network || RoleGroup(target)!=move.Offer.Scope ||
            Text(Header(target)["credential_id"])!=move.Profile.ToString("D") ||
            Text(Record(target)["address"])!=move.Address ||
            (ulong?)Header(target)["revision"]!=move.Revision || (uint?)Header(target)["factor_epoch"]!=move.FactorEpoch)
            return false;
        var seen=Observations(target);
        if(seen.Signed || seen.Declared!=0 || seen.Evidence!=null || seen.Proofs.Count!=0 ||
            seen.Events.Any(e=>e.Kind!="Receipt" || e.Network!=client.Network || !move.Previous.Contains(MoveTx(e.Tx))))return false;
        if(!client.Orders().Any(o=>o.SequenceEqual(move.Order)) || move.Previous.Length>=move.Order.Length ||
           move.Order.Any(a=>SenderFor(move.Offer.Source,a)==null || SenderFor(id,a)==null))return false;
        // Allow only independently verified catalog records at this exact
        // destination. Never strand a token on a native-only entry.
        return records.Where(p=>MonitorId(p.Value)==MonitorId(target)).All(p=>p.Key==id ||
            AssetOf(p.Value).Contract!=null && Network(p.Value)==client.Network &&
            Text(Record(p.Value)["label"])==$"Transfer asset {id} {AssetOf(p.Value).Symbol}" &&
            WalletIdOf(p.Value)==WalletIdOf(target) && Text(Header(p.Value)["credential_id"])==move.Profile.ToString("D") &&
            !recordsWithIntegrityErrors.Contains(p.Key));
    }

    private void ShowTransferReserve(string key, MoveOffer offer,Action back)
    {
        if (!offer.Confirmed || !CurrentOffer(offer))return;
        var source=records[offer.Source];
        var body=ProtectionPage("Use a fresh destination",NetworkLabel(Network(source))+" · "+RecordNameOf(source),back);
        var fields=new VerticalBlockPanel();
        body.Children.Add(fields);
        var status=T("An independently certified Transfer reserve is required. Reserving an address does not send funds.");
        fields.Children.Add(status);
        var choices=new Dictionary<string,CheckBox>();
        var network=Network(source);
        void Choice(string step,string name,bool selected)
        {
            var choice=new CheckBox{Content=name,IsChecked=selected,IsEnabled=SenderFor(offer.Source,step)!=null};
            choices.Add(step,choice);
            fields.Children.Add(choice);
        }
        if(network=="tron")Choice("Activate","Activate with 0.000001 TRX before USDT",false);
        if(network!="bitcoin")
        {
            foreach(var symbol in new[]{"USDC","USDT"})
                if(TokenAssets.ForNetwork(network).Any(a=>a.Symbol==symbol))Choice(symbol,symbol,false);
            Choice(AssetOf(source).Symbol,AssetOf(source).Symbol+" last",true);
            fields.Children.Add(T("Each step needs your approval. Tokens require verified entries at both addresses on this network. Unselected balances and existing permissions stay at the source.","Caption"));
        }
        else fields.Children.Add(T("Use Max to move the remaining spendable Bitcoin without change.","Caption"));
        fields.Children.Add(T("Cancel keeps this address assigned. Check the fee before every step.","Caption"));
        WizardFlowPage? wizard=null;
        bool Active()=>ReferenceEquals(PageHost.Content,wizard) && moveOffers.GetValueOrDefault(key)==offer && CurrentOffer(offer);
        Button? allocate=null;
        allocate=AsyncButton("Reserve address",async()=>{
            if (!Active() || testing || previewRunning || !allocate!.IsEnabled)return;
            allocate.IsEnabled=false;
            try
            {
                var client=MoveRegistry(offer);
                string[] order=network=="bitcoin" ? ["BTC"] : choices.Where(kv=>kv.Value.IsChecked==true).Select(kv=>kv.Key).ToArray();
                if(!client.Orders().Any(o=>o.SequenceEqual(order)) || order.Any(a=>SenderFor(offer.Source,a)==null))
                {
                    status.Text="Select at least one verified asset. Activation is available only with USDT.";
                    allocate.IsEnabled=true;
                    return;
                }
                foreach(var choice in choices.Values)choice.IsEnabled=false;
                var request=client.TransferId(Guid.Parse(offer.Source),MoveTx(offer.Tx));
                status.Text="Checking the registered destination…";
                var result=core.Remote is {} remote
                    ? await remote.QueryRegistryAsync(client,request,default)
                    : await client.Query(request,default);
                if(!Active())return;
                var move=new RegisteredMove(offer,client.Profile,client.Wallet,client.Generation,client.Batch,client.Commitment,
                    request,(Guid)result["vault"]!,Text(result["address"]),(ulong)result["key_revision"]!,(uint)result["epoch"]!,order,[]);
                if(client!=MoveRegistry(offer) || !CurrentDestination(move,client))throw new InvalidDataException();
                moveOffers.Remove(key);
                await OpenTransferStep(move);
            }
            catch(Exception e) when (e is not OutOfMemoryException)
            {
                if(!Active())return;
                foreach(var (step,choice) in choices)choice.IsEnabled=SenderFor(offer.Source,step)!=null;
                status.Text="Destination unavailable. Check that the selected assets have verified entries at the assigned address. Verify the complete Transfer reserve and the registry connection. Retrying this payment requests the same address.";
                status.SetResourceReference(ForegroundProperty,"ErrorBrush");
                allocate.IsEnabled=true;
            }
        },true);
        allocate.IsEnabled=!testing && !previewRunning;
        fields.Children.Add(ProtectionActions(allocate));
        wizard=FrameForm(body,back,new WizardStep("Choose a verified address","Only the next unused address can be assigned."),
            new WizardStep("Review the transfer","Check the full destination, amount and network fee before approval."));
    }

    private async Task<bool> ValidateMove(RegisteredMove move,string id,string recipient,string? tx=null)
    {
        try
        {
            if(SenderFor(move.Offer.Source,move.Step)!=id || move.Address!=recipient)return false;
            var client=MoveRegistry(move.Offer);
            if(!CurrentDestination(move,client))return false;
            if(tx==null)
            {
                string[]? previous=move.Previous.Length==0?null:move.Previous;
                var data=core.Remote is {} remote ? await remote.QueryRegistryAsync(client,move.Request,default,previous:previous)
                    : previous==null ? await client.Query(move.Request,default) : await client.ResumeAsync(move.Request,previous,default);
                if(previous!=null && !JsonNode.DeepEquals(data["steps"],System.Text.Json.JsonSerializer.SerializeToNode(move.Order)))return false;
                if((Guid?)data["vault"]!=move.Member || Text(data["address"])!=move.Address ||
                    (ulong?)data["key_revision"]!=move.Revision || (uint?)data["epoch"]!=move.FactorEpoch)return false;
            }
            else
            {
                var attempt=new AddressRegistryClient.Attempt(move.Request,move.Member,MoveTx(tx),Order:move.Order,Previous:move.Previous);
                if(core.Remote is {} remote)await remote.QueryRegistryAsync(client,null,default,attempt);
                else await client.AttemptAsync(attempt,default);
            }
            return client==MoveRegistry(move.Offer) && CurrentDestination(move,client);
        }
        catch(Exception e) when(e is not OutOfMemoryException){return false;}
    }
}
