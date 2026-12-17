using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace WalletVault;

// Keep the window chrome anchored to the client bounds. A page may need more
// room than its viewport, but its desired size must not move the chrome.
public sealed class WorkspaceLayout : Panel
{
    public enum Region { Overlay, Navigation, Page, Footer, Activity }

    public static readonly DependencyProperty RegionProperty = DependencyProperty.RegisterAttached(
        "Region", typeof(Region), typeof(WorkspaceLayout),
        new FrameworkPropertyMetadata(Region.Overlay, FrameworkPropertyMetadataOptions.AffectsParentMeasure));
    public static Region GetRegion(DependencyObject child) => (Region)child.GetValue(RegionProperty);
    public static void SetRegion(DependencyObject child, Region value) => child.SetValue(RegionProperty, value);

    public static readonly DependencyProperty NavigationWidthProperty = DependencyProperty.Register(
        nameof(NavigationWidth), typeof(double), typeof(WorkspaceLayout),
        new FrameworkPropertyMetadata(184d, FrameworkPropertyMetadataOptions.AffectsMeasure));
    public double NavigationWidth { get => (double)GetValue(NavigationWidthProperty); set => SetValue(NavigationWidthProperty, value); }

    private Rect Slot(Region region, Size size, double footerHeight)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        static double Pixel(double dip, double scale) => double.IsFinite(dip) ? Math.Round(dip * scale) / scale : dip;
        double width = Pixel(size.Width, dpi.DpiScaleX);
        double height = Pixel(size.Height, dpi.DpiScaleY);
        double navigation = Math.Min(width, Pixel(NavigationWidth, dpi.DpiScaleX));
        double footer = Math.Min(height, Pixel(footerHeight, dpi.DpiScaleY));
        double body = height - footer;
        return region switch
        {
            Region.Navigation => new Rect(0, 0, navigation, body),
            Region.Page => new Rect(navigation, 0, double.IsFinite(width) ? width - navigation : width, body),
            Region.Footer => new Rect(0, body, width, footer),
            Region.Activity => new Rect(0, 0, width, body),
            _ => new Rect(0, 0, width, height)
        };
    }

    private double FooterHeight => InternalChildren.OfType<FrameworkElement>()
        .FirstOrDefault(child => GetRegion(child) == Region.Footer && child.Visibility != Visibility.Collapsed)?.Height ?? 0;

    protected override Size MeasureOverride(Size availableSize)
    {
        var footer = FooterHeight;
        double desiredWidth = 0, desiredHeight = 0;
        foreach (UIElement child in InternalChildren)
        {
            child.Measure(Slot(GetRegion(child), availableSize, footer).Size);
            desiredWidth = Math.Max(desiredWidth, child.DesiredSize.Width);
            desiredHeight = Math.Max(desiredHeight, child.DesiredSize.Height);
        }
        return new Size(double.IsFinite(availableSize.Width) ? availableSize.Width : desiredWidth,
            double.IsFinite(availableSize.Height) ? availableSize.Height : desiredHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var footer = FooterHeight;
        foreach (UIElement child in InternalChildren)
            child.Arrange(Slot(GetRegion(child), finalSize, footer));
        return finalSize;
    }
}
