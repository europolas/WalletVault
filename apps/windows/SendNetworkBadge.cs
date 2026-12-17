using System.Windows;
using System.Windows.Controls;
namespace WalletVault;
public partial class MainWindow
{
    private void AddSendNetworkBadge(string network){
        var row=new StackPanel{Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(16,0,0,0),Tag="page_action"};
        var label=new StackPanel{Orientation=Orientation.Horizontal};label.Children.Add(new Image{Source=AssetIcons.Image(network=="base"?"BASE":network=="arbitrum"?"ARBITRUM":NativeAsset(network).Symbol,18).Source,Width=18,Height=18,Margin=new Thickness(0,0,6,0)});var name=T(NetworkLabel(network)+" ("+NativeAsset(network).Symbol+")","Caption");name.FontWeight=FontWeights.SemiBold;label.Children.Add(name);
        var badge=new Border{Child=label,CornerRadius=new CornerRadius(16),Padding=new Thickness(10,4,10,4),BorderThickness=new Thickness(1)};badge.SetResourceReference(Border.BorderBrushProperty,"StrokeBrush");row.Children.Add(badge);row.Children.Add(new Border{Width=1,Height=20,Margin=new Thickness(16,0,16,0),Background=(System.Windows.Media.Brush)FindResource("StrokeBrush")});var shield=new System.Windows.Shapes.Path{Width=18,Height=20,Stretch=System.Windows.Media.Stretch.Uniform,StrokeThickness=1.5,Data=System.Windows.Media.Geometry.Parse("M12,2 L21,6 L20,14 Q18,21 12,24 Q6,21 4,14 L3,6 Z M7,12 L11,16 L17,9")};shield.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty,"AccentBrush");shield.Margin=new Thickness(0,0,6,0);row.Children.Add(shield);row.Children.Add(T("Secure transfer","Caption"));PageTitleRow.Children.Add(row);
    }
}
