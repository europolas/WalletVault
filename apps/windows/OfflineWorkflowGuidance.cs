using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
namespace WalletVault;

public partial class MainWindow
{
    private Border OfflineWorkflowGuide(bool monero,bool wrapInstructions=true)
    {
        var guide=new StackPanel{Tag="offline_workflow_guide"};
        var purpose=T("When to use this", "Subtitle");purpose.Margin=new Thickness(0,0,0,4);guide.Children.Add(purpose);
        guide.Children.Add(T(monero
            ? "Use this only when a second Windows PC will sign a Monero payment without internet. For everyday payments with your offline phone, use Send Crypto instead."
            : "Use this to move a payment between an online Windows PC and a second Windows PC that signs without internet. For everyday payments with your offline phone, use Send Crypto instead."));
        var steps=new StackPanel{Margin=VerticalBlockPanel.Before};
        steps.Children.Add(T("Before you start", "Subtitle"));
        steps.Children.Add(T("Securely restore a full backup on the second PC. Both PCs must have the same wallet address and asset, with phone protection set up on each PC. The offline signing PC must use Local storage. You still approve signing on the phone and enter the PC password. The online PC can use Local or SFTP storage."));
        if(monero){
            steps.Children.Add(T("1. Prepare the offline PC" ,"Subtitle"));
            steps.Children.Add(T("Disconnect this PC, choose the matching Monero key and select Prepare this PC. If its private view needs initialization, approve the request on the phone and enter the PC password. The view recognizes received outputs without connecting to a node."));
            steps.Children.Add(T("2. Start on the online PC", "Subtitle"));
            steps.Children.Add(T("Let its Monero scan finish. Choose Start session… and keep the separate exchange passphrase safely. Save the public setup file (.wvxmr-session) and copy it to the offline PC. There, choose Join from a session file… and enter the same passphrase separately."));
            steps.Children.Add(T("3. Exchange received-coin and spent-status information", "Subtitle"));
            steps.Children.Add(T("Online PC: choose the received coins (outputs), export their encrypted file and copy it offline. Offline PC: check the file and approve sharing the spent-status proof on the phone. Copy that encrypted proof back and import it online. This privacy approval does not approve a payment."));
            steps.Children.Add(T("4. Prepare online, then review and sign offline", "Subtitle"));
            steps.Children.Add(T("Online PC: enter the recipient and XMR amount, then save the encrypted payment. Copy it offline, inspect it and compare the full recipient, amount and fee with your phone before authorizing the signature. Save the encrypted signature and copy it back online."));
            steps.Children.Add(T("5. Validate and send on the online PC", "Subtitle"));
            steps.Children.Add(T("Import the signature, review the verified payment and explicitly confirm broadcast. A saved or signed file has not been sent. The online PC checks current spent status before submitting the original signed payment."));
            steps.Children.Add(T("Monero needs this extra exchange because balances and spent coins cannot be determined from a public address alone. Encrypted .wvxmr files carry private coin/spent-status information, never your spend key. A session is for one payment and lasts 24 hours; a prepared payment expires after 15 minutes. Choose Unlock saved sessions… to view saved stages after entering the PC password. Expired payments require fresh preparation and approval.", "Caption"));
        }else{
            steps.Children.Add(T("1. Prepare on the online PC", "Subtitle"));
            steps.Children.Add(T("Open Send Crypto, enter the recipient and amount, then choose offline signing before authorization. Review the payment and save its unsigned file (.wvunsigned). Copy it to the offline PC, for example using a USB drive."));
            steps.Children.Add(T("2. Inspect and sign on the offline PC", "Subtitle"));
            steps.Children.Add(T("Disconnect its internet. On this page choose the matching wallet and the unsigned file, then select Inspect payment. Check the full recipient, amount, network and fee. Continue to disconnected signing, approve on the phone and enter the PC password. Save the signed file (.wvsigned)."));
            steps.Children.Add(T("3. Validate and send on the online PC", "Subtitle"));
            steps.Children.Add(T("Copy the signed file back. On this page choose the matching wallet, select the signed file and inspect it. Choose Validate and broadcast, review again and confirm. Only this last step sends the transaction; saving or signing a file does not."));
            steps.Children.Add(T("Supported networks and expiry", "Subtitle"));
            steps.Children.Add(T("Bitcoin and supported EVM payments are supported. TRON files expire 10 minutes after preparation. Solana needs an existing durable nonce account controlled by this wallet; enter it during offline payment preparation and do not reuse or advance its nonce while the payment is pending. Ordinary recent-blockhash Solana files cannot be used here. For Monero, use Settings → Monero offline exchange."));
            steps.Children.Add(T("Files contain public payment details, never private keys or provider settings. Keep them private because they reveal payment information. Files are limited to 1 MB. The online PC must validate current funds, inputs/nonce and fees before broadcast. If validation fails or a payment expires, prepare and approve a new payment; do not assume a previous submission failed.", "Caption"));
        }
        for(int i=0;i<steps.Children.Count;i++)if(steps.Children[i] is TextBlock text){
            if(ReferenceEquals(text.Style,FindResource("Subtitle")))text.Margin=new Thickness(0,i==0?0:VerticalBlockPanel.Gap,0,4);
            else if(ReferenceEquals(text.Style,FindResource("Caption")))text.Margin=new Thickness(0,12,0,0);
        }
        if(!wrapInstructions){guide.Children.Add(steps);return Card(guide);}
        var instructions=new Expander{Header="Setup and step-by-step instructions",Content=steps,Margin=VerticalBlockPanel.Before};
        AutomationProperties.SetName(instructions,"Setup and step-by-step instructions");
        guide.Children.Add(instructions);
        return Card(guide);
    }

    // Content-sized native actions; large text wraps whole buttons, never labels.
    private static void NaturalActionRow(StackPanel parent,params Button[] buttons)
    {
        var row=new WrapPanel{HorizontalAlignment=HorizontalAlignment.Left,Tag="natural_action_row"};
        foreach(var button in buttons){Compact(button);button.Margin=new Thickness(0,0,VerticalBlockPanel.Gap,8);if(button.Content is TextBlock caption)caption.TextWrapping=TextWrapping.NoWrap;row.Children.Add(button);}
        SpaceFormAction(row);parent.Children.Add(row);
    }
}
