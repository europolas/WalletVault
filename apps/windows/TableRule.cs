using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace WalletVault;

// One continuous device pixel across the row, independent of column rounding.
public sealed class TableRule : Border
{
    public TableRule()
    {
        IsHitTestVisible = false;
        SetResourceReference(BackgroundProperty, "StrokeBrush");
        Height = 1 / VisualTreeHelper.GetDpi(this).DpiScaleY;
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        Height = 1 / newDpi.DpiScaleY;
    }
}
