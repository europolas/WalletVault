using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
namespace WalletVault;
public sealed class MiddleAddressTextBlock : TextBlock
{
    public static readonly DependencyProperty AddressProperty=DependencyProperty.Register(nameof(Address),typeof(string),typeof(MiddleAddressTextBlock),new FrameworkPropertyMetadata("",(d,_)=>((MiddleAddressTextBlock)d).Fit()));
    public string Address {get=>(string)GetValue(AddressProperty);set=>SetValue(AddressProperty,value);}
    public int CharacterLimit {get;set;}=int.MaxValue;
    public string Ellipsis {get;set;}="…";
    private double lastWidth=-1,lastSize=-1;private string? lastAddress,lastFont;
    private double AvailableWidth(){for(DependencyObject? parent=VisualTreeHelper.GetParent(this);parent!=null;parent=VisualTreeHelper.GetParent(parent))if(parent is DataGridCell cell)return Math.Max(0,cell.ActualWidth-Margin.Left-Margin.Right);return ActualWidth;}
    public MiddleAddressTextBlock(){TextTrimming=TextTrimming.None;SizeChanged+=(_,_)=>Fit();Loaded+=(_,_)=>Fit();LayoutUpdated+=(_,_)=>{if(lastWidth!=AvailableWidth()||lastSize!=FontSize||lastAddress!=Address||lastFont!=FontFamily.Source)Fit();};}
    private void Fit()
    {
        lastWidth=AvailableWidth();lastSize=FontSize;lastAddress=Address;lastFont=FontFamily.Source;
        string address=Address??"";ToolTip=address;AutomationProperties.SetName(this,address);
        double width=lastWidth;if(width<=0){Text="";return;}
        double Measure(string value)=>new FormattedText(value,CultureInfo.InvariantCulture,FlowDirection.LeftToRight,new Typeface(FontFamily,FontStyle,FontWeight,FontStretch),FontSize,Brushes.Black,VisualTreeHelper.GetDpi(this).PixelsPerDip).WidthIncludingTrailingWhitespace;
        if(address.Length<=CharacterLimit&&Measure(address)<=width){Text=address;return;}
        string result="";int low=2,high=Math.Min(CharacterLimit,address.Length-1);
        while(low<=high){int count=(low+high)/2,left=count/2,right=count-left;string candidate=address[..left]+Ellipsis+address[^right..];if(Measure(candidate)<=width){result=candidate;low=count+1;}else high=count-1;}
        if(result.Length==0)for(int count=1;count<=Math.Min(5,address.Length);count++){string suffix=address[^count..];if(Measure(suffix)>width)break;result=suffix;}
        if(Text!=result)Text=result;
    }
}
