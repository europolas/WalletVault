using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Threading;
namespace WalletVault;
public partial class MainWindow
{
    internal const string DonationBitcoinAddress="bc1q5guz72dv5rxhpk2rp06jprhhz74xzy8r8qj5jm";
    private void ShowAbout()
    {
        var body=FormBody("About WalletVault","Private-key protection with a separate offline phone.");BackButton.Visibility=Visibility.Collapsed;body.MaxWidth=900;
        var intro=new StackPanel();intro.Children.Add(T("What is this","Subtitle"));
        var goal=T("WalletVault helps you generate, store and manage cryptocurrency keys using a common PC password and approval from your offline Android phone. Financial keys stay encrypted on the PC and in backups; the phone keeps the separate protection factor.");goal.Margin=new(0,12,0,0);intro.Children.Add(goal);
        var features=new StackPanel();features.Children.Add(T("What you can do","Subtitle"));
        var list=T("Generate or import keys; organize wallet records; receive payments using public-address QR codes; manage saved recipients; check public balances; review and authorize transfers; export an explicitly approved private key; and create full recovery backups. Choose local profile storage or encrypted SFTP storage, with an optional encrypted local copy.");list.Margin=new(0,8,0,0);features.Children.Add(list);features.Margin=VerticalBlockPanel.Before;intro.Children.Add(features);
        var technology=new StackPanel();technology.Children.Add(T("How it is built","Subtitle"));var text=T("The standalone Windows interface uses C# and .NET WPF Fluent controls. A Rust core handles key protection and transaction signing, with native TPM 2.0 protection. The Android companion uses Kotlin and Android Keystore authentication. Public blockchain providers supply balances, fees and transaction data; they do not receive your financial private keys.");text.Margin=new(0,8,0,0);technology.Children.Add(text);technology.Margin=VerticalBlockPanel.Before;intro.Children.Add(technology);body.Children.Add(Card(intro));
        var website=new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run("walletvault.dev")){NavigateUri=new Uri("https://walletvault.dev/")};
        website.RequestNavigate+=(_,e)=>{try{System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(e.Uri.AbsoluteUri){UseShellExecute=true});}catch(Exception error)when(error is System.ComponentModel.Win32Exception or InvalidOperationException){_ = ShowErrorPrompt("Could not open website","Open https://walletvault.dev in your browser.");}e.Handled=true;};
        var websiteText=T("");websiteText.Inlines.Add(website);websiteText.Inlines.Add(new System.Windows.Documents.Run("     "));
        var donate = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run("Donate"));
        AutomationProperties.SetAutomationId(donate, "OpenDonationDialog");
        donate.Click += async (_, _) =>
        {
            // The hyperlink's UI Automation Invoke runs on the dispatcher.
            // Let that call return before opening and focusing the dialog.
            await Dispatcher.Yield(DispatcherPriority.Input);
            if (!websiteText.IsVisible || !donate.IsEnabled)
                return;
            await ShowDonation(CreateDonationDialog());
            if (IsActive && websiteText.IsVisible && donate.IsEnabled)
                donate.Focus();
        };
        websiteText.Inlines.Add(donate);
        websiteText.Margin=VerticalBlockPanel.After;body.Children.Add(websiteText);
        body.Children.Add(T("WalletVault 0.4.31-dev · Compatible Phone 0.3.49-dev","Caption"));

    }
    private DonationDialog CreateDonationDialog() =>
        new(QrImage(DonationBitcoinAddress, QRCoder.QRCodeGenerator.ECCLevel.H), () => closeFormDialog?.Invoke());

    private async Task ShowDonation(DonationDialog dialog)
    {
        void EnsureFocus(object? sender, EventArgs args)
        {
            if (IsActive && dialog.IsVisible && !dialog.IsKeyboardFocusWithin &&
                !ErrorOverlay.IsVisible)
                dialog.CloseButton.Focus();
        }

        Activated += EnsureFocus;
        try
        {
            Task modal = ShowFormDialog(dialog, dialog.CloseButton);
            await Dispatcher.Yield(DispatcherPriority.Input);
            EnsureFocus(this, EventArgs.Empty);
            await modal;
        }
        finally
        {
            Activated -= EnsureFocus;
        }
    }
}
