using System.Windows;
using System.Windows.Controls;

namespace WalletVault;

public partial class MainWindow
{
    private WizardStep[] PaymentSteps() => standardProtection ?
    [
        new("Review the payment", "Check the full recipient, amount and network fee."),
        new("Prepare approval", "WalletVault binds approval to the reviewed payment."),
        new("Check payment details", "Confirm the complete payment before signing."),
        new("Confirm with PC password", "Use your existing PC password."),
        new("Confirm second factor", "Use a registered authenticator or security key."),
        new("Broadcast", "Follow the transaction status after submission.")
    ] :
    [
        new("Review the payment", "Check the recipient, amount and network fee."),
        new("Send request", "Open WalletVault on your offline phone."),
        new("Approve on your phone", "Compare the recipient, amount and network fee."),
        new("Verify the payment approval", "Windows checks that the reply belongs to this payment."),
        new("Confirm with PC password", "Enter your current PC password."),
        new("Broadcast", "Follow the transaction status after submission.")
    ];

    private WizardFlowPage? PhoneApprovalWizard(string purpose, bool fileMode, bool qrEnrollment = false, bool pairingQr = false)
    {
        var (title, phone, receipt) = purpose switch
        {
            "change_pin" => ("Change phone PIN", "Enter the old PIN and the new PIN twice, then approve Android security.", "Verify the encrypted receipt"),
            "pair" or "confirm_pair" or "enable_tpm" => ("Pair phone", "Compare the PC identity and approve pairing on your phone.", "Verify the pairing response"),
            "replace_phone" or "rebind_tpm_records" => ("Change phone", "Enter the matching recovery words and original PIN on the phone.", "Verify the encrypted recovery response"),
            "switch_to_standard" => ("Switch to Standard protection", "Enter the matching recovery words and original PIN on the phone.", "Verify the encrypted recovery response"),
            "maximum_delay" => ("Confirm Maximum protection delay", "Enter the matching recovery words and original PIN on the phone.", "Verify the encrypted recovery response"),
            "audit_backup" => ("Test recovery", "Verify the PC identity and each selected address on the paired phone.", "Verify the encrypted test response"),
            "restore_full" => ("Restore full backup", "Enter the recovery words and their original PIN on the phone.", "Verify the encrypted recovery response"),
            "create" or "import_key" => ("Add key", "Check the selected asset and approve on your phone.", "Verify the encrypted reply"),
            "check_pairing_type" => ("Change phone pairing type", "Confirm USB with your WalletVault PIN.", "Verify the pairing response"),
            "verify" => ("Verify unlock", "Approve verification on your paired offline phone.", "Verify the encrypted reply"),
            "sign" => ("Send Crypto", "Compare the recipient, amount and network fee on the phone.", "Verify the payment approval"),
            "change_password" or "change_vault_password" => ("Change PC password", "Approve the password change on your paired phone.", "Verify the encrypted reply"),
            _ => ("", "", "")
        };
        if (title.Length == 0) return null;
        var wizard = new WizardFlowPage { ContainsApproval = true };
        var steps = new List<WizardStep>();
        if (pairingQr)
            steps.Add(new("Scan QR code with your phone", "Confirm your WalletVault PIN to get three groups of four characters."));
        else if (qrEnrollment)
        {
            steps.Add(new("Prepare request", purpose == "pair"
                ? "This PC created a one-time pairing request."
                : "This PC created a one-time recovery check."));
            steps.Add(new("Approve on your phone", "On your phone, tap Scan QR code in WalletVault. Keep the camera pointed at the screen."));
        }
        else
        {
            steps.Add(new("Send request", purpose == "check_pairing_type" ? "Choose your phone and select Start." : fileMode && !qrEnrollment
                ? "Transfer the request to your offline phone over USB."
                : "Scan the request with WalletVault on the phone."));
            steps.Add(new("Approve on your phone", phone));
        }
        if (purpose == "change_pin") steps.Add(new("Record the new recovery phrase", "Record the words privately on the phone and confirm there."));
        steps.Add(new(receipt, "Windows checks that the reply belongs to this request."));
        if (purpose is "sign" or "change_pin" or "verify" or "check_pairing_type") steps.Add(new("Confirm with PC password", "Enter your current PC password."));
        if (purpose == "change_pin") wizard.KeepPinLayout();
        wizard.Configure(title, purpose == "change_pin" ? PinSubtitle : "Authorize on your offline phone.", qrEnrollment ? "QR + encrypted response file" : fileMode ? "USB files" : "QR", true, fileMode && !qrEnrollment, [.. steps]);
        if (purpose == "change_pin")
            wizard.SetStep(2, WizardFlowPage.StepState.Next, "On your phone");
        return wizard;
    }

    private WizardFlowPage OpenFlow(string title, string subtitle, Action cancel, params WizardStep[] steps)
    {
        var wizard = new WizardFlowPage();
        if (title == "Change phone PIN")
        {
            wizard.KeepPinLayout();
            wizard.Configure(title, subtitle, FluentTheme.UseUsbFiles ? "USB files" : "QR", true, false, steps);
        }
        else wizard.Configure(title, subtitle, null, false, false, steps);
        void Dismiss()
        {
            if (wizard.CancelOverride is {} overrideCancel) overrideCancel();
            else cancel();
        }
        wizard.Back.Click += (_, _) => Dismiss();
        return wizard;
    }

    private WizardFlowPage FrameForm(StackPanel body, Action cancel, params WizardStep[] steps)
    {
        var host = PageHost;
        var scroll = (ScrollViewer)host.Content;
        string title = PageTitle.Text;
        string subtitle = PageSubtitle.Text;
        scroll.Content = null;
        body.ClearValue(WidthProperty);
        body.HorizontalAlignment = HorizontalAlignment.Stretch;
        var wizard = OpenFlow(title, subtitle, cancel, steps);
        wizard.FormOrigin = scroll;
        wizard.PageScroll.PreviewMouseWheel += ScrollFormWithMouseWheel;
        System.Windows.Automation.AutomationProperties.SetName(wizard.PageScroll,
            System.Windows.Automation.AutomationProperties.GetName(scroll));
        wizard.SetStepContent(0, body);
        PageHeading.Visibility = Visibility.Collapsed;
        host.Content = wizard;
        wizard.MoveTo(0, "Action needed");
        HoldWizardNavigation(wizard);
        return wizard;
    }

    private bool IsCurrentForm(object? origin) => ReferenceEquals(origin, PageHost.Content)
        || PageHost.Content is WizardFlowPage { FormOrigin: {} formOrigin } && ReferenceEquals(origin, formOrigin);

    private void HoldWizardNavigation(WizardFlowPage wizard)
    {
        wizard.NavigationStateChanged -= RefreshNavigationState;
        wizard.NavigationStateChanged += RefreshNavigationState;
        RefreshNavigationState();
    }

    private bool CanNavigate => !busy && !storageBusy && !sftpLocked &&
        PrivacyOverlay.Visibility != Visibility.Visible && PageHost.Content is not WizardFlowPage { NavigationUnlocked: false };

    private void RefreshNavigationState()
    {
        bool canNavigate = CanNavigate;
        SetNavigationEnabled(canNavigate);
    }

    private void ObserveNavigationHost(ContentControl host)
    {
        var descriptor = System.ComponentModel.DependencyPropertyDescriptor.FromProperty(ContentControl.ContentProperty, typeof(ContentControl));
        EventHandler changed = (_, _) => RefreshNavigationState();
        descriptor.AddValueChanged(host, changed);
    }
}
