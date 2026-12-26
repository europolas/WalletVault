using System.Text.Json.Nodes;
using System.Windows.Controls;

namespace WalletVault;

public partial class MainWindow
{
    // Proposals exist only in the unlocked session that submitted the payment.
    // They never act as approval, fee quotes, or reserve assignments.
    private sealed record MoveOffer(string Source, string Target, string Scope, WalletRoles Pair,
        string Tx, string Recipient, long Epoch, bool Confirmed, bool Reviewed=false);
    private readonly Dictionary<string,MoveOffer> moveOffers = [];
    private void ClearMoveOffers()
    {
        moveOffers.Clear();
        // Never reinterpret a protected draft as an ordinary payment.
        if (pendingSendDraft?.VaultOffer!=null || pendingSendDraft?.Move!=null || pendingSendDraft?.FreshChange==true) pendingSendDraft=null;
        if (sendProviderDraft?.VaultOffer!=null || sendProviderDraft?.Move!=null || sendProviderDraft?.FreshChange==true) sendProviderDraft=null;
    }

    private bool CanEstimateRemainder(MoveOffer offer,JsonObject from) =>
        offer.Pair.AfterPayment=="Prepare" && AssetOf(from).Contract==null &&
        !records.Values.Any(other=>MonitorId(other)==MonitorId(from) && AssetOf(other).Contract!=null);

    private bool CurrentOffer(MoveOffer offer) =>
        Monitoring && !monitorWriteFailed && offer.Epoch==storageEpoch &&
        records.TryGetValue(offer.Source,out var from) && records.TryGetValue(offer.Target,out var to) &&
        RoleGroup(from)==offer.Scope && RoleGroup(to)==offer.Scope &&
        monitor.Roles.GetValueOrDefault(offer.Scope)==offer.Pair &&
        PaymentRole(offer.Source,from)=="Spending" && PaymentRole(offer.Target,to)=="Vault" &&
        !records.Values.Any(file=>MonitorId(file)==offer.Recipient);

    private void TrackMoveOffer(string id,string tx,string recipient)
    {
        // New outgoing activity invalidates any earlier balance review.
        foreach(var key in moveOffers.Where(p=>p.Value.Source==id).Select(p=>p.Key).ToArray())moveOffers.Remove(key);
        if(string.IsNullOrWhiteSpace(recipient) || !records.TryGetValue(id,out var file) ||
            PaymentRole(id,file)!="Spending" || RoleGroup(file) is not {} scope ||
            monitor.Roles[scope] is not { AfterPayment:"Ask" or "Prepare" } pair ||
            !AddressMonitor.Valid(new("Submitted",Network(file),tx,AddressMonitor.Now,"Accepted")))return;
        var targets=records.Where(p=>RoleGroup(p.Value)==scope && MonitorId(p.Value)==pair.Vault &&
            RoleEligible(p.Key,p.Value)).Take(2).ToArray();
        if(targets.Length!=1)return;
        var offer=new MoveOffer(id,targets[0].Key,scope,pair,tx,AddressMonitor.Identity(Network(file),recipient),storageEpoch,false);
        if(!CurrentOffer(offer))return;
        moveOffers[PaymentActivityKey(id,tx)]=offer;
    }

    private void ConfirmMoveOffer(string id,string tx)
    {
        var key=PaymentActivityKey(id,tx);
        if(!moveOffers.TryGetValue(key,out var offer) || offer.Confirmed)return;
        if(!CurrentOffer(offer)){moveOffers.Remove(key);return;}
        moveOffers[key]=offer with { Confirmed=true };
        QueueActivityRefresh();
    }

    private void ShowMoveOffers(StackPanel body,Action back)
    {
        foreach(var (key,offer) in moveOffers.ToArray())
        {
            if(!offer.Confirmed || !CurrentOffer(offer))continue;
            var from=records[offer.Source];
            var to=records[offer.Target];
            bool prepared=offer.Reviewed || offer.Pair.AfterPayment=="Prepare";
            var elements=new List<System.Windows.UIElement>{
                ProtectionTitle(prepared?"Review remaining funds":"Move remaining funds to Vault?"),
                T(WalletNameOf(from)+" · "+NetworkLabel(Network(from))+" · "+RecordNameOf(from)),
                T("Confirmed payment · "+offer.Tx,"Caption")
            };
            if(prepared)
            {
                elements.Add(ProtectionColumns(T("Spending · "+BalanceDisplay(from)),T("Vault · "+RecordNameOf(to))));
                elements.Add(T(Text(Record(to)["address"])));
            }
            elements.Add(T(CanEstimateRemainder(offer,from)
                ? "Review in Send Crypto estimates Max after the fee for your existing Vault. Adjust the amount to leave funds for tokens or other payments. Approval is required."
                : "Uses your existing Vault address. Choose the amount and check the fee in Send Crypto. A separate approval is required.","Caption"));
            var review=AsyncButton(prepared?"Review in Send Crypto":"Review transfer",async()=>{
                if(!moveOffers.TryGetValue(key,out var active) || active!=offer || !CurrentOffer(offer))return;
                if(!prepared){moveOffers[key]=offer with { Reviewed=true };back();return;}
                await OpenMoveDraft(key,offer);
            },true);
            review.IsEnabled=!prepared || !testing && !previewRunning;
            elements.Add(ProtectionActions(review,ActionButton("Not now",()=>{moveOffers.Remove(key);QueueActivityRefresh();back();})));
            if(prepared)elements.Add(ProtectionActions(ActionButton("Use a fresh destination",()=>ShowTransferReserve(key,offer,back))));
            body.Children.Add(ProtectionCard(elements.ToArray()));
        }
    }

    private async Task OpenMoveDraft(string key,MoveOffer offer)
    {
        if(testing || previewRunning || !offer.Confirmed || !CurrentOffer(offer) ||
            !moveOffers.TryGetValue(key,out var current) || offer!=current || !moveOffers.Remove(key))return;
        var destination=Text(Record(records[offer.Target])["address"]);
        selectedId=offer.Source;
        pendingSendDraft=new(offer.Source,storageEpoch,destination,"",AssetOf(records[offer.Source]).Symbol,false,null,false,"",VaultOffer:offer);
        await OpenSendCrypto();
    }
}
