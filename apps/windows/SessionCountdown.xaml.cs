using System.Windows.Controls;

namespace WalletVault;

public partial class SessionCountdown : UserControl
{
    public SessionCountdown() => InitializeComponent();

    internal void SetCountdown(long remainingMilliseconds) =>
        Countdown.Text = TimeSpan.FromMilliseconds(Math.Max(0, remainingMilliseconds)).ToString(@"mm\:ss");
}
