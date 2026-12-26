using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;

namespace WalletVault;

public partial class MainWindow
{
    private sealed record ChangeSlot(string Source,long Epoch,Guid Generation,Guid Batch,Guid Member,
        Guid Request,string Commitment,string Intent,string Address,ulong Revision,uint FactorEpoch);

    private AddressRegistryClient ChangeRegistry(string id)
    {
        if(!Monitoring || testing || previewRunning || monitorWriteFailed || !records.TryGetValue(id,out var source) ||
           Network(source)!="bitcoin" || !RoleEligible(id,source))throw new InvalidDataException();
        var client=AddressRegistryClient.Load(Guid.Parse(Text(Header(source)["credential_id"])),
            Guid.Parse(WalletIdOf(source)),"bitcoin",change:true) ?? throw new InvalidDataException();
        if(client.Remote!=(core.Remote!=null) || core.Remote==null && core.RemoteRequired ||
            client.Mode!=(standardProtection?"Standard":"Maximum"))throw new InvalidDataException();
        return client;
    }

    private int CheckChange(ChangeSlot slot,AddressRegistryClient client)
    {
        var id=slot.Member.ToString("D");
        if(slot.Epoch!=storageEpoch || client.Generation!=slot.Generation || client.Batch!=slot.Batch ||
           client.Commitment!=slot.Commitment || client.ChangeId(slot.Intent)!=slot.Request ||
           !records.TryGetValue(id,out var target) || ParseReserve(target) is not {Purpose:"Change",Count:>0} label ||
           label.Id!=slot.Batch || Network(target)!="bitcoin" || !verified.Contains(id) ||
           ReserveMembers(label,target) is not {} members || !members.All(verified.Contains) ||
           WalletIdOf(target)!=client.Wallet.ToString("D") || Text(Header(target)["credential_id"])!=client.Profile.ToString("D") ||
           (ulong?)Header(target)["revision"]!=slot.Revision || (uint?)Header(target)["factor_epoch"]!=slot.FactorEpoch ||
           Text(Record(target)["address"])!=slot.Address || records.Values.Count(x=>MonitorId(x)==MonitorId(target))!=1 ||
           Observations(target) is not {Signed:false,Declared:0,Evidence:null,Events.Count:0})throw new InvalidDataException();
        return label.Count;
    }

    private async Task<ChangeSlot> BindChange(string id,JsonObject prepared,CancellationToken cancel)
    {
        var epoch=storageEpoch;
        var client=ChangeRegistry(id);
        var intent=Text(prepared["change_intent"]);
        var request=client.ChangeId(intent);
        var data=core.Remote is {} remote
            ? await remote.QueryRegistryAsync(client,request,cancel,intent:intent)
            : await client.Query(request,cancel,intent:intent);
        cancel.ThrowIfCancellationRequested();
        if(epoch!=storageEpoch || client!=ChangeRegistry(id))throw new InvalidDataException();
        var slot=new ChangeSlot(id,epoch,client.Generation,client.Batch,(Guid)data["vault"]!,request,
            client.Commitment,intent,Text(data["address"]),(ulong)data["key_revision"]!,(uint)data["epoch"]!);
        int count=CheckChange(slot,client);
        var summary=prepared["summary"]!;
        var plan=prepared["plan"]!["transfer"]!;
        if(Text(prepared["plan"]!["kind"])!="bitcoin" || Text(summary["network"])!="bitcoin" ||
            Text(summary["recipient"])==slot.Address || Text(plan["from"])==slot.Address ||
            Text(plan["to"])!=Text(summary["recipient"]) || plan["registered_change"]!=null ||
            (ulong?)plan["change_satoshis"] is not >0)throw new InvalidDataException();
        plan["registered_change"]=new JsonObject{
            ["batch"]=slot.Batch,["generation"]=slot.Generation,["request"]=slot.Request,["member"]=slot.Member,
            ["commitment"]=slot.Commitment,["intent"]=slot.Intent,["count"]=count,["address"]=slot.Address
        };
        summary["change_address"]=slot.Address;
        return slot;
    }

    private async Task<bool> ClaimChange(ChangeSlot slot,string tx)
    {
        try
        {
            var client=ChangeRegistry(slot.Source);
            CheckChange(slot,client);
            var attempt=new AddressRegistryClient.Attempt(slot.Request,slot.Member,MoveTx(tx));
            if(core.Remote is {} remote)await remote.QueryRegistryAsync(client,null,default,attempt);
            else await client.AttemptAsync(attempt,default);
            CheckChange(slot,ChangeRegistry(slot.Source));
            return true;
        }
        catch(Exception ex) when(ex is not OutOfMemoryException){return false;}
    }

    private void ShowChangeStatus(string id,Action back)
    {
        if(!Monitoring || !records.TryGetValue(id,out var source) || Network(source)!="bitcoin")return;
        var body=ProtectionPage("Bitcoin change","Check an assignment after an interrupted payment.",back);
        var host=PageHost.Content;
        var epoch=storageEpoch;
        var input=new TextBox{MinHeight=32};
        var status=T("Use the request ID shown during payment review. Checking never sends a payment.");
        var fields=new StackPanel{Tag="form_body"};
        Field(fields,"Change request ID",input);
        input.Margin=new(0);
        bool Current()=>epoch==storageEpoch && ReferenceEquals(PageHost.Content,host) && Monitoring;
        Button? check=null;
        check=AsyncButton("Check registry",async()=>{
            if(!Current() || !check!.IsEnabled || !Guid.TryParseExact(input.Text.Trim(),"D",out var request))return;
            check.IsEnabled=input.IsEnabled=false;
            try
            {
                var client=ChangeRegistry(id);
                var value=core.Remote is {} remote ? await remote.QueryRegistryAsync(client,request,default,statusOnly:true)
                    :await client.TransferStatus(request,default);
                if(!Current())return;
                if(client!=ChangeRegistry(id))throw new InvalidDataException();
                var tx=Text(value["tx"]);
                status.Text="Change address\n"+Text(value["address"])+"\n\nRegistry · "+Text(value["state"])+
                    (tx.Length>0?"\nTransaction ID · "+tx+"\nCheck Transactions before taking further action.":"\nNo recorded submission. The address remains assigned.");
            }
            catch(Exception e) when(e is not OutOfMemoryException)
            {if(Current())status.Text="Could not verify this assignment. Check the ID and registration. Do not retry the payment based on this result.";}
            finally{if(Current()){input.IsEnabled=true;check.IsEnabled=!testing && !previewRunning;}}
        },true);
        check.IsEnabled=false;
        input.TextChanged+=(_,_)=>check.IsEnabled=!testing && !previewRunning && Guid.TryParseExact(input.Text.Trim(),"D",out var req) && req!=Guid.Empty;
        body.Children.Add(ProtectionCard(fields,status,ProtectionActions(check,
            ActionButton("Transactions",()=>{historyFilter=id;Navigate("history");}))));
    }
}
