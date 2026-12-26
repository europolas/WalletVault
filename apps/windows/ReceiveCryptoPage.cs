using System.Globalization;
using System.Numerics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace WalletVault;

public partial class MainWindow
{
    private ReceiveCryptoView? receiveView;

    // Public payment requests only. No network access, account unlocking or signing.
    private static string ReceivePayload(RecipientAsset asset, string address, string amount)
    {
        if (string.IsNullOrWhiteSpace(address)) throw new InvalidOperationException("This record has no public address.");
        amount = amount.Trim();
        if (amount.Length == 0) return address;
        if (asset.Decimals is < 0 or > 30 || ExactUnits(amount, asset.Decimals) is not { } units || units <= 0)
            throw new InvalidOperationException($"Enter a positive {asset.Symbol} amount with no more than {asset.Decimals} decimal places. Use a dot as the decimal separator.");
        var maximum = asset.Network == "bitcoin" ? new BigInteger(21000000) * BigInteger.Pow(10, 8)
            : asset.Network is "solana" or "monero" || asset.Network == "tron" && asset.Contract == null ? new BigInteger(ulong.MaxValue) : (BigInteger.One << 256) - 1;
        if (units > maximum) throw new InvalidOperationException("The requested amount exceeds this network's amount range.");
        string value = UnitAmount(units, asset.Decimals);
        string to = Uri.EscapeDataString(address);
        switch (asset.Network)
        {
            case "bitcoin" when asset.Contract == null: return "bitcoin:" + to + "?amount=" + value;
            case "monero" when asset.Contract == null: return "monero:" + to + "?tx_amount=" + value;
            case "solana": return "solana:" + to + "?amount=" + value + (asset.Contract is { } mint ? "&spl-token=" + Uri.EscapeDataString(mint) : "");
            case "ethereum": case "base": case "arbitrum":
                string chain = asset.Network switch { "base" => "8453", "arbitrum" => "42161", _ => "1" };
                string atomic = units.ToString(CultureInfo.InvariantCulture);
                return asset.Contract is { } contract ? "ethereum:" + Uri.EscapeDataString(contract) + "@" + chain + "/transfer?address=" + to + "&uint256=" + atomic
                    : "ethereum:" + to + "@" + chain + "?value=" + atomic;
            case "tron":
                string assetId = "c195" + (asset.Contract is { } token ? "_t" + token : "");
                return "https://link.trustwallet.com/send?asset=" + Uri.EscapeDataString(assetId) + "&address=" + to + "&amount=" + value;
            default: throw new InvalidOperationException("Amount requests are not supported for this network. Clear the amount to generate an address-only QR.");
        }
    }

    private void ShowReceiveCrypto()
    {
        if (Selected is not { } file || ReserveShortcut(file)) return;
        page = "receive";
        Header("Receive crypto", "Share this public address or generate a payment request.");
        returnPage = "wallets"; BackButton.Visibility = Visibility.Visible;
        var asset = AssetOf(file); string address = Text(Record(file)["address"]);
        var view = new ReceiveCryptoView(); receiveView = view; ContentHost.Content = view;
        view.RecordTitle.Text = WalletNameOf(file) + " / " + RecordNameOf(file);
        view.AssetTitle.Text = asset.Symbol + " · " + NetworkLabel(asset.Network);
        view.AssetIcon.Source = AssetIcons.Image(asset.Symbol, 24).Source;
        view.PublicAddress.Text = address; view.AmountSymbol.Text = asset.Symbol;
        view.Amount.MaxLength = 80;
        view.Generate.ToolTip = asset.Network == "tron"
            ? "TRON amount requests use a Trust Wallet payment link. Clear the amount for an address-only QR."
            : "Generate a public-address QR or a payment request with an optional amount.";
        view.Generate.Click += async (_, _) =>
        {
            try { Generate(); }
            catch (InvalidOperationException e) { await ShowErrorPrompt("Could not generate QR", e.Message); }
        };
        view.CopyAddress.Click += (_, _) => { CopyPublicAddress(address);GuideComplete(8,"A public address was copied to the clipboard."); Status.Text = "Public address copied."; };
        string? generatedPayload=null;
        view.Amount.TextChanged += (_, _) =>
        {
            bool dirty;
            try{dirty=ReceivePayload(asset,address,view.Amount.Text)!=generatedPayload;}
            catch(InvalidOperationException){dirty=true;}
            // Keep the previous QR visibly covered until the new request is generated.
            view.QrNeedsUpdate.Visibility=dirty?Visibility.Visible:Visibility.Collapsed;
        };
        view.Amount.KeyDown+=(_,e)=>{if(e.Key==System.Windows.Input.Key.Enter&&view.QrNeedsUpdate.Visibility==Visibility.Visible){e.Handled=true;view.Generate.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));}};
        void Generate()
        {
            string payload = ReceivePayload(asset, address, view.Amount.Text);
            view.Qr.Source = QrImage(payload);generatedPayload=payload;GuideComplete(11,"A valid public-address or payment-request QR was generated.");
            view.QrNeedsUpdate.Visibility=Visibility.Collapsed;
        }
        Generate();
    }
}
