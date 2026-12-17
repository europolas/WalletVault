using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
namespace WalletVault;
public partial class MainWindow
{
    private async Task CheckTransactions0332(Action<string> save)
    {
        var previousProviders=providers;string? previousFilter=historyFilter;
        double previousWidth=Width,previousHeight=Height;
        providers=records.Values.Select(Network).Distinct().ToDictionary(n=>n,n=>new ProviderConnection{ProviderId="custom",Endpoint="http://127.0.0.1:1"});
        var ids=records.Keys.ToArray();long stamp=DateTimeOffset.UtcNow.ToUnixTimeSeconds()-3600;
        JsonObject Fiat()=>new(){["values"]=new JsonObject{["USD"]="125",["EUR"]="110"},["quoted_unix"]=stamp,["source"]="Synthetic historical quote"};
        JsonArray Journal()=>new(ids.Select(id=>(JsonNode)new JsonObject{["id"]=id,["vault_id"]=id,["network"]=Network(records[id]),["txid"]="synthetic-"+id+"-0",["state"]="confirmed",["created_unix"]=stamp,["amount"]="0.125",["symbol"]=AssetOf(records[id]).Symbol,["fiat"]=Fiat()}).ToArray());
        int loads=0;bool pause=false;var pauseEntered=new TaskCompletionSource();var pauseRelease=new TaskCompletionSource();
        async Task<JsonObject> Read(Dictionary<string,object?> request,CancellationToken token) {
            token.ThrowIfCancellationRequested();
            if(request["action"]?.ToString()=="transfer_history")return new JsonObject{["entries"]=Journal()};
            if(request["action"]?.ToString()!="address_history")return new JsonObject();
            loads++;if(pause){pauseEntered.TrySetResult();await pauseRelease.Task.WaitAsync(token);}
            string id=request["vault_id"]!.ToString()!;if(Network(records[id])=="tron")throw new IOException("Synthetic provider unavailable");
            bool older=request["cursor"]!=null;var data=new JsonArray();
            for(int i=older?3:0;i<(older?4:3);i++)data.Add(new JsonObject{["txid"]="synthetic-"+id+"-"+i,["direction"]=i==1?"Received":"Sent",["amount"]="0.125",["symbol"]=AssetOf(records[id]).Symbol,["state"]=i==2?"Failed":"Confirmed",["time"]=stamp-i*60,["confirmations"]=2L});
            return new JsonObject{["entries"]=data,["next"]=older?null:"synthetic-older",["scope"]="Synthetic public history"};
        }
        async Task Layout(){await Dispatcher.InvokeAsync(()=>UpdateLayout(),System.Windows.Threading.DispatcherPriority.ContextIdle);await Dispatcher.InvokeAsync(()=>UpdateLayout(),System.Windows.Threading.DispatcherPriority.ContextIdle);}
        async Task Ready(TransactionsView view){var wait=Stopwatch.StartNew();while(!view.Refresh.IsEnabled&&wait.Elapsed<TimeSpan.FromSeconds(8))await Task.Delay(25);await Layout();if(!view.Refresh.IsEnabled)throw new InvalidOperationException("Transaction load did not finish.");}
        try {
            historyFilter=null;historyDirection="All";FluentTheme.SetTransactionColumns(FluentTheme.DefaultTransactionColumns().Select(c=>c with{Visible=true}),true);
            Navigate("history");var initialRead=navigationTask;await ShowHistory(Read);await initialRead;await Layout();
            var view=transactionView!;
            if(view.Rows.Columns.Count!=10||view.Rows.Items.Count<10||!view.Issues.IsEnabled||view.Total.Text!="Total $8.75")throw new InvalidOperationException("Transaction rows, partial sum or source warning missing: "+view.Rows.Items.Count+"; "+view.Progress.Text+"; "+view.Total.Text+"; "+view.Progress.ToolTip);
            if(view.Rows.Items.OfType<HistoryRow>().Any(r=>r.Wallet.Contains(" / ")||r.Label.Length==0||r.Currency.Length==0))throw new InvalidOperationException("Wallet/label/currency are not separate values.");
            if(view.Rows.Items.OfType<HistoryRow>().Any(r=>r.Direction=="Received"&&r.Fiat!="—"))throw new InvalidOperationException("An unrecorded historical quote was invented.");
            if(view.Details.IsVisible||view.Rows.SelectedItem!=null||view.Rows.Columns.Last().Header?.ToString()!="")throw new InvalidOperationException("Transaction details must start hidden with an unnamed final action column.");
            view.Direction.SelectedItem="Received";await Layout();
            if(view.Rows.Items.OfType<HistoryRow>().Any(r=>r.Direction!="Received")||view.Total.Visibility!=Visibility.Collapsed||view.Total.Text!="")throw new InvalidOperationException("Direction filter or filtered historical total failed.");
            view.Direction.SelectedItem="Sent";await Layout();if(view.Rows.Items.OfType<HistoryRow>().Any(r=>r.Direction!="Sent"))throw new InvalidOperationException("Sent filter failed.");
            view.Direction.SelectedItem="All";await Layout();
            if(Math.Abs(view.Older.ActualHeight-view.ColumnSettings.ActualHeight)>.1||Math.Abs(view.Older.ActualHeight-TableDetails.FooterHeight)>.1)throw new InvalidOperationException("Transaction footer button heights differ.");
            var nativeRow=(DataGridRow)view.Rows.ItemContainerGenerator.ContainerFromIndex(0);
            var toggle=Descendants(nativeRow).OfType<Button>().Single(b=>System.Windows.Automation.AutomationProperties.GetName(b)=="Toggle row details");
            double beforeWidth=ActualWidth,beforeMinimum=MinWidth;toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await Layout();
            if(Math.Abs(ActualWidth-beforeWidth)>.1||MinWidth!=beforeMinimum)throw new InvalidOperationException("Transaction inspector resized the app window.");
            if(!view.Details.IsVisible||view.TransactionId.Text.Length==0||view.DetailFiat.Text!="$1.25")throw new InvalidOperationException("Transaction inspector missing details.");
            save("ui-wpf-transactions-inspector-light.png");toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await Layout();if(view.Details.IsVisible)throw new InvalidOperationException("Transaction inspector toggle did not close.");
            await CheckRowDoubleClick(view.Rows,()=>view.Details.IsVisible,save,"transactions");
            view.Issues.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));await Layout();
            if(ErrorOverlay.Visibility!=Visibility.Visible||!ErrorPromptMessage.Text.Contains("TRON history"))throw new InvalidOperationException("History warnings have no concrete explanation.");
            save("ui-wpf-history-source-explanation.png");ErrorPromptOk.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await Layout();
            var cached=view;int beforeCache=loads;Navigate("wallets");Navigate("history");await navigationTask;await Layout();
            if(!ReferenceEquals(transactionView,cached)||loads!=beforeCache)throw new InvalidOperationException("Revisiting Transactions repeated its queries.");
            string frozen=view.Total.Text;prices.SeedForUiChecks(NativeAsset("solana"),9999m,9999m);
            pause=true;view.Refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await pauseEntered.Task;await Layout();
            if(!view.Rows.IsEnabled||view.Loading.IsVisible||view.Rows.Items.Count==0)throw new InvalidOperationException("Refreshing history must preserve interactive rows without a whole-batch overlay.");
            save("ui-wpf-transactions-loading-existing-rows.png");pause=false;pauseRelease.SetResult();await Ready(view);
            if(view.Total.Text!=frozen)throw new InvalidOperationException("History changed when today's quote changed.");
            int count=view.Rows.Items.Count;view.Older.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await Ready(view);
            if(view.Rows.Items.Count<=count||view.Older.Visibility!=Visibility.Collapsed||view.Total.Text!=frozen)throw new InvalidOperationException("History pagination duplicates or reprices rows.");
            foreach(bool dark in new[]{false,true})foreach(double factor in new[]{1d,1.5,2.25}) {
                FluentTheme.Apply(this,dark,false);TextScale.Apply(this,factor);AdaptNavigation();
                MinWidth=960;Width=1120;Height=720;await Layout();view.FitColumns();await Layout();
                view.Rows.SelectedIndex=0;await Layout();
                if(ScrollViewer.GetHorizontalScrollBarVisibility(view.Rows)!=ScrollBarVisibility.Disabled||view.Rows.SelectionUnit!=DataGridSelectionUnit.FullRow)throw new InvalidOperationException("Transactions must select full rows and size their columns within the viewport.");
                if(Descendants(view.Rows).OfType<DataGridCell>().Any(c=>c.Focusable||c.FocusVisualStyle!=null))throw new InvalidOperationException("A transaction cell still has independent focus.");
                var columns=view.Rows.Columns.Where(c=>c.Visibility==Visibility.Visible).OrderBy(c=>c.DisplayIndex).ToArray();
                var header=Descendants(view.Rows).OfType<DataGridColumnHeader>().Where(h=>h.Column!=null&&h.IsVisible).ToArray();
                if(header.Length<2||header.Any(h=>h.FontWeight!=FontWeights.Normal)||header.Any(h=>h.Column==columns.Last()&&h.BorderThickness.Right!=0))throw new InvalidOperationException("Transaction headers differ from the Wallets style.");
                if(view.Surface.Clip is not RectangleGeometry clip||clip.RadiusX!=7||Math.Abs(view.Rows.RowHeight-TableDetails.RowHeight)>.1||Math.Abs(view.Rows.ColumnHeaderHeight-TableDetails.HeaderHeight)>.1)throw new InvalidOperationException("Transaction surface corners or row alignment differ.");
                var action=header.SingleOrDefault(h=>h.Column==columns.Last());
                if(action==null||Math.Abs(action.ActualWidth-TableDetails.ActionWidth)>1)
                    throw new InvalidOperationException("The row action did not fit in the table viewport.");
                var timeColumn=view.Rows.Columns.Single(c=>c.SortMemberPath=="Date");
                if(timeColumn.Visibility!=Visibility.Visible)throw new InvalidOperationException("Time must be visible when enabled.");
                save("ui-wpf-transactions-"+(dark?"dark":"light")+"-"+(int)(factor*100)+".png");
                if(factor==1) {
                    view.Rows.SelectedItem=null;Width=900;Height=640;await Layout();save("ui-wpf-transactions-"+(dark?"dark":"light")+"-minimum.png");
                    Width=1680;Height=960;await Layout();save("ui-wpf-transactions-"+(dark?"dark":"light")+"-wide.png");
                }
            }
            TextScale.Apply(this,1);FluentTheme.Apply(this,false,false);MinWidth=960;Width=1120;Height=720;await Layout();
            view.ColumnSettings.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await Layout();
            if(view.ColumnSettings.ContextMenu?.Items.Count!=9)throw new InvalidOperationException("Nine transaction column choices required.");
            T Named<T>(string name)where T:FrameworkElement=>view.ColumnSettings.ContextMenu!.Items.Cast<MenuItem>().SelectMany(i=>Descendants((Grid)i.Header)).OfType<T>().Single(e=>System.Windows.Automation.AutomationProperties.GetName(e)==name);
            if(!Named<CheckBox>("Time").IsEnabled)throw new InvalidOperationException("Time cannot be hidden.");Named<CheckBox>("Time").IsChecked=false;await Layout();if(view.Rows.Columns.Single(c=>c.SortMemberPath=="Date").Visibility!=Visibility.Collapsed)throw new InvalidOperationException("Time checkbox did not hide its column.");
            Named<CheckBox>("Network").IsChecked=false;await Layout();
            Named<Button>("Move Amount (historical fiat) left").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await Layout();
            if(view.Rows.Columns[3].Visibility!=Visibility.Collapsed||view.Rows.Columns[6].DisplayIndex>=view.Rows.Columns[5].DisplayIndex)throw new InvalidOperationException("Transaction columns did not change.");
            if(view.Rows.FrozenColumnCount!=0)throw new InvalidOperationException("Time is still frozen.");
            save("ui-wpf-transactions-columns.png");view.ColumnSettings.ContextMenu!.IsOpen=false;
            FluentTheme.Initialize(this,true);
            if(FluentTheme.TransactionColumns.Single(c=>c.Id=="network").Visible||FluentTheme.TransactionColumns[6].Id!="amount_fiat")throw new InvalidOperationException("Transaction preferences were not saved.");
            using(var doc=JsonDocument.Parse(AppearanceSnapshot()))if(doc.RootElement.GetProperty("transaction_columns").GetArrayLength()!=9)throw new InvalidOperationException("SFTP appearance omits transaction columns.");
            FluentTheme.SetTransactionColumns(FluentTheme.TransactionColumns.Select(c=>c with{Visible=false}));
            if(FluentTheme.TransactionColumns.Count(c=>c.Visible)!=1)throw new InvalidOperationException("All-hidden transaction columns accepted.");
            var asset=NativeAsset("solana");var quote=new PriceQuote(10m,9m,DateTimeOffset.UtcNow,Stopwatch.GetTimestamp());
            var captured=TransactionFiat.Capture(quote,"0.123456789",asset)!;
            var snapshot=JsonSerializer.SerializeToNode(captured)!.AsObject();
            if(TransactionFiat.Cents(snapshot,"USD")!=123||TransactionFiat.Cents(snapshot,"GBP")!=null)throw new InvalidOperationException("Historical amount calculation or missing currency handling failed.");
            if(TransactionFiat.Capture(quote with{UpdatedAt=DateTimeOffset.UtcNow.AddHours(-1)},"1",asset)!=null)throw new InvalidOperationException("Expired quote captured as a submission quote.");
            view.Scope.SelectedValue=ids[0];await Ready(view);
            if(view.Rows.Items.OfType<HistoryRow>().Any(r=>!r.Key.StartsWith(ids[0]+":")))throw new InvalidOperationException("Transaction address filter failed.");
            FluentTheme.SetTransactionColumns(FluentTheme.DefaultTransactionColumns().Select(c=>c with{Visible=true}),true);Width=1680;Height=900;ResetHistory();historyFilter=null;var entered=new TaskCompletionSource();var release=new TaskCompletionSource();int slowCalls=0;
            async Task<JsonObject> Slow(Dictionary<string,object?> request,CancellationToken token){
                slowCalls++;if(request["action"]?.ToString()=="transfer_history")return new(){["entries"]=new JsonArray()};
                entered.TrySetResult();await release.Task.WaitAsync(token);return new(){["entries"]=new JsonArray(),["scope"]="Synthetic bounded history"};
            }
            var pending=ShowHistory(Slow);await entered.Task;await Layout();var loadingView=transactionView!;
            var loadingHeaders=Descendants(loadingView.Rows).OfType<DataGridColumnHeader>().Where(h=>h.Column!=null&&h.Column.SortMemberPath!="__details"&&h.IsVisible).ToArray();
            if(loadingHeaders.Length!=9||loadingView.Rows.Columns.Count(c=>c.Visibility==Visibility.Visible)!=10||loadingHeaders.Any(h=>string.IsNullOrWhiteSpace(h.Content?.ToString())||h.FontWeight!=FontWeights.Normal))throw new InvalidOperationException("Loading table lost its enabled native column headers.");
            if(!loadingView.Rows.IsEnabled||loadingView.Loading.IsVisible)throw new InvalidOperationException("Background loading must keep the table interactive without an overlay.");
            foreach(bool dark in new[]{false,true}){
                FluentTheme.Apply(this,dark,false);FluentTheme.SetTransactionColumns(FluentTheme.DefaultTransactionColumns().Select(c=>c with{Visible=c.Id=="time"}));ConfigureTransactionColumns(loadingView);await Layout();WalletTableVisuals.Overlay(loadingView.Rows);await Layout();
                var presenter=Descendants(loadingView.Rows).OfType<DataGridColumnHeadersPresenter>().Single();
                var filler=(DataGridColumnHeader)presenter.Template.FindName("PART_FillerColumnHeader",presenter);
                var timeHeader=Descendants(loadingView.Rows).OfType<DataGridColumnHeader>().Single(h=>h.Column?.SortMemberPath=="Date");timeHeader.ApplyTemplate();filler.ApplyTemplate();
                var timeBorder=(Border)timeHeader.Template.FindName("HeaderSurface",timeHeader);var remainderBorder=(Border)filler.Template.FindName("HeaderSurface",filler);
                var expected=((SolidColorBrush)loadingView.FindResource("CanvasBrush")).Color;
                if(timeBorder.BorderThickness!=new Thickness(0,0,1,1)||remainderBorder.BorderThickness!=new Thickness(0,0,0,1)||filler.SeparatorVisibility!=Visibility.Collapsed||((SolidColorBrush)timeBorder.Background).Color!=expected||((SolidColorBrush)remainderBorder.Background).Color!=expected)throw new InvalidOperationException("Time/filler header borders or loading backgrounds differ.");
                save("ui-wpf-transactions-time-only-header-"+(dark?"dark":"light")+".png");
            }
            FluentTheme.Apply(this,false,false);FluentTheme.SetTransactionColumns(FluentTheme.DefaultTransactionColumns().Select(c=>c with{Visible=true}),true);ConfigureTransactionColumns(loadingView);await Layout();
            save("ui-wpf-transactions-loading-overlay.png");int beforeNavigate=slowCalls;
            Navigate("wallets");Navigate("history");await navigationTask;await Layout();
            if(!ReferenceEquals(transactionView,loadingView)||slowCalls!=beforeNavigate)throw new InvalidOperationException("Navigating during initial loading restarted history.");
            release.SetResult();await pending.WaitAsync(TimeSpan.FromSeconds(5));await Layout();
            if(loadingView.Loading.IsVisible||!loadingView.Rows.IsEnabled||loadingView.Empty.Text.Contains("Loading"))throw new InvalidOperationException("Completed history kept a stale loading state.");
            if(Descendants(loadingView.Rows).OfType<DataGridColumnHeader>().Count(h=>h.Column!=null&&h.Column.SortMemberPath!="__details"&&h.IsVisible)!=9)throw new InvalidOperationException("Empty transaction table lost its column headers.");
            save("ui-wpf-transactions-empty-headers.png");
            var cancelledEntered=new TaskCompletionSource();
            async Task<JsonObject> Never(Dictionary<string,object?> request,CancellationToken token){cancelledEntered.TrySetResult();await Task.Delay(Timeout.Infinite,token);return new();}
            pending=ShowHistory(Never);await cancelledEntered.Task;Navigate("wallets");CancelReadOperations();await pending.WaitAsync(TimeSpan.FromSeconds(5));
            if(ContentHost.Content is not WalletDashboard)throw new InvalidOperationException("Cancelled history overwrote the next page.");
        } finally {
            ResetHistory();providers=previousProviders;historyFilter=previousFilter;FluentTheme.SetTransactionColumns(FluentTheme.DefaultTransactionColumns(),true);
            TextScale.Apply(this,1);FluentTheme.Apply(this,false,false);MinWidth=960;Width=previousWidth;Height=previousHeight;Navigate("wallets");
        }
    }
}
