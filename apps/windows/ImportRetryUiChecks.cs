using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
namespace WalletVault;
public partial class MainWindow
{
    private async Task CheckImportRetryUi(Action<string> save)
    {
        var fixturePath = Path.Combine(AppContext.BaseDirectory, "import-retry-fixture.test.json");
        var fixture = JsonNode.Parse(File.ReadAllText(fixturePath))!;
        if (fixture["synthetic_only"]?.GetValue<bool>() != true) throw new InvalidOperationException("Import fixture must be synthetic.");
        string previousRoot = CoreClient.DataRoot;
        string root = Path.Combine(Path.GetTempPath(), "WalletVault-import-retry-" + Guid.NewGuid().ToString("N"));
        bool previousUsb = FluentTheme.UseUsbFiles;
        bool previousPaired = paired, previousOffline = offlineCreationAvailable, previousConfigured = masterPasswordConfigured;
        Directory.CreateDirectory(root);
        string phoneFixturePath = Path.Combine(root, "phone-emulator.test.json");
        File.Copy(fixturePath, phoneFixturePath);
        foreach (string name in new[] { "manual.identity", "phone.pairing", "vault.credential" })
            File.WriteAllBytes(Path.Combine(root, name), Convert.FromBase64String(Text(fixture["files"]![name])));
        try
        {
            CoreClient.DataRoot = root;
            paired = offlineCreationAvailable = masterPasswordConfigured = true;
            Navigate("import"); UpdateLayout();
            var form = ContentHost.Content;
            TInput FieldNamed<TInput>(string name) where TInput : FrameworkElement => Descendants(ContentHost).OfType<TInput>().Single(e => AutomationProperties.GetName(e) == name);
            var wallet = FieldNamed<ComboBox>(Ui.Get("Ui_PaymentPages_006"));
            var nameInput = FieldNamed<TextBox>(Ui.Get("Ui_Label_011"));
            var label = FieldNamed<TextBox>(Ui.Get("Ui_PaymentPages_008"));
            var network = FieldNamed<ComboBox>(Ui.Get("Ui_Label_006"));
            var symbol = FieldNamed<TextBox>(Ui.Get("Ui_Label_005"));
            var contract = FieldNamed<TextBox>(Ui.Get("Ui_PaymentPages_009"));
            var decimals = FieldNamed<TextBox>(Ui.Get("Ui_PaymentPages_010"));
            var source = FieldNamed<ComboBox>(Ui.Get("Ui_PaymentPages_011"));
            var key = FieldNamed<PasswordBox>(Ui.Get("Ui_PaymentPages_012"));
            var phrase = FieldNamed<PasswordBox>(Ui.Get("Ui_PaymentPages_013"));
            var height = FieldNamed<TextBox>(Ui.Get("Ui_PaymentPages_014"));
            var password = FieldNamed<PasswordBox>(WizardFlowPage.PcPasswordLabel);
            var submit = Descendants(ContentHost).OfType<Button>().Single(b => AutomationProperties.GetName(b) == Ui.Get("Ui_PaymentPages_026"));
            const string words = "abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon about";
            wallet.SelectedIndex = 1;
            string walletName = nameInput.Text;
            label.Text = "Retry keeps my imported key";
            network.SelectedValue = "ethereum";
            var assets=FieldNamed<ComboBox>("Asset");assets.SelectedIndex=assets.Items.Count-1;
            symbol.Text = "USDC"; contract.Text = "0x1111111111111111111111111111111111111111"; decimals.Text = "6";
            source.SelectedIndex = 2;
            key.Password = words; phrase.Password = "Synthetic optional passphrase"; height.Text = "12345";
            password.Password = "Incorrect synthetic PC password";
            async Task WaitUntil(Func<bool> condition)
            {
                var clock = Stopwatch.StartNew();
                while (!condition() && clock.Elapsed < TimeSpan.FromSeconds(45)) await Task.Delay(30);
                UpdateLayout();
                if (!condition()) throw new InvalidOperationException("Import UI did not reach its expected state: " + lastOperationFailure);
            }
            void AssertRetained()
            {
                if (!ReferenceEquals(ContentHost.Content, form) || nameInput.Text != walletName || wallet.SelectedIndex != 1 || nameInput.IsEnabled || label.Text != "Retry keeps my imported key" || network.SelectedValue as string != "ethereum" || symbol.Text != "USDC" || contract.Text != "0x1111111111111111111111111111111111111111" || decimals.Text != "6" || source.SelectedIndex != 2 || height.Text != "12345" || key.Password != words || phrase.Password != "Synthetic optional passphrase" || password.Password != "Incorrect synthetic PC password")
                    throw new InvalidOperationException("Wrong PC password changed an import field or recreated the form.");
            }
            foreach (bool dark in new[] { false, true })
            {
                FluentTheme.Apply(this, dark, false);
                submit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitUntil(() => ErrorOverlay.Visibility == Visibility.Visible);
                AssertRetained();
                bool neutral=ErrorPromptMessage.Text.Contains("PC password was not accepted")&&!ErrorPromptMessage.Text.Contains("damaged");
                int visibleWindows=Application.Current.Windows.OfType<Window>().Count(w=>w.IsVisible);
                int committed=Directory.Exists(Path.Combine(root,"vaults"))?Directory.GetFiles(Path.Combine(root,"vaults"),"*.wvlt").Length:0;
                if (!neutral || AppContent.IsEnabled || NavigationPane.IsEnabled || busy || visibleWindows != 1 || committed != 0)
                    throw new InvalidOperationException($"Import rejection differs: neutral={neutral}, contentEnabled={AppContent.IsEnabled}, navigationEnabled={NavigationPane.IsEnabled}, busy={busy}, visibleWindows={visibleWindows}, committed={committed}.");
                save("ui-wpf-import-password-error-" + (dark ? "dark" : "light") + ".png");
                if (dark)
                    RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(this)!, 0, Key.Escape) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                else ErrorPromptOk.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitUntil(() => ErrorOverlay.Visibility == Visibility.Collapsed);
                AssertRetained();
                if (!AppContent.IsEnabled || !NavigationPane.IsEnabled || InfoBar.Visibility == Visibility.Visible) throw new InvalidOperationException("Modal dismissal did not restore the import form.");
            }
            save("ui-wpf-import-retry-retained.png");
            // Correct password reuses exactly the same input and still requires real phone authorization.
            FluentTheme.SetFileTransport(false);
            password.Password = Text(fixture["correct_password"]);
            submit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntil(() => Descendants(ContentHost).OfType<PhoneAuthorization>().Any() || ErrorOverlay.IsVisible);
            var approval = Descendants(ContentHost).OfType<PhoneAuthorization>().SingleOrDefault()
                ?? throw new InvalidOperationException("Correct retry did not reach phone approval: " + lastOperationFailure);
            var encodedFrames = new List<(int Index, byte[] Data)>();
            // The legacy compatibility fixture deliberately uses the existing WVQR1 transport.
            // Read the actual request from the live QR source carousel's message captured by ShowQr.
            var frames = importTestFrames ?? throw new InvalidOperationException("Import approval frames missing.");
            foreach (string frame in frames)
            {
                var parts = frame.Split('|'); encodedFrames.Add((int.Parse(parts[2]), Convert.FromBase64String(parts[5])));
            }
            string packet = Encoding.UTF8.GetString(encodedFrames.OrderBy(e => e.Index).SelectMany(e => e.Data).ToArray());
            var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "import-retry-fixture.exe")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add("--respond"); start.ArgumentList.Add(phoneFixturePath);
            using var phone = Process.Start(start)!;
            var errors = phone.StandardError.ReadToEndAsync();
            await phone.StandardInput.WriteAsync(packet); phone.StandardInput.Close();
            var response = await phone.StandardOutput.ReadToEndAsync();
            await phone.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(45)); await errors;
            if (phone.ExitCode != 0) throw new InvalidOperationException("Synthetic phone response failed.");
            approval.Response.CodeBox.Text = Text(JsonNode.Parse(response)!["response"]);
            approval.Submit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntil(() => !busy && ContentHost.Content is WalletDashboard);
            if (Directory.GetFiles(Path.Combine(root, "vaults"), "*.wvlt").Length != 1 || new[] { key, phrase, password }.Any(p => p.Password.Length != 0))
                throw new InvalidOperationException("Successful retry did not commit once and clear sensitive inputs.");
            if(ErrorOverlay.Visibility==Visibility.Visible){ErrorPromptOk.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await WaitUntil(()=>ErrorOverlay.Visibility==Visibility.Collapsed);}
            await CheckPrivateKeyUi(phoneFixturePath, Text(fixture["correct_password"]), save);
            await CheckRecordManagementUi(Text(fixture["correct_password"]),save);
            // Navigation/security cancellation clears retained controls; retyped controls re-register.
            paired = offlineCreationAvailable = masterPasswordConfigured = true;
            Navigate("import"); UpdateLayout();
            var input = FieldNamed<PasswordBox>(Ui.Get("Ui_PaymentPages_012"));
            input.Password = "Synthetic retained draft";
            CancelOperation();
            if (input.Password.Length != 0) throw new InvalidOperationException("Security cancellation retained private input.");
            input.Password = "Synthetic retyped draft";
            Navigate("wallets");
            if (input.Password.Length != 0) throw new InvalidOperationException("Retyped secret was not cleared when leaving the form.");
        }
        finally
        {
            dismissErrorPrompt?.Invoke(); ClearSecrets(); importTestFrames = null;
            CoreClient.DataRoot = previousRoot;
            await RefreshRecords();
            paired = previousPaired; offlineCreationAvailable = previousOffline; masterPasswordConfigured = previousConfigured;
            FluentTheme.SetFileTransport(previousUsb);
            FluentTheme.Apply(this, false, false); Navigate("wallets");
            Directory.Delete(root, true);
        }
    }
    private string[]? importTestFrames;
}
