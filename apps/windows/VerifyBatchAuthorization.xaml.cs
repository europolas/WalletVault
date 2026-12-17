using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Path = System.Windows.Shapes.Path;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace WalletVault;

public sealed class VerifyBatchAuthorization : WizardFlowPage
{
    private sealed class PasswordWidthLimit : System.Windows.Data.IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
            Math.Min(360, (double)value);
        public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
            System.Windows.Data.Binding.DoNothing;
    }

    private readonly int count;
    private readonly StackPanel passwordControls = new() { Visibility = Visibility.Collapsed };
    internal PasswordBox Password { get; } = new() { MaxLength = 1024, MinHeight = 32 };
    private readonly PasswordRevealField passwordField;
    private readonly Action updateConfirmation;
    internal Button Confirm { get; } = new() { Content = "Confirm", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 12, 0, 0) };
    private string? deviceName;
    private bool sent, manualTransfer, disconnected;
    private string? sentToDevice;
    private bool phoneStateObserved;

    internal VerifyBatchAuthorization(int count)
    {
        this.count = count;
        Configure($"Verify {count} wallet addresses", "Phone authorization · approved offline on your paired phone, verified on this PC.",
            "USB files", true, true,
            new("Send request over USB", "Connect the paired phone, enable File transfer, and tap Start USB setup on the phone."),
            new("Approve on your phone", $"Open WalletVault on your phone, tap Start USB setup, and confirm all {count} addresses."),
            new("Confirm with PC password", "Enter your PC password once Windows validates the encrypted phone reply."));
        var label = new TextBlock { Text = PcPasswordLabel, Margin = new Thickness(0, 0, 0, 4) };
        AutomationProperties.SetLabeledBy(Password, label);
        AutomationProperties.SetName(Password, label.Text);
        passwordField = new PasswordRevealField(Password) { Width = 360, HorizontalAlignment = HorizontalAlignment.Left };
        updateConfirmation = BindPcPasswordConfirmation(Password, Confirm, () =>
            passwordControls.Visibility == Visibility.Visible && passwordControls.IsEnabled && passwordField.IsEnabled);
        passwordField.SetBinding(MaxWidthProperty, new System.Windows.Data.Binding(nameof(ActualWidth)) { Source = passwordControls, Converter = new PasswordWidthLimit() });
        Confirm.SetResourceReference(StyleProperty, "Primary");
        passwordControls.Children.Add(label);
        passwordControls.Children.Add(passwordField);
        passwordControls.Children.Add(Confirm);
        SetSessionAction(passwordControls);
        WaitingForDevice(null);
    }

    internal void WaitingForDevice(string? name, bool lost = false)
    {
        if (phoneStateObserved && deviceName == name && disconnected == lost) return;
        phoneStateObserved = true;
        deviceName = name;
        disconnected = lost;
        PhoneState.Text = name == null ? "No phone found" : "USB file transfer · paired";
        var first = sent ? StepState.Complete : StepState.Active;
        string firstTitle = !sent ? "Send request over USB" : manualTransfer ? "Request saved for USB" : "Request sent over USB";
        string? firstDescription = !sent ? null
            : manualTransfer ? "Copy it to Download/WalletVault on your phone" : "Ready on " + sentToDevice;
        SetStep(0, first, sent ? "Done" : disconnected ? "Phone disconnected" : name == null ? "Waiting for device" : "Sending request…", !sent && name != null, firstTitle, firstDescription);
        SetStep(1, sent ? StepState.Active : StepState.Next, !sent ? "Next" : disconnected ? "Phone disconnected" : "Waiting for phone", sent && !disconnected);
        SetStep(2, StepState.Next, "Next");
    }

    internal void RequestSent(bool manual = false)
    {
        if (sent && manualTransfer == manual && sentToDevice == deviceName) return;
        sent = true;
        manualTransfer = manual;
        sentToDevice = deviceName;
        phoneStateObserved = false;
        WaitingForDevice(deviceName);
    }

    internal void Validating()
    {
        if (!sent) RequestSent(manual: true);
        SetStep(1, StepState.Active, "Validating reply…", true, "Approve on your phone", "Windows is authenticating the encrypted phone reply.");
        Manual.IsExpanded = false;
        UsbDevices.IsEnabled = Refresh.IsEnabled = SaveRequest.IsEnabled = OpenResponse.IsEnabled = false;
    }

    internal void AskPassword(int confirmed)
    {
        UsbDevices.IsEnabled = Refresh.IsEnabled = SaveRequest.IsEnabled = OpenResponse.IsEnabled = false;
        SetStep(1, StepState.Complete, "Done", heading: "Approved on your phone", description: $"{confirmed} of {count} confirmed · reply validated by Windows");
        var addresses = confirmed == 1 ? "address" : "addresses";
        SetStep(2, StepState.Active, "Action needed", heading: "Confirm with PC password", description: $"Enter your PC password to save the {confirmed} verified {addresses}.");
        passwordControls.Visibility = Visibility.Visible;
        Confirm.Content = "Confirm";
        passwordField.IsEnabled = true;
        updateConfirmation();
        Dispatcher.InvokeAsync(() =>
        {
            if (!Password.IsVisible) return;
            Keyboard.Focus(Password);
            passwordControls.BringIntoView();
        }, DispatcherPriority.Input);
    }

    internal void Saving(int confirmed)
    {
        SetStep(2, StepState.Active, "Verifying…", true, "Confirm with PC password", $"Verifying {confirmed} wallet addresses on this PC.");
        passwordField.Mask();
        passwordField.IsEnabled = false;
        updateConfirmation();
        Confirm.Content = "Verifying…";
    }

}
