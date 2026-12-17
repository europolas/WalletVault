using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;

namespace WalletVault;

public partial class DonationDialog : UserControl
{
    internal DonationDialog(ImageSource qr, Action close)
    {
        InitializeComponent();
        Address.Text = MainWindow.DonationBitcoinAddress;
        Qr.Source = qr;

        var feedback = new ButtonFeedback(CopyButton, "Copy");
        CopyButton.Click += (_, _) => feedback.Copy(Address.Text);
        Unloaded += (_, _) => feedback.Reset();
        HeaderClose.Click += (_, _) => close();
        CloseButton.Click += (_, _) => close();
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new DonationDialogPeer(this);

    private sealed class DonationDialogPeer(DonationDialog owner) : UserControlAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Pane;
        protected override bool IsControlElementCore() => true;
        protected override bool IsContentElementCore() => true;
    }
}
