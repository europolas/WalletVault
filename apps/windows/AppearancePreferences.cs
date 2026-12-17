using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Media;
namespace WalletVault;
internal static partial class FluentTheme
{
    internal static int TextScalePercent {get;private set;}=100;
    internal static double BaseFontSize {get;private set;}=14;
    internal static string FontFamilyName {get;private set;}="Segoe UI";
    internal static string NavigationFontFamilyName {get;private set;}="Segoe UI";
    internal const double DefaultNavigationFontSize = 14;
    internal static double NavigationFontSize {get;private set;}=DefaultNavigationFontSize;
    internal static string TableFontFamilyName {get;private set;}="Segoe UI";
    internal static double TableBaseFontSize {get;private set;}=14;
    internal static readonly int[] TextScales=[100,110,125,150];
    internal static readonly double[] FontSizes=[12,14,16,18];
    internal static readonly double[] NavigationFontSizes=[10,11,12,13,14,16,18];
    internal static string[] FontFamilies => Fonts.SystemFontFamilies.Select(f=>f.Source).Where(n=>!n.Contains("Wingdings",StringComparison.OrdinalIgnoreCase)&&!n.Contains("Webdings",StringComparison.OrdinalIgnoreCase)&&!n.Contains("Symbol",StringComparison.OrdinalIgnoreCase)&&!n.Contains("Icons",StringComparison.OrdinalIgnoreCase)&&!n.Contains("MDL2",StringComparison.OrdinalIgnoreCase)&&!n.Equals("Marlett",StringComparison.OrdinalIgnoreCase)).Append("Segoe UI").Distinct().OrderBy(n=>n).ToArray();
    internal static void SetTypography(Window window,int scale,double size,string family,bool persist=false)
    {
        TextScalePercent=TextScales.Contains(scale)?scale:100;BaseFontSize=FontSizes.Contains(size)?size:14;
        FontFamilyName=FontFamilies.Contains(family)?family:"Segoe UI";
        window.FontFamily=new FontFamily(FontFamilyName);TextScale.Apply(window,TextScale.SystemFactor);
        if(persist)Save();
    }
    internal static void SetRegionTypography(Window window,string navigationFamily,double navigationSize,string tableFamily,double tableSize)
    {
        NavigationFontFamilyName=FontFamilies.Contains(navigationFamily)?navigationFamily:"Segoe UI";
        NavigationFontSize=NavigationFontSizes.Contains(navigationSize)?navigationSize:DefaultNavigationFontSize;
        TableFontFamilyName=FontFamilies.Contains(tableFamily)?tableFamily:"Segoe UI";
        TableBaseFontSize=FontSizes.Contains(tableSize)?tableSize:14;
        TextScale.Apply(window,TextScale.SystemFactor);
    }
    internal static void ReadTypography(JsonElement root,Window window)
    {
        string Family(string name)=>root.TryGetProperty(name,out var v)&&v.ValueKind==JsonValueKind.String?v.GetString()??"Segoe UI":"Segoe UI";
        double Size(string name,double fallback)=>root.TryGetProperty(name,out var v)&&v.ValueKind==JsonValueKind.Number&&v.TryGetDouble(out double n)?n:fallback;
        SetRegionTypography(window,Family("navigation_font_family"),Size("navigation_font_size",DefaultNavigationFontSize),Family("table_font_family"),Size("table_font_size",14));
        SetTypography(window,root.TryGetProperty("text_scale",out var scale)&&scale.ValueKind==JsonValueKind.Number&&scale.TryGetInt32(out int percent)?percent:100,
            Size("font_size",14),Family("font_family"));
    }
}
public partial class MainWindow
{
    private sealed record ScaleChoice(int Value,string Label);
    private void ShowAppearanceSettings()
    {
        var host=FormBody("App theme","Choose the theme and text appearance of WalletVault.");
        var body=new StackPanel();
        var card=Card(body);
        card.Margin=new Thickness(0);
        card.Padding=new Thickness(16,12,16,8);
        host.Children.Add(card);
        var theme=new AccessibleComboBox{ItemsSource=new[]{"Light","Dark","Windows (system)"},SelectedIndex=FluentTheme.Mode=="system"?2:FluentTheme.Dark?1:0};
        var scale=new AccessibleComboBox{ItemsSource=FluentTheme.TextScales.Select(v=>new ScaleChoice(v,v+"%")),DisplayMemberPath="Label",SelectedValuePath="Value",SelectedValue=FluentTheme.TextScalePercent};
        var primary=new Grid();primary.ColumnDefinitions.Add(new());primary.ColumnDefinitions.Add(new(){Width=new GridLength(12)});primary.ColumnDefinitions.Add(new());
        foreach(var (name,input,col) in new[]{("Theme",theme,0),("Text scale",scale,2)}){var group=new StackPanel();var label=T(name);label.Margin=new Thickness(0,0,0,4);group.Children.Add(label);group.Children.Add(input);AutomationProperties.SetName(input,name);AutomationProperties.SetLabeledBy(input,label);Grid.SetColumn(group,col);primary.Children.Add(group);}body.Children.Add(primary);
        (ComboBox Family,ComboBox Size) Pair(string name,string family,double size,double[] sizes) {
            var row=new Grid{Margin=new Thickness(0,12,0,0)};row.ColumnDefinitions.Add(new());row.ColumnDefinitions.Add(new(){Width=new GridLength(12)});row.ColumnDefinitions.Add(new());row.RowDefinitions.Add(new(){Height=GridLength.Auto});row.RowDefinitions.Add(new(){Height=GridLength.Auto});
            var font=new AccessibleComboBox{ItemsSource=FluentTheme.FontFamilies,SelectedItem=family,MinWidth=0};var points=new AccessibleComboBox{ItemsSource=sizes,SelectedItem=size,MinWidth=0};
            var familyLabel=T(name+" font family");var sizeLabel=T(name+" font size");
            foreach(var (label,input,column) in new[]{(familyLabel,font,0),(sizeLabel,points,2)}) {
                label.Margin=new Thickness(0,0,0,4);label.VerticalAlignment=VerticalAlignment.Bottom;Grid.SetColumn(label,column);row.Children.Add(label);
                AutomationProperties.SetName(input,label.Text);AutomationProperties.SetLabeledBy(input,label);Grid.SetRow(input,1);Grid.SetColumn(input,column);row.Children.Add(input);
            }
            body.Children.Add(row);return(font,points);
        }
        var pageFonts=Pair("Page",FluentTheme.FontFamilyName,FluentTheme.BaseFontSize,FluentTheme.FontSizes);
        var navigationFonts=Pair("Navigation",FluentTheme.NavigationFontFamilyName,FluentTheme.NavigationFontSize,FluentTheme.NavigationFontSizes);
        var tableFonts=Pair("Tables",FluentTheme.TableFontFamilyName,FluentTheme.TableBaseFontSize,FluentTheme.FontSizes);
        var formats=new Grid{Margin=new Thickness(0,12,0,0)};formats.ColumnDefinitions.Add(new());formats.ColumnDefinitions.Add(new(){Width=new GridLength(12)});formats.ColumnDefinitions.Add(new());
        var dates=new AccessibleComboBox{ItemsSource=FluentTheme.DateFormats,DisplayMemberPath="Label",SelectedValuePath="Id",SelectedValue=FluentTheme.DateFormat,MinWidth=0};
        var times=new AccessibleComboBox{ItemsSource=FluentTheme.TimeFormats,DisplayMemberPath="Label",SelectedValuePath="Id",SelectedValue=FluentTheme.TimeFormat,MinWidth=0};
        foreach(var (name,input,column) in new[]{("Date format",dates,0),("Time format",times,2)}){var group=new StackPanel();var label=T(name);label.Margin=new Thickness(0,0,0,4);group.Children.Add(label);group.Children.Add(input);AutomationProperties.SetName(input,name);AutomationProperties.SetLabeledBy(input,label);Grid.SetColumn(group,column);formats.Children.Add(group);}body.Children.Add(formats);
        bool changing=false;
        async Task Apply() {
            if(changing||scale.SelectedValue is not int percent||pageFonts.Size.SelectedItem is not double points||pageFonts.Family.SelectedItem is not string family
                ||navigationFonts.Size.SelectedItem is not double navSize||navigationFonts.Family.SelectedItem is not string navFamily
                ||tableFonts.Size.SelectedItem is not double tableSize||tableFonts.Family.SelectedItem is not string tableFamily)return;
            var remote=core.Remote;long epoch=storageEpoch;if(core.RemoteRequired&&remote==null)return;
            await RunUiAction(async()=>{
                FluentTheme.SetDateTimeFormats(dates.SelectedValue as string??"system",times.SelectedValue as string??"system");
                ReformatHistory();
                FluentTheme.SetRegionTypography(this,navFamily,navSize,tableFamily,tableSize);
                FluentTheme.SetTypography(this,percent,points,family);
                FluentTheme.SetMode(this,theme.SelectedIndex==2?"system":theme.SelectedIndex==1?"dark":"light",remote==null);
                ApplyPageLayout();AdaptNavigation();
                if(remote!=null)await remote.WriteDesktopAsync("desktop/appearance.json",AppearanceSnapshot());
                if(epoch==storageEpoch&&ReferenceEquals(core.Remote,remote)){Status.Text="";GuideFact("appearance-saved");if(fullGuideWindow!=null)FluentTheme.Apply(fullGuideWindow,FluentTheme.Dark,false);}
            });
        }
        foreach(var input in new[]{theme,scale,pageFonts.Family,pageFonts.Size,navigationFonts.Family,navigationFonts.Size,tableFonts.Family,tableFonts.Size,dates,times})input.SelectionChanged+=async(_,_)=>await Apply();
        var note=T("Changes save automatically. Page is the default; Navigation and Tables use their own fonts. Text scale applies to all areas.","Caption");note.Margin=new(0,12,0,0);body.Children.Add(note);
        var reset=Compact(AsyncButton("Reset appearance",async()=>{
            changing=true;dates.SelectedValue=times.SelectedValue="system";scale.SelectedValue=100;pageFonts.Family.SelectedItem=navigationFonts.Family.SelectedItem=tableFonts.Family.SelectedItem="Segoe UI";
            pageFonts.Size.SelectedItem=tableFonts.Size.SelectedItem=14d;navigationFonts.Size.SelectedItem=FluentTheme.DefaultNavigationFontSize;changing=false;await Apply();
        }));
        reset.Margin=new Thickness(0);
        body.Children.Add(reset);
    }
}
