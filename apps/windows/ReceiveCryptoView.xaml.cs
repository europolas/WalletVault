using System.Windows;
using System.Windows.Controls;
namespace WalletVault;
public partial class ReceiveCryptoView : UserControl
{
    public ReceiveCryptoView()
    {
        InitializeComponent();
        void Fit(){
            double side=Math.Floor(Math.Clamp((ActualWidth-28)*.35,160,264));
            QrStage.Width=QrStage.Height=side;
        }
        Loaded+=(_,_)=>Fit();SizeChanged+=(_,_)=>Fit();
    }
}
