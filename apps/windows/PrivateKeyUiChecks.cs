using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace WalletVault;
public partial class MainWindow
{
    private async Task CheckPrivateKeyUi(string phoneFixture, string password, Action<string> capture)
    {
        if (!testing) throw new InvalidOperationException("Synthetic UI tests only.");
        string output = Path.Combine(CoreClient.DataRoot, "synthetic-export.test.txt");
        async Task Until(Func<bool> ready)
        {
            var watch = Stopwatch.StartNew();
            while (!ready() && watch.Elapsed < TimeSpan.FromSeconds(45)) await Task.Delay(30);
            UpdateLayout(); if (!ready()) throw new InvalidOperationException("Private key UI did not reach the expected state.");
        }
        try
        {
            FluentTheme.Apply(this, false, false);
            ShowMore();
            if (!moreButton!.ContextMenu!.Items.OfType<MenuItem>().Any(m => m.Header?.ToString() == "Export private key")) throw new InvalidOperationException("Missing private key action.");
            moreButton.ContextMenu.IsOpen = false;
            foreach (bool correct in new[] { false, true })
            {
                ShowPrivateKeyAccess(); UpdateLayout();
                if (!correct) capture("ui-wpf-private-key-access.png");
                var unlock = Descendants(ContentHost).OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Unlock private key");
                unlock.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Until(() => PageHost.Content is PhoneAuthorization);
                var approval = (PhoneAuthorization)PageHost.Content;
                var parts = privateExportTestFrames!.Select(frame => frame.Split('|')).OrderBy(p => int.Parse(p[2]));
                string packet = Encoding.UTF8.GetString(parts.SelectMany(p => Convert.FromBase64String(p[5])).ToArray());
                var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "import-retry-fixture.exe")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
                start.ArgumentList.Add("--respond"); start.ArgumentList.Add(phoneFixture);
                using var phone = Process.Start(start)!; var errors = phone.StandardError.ReadToEndAsync();
                await phone.StandardInput.WriteAsync(packet); phone.StandardInput.Close();
                var response = await phone.StandardOutput.ReadToEndAsync(); await phone.WaitForExitAsync(); await errors;
                if (phone.ExitCode != 0) throw new InvalidOperationException("Synthetic export phone approval failed.");
                approval.Response.CodeBox.Text = Text(JsonNode.Parse(response)!["response"]);
                approval.Submit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Until(() => PageHost.Content is not PhoneAuthorization && Descendants(PageHost).OfType<PasswordBox>().Any());
                var input = Descendants(PageHost).OfType<PasswordBox>().Single(); input.Password = correct ? password : "Incorrect synthetic export password";
                Descendants(PageHost).OfType<Button>().Single(b => AutomationProperties.GetName(b) == Ui.Get("Ui_InteractionPages_025")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Until(() => correct ? !busy && Descendants(PageHost).OfType<PrivateKeyView>().Any() : ErrorOverlay.IsVisible);
                if (!correct)
                {
                    if (Descendants(PageHost).OfType<PrivateKeyView>().Any() || input.Password.Length != 0) throw new InvalidOperationException("Incorrect password disclosed a key or retained the password.");
                    ErrorPromptOk.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await Until(() => ErrorOverlay.Visibility != Visibility.Visible);
                }
            }
            var view = Descendants(PageHost).OfType<PrivateKeyView>().Single();
            if (!view.Key.Text.Contains('•')) throw new InvalidOperationException("Private key should start hidden.");
            view.Reveal.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            string key = view.Key.Text;
            if (key.Length == 0 || key.Contains('•')) throw new InvalidOperationException("Authorized private key was not revealed.");
            privateKeyExportTestPath = () => output;
            view.Export.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => File.Exists(output));
            if (File.ReadAllText(output) != key) throw new InvalidOperationException("Exported file differs from the revealed key.");
            view.Reveal.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            view.Export.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await Until(() => ErrorOverlay.IsVisible);
            if (File.ReadAllText(output) != key) throw new InvalidOperationException("Existing key file was overwritten.");
            capture("ui-wpf-private-key-existing-file-error.png");
            ErrorPromptOk.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => ErrorOverlay.Visibility != Visibility.Visible);
            capture("ui-wpf-private-key-unlocked-hidden.png"); // Never retain a financial plaintext screenshot.
            double width = Width, height = Height;
            Width = 900; Height = 640; FluentTheme.Apply(this, true, false); UpdateLayout();
            var scroll = (ScrollViewer)PageHost.Content; scroll.ScrollToBottom(); UpdateLayout();
            var action = view.Export.TransformToAncestor(scroll).TransformBounds(new Rect(view.Export.RenderSize));
            if (action.Top < -1 || action.Bottom > scroll.ActualHeight + 1) throw new InvalidOperationException("Private key export action is clipped at minimum size.");
            capture("ui-wpf-private-key-minimum-dark.png");
            Width = width; Height = height; FluentTheme.Apply(this, false, false); UpdateLayout();
            Navigate("wallets");
            if (view.Key.Text.Length != 0 || view.Export.IsEnabled || view.Reveal.IsEnabled) throw new InvalidOperationException("Navigation retained an unlocked key.");
            var file = Selected!; ShowUnlockedPrivateKey(file, "SYNTHETIC-UI-ONLY-NOT-A-FINANCIAL-KEY", "evm_hex_32"); UpdateLayout();
            var cancelled = Descendants(PageHost).OfType<PrivateKeyView>().Single(); CancelOperation();
            if (cancelled.Key.Text.Length != 0 || cancelled.Export.IsEnabled) throw new InvalidOperationException("Security cancellation retained an unlocked key.");
            Navigate("wallets");
        }
        finally { ClearSecrets(); privateExportTestFrames = null; privateKeyExportTestPath = null; if (File.Exists(output)) File.Delete(output); }
    }
}
