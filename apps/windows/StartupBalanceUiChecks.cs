using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
namespace WalletVault;
public partial class MainWindow
{
    private async Task CheckStartupBalances0337(Action<string> save)
    {
        bool oldStartup=startupBalancesStarted,oldRestored=restoredWindowSize;var oldProviders=providers;var oldBalances=balances.ToArray();var oldTimes=balanceTimes.ToArray();
        double width=Width,height=Height;string sizePath=WindowSizeStore.FilePath;string sandbox=Path.Combine(fixtureRoot!,"startup0337");Directory.CreateDirectory(sandbox);
        var mono=records.First(k=>Network(k.Value)=="monero");var release=new TaskCompletionSource();var entered=new TaskCompletionSource();int starts=0;Action<JsonObject>? live=null;BalanceJob? scan=null;
        async Task<JsonObject> Read(CancellationToken token,Action<JsonObject> progress){starts++;live=progress;progress(new(){["event"]="monero_scan_progress",["scan_height"]=40L,["saved_height"]=40L,["chain_height"]=100L});entered.TrySetResult();await release.Task.WaitAsync(token);return new(){["amount"]="1",["balance_complete"]=true};}
        Task Refresh(string id)=>id==mono.Key?(scan=StartBalance(id,providers["monero"],Read)).Task:Task.CompletedTask;
        try{
            startupBalancesStarted=false;providers=new(){["monero"]=ProviderCatalog.DefaultMonero()};Navigate("wallets");
            var startup=StartStartupBalanceReads(Refresh);await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            if(startup.IsCompleted||busy||storageBusy||scan?.Running!=true)throw new InvalidOperationException("Startup scan was awaited as a blocking foreground operation.");
            foreach(bool dark in new[]{false,true}){
                FluentTheme.Apply(this,dark,false);
                foreach(var (button,target) in new[]{(NavSettings,"settings"),(NavAddressBook,"address_book"),(NavWallets,"wallets")}){
                    if(!button.IsEnabled||!NavigationPane.IsEnabled)throw new InvalidOperationException("Navigation disabled during background scan.");
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    if(page!=target)throw new InvalidOperationException("Navigation click failed during background scan: "+target);
                    if(scan?.Running!=true||scan.Cancel.IsCancellationRequested)throw new InvalidOperationException("Navigation stopped the startup scan.");
                }
                live!(new(){["event"]="monero_scan_progress",["scan_height"]=50L,["saved_height"]=50L,["chain_height"]=100L});
                await Dispatcher.InvokeAsync(()=>UpdateLayout());save($"ui-wpf-background-monero-navigation-{(dark?"dark":"light")}.png");
            }
            await StartStartupBalanceReads(Refresh);var refresh=RefreshKey(mono.Key);
            if(starts!=1||scan?.Running!=true||refresh.IsCompleted)throw new InvalidOperationException("Startup or Refresh duplicated / interrupted the active Monero scan.");
            ShowProviders();UpdateLayout();var network=Descendants(ContentHost).OfType<ComboBox>().Single(c=>c.ItemsSource is string[]||c.SelectedValue is string);
            network.SelectedValue="monero";UpdateLayout();var choice=Descendants(ContentHost).OfType<ComboBox>().Single(c=>c.ItemsSource is ProviderPreset[]);
            if(!choice.IsEnabled||choice.Items.Count!=3||choice.SelectedItem is not ProviderPreset preset||preset.Id!=ProviderCatalog.MoneroOfficial.Id||ProviderCatalog.DefaultMonero().Endpoint!=MoneroNode.Endpoint)throw new InvalidOperationException("Monero default is not local or custom selection is unavailable.");
            save("ui-wpf-monero-fixed-official-engine.png");
            release.SetResult();await Task.WhenAll(startup,refresh).WaitAsync(TimeSpan.FromSeconds(3));
            if(balances[mono.Key]!="1 XMR")throw new InvalidOperationException("Background scan completion did not update balance.");
            var queue=new BalanceProviderQueue();var held=new TaskCompletionSource();int concurrent=0;
            async Task<int> Held(){concurrent++;await held.Task;return 1;}
            var a=queue.Read("monero","https://synthetic.invalid",Held,CancellationToken.None);var b=queue.Read("monero","https://synthetic.invalid",Held,CancellationToken.None);
            bool bypass=concurrent==2;held.SetResult();await Task.WhenAll(a,b);if(!bypass)throw new InvalidOperationException("Monero entered the new shared provider queue.");
            int attempts=0;try{await queue.Read<int>("monero","https://synthetic.invalid",()=>{attempts++;return Task.FromException<int>(new IOException("429"));},CancellationToken.None);}catch(IOException){}
            if(attempts!=1)throw new InvalidOperationException("Monero inherited new rate-limit retry behavior.");
            WindowSizeStore.FilePath=Path.Combine(sandbox,"window-size.json");
            Navigate("wallets");WindowState=WindowState.Normal;
            Width=1080;Height=690;await Dispatcher.InvokeAsync(UpdateLayout);
            restoredWindowSize = false;
            UpdateWindowMinimum(initial: !restoredWindowSize);
            await Dispatcher.InvokeAsync(UpdateLayout);
            var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
            if (Math.Round(ActualWidth * dpi.DpiScaleX) != Math.Round(MinWidth * dpi.DpiScaleX) ||
                Math.Round(ActualHeight * dpi.DpiScaleY) != Math.Round(MinHeight * dpi.DpiScaleY))
                throw new InvalidOperationException("The first launch did not use the measured minimum size.");
            Width=1080;Height=690;await Dispatcher.InvokeAsync(UpdateLayout);
            WindowSizeStore.Save(new(ActualWidth,ActualHeight,false));Width=900;Height=MinHeight;ApplySavedWindowSize(WindowSizeStore.Load());UpdateWindowMinimum(initial: !restoredWindowSize);await Dispatcher.InvokeAsync(UpdateLayout);
            if(Math.Abs(ActualWidth-1080)>1||Math.Abs(ActualHeight-690)>1)throw new InvalidOperationException("Saved window size did not restore.");save("ui-wpf-window-size-restored.png");
            ApplySavedWindowSize(new(19000,19000,false));if(Width>SystemParameters.WorkArea.Width+1||Height>SystemParameters.WorkArea.Height+1)throw new InvalidOperationException("Saved window size exceeded the current screen.");
            File.WriteAllText(WindowSizeStore.FilePath,"invalid JSON");if(WindowSizeStore.Load()!=null)throw new InvalidOperationException("Corrupt size preference did not fall back safely.");
        }finally{
            release.TrySetResult();if(scan?.Running==true)scan.Cancel.Cancel();if(scan!=null)await scan.Task;balanceJobs.Remove(mono.Key);startupBalancesStarted=oldStartup;providers=oldProviders;balances.Clear();balanceTimes.Clear();foreach(var pair in oldBalances)balances[pair.Key]=pair.Value;foreach(var pair in oldTimes)balanceTimes[pair.Key]=pair.Value;
            WindowSizeStore.FilePath=sizePath;restoredWindowSize=oldRestored;WindowState=WindowState.Normal;Width=width;Height=height;FluentTheme.Apply(this,false,false);Navigate("wallets");Directory.Delete(sandbox,true);
        }
    }
}
