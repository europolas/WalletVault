using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;

namespace WalletVault;

public partial class MainWindow
{
    private bool HasTransferRegistry(JsonObject file)
    {
        if(testing || previewRunning || !Guid.TryParse(Text(Header(file)["credential_id"]),out var profile) ||
            !Guid.TryParse(WalletIdOf(file),out var wallet))return false;
        return File.Exists(AddressRegistryClient.Location(profile,wallet,Network(file)));
    }

    // A provider can report an observation. It must not be used to authorize
    // a spend, or to change the independent registry's confirmation state.
    private static string TransferObservation(JsonObject history,RecipientAsset asset,string address,string tx)
    {
        if(history["mainnet_verified"]?.GetValue<bool>()!=true || Text(history["network"])!=asset.Network ||
            Text(history["address"])!=address || Text(history["symbol"])!=asset.Symbol || !TokenAssets.ForNetwork(asset.Network).Any(a=>RecipientToken(a).Matches(asset)) ||
            history["entries"] is not JsonArray entries || tx.Length!=64 || !tx.All(char.IsAsciiHexDigit))
            throw new InvalidDataException();
        var rows=entries.OfType<JsonObject>().Where(e=>MoveTx(Text(e["txid"]))==tx).Take(2).ToArray();
        if(rows.Length==0)return "No match in the provider’s recent history. The result remains unknown.";
        if(rows.Length!=1 || Text(rows[0]["direction"])!="Sent" || Text(rows[0]["symbol"])!=asset.Symbol)
            throw new InvalidDataException();
        if(StarterGuideContent.ConfirmedTransfer(history,rows[0],asset.Network,address,asset.Symbol,asset.Decimals)==21)
            return "The provider reports a confirmed outgoing transfer.";
        return Text(rows[0]["state"]) switch
        {
            "Failed"=>"The provider reports a failed transaction. Review it in Transactions.",
            "Pending" or "Confirming"=>"The provider reports a pending transfer.",
            _=>"The provider did not establish confirmation."
        };
    }

    // Only the registry may associate an origin with a claim. This path can
    // neither issue an address nor sign, broadcast or retry a transaction.
    private void ShowTransferStatus(string id,string origin,Action back)
    {
        var epoch=storageEpoch;
        if(!Monitoring || !records.TryGetValue(id,out var source) || !RoleEligible(id,source))return;
        var network=Network(source);
        var body=ProtectionPage("Transfer status",NetworkLabel(network)+" · "+RecordNameOf(source),back);
        var host=PageHost.Content;
        bool Active()=>ReferenceEquals(PageHost.Content,host) && Monitoring && storageEpoch==epoch &&
            records.GetValueOrDefault(id)==source && RoleEligible(id,source) && !monitorWriteFailed;
        var result=T("Check the registered transfer for this original payment. This does not reserve an address or send funds.");
        var tx=T("");
        tx.Visibility=Visibility.Collapsed;
        string? transferId=null;
        var observed=T("","Caption");
        observed.Visibility=Visibility.Collapsed;
        string checkId=id;
        RegisteredMove? remaining=null;
        Button? check=null,compare=null,resume=null;
        resume=AsyncButton("Continue remaining",async()=>{
            if(!Active() || remaining is not {} move || !resume!.IsEnabled || !check!.IsEnabled || testing || previewRunning)return;
            resume.IsEnabled=check.IsEnabled=compare!.IsEnabled=false;
            var sender=SenderFor(id,move.Step);
            if(sender!=null && await ValidateMove(move,sender,move.Address) && Active())
            {
                await OpenTransferStep(move);
                return;
            }
            if(!Active())return;
            result.Text="Could not verify the next step. Check both asset entries and the registry again. No payment was sent.";
            resume.Visibility=Visibility.Collapsed;
            check.IsEnabled=compare.IsEnabled=true;
        },true);
        resume.Visibility=Visibility.Collapsed;
        compare=AsyncButton("Check network",async()=>{
            if(!Active() || testing || previewRunning || !compare!.IsEnabled || transferId==null)return;
            if(!monitor.AllowChecks || !providers.TryGetValue(network,out var provider) || provider.ProviderId=="disabled")
            {
                observed.Text="Enable additional history checks and a network provider first.";
                return;
            }
            compare.IsEnabled=false;
            check!.IsEnabled=false;
            observed.Text="Reading recent history…";
            try
            {
                var history=await ReadCore(new(){["action"]="address_history",["vault_id"]=checkId,
                    ["endpoint"]=provider.ResolveEndpoint(),["tron_api_key"]=provider.TronHeader?provider.ApiKey:null,
                    ["cursor"]=null},default,observeGuide:false);
                if(!Active() || !monitor.AllowChecks)return;
                observed.Text=TransferObservation(history,AssetOf(records[checkId]),Text(Record(source)["address"]),transferId);
            }
            catch(Exception e) when(e is not OutOfMemoryException)
            {
                if(Active())observed.Text="Could not verify the network response. The registry has not changed.";
            }
            finally{if(Active())compare.IsEnabled=check.IsEnabled=true;}
        });
        compare.Visibility=Visibility.Collapsed;
        check=AsyncButton("Check registry",async()=>{
            if(!Active() || !check!.IsEnabled || testing || previewRunning)return;
            check.IsEnabled=false;
            tx.Visibility=compare.Visibility=observed.Visibility=Visibility.Collapsed;
            transferId=null;
            checkId=id;
            remaining=null;
            resume.Visibility=Visibility.Collapsed;
            result.Text="Reading the registry…";
            try
            {
                var client=TransferRegistry(id);
                var request=client.TransferId(Guid.Parse(id),MoveTx(origin));
                var current=core.Remote is {} remote
                    ? await remote.QueryRegistryAsync(client,request,default,statusOnly:true)
                    : await client.TransferStatus(request,default);
                if(!Active())return;
                if(client!=TransferRegistry(id))throw new InvalidDataException();
                string state=Text(current["state"]);
                result.Text=state switch
                {
                    "Issued"=>"Address assigned. No submission attempt has been recorded.",
                    "Retired"=>"Address retired. It cannot be assigned again.",
                    "Confirmed"=>"The registry recorded confirmation. Check the current network status in Transactions.",
                    "NeedsReview"=>"Confirmation disputed. Review this transaction before taking any action.",
                    _=>"Submission attempt recorded. The result is unknown. Check Transactions before taking any action."
                };
                if(current["tx"] is {} value)
                {
                    tx.Text="Transfer transaction ID\n"+(network is "ethereum" or "base" or "arbitrum"?"0x":"")+Text(value);
                    transferId=Text(value);
                    if(current["steps"] is JsonArray steps && current["earlier"] is JsonArray earlier)
                    {
                        var order=steps.Select(Text).ToArray();
                        var previous=earlier.Select(Text).Append(transferId).ToArray();
                        string last=order[previous.Length-1];
                        checkId=SenderFor(id,last)??throw new InvalidDataException();
                        tx.Text=$"Step {previous.Length} of {order.Length} · "+string.Join(" → ",order)+"\n"+Text(current["address"])+"\n"+tx.Text;
                        if(state=="Confirmed" && previous.Length<order.Length && RoleGroup(source) is {} scope &&
                            monitor.Roles.GetValueOrDefault(scope) is {} pair && PaymentRole(id,source)=="Spending")
                        {
                            var vaults=records.Where(kv=>RoleGroup(kv.Value)==scope && MonitorId(kv.Value)==pair.Vault &&
                                RoleEligible(kv.Key,kv.Value)).Take(2).ToArray();
                            if(vaults.Length==1)
                            {
                                // Only an already confirmed registry prefix can resume. Never issue here.
                                var offer=new MoveOffer(id,vaults[0].Key,scope,pair,origin,"",epoch,true,true);
                                remaining=new(offer,client.Profile,client.Wallet,client.Generation,client.Batch,client.Commitment,
                                    request,(Guid)current["vault"]!,Text(current["address"]),(ulong)current["key_revision"]!,
                                    (uint)current["epoch"]!,order,previous);
                                result.Text=last+" confirmed. Next: "+remaining.Step+". Review the new balance and fee before approval.";
                                resume.Visibility=Visibility.Visible;
                                resume.IsEnabled=true;
                            }
                        }
                    }
                    observed.Text="Checking the network shares the source address with your configured provider.";
                    tx.Visibility=compare.Visibility=observed.Visibility=Visibility.Visible;
                }
            }
            catch(Exception e) when(e is not OutOfMemoryException)
            {
                if(Active())result.Text="No matching transfer could be verified. Check the registration and connection. Do not retry a payment based on this result.";
            }
            finally{if(Active())check.IsEnabled=true;}
        },true);
        check.IsEnabled=!testing && !previewRunning;
        body.Children.Add(ProtectionCard(ProtectionTitle("Original payment"),T(origin),result,tx,observed,
            ProtectionActions(check,compare,resume,ActionButton("Transactions",()=>{historyFilter=id;Navigate("history");}))));
    }
}
