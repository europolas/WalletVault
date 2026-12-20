using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
namespace WalletVault;
public partial class MainWindow
{
    private async Task CheckNetworkAndStatus0334(Action<string> save)
    {
        var oldProviders=providers;var oldBalances=balances.ToArray();var oldTimes=balanceTimes.ToArray();string fiat=FluentTheme.FiatCurrency;
        var mono=records.First(k=>Network(k.Value)=="monero");var eth=records.First(k=>Network(k.Value)=="ethereum");var other=records.First(k=>Network(k.Value)=="solana");
        var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();int port=((IPEndPoint)listener.LocalEndpoint).Port;
        using var stopping=new CancellationTokenSource();
        var rpc=Task.Run(async()=>{
            try{while(!stopping.IsCancellationRequested){
                using var client=await listener.AcceptTcpClientAsync(stopping.Token);using var stream=client.GetStream();var bytes=new List<byte>();var one=new byte[1];
                while(bytes.Count<16384){if(await stream.ReadAsync(one,stopping.Token)==0)break;bytes.Add(one[0]);if(bytes.Count>=4&&bytes.TakeLast(4).SequenceEqual(new byte[]{13,10,13,10}))break;}
                string header=Encoding.ASCII.GetString(bytes.ToArray());int length=int.Parse(header.Split("\r\n").Single(l=>l.StartsWith("Content-Length:",StringComparison.OrdinalIgnoreCase)).Split(':')[1].Trim());var body=new byte[length];await stream.ReadExactlyAsync(body,stopping.Token);
                var request=JsonNode.Parse(body)!;string method=request["method"]?.GetValue<string>()??"tron";
                object result=method switch{"eth_chainId"=>header.StartsWith("POST /arb ")?"0xa4b1":"0x1","eth_getBalance"=>"0xde0b6b3a7640000","eth_getTransactionCount"=>"0x0","eth_gasPrice"=>"0x3b9aca00","eth_estimateGas"=>"0x5208","eth_call"=>request["params"]?[0]?["data"]?.GetValue<string>()=="0x313ce567"?"0x6":"0xf4240","tron"=>new{balance=1000000L},_=>throw new InvalidOperationException("Unexpected public test RPC: "+method)};
                var response=Encoding.UTF8.GetBytes(method=="tron"?JsonSerializer.Serialize(result):JsonSerializer.Serialize(new{jsonrpc="2.0",id=1,result}));await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: "+response.Length+"\r\nConnection: close\r\n\r\n"),stopping.Token);await stream.WriteAsync(response,stopping.Token);
            }}catch(OperationCanceledException){}catch(SocketException)when(stopping.IsCancellationRequested){}
        });
        BalanceJob? job=null;bool held=false;string lockPath=Path.Combine(CoreClient.DataRoot,"profile.lock");byte[]? savedProvider=File.Exists(providerFile)?File.ReadAllBytes(providerFile):null;
        try{
            providers=new(){["monero"]=ProviderCatalog.DefaultMonero()};balances[other.Key]="5 SOL";balanceTimes[other.Key]=DateTimeOffset.UtcNow;
            async Task<JsonObject> Scan(CancellationToken token,Action<JsonObject> progress){progress(new(){["event"]="monero_scan_progress",["scan_height"]=20L,["saved_height"]=20L,["chain_height"]=100L});await Task.Delay(Timeout.Infinite,token);return new();}
            job=StartBalance(mono.Key,providers["monero"],Scan);string moneroBalance=balances[mono.Key];
            await coreGate.WaitAsync();held=true;
            using(var locked=new FileStream(lockPath,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.ReadWrite)){
                locked.Lock(0,1);
                try{
                    var draft=providers.ToDictionary(k=>k.Key,k=>k.Value.Copy());draft["ethereum"]=new(){ProviderId="custom",Endpoint="http://127.0.0.1:"+port};
                    FluentTheme.SetFiatCurrency("USD",false);prices.SeedForUiChecks(NativeAsset("ethereum"),100m,90m);
                    var watch=Stopwatch.StartNew();await SaveProviderDraft(draft,new PasswordBox()).WaitAsync(TimeSpan.FromSeconds(8));
                    // Provider saves schedule a background read. Keep both locks held
                    // and enforce the original deadline while waiting for that read.
                    while (watch.Elapsed < TimeSpan.FromSeconds(8) && balances.GetValueOrDefault(eth.Key) != "1 ETH")
                        await Task.Delay(20);
                    if(watch.Elapsed>TimeSpan.FromSeconds(8)||balances.GetValueOrDefault(eth.Key)!="1 ETH"||FiatBalanceOf(eth.Value)!="$100.00")throw new InvalidOperationException("Public balance did not bypass the active scan locks or immediately refresh fiat.");
                    if(!job.Running||job.Cancel.IsCancellationRequested||balances[mono.Key]!=moneroBalance||balances[other.Key]!="5 SOL")throw new InvalidOperationException("Unrelated provider save interrupted/erased another network.");
                    foreach(string symbol in new[]{"USDC","TRX"}){
                        var key=records.First(k=>AssetOf(k.Value).Symbol==symbol);string path=Network(key.Value)=="arbitrum"?"/arb":"";
                        var amount=await ReadCore(new(){["action"]="balance",["vault_id"]=key.Key,["endpoint"]="http://127.0.0.1:"+port+path},CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(8));
                        if(Text(amount["amount"])!="1")throw new InvalidOperationException(symbol+" balance was blocked by the active scan or profile lock.");
                    }
                    var prepared=await ReadCore(new(){["action"]="prepare_transfer",["vault_id"]=eth.Key,["recipient"]="0x0000000000000000000000000000000000000001",["amount"]="0.1",["endpoint"]="http://127.0.0.1:"+port},CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(8));
                    if(prepared["summary"]?["fee"]==null)throw new InvalidOperationException("Fee preparation waits for a Monero/profile lock.");
                    var inspected=await ReadCore(new(){["action"]="inspect_offline_transfer",["vault_id"]=eth.Key,["package"]=OfflinePackage(new JsonObject{["state"]="unsigned",["plan"]=prepared["plan"]!.DeepClone()})},CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
                    if(Text(inspected["state"])!="unsigned"||Text(inspected["summary"]?["amount"])!="0.1")throw new InvalidOperationException("Offline payment inspection was blocked by read policy/profile lock or did not derive the imported amount.");
                    var history=await ReadCore(new(){["action"]="transfer_history"},CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));if(history["entries"] is not JsonArray)throw new InvalidOperationException("History snapshot could not read through an active profile lock.");
                }finally{locked.Unlock(0,1);}
            }
            coreGate.Release();held=false;
            ShowFailure("Synthetic provider validation failed. Check the selected endpoint.");
            if(!job.Running)throw new InvalidOperationException("An unrelated interface failure stopped Monero.");
            if(ErrorOverlay.IsVisible||InfoBar.IsVisible||activityHub?.Items.FirstOrDefault(i=>i.State==ActivityOutcome.Failed)==null)throw new InvalidOperationException("Failure was not presented through Activity.");
            StatusDetailsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await Dispatcher.InvokeAsync(()=>UpdateLayout());
            if(!activityPanelOpen||ErrorOverlay.Visibility==Visibility.Visible)throw new InvalidOperationException("Activity details did not open a nonblocking panel.");
            save("ui-wpf-status-explanation.png");CloseActivityPanel();
            ProfileLocationButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));UpdateLayout();
            if(!activityPanelOpen||activityPanel?.Preferences.Tab!="status")throw new InvalidOperationException("Profile segment did not open Status.");
            save("ui-wpf-profile-location-shortcut.png");CloseActivityPanel();
            Navigate("appearance");UpdateLayout();
            ComboBox Named(string name)=>Descendants(ContentHost).OfType<ComboBox>().Single(b=>AutomationProperties.GetName(b)==name);
            Named("Date format").SelectedValue="yyyy-MM-dd";Named("Time format").SelectedValue="HH:mm:ss";UpdateLayout();
            if(!FluentTheme.FormatTimestamp(1700000000).Contains('-')||FluentTheme.TimeFormat!="HH:mm:ss")throw new InvalidOperationException("Display date/time formats were not applied.");
            FluentTheme.Initialize(this,true);if(FluentTheme.DateFormat!="yyyy-MM-dd"||FluentTheme.TimeFormat!="HH:mm:ss")throw new InvalidOperationException("Date/time formats were not persisted.");
            using(var snapshot=JsonDocument.Parse(AppearanceSnapshot()))if(snapshot.RootElement.GetProperty("time_format").GetString()!="HH:mm:ss")throw new InvalidOperationException("SFTP appearance snapshot omits date/time.");
            Named("Time format").BringIntoView();await Dispatcher.InvokeAsync(()=>UpdateLayout(),System.Windows.Threading.DispatcherPriority.ContextIdle);
            save("ui-wpf-date-time-formats.png");
        }finally{
            if(held)coreGate.Release();if(job?.Running==true)job.Cancel.Cancel();if(job!=null)await job.Task;balanceJobs.Remove(mono.Key);
            stopping.Cancel();listener.Stop();await rpc;providers=oldProviders;balances.Clear();balanceTimes.Clear();foreach(var pair in oldBalances)balances[pair.Key]=pair.Value;foreach(var pair in oldTimes)balanceTimes[pair.Key]=pair.Value;
            if(savedProvider==null)File.Delete(providerFile);else File.WriteAllBytes(providerFile,savedProvider);
            FluentTheme.SetFiatCurrency(fiat,false);FluentTheme.SetDateTimeFormats("system","system");FluentTheme.SetMode(this,"light",true);InfoBar.Visibility=Visibility.Collapsed;Status.Text="";Navigate("wallets");
        }
    }
}
