using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace WalletVault;

public sealed class AddressShield : Grid
{
    public AddressShield()
    {
        Width=16; Height=16;
        var line=new System.Windows.Shapes.Path
        {
            Data=Geometry.Parse("M8,1 L14,3.3 C14,9.5 12,12.5 8,15 C4,12.5 2,9.5 2,3.3 Z"),
            StrokeThickness=1.3, StrokeLineJoin=PenLineJoin.Round
        };
        var mark=new TextBlock { FontSize=9, FontWeight=FontWeights.Bold, HorizontalAlignment=HorizontalAlignment.Center,
            VerticalAlignment=VerticalAlignment.Center, Margin=new(0,-1,0,0) };
        Children.Add(line);
        Children.Add(mark);
        DataContextChanged+=(_,e)=>{
            if(e.NewValue is not AddressIndicator value)return;
            mark.Text=value.Mark;
            line.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty,value.Resource);
            mark.SetResourceReference(TextBlock.ForegroundProperty,value.Resource);
        };
    }
}

public partial class MainWindow
{
    private void MonitorStatus(bool locked)
    {
        bool error=!locked && (monitorWriteFailed || monitorUnavailable);
        int count=!locked && Monitoring && monitor.NotifyReceipts ? monitor.Keys.Values.Count(k=>k.ReceivedAgain && !k.MuteReceipts) : 0;
        bool hasReview=!locked && Monitoring && moveOffers.Values.Any(o=>o.Confirmed && CurrentOffer(o));
        string mode=locked?"Locked":error?"Unavailable":!Monitoring?"Off":count>0?"Review receipts":hasReview?"Review funds":"Monitor only";
        string receiptSummary=count==1 ? "One key received funds" : $"{count} keys received funds";
        Segment("address-protection").Update(mode,mode,"",locked?"Unlock to see address visibility.":
            error?"Address protection data could not be loaded or saved. Review the current profile.":
            count>0?$"{receiptSummary} after public use. Review history before taking action.":
            hasReview?"A payment was confirmed. Review remaining funds in Address protection.":
            "Review public key visibility, local signatures and the limits of history checks.",
            error || count>0 ?StatusSeverity.Warning:StatusSeverity.Info,null,
            new StatusFact("Mode",locked?"Hidden":monitor.Enabled?"Monitor only":"Off"),
            new StatusFact("Later receipts",locked?"Hidden":!monitor.NotifyReceipts || !Monitoring?"Off":count.ToString()));
    }
    private void ProtectionHeader(string label,Action action)
    {
        var b=Compact(ActionButton(label,action));
        b.Tag="page_action";b.Margin=new(12,0,0,0);b.VerticalAlignment=VerticalAlignment.Center;
        DockPanel.SetDock(b,Dock.Right);
        PageTitleRow.Children.Insert(0,b);
    }
    private StackPanel ProtectionPage(string title,string subtitle,Action back)
    {
        LoadMonitor();
        var body=FormBody(title,subtitle);
        BackButton.Visibility=Visibility.Visible;
        backInteraction=back;
        if(monitorUnavailable || monitorWriteFailed)
            body.Children.Add(Card(T(monitorUnavailable?"Monitoring data is unreadable or from a newer version. The file has been preserved.":
                "Changes could not be saved. Check profile storage before leaving.")));
        return body;
    }
    private void SetInspectorVisibility(WalletDashboard view,JsonObject file)
    {
        var state=IndicatorFor(file);
        view.AddressVisibility.Visibility=state==null ? Visibility.Collapsed:Visibility.Visible;
        view.AddressVisibility.Content=state?.Label;
        view.AddressVisibility.ToolTip=state?.Hint;
    }
    private void OpenWalletProtection(string id)
    {
        bool open=dashboard?.InspectorCard.Visibility==Visibility.Visible;
        ShowKeyProtection(id,()=>{
            Navigate("wallets");
            if(dashboard?.Records.Items.OfType<WalletRow>().FirstOrDefault(r=>r.Id==id) is {} row)
            {
                dashboard.Records.SelectedItem=row;
                dashboard.Records.ScrollIntoView(row);
                SetWalletInspector(open);
                FillInspector();
                dashboard.Records.Focus();
            }
        });
    }
    private static WrapPanel ProtectionActions(params Button[] buttons)
    {
        var panel=new WrapPanel{Margin=new(0,0,-12,-12)};
        foreach(var b in buttons){Compact(b);b.Margin=new(0,0,12,12);panel.Children.Add(b);}
        return panel;
    }
    private Border ProtectionCard(params UIElement[] elements)
    {
        var panel=new VerticalBlockPanel();
        foreach(var e in elements)panel.Children.Add(e);
        return Card(panel);
    }
    private TextBlock ProtectionTitle(string text)
    {
        var title=T(text);
        title.FontWeight=FontWeights.SemiBold;
        return title;
    }
    private static string ObservedAt(long at)=>at<=0?"Time unavailable":FluentTheme.FormatTimestamp(at);
    private void ShowAddressProtection(string? selected=null)
    {
        if(ActivityLocked)return;
        var body=ProtectionPage("Address protection","Review public key visibility across your wallets.",()=>{
            if (previewRunning) { Navigate("wallets"); return; }
            Navigate("phone");
            PageTitleRow.Children.OfType<Button>().FirstOrDefault(b=>AutomationProperties.GetName(b)=="Address protection")?.Focus();
        });
        body.MaxWidth=double.PositiveInfinity;
        void Here()=>ShowAddressProtection(selected);
        if(monitorUnavailable)return;
        ProtectionHeader("Settings",()=>ProtectionSettings(Here));
        if (Monitoring) ProtectionHeader("Vault and spending",()=>ShowWalletRoles(Here));
        if(!monitor.Enabled || records.Count==0)
        {
            body.Children.Add(ProtectionCard(ProtectionTitle(!monitor.Enabled?"Monitoring is off":"No wallet keys yet"),
                T(!monitor.Enabled?"Use Wallets → Send Crypto as usual. No new observations or transfer suggestions are created. Saved history is retained. To start monitoring, open Settings.":"Create or add a key to review its address here."),
                ProtectionActions(ActionButton("How it works",()=>ProtectionHelp(Here)))));
            return;
        }
        ShowMoveOffers(body,Here);
        var groups=records.GroupBy(p=>MonitorId(p.Value)).ToArray();
        int exposed=groups.Count(g=>Observations(g.First().Value).Evidence!=null);
        int linked=groups.Where(g=>Observations(g.First().Value).Evidence!=null).Sum(g=>g.Count());
        var title=new DockPanel{Margin=VerticalBlockPanel.After};
        var mode=T("● Monitor only","Caption");mode.SetResourceReference(ForegroundProperty,"AccentBrush");
        mode.VerticalAlignment=VerticalAlignment.Center;
        var badge=new Border{Child=mode,Padding=new(8,2,8,2),CornerRadius=new(12),VerticalAlignment=VerticalAlignment.Center};
        badge.SetResourceReference(Border.BackgroundProperty,"SelectedBrush");
        DockPanel.SetDock(badge,Dock.Right);title.Children.Add(badge);
        var heading=ProtectionTitle("Keys in use");heading.FontSize=18*TextScale.Factor;title.Children.Add(heading);
        body.Children.Add(title);
        var list=new ListBox {BorderThickness=new(0),MaxHeight=165*TextScale.Factor,Background=Brushes.Transparent};
        ScrollViewer.SetHorizontalScrollBarVisibility(list,ScrollBarVisibility.Disabled);
        string current=groups[0].First().Key;
        void Details()=>ShowKeyProtection(current,()=>ShowAddressProtection(current));
        void Check()=>ProtectionCheck(current,()=>ShowAddressProtection(current));
        Grid Row(string label,string network,string state,string coverage,AddressIndicator? indicator=null)
        {
            var grid=new Grid{MinHeight=32,Margin=new(8,0,8,0)};
            foreach(double size in new[]{1.1,1.25,1.45,1.27,.14})grid.ColumnDefinitions.Add(new(){Width=new(size,GridUnitType.Star)});
            int col=0;
            foreach(string text in new[]{label,network,state,coverage,indicator==null?"":"›"})
            {
                var cell=new DockPanel{VerticalAlignment=VerticalAlignment.Center,Margin=new(0,0,6,0)};
                Grid.SetColumn(cell,col);
                if(col==2 && indicator!=null)cell.Children.Add(new AddressShield{DataContext=indicator,Margin=new(0,0,6,0)});
                var caption=T(text);
                caption.TextWrapping=TextWrapping.NoWrap;caption.TextTrimming=TextTrimming.CharacterEllipsis;
                caption.ToolTip=col==2 && indicator!=null?indicator.Hint:text;
                cell.Children.Add(caption);grid.Children.Add(cell);col++;
            }
            return grid;
        }
        var header=Row("Wallet","Network","Visibility","Last checked");
        header.SetResourceReference(BackgroundProperty,"CanvasBrush");
        var table=new DockPanel();
        DockPanel.SetDock(header,Dock.Top);table.Children.Add(header);
        var rule=Rule();DockPanel.SetDock(rule,Dock.Top);table.Children.Add(rule);
        table.Children.Add(list);
        foreach(var g in groups)
        {
            var (id,file)=g.OrderByDescending(x=>x.Key==selected).ThenByDescending(x=>Observations(x.Value).Events.Any(e=>e.Network==Network(x.Value) && Observations(x.Value).AfterUse(e))).First();
            var state=VisibilityOf(file);
            var data=Observations(file);
            string networks=string.Join(" + ",g.Select(x=>NetworkLabel(Network(x.Value))).Distinct());
            string last=Network(file) is "monero" or "solana"?"Address type":data.Checks.Count==0?"Not checked":ObservedAt(data.Checks.Values.Max(c=>c.At));
            var item=new ListBoxItem{Style=(Style)FindResource("ProtectionRow"),Tag=g.Any(pair=>pair.Key==selected)?selected:id,Padding=new(0),Margin=new(0),HorizontalContentAlignment=HorizontalAlignment.Stretch,
                Content=Row(RecordNameOf(file),networks,state.Label,last,state)};
            AutomationProperties.SetName(item,RecordNameOf(file)+", "+networks+", "+state.Label+", "+last);
            item.MouseDoubleClick+=(_,_)=>Details();
            list.Items.Add(item);
            if(g.Any(pair=>pair.Key==selected))list.SelectedItem=item;
        }
        var check=ActionButton("Check history",Check);
        void Select()
        {
            if(list.SelectedItem is ListBoxItem {Tag:string id})current=selected=id;
            check.Visibility=AddressMonitor.Supported(Network(records[current])) ? Visibility.Visible:Visibility.Collapsed;
        }
        list.SelectionChanged+=(_,_)=>Select();
        list.KeyDown+=(_,e)=>{if(e.Key==Key.Enter){e.Handled=true;Details();}};
        if(list.SelectedIndex<0)list.SelectedIndex=0;
        Select();
        list.Loaded+=(_,_)=>{
            list.ScrollIntoView(list.SelectedItem);
            if(list.SelectedItem is ListBoxItem focused)focused.Focus();
        };
        body.Children.Add(Card(table,0));
        body.Children.Add(ProtectionCard(ProtectionTitle($"{exposed} key{(exposed==1?"":"s")} visible · {linked} asset record{(linked==1?"":"s")}"),
            T("A public key does not reveal the private key. Review the evidence before moving funds.","Caption"),
            ProtectionActions(ActionButton("View key details",Details),check,ActionButton("How it works",()=>ProtectionHelp(Here)))));
    }

    private void ShowKeyProtection(string id,Action back)
    {
        if(ActivityLocked || !records.TryGetValue(id,out var file))return;
        void Here()=>ShowKeyProtection(id,back);
        string network=Network(file);
        var body=ProtectionPage("Address visibility",RecordNameOf(file)+" · "+NetworkLabel(network)+" · "+Short(Text(Record(file)["address"])),back);
        ProtectionHeader("How it works",()=>ProtectionHelp(Here));
        if(monitorUnavailable)return;
        if(!monitor.Enabled)
        {
            body.Children.Add(ProtectionCard(T("Monitoring is off."),ProtectionActions(ActionButton("Settings",()=>ProtectionSettings(Here)))));
            return;
        }
        var data=Observations(file);
        var state=VisibilityOf(file);
        var line=new DockPanel();
        line.Children.Add(new AddressShield{DataContext=state,Margin=new(0,0,8,0)});
        line.Children.Add(ProtectionTitle(state.Label));
        var elements=new List<UIElement>{line,T(state.Reason),T(Text(Record(file)["address"]),"Caption")};
        if((data.Proof(network) ?? data.Evidence) is {} proof)
            elements.Add(T($"{NetworkLabel(proof.Network)} · {proof.Kind} · {ObservedAt(proof.At)}\n{proof.Tx}","Caption"));
        if(data.FirstSeen>0)elements.Add(T($"First seen {ObservedAt(data.FirstSeen)} · Last seen {ObservedAt(data.LastSeen)}","Caption"));
        if(data.Declared>0)elements.Add(T("Used elsewhere · reported by you · "+ObservedAt(data.Declared),"Caption"));
        if(data.Checks.TryGetValue(network,out var last))
            elements.Add(T("Last check · "+ObservedAt(last.At)+(last.Complete?"":" · Partial coverage")+"\n"+last.Range,"Caption"));
        var actions=new List<Button>{ActionButton("Address history",()=>ProtectionHistory(id,Here))};
        if(AddressMonitor.Supported(network))
        {
            actions.Add(ActionButton("Check history",()=>ProtectionCheck(id,Here,returnToDetails:true)));
            actions.Add(ActionButton("Used elsewhere",()=>ProtectionNote(id,Here)));
        }
        if(data.Events.Any(e=>e.Network==network && data.AfterUse(e)))
            actions.Add(ActionButton("Review receipt",()=>ShowLaterReceipt(id,Here)));
        if(AddressMonitor.Supported(network) && AssetOf(file).Contract==null)actions.Add(ActionButton(ParseReserve(file) is {Count:>0} ? "Test reserve recovery" : "Test recovery",()=>ShowAddressAudit(id,Here)));
        if(!testing && !previewRunning && AddressMonitor.Supported(network) && AssetOf(file).Contract==null)
            actions.Add(ActionButton("Prepare addresses",()=>PrepareReserve(id,Here)));
        if(network=="bitcoin")actions.Add(ActionButton("Bitcoin addresses",()=>BitcoinAddresses(id,Here)));
        if(network=="bitcoin" && !IsReserveEntry(file))actions.Add(ActionButton("Check change",()=>ShowChangeStatus(id,Here)));
        if(!testing && !previewRunning && network=="bitcoin")
            actions.Add(ActionButton("Address reserve",()=>OpenReceiveRegistry(id,Here)));
        if(CanRehearseProtection && network=="bitcoin")actions.Add(ActionButton("Address reserve",()=>PreviewReserve(Here)));
        if(CanRehearseProtection && network=="ethereum")actions.Add(ActionButton("Preview payment",()=>PreviewOffer(Here)));
        if(network=="monero")actions.Add(ActionButton("Receiving subaddress",()=>{selectedId=id;ShowMoneroAddress();BackButton.Visibility=Visibility.Visible;backInteraction=Here;}));
        elements.Add(ProtectionActions(actions.ToArray()));
        body.Children.Add(ProtectionCard(elements.ToArray()));
        var linked=new List<UIElement>{ProtectionTitle("Linked asset records")};
        foreach(var (key,other) in records.Where(p=>MonitorId(p.Value)==MonitorId(file)))
        {
            var item=new DockPanel();
            var value=T(BalanceDisplay(other));DockPanel.SetDock(value,Dock.Right);item.Children.Add(value);
            string label=AssetOf(other).Symbol+" · "+NetworkLabel(Network(other))+" · "+RecordNameOf(other);
            if(id==key)item.Children.Add(T(label));
            else item.Children.Add(ProtectionActions(ActionButton(label,()=>ShowKeyProtection(key,back))));
            linked.Add(item);
        }
        body.Children.Add(ProtectionCard(linked.ToArray()));
    }

    private void ProtectionHistory(string id,Action back)
    {
        if(ActivityLocked || !records.TryGetValue(id,out var file))return;
        var body=ProtectionPage("Address history","Local signatures, verified public evidence and confirmed receipts for this key.",back);
        ProtectionHeader("Transactions",()=>{historyFilter=id;Navigate("history");});
        var data=Observations(file);
        if(data.Declared>0)body.Children.Add(ProtectionCard(ProtectionTitle("Used elsewhere"),T("Reported by you · "+ObservedAt(data.Declared),"Caption")));
        var events=data.Events.Concat(data.Proofs.Values).Distinct();
        foreach(var e in events.OrderByDescending(x=>x.At))
        {
            string note=data.AfterUse(e)?" · After public use":"";
            var details=new List<UIElement>{ProtectionTitle($"{e.Kind} · {NetworkLabel(e.Network)}{note}"),
                T($"{ObservedAt(e.At)} · {e.State}","Caption"),T(e.Tx)};
            if(e.Kind=="Submitted" && e.Network==Network(file) && RoleEligible(id,file) &&
                (PaymentRole(id,file)=="Spending" || HasTransferRegistry(file)))
                details.Add(ProtectionActions(ActionButton("Transfer status",()=>ShowTransferStatus(id,e.Tx,()=>ProtectionHistory(id,back)))));
            body.Children.Add(ProtectionCard(details.ToArray()));
        }
        if(data.Events.Count==0 && data.Declared==0 && data.Evidence==null)
            body.Children.Add(ProtectionCard(ProtectionTitle("No observations yet"),T("An empty history does not prove that the key has never been used.")));
        body.Children.Add(T("Up to 24 recent observations plus retained evidence. Multiple observations can refer to one transaction.","Caption"));
    }
    private void ProtectionNote(string id,Action back)
    {
        var body=ProtectionPage("Used elsewhere","Record a signature or use outside WalletVault.",back);
        var host=PageHost.Content;
        string key=MonitorId(records[id]);
        body.Children.Add(ProtectionCard(ProtectionTitle(Short(Text(Record(records[id])["address"]))),
            T("This is your own report. Existing public evidence stays visible. Never enter a private key, seed or signature."),
            ProtectionActions(AsyncButton("Mark as used",async()=>{
                if(!Monitoring)return;
                monitor.Get(key).Declared=AddressMonitor.Now;
                await SaveMonitor();
                if(!ActivityLocked && ReferenceEquals(PageHost.Content,host))back();
            },true),ActionButton("Cancel",back))));
    }
    private void ProtectionSettings(Action back)
    {
        var body=ProtectionPage("Address protection settings","Choose what WalletVault monitors on this profile.",back);
        if(monitorUnavailable)return;
        var mode=new AccessibleComboBox{ItemsSource=new[]{"Monitor only","Off"},SelectedIndex=monitor.Enabled?0:1};
        var show=new CheckBox{Content="Show shields in Wallets",IsChecked=monitor.ShowIndicators};
        var notify=new CheckBox{Content="Flag later receipts in Activity & status",IsChecked=monitor.NotifyReceipts};
        var allow=new CheckBox{Content="Allow additional history checks",IsChecked=monitor.AllowChecks};
        void Toggle()=>show.IsEnabled=notify.IsEnabled=allow.IsEnabled=mode.SelectedIndex==0;
        mode.SelectionChanged+=(_,_)=>Toggle();Toggle();
        var box=new StackPanel{Tag="form_body"};
        Field(box,"Mode",mode);mode.Margin=new(0);
        var host=PageHost.Content;
        body.Children.Add(ProtectionCard(box,show,notify,allow,
            T("Off keeps saved history and stops monitoring and suggestions. Both modes let you use Send Crypto as usual. Optional history checks share the address, network and request time with your provider.","Caption"),
            ProtectionActions(AsyncButton("Save settings",async()=>{
                if(ActivityLocked || !ReferenceEquals(host,PageHost.Content))return;
                if(mode.SelectedIndex!=0)ClearMoveOffers();
                monitor.Enabled=mode.SelectedIndex==0;monitor.ShowIndicators=show.IsChecked==true;
                monitor.NotifyReceipts=notify.IsChecked==true;monitor.AllowChecks=monitor.Enabled && allow.IsChecked==true;
                await SaveMonitor();
                QueueActivityRefresh();
                if(!ActivityLocked && ReferenceEquals(host,PageHost.Content))back();
            },true),ActionButton("Cancel",back))));
    }
    private void ProtectionCheck(string id,Action back,bool returnToDetails=false)
    {
        if(!Monitoring){if(!ActivityLocked)back();return;}
        if(!records.TryGetValue(id,out var file) || !AddressMonitor.Supported(Network(file)))return;
        string n=Network(file);
        var body=ProtectionPage("Check history",NetworkLabel(n)+" · "+Short(Text(Record(file)["address"])),back);
        if(!monitor.AllowChecks)
        {
            body.Children.Add(ProtectionCard(ProtectionTitle("Permission required"),T("The configured provider may learn your address and request time. WalletVault checks only this network when you ask."),
                ProtectionActions(ActionButton("Settings",()=>ProtectionSettings(()=>ProtectionCheck(id,back,returnToDetails))),ActionButton("Cancel",back))));
            return;
        }
        if(!providers.TryGetValue(n,out var provider) || provider.ProviderId=="disabled")
        {
            body.Children.Add(ProtectionCard(T("No enabled provider for this network. Previous observations are unchanged."),
                ProtectionActions(ActionButton("Network settings",()=>Navigate("providers")),ActionButton("Back",back))));
            return;
        }
        var status=T("Existing evidence is retained if a check fails.","Caption");
        AutomationProperties.SetLiveSetting(status,AutomationLiveSetting.Polite);
        var host=PageHost.Content;
        var epoch=storageEpoch;
        CancellationTokenSource? active=null;
        Button? run=null;
        var cancel=ActionButton("Cancel",()=>{if(active!=null)active.Cancel();else back();});
        run=AsyncButton("Check now",async()=>{
            if(active!=null || epoch!=storageEpoch || !Monitoring || !monitor.AllowChecks)return;
            using var source=new CancellationTokenSource();
            active=source;run!.IsEnabled=false;status.Text="Checking provider history…";
            try
            {
                var result=await ReadCore(new(){["action"]="address_history",["vault_id"]=id,["check_signer"]=true,
                    ["endpoint"]=provider.ResolveEndpoint(),["tron_api_key"]=provider.TronHeader?provider.ApiKey:null,["cursor"]=null},
                    source.Token,observeGuide:false);
                source.Token.ThrowIfCancellationRequested();
                if(!ReferenceEquals(host,PageHost.Content) || !Monitoring || epoch!=storageEpoch)return;
                if(result["mainnet_verified"]?.GetValue<bool>()!=true || Text(result["address"])!=Text(Record(file)["address"]) ||
                    Text(result["network"])!=n || result["entries"] is not JsonArray)throw new InvalidOperationException();
                await SaveMonitor();
                if(ReferenceEquals(host,PageHost.Content) && !ActivityLocked)
                {
                    if(returnToDetails)back();else ShowKeyProtection(id,back);
                }
            }
            catch(OperationCanceledException){status.Text="Check cancelled.";}
            catch(Exception ex) when(ex is not OutOfMemoryException){if(epoch==storageEpoch)MonitorCheckFailed(id);status.Text="History unavailable. Previous evidence and balances are unchanged.";}
            finally{active=null;run.IsEnabled=true;}
        },true);
        backInteraction=()=>{active?.Cancel();back();};
        string span=n switch{"bitcoin"=>"Latest address page, including pending transactions.","tron"=>"Up to 20 recent confirmed account transactions.",_=>"Last 20 blocks of direct transactions. Unsupported signature types are skipped."};
        body.Children.Add(ProtectionCard(ProtectionTitle(NetworkLabel(n)+" · "+provider.ProviderId),T(span),
            T("Your provider may see the address or transaction identifiers. No other network will be checked."),status,ProtectionActions(run,cancel)));
    }
    private void ProtectionHelp(Action back)
    {
        var body=ProtectionPage("How address protection works","Visibility and wallet verification answer different questions.",back);
        body.Children.Add(ProtectionCard(ProtectionTitle("Public key visible"),
            T("A verified public signature or a submission shared the key. This alone does not grant access to your funds. Verification separately checks the wallet record.")));
        body.Children.Add(ProtectionCard(ProtectionTitle("No exposure found · Unknown"),
            T("Only a recent, complete Bitcoin address check on a locally created key can show a check mark. Earlier imports, partial history and signatures outside this app can leave gaps.")));
        body.Children.Add(ProtectionCard(ProtectionTitle("Other networks"),
            T("Ethereum, Base and Arbitrum records with the same full address share observations. Solana addresses are public keys. Monero uses private scanning and subaddresses.")));
        body.Children.Add(ProtectionCard(ProtectionTitle("You stay in control"),
            T("Monitoring never creates a payment, changes a receiving address or moves funds. Local signing alone cannot establish publication.")));
    }
}
