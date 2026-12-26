using System.Net.NetworkInformation;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
namespace WalletVault;
public partial class MainWindow
{
    private bool offlineSigning;
    private readonly HashSet<string> offlinePausedBalances=[];
    private static bool SupportsOfflineSigning(string network)=>network is "bitcoin" or "ethereum" or "base" or "arbitrum" or "tron" or "solana" or "monero";
    private static bool SupportsOfflineFiles(string network)=>SupportsOfflineSigning(network)&&network!="monero";
    private async Task CompleteOfflinePayment(JsonObject file,string id,ProviderConnection provider,JsonObject prepared,bool savedRecipient=false,bool imported=false)
    {
        if((core.RemoteRequired||core.Remote!=null)&&SupportsOfflineFiles(Network(file))){
            var exportPage=FormBody("Export an unsigned payment","This SFTP PC stays online. Transfer the public file to a disconnected Local signer with the matching wallet.");
            var details=prepared["summary"]!;exportPage.Children.Add(Card(T($"Network: {NetworkLabel(Network(file))}\nSender: {Text(Record(file)["address"])}\nRecipient: {Text(details["recipient"])}\nAmount: {Text(details["amount"])} {Text(details["symbol"])}\nFee limit: {Text(details["fee"])} {Text(details["fee_symbol"])}"+OfflineFinancialExtras(details))));
            exportPage.Children.Add(T("No key is opened here. The offline Local signer must inspect the file and authorize it on the phone. Import the signed result on this online profile for signature and current-chain validation before explicit broadcast. TRON expires after 10 minutes; SOL requires its durable nonce to remain unused.","Caption"));
            exportPage.Children.Add(Compact(ActionButton("Export unsigned payment for another PC",()=>SaveUnsignedPayment(prepared["plan"]!))));return;
        }
        if(core.RemoteRequired||core.Remote!=null||!SupportsOfflineSigning(Network(file)))throw new InvalidOperationException("Offline signing requires a supported network and a Local profile.");
        var plan=prepared["plan"]!.DeepClone();var summary=prepared["summary"]!;long preparedEpoch=storageEpoch;var startingHost=PageHost.Content;
        offlineSigning=true;
        foreach(var pair in balanceJobs.Where(p=>p.Value.Running))offlinePausedBalances.Add(pair.Key);
        try{
            CancelReadOperations();await Task.WhenAll(balanceJobs.Values.Select(j=>j.Task));if(moneroNode!=null)await moneroNode.Stop();
            if(preparedEpoch!=storageEpoch||sftpLocked||!records.ContainsKey(id)||!ReferenceEquals(startingHost,PageHost.Content))return;
            var body=FormBody("Sign offline","Prepare online → disconnect this PC → authorize and sign → reconnect to broadcast.");returnPage=imported?"settings":"send";
            body.Children.Add(Card(T($"Network: {NetworkLabel(Network(file))}\nSender: {Text(Record(file)["address"])}\nRecipient: {Text(summary["recipient"])}\nAmount: {Text(summary["amount"])} {Text(summary["symbol"])}\nFee limit: {Text(summary["fee"])} {Text(summary["fee_symbol"])}"+OfflineFinancialExtras(summary))));
            body.Children.Add(T("Disconnect Wi-Fi, Ethernet and VPN connections on this PC. The offline phone still approves the exact payment; enter only the PC password here. This app pauses its background network jobs. No transaction is sent during signing. The prepared nonce/inputs can become stale; reconnecting never changes or re-signs them automatically."));
            if(Network(file)=="tron")body.Children.Add(T("TRON: this prepared transaction expires after 10 minutes. Transfer, approve and broadcast before expiry. Expired bytes are rejected, never refreshed automatically.","Caption"));
            if(Network(file)=="solana")body.Children.Add(T("Solana: this payment consumes your initialized durable nonce. This wallet must be its authority. Do not advance or reuse that nonce while this payment is pending.","Caption"));
            if(Network(file)!="monero")body.Children.Add(Compact(ActionButton("Export unsigned payment for another PC",()=>SaveUnsignedPayment(plan))));
            else body.Children.Add(T("Monero offline signing uses this PC’s authenticated prepared view state. It cannot be exported to another PC. Keep this page open until reconnecting and submitting the original transaction.","Caption"));
            var approvalView=PageHost.Content;var choice=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);cancelInteraction=()=>choice.TrySetResult(false);
            ActionRow(body,AsyncButton("Sign while disconnected",async()=>{if(NetworkInterface.GetIsNetworkAvailable()){await ShowErrorPrompt("PC is still connected","Disconnect the PC's network adapters before offline signing. No signing or broadcast was started.");return;}choice.TrySetResult(true);},true),ActionButton("Cancel",()=>choice.TrySetResult(false)));
            bool proceed;try{proceed=await choice.Task;}finally{cancelInteraction=null;}if(!proceed){if(ReferenceEquals(PageHost.Content,approvalView)){if(imported)ShowOfflineTransferFiles();else await RestoreSendDraft();}return;}
            // Endpoint is deliberately absent: the typed approved plan is signed
            // by the existing phone-authorized core path without an RPC client.
            paymentApprovalSummary=$"Offline signing · {NetworkLabel(Network(file))}\nRecipient: {Text(summary["recipient"])}\nAmount: {Text(summary["amount"])} {Text(summary["symbol"])}\nFee: {Text(summary["fee"])} {Text(summary["fee_symbol"])}"+OfflineFinancialExtras(summary);
            if(preparedEpoch!=storageEpoch||sftpLocked||!records.ContainsKey(id))return;
            JsonObject? result;try{result=await Run(new(){["action"]="sign_transfer",["vault_id"]=id,["plan"]=plan},notifyFailure:false);}finally{paymentApprovalSummary=null;}
            if(preparedEpoch!=storageEpoch||sftpLocked)return;
            if(result==null){if(imported)ShowOfflineTransferFiles();else await RestoreSendDraft();await ShowErrorPrompt("Payment was not signed",lastOperationFailure??"Authorization was cancelled.");return;}
            var signed=result["signed"]!.DeepClone();string txid=Text(signed["txid"]);
            MonitorSigned(id,txid,"Signed locally");
            ShowOfflineSigned(file,id,provider,summary,signed,txid,preparedEpoch,savedRecipient);
        }finally{offlineSigning=false;}
    }

    private void ShowOfflineSigned(JsonObject file,string id,ProviderConnection provider,JsonNode summary,JsonNode signed,string txid,long preparedEpoch,bool savedRecipient)
    {
            var saved=FormBody("Signed — not sent","Reconnect this PC when ready. The original signed transaction is kept for this page only.");returnPage="wallets";
            saved.Children.Add(Card(T($"Transaction ID: {txid}\nRecipient: {Text(summary["recipient"])}\nAmount: {Text(summary["amount"])} {Text(summary["symbol"])}\nFee limit: {Text(summary["fee"])} {Text(summary["fee_symbol"])}"+OfflineFinancialExtras(summary))));
            saved.Children.Add(T("Saving exports public signed transaction data, never a private key. Keep this page open to broadcast here. If inputs, nonce or fees are stale, prepare and approve a new payment. Do not retry a submission whose outcome is uncertain."));
            if(Monitoring && AddressMonitor.Supported(Network(file)))
            {
                var observation=Card(T("Address protection · Signed locally. Saving a file does not confirm publication."));
                observation.Margin=new(0,12,0,12);
                saved.Children.Add(observation);
            }
            var signedReview=PageHost.Content;
            bool submitting=false;
            var export=ActionButton("Save signed transaction",()=>{
                var dialog=new SaveFileDialog{Filter="Signed transaction (*.wvsigned)|*.wvsigned",FileName="WalletVault-"+txid+".wvsigned",OverwritePrompt=false};if(dialog.ShowDialog(this)!=true)return;
                using var output=new FileStream(dialog.FileName,FileMode.CreateNew,FileAccess.Write,FileShare.None);JsonSerializer.Serialize(output,OfflinePackage(new JsonObject{["state"]="signed",["signed"]=signed.DeepClone()}));output.Flush(true);if(storageEpoch==preparedEpoch)MonitorSigned(id,txid,"Exported");GuideFact("offline-signed-exported");Status.Text="Signed transaction saved; not broadcast.";
            });var broadcast=AsyncButton("Broadcast after reconnecting",async()=>{
                if(submitting)return;submitting=true;var signedHost=PageHost.Content as UIElement;if(signedHost!=null)signedHost.IsEnabled=false;
                try{
                if(!NetworkInterface.GetIsNetworkAvailable()){await ShowErrorPrompt("PC is offline","Reconnect before broadcasting. Nothing has been sent.");return;}
                if(!await Ask("Broadcast this signed payment?",$"Recipient: {Text(summary["recipient"])}\nAmount: {Text(summary["amount"])} {Text(summary["symbol"])}\nTransaction ID: {txid}\nOnly these original signed bytes will be submitted."))return;
                if(preparedEpoch!=storageEpoch||sftpLocked||!ReferenceEquals(signedReview,PageHost.Content))return;
                var fiat=await CaptureSubmissionFiat(AssetOf(file),Text(summary["amount"]));
                if(preparedEpoch!=storageEpoch||sftpLocked||!ReferenceEquals(signedReview,PageHost.Content))return;
                var sent=await Run(new(){["action"]="broadcast_transfer",["vault_id"]=id,["endpoint"]=provider.ResolveEndpoint(),["tron_api_key"]=provider.TronHeader?provider.ApiKey:null,["signed"]=signed.DeepClone(),["validate_current"]=true,["fiat"]=fiat});
                if(sent!=null&&savedRecipient)GuideFact("recipient-payment:"+RecipientPaymentProof(Network(file),id,txid));pendingSendDraft=null;
                Navigate("wallets");await ShowErrorPrompt(sent!=null?"Payment submitted":"Submission not confirmed",sent!=null?"Open Transactions to follow confirmation.":"Check Transactions before retrying.",success:sent!=null);
                }finally{submitting=false;if(signedHost!=null)signedHost.IsEnabled=true;}
            },true);var done=ActionButton("Done",()=>Navigate("wallets"));
            broadcast.IsEnabled=provider.ProviderId!="disabled";if(!broadcast.IsEnabled)broadcast.ToolTip="Export this signed file and import it on the online PC with a configured provider.";
            ActionRow(saved,Network(file)=="monero"?[broadcast,done]:[export,broadcast,done]);
    }
}
