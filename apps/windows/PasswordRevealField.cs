using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace WalletVault;

internal sealed class PasswordRevealField : Grid
{
    private readonly PasswordBox password;
    private readonly TextBox reveal = new() { Visibility = Visibility.Collapsed, MinWidth = 0, IsUndoEnabled = false };
    private readonly Button eye = new()
    {
        MinWidth = 32, MinHeight = 28, Padding = new Thickness(4), Margin = new Thickness(2),
        HorizontalAlignment = HorizontalAlignment.Right, Background = Brushes.Transparent,
        BorderThickness = new Thickness(0), Content = AssetIcons.Symbol("EYE", 16), ToolTip = "Show password"
    };
    private bool synchronizing;

    internal PasswordRevealField(PasswordBox password)
    {
        this.password = password;
        password.Padding = reveal.Padding = new Thickness(12, 4, 38, 4);
        reveal.MaxLength = password.MaxLength;
        AutomationProperties.SetName(reveal, "Visible PC password");
        AutomationProperties.SetName(eye, "Show or hide PC password");
        Children.Add(password);
        Children.Add(reveal);
        Children.Add(eye);
        eye.Click += (_, _) => SetVisible(reveal.Visibility != Visibility.Visible, focus: true);
        password.PasswordChanged += (_, _) =>
        {
            if (synchronizing || reveal.Visibility != Visibility.Visible) return;
            using var secure = password.SecurePassword;
            if (secure.Length == 0) SetVisible(false);
            else Sync(() => reveal.Text = password.Password);
        };
        reveal.TextChanged += (_, _) =>
        {
            if (!synchronizing && reveal.Visibility == Visibility.Visible)
                Sync(() => password.Password = reveal.Text);
        };
        Unloaded += (_, _) => { password.Clear(); SetVisible(false); };
    }

    internal Grid WithAction(Button action)
    {
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Margin = new Thickness(0, 0, VerticalBlockPanel.Gap, 0);
        action.Margin = new Thickness(0);
        action.VerticalAlignment = VerticalAlignment.Stretch;
        Grid.SetColumn(action, 1);
        row.Children.Add(this);
        row.Children.Add(action);
        return row;
    }

    internal void Mask() => SetVisible(false);

    private void SetVisible(bool visible, bool focus = false)
    {
        reveal.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        password.Opacity = visible ? 0 : 1;
        password.IsHitTestVisible = password.Focusable = !visible;
        eye.ToolTip = visible ? "Hide password" : "Show password";
        AutomationProperties.SetItemStatus(eye, visible ? "Visible" : "Masked");
        Sync(() => reveal.Text = visible ? password.Password : "");
        if (!focus) return;
        if (visible) { reveal.Focus(); reveal.CaretIndex = reveal.Text.Length; }
        else password.Focus();
    }

    private void Sync(Action update)
    {
        synchronizing = true;
        try { update(); }
        finally { synchronizing = false; }
    }
}
