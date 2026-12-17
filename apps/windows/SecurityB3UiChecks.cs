using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace WalletVault;

public partial class MainWindow
{
    private async Task CheckSecurityB3(string variant, Action<string> capture)
    {
        string[] descriptions =
        [
            "Unlocks this profile on this PC.", "Where the encrypted profile is stored.",
            "Locks the app when idle; set the auto-lock time.", "How the offline phone connects to this PC.",
            "Unlocks the phone app.", "Pair a different offline phone with this profile.",
            "Shown only on the paired phone. Never share it."
        ];
        string[] actions = ["Change password", "Move profile", "Lock settings", "Change pairing",
            "Change phone PIN", "Change phone", "Show recovery phrase"];
        async Task Layout() => await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ContextIdle);
        var usb = FluentTheme.UseUsbFiles;
        var dark = FluentTheme.Dark;
        double scale = TextScale.SystemFactor;
        try
        {
            FluentTheme.SetFileTransport(true, false);
            FluentTheme.Apply(this, false, false);
            TextScale.Apply(this, 1);
            Navigate("phone");
            await navigationTask;
            await Layout();
            var host = (ScrollViewer)ContentHost.Content;
            Border CardNamed(string name) => Descendants(host).OfType<Border>()
                .Single(border => AutomationProperties.GetName(border) == name + " summary");
            Rect Bounds(FrameworkElement element) => element.TransformToAncestor(host).TransformBounds(new Rect(element.RenderSize));
            var pc = Bounds(CardNamed("PC"));
            var phone = Bounds(CardNamed("Phone"));
            var recovery = Bounds(CardNamed("Recovery"));
            bool Close(double a, double b) => Math.Abs(a - b) <= 1;
            if (!Close(pc.Left, 0) || !Close(phone.Right, host.ViewportWidth)
                || !Close(phone.Left - pc.Right, 16) || !Close(pc.Width, phone.Width) || !Close(pc.Top, phone.Top)
                || !Close(pc.Height, phone.Height) || !Close(recovery.Left, pc.Left) || !Close(recovery.Right, phone.Right)
                || recovery.Bottom > host.ViewportHeight + .5 || host.ScrollableHeight > .5 || host.ScrollableWidth > .5)
                throw new InvalidOperationException($"B3 card bounds at {variant}: {pc}, {phone}, {recovery}, viewport {host.ViewportWidth} × {host.ViewportHeight}.");
            for (int i = 0; i < actions.Length; i++)
            {
                var button = Descendants(host).OfType<Button>().Single(b => AutomationProperties.GetName(b) == actions[i]);
                var row = (Grid)button.Parent;
                var text = Descendants(row).OfType<TextBlock>().Single(t => AutomationProperties.GetName(t) == descriptions[i]);
                if (button.ToolTip as string != actions[i] || !Close(button.ActualHeight, 32)
                    || !Close(button.ActualWidth, i == 6 ? 178 : 32)
                    || i != 6 && button.Content is not TextBlock { Text: AssetIcons.SettingsCog, FontSize: 16 }
                    || text.Text != descriptions[i] || text.TextWrapping != TextWrapping.NoWrap
                    || !Close(Bounds(text).Width, text.ActualWidth) || Bounds(text).Right + 11 > Bounds(button).Left)
                    throw new InvalidOperationException($"B3 row {actions[i]} has incorrect sizing, icon or clipped copy at {variant}.");
            }
            capture("p176-" + variant);
            if (variant == "min")
            {
                FluentTheme.Apply(this, true, false);
                await Layout();
                capture("p176-min-dark");
                TextScale.Apply(this, 2.25);
                await Layout();
                foreach (var button in Descendants(host).OfType<Button>())
                {
                    var row = (Grid)button.Parent;
                    foreach (var text in Descendants(row).OfType<TextBlock>().Where(t => descriptions.Contains(AutomationProperties.GetName(t))))
                        if (text.TextWrapping != TextWrapping.NoWrap || Bounds(text).Right > Bounds(button).Left - 11)
                            throw new InvalidOperationException("A large-text Security caption overflowed its column.");
                }
            }
        }
        finally
        {
            FluentTheme.SetFileTransport(usb, false);
            FluentTheme.Apply(this, dark, false);
            TextScale.Apply(this, scale);
            Navigate("wallets");
        }
    }
}
