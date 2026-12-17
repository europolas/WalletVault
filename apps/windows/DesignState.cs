using System.Windows;
namespace WalletVault;

internal static class DesignState
{
    public static readonly DependencyProperty ExpanderWidthProperty = DependencyProperty.RegisterAttached("ExpanderWidth", typeof(GridLength), typeof(DesignState), new FrameworkPropertyMetadata(new GridLength(24)));
    public static void SetExpanderWidth(DependencyObject element, GridLength value) => element.SetValue(ExpanderWidthProperty, value);
    public static GridLength GetExpanderWidth(DependencyObject element) => (GridLength)element.GetValue(ExpanderWidthProperty);
    public static readonly DependencyProperty RecordDividerProperty = DependencyProperty.RegisterAttached(
        "RecordDivider", typeof(bool), typeof(DesignState), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));
    public static void SetRecordDivider(DependencyObject element, bool value) => element.SetValue(RecordDividerProperty, value);
    public static bool GetRecordDivider(DependencyObject element) => (bool)element.GetValue(RecordDividerProperty);
    public static readonly DependencyProperty ActiveProperty = DependencyProperty.RegisterAttached("Active", typeof(bool), typeof(DesignState), new FrameworkPropertyMetadata(false));
    public static void SetActive(DependencyObject element, bool value) => element.SetValue(ActiveProperty, value);
    public static bool GetActive(DependencyObject element) => (bool)element.GetValue(ActiveProperty);
}
