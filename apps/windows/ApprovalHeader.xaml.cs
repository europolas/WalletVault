using System.Windows;
using System.Windows.Controls;

namespace WalletVault;

public partial class ApprovalHeader : UserControl
{
    public ApprovalHeader() => InitializeComponent();

    internal void SetTransport(string? transport, bool countdown)
    {
        Transport.Text = transport ?? "";
        TransportChip.Visibility = transport == null ? Visibility.Collapsed : Visibility.Visible;
        Session.Visibility = countdown ? Visibility.Visible : Visibility.Collapsed;
    }

    internal TextBlock Countdown => Session.Countdown;
    internal TextBlock CountdownLabel => Session.CountdownLabel;
    internal void SetCountdown(long remainingMilliseconds) => Session.SetCountdown(remainingMilliseconds);
}
