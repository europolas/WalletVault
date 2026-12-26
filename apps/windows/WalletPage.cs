using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Shapes;
namespace WalletVault;

public partial class MainWindow
{
    private Border? walletWorkspace, inspectorCard;
    private Grid? walletColumns;
    private WalletDashboard? dashboard;
    private string? walletNetwork;
    private sealed record WalletScope(string Id,string Name);
    private void ShowWallets()
    {
        page = "wallets";
        if (walletId == null) walletNetwork = null;
        ApplyPageLayout();
        AdaptNavigation();
        PageHeading.Visibility = Visibility.Collapsed;
        BackButton.Visibility = Visibility.Collapsed;
        var view = new WalletDashboard();
        view.OpenProtection += row => { if(row is WalletRow record && !busy) OpenWalletProtection(record.Id); };
        view.AddressVisibility.Click += (_,_)=>{ if(selectedId is {} id && !busy)OpenWalletProtection(id); };
        if (!paired && !standardProtection && core.Remote == null && records.Count == 0)
        {
            view.EmptyRecoveryActions.Children.Add(FirstRunButton("Connect existing SFTP", ShowExistingSftpProfile));
            var restore = FirstRunButton("Restore from backup", ShowRestoreExistingProfile);
            restore.Margin = new(8, 0, 0, 0);
            view.EmptyRecoveryActions.Children.Add(restore);
        }
        else view.EmptyRecoveryActions.Visibility = Visibility.Collapsed;
        selectedId=null;
        dashboard = view;
        string? openedRow=null;
        void Toggle(object row){
            if(row is not WalletRow record)return;
            bool close=view.InspectorCard.Visibility==Visibility.Visible&&openedRow==record.Id;
            view.Records.SelectedItem=record;selectedId=record.Id;SetWalletInspector(!close);GuideFact(close?"wallet-close":"wallet-open");openedRow=close?null:record.Id;FillInspector();
        }
        TableDetails.UseSharedRows(view.Records);
        TableDetails.BindClose(view.CloseDetails,view.Records,()=>SetWalletInspector(false));
        view.Records.Columns.Add(TableDetails.Column(view,Toggle,nameof(WalletRow.DetailsActionName)));TableDetails.EnableRowToggle(view.Records,Toggle);
        ConfigureWalletColumns(view);
        UpdateStorageIndicator();
        ContentHost.Content = view;
        recordList = view.Records;
        inspector = view.Inspector;
        actionGroup = view.RecordActions;
        sendButton = view.Send;
        refreshButton = view.Refresh;
        moreButton = view.More;
        walletWorkspace = view.WalletWorkspace;
        inspectorCard = view.InspectorCard;
        walletColumns = view.WalletColumns;
        pageSearch = view.SearchBox;
        view.SearchBox.IsKeyboardFocusWithinChanged += (_,_) => view.SearchHint.Visibility = view.SearchBox.Text.Length==0 && !view.SearchBox.IsKeyboardFocusWithin ? Visibility.Visible : Visibility.Collapsed;
        view.SearchBox.Text = search;
        view.SearchHint.Visibility = search.Length == 0 && !view.SearchBox.IsKeyboardFocusWithin ? Visibility.Visible : Visibility.Collapsed;
        view.SearchBox.TextChanged += (_, _) => { search = view.SearchBox.Text;if(search.Length>0)GuideFact("wallet-search"); view.SearchHint.Visibility = search.Length == 0 && !view.SearchBox.IsKeyboardFocusWithin ? Visibility.Visible : Visibility.Collapsed; RefreshWalletList(); };
        view.CreateKey.Click += (_, _) => Navigate("create");
        view.AddKeys.Click += (_, _) => Navigate("import");
        view.Send.Click += async (_, _) => { if (!busy) await SendCrypto(); };
        view.Refresh.Click += async (_, _) => { if (!busy) await RefreshBalance(); };
        view.More.Click += (_, _) => ShowMore();
        view.CopyAddress.Click += (_, _) => { if (Selected is not { } file || ReserveShortcut(file)) return; CopyPublicAddress(Text(Record(file)["address"]));GuideComplete(8,"A public address was copied to the clipboard."); Status.Text = "Public address copied."; };
        var scopes=new[]{new WalletScope("all","All wallets"),new WalletScope("status:unverified","Not verified this session")}.Concat(records.Values.GroupBy(WalletIdOf).Select(g=>new WalletScope(g.Key,WalletNameOf(g.First())))).ToArray();
        if(!scopes.Any(s=>s.Id==walletId))walletId=null;
        view.WalletSelector.ItemsSource=scopes;
        view.WalletSelector.SelectedValue=scopes.Any(s=>s.Id==walletId)?walletId:"all";
        view.WalletSelector.SelectionChanged+=(_,_)=>{walletId=view.WalletSelector.SelectedValue as string; if(walletId=="all")walletId=null;walletNetwork=null;GuideFact("wallet-filter");RefreshWalletList();UpdateWalletTotals();};
        recordList.Sorting+=(_,e)=>Dispatcher.BeginInvoke(new Action(()=>{if(e.Column.SortDirection!=null)GuideFact("wallet-columns");}));
        recordList.SelectionChanged += (_, _) => { selectedId = (recordList.SelectedItem as WalletRow)?.Id; FillInspector(); };

        void FitRecordColumns()
        {
            if(view.Records.ActualWidth<=0)return;
            view.OverlayVerticalScrollBar();
            bool expanded=view.InspectorCard.Visibility==Visibility.Visible;
            double gap=TableDetails.InspectorGap(view.WalletColumns.ActualWidth);
            if(expanded)
            {
                view.InspectorColumn.Width=new GridLength(TableDetails.InspectorWidth(view.WalletColumns.ActualWidth)+gap);
                view.InspectorCard.Margin=new Thickness(gap,0,0,0);
            }
            TableDetails.FitWallets(view.Records);
            TableDetails.FitFooter(view.WalletColumns,view.TableFooter,view.InspectorCard);
        }
        view.Records.SizeChanged += (_, _) => FitRecordColumns();
        view.Records.AddHandler(ScrollViewer.ScrollChangedEvent,new ScrollChangedEventHandler((_,e)=>{if(e.ViewportWidthChange!=0)FitRecordColumns();}));
        view.ColumnSettings.Click+=(_,_)=>ShowWalletColumns(view,FitRecordColumns);
        view.WalletColumns.SizeChanged+=(_,_)=>FitRecordColumns();
        bool fitQueued=false;
        view.Records.ItemContainerGenerator.ItemsChanged += (_, _) => {if(fitQueued)return;fitQueued=true;view.Dispatcher.BeginInvoke(new Action(()=>{fitQueued=false;FitRecordColumns();}), System.Windows.Threading.DispatcherPriority.Loaded);};
        bool inspectorRefreshQueued = false;
        void QueueInspector()
        {
            if (inspectorRefreshQueued) return;
            inspectorRefreshQueued = true;
            view.Dispatcher.BeginInvoke(new Action(() =>
            {
                inspectorRefreshQueued = false;
                if (ReferenceEquals(dashboard, view)) FillInspector();
            }), System.Windows.Threading.DispatcherPriority.Loaded);
        }
        void AdaptWallets()
        {
            double w = view.WalletColumns.ActualWidth;
            if (w <= 0)
                return;
            view.InspectorColumn.Width = new GridLength(view.InspectorCard.Visibility==Visibility.Visible?TableDetails.InspectorWidth(w)+TableDetails.InspectorGap(w):0);
            view.VerifyAll.Height=view.RefreshTotals.Height=view.ColumnSettings.Height=TableDetails.FooterHeight;
            view.Records.RowHeight = TableDetails.RowHeight;
            view.Records.ColumnHeaderHeight = TableDetails.HeaderHeight;
            FitRecordColumns();
            QueueInspector();
        }
        view.SizeChanged += (_, _) => AdaptWallets();
        view.Inspector.SizeChanged += (_, _) => QueueInspector();
        view.InspectorCard.SizeChanged += (_, _) => QueueInspector();
        RefreshWalletList();
        UpdateWalletTotals();
        var freshness = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        freshness.Tick += (_, _) =>
        {
            UpdateWalletTotals();
            if (ReferenceEquals(dashboard,view) && Monitoring) RefreshMonitorIndicators();
        }; freshness.Start(); view.Unloaded += (_, _) => freshness.Stop();
        var cooldown=new System.Windows.Threading.DispatcherTimer{Interval=TimeSpan.FromSeconds(1)};cooldown.Tick+=(_,_)=>UpdateTotalsCooldown(view);view.Loaded+=(_,_)=>cooldown.Start();view.Unloaded+=(_,_)=>cooldown.Stop();UpdateTotalsCooldown(view);
        view.RefreshTotals.Click += async (_, _) => {if(!busy)await RefreshPortfolio(view,true);};
        view.VerifyAll.IsEnabled=records.Count>0;
        view.VerifyAll.Click+=async (_,_)=>await VerifyAllRecords();
    }
    private void SetWalletInspector(bool open)
    {
        if(dashboard is not {} view)return;
        view.InspectorCard.Visibility=open?Visibility.Visible:Visibility.Collapsed;
        double gap=TableDetails.InspectorGap(view.WalletColumns.ActualWidth);
        view.InspectorColumn.Width=new GridLength(open?TableDetails.InspectorWidth(view.WalletColumns.ActualWidth)+gap:0);
        view.InspectorCard.Margin=new Thickness(gap,0,0,0);
        TableDetails.FitWallets(view.Records);
        if(!open)ConfigureWalletColumns(view);
    }
    private static int AssetOrder(JsonObject file) => Network(file) switch { "ethereum" => 0, "bitcoin" => 1, "solana" => 2, "monero" => 3, "tron" => 4, "base" => 5, "arbitrum" => 6, _ => 7 };
    private sealed record WalletRow(string Id, string Label, string Symbol, string Network, string Address, string Balance, string FullAddress, ImageSource Icon) : System.ComponentModel.INotifyPropertyChanged
    {
        // Native DataGrid selection uses stable item identity. Live balance and
        // binding subscriptions must never change a row's equality/hash code.
        public bool Equals(WalletRow? other)=>other is not null&&Id==other.Id;
        public override int GetHashCode()=>StringComparer.Ordinal.GetHashCode(Id);
        public override string ToString()=>$"{Label} · {Symbol} · {Network} · address ending {FullAddress[Math.Max(0,FullAddress.Length-6)..]}";
        public string DetailsActionName=>$"Toggle details for {this}";
        private AddressIndicator? indicator;
        public AddressIndicator? Indicator { get=>indicator;set{indicator=value;PropertyChanged?.Invoke(this,new(nameof(Indicator)));} }
        private string fiatBalance="Not queried";
        public string FiatBalance {get=>fiatBalance;set{if(fiatBalance!=value){fiatBalance=value;PropertyChanged?.Invoke(this,new(nameof(FiatBalance)));}}}
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
        private string balance=Balance;
        public string Balance {get=>balance;set{if(balance!=value){balance=value;PropertyChanged?.Invoke(this,new(nameof(Balance)));PropertyChanged?.Invoke(this,new(nameof(BalanceUnknown)));}}}
        private double balanceOpacity=1,fiatOpacity=1;private string balanceChecked="";
        public double BalanceOpacity{get=>balanceOpacity;set{balanceOpacity=value;PropertyChanged?.Invoke(this,new(nameof(BalanceOpacity)));}}
        public double FiatOpacity{get=>fiatOpacity;set{fiatOpacity=value;PropertyChanged?.Invoke(this,new(nameof(FiatOpacity)));}}
        public string BalanceChecked{get=>balanceChecked;set{balanceChecked=value;PropertyChanged?.Invoke(this,new(nameof(BalanceChecked)));}}
        public bool BalanceUnknown => Balance == "Not queried";
    }
    private void RefreshWalletList()
    {
        if (recordList == null)
            return;
        if (dashboard != null)
        {
            bool empty = records.Count == 0;
            dashboard.WorkspaceColumns.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            dashboard.TableFooter.Visibility=dashboard.WorkspaceColumns.Visibility;
            Grid.SetRowSpan(dashboard.WalletWorkspace,empty?2:1);
            dashboard.EmptyWorkspace.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            if(empty)SetWalletInspector(false);
            Grid.SetColumnSpan(dashboard.WalletWorkspace, empty ? 2 : 1);
        }
        string? previous = selectedId;
        var list = recordList;
        list.Items.Clear();
        foreach (var file in records.Values.OrderBy(AssetOrder).ThenBy(RecordNameOf))
        {
            if (!WalletMatchesScope(file) || walletNetwork != null && Network(file) != walletNetwork)
                continue;
            string symbol = Text(Record(file)["asset"]!["symbol"]), address = Text(Record(file)["address"]), id = Text(Header(file)["vault_id"]);
            string haystack = RecordNameOf(file) + " " + symbol + " " + AssetIcons.Name(symbol) + " " + NetworkLabel(Network(file)) + " " + address;
            if (!haystack.Contains(search, StringComparison.CurrentCultureIgnoreCase))
                continue;
            string label=RecordNameOf(file)+(recordsWithIntegrityErrors.Contains(id)?" · integrity error":"");
            var item = new WalletRow(id, label, symbol, NetworkLabel(Network(file)), Short(address), BalanceDisplay(file), address, AssetIcons.Image(symbol, 32).Source){FiatBalance=FiatBalanceOf(file), Indicator=IndicatorFor(file)};
            UpdateBalanceAppearance(item,file);list.Items.Add(item);
            if (item.Id == previous)
                list.SelectedItem = item;
        }
        if(list.SelectedItem==null)SetWalletInspector(false);
        if(dashboard is {} view) view.EmptyWalletFilter.Visibility=records.Count>0&&list.Items.Count==0?Visibility.Visible:Visibility.Collapsed;
        FillInspector();
        UpdateWalletTotals();
    }
    private bool WalletMatchesScope(JsonObject file)=>walletId=="status:unverified"?!verified.Contains(Text(Header(file)["vault_id"])):walletId==null||WalletIdOf(file)==walletId;
    private Border Rule()
    {
        var line = new Border { Height = 1 };
        line.SetResourceReference(Border.BackgroundProperty, "StrokeBrush");
        return line;
    }
    private void FillInspector()
    {
        if (dashboard is not { } view)
            return;
        bool selected = Selected is { };
        view.EmptyHeading.Visibility = view.EmptyHint.Visibility = selected ? Visibility.Collapsed : Visibility.Visible;
        view.RecordHeader.Visibility = view.RecordMetadata.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        foreach (var button in new[] { view.Send, view.Refresh, view.More })
            button.IsEnabled = selected && !busy;
        if (Selected is not { } file)
            return;
        string symbol = Text(Record(file)["asset"]!["symbol"]);
        view.RecordIcon.Source = AssetIcons.Image(symbol, 36).Source;
        view.RecordTitle.Text = symbol + " · " + NetworkLabel(Network(file));
        view.RecordLabel.Text = RecordNameOf(file);
        view.WalletValue.Text = WalletNameOf(file);
        view.NetworkValue.Text = NetworkLabel(Network(file));
        view.AddressValue.Text = TableDetails.Mask(Text(Record(file)["address"]));
        view.BalanceValue.Text = BalanceDisplay(file);
        view.FiatValue.Text=FiatBalanceOf(file);
        view.BalanceValue.ToolTip = balanceTimes.TryGetValue(selectedId!, out var time) ? view.BalanceValue.Text + " · " + FluentTheme.FormatDateTime(time) : view.BalanceValue.Text;
        view.VerifiedValue.Text = RecordVerificationStatus(selectedId!);
        SetInspectorVisibility(view,file);
        view.RecordMetadata.Visibility = Visibility.Visible;
        view.InspectorInfo.ToolTip = null;
    }
    private string RecordVerificationStatus(string id) => recordsWithIntegrityErrors.Contains(id)
        ? "Record integrity error" : verified.Contains(id) ? "Verified" : "Not verified yet";
    private void ShowMore()
    {
        if (Selected == null || moreButton == null)
            return;
        var menu = new ContextMenu();
        void Item(string label, Func<Task> action)
        {
            var item = new MenuItem { Header = label };
            item.Click += async (_, _) => { if (!busy) await action(); };
            menu.Items.Add(item);
        }
        Item("Transactions", () => { historyFilter=selectedId;Navigate("history");return navigationTask; });
        Item("Receive crypto", () => { ShowReceiveCrypto(); return Task.CompletedTask; });
        Item(Ui.Get("Ui_WalletPage_028"), VerifyRecord);
        if(Header(Selected)["version"]?.GetValue<int>() == 4)
            if (!standardProtection) Item("Check TPM record binding", CheckRecordTpmBinding);
        Item("Edit record", () => { ShowRecordEditor(false); return Task.CompletedTask; });
        Item("Delete key", () => { ShowRecordEditor(true); return Task.CompletedTask; });
        Item("Export private key", () => { ShowPrivateKeyAccess(); return Task.CompletedTask; });
        Item(Ui.Get("Ui_WalletPage_029"), () => { if (Selected is not { } file || ReserveShortcut(file)) return Task.CompletedTask; CopyPublicAddress(Text(Record(file)["address"])); Status.Text = Ui.Get("Ui_WalletPage_030"); return Task.CompletedTask; });
        Item(Ui.Get("Ui_WalletPage_031"), () => { ShowRecord(); return Task.CompletedTask; });
        Item(Ui.Get("Ui_WalletPage_033"), () => { Navigate("providers"); return Task.CompletedTask; });
        if (Network(Selected) == "monero")
            Item(Ui.Get("Ui_WalletPage_034"), () => { ShowMoneroAddress(); return Task.CompletedTask; });
        Item("Address protection",()=>{if(selectedId is {} id) OpenWalletProtection(id);return Task.CompletedTask;});
        menu.Resources.MergedDictionaries.Add(Resources);
        menu.PlacementTarget = moreButton;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Top;
        menu.VerticalOffset = -8;
        moreButton.ContextMenu = menu;
        menu.IsOpen = true;
    }
    private void ShowRecord()
    {
        if (Selected is not { } file)
            return;
        var body = FormBody(Ui.Get("Ui_WalletPage_035"), Ui.Get("Ui_WalletPage_036"));
        body.Children.Add(Card(T("Balance: " + balances.GetValueOrDefault(selectedId!, "Not queried") + "\nVerification: " + RecordVerificationStatus(selectedId!) + (balanceTimes.TryGetValue(selectedId!, out var time) ? "\nLast refreshed: " + FluentTheme.FormatDateTime(time) : ""))));
        body.Children.Add(Card(T(Ui.F("Ui_WalletPage_037", (WalletNameOf(file)), (RecordNameOf(file)), (NetworkLabel(Network(file))), (Text(Record(file)["address"])), (Text(Header(file)["recovery_policy"]))))));
        body.Children.Add(Compact(ActionButton("Export private key", ShowPrivateKeyAccess)));
    }
}
