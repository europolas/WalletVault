using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace WalletVault;

public partial class MainWindow
{
    private bool previewRunning;

    // Only reached from the explicit isolated UI fixture after the smoke-test
    // core has replaced all service calls. No wallet files or settings are reused.
    private async Task PreviewAddressProtection(string bitcoin, string ethereum, Func<Task> layout, Action<string> log)
    {
        if (!IsMonitorFixture || !Monitoring || core.RemoteRequired)
            throw new InvalidOperationException("Isolated preview unavailable.");

        Title = "WalletVault · Synthetic preview   |   F2 Wallets   ·   F3 Address protection   ·   F4 Theme";
        previewRunning = true;
        var other=records[ethereum].DeepClone().AsObject();
        var id2=Guid.NewGuid().ToString();
        Header(other)["vault_id"]=id2;
        Record(other)["label"]="Savings";
        Record(other)["address"]="0xDEMO000000000000000000000000000000000023";
        records[id2]=other;
        verified.Add(id2);
        balances[id2]="9.5 ETH";
        FluentTheme.SetBackgroundOptions(false, false, false);
        var cold = records.First(p => Network(p.Value) == "bitcoin" && p.Key != bitcoin);
        MonitorSigned(cold.Key, new string('d', 64), "Signed locally");
        int calls = 0;
        core.ExecuteForSmokeTest = async (request, _, _, token) =>
        {
            if (request.GetValueOrDefault("action")?.ToString() != "address_history" ||
                request.GetValueOrDefault("check_signer") is not true ||
                request.GetValueOrDefault("vault_id") is not string id ||
                !records.TryGetValue(id, out var file))
                throw new InvalidOperationException("Unavailable in this preview.");
            calls++;
            string network = Network(file);
            if (network == "tron") return new JsonObject();
            if (network == "bitcoin") await Task.Delay(TimeSpan.FromSeconds(8), token);
            return new JsonObject
            {
                ["entries"] = new JsonArray(), ["next"] = null, ["mainnet_verified"] = true,
                ["address"] = Text(Record(file)["address"]), ["network"] = network,
                ["scope"] = network == "bitcoin" ? "Synthetic Bitcoin page" : "Synthetic history · last 20 blocks"
            };
        };

        // Restrict the walkthrough to the wallet table and protection pages.
        // In particular, never route to a live provider editor, import or send.
        NavigationPane.IsEnabled = false;
        FooterArea.IsEnabled = false;

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.F2) { e.Handled = true; Navigate("wallets"); }
            if (e.Key == Key.F3) { e.Handled = true; OpenPreviewOverview(); }
            if (e.Key == Key.F4 && Keyboard.Modifiers == ModifierKeys.None)
            {
                e.Handled = true;
                FluentTheme.SetMode(this, FluentTheme.Dark ? "light" : "dark", false);
            }
        };
        void LimitControls()
        {
            if (ContentHost.Content is WalletDashboard view)
            {
                view.CreateKey.IsEnabled = view.AddKeys.IsEnabled = view.VerifyAll.IsEnabled = false;
                view.RefreshTotals.IsEnabled = view.ColumnSettings.IsEnabled = false;
                view.RecordActions.IsEnabled = view.CopyAddress.IsEnabled = false;
            }
            foreach (var control in PageTitleRow.Children.OfType<Button>())
                if (AutomationProperties.GetName(control) == "Transactions") control.IsEnabled = false;
            if (PageTitle.Text == Ui.Get("Ui_ServicePages_078"))
                foreach (var button in Descendants(ContentHost).OfType<Button>())
                    if (AutomationProperties.GetName(button) == Ui.Get("Ui_ServicePages_081")) button.IsEnabled = false;
        }
        ContentHost.LayoutUpdated += (_, _) => LimitControls();
        void OpenPreviewOverview()
        {
            Navigate("wallets");
            ShowAddressProtection();
        }
        await layout();
        LimitControls();
        log("PREVIEW READY");
        if (!Environment.GetCommandLineArgs().Contains("--ui-preview-check")) return;
        async Task Press(string text)
        {
            await layout();
            var b = Descendants(PageHeading).Concat(Descendants(ContentHost)).OfType<Button>()
                .First(x => x.IsVisible && x.IsEnabled && AutomationProperties.GetName(x) == text);
            b.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await layout();
        }
        void Verify(bool ok, string description)
        {
            if (!ok) throw new InvalidOperationException(description);
            log("PASS " + description);
        }
        Verify(!NavigationPane.IsEnabled && !FooterArea.IsEnabled && !dashboard!.CreateKey.IsEnabled &&
            !dashboard.RecordActions.IsEnabled && !dashboard.CopyAddress.IsEnabled, "Restricted preview");
        OpenPreviewOverview();
        await Press("Settings");
        Descendants(ContentHost).OfType<CheckBox>().Single(c => Equals(c.Content,"Allow additional history checks")).IsChecked = true;
        await Press("Save settings");
        Verify(monitor.AllowChecks && !monitorWriteFailed && calls == 0, "Enable mock checks");
        ShowKeyProtection(ethereum, OpenPreviewOverview);
        await Press("Check history");
        await Press("Check now");
        Verify(calls == 1 && Observations(records[ethereum]).Checks["ethereum"].Range.StartsWith("Synthetic"), "Ethereum mock success");
        ShowKeyProtection(records.First(p => Network(p.Value) == "tron").Key, OpenPreviewOverview);
        await Press("Check history");
        await Press("Check now");
        Verify(calls == 2 && Descendants(ContentHost).OfType<TextBlock>().Any(t => t.Text.StartsWith("History unavailable.")), "TRON mock error");
        ShowKeyProtection(bitcoin, OpenPreviewOverview);
        await Press("Check history");
        await Press("Check now");
        await Press("Cancel");
        Verify(calls == 3 && Descendants(ContentHost).OfType<TextBlock>().Any(t => t.Text == "Check cancelled."), "Bitcoin mock cancellation");
        Verify(VisibilityOf(cold.Value).Label == "Publication unknown", "Offline signature example");
        log("DONE");
        Application.Current.Shutdown(0);
    }
}
