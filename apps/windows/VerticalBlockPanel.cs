using System.Windows;
using System.Windows.Controls;

namespace WalletVault;

/// <summary>Stacks page sections with one gap between occupied rows, including after visibility changes.</summary>
public sealed class VerticalBlockPanel : Panel
{
    public const double Gap = 12;
    public static Thickness Before => new(0, Gap, 0, 0);
    public static Thickness After => new(0, 0, 0, Gap);

    protected override Size MeasureOverride(Size availableSize)
    {
        var constraint = new Size(availableSize.Width, double.PositiveInfinity);
        double width = 0, height = 0;
        foreach (UIElement child in InternalChildren)
        {
            child.Measure(constraint);
            var size = child.DesiredSize;
            width = Math.Max(width, size.Width);
            if (size.Height > 0) height += (height > 0 ? Gap : 0) + size.Height;
        }
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double top = 0;
        foreach (UIElement child in InternalChildren)
        {
            double height = child.DesiredSize.Height;
            if (top > 0 && height > 0) top += Gap;
            child.Arrange(new Rect(0, top, finalSize.Width, height));
            top += height;
        }
        return finalSize;
    }
}
