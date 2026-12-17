using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
namespace WalletVault;
public partial class MainWindow
{
    private async Task CheckProviderAndHelp0338(Action<string> save)
    {
        string sandbox=Path.Combine(fixtureRoot!,"provider-help-0338");Directory.CreateDirectory(sandbox);
        var previousProviders=providers;int previousPeriod=ProviderSettingsStore.AutoCheckMinutes;var oldAttempts=balanceAttempts.ToArray();var oldBalances=balances.ToArray();var oldTimes=balanceTimes.ToArray();
        byte[]? stored=File.Exists(providerFile)?File.ReadAllBytes(providerFile):null;string date=FluentTheme.DateFormat,time=FluentTheme.TimeFormat;
        var mono=records.First(k=>Network(k.Value)=="monero");var sol=records.First(k=>Network(k.Value)=="solana");BalanceJob? held=null;var release=new TaskCompletionSource();
        async Task<JsonObject> Scan(CancellationToken token,Action<JsonObject> progress){progress(new(){["event"]="monero_node_sync",["height"]=50L,["target_height"]=100L});await release.Task.WaitAsync(token);return new(){["amount"]="0",["balance_complete"]=true};}
        async Task Capture(string name){UpdateLayout();await Dispatcher.InvokeAsync(()=>{},System.Windows.Threading.DispatcherPriority.ContextIdle);await Task.Delay(80);save(name);}
        try{
            foreach(string malformed in new[]{"[]","null","{\"version\":null}","{\"version\":\"2\"}","{\"version\":2,\"networks\":null}","{\"version\":2,\"networks\":{\"ethereum\":{\"providerId\":\"unknown-provider\"}}}","{\"version\":2,\"networks\":{\"ethereum\":{\"providerId\":\"custom\",\"endpoint\":null}}}","{\"version\":2,\"networks\":{\"ethereum\":{\"providerId\":\"custom\",\"endpoint\":\"https://rpc.synthetic.invalid\",\"apiKey\":null}}}"}){
                bool rejected=false;try{ProviderSettingsStore.Decode(Encoding.UTF8.GetBytes(malformed));}catch(InvalidDataException){rejected=true;}if(!rejected)throw new InvalidOperationException("Malformed provider preferences escaped safe validation.");
            }
            if(ProviderCatalog.DefaultMonero().Endpoint!=MoneroNode.Endpoint||!ProviderCatalog.DefaultMonero().Endpoint.StartsWith("http://127.0.0.1:"))throw new InvalidOperationException("Monero default contacts a third-party provider.");
            var legacy=ProviderSettingsStore.Decode(Encoding.UTF8.GetBytes("{\"version\":2,\"networks\":{\"monero\":{\"providerId\":\"monero_0xrpc\",\"endpoint\":\"https://xmr.0xrpc.io\"}}}"));
            if(legacy["monero"].Endpoint!=MoneroNode.Endpoint||ProviderSettingsStore.AutoCheckMinutes!=20)throw new InvalidOperationException("Legacy forced public node did not migrate to the local default / 20-minute period.");
            var custom=new ProviderConnection{ProviderId="custom",Endpoint="http://127.0.0.1:19999"};string file=Path.Combine(sandbox,"providers.dpapi");
            foreach(int period in new[]{20,0,5}){ProviderSettingsStore.Save(file,new(){["monero"]=custom},period);var loaded=ProviderSettingsStore.Load(file);if(loaded["monero"].Endpoint!=custom.Endpoint||loaded["monero"].ProviderId!="custom"||ProviderSettingsStore.AutoCheckMinutes!=period)throw new InvalidOperationException("Custom Monero or automatic period did not survive encrypted Local settings reload.");}
            foreach(string network in NetworkNames.Values)foreach(var preset in ProviderCatalog.ForNetwork(network).Where(p=>p.Kind!="disabled")){
                var connection=new ProviderConnection{ProviderId=preset.Id,Endpoint=preset.Kind is "custom" or "dashboard_url"?"https://rpc.synthetic.invalid/complete-endpoint/token":preset.Endpoints[network],ApiKey=preset.Kind is "url_key" or "tron_key"?"synthetic-provider-token":"",TronHeader=preset.Kind=="tron_key"};connection.Validate(network);
                if(connection.ResolveEndpoint().Contains("{API_KEY}"))throw new InvalidOperationException("A provider template was sent unresolved.");
            }
            providers=new(){["monero"]=ProviderCatalog.DefaultMonero(),["ethereum"]=new(){ProviderId="alchemy",Endpoint=ProviderCatalog.Find("alchemy").Endpoints["ethereum"],ApiKey="synthetic-provider-token"}};
            Navigate("providers");UpdateLayout();Descendants(ContentHost).OfType<ComboBox>().Single(c=>c.SelectedValue is string).SelectedValue="ethereum";var apiInput=Descendants(ContentHost).OfType<PasswordBox>().Single();apiInput.Password="synthetic-provider-token";await SaveProviderDraft(providers.ToDictionary(k=>k.Key,k=>k.Value.Copy()),apiInput,20);if(apiInput.Password!="synthetic-provider-token"||ProviderSettingsStore.Load(providerFile)["ethereum"].ApiKey!=apiInput.Password)throw new InvalidOperationException("Saving erased the masked API key or its encrypted value.");
            await Capture("ui-wpf-provider-api-retained.png");
            var providerNetwork=Descendants(ContentHost).OfType<ComboBox>().Single(c=>c.SelectedValue is string);providerNetwork.SelectedValue="solana";
            foreach(string providerId in new[]{"quicknode","chainstack"}){var choices=Descendants(ContentHost).OfType<ComboBox>().Single(c=>c.ItemsSource is ProviderPreset[]);choices.SelectedItem=ProviderCatalog.Find(providerId);UpdateLayout();var addressInput=Descendants(ContentHost).OfType<TextBox>().Single(t=>AutomationProperties.GetName(t)==Ui.Get("Ui_ServicePages_039"));if(!addressInput.IsEnabled||!addressInput.IsVisible)throw new InvalidOperationException(providerId+" requires an editable endpoint.");addressInput.Text="https://rpc.synthetic.invalid/complete-endpoint/token";await Capture("ui-wpf-provider-"+providerId+"-endpoint.png");}
            providerNetwork.SelectedValue="tron";UpdateLayout();if(Descendants(ContentHost).OfType<ComboBox>().Single(c=>c.ItemsSource is ProviderPreset[]).SelectedItem is not ProviderPreset tronDefault||tronDefault.Id!="publicnode_tron"||Descendants(ContentHost).OfType<TextBox>().Single(t=>AutomationProperties.GetName(t)==Ui.Get("Ui_ServicePages_039")).IsVisible)throw new InvalidOperationException("TRON default / unnecessary endpoint visibility is incorrect.");await Capture("ui-wpf-provider-tron-default.png");
            providers=new(){["monero"]=ProviderCatalog.DefaultMonero(),["solana"]=new(){ProviderId="custom",Endpoint="http://127.0.0.1:1"}};ProviderSettingsStore.AutoCheckMinutes=20;
            held=StartBalance(mono.Key,providers["monero"],Scan);Navigate("wallets");UpdateLayout();await Capture("ui-wpf-monero-local-node-sync-light.png");
            var now=DateTimeOffset.UtcNow;balanceAttempts[sol.Key]=now;int starts=0;
            Task Scheduled(string id){if(id!=sol.Key)throw new InvalidOperationException("Periodic refresh duplicated the active Monero scan.");starts++;balanceAttempts[id]=now.AddMinutes(20);return Task.CompletedTask;}
            CheckDueBalances(now.AddMinutes(19),Scheduled);if(starts!=0)throw new InvalidOperationException("Automatic check ran before the selected period.");
            CheckDueBalances(now.AddMinutes(20),Scheduled);CheckDueBalances(now.AddMinutes(20),Scheduled);if(starts!=1||held.Running!=true)throw new InvalidOperationException("Periodic checks duplicated or interrupted a running scan.");
            await SaveProviderDraft(providers.ToDictionary(k=>k.Key,v=>v.Value.Copy()),new PasswordBox(),0);
            CheckDueBalances(now.AddHours(2),Scheduled);if(starts!=1||!held.Running)throw new InvalidOperationException("Do not check was ignored or saving its value stopped Monero.");
            long oldCooldown=refreshTotalsAllowedAt;try{
                refreshTotalsAllowedAt=0;int totals=0;Task ReadTotal(string _){totals++;return Task.CompletedTask;}
                Navigate("wallets");await RefreshPortfolio(dashboard!,false,ReadTotal);await RefreshPortfolio(dashboard!,false,ReadTotal);Navigate("help");Navigate("wallets");
                if(totals!=records.Count||dashboard!.RefreshTotals.IsEnabled||!held.Running)throw new InvalidOperationException("Totals cooldown was bypassed or stopped Monero.");
                refreshTotalsAllowedAt=Environment.TickCount64-1;await RefreshPortfolio(dashboard!,false,ReadTotal);if(totals!=2*records.Count)throw new InvalidOperationException("Totals did not unlock after 30 seconds.");await Capture("ui-wpf-wallet-totals-cooldown.png");
            }finally{refreshTotalsAllowedAt=oldCooldown;}
            foreach(bool dark in new[]{false,true}){
                FluentTheme.Apply(this,dark,false);Navigate("providers");UpdateLayout();
                var network=Descendants(ContentHost).OfType<ComboBox>().Single(c=>c.SelectedValue is string);network.SelectedValue="monero";UpdateLayout();
                var period=Descendants(ContentHost).OfType<ComboBox>().Single(c=>AutomationProperties.GetName(c)=="Auto check period");if((int)period.SelectedValue!=0)throw new InvalidOperationException("Do not check is not shown after saving.");period.SelectedValue=20;
                var choice=Descendants(ContentHost).OfType<ComboBox>().Single(c=>c.ItemsSource is ProviderPreset[]);if(!choice.IsEnabled||choice.Items.Count!=3)throw new InvalidOperationException("Custom Monero provider is unavailable.");
                await Capture($"ui-wpf-networks-auto-check-default-{(dark?"dark":"light")}.png");choice.SelectedItem=ProviderCatalog.Custom;UpdateLayout();var endpoint=Descendants(ContentHost).OfType<TextBox>().Single(t=>AutomationProperties.GetName(t)==Ui.Get("Ui_ServicePages_039"));if(!endpoint.IsEnabled)throw new InvalidOperationException("Custom Monero endpoint is not editable.");endpoint.Text=custom.Endpoint;await Capture($"ui-wpf-networks-monero-custom-{(dark?"dark":"light")}.png");
                Navigate("help");UpdateLayout();var updated=Descendants(PageHeading).OfType<TextBlock>().Single(t=>AutomationProperties.GetName(t)=="Help last updated");
                if(!HelpContentInfo.MatchesContent()||HelpContentInfo.Version!="0.4.33-dev"||updated.Text!=HelpContentInfo.Label||!updated.Text.Contains("UTC")||HelpContentInfo.UpdatedAt>DateTimeOffset.UtcNow.AddMinutes(2))throw new InvalidOperationException("Help content revision, update time or time zone is inaccurate.");
                await Capture($"ui-wpf-help-updated-{(dark?"dark":"light")}.png");
            }
            balances[sol.Key]="2 SOL";balanceTimes[sol.Key]=DateTimeOffset.UtcNow.AddHours(-1);prices.SeedForUiChecks(NativeAsset("solana"),10m,9m);
            if(FiatBalanceOf(sol.Value).Contains("saved")||BalanceDisplay(sol.Value).StartsWith("≈")||!PortfolioTotal(new[]{sol.Value}).Contains("20"))throw new InvalidOperationException("Saved label or the obsolete five-minute total cutoff remains.");
            Navigate("wallets");UpdateLayout();await Capture("ui-wpf-wallet-balances-without-saved.png");
            // Real verified monerod in an isolated offline MAINNET directory.
            // This starts no public-chain download and uses no financial profile.
            using var node=new MoneroNode(Path.Combine(sandbox,"node"),19689);await Task.WhenAll(node.Start(CancellationToken.None),node.Start(CancellationToken.None));
            var info=await node.Probe(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(45));
            if(info["mainnet"]?.GetValue<bool>()!=true||info["untrusted"]?.GetValue<bool>()==true||!node.Running||node.LaunchArguments.Contains("--bootstrap-daemon-address")||!node.LaunchArguments.Contains("--restricted-rpc")||!node.LaunchArguments.Contains("--offline"))throw new InvalidOperationException("Isolated managed node is not the verified direct mainnet daemon.");
            int syncEvents=0;using(var stop=new CancellationTokenSource(TimeSpan.FromSeconds(3))){try{await node.Synchronized(stop.Token,_=>syncEvents++);}catch(OperationCanceledException){}}
            if(syncEvents==0)throw new InvalidOperationException("Local node synchronization did not report progress.");
            await Task.WhenAll(node.Stop(),node.Stop());if(node.Running||!Directory.Exists(node.DirectoryPath))throw new InvalidOperationException("Node stop lost its reusable public blocks.");
            // Exercise start/stop races using only this disposable --offline
            // daemon. Lifecycle methods must serialize and keep the saved DB.
            await Task.WhenAll(node.Start(CancellationToken.None),node.Stop());
            await node.Stop();
            if(node.Running||!Directory.Exists(node.DirectoryPath))throw new InvalidOperationException("Racing node lifecycle leaked a daemon or lost reusable blocks.");
            string protectedFile=Path.Combine(node.DirectoryPath,"independent.wvbackup");File.WriteAllText(protectedFile,"synthetic backup preservation check");bool protectedCopy=false;try{await node.DeleteDownloadedBlocks();}catch(IOException){protectedCopy=File.ReadAllText(protectedFile)=="synthetic backup preservation check";}if(!protectedCopy)throw new InvalidOperationException("Block cleanup removed an unrelated backup.");File.Delete(protectedFile);
            await node.DeleteDownloadedBlocks();if(Directory.Exists(node.DirectoryPath))throw new InvalidOperationException("Owned public block cleanup did not finish.");
        }finally{
            release.TrySetResult();if(held?.Running==true)held.Cancel.Cancel();if(held!=null)await held.Task;balanceJobs.Remove(mono.Key);providers=previousProviders;ProviderSettingsStore.AutoCheckMinutes=previousPeriod;balanceAttempts.Clear();foreach(var pair in oldAttempts)balanceAttempts[pair.Key]=pair.Value;
            balances.Clear();balanceTimes.Clear();foreach(var pair in oldBalances)balances[pair.Key]=pair.Value;foreach(var pair in oldTimes)balanceTimes[pair.Key]=pair.Value;if(stored==null)File.Delete(providerFile);else File.WriteAllBytes(providerFile,stored);FluentTheme.SetDateTimeFormats(date,time);FluentTheme.Apply(this,false,false);Navigate("wallets");Directory.Delete(sandbox,true);
        }
    }
}
