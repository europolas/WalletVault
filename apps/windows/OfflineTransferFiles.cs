using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
namespace WalletVault;
public partial class MainWindow
{
    private static string OfflineNonceDetails(JsonNode summary)=>summary["valid_until_nonce_changes"]?.GetValue<bool>()==true?$"\n\nDurable nonce account: {Text(summary["durable_nonce_account"])}\nNonce: {Text(summary["durable_nonce_value"])}\nAuthority: {Text(summary["nonce_authority"])}\nThe nonce advances and the fee is charged even if the payment execution fails.":"";
    private static string BitcoinChangeDetails(JsonNode summary)
    {
        if (summary["change"]==null) return "";
        var change=Text(summary["change"]);
        if (ExactUnits(change,8) is not {} amount) throw new System.IO.InvalidDataException("Invalid Bitcoin change.");
        if (amount.IsZero) return "\nChange: None";
        var address=Text(summary["change_address"]);
        if (string.IsNullOrWhiteSpace(address)) throw new System.IO.InvalidDataException("Missing Bitcoin change address.");
        return "\nChange: "+change+" BTC\nChange address: "+address;
    }
    private static string OfflineFinancialExtras(JsonNode summary)
    {
        string text=OfflineNonceDetails(summary);
        if(Text(summary["rent"]) is string rent&&rent.Length>0&&rent!="0")text+="\nRecipient account deposit: "+rent+" SOL";
        text+=BitcoinChangeDetails(summary);
        if(summary["rollup_l1_fee_additional"]?.GetValue<bool>()==true)text+="\nAdditional L1 / operator fees are not included in this limit.";
        if(summary["tron_fees_estimated"]?.GetValue<bool>()==true)text+="\nTRON energy limit: "+Text(summary["energy_limit"])+" TRX; bandwidth and activation estimates may change.";
        return text;
    }
    private static JsonObject OfflinePackage(JsonNode payment)=>new(){["format"]="WalletVault payment",["version"]=1,["payment"]=payment};
    private void SaveUnsignedPayment(JsonNode plan)
    {
        var dialog=new SaveFileDialog{Filter="Unsigned payment (*.wvunsigned)|*.wvunsigned",FileName="WalletVault-payment.wvunsigned",OverwritePrompt=false};if(dialog.ShowDialog(this)!=true)return;
        using var output=new FileStream(dialog.FileName,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        JsonSerializer.Serialize(output,OfflinePackage(new JsonObject{["state"]="unsigned",["plan"]=plan.DeepClone()}));output.Flush(true);
        Notice("Unsigned public payment saved. Transfer it to the offline PC with the matching Local wallet. No phone approval or signature was exported.",PromptKind.Success);
    }
    private void ShowOfflineTransferFiles()
    {
        if(sftpLocked){Notice("Unlock the active profile first.");return;}
        var body=FormBody("Offline payment files","Inspect, sign or send a payment file on the appropriate PC.");
        long epoch=storageEpoch;var origin=PageHost.Content;
        body.Children.Add(OfflineWorkflowGuide(monero:false));
        var keys=new AccessibleComboBox{DisplayMemberPath="Value",SelectedValuePath="Key",ItemsSource=records.Where(p=>SupportsOfflineFiles(Network(p.Value))).Select(p=>new KeyValuePair<string,string>(p.Key,WalletNameOf(p.Value)+" / "+RecordNameOf(p.Value)+" · "+NetworkLabel(Network(p.Value))+" · "+Text(Record(p.Value)["address"]))).ToArray(),SelectedIndex=0};Field(body,"Matching wallet key",keys);
        var filename=new TextBox{IsReadOnly=true};Field(body,"Payment file",filename);
        NaturalActionRow(body,ActionButton("Choose payment file",()=>{var dialog=new OpenFileDialog{Filter="WalletVault payment (*.wvunsigned;*.wvsigned)|*.wvunsigned;*.wvsigned"};if(dialog.ShowDialog(this)==true)filename.Text=dialog.FileName;}),
        AsyncButton("Inspect payment",async()=>{
            if(keys.SelectedValue is not string id||!records.TryGetValue(id,out var file))throw new InvalidOperationException("Choose the matching wallet key.");
            if(string.IsNullOrWhiteSpace(filename.Text)||!File.Exists(filename.Text))throw new InvalidOperationException("Choose an existing unsigned or signed payment file first.");
            var info=new FileInfo(filename.Text);if(info.Length is <=0 or >1024*1024)throw new InvalidDataException("Payment file exceeds the 1 MB limit.");
            // The bounded core schema rejects unknown fields and recomputes the
            // summary from the plan, using the selected local wallet record.
            JsonObject package;using(var stream=new FileStream(filename.Text,FileMode.Open,FileAccess.Read,FileShare.Read)){using var bytes=new MemoryStream();byte[] block=new byte[32768];int count;while((count=stream.Read(block))>0){if(bytes.Length+count>1024*1024)throw new InvalidDataException("Payment file exceeds the limit.");bytes.Write(block,0,count);}package=JsonNode.Parse(bytes.ToArray())?.AsObject()??throw new InvalidDataException("Invalid payment file.");}
            var inspected=await ReadCore(new(){["action"]="inspect_offline_transfer",["vault_id"]=id,["package"]=package},CancellationToken.None);
            if(epoch!=storageEpoch||sftpLocked||!ReferenceEquals(origin,PageHost.Content))return;
            GuideFact("offline-file-inspected");
            var details=FormBody("Review imported payment","Economic details below were derived by the core from the typed transaction and your local wallet.");
            var summary=inspected["summary"]!;
            details.Children.Add(Card(T($"Network: {NetworkLabel(Network(file))}\nSender: {Text(Record(file)["address"])}\nRecipient: {Text(summary["recipient"])}\nAmount: {Text(summary["amount"])} {Text(summary["symbol"])}\nFee limit: {Text(summary["fee"])} {Text(summary["fee_symbol"])}"+OfflineFinancialExtras(summary))));
            if(Text(inspected["state"])=="unsigned"){
                details.Children.Add(T("The offline PC cannot know if a nonce or Bitcoin input is still available. The online broadcaster must validate current state before submitting the original signed bytes."));
                if(core.RemoteRequired||core.Remote!=null)details.Children.Add(T("This SFTP PC can inspect and broadcast signed files while online. Transfer this unsigned file to a disconnected Local signer; SFTP profiles cannot sign offline.","Caption"));
                else details.Children.Add(Compact(AsyncButton("Continue to disconnected signing",()=>CompleteOfflinePayment(file,id,providers.TryGetValue(Network(file),out var configured)&&configured.ProviderId!="disabled"?configured.Copy():new(){ProviderId="disabled"},inspected,imported:true),true)));
            }else{
                var reviewHost=PageHost.Content;
                var signed=inspected["signed"]!.DeepClone();
                MonitorSigned(id,Text(signed["txid"]),"Signed file");
                details.Children.Add(T("Signature and sender have been verified. Broadcasting requires a configured provider, current input/nonce/fee checks and another explicit confirmation. This never re-signs a stale transaction."));
                details.Children.Add(Compact(AsyncButton("Validate and broadcast original transaction",async()=>{
                    if(!providers.TryGetValue(Network(file),out var provider)||provider.ProviderId=="disabled")throw new InvalidOperationException("Configure the network provider before broadcasting.");
                    if(!await Ask("Broadcast imported signed payment?",$"Recipient: {Text(summary["recipient"])}\nAmount: {Text(summary["amount"])} {Text(summary["symbol"])}\nTransaction ID: {Text(signed["txid"])}"))return;
                    if(epoch!=storageEpoch||sftpLocked||!ReferenceEquals(reviewHost,PageHost.Content))return;
                    var fiat=await CaptureSubmissionFiat(AssetOf(file),Text(summary["amount"]));
                    if(epoch!=storageEpoch||sftpLocked||!ReferenceEquals(reviewHost,PageHost.Content))return;
                    var result=await Run(new(){["action"]="broadcast_transfer",["vault_id"]=id,["endpoint"]=provider.ResolveEndpoint(),["tron_api_key"]=provider.TronHeader?provider.ApiKey:null,["signed"]=signed.DeepClone(),["validate_current"]=true,["fiat"]=fiat});
                    Navigate("history");Notice(result!=null?"Payment submitted. Follow confirmation in Transactions.":"Submission not confirmed. Check the transaction ID before retrying.",result!=null?PromptKind.Success:PromptKind.Warning);
                },true)));
            }
        },true));
    }
}
