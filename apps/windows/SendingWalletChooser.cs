using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
namespace WalletVault;
public partial class MainWindow
{
    private sealed class SenderChoice(string id,string wallet,string label,string address,string crypto,string fiat,string role):INotifyPropertyChanged
    {
        public string Role{get;}=role;public string Id{get;}=id;public string Wallet{get;}=wallet;public string Label{get;}=label;public string Address{get;}=address;
        private string cryptoValue=crypto,fiatValue=fiat;
        public string Crypto{get=>cryptoValue;set{cryptoValue=value;PropertyChanged?.Invoke(this,new(nameof(Crypto)));}}
        public string Fiat{get=>fiatValue;set{fiatValue=value;PropertyChanged?.Invoke(this,new(nameof(Fiat)));}}
        public event PropertyChangedEventHandler? PropertyChanged;
        public override string ToString()=>$"{Wallet} / {Label} · {Crypto}";
    }
    private async Task ShowSendingWalletChooser(SavedRecipient recipient,KeyValuePair<string,JsonObject>[] matches)
    {
        page="choose_sender";returnPage="address_book";
        Header("Choose sending wallet","Choose the key that will fund this payment.");BackButton.Visibility=Visibility.Visible;
        var root=new Grid();root.RowDefinitions.Add(new(){Height=GridLength.Auto});root.RowDefinitions.Add(new(){Height=new GridLength(1,GridUnitType.Star)});root.RowDefinitions.Add(new(){Height=GridLength.Auto});
        var summary=new StackPanel();summary.Children.Add(T("To "+recipient.Name+" · "+recipient.Asset.Symbol+" · "+recipient.NetworkLabel,"Subtitle"));
        var to=new TextBox{Text=recipient.Address,IsReadOnly=true,Margin=new Thickness(0,8,0,0),ToolTip="Full recipient address"};summary.Children.Add(to);root.Children.Add(Card(summary,12));
        string Role(string id)=>records.TryGetValue(id,out var file)?PaymentRole(id,file):"";
        var choices=new ObservableCollection<SenderChoice>(matches.Select(k=>new SenderChoice(k.Key,WalletNameOf(k.Value),RecordNameOf(k.Value),Text(Record(k.Value)["address"]),BalanceDisplay(k.Value),FiatBalanceOf(k.Value),AssignedRole(k.Value))));
        bool showRoles=choices.Any(c=>c.Role!="");
        var table=new DataGrid{ItemsSource=choices,AutoGenerateColumns=false,IsReadOnly=true,CanUserAddRows=false,CanUserDeleteRows=false,CanUserResizeRows=false,CanUserResizeColumns=false,CanUserReorderColumns=false,HeadersVisibility=DataGridHeadersVisibility.Column,RowHeaderWidth=0,SelectionUnit=DataGridSelectionUnit.FullRow,SelectionMode=DataGridSelectionMode.Single,RowHeight=Math.Max(32,28*TextScale.TableFactor),ColumnHeaderHeight=Math.Max(32,28*TextScale.TableFactor),GridLinesVisibility=DataGridGridLinesVisibility.Horizontal,BorderThickness=new Thickness(0)};
        table.SetResourceReference(DataGrid.ColumnHeaderStyleProperty,"RecordColumnHeader");table.SetResourceReference(DataGrid.CellStyleProperty,"RecordCell");table.SetResourceReference(DataGrid.RowStyleProperty,"RecordRow");ScrollViewer.SetHorizontalScrollBarVisibility(table,ScrollBarVisibility.Disabled);
        foreach(var (heading,path,weight) in new[]{("Wallet","Wallet",1.2),("Label","Label",1.0),("Address","Address",1.5),("Balance","Crypto",1.8),(showRoles?"Role":"Value",showRoles?"Role":"Fiat",1.5)}) {
            if(path=="Address") {
                var text=new FrameworkElementFactory(typeof(MiddleAddressTextBlock));text.SetValue(StyleProperty,(Style)FindResource("TableText"));text.SetBinding(MiddleAddressTextBlock.AddressProperty,new Binding(path));text.SetValue(MarginProperty,new Thickness(8,0,8,0));text.SetValue(VerticalAlignmentProperty,VerticalAlignment.Center);
                table.Columns.Add(new DataGridTemplateColumn{Header=heading,CellTemplate=new DataTemplate{VisualTree=text},Width=new DataGridLength(weight,DataGridLengthUnitType.Star),MinWidth=0});
            } else table.Columns.Add(new DataGridTextColumn{Header=heading,Binding=new Binding(path),ElementStyle=(Style)FindResource("GridValue"),Width=new DataGridLength(weight,DataGridLengthUnitType.Star),MinWidth=0});
        }
        table.Columns[4].HeaderStyle=(Style)FindResource("RecordColumnHeader");
        table.SetResourceReference(DataGrid.HorizontalGridLinesBrushProperty,"StrokeBrush");
        table.SetValue(Border.CornerRadiusProperty,new CornerRadius(0));
        table.Padding=table.Margin=new Thickness(0);
        var surface=new Grid{Tag="sender_table_surface"};surface.Children.Add(table);
        surface.SizeChanged+=(_,_)=>surface.Clip=new System.Windows.Media.RectangleGeometry(new Rect(surface.RenderSize),7,7);
        var tableCard=Card(surface,0);tableCard.Margin=new Thickness(0);tableCard.ClipToBounds=true;
        Grid.SetRow(tableCard,1);root.Children.Add(tableCard);
        void FitTable(){
            table.RowHeight=table.ColumnHeaderHeight=Math.Max(32,28*TextScale.TableFactor);
            table.ApplyTemplate();WalletTableVisuals.Overlay(table);
            var viewport=Descendants(table).OfType<ScrollContentPresenter>().FirstOrDefault(v=>v.Name=="PART_ScrollContentPresenter");
            double width=viewport is {ActualWidth:>0}?viewport.ActualWidth:table.ActualWidth;
            double[] weights=[1.2,1,1.5,1.8,1.5];double used=0;
            for(int i=0;i<5;i++){double value=i==4?Math.Max(1,width-used):Math.Floor(width*weights[i]/weights.Sum());table.Columns[i].Width=new DataGridLength(Math.Max(1,value));used+=value;}
        }
        table.Loaded+=(_,_)=>FitTable();table.SizeChanged+=(_,_)=>FitTable();
        table.AddHandler(ScrollViewer.ScrollChangedEvent,new ScrollChangedEventHandler((_,e)=>{if(e.ViewportWidthChange!=0)FitTable();}));
        AutoHideScrollbars.Enable(table);
        var bottom=new StackPanel{Tag="form_body",Margin=VerticalBlockPanel.Before};Grid.SetRow(bottom,2);root.Children.Add(bottom);
        var source=new TextBox{IsReadOnly=true,ToolTip="Full sending address"};System.Windows.Automation.AutomationProperties.SetName(source,"Selected sending address");bottom.Children.Add(source);
        async Task Choose()
        {
            if(ActivityLocked || CanRehearseProtection || !ReferenceEquals(ContentHost.Content,root) ||
                table.SelectedItem is not SenderChoice choice || !records.TryGetValue(choice.Id,out var file) ||
                !AssetOf(file).Matches(recipient.Asset) || choice.Role!=Role(choice.Id) ||
                choice.Address!=Text(Record(file)["address"]))return;
            selectedId=choice.Id;
            await OpenSendCrypto(recipient);
        }
        var use=Compact(AsyncButton("Use this wallet",Choose,true));var cancel=Compact(ActionButton("Cancel",()=>Navigate("address_book")));if(showRoles)
        {
            var topUp=Compact(ActionButton("Review top-up",()=>{
                if(table.SelectedItem is not SenderChoice selected || Role(selected.Id)!="Spending")return;
                var scope=RoleGroup(records[selected.Id]);
                var vault=choices.FirstOrDefault(c=>Role(c.Id)=="Vault" && RoleGroup(records[c.Id])==scope);
                if(vault!=null)ReviewTopUp(vault.Id,selected.Id,()=>{if(CanRehearseProtection)ShowWalletRoles(()=>ShowAddressProtection());else Navigate("address_book");});
            }));
            topUp.IsEnabled=false;
            table.SelectionChanged+=(_,_)=>topUp.IsEnabled=table.SelectedItem is SenderChoice s && s.Role=="Spending" && Role(s.Id)==s.Role;
            ActionRow(bottom,use,topUp,cancel);
        }
        else ActionRow(bottom,use,cancel);
        var state=T("","Caption");state.Margin=new Thickness(0,8,0,0);bottom.Children.Add(state);
        void ShowBalanceTime()
        {
            if (table.SelectedItem is SenderChoice item && item.Role!=Role(item.Id))
            {
                state.Text="Verify both addresses before using the assigned roles.";
                return;
            }
            state.Text = table.SelectedItem is SenderChoice choice
                ? $"Balances in {recipient.Asset.Symbol} and {FluentTheme.FiatCurrency} · " +
                    (balanceTimes.TryGetValue(choice.Id, out var time) ? "Last checked: " + FluentTheme.FormatDateTime(time) : "Balance has not been checked.")
                : "Select a sending wallet.";
        }
        table.SelectionChanged+=(_,_)=>{use.IsEnabled=!CanRehearseProtection && table.SelectedItem is SenderChoice current && current.Role==Role(current.Id);if(table.SelectedItem is SenderChoice selected)source.Text=selected.Address;ShowBalanceTime();};
        table.MouseDoubleClick+=async(_,e)=>{if(e.ChangedButton==System.Windows.Input.MouseButton.Left&&e.OriginalSource is DependencyObject source&&ItemsControl.ContainerFromElement(table,source) is DataGridRow)await Choose();};
        ContentHost.Content=root;
        var preferred=choices.Where(c=>c.Role=="Spending" && Role(c.Id)=="Spending" && monitor.Roles[RoleGroup(records[c.Id])!].Suggest).ToArray();
        // Never pick a Vault as a fallback when a spending record is absent.
        if(preferred.Length==1)table.SelectedItem=preferred[0];
        else if(!showRoles)table.SelectedIndex=0;
        else {use.IsEnabled=false;ShowBalanceTime();}
        var cancelRead=new CancellationTokenSource();bool closed=false;root.Unloaded+=(_,_)=>{if(closed)return;closed=true;cancelRead.Cancel();cancelRead.Dispose();};
        bool Current()=>ReferenceEquals(ContentHost.Content,root)&&!cancelRead.IsCancellationRequested;
        try {
            foreach(var choice in choices){
                if(!Current())return;var file=records[choice.Id];string network=Network(file);
                if(!testing)await prices.Get(recipient.Asset,cancelRead.Token);if(!Current())return;
                choice.Crypto=BalanceDisplay(file);choice.Fiat=FiatBalanceOf(file);
            }
            if(Current())ShowBalanceTime();
        }catch(OperationCanceledException){}
    }
}
