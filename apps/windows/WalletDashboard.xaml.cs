using System.Windows.Controls;
using System.Windows.Documents;
namespace WalletVault;

public partial class WalletDashboard : UserControl
{
    public WalletDashboard()
    {
        InitializeComponent();
        Records.Loaded += (_,_) => OverlayVerticalScrollBar();
        // Border.ClipToBounds clips a rectangle, not the rounded card contour.
        // Clip only its inner surface; keep the one outer native card border intact.
        WorkspaceSurface.SizeChanged += (_,_) => WorkspaceSurface.Clip = new System.Windows.Media.RectangleGeometry(
            new System.Windows.Rect(0,0,WorkspaceSurface.ActualWidth,WorkspaceSurface.ActualHeight),7,7);
    }
    internal event Action<object>? OpenProtection;
    private void OpenIndicator(object sender, System.Windows.RoutedEventArgs e)
    {
        e.Handled=true;
        if(sender is Hyperlink { DataContext: {} row }) OpenProtection?.Invoke(row);
    }
    internal void OverlayVerticalScrollBar()
    {
        WalletTableVisuals.Overlay(Records);
    }
}
