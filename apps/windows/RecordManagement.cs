using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
namespace WalletVault;
public partial class MainWindow
{
    private JsonObject organization=new();
    private JsonObject? OrganizationOf(JsonObject file)=>organization["entries"]?[Text(Header(file)["vault_id"])] as JsonObject;
    private string WalletIdOf(JsonObject file)=>Text(OrganizationOf(file)?["wallet_id"]??Header(file)["wallet_id"]);
    private string WalletNameOf(JsonObject file)=>Text(OrganizationOf(file)?["wallet_name"]??Header(file)["metadata"]!["name"]);
    private string RecordNameOf(JsonObject file)=>Text(OrganizationOf(file)?["label"]??Record(file)["label"]);
    private void ShowRecordEditor(bool delete)
    {
        if(Selected is not {} file)return;
        page="record_edit";
        var body=FormBody(delete?"Delete key":"Edit record",delete?"Permanently remove this key from the active profile. A recovery copy is required to regain access to any funds after deletion.":"Rename the record or move it to another wallet. The encrypted private key stays unchanged.");
        body.Children.Add(Card(T(RecordNameOf(file)+" · "+NetworkLabel(Network(file))+"\n"+Text(Record(file)["address"]))));
        TextBox? deleteConfirmation = null;
        if(delete)
        {
            string id=Text(Header(file)["vault_id"]);
            string balance=balances.TryGetValue(id,out var amount)&&balanceTimes.TryGetValue(id,out var checkedAt)
                ? $"{amount} · last checked {FluentTheme.FormatDateTime(checkedAt)}"
                : "Balance could not be confirmed.";
            body.Children.Add(Card(T($"{balance}\nFunds may still be held at this address. An existing, verified recovery copy is required to use this key again.")));
            deleteConfirmation=TextField(body,"Type DELETE to confirm");
        }
        var name=TextField(body,"Record name",RecordNameOf(file));
        var destinations=records.Values.GroupBy(WalletIdOf).Select(g=>new WalletScope(g.Key,WalletNameOf(g.First()))).ToArray();
        var wallet=new AccessibleComboBox{ItemsSource=destinations,DisplayMemberPath="Name",SelectedValuePath="Id",SelectedValue=WalletIdOf(file)};Field(body,"Wallet",wallet);
        FieldVisible(body,name,!delete);FieldVisible(body,wallet,!delete);
        var password=SecretField(body,"Current PC password");
        var apply=AsyncButton(delete?"Delete key":"Save record",async()=>{
            if(!WizardFlowPage.HasPassword(password) || deleteConfirmation!=null && deleteConfirmation.Text!="DELETE")return;
            var request=new Dictionary<string,object?>{["action"]=delete?"delete_record":"update_record",["vault_id"]=Text(Header(file)["vault_id"]),["expected_revision"]=Header(file)["revision"]!.GetValue<ulong>(),["password"]=password.Password};
            if(!delete){request["label"]=name.Text.Trim();request["wallet_id"]=wallet.SelectedValue as string;request["organization_revision"]=organization["revision"]?.GetValue<ulong>()??0;}
            var result=await Run(request,[password],false);
            if(result==null){await ShowErrorPrompt(delete?"Key was not deleted":"Record was not changed",lastOperationFailure??"Action cancelled.",password);return;}
            password.Clear();await RefreshRecords();Navigate("wallets");await ShowErrorPrompt(delete?"Key deleted":"Record updated",delete?"The key was removed from the active profile. Independent backups were not changed.":"Your changes have been saved.",success:true);
        },true);
        var update=WizardFlowPage.BindPcPasswordConfirmation(password,apply,
            () => deleteConfirmation==null || deleteConfirmation.Text=="DELETE",isDefault:false);
        if(deleteConfirmation!=null)deleteConfirmation.TextChanged+=(_,_)=>update();
        ActionRow(body,apply,ActionButton("Cancel",()=>Navigate("wallets")));
    }
}
