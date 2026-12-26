using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;

namespace WalletVault;

public partial class MainWindow
{
    private sealed record RoleChoice(string Id,string Identity,string Caption,string Address)
    {
        public override string ToString()=>Caption;
    }

    private string? RoleGroup(JsonObject file)
    {
        string network=Network(file);
        return AddressMonitor.Supported(network) && AssetOf(file).Contract==null &&
            Guid.TryParse(WalletIdOf(file),out var wallet) && wallet!=Guid.Empty
            ? AddressMonitor.RoleScope(wallet,network) : null;
    }

    private bool RoleEligible(string id, JsonObject file) => verified.Contains(id) &&
        !recordsWithIntegrityErrors.Contains(id) && !IsReserveEntry(file) && RoleGroup(file)!=null;

    private string AssignedRole(JsonObject file)=>Monitoring && RoleGroup(file) is {} group && monitor.Roles.TryGetValue(group,out var roles)
        ? roles.Role(MonitorId(file)) : "";

    private string PaymentRole(string id, JsonObject file)
    {
        if (!Monitoring || monitorWriteFailed || !RoleEligible(id,file) || RoleGroup(file) is not {} scope ||
            !monitor.Roles.TryGetValue(scope,out var roles)) return "";
        // A missing, changed or unverified peer cannot promote another source.
        var identities=records.Where(p=>RoleGroup(p.Value)==scope && RoleEligible(p.Key,p.Value))
            .Select(p=>MonitorId(p.Value)).ToHashSet();
        return identities.Contains(roles.Vault) && identities.Contains(roles.Spending)
            ? roles.Role(MonitorId(file)) : "";
    }

    private void ShowWalletRoles(Action back)
    {
        if(!Monitoring)return;
        var body=ProtectionPage("Vault and spending","Choose the default source for everyday payments.",back);
        var host=PageHost.Content;
        var owner=monitor;
        var groups=records.Where(p=>RoleEligible(p.Key,p.Value)).GroupBy(p=>RoleGroup(p.Value)!)
            .Where(g=>g.Select(p=>MonitorId(p.Value)).Distinct().Count()>=2).ToArray();
        if(groups.Length==0)
        {
            body.Children.Add(ProtectionCard(ProtectionTitle("Two verified addresses required"),
                T("Verify two different native BTC, ETH or TRX addresses in the same wallet and network this session. Roles stay separate for each network."),
                ProtectionActions(ActionButton("Back",back))));
            return;
        }
        var group=new AccessibleComboBox{ItemsSource=groups.Select(g=>WalletNameOf(g.First().Value)+" · "+NetworkLabel(Network(g.First().Value))).ToArray(),TrimSelection=true};
        var vault=new AccessibleComboBox{TrimSelection=true};
        var spend=new AccessibleComboBox{TrimSelection=true};
        var suggest=new CheckBox{Content="Suggest Spending first for new payments",IsChecked=true};
        var after=new AccessibleComboBox{ItemsSource=new[]{"Monitor only","Ask after payment","Prepare automatically"},SelectedIndex=0,TrimSelection=true};
        var pct=new TextBox{MaxLength=6};
        var usd=new TextBox{MaxLength=10};
        var limits=new StackPanel{Tag="form_body"};
        Field(limits,"Fee per transfer (% of value)",pct);
        Field(limits,"Maximum fee per transfer (USD)",usd);
        var minimum=new TextBox{MaxLength=10};
        Field(limits,"Minimum transfer value (USD, optional)",minimum);
        minimum.Margin=new(0);
        bool NoMinimum()=>string.IsNullOrWhiteSpace(minimum.Text);
        int? Limit(TextBox input,int max) => ExactUnits(input.Text.Trim().Replace(',','.'),2) is {} v && v>0 && v<=max ? (int)v : null;
        bool GoodLimits()=>after.SelectedIndex!=2 || (Limit(pct,10000)!=null && Limit(usd,100000000)!=null && (NoMinimum() || Limit(minimum,100000000)!=null));
        var note=T("","Caption");
        StackPanel Entry(string caption,AccessibleComboBox selector)
        {
            var panel=new StackPanel{Tag="form_body"};
            Field(panel,caption,selector);
            selector.Margin=new(0);
            return panel;
        }
        bool Current()=>Monitoring && ReferenceEquals(monitor,owner) && ReferenceEquals(host,PageHost.Content);
        bool Pair(out RoleChoice a,out RoleChoice b)
        {
            a=(vault.SelectedItem as RoleChoice)!;
            b=(spend.SelectedItem as RoleChoice)!;
            if(a==null || b==null || a.Identity==b.Identity || group.SelectedIndex<0)return false;
            var scope=groups[group.SelectedIndex].Key;
            foreach(var row in new[]{a,b})
                if(!records.TryGetValue(row.Id,out var file) || !RoleEligible(row.Id,file) ||
                    RoleGroup(file)!=scope || MonitorId(file)!=row.Identity || Text(Record(file)["address"])!=row.Address)return false;
            return true;
        }
        async Task Commit(bool remove)
        {
            if(!Current() || group.SelectedIndex<0)return;
            var scope=groups[group.SelectedIndex].Key;
            owner.Roles.TryGetValue(scope,out var previous);
            if(remove)owner.Roles.Remove(scope);
            else if(GoodLimits() && Pair(out var a,out var b))owner.Roles[scope]=new(a.Identity,b.Identity,suggest.IsChecked==true)
                { FeeBasisPoints=after.SelectedIndex==2?Limit(pct,10000):null,
                    FeeCents=after.SelectedIndex==2?Limit(usd,100000000):null,
                    MinimumCents=after.SelectedIndex==2 && !NoMinimum()?Limit(minimum,100000000):null,
                    AfterPayment=after.SelectedIndex switch { 1=>"Ask",2=>"Prepare",_=>null } };
            else return;
            await SaveMonitor();
            if(!Current())return;
            if(monitorWriteFailed)
            {
                if(previous==null)owner.Roles.Remove(scope);else owner.Roles[scope]=previous;
                note.Text="Could not save roles. Check profile storage and try again.";
                return;
            }
            ClearMoveOffers();
            back();
        }
        var save=AsyncButton("Save roles",()=>Commit(false),true);
        var clear=AsyncButton("Clear roles",()=>Commit(true));
        var review=ActionButton("Review top-up",()=>{
            if(!Current() || !Pair(out var a,out var b))return;
            ReviewTopUp(a.Id,b.Id,()=>ShowWalletRoles(back));
        });
        void Refresh()
        {
            bool valid=Pair(out var a,out var b);
            limits.Visibility=after.SelectedIndex==2?Visibility.Visible:Visibility.Collapsed;
            save.IsEnabled=valid && GoodLimits();
            review.IsEnabled=valid && PaymentRole(a.Id,records[a.Id])=="Vault" && PaymentRole(b.Id,records[b.Id])=="Spending";
            note.Text=!GoodLimits()?"Use a percentage from 0.01 to 100 and USD amounts from 0.01 to 1,000,000. Use at most two decimal places.":valid ? "Assigning a role does not move funds. A top-up requires a separate approval." :
                "Choose two different verified addresses.";
        }
        void Populate()
        {
            if(group.SelectedIndex<0)return;
            var entries=groups[group.SelectedIndex];
            var choices=entries.DistinctBy(p=>MonitorId(p.Value)).Select(p=>{
                string address=Text(Record(p.Value)["address"]);
                return new RoleChoice(p.Key,MonitorId(p.Value),RecordNameOf(p.Value)+" · "+BalanceDisplay(p.Value)+" · "+address,address);
            }).ToArray();
            owner.Roles.TryGetValue(entries.Key,out var saved);
            vault.ItemsSource=choices;
            spend.ItemsSource=choices;
            vault.SelectedItem=choices.FirstOrDefault(c=>c.Identity==saved?.Vault);
            spend.SelectedItem=choices.FirstOrDefault(c=>c.Identity==saved?.Spending);
            clear.IsEnabled=saved!=null;
            suggest.IsChecked=saved?.Suggest??true;
            minimum.Text=saved?.MinimumCents is {} floor?UnitAmount(floor,2):"";
            pct.Text=UnitAmount(saved?.FeeBasisPoints??50,2);
            usd.Text=UnitAmount(saved?.FeeCents??250,2);
            after.SelectedIndex=saved?.AfterPayment switch { "Ask"=>1,"Prepare"=>2,_=>0 };
            Refresh();
        }
        pct.TextChanged+=(_,_)=>Refresh();
        minimum.TextChanged+=(_,_)=>Refresh();
        usd.TextChanged+=(_,_)=>Refresh();
        after.SelectionChanged+=(_,_)=>Refresh();
        group.SelectionChanged+=(_,_)=>Populate();
        vault.SelectionChanged+=(_,_)=>Refresh();
        spend.SelectionChanged+=(_,_)=>Refresh();
        body.Children.Add(ProtectionCard(Entry("Wallet and network",group),Entry("Vault",vault),Entry("Spending",spend),
            suggest,Entry("After a confirmed Spending payment",after),limits,
            T("After confirmation, open Address protection in this session. Prepare automatically estimates Max when you review a single native asset without linked tokens. Check your commitments before approving. Limits apply per transfer. TRON activation uses only the USD fee limit. Nothing is sent automatically.","Caption"),
            note,ProtectionActions(save,review,clear,ActionButton("Cancel",back))));
        group.SelectedIndex=0;
    }

    private void ShowLaterReceipt(string id,Action back)
    {
        if(!Monitoring || !records.TryGetValue(id,out var file))return;
        var data=Observations(file);
        string network=Network(file);
        var receipt=data.Events.FirstOrDefault(e=>e.Network==network && data.AfterUse(e));
        if(receipt==null)return;
        var body=ProtectionPage("Later receipt",WalletNameOf(file)+" · "+RecordNameOf(file)+" · "+NetworkLabel(network),back);
        var host=PageHost.Content;
        var warning=ProtectionTitle("Funds received after public use");
        warning.SetResourceReference(ForegroundProperty,"WarningBrush");
        body.Children.Add(ProtectionCard(warning,T("Your receiving address has not changed. Check the original transaction before taking action.")));
        var mute=new CheckBox{Content="Mute later receipt alerts for this key across networks",IsChecked=data.MuteReceipts};
        var transaction=ActionButton("Transactions",()=>{historyFilter=id;Navigate("history");});
        transaction.IsEnabled=!CanRehearseProtection;
        body.Children.Add(ProtectionCard(ProtectionColumns(T("Address"),T(Text(Record(file)["address"]))),
            ProtectionColumns(T("Received"),T(ObservedAt(receipt.At))),
            ProtectionColumns(T("Transaction"),T(receipt.Tx)),Rule(),mute,
            ProtectionActions(AsyncButton("Save preference",async()=>{
                if(!Monitoring || !ReferenceEquals(host,PageHost.Content) || Observations(file)!=data)return;
                bool previous=data.MuteReceipts;
                data.MuteReceipts=mute.IsChecked==true;
                await SaveMonitor();
                if(monitorWriteFailed)data.MuteReceipts=previous;
                QueueActivityRefresh();
                if(!ActivityLocked && ReferenceEquals(host,PageHost.Content))back();
            },true),transaction,ActionButton("Dismiss",back))));
    }

    private void ReviewTopUp(string vault,string spending,Action back)
    {
        bool Current()=>records.TryGetValue(vault,out var a) && records.TryGetValue(spending,out var b) &&
            RoleGroup(a)==RoleGroup(b) && PaymentRole(vault,a)=="Vault" && PaymentRole(spending,b)=="Spending";
        if(!Current())return;
        var body=ProtectionPage("Review top-up",NetworkLabel(Network(records[vault]))+" · Separate payment",back);
        var from=records[vault];var to=records[spending];
        string source=Text(Record(from)["address"]),destination=Text(Record(to)["address"]);
        var open=AsyncButton("Enter amount",async()=>{
            if(testing || previewRunning || !Current() || records[vault]!=from || records[spending]!=to ||
                source!=Text(Record(from)["address"]) || destination!=Text(Record(to)["address"]))return;
            selectedId=vault;
            pendingSendDraft=null;
            // Do not turn a verified self-address into a trusted address-book entry.
            await OpenSendCrypto();
            if(selectedId==vault && Current() && sendView!=null && ReferenceEquals(ContentHost.Content,sendView))
                sendView.RecipientAddress.Text=destination;
        },true);
        open.IsEnabled=!testing && !previewRunning;
        body.Children.Add(ProtectionCard(ProtectionTitle("Vault · "+BalanceDisplay(from)),T(source),
            Rule(),ProtectionTitle("Spending · "+BalanceDisplay(to)),T(destination),
            T("Review the amount and network fee in Send Crypto. The original payment will not resume automatically.","Caption"),
            ProtectionActions(open,ActionButton("Cancel",back))));
    }
}
