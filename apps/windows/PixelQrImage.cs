using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
namespace WalletVault;

// QR is bitmap content, not a custom control template. Native nearest-neighbor
// rendering keeps sharp module edges. Optional fill uses all available square
// space while retaining the quiet zone encoded in the source bitmap.
public sealed class PixelQrImage : Image
{
    public static readonly DependencyProperty FillAvailableAreaProperty=DependencyProperty.Register(
        nameof(FillAvailableArea),typeof(bool),typeof(PixelQrImage),new FrameworkPropertyMetadata(false,FrameworkPropertyMetadataOptions.AffectsRender));
    public bool FillAvailableArea {get=>(bool)GetValue(FillAvailableAreaProperty);set=>SetValue(FillAvailableAreaProperty,value);}
    // Let the scan card shrink to the QR, including the quiet zone, at each monitor DPI.
    public bool FitWholeModules { get; set; }
    protected override Size MeasureOverride(Size constraint)
    {
        if (!FitWholeModules || Source is not BitmapSource source)
            return base.MeasureOverride(constraint);
        var dpi = VisualTreeHelper.GetDpi(this);
        double available = Math.Min(1024, Math.Min(constraint.Width * dpi.DpiScaleX, constraint.Height * dpi.DpiScaleY));
        int modules = source.PixelWidth;
        double pixels = FillAvailableArea ? Math.Floor(available) : Math.Max(1, Math.Floor(available / modules)) * modules;
        return new Size(pixels / dpi.DpiScaleX, pixels / dpi.DpiScaleY);
    }

    protected override System.Windows.Automation.Peers.AutomationPeer OnCreateAutomationPeer() =>
        new System.Windows.Automation.Peers.ImageAutomationPeer(this);

    protected override void OnRender(DrawingContext drawingContext)
    {
        if (Source is not BitmapSource source || source.PixelWidth == 0 || source.PixelHeight == 0)
            return;
        var dpi = VisualTreeHelper.GetDpi(this);
        double available = Math.Min(RenderSize.Width * dpi.DpiScaleX / source.PixelWidth,
            RenderSize.Height * dpi.DpiScaleY / source.PixelHeight);
        // Pairing uses nearest-neighbor sampling across the full pixel-aligned square.
        double scale = FitWholeModules && FillAvailableArea ? available : Math.Floor(available + 1e-8);
        if (scale < 1) return;
        double width = source.PixelWidth * scale / dpi.DpiScaleX;
        double height = source.PixelHeight * scale / dpi.DpiScaleY;
        double left = Math.Round((RenderSize.Width - width) * dpi.DpiScaleX / 2) / dpi.DpiScaleX;
        double top = Math.Round((RenderSize.Height - height) * dpi.DpiScaleY / 2) / dpi.DpiScaleY;
        drawingContext.DrawRectangle(Brushes.White, null, new Rect(RenderSize));
        drawingContext.DrawImage(source, new Rect(left, top, width, height));
    }
}
