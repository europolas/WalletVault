using System.Windows;
using System.Windows.Controls;
namespace WalletVault;

public partial class MainWindow
{
    internal const double FormActionGap = VerticalBlockPanel.Gap;
    // Measure the external gap once: existing trailing margin + action top margin.
    // No global button style changes: navigation, summary cards and table actions keep their layout.
    private static void SpaceFormAction(FrameworkElement action)
    {
        void Update()
        {
            if (action.Parent is not StackPanel { Orientation: Orientation.Vertical } parent) return;
            bool form = false;
            for (FrameworkElement? node = parent; node != null; node = node.Parent as FrameworkElement)
                if (node.Tag as string == "form_body") { form = true; break; }
            if (!form) return;
            int index = parent.Children.IndexOf(action);
            FrameworkElement? previous = null;
            for (int i = index - 1; i >= 0; i--)
                if (parent.Children[i] is FrameworkElement { Visibility: Visibility.Visible } child) { previous = child; break; }
            // A wrapping action row keeps 8 DIP below each button so wrapped
            // lines stay apart. Include its last line in the external gap too.
            double innerBottom=previous is WrapPanel { Tag: "natural_action_row" }?8:0;
            double bottom = (previous?.Margin.Bottom ?? 0)+innerBottom;
            if (previous != null && bottom > FormActionGap)
            {
                var margin = previous.Margin;
                previous.Margin = new Thickness(margin.Left, margin.Top, margin.Right, Math.Max(0,FormActionGap-innerBottom));
                bottom = FormActionGap;
            }
            double top = previous == null ? 0 : Math.Max(0, FormActionGap - bottom);
            var current = action.Margin;
            if (Math.Abs(current.Top - top) > .01)
                action.Margin = new Thickness(current.Left, top, current.Right, current.Bottom);
        }
        action.Loaded += (_, _) => Update();
        action.LayoutUpdated += (_, _) => Update();
    }
}
