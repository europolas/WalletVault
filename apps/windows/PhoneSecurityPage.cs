using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Automation;
namespace WalletVault;

public partial class MainWindow
{
    private ContentControl PageHost => ContentHost;
    private static Button Compact(Button button) { button.HorizontalAlignment=HorizontalAlignment.Left;button.HorizontalContentAlignment=HorizontalAlignment.Center;button.MinWidth=0;return button; }
    private static void FinalActionRow(Panel parent, params Button[] buttons)
    {
        ActionRow(parent, buttons);
        // Keep the wrap gutter between buttons, without adding it to the form padding.
        ((WrapPanel)parent.Children[^1]).Margin = new Thickness(0, 0, -8, -8);
    }

    private static void ActionRow(Panel parent,params Button[] buttons)
    {
        var row = new WrapPanel { Tag = "natural_action_row", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var button in buttons)
        {
            Compact(button);
            if (button.Content is TextBlock label) label.TextWrapping = TextWrapping.NoWrap;
            button.Margin = new Thickness(0, 0, 8, 8);
            row.Children.Add(button);
        }
        SpaceFormAction(row);
        parent.Children.Add(row);
    }

    private void LeaveSecurityWizard()
    {
        if (busy) CancelOperation();
        else if (!storageBusy) Navigate("phone");
    }

    private void ShowSecurityWorkspace(string? selected = null)
    {
        cancelInteraction?.Invoke();
        cancelInteraction = null;
        ClearSecrets();
        InfoBar.Visibility = Visibility.Collapsed;
        switch (selected)
        {
            case "password": ShowPcPasswordEditor(); break;
            case "pc-factors": ShowPcProtectionEditor("add_factor"); break;
            case "pc-payments": ShowPcProtectionEditor("status"); break;
            case "pc-mode-cancel": ShowPcProtectionEditor("cancel_standard"); break;
            case "pc-maximum-delay": _ = EditMaximumDelay(); break;
            case "pc-mode": ShowPcProtectionEditor(standardProtection ? "enable_maximum" : "schedule_standard"); break;
            case "pc-recovery": ShowPcProtectionEditor("recovery_codes"); break;
            case "storage": GuideFact("profile-location"); _ = ShowProfileStorageDialog(); break;
            case "lock": ShowApplicationLockEditor(); break;
            case "pairing": ShowPairingEditor(); break;
            case "pin": ShowVerifiedPinChange(); break;
            case "phrase": ShowRecoveryPhrase(); break;
            case "replace": ShowReplacePhoneEditor(); break;
            default:
                Header("Security", "Manage this PC and your offline phone.");
                BackButton.Visibility = Visibility.Collapsed;
                var scroll = new ScrollViewer
                {
                    Content = BuildSecuritySummary(),
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
                };
                AutomationProperties.SetName(scroll, "PC and Phone status");
                ContentHost.Content = scroll;
                break;
        }
        UpdateWindowMinimum();
        Summary.Text = standardProtection ? "Standard protection · Second factor set" : !masterPasswordConfigured ? "Setup required" : paired ? "PC password set · Phone paired" : "PC password set · Phone not paired";
    }
    private void ShowPcPasswordEditor()
    {
        if(masterPasswordConfigured){ShowPasswordChange();return;}
        var body=FormBody("Create PC password","Set this first. Then finish your chosen protection setup.");
        var password=SecretField(body,"New PC password");var repeat=SecretField(body,"Confirm PC password");
        var note=new Grid{Margin=new Thickness(0,8,0,24)};note.ColumnDefinitions.Add(new(){Width=new GridLength(30)});note.ColumnDefinitions.Add(new());note.Children.Add(AssetIcons.Symbol("\uE72E",20));var explanation=T("Application lock turns on automatically. You can disable it later in PC settings.","Caption");explanation.SetResourceReference(TextBlock.ForegroundProperty,"TextBrush");Grid.SetColumn(explanation,1);note.Children.Add(explanation);body.Children.Add(note);
        var create=Compact(AsyncButton("Create PC password",async()=>{
            int length=System.Text.Encoding.UTF8.GetByteCount(password.Password);
            if(length is <12 or >1024 || password.Password!=repeat.Password){await ShowErrorPrompt("PC password was not created",length is <12 or >1024?"Use a PC password containing 12 to 1024 UTF-8 bytes.":"The two PC passwords do not match.",repeat);return;}
            var result=await Run(new(){["action"]="set_pc_password",["password"]=password.Password},[password,repeat],false);
            if(result==null){await ShowErrorPrompt("PC password was not created",lastOperationFailure??"The action was cancelled.",password);return;}
            password.Clear();repeat.Clear();await SaveAppLock(true);await RefreshRecords();if (onboardingProtection != null) ContinueProtectionSetup(onboardingProtection); else LeaveSecurityWizard();
        },true));
        WizardFlowPage.BindPcPasswordConfirmation(password,create,additionalPasswords:[repeat]);
        body.Children.Add(create);
        FrameForm(body, LeaveSecurityWizard, new WizardStep("Set PC password", "Confirm your new password on this PC."));
    }
    private bool PhoneMethodChosen {get;set;}
    private void ShowPairingEditor()
    {
        if (standardProtection) { ShowPcProtectionEditor("enable_maximum"); return; }
        var body = FormBody("Change phone pairing type", "Choose how this PC communicates with your offline phone.");
        if (!masterPasswordConfigured)
        {
            body.Children.Add(T("Create your PC password first."));
            FrameForm(body, LeaveSecurityWizard, new WizardStep("Set PC password", "Set the password before connecting a phone."));
            return;
        }
        BackButton.Visibility=Visibility.Visible;
        returnPage="phone";
        var choice=new AccessibleComboBox{ItemsSource=new[]{"QR code","USB connection"},SelectedIndex=FluentTheme.UseUsbFiles?1:0};
        var origin=(ScrollViewer)PageHost.Content;
        origin.Tag="pairing_editor";
        var row=new Grid();
        row.ColumnDefinitions.Add(new());
        row.ColumnDefinitions.Add(new());
        row.Children.Add(choice);
        Field(body,"Pairing type",row);
        AutomationProperties.SetLabeledBy(choice,AutomationProperties.GetLabeledBy(row));
        AutomationProperties.SetName(choice,"Pairing type");
        choice.Loaded+=(_,_)=>choice.Focus();
        var explanation=T("","Caption");body.Children.Add(explanation);
        var next=new Button();
        next.SetResourceReference(StyleProperty,"Primary");
        var feedback=new ButtonFeedback(next,"Continue");
        bool pending=false;
        long epoch=storageEpoch;
        bool Current()=>epoch==storageEpoch&&IsCurrentForm(origin)&&!sftpLocked;
        void Update()
        {
            bool ready=paired&&offlineCreationAvailable;
            bool usb=choice.SelectedIndex==1;
            explanation.Text=!paired
                ? usb ? "Connect Android in File transfer (MTP) mode and tap Start USB setup."
                    : "Scan the pairing QR, return the encrypted response file and compare the file code on both devices. Connect USB once to finish TPM setup."
                : !ready ? "Connect the paired phone over USB once to finish native TPM setup."
                : usb ? "Connect Android in File transfer mode and tap Start USB setup. If this profile has a wallet, approve a key check to save this pairing type."
                    : "Scan the request on your paired phone and enter its approval code. A wallet key is needed to verify and save this pairing type.";
            feedback.Reset();
            feedback.Set(pending?"Please wait...":ready?"Continue":"Start setup");
            next.IsEnabled=!pending&&(!paired||ready||usb);
            choice.IsEnabled=!pending;
        }
        choice.SelectionChanged+=(_,_)=>Update();
        next.Click+=async(_,_)=>await RunUiAction(Continue);
        ActionRow(body,next);
        Update();

        async Task Continue()
        {
            if(pending||busy||!Current()||!next.IsEnabled)return;
            bool usb=choice.SelectedIndex==1;
            bool saved=false;
            pending=true;
            Update();
            try
            {
                if(!paired||!offlineCreationAvailable)
                {
                    await RunSetupWizard(usb);
                    return;
                }
                var record=records.Keys.FirstOrDefault();
                if(record==null)
                {
                    if(!usb){await ShowErrorPrompt("QR connection could not be tested",
                        "Add a wallet with your existing connection method first, then return to test QR approval.");return;}
                    using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    using var exchange=new UsbExchange();
                    bool waiting;
                    try { waiting=await exchange.HasWaitingPhone(timeout.Token); }
                    catch(OperationCanceledException)when(timeout.IsCancellationRequested){ waiting=false; }
                    if(!Current())return;
                    if(!waiting)
                    {
                        await ShowErrorPrompt("No waiting phone found","Connect one phone in File transfer mode and tap Start USB setup.");
                        return;
                    }
                }
                else
                {
                    var result=await Run(new(){["action"]="verify",["vault_id"]=record,["password"]="",["_usb_transport"]=usb,["_qr_transport"]=!usb},notifyFailure:false,pairingCheck:true);
                    if(result?["verified"]?.GetValue<bool>()!=true || result["incomplete"]?.GetValue<bool>()==true)
                    {
                        if(Current()&&!lastOperationCancelled)
                            await ShowErrorPrompt("Phone connection could not be verified",lastOperationFailure??"Try again with the paired phone.");
                        return;
                    }
                }
                if(!Current())return;
                bool previous=FluentTheme.UseUsbFiles;
                try
                {
                    FluentTheme.SetFileTransport(usb,core.Remote is null && !testing);
                    await SaveRemoteAppearance();
                }
                catch
                {
                    if(epoch==storageEpoch)FluentTheme.SetFileTransport(previous,false);
                    throw;
                }
                if(!Current())return;
                PhoneMethodChosen=true;
                saved=true;
                QueueActivityRefresh();
            }
            finally
            {
                pending=false;
                Update();
                if(saved&&Current())feedback.Show("Saved");
            }
        }
    }
    private void ShowReplacePhoneEditor()
    {
        if(records.Values.Any(record=>record["header"]?["version"]?.GetValue<int>()==4))
        {
            ShowRebindTpmEditor(replacement:true);
            return;
        }
        var body=FormBody("Change phone","Restore your current phone protection on the replacement phone. Existing wallets and the PC identity are retained.");
        body.Children.Add(T("You need the current 24-word WalletVault recovery phrase and its original PIN. Enter both only on the replacement phone. A phone with different existing data will not be overwritten. This restores the same protection; it does not revoke copies on the old phone. Keep the old phone secure or erase it yourself after verifying the replacement."));
        bool usb=FluentTheme.UseUsbFiles;
        Button connect=null!;
        connect=Compact(AsyncButton(usb?"Start":"Show replacement phone QR",async()=>{
            if(busy||!connect.IsEnabled)return;
            if(usb)SetReplacementStarted(connect,true);
            var result=await Run(new(){["action"]="replace_phone"},notifyFailure:false);
            var failure=lastOperationFailure;await RefreshRecords();
            if (sftpLocked) return;
            if (usb && result==null)SetReplacementStarted(connect,false);
            if (lastOperationCancelled) { LeaveSecurityWizard(); return; }
            if (result != null) LeaveSecurityWizard();
            await ShowErrorPrompt(result==null?"Phone was not changed":"Replacement phone verified",result==null?failure??"The action was cancelled. Existing phone protection was kept.":"The replacement phone proved the same protection. Test a key verification before erasing the old phone.");
        },true));
        var wizard=FrameForm(body, LeaveSecurityWizard, new("Connect replacement phone", "Start recovery on the replacement phone."),
            new("Approve recovery", "Use the matching recovery words and original PIN."));
        ConfigureReplacementSession(wizard,usb,connect);
    }
    private void ShowRebindTpmEditor(bool replacement=false)
    {
        var title=replacement?"Change phone":"Re-bind TPM records";
        var body=FormBody(title,"Reconnect the TPM records to your enrolled WalletVault phone protection.");
        body.Children.Add(T("Connect the phone over USB. Enter the recovery phrase and its original WalletVault PIN on the phone, then compare the USB confirmation codes. Wallets and their addresses are retained. The enrolled recovery protection stays the same, including any copies on the old phone."));
        var password=SecretField(body,"Existing PC password");
        void Exit() { if (busy) CancelOperation(); else Navigate(page == "phone" ? "phone" : "wallets"); }
        var wizard=FrameForm(body, Exit,
            new("Connect the replacement phone", "Confirm the current PC password."),
            new("Approve recovery on the phone", "Use the existing recovery words and original PIN."),
            new("Re-bind TPM records", "Verify the encrypted reply and reload the records."));
        Button continueWithUsb=null!;
        continueWithUsb=Compact(AsyncButton(replacement?"Start":"Continue with USB",async()=>{
            if(busy||!continueWithUsb.IsEnabled)return;
            if(string.IsNullOrEmpty(password.Password))
            {
                await ShowErrorPrompt("PC password required","Enter the existing PC password.",password);
                return;
            }
            var request=new Dictionary<string,object?>{
                ["action"]="rebind_tpm_records",["password"]=password.Password,["_usb_transport"]=true
            };
            password.Clear();
            if(replacement)SetReplacementStarted(continueWithUsb,true);
            var result=await Run(request,notifyFailure:false);
            if(replacement && result==null)SetReplacementStarted(continueWithUsb,false,WizardFlowPage.HasPassword(password));
            string? failure=lastOperationFailure;
            bool cancelled=lastOperationCancelled;
            if(result!=null)
            {
                verified.Clear();
                await RefreshRecords();
                if(sftpLocked)return;
                Exit();
                await ShowErrorPrompt("TPM records re-bound",$"WalletVault re-bound {result["records_rebound"]} records.",success:true);
            }
            else if(!sftpLocked)
            {
                if(cancelled) Exit();
                else wizard.FailActive(failure??"The TPM record update could not be confirmed.");
            }
        },true));
        WizardFlowPage.BindPcPasswordConfirmation(password,continueWithUsb,()=>!busy);
        if(replacement)ConfigureReplacementSession(wizard,true,continueWithUsb);
        else body.Children.Add(continueWithUsb);
    }

    private static void SetReplacementStarted(Button start,bool started,bool ready=true)
    {
        string label=started?"Started":"Start";
        start.Content=label;
        AutomationProperties.SetName(start,label);
        start.IsEnabled=!started&&ready;
    }

    private static void ConfigureReplacementSession(WizardFlowPage wizard,bool usb,Button start)
    {
        wizard.SetTransport(usb?"USB files":"QR",countdown:true,manual:false);
        if(usb)wizard.SetPhoneStart(start);
        else wizard.SetSessionAction(start);
        wizard.PhoneState.Visibility=Visibility.Collapsed;
        wizard.Refresh.IsEnabled=wizard.UsbDevices.IsEnabled=false;
    }
}
