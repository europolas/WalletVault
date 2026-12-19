using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows;
using System.Windows.Controls;
namespace WalletVault;
public partial class SendCryptoView
{
    private readonly Dictionary<string,(TextBlock Crypto,TextBlock Fiat)> overview=[];
    private readonly Dictionary<string,(TextBlock Icon,TextBlock Text)> signals=[];
    internal Image? NetworkIcon;
    private void BuildOverview()
    {
        foreach(var (key,label) in new[]{("network","Network"),("asset","Asset"),("from","From"),("balance","Balance"),("to","To"),("amount","Amount"),("fee","Estimated fee"),("received","Estimated received")}){
            var grid=new Grid();grid.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});grid.ColumnDefinitions.Add(new(){Width=new GridLength(1.35,GridUnitType.Star)});
            var name=new TextBlock{Text=label,VerticalAlignment=VerticalAlignment.Center,TextWrapping=TextWrapping.Wrap};name.SetResourceReference(StyleProperty,"Caption");grid.Children.Add(name);
            var values=new StackPanel();Grid.SetColumn(values,1);grid.Children.Add(values);
            TextBlock crypto=key=="to"?new MiddleAddressTextBlock{Ellipsis="...",TextAlignment=TextAlignment.Right}:new TextBlock{Text="—",TextAlignment=TextAlignment.Right,TextTrimming=TextTrimming.CharacterEllipsis};var fiat=new TextBlock{TextAlignment=TextAlignment.Right,Visibility=Visibility.Collapsed};fiat.SetResourceReference(StyleProperty,"Caption");System.Windows.Automation.AutomationProperties.SetAutomationId(crypto,"Overview "+label);System.Windows.Automation.AutomationProperties.SetAutomationId(fiat,"Overview "+label+" fiat");values.Children.Add(crypto);values.Children.Add(fiat);overview[key]=(crypto,fiat);
            if(key=="received")crypto.FontWeight=FontWeights.SemiBold;
            if(key=="network"){var icon=new Image{Width=16,Height=16,Margin=new Thickness(0,0,6,0)};NetworkIcon=icon;values.Orientation=Orientation.Horizontal;values.HorizontalAlignment=HorizontalAlignment.Right;values.Children.Insert(0,icon);}
            OverviewRows.Children.Add(grid);
        }
        foreach(var (key,label) in new[]{("network","Mainnet network verified"),("recipient","Recipient address format checked"),("amount","Amount and fee covered by balance")}){
            var row=new Grid{Margin=new Thickness(0, SecuritySignals.Children.Count == 0 ? 0 : 8, 0, 0)};row.ColumnDefinitions.Add(new(){Width=GridLength.Auto});row.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});
            var icon=AssetIcons.Glyph("\uEA18",18*TextScale.Factor);
            icon.Margin=new Thickness(0,0,8,0);
            icon.VerticalAlignment=VerticalAlignment.Top;
            var text=new TextBlock{Text=label,TextWrapping=TextWrapping.Wrap};Grid.SetColumn(text,1);row.Children.Add(icon);row.Children.Add(text);System.Windows.Automation.AutomationProperties.SetAutomationId(text,"Security signal "+key);signals[key]=(icon,text);SecuritySignals.Children.Add(row);SetSignal(key,false);
        }
    }
    internal void SetOverview(string key,string crypto,string? fiat=null,string? tooltip=null){var row=overview[key];if(row.Crypto is MiddleAddressTextBlock address)address.Address=crypto;else row.Crypto.Text=crypto;row.Crypto.ToolTip=tooltip??crypto;row.Fiat.Text=fiat??"";row.Fiat.Visibility=fiat==null?Visibility.Collapsed:Visibility.Visible;}
    internal void SetSignal(string key, bool passed)
    {
        var signal = signals[key];
        string name = (key, passed) switch
        {
            ("network", true) => "Mainnet network verified",
            ("network", false) => "Mainnet network not verified",
            ("recipient", true) => "Recipient address format checked",
            ("recipient", false) => "Recipient check not passed",
            ("amount", true) => "Amount and fee covered by balance",
            _ => "Amount and fee coverage not confirmed"
        };
        string help = passed ? "Check passed." : key switch
        {
            "recipient" => "Enter a valid recipient address different from the source wallet.",
            "network" => "Waiting for a successful mainnet balance or payment check.",
            _ => "Enter an amount covered by the current balance and estimated network fee."
        };
        string previous = AutomationProperties.GetName(signal.Text);
        if (previous == name) return;
        signal.Text.Text = name;
        signal.Icon.Text=passed?"\uE73E":"\uEA18";
        signal.Icon.SetResourceReference(TextBlock.ForegroundProperty, passed ? "SuccessBrush" : "SecondaryTextBrush");
        signal.Text.SetResourceReference(ForegroundProperty, passed ? "SuccessBrush" : "SecondaryTextBrush");
        signal.Text.ToolTip = help;
        AutomationProperties.SetName(signal.Text, name);
        AutomationProperties.SetHelpText(signal.Text, help);
        UIElementAutomationPeer.FromElement(signal.Text)?.RaisePropertyChangedEvent(
            AutomationElementIdentifiers.NameProperty, previous, name);
    }
}
