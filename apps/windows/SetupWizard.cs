using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
namespace WalletVault;

public partial class MainWindow
{
    private bool setupWizardActive;
    private UsbTarget? setupPhoneTarget;
    private bool phoneSetupMissing;

    private void ShowSetupWizard(bool complete = false, string? error = null)
    {
        var body = FormBody("Security", complete ? "Setup complete" : "One-time setup");
        BackButton.Visibility = Visibility.Collapsed;
        body.MaxWidth = 680;
        var panel = new StackPanel();
        var heading = T(complete ? "Your phone is ready" : phoneSetupMissing ? "This phone needs a new setup" : paired ? "Finish phone protection" : "Connect your phone", "Subtitle");
        heading.Margin = new Thickness(0, 0, 0, 8);
        panel.Children.Add(heading);
        panel.Children.Add(T(complete
            ? "Daily payments can use encrypted USB approval or one QR with a 12-character response. Change the method in Security → Pairing type. Both methods require your WalletVault PIN and PC password."
            : phoneSetupMissing ? records.Count == 0 ? "Windows remembers an earlier pairing, but this phone has no saved setup. Start a new setup below; the previous PC pairing will be archived." : "This phone has no saved setup. Use the original phone, or restore your full backup on a new or empty PC profile. Recovery needs your phrase, original WalletVault PIN and PC password."
            : "Open WalletVault on Android and tap Start USB setup. Connect USB and choose File transfer. Follow the phone's steps; Windows completes protection in this same process."));
        body.Children.Add(Card(panel));
        if (complete)
        {
            body.Children.Add(ActionButton("Go to wallets", () => Navigate("wallets"), true));
        }
        else
        {
            var start = phoneSetupMissing
                ? records.Count == 0 ? AsyncButton("Start new setup", RestartEmptyPhoneSetup, true)
                    : ActionButton("Restore full WalletVault backup", () => Navigate("backups"), true)
                : AsyncButton(error == null ? paired ? "Continue setup" : "Start setup" : "Retry setup", () => RunSetupWizard(true), true);
            start.Margin = new Thickness(0);
            body.Children.Add(start);
            var other = new StackPanel();
            if (!paired)
            {
                other.Children.Add(AsyncButton("Pair using QR and a response file", () => RunSetupWizard(false)));
                var legacy = new StackPanel();
                legacy.Children.Add(T("Legacy QR uses classical key exchange.", "Caption"));
                legacy.Children.Add(AsyncButton("Pair using legacy QR (older phones)", () => RunSetupWizard(false, legacyQr: true)));
                other.Children.Add(new Expander { Header = "Advanced / older phones", Content = legacy });
            }
            if (records.Count == 0) other.Children.Add(AsyncButton(paired ? "Set up a reinstalled or different phone" : "Restart incomplete setup", RestartEmptyPhoneSetup));
            if (phoneSetupMissing) other.Children.Add(ActionButton("Try the original paired phone", () => { phoneSetupMissing = false; ShowSetupWizard(); }));
            other.Children.Add(T("USB setup pairs the phone and registers its public protection key in one encrypted exchange. QR enrollment still requires USB to finish protection. Existing keys, PIN and recovery phrase are kept."));
            body.Children.Add(new Expander { Header = "Other options", Content = other, Margin = VerticalBlockPanel.Before });
        }
        var wizard = FrameForm(body, () => { if (page == "phone") LeaveSecurityWizard(); else if (!busy) Navigate("wallets"); else CancelOperation(); },
            new("Choose a connection", "Use USB or QR to connect your offline phone."),
            new("Approve on your phone", "Verify the PC identity and approve using the phone."),
            new("Finish phone protection", "Verify the response and finish TPM setup."));
        if (complete) { wizard.SetStepContent(0, null); wizard.SetStepContent(wizard.FinalStep, body); wizard.MoveTo(wizard.FinalStep + 1, "Done"); }
        else if (error != null) wizard.FailActive(error);
    }
    private async Task RestartEmptyPhoneSetup()
    {
        if (records.Count != 0) { ShowSetupWizard(error: "Existing wallets require full recovery. Pairing was not changed."); return; }
        if (!await Ask("Start a new phone setup?", "This PC has no wallet records. Its previous pairing will be archived. Phone data is kept. Connect the phone and tap Start USB setup.")) return;
        var reset = await Run(new() { ["action"] = "reset_pairing" });
        string? failure = lastOperationFailure;
        await RefreshRecords();
        if (reset == null) { ShowSetupWizard(error: failure); return; }
        phoneSetupMissing = false;
        await RunSetupWizard(true);
    }
    private async Task RunSetupWizard(bool usb, bool legacyQr = false)
    {
        if(!masterPasswordConfigured){ShowSecurityWorkspace("password");return;}
        setupWizardActive = true;
        try
        {
            if (tpmShortEnabled) { ShowSetupWizard(true); return; }
            phoneSetupMissing = false;
            FluentTheme.SetFileTransport(usb,core.Remote is null);
            await SaveRemoteAppearance();
            string action = paired ? "enable_tpm" : usb ? "setup_phone" : legacyQr ? "pair" : "pair_qr_hybrid";
            var result = await Run(new() { ["action"] = action });
            string? failure = lastOperationFailure;
            await RefreshRecords();
            if (lastOperationCancelled && page == "phone") LeaveSecurityWizard();
            else if (result == null) ShowSetupWizard(error: failure ?? "Setup was interrupted. Keep the cable connected and try again.");
            else if (tpmShortEnabled) ShowSetupWizard(true);
            else ShowSetupWizard(error: "Phone paired. Connect USB and continue once to finish protection.");
        }
        finally { setupWizardActive = false; }
    }
}
