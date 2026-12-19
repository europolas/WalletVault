using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
namespace WalletVault;

internal sealed class CreateKeyView : UserControl
{
    internal readonly AccessibleComboBox Wallet=new(){MinWidth=0},Quantity=new(){MinWidth=0,ItemsSource=new[]{1,2,3,4,5,6,7,8,9,10,15,20,30},SelectedItem=1};
    internal readonly TextBox WalletName=new(){Text="My wallet",MinWidth=0},Label=new(){Text="Main",MinWidth=0},RestoreHeight=new(){Text="0",MinWidth=0};
    internal readonly PasswordBox Password=new(){MinWidth=0};
    internal readonly Button Create=new(){HorizontalAlignment=HorizontalAlignment.Left,MinHeight=32};
    internal readonly Grid Matrix=new();
    internal readonly StackPanel Layout=new(){HorizontalAlignment=HorizontalAlignment.Stretch,VerticalAlignment=VerticalAlignment.Top};
    internal readonly Dictionary<string,CheckBox> Networks=[];
    internal readonly Dictionary<TokenAsset,CheckBox> Assets=[];
    private bool syncing;
    private readonly Grid walletSlot=new();
    internal readonly StackPanel MoneroGroup=new();
    private static TextBlock Caption(string text)=>new(){Text=text,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,0,0,4)};
    internal CreateKeyView()
    {
        Create.SetResourceReference(StyleProperty,"Primary");
        Content=Layout;HorizontalContentAlignment=HorizontalAlignment.Stretch;Layout.HorizontalAlignment=HorizontalAlignment.Left;SizeChanged+=(_,_)=>Layout.Width=Math.Max(0,ActualWidth);
        var top=new Grid();top.ColumnDefinitions.Add(new(){Width=new GridLength(1.5,GridUnitType.Star)});top.ColumnDefinitions.Add(new(){Width=new GridLength(12)});top.ColumnDefinitions.Add(new(){Width=new GridLength(1.6,GridUnitType.Star)});top.ColumnDefinitions.Add(new(){Width=new GridLength(12)});top.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});
        walletSlot.ColumnDefinitions.Add(new());walletSlot.ColumnDefinitions.Add(new(){Width=new GridLength(0)});walletSlot.ColumnDefinitions.Add(new(){Width=new GridLength(0)});walletSlot.Children.Add(Wallet);Grid.SetColumn(WalletName,2);walletSlot.Children.Add(WalletName);
        top.RowDefinitions.Add(new(){Height=GridLength.Auto});
        top.RowDefinitions.Add(new(){Height=GridLength.Auto});
        Field(top,"Wallet",walletSlot,0);Field(top,"Key label",Label,2);Field(top,"Keys quantity",Quantity,4);Layout.Children.Add(top);
        var surface=new Border{BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(8),Margin=new Thickness(0,12,0,12),Child=Matrix,ClipToBounds=true};surface.SetResourceReference(Border.BackgroundProperty,"CardBrush");surface.SetResourceReference(Border.BorderBrushProperty,"StrokeBrush");surface.SizeChanged+=(_,_)=>surface.Clip=new RectangleGeometry(new Rect(surface.RenderSize),8,8);
        foreach(double width in new[]{.345,.217,.209,.229})Matrix.ColumnDefinitions.Add(new(){Width=new GridLength(width,GridUnitType.Star)});
        AddRow();int col=0;foreach(string title in new[]{"Network","Native","USDC","USDT"})Cell(TableText(title),0,col++,true);
        foreach(string network in new[]{"bitcoin","ethereum","solana","monero","tron","base","arbitrum"}){
            int row=Matrix.RowDefinitions.Count;AddRow();var native=TokenAssets.Native(network);
            var group=new CheckBox{MinHeight=0,Padding=new Thickness(0),VerticalAlignment=VerticalAlignment.Center,HorizontalAlignment=HorizontalAlignment.Left,MinWidth=0};
            var name=new StackPanel{Orientation=Orientation.Horizontal};var icon=AssetIcons.Image(network=="base"?"BASE":network=="arbitrum"?"ARBITRUM":native.Symbol,20);icon.Margin=new Thickness(8,0,8,0);name.Children.Add(icon);name.Children.Add(TableText(MainWindow.NetworkDisplayName(network)));group.Content=name;Networks[network]=group;AutomationProperties.SetName(group,MainWindow.NetworkDisplayName(network));Cell(group,row,0);
            var choices=TokenAssets.ForNetwork(network);
            for(int c=1;c<4;c++){
                var asset=c==1?native:choices.FirstOrDefault(a=>a.Symbol==(c==2?"USDC":"USDT"));
                if(asset==null){var dash=TableText("—");dash.SetResourceReference(TextBlock.ForegroundProperty,"SecondaryTextBrush");dash.HorizontalAlignment=HorizontalAlignment.Center;Cell(dash,row,c);continue;}
                var assetText=TableText(asset.Symbol);assetText.Margin=new Thickness(8,0,0,0);var check=new CheckBox{MinHeight=0,Padding=new Thickness(0),Content=assetText,VerticalAlignment=VerticalAlignment.Center,HorizontalAlignment=HorizontalAlignment.Left,MinWidth=0};AutomationProperties.SetName(check,MainWindow.NetworkDisplayName(network)+" "+asset.Symbol);Assets[asset]=check;Cell(check,row,c);
                check.Checked+=(_,_)=>AssetChanged(network);check.Unchecked+=(_,_)=>AssetChanged(network);
            }
            group.Checked+=(_,_)=>{if(!syncing&&!Assets.Any(p=>p.Key.Network==network&&p.Value.IsChecked==true))Assets[native].IsChecked=true;};
            group.Unchecked+=(_,_)=>{if(syncing)return;syncing=true;foreach(var p in Assets.Where(p=>p.Key.Network==network))p.Value.IsChecked=false;syncing=false;UpdateCount();};
        }
        Layout.Children.Add(surface);
        var bottom=new Grid();bottom.ColumnDefinitions.Add(new());bottom.ColumnDefinitions.Add(new(){Width=new GridLength(12)});bottom.ColumnDefinitions.Add(new());
        var mono=MoneroGroup;Grid.SetColumn(mono,2);mono.Children.Add(Caption("Monero restore height"));mono.Children.Add(RestoreHeight);var hint=Caption("Leave 0 if unsure.");hint.SetResourceReference(TextBlock.ForegroundProperty,"SecondaryTextBrush");hint.Margin=new Thickness(0,4,0,0);mono.Children.Add(hint);bottom.Children.Add(mono);
        var passwordGroup=new StackPanel();passwordGroup.Children.Add(Caption(WizardFlowPage.PcPasswordLabel));passwordGroup.Children.Add(new PasswordRevealField(Password));Create.Margin=new Thickness(0,12,0,0);passwordGroup.Children.Add(Create);Grid.SetColumn(passwordGroup,0);bottom.Children.Add(passwordGroup);Layout.Children.Add(bottom);
        Wallet.SelectionChanged+=(_,_)=>{bool fresh=Wallet.SelectedIndex==0;WalletName.Visibility=fresh?Visibility.Visible:Visibility.Collapsed;WalletName.IsEnabled=fresh;walletSlot.ColumnDefinitions[0].Width=new GridLength(1,GridUnitType.Star);walletSlot.ColumnDefinitions[1].Width=new GridLength(fresh?8:0);walletSlot.ColumnDefinitions[2].Width=fresh?new GridLength(1,GridUnitType.Star):new GridLength(0);};
        updateCreate = WizardFlowPage.BindPcPasswordConfirmation(Password, Create, () => Requested > 0, isDefault:false);
        Quantity.SelectionChanged+=(_,_)=>UpdateCount();
        foreach(var input in new FrameworkElement[]{Wallet,Quantity,Label,WalletName,RestoreHeight,Password})AutomationProperties.SetName(input,input==Wallet?"Wallet":input==Quantity?"Keys quantity":input==Label?"Key label":input==WalletName?"Wallet name":input==RestoreHeight?"Monero restore height":WizardFlowPage.PcPasswordLabel);
        AutomationProperties.SetName(Create,"Create selected keys");
        PreviewKeyDown+=(_,e)=>{if(e.Key==Key.Enter&&Create.IsEnabled&&!Wallet.IsDropDownOpen&&!Quantity.IsDropDownOpen){e.Handled=true;Create.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));}};

        UpdateCount();Loaded+=(_,_)=>UpdateRows();
    }
    private void AddRow()=>Matrix.RowDefinitions.Add(new(){Height=GridLength.Auto,MinHeight=32});
    private TextBlock TableText(string text){var t=new TextBlock{Text=text,VerticalAlignment=VerticalAlignment.Center};t.SetResourceReference(FrameworkElement.StyleProperty,"TableText");return t;}
    private void Cell(UIElement child,int row,int col,bool header=false){var box=new Border{Child=child,Padding=new Thickness(8,0,8,0),BorderThickness=new Thickness(0,0,col==3?0:1,row==7?0:1)};box.SetResourceReference(Border.BorderBrushProperty,"StrokeBrush");if(header)box.SetResourceReference(Border.BackgroundProperty,"CanvasBrush");Grid.SetRow(box,row);Grid.SetColumn(box,col);Matrix.Children.Add(box);}
    private static void Field(Grid grid,string title,FrameworkElement control,int col){var label=Caption(title);label.VerticalAlignment=VerticalAlignment.Bottom;
        AutomationProperties.SetLabeledBy(control,label);
        Grid.SetColumn(label,col);Grid.SetColumn(control,col);Grid.SetRow(control,1);
        grid.Children.Add(label);grid.Children.Add(control);}
    private void AssetChanged(string network){if(syncing)return;syncing=true;Networks[network].IsChecked=Assets.Any(p=>p.Key.Network==network&&p.Value.IsChecked==true);syncing=false;UpdateCount();}
    internal TokenAsset[] Selection=>Assets.Where(p=>p.Value.IsChecked==true).Select(p=>p.Key).ToArray();
    internal int Requested=>Selection.Length*(Quantity.SelectedItem is int n?n:1);
    private readonly Action updateCreate;
    private void UpdateCount(){Create.Content=Requested==0?"Create keys":"Create "+Requested+" "+(Requested==1?"key":"keys");updateCreate();MoneroGroup.Visibility=Selection.Any(a=>a.Network=="monero")?Visibility.Visible:Visibility.Collapsed;}
    internal void UpdateRows(){foreach(var row in Matrix.RowDefinitions)row.MinHeight=Math.Max(32,28*TextScale.TableFactor);}
}
