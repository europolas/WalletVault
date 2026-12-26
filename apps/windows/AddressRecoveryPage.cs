using Microsoft.Win32;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace WalletVault;

public partial class MainWindow
{
    private void ShowAddressAudit(string id, Action back)
    {
        if (!records.TryGetValue(id,out var file) || !Monitoring || recordsWithIntegrityErrors.Contains(id) ||
            !AddressMonitor.Supported(Network(file)) || AssetOf(file).Contract!=null) return;
        var slot=ParseReserve(file) is {Count:>0} parsed ? parsed : null;
        var ids=slot==null ? new[]{id} : ReserveMembers(slot,file);
        var body = slot==null
            ? ProtectionPage("Test recovery", $"Check one {NetworkLabel(Network(file))} address from a separate full backup. Your profile stays unchanged.", back)
            : ProtectionPage("Test reserve recovery", $"{NetworkLabel(Network(file))} · {slot.Purpose} · {slot.Count} keys · No allocation rights",back);
        if(ids==null)
        {
            body.Children.Add(ProtectionCard(ProtectionTitle("Incomplete reserve"),
                T("The original keys are missing, duplicated or inconsistent. Check the batch before testing recovery."),
                ProtectionActions(ActionButton("Back to Wallets",()=>Navigate("wallets")))));
            return;
        }
        var generation=new TextBox{MaxLength=36,IsEnabled=!previewRunning && !testing};
        var optical=new CheckBox { Content="Scan the request by QR", Margin=new(0,VerticalBlockPanel.Gap,0,VerticalBlockPanel.Gap), IsEnabled=!previewRunning && !testing };
        bool ValidGeneration()=>Guid.TryParseExact(generation.Text,"D",out var value) && value!=Guid.Empty;
        if(slot==null)body.Children.Add(T(Text(Record(file)["address"])));
        else
        {
            body.Children.Add(T("Batch "+slot.Id.ToString("D")));
            for(int i=0;i<ids.Length;i++)
                body.Children.Add(T($"{i+1}. {Text(Record(records[ids[i]])["address"])}"));
            Field(body,"Registry generation",generation);
            generation.Margin=new(0,0,0,VerticalBlockPanel.Gap);
            body.Children.Add(T("Use the generation ID supplied separately by the registry operator.","Caption"));
        }
        if (slot!=null && !standardProtection) body.Children.Add(optical);
        body.Children.Add(T(standardProtection
            ? "Have a recovery code from the time of this backup ready. The test does not consume it."
            : slot!=null ? "Use USB or scan every QR part. Check the PC identity and each address on the paired phone. Enter recovery words only there. Return the encrypted response file."
            : "Use the paired phone over USB. Compare the PC identity and the address before approving. Enter recovery words only on the phone.", "Caption"));
        var row = new Grid();
        row.ColumnDefinitions.Add(new());
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        Field(body, "Backup archive", row);
        row.Margin = new(0, 0, 0, VerticalBlockPanel.Gap);
        var path = new TextBox { IsReadOnly = true, MinWidth = 0 };
        path.SetResourceReference(MarginProperty, "TableControlGap");
        AutomationProperties.SetName(path, "Backup archive");
        row.Children.Add(path);
        var choose = Compact(ActionButton("Choose backup file", () =>
        {
            if (previewRunning || testing) return;
            var dialog = new OpenFileDialog { Filter = "WalletVault full backup (*.wvbackup)|*.wvbackup", CheckFileExists = true };
            if (dialog.ShowDialog(this) == true) path.Text = dialog.FileName;
        }));
        choose.IsEnabled = !previewRunning;
        choose.Margin = new(0);
        Grid.SetColumn(choose, 1);
        row.Children.Add(choose);
        var password = new PasswordBox { IsEnabled = !previewRunning };
        secrets.Add(password);
        var test = AsyncButton("Test recovery", async () =>
        {
            if (previewRunning || testing || path.Text.Length == 0 || !Monitoring || records.GetValueOrDefault(id)!=file) return;
            long epoch=storageEpoch;
            var generationId=Guid.Empty;
            if(slot!=null && (!ValidGeneration() || !Guid.TryParseExact(generation.Text,"D",out generationId) ||
                ReserveMembers(slot,file)?.SequenceEqual(ids)!=true))return;
            var request = new Dictionary<string,object?> { ["action"] = "audit_backup", ["input"] = path.Text, ["vault_id"] = id,
                ["password"] = password.Password, ["_usb_transport"] = true };
            if(slot!=null)request["reserve"]=new {id=slot.Id,purpose=slot.Purpose,generation=generationId,members=ids,qr=!standardProtection && optical.IsChecked==true};
            var result = await Run(request,[password]);
            password.Clear();
            if (result == null || !Monitoring || epoch!=storageEpoch || records.GetValueOrDefault(id)!=file) return;
            if (result["verified"]?.GetValue<int>() != ids.Length || result["profile_changed"]?.GetValue<bool>() != false ||
                result["allocation_authorized"]?.GetValue<bool>() != false)
                throw new System.IO.InvalidDataException("Unexpected recovery test result.");
            if(slot==null)ShowAddressAuditResult(id, back);
            else
            {
                if(ReserveMembers(slot,file)?.SequenceEqual(ids)!=true || result["batch"] is not JsonObject report ||
                    (Guid?)report["id"]!=slot.Id || (Guid?)report["generation"]!=generationId ||
                    Text(report["purpose"])!=slot.Purpose || Text(report["network"])!=Network(file) ||
                    Text(report["wallet"])!=Text(Header(file)["wallet_id"]) || Text(report["profile"])!=Text(Header(file)["credential_id"]) ||
                    Text(report["mode"])!=(standardProtection?"Standard":"Maximum") ||
                    report["members"] is not JsonArray members || members.Count!=ids.Length ||
                    ids.Where((key,i)=>Text(members[i]?["vault"])!=key ||
                        Text(members[i]?["address"])!=Text(Record(records[key])["address"]) ||
                        (ulong?)members[i]?["revision"]!=(ulong?)Header(records[key])["revision"] ||
                        (uint?)members[i]?["epoch"]!=(uint?)Header(records[key])["factor_epoch"]).Any())
                    throw new InvalidDataException("The selected batch has changed.");
                ShowReserveAuditResult(slot,Text(result["commitment"]),Text(result["archive"]),report,back);
            }
        }, primary: true);
        WizardFlowPage.AddPcPasswordRow(body, password, test);
        var update = WizardFlowPage.BindPcPasswordConfirmation(password, test, () => !previewRunning && !testing && path.Text.Length > 0 && (slot==null || ValidGeneration()));
        generation.TextChanged+=(_,_)=>update();
        path.TextChanged += (_, _) => update();
        FrameForm(body, back, new WizardStep("Choose the backup", "Select an archive from an independent location."),
            new WizardStep("Verify recovery", slot==null ? "Check the encrypted record and derive the address." : "Derive and compare each address from the backup."),
            new WizardStep("Review result", slot==null ? "Only the selected address is checked." : "Compare the batch and archive fingerprints with the independent verifier."));
    }

    private void ShowReserveAuditResult(ReserveSlot slot,string commitment,string archive,JsonObject report,Action back)
    {
        static bool Digest(string s)=>s.Length==64 && s.All(char.IsAsciiHexDigit);
        if(!Digest(commitment) || !Digest(archive))throw new InvalidDataException();
        var body=ProtectionPage("Reserve recovery checked",$"{slot.Count} keys matched · {slot.Purpose} · Allocation remains locked",back);
        long epoch=storageEpoch;
        var host=PageHost.Content;
        var status=T("The list links these public addresses to one wallet. Give it only to your independent verifier.","Caption");
        var save=ActionButton("Save address list",()=>{
            if(previewRunning || testing || ActivityLocked || !Monitoring || epoch!=storageEpoch || PageHost.Content!=host)return;
            var dialog=new SaveFileDialog { Filter="Address list (*.json)|*.json",FileName=slot.Id.ToString("D")+".json",OverwritePrompt=false };
            if(dialog.ShowDialog(this)!=true || ActivityLocked || epoch!=storageEpoch || PageHost.Content!=host || !Monitoring)return;
            try
            {
                using var output=new FileStream(dialog.FileName,FileMode.CreateNew,FileAccess.Write,FileShare.None);
                System.Text.Json.JsonSerializer.Serialize(output,report);
                output.Flush(true);
                status.Text="Address list saved. The verifier must independently check the backup and batch.";
            }
            catch(Exception e) when (e is IOException or UnauthorizedAccessException)
            { status.Text="Could not save the list. Choose a new file in a writable location."; }
        });
        save.IsEnabled=!testing && !previewRunning;
        body.Children.Add(ProtectionCard(ProtectionTitle("Batch fingerprint"),T(commitment),
            ProtectionTitle("Archive fingerprint"),T(archive),status,ProtectionActions(save,ActionButton("Done",back,true))));
    }

    private void ShowAddressAuditResult(string id, Action back)
    {
        var body = ProtectionPage("Recovery checked", $"One {NetworkLabel(Network(records[id]))} address matched the key recovered from the backup.", back);
        body.Children.Add(ProtectionCard(T(Text(Record(records[id])["address"])),
            T("Your active profile and pairing are unchanged. This test does not enable new addresses or transfers.", "Caption")));
        body.Children.Add(ProtectionActions(ActionButton("Done", back, true)));
    }
}
