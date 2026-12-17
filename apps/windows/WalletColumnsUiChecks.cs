using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
namespace WalletVault;
public partial class MainWindow
{
    private async Task CheckWalletColumns0329(Action<string> save,Func<Task> layout)
    {
        var view=dashboard!;
        var liveRow=view.Records.Items.OfType<WalletRow>().First();int hash=liveRow.GetHashCode();string initialBalance=liveRow.Balance;
        liveRow.Balance="Scanning 12%";liveRow.FiatBalance="—";
        if(liveRow.GetHashCode()!=hash)throw new InvalidOperationException("Live balance changes destabilize native row identity.");liveRow.Balance=initialBalance;
        if(view.ColumnSettings.TransformToAncestor(view).Transform(new Point()).X<=view.RefreshTotals.TransformToAncestor(view).Transform(new Point()).X)throw new InvalidOperationException("Column settings must be right of Refresh totals.");
        void Open()=>view.ColumnSettings.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        T Named<T>(string name)where T:FrameworkElement=>view.ColumnSettings.ContextMenu!.Items.Cast<MenuItem>().SelectMany(i=>Descendants((Grid)i.Header).Prepend((Grid)i.Header)).OfType<T>().Single(e=>System.Windows.Automation.AutomationProperties.GetName(e)==name);
        IToggleProvider MenuToggle(string name)
        {
            var item=view.ColumnSettings.ContextMenu!.Items.Cast<MenuItem>().Single(i=>AutomationProperties.GetName(i)==name);
            var peer=UIElementAutomationPeer.CreatePeerForElement(item);
            return peer?.GetPattern(PatternInterface.Toggle) as IToggleProvider??throw new InvalidOperationException("Missing column menu TogglePattern for "+name);
        }
        Open();await layout();
        var headers=view.Records.Columns.Take(6).Select(c=>c.Header?.ToString());
        if(!view.ColumnSettings.ContextMenu!.Items.Cast<MenuItem>().Select(AutomationProperties.GetName).SequenceEqual(headers))
            throw new InvalidOperationException("Column settings must use the same six names as the Wallets headers.");
        var balance=MenuToggle("Balance");var value=MenuToggle("Value");var network=MenuToggle("Network");
        if(balance.ToggleState!=ToggleState.On||value.ToggleState!=ToggleState.Off||network.ToggleState!=ToggleState.On)
            throw new InvalidOperationException("Wallet column defaults differ from the UIA checked states.");
        value.Toggle();await layout();
        if(value.ToggleState!=ToggleState.On||Named<CheckBox>("Value").IsChecked!=true||!view.ColumnSettings.ContextMenu.IsOpen)
            throw new InvalidOperationException("UIA Toggle must update the visible check and leave the menu open.");
        Named<CheckBox>("Network").IsChecked=false;await layout();
        if(network.ToggleState!=ToggleState.Off)throw new InvalidOperationException("The menu peer did not reflect the visible checkbox change.");
        Named<Button>("Move Value up").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await layout();
        if(view.Records.Columns[5].Visibility!=Visibility.Visible||view.Records.Columns[2].Visibility!=Visibility.Collapsed||view.Records.Columns[5].DisplayIndex>=view.Records.Columns[4].DisplayIndex)throw new InvalidOperationException("Column visibility/order was not applied.");
        if(view.Records.Columns[4].Header?.ToString()!="Balance"||view.Records.Columns[5].Header?.ToString()!="Value")throw new InvalidOperationException("Wallets needs Balance and Value headers.");
        save("ui-wpf-column-settings-light.png");view.ColumnSettings.ContextMenu.IsOpen=false;
        FluentTheme.Initialize(this,true);Navigate("wallets");await layout();view=dashboard!;
        if(view.Records.Columns[5].Visibility!=Visibility.Visible||view.Records.Columns[2].Visibility!=Visibility.Collapsed||view.Records.Columns[5].DisplayIndex>=view.Records.Columns[4].DisplayIndex)throw new InvalidOperationException("Column preferences were not persisted.");
        using(var snapshot=JsonDocument.Parse(AppearanceSnapshot()))if(snapshot.RootElement.GetProperty("wallet_columns").EnumerateArray().Count()!=6)throw new InvalidOperationException("Remote snapshot omits columns.");
        foreach(var address in Descendants(view.Records).OfType<MiddleAddressTextBlock>().Where(a=>a.IsVisible&&a.ActualWidth>30)){
            if(address.Text.EndsWith('…')||address.Text.Length==0||!address.Address.EndsWith(address.Text.Split('…').Last(),StringComparison.Ordinal)||address.ToolTip?.ToString()!=address.Address)throw new InvalidOperationException("Public address loses its suffix.");
        }
        var source=records.First(kv=>Network(kv.Value)=="solana");string id=source.Key;string? old=balances.GetValueOrDefault(id);bool hadTime=balanceTimes.TryGetValue(id,out var oldTime);
        try{balances[id]="0 SOL";balanceTimes[id]=DateTimeOffset.UtcNow;if(FiatBalanceOf(source.Value)!=PriceQuotes.Money(System.Numerics.BigInteger.Zero,FluentTheme.FiatCurrency))throw new InvalidOperationException("Zero fiat balance failed.");balanceTimes[id]=DateTimeOffset.UtcNow.AddHours(-1);var freshnessRow=new WalletRow(id,"","","","","","",AssetIcons.Image("SOL",16).Source);UpdateBalanceAppearance(freshnessRow,source.Value);if(freshnessRow.BalanceOpacity>=1)throw new InvalidOperationException("Older balance not dimmed.");balanceTimes[id]=DateTimeOffset.UtcNow;UpdateBalanceAppearance(freshnessRow,source.Value);if(freshnessRow.BalanceOpacity!=1)throw new InvalidOperationException("Refreshed balance stayed dimmed.");balanceTimes[id]=DateTimeOffset.UtcNow.AddHours(-1);if(FiatBalanceOf(source.Value).Contains("saved")||BalanceDisplay(source.Value).StartsWith("≈"))throw new InvalidOperationException("Older balances must retain their time without a saved label.");}
        finally{if(old==null)balances.Remove(id);else balances[id]=old;if(hadTime)balanceTimes[id]=oldTime;else balanceTimes.Remove(id);}
        FluentTheme.SetWalletColumns(FluentTheme.WalletColumns.Select(c=>c with{Visible=false}));if(FluentTheme.WalletColumns.Count(c=>c.Visible)!=1)throw new InvalidOperationException("All-hidden column configuration was accepted.");
        var last=FluentTheme.WalletColumns.Single(c=>c.Visible);
        ConfigureWalletColumns(view);Open();await layout();
        var lastToggle=MenuToggle((string)WalletColumn(view,last.Id).Header);
        bool rejected=false;
        try{lastToggle.Toggle();}catch(ElementNotEnabledException){rejected=true;}
        if(!rejected||lastToggle.ToggleState!=ToggleState.On)throw new InvalidOperationException("UIA must preserve the last visible column.");
        view.ColumnSettings.ContextMenu!.IsOpen=false;
        FluentTheme.SetWalletColumns(FluentTheme.DefaultWalletColumns(),true);Navigate("wallets");await layout();
    }
    private async Task CheckMoneroScan0329(Action<string> save,Func<Task> layout)
    {
        var file=records.First(kv=>Network(kv.Value)=="monero");string id=file.Key;string? old=balances.GetValueOrDefault(id);bool hadTime=balanceTimes.TryGetValue(id,out var oldTime);
        int calls=0;var entered=new TaskCompletionSource();
        async Task<System.Text.Json.Nodes.JsonObject> Read(CancellationToken token,Action<System.Text.Json.Nodes.JsonObject> progress){
            calls++;progress(new(){["event"]="monero_scan_progress",["phase"]="saved",["saved_height"]=calls*128L,["scan_height"]=calls*128L,["chain_height"]=10000L,["downloaded_bytes"]=1024L*1024});
            if(calls==1)return new(){["balance_complete"]=false,["scan_complete"]=false,["scan_height"]=128L,["chain_height"]=10000L};
            entered.SetResult();await Task.Delay(Timeout.Infinite,token);throw new InvalidOperationException();
        }
        try{
            var scan=ShowMoneroScan(file.Value,id,new ProviderConnection(),Read);await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));await layout();
            if(calls!=2||balances[id]!="Scanning 256/10000")throw new InvalidOperationException("Monero scan did not continue/update live progress.");
            var stop=Descendants(ContentHost).OfType<Button>().Single(b=>System.Windows.Automation.AutomationProperties.GetName(b)=="Stop scan");var back=Descendants(ContentHost).OfType<Button>().Single(b=>System.Windows.Automation.AutomationProperties.GetName(b)=="Back to wallets");
            if(!ReferenceEquals(stop.Parent,back.Parent)||Math.Abs(stop.TransformToAncestor(ContentHost).Transform(new Point()).Y-back.TransformToAncestor(ContentHost).Transform(new Point()).Y)>1)throw new InvalidOperationException("Monero actions must share one row.");
            var row=(FrameworkElement)stop.Parent;var parent=(StackPanel)row.Parent;int index=parent.Children.IndexOf(row);var previous=(FrameworkElement)parent.Children[index-1];double gap=row.TransformToAncestor(parent).Transform(new Point()).Y-previous.TransformToAncestor(parent).Transform(new Point(0,previous.ActualHeight)).Y;
            if(Math.Abs(gap-FormActionGap)>1)throw new InvalidOperationException("Monero action gap must be 12 DIP.");
            save("ui-wpf-monero-live-progress-light.png");
            var activeJob=balanceJobs[id];Navigate("about");await scan.WaitAsync(TimeSpan.FromSeconds(3));await layout();
            if(!activeJob.Running||activeJob.Cancel.IsCancellationRequested||calls!=2)throw new InvalidOperationException("Navigation interrupted Monero scan.");
            Navigate("wallets");await layout();
            if(dashboard!.InspectorCard.IsVisible||Math.Abs(dashboard.Records.ActualWidth-dashboard.WalletColumns.ActualWidth)>3)throw new InvalidOperationException("Wallets must open full width with hidden inspector.");
            if(!ReferenceEquals(StartBalance(id,new ProviderConnection(),Read),activeJob)||calls!=2)throw new InvalidOperationException("Refresh duplicated an unfinished scan.");
            scan=ShowMoneroScan(file.Value,id,new ProviderConnection(),Read);await layout();
            stop=Descendants(ContentHost).OfType<Button>().Single(b=>System.Windows.Automation.AutomationProperties.GetName(b)=="Stop scan");
            stop.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await scan;await layout();
            if(balances[id]!="Scan paused 256/10000"||stop.IsEnabled)throw new InvalidOperationException("Stopped Monero scan must show its saved checkpoint.");
            save("ui-wpf-monero-paused-light.png");
        }finally{if(old==null)balances.Remove(id);else balances[id]=old;if(hadTime)balanceTimes[id]=oldTime;else balanceTimes.Remove(id);Navigate("wallets");}
    }
}
