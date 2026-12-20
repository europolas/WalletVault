using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace WalletVault;

public partial class MainWindow
{
    private async Task RunMinimumWindowChecks()
    {
        if (!testing || !Environment.GetCommandLineArgs().Contains("--ui-fixture"))
            throw new InvalidOperationException();
        var dir = AppContext.BaseDirectory;
        async Task Layout()
        {
            await Task.Delay(90);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ApplicationIdle);
        }
        try
        {
            var root = (FrameworkElement)Content;
            Height = MinHeight;
            var files = records.Values.ToDictionary(x => Network(x), x => x.DeepClone().AsObject());
            records.Clear();
            verified.Clear();
            masterPasswordConfigured = paired = tpmShortCompiled = tpmShortEnabled = true;
            nativeTpm = new(true, 0, 1);
            lastArchiveAt = DateTimeOffset.UtcNow.AddHours(-2);
            lastArchiveCheckAt = DateTimeOffset.UtcNow.AddMinutes(-85);
            FluentTheme.SetBackgroundOptions(true, true, false);
            var people = new List<SavedRecipient>();
            var sample = new List<HistoryRow>();
            var rand = new Random(703);
            int i = 0;
            void Add(string group, string label, string network, string symbol, string balance, decimal rate, string who, string transfer)
            {
                string Address()
                {
                    string chars = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";
                    var (start, count) = network switch
                    {
                        "bitcoin" => ("bc1q", 38),
                        "solana" => ("", 44),
                        "tron" => ("T", 33),
                        "monero" => ("4", 94),
                        _ => ("0x", 40)
                    };
                    if (start == "0x")
                        chars = "abcdef0123456789";
                    if (start == "bc1q")
                        chars = "023456789acdefghjklmnpqrstuvwxyz";
                    return start + new string(Enumerable.Range(0, count).Select(_ => chars[rand.Next(chars.Length)]).ToArray());
                }
                var item = files[network].DeepClone().AsObject();
                string id = Guid.NewGuid().ToString();
                Header(item)["vault_id"] = id;
                Header(item)["metadata"]!["name"] = group;
                var r = Record(item);
                r["asset"] = TokenAssets.ForNetwork(network).First(t => t.Symbol == symbol).Json();
                r["label"] = label;
                r["address"] = Address();
                var asset = AssetOf(item);
                records[id] = item;
                verified.Add(id);
                prices.SeedForUiChecks(asset, rate, rate * .92m);
                balances[id] = balance + " " + symbol;
                balanceTimes[id] = DateTimeOffset.UtcNow;
                people.Add(new SavedRecipient(Guid.NewGuid(), who, asset, Address()));
                long time = 1797496550 - 6541 * i;
                var cents = PriceQuotes.ToCents(ExactUnits(transfer, asset.Decimals)!.Value, asset.Decimals, rate);
                sample.Add(new HistoryRow(id + ":demo", Address(), group, label, symbol, NetworkLabel(network), i % 3 == 0 ? "Sent" : "Received", transfer, PriceQuotes.Money(cents, "USD"), "Confirmed", FluentTheme.FormatTimestamp(time), Text(r["address"]), "", time, AssetIcons.Image(symbol, 32).Source, cents, "Recorded at transfer", null, 12, true));
                i++;
            }
            Add("Personal", "Everyday", "ethereum", "ETH", "1.8425", 2842m, "Ada Brooks", "0.125");
            Add("Studio", "Invoices", "base", "USDC", "1240.50", 1m, "Aster Studio", "320.00");
            Add("Personal", "Savings", "bitcoin", "BTC", "0.08142", 76210m, "Atlas Travel", "0.0042");
            Add("Studio", "Projects", "solana", "SOL", "32.65", 146m, "Cedar Labs", "2.75");
            Add("Reserve", "Long term", "monero", "XMR", "6.15", 216m, "Dana Park", "0.32");
            Add("Personal", "Travel", "tron", "TRX", "875.25", .21m, "East Bank", "85.50");
            Add("Studio", "Operating", "arbitrum", "ETH", "0.623", 2842m, "Finn Cole", "0.081");
            Add("Reserve", "Stable", "ethereum", "USDC", "2450.00", 1m, "Forma Design", "450.00");
            Add("Personal", "Payments", "solana", "USDC", "380.40", 1m, "Harbor Books", "32.40");
            Add("Studio", "Fees", "tron", "USDT", "940.25", 1m, "Iris Chen", "125.5");
            Add("Reserve", "Cold wallet", "bitcoin", "BTC", "0.0468", 76210m, "Kai Santos", "0.0085");
            Add("Personal", "Daily", "base", "ETH", "0.32", 2842m, "Luca Moore", "0.035");
            Add("Studio", "Payroll", "arbitrum", "USDC", "1835.50", 1m, "Northwind", "250.00");
            providers = records.Values.Select(Network).Distinct().ToDictionary(x => x, x => new ProviderConnection { ProviderId = "custom", Endpoint = "http://127.0.0.1:1" });
            foreach (var network in providers.Keys)
                publicReadStatus[network] = (97, DateTimeOffset.UtcNow, true);
            core.ExecuteForSmokeTest = (request, _, _, _) => Task.FromResult(request.GetValueOrDefault("action")?.ToString() == "list_recipients" ? JsonSerializer.SerializeToNode(new RecipientBook(1, 1, people.ToArray()), RecipientJson)!.AsObject() : new JsonObject());
            storageTimer.Stop();
            offlineCreationAvailable = true;
            var handle = new WindowInteropHelper(this).Handle;
            SizingWindowRect(handle, out var bounds);
            int dpi = int.Parse(Environment.GetEnvironmentVariable("QA_DPI")!);
            double scale = dpi / 96d;
            string theme = Environment.GetEnvironmentVariable("QA_THEME")!;
            if (theme is not ("light" or "dark") || dpi is not (96 or 120 or 144 or 168 or 192))
                throw new InvalidOperationException("Unsupported QA theme or DPI.");
            string folder = Path.Combine(dir, "minimum", theme + "-" + dpi);
            Directory.CreateDirectory(folder);
            void Log(string text) => File.AppendAllText(Path.Combine(folder, "log.txt"), text + "\n");
            void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            bounds.Right = bounds.Left + (int)(960 * scale);
            bounds.Bottom = bounds.Top + (int)(604 * scale);
            SendDpiChange(handle, 0x02E0, (IntPtr)(dpi | dpi << 16), ref bounds);
            FluentTheme.SetMode(this, theme, false);
            await Layout();
            async Task Fit()
            {
                await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ApplicationIdle);
                UpdateWindowMinimum();
                if (!SetQaWindowBounds(handle, IntPtr.Zero, bounds.Left, bounds.Top, (int)Math.Round(MinWidth * scale), (int)Math.Round(MinHeight * scale), 0x0014))
                    throw new Exception("size");
                await Layout();
                if (Math.Abs(VisualTreeHelper.GetDpi(root).PixelsPerInchX - dpi) > .01)
                    throw new Exception("wrong DPI");
            }
            async Task Page(string name)
            {
                Navigate(name);
                await navigationTask;
                await Fit();
            }
            Rect Area(FrameworkElement e) => e.TransformToAncestor(root).TransformBounds(new Rect(e.RenderSize));
            async Task Shot(string name, bool tall = false)
            {
                if (!tall) await Fit();
                else
                {
                    // The QA desktop may be shorter than the simulated high-DPI monitor.
                    MinHeight += 240;
                    Height = MinHeight;
                    if (!SetQaWindowBounds(handle, IntPtr.Zero, bounds.Left, bounds.Top, (int)Math.Round(MinWidth * scale),
                        (int)Math.Round(MinHeight * scale), 0x0014)) throw new Exception("size");
                    await Layout();
                }
                var all = Descendants(root).OfType<FrameworkElement>().Where(x => x.IsVisible && x.ActualHeight > 0 && x.ActualWidth > 0).ToList();
                string steps = "";
                if (ContentHost.Content is WizardFlowPage w)
                {
                    CheckWizardStepLabels(w);
                    if (w.PhoneCard.IsVisible && (!Equals(w.Refresh.Content, "Refresh") ||
                        Descendants(w.PhoneCard).OfType<TextBlock>().Any(x => x.IsVisible && x.Text == "Connected phone")))
                        throw new InvalidOperationException("Unexpected USB toolbar label or icon.");
                    steps = "OK";
                }
                var size = new
                {
                    dpi,
                    theme,
                    name,
                    page,
                    steps,
                    width = root.ActualWidth,
                    height = root.ActualHeight,
                    MinWidth,
                    MinHeight,
                    ActualWidth,
                    ActualHeight,
                    scroll = all.OfType<ScrollViewer>().Where(s => s.ScrollableHeight > .01 || s.ScrollableWidth > .01).Select(s => new { s.Name, s.ScrollableHeight, s.ScrollableWidth, s.ViewportHeight, s.ActualWidth, v = s.ComputedVerticalScrollBarVisibility.ToString() }),
                    data = all.Where(e => e is PixelQrImage or TextBlock or ButtonBase or TextBox or ComboBox or PasswordBox or Expander or DataGrid or ScrollViewer || e is Border b && b.CornerRadius.TopLeft >= 5).Select(e =>
                    {
                        var a = Area(e);
                        var t = e as TextBlock;
                        return new
                        {
                            e.Name,
                            k = e.GetType().Name,
                            x = Math.Round(a.X, 2),
                            y = Math.Round(a.Y, 2),
                            w = Math.Round(a.Width, 2),
                            h = Math.Round(a.Height, 2),
                            label = t?.Text ?? AutomationProperties.GetName(e),
                            r = (e as Border)?.CornerRadius.TopLeft,
                            f = t?.FontSize,
                            clip = VisualTreeHelper.GetClip(e) != null,
                            enable = e.IsEnabled
                        };
                    })
                };
                File.WriteAllText(Path.Combine(folder, name + ".json"), JsonSerializer.Serialize(size));
                var target = new RenderTargetBitmap((int)Math.Round(root.ActualWidth * scale), (int)Math.Round(root.ActualHeight * scale), dpi, dpi, PixelFormats.Pbgra32);
                target.Render(root);
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(target));
                using var output = File.Create(Path.Combine(folder, name + ".png"));
                enc.Save(output);
                Log(name);
            }
            bool failed = false;
            async Task Test(string name, Func<Task> act)
            {
                try
                {
                    await act();
                }
                catch (Exception e) { failed = true; Log("FAIL " + name + " " + e.Message + " " + e.StackTrace?.Split('\n').FirstOrDefault()); }
                if (FormDialogOverlay.IsVisible)
                    closeFormDialog?.Invoke();
                if (activityPanel != null)
                    CloseActivityPanel();
            }
            CoreClient.SmokeTestCore fixture = (request, _, _, _) => Task.FromResult(request.GetValueOrDefault("action")?.ToString() switch
            {
                "list_recipients" => JsonSerializer.SerializeToNode(new RecipientBook(1, 1, people.ToArray()), RecipientJson)!.AsObject(),
                "balance" => new JsonObject { ["amount"] = "1.8425" },
                "validate_address" => new JsonObject { ["valid"] = true },
                "address_history" => new JsonObject { ["entries"] = new JsonArray() },
                _ => new JsonObject()
            });
            core.ExecuteForSmokeTest = fixture;
            async Task Scroll(string id, DependencyObject host, bool end)
            {
                var sc = Descendants(host).OfType<ScrollViewer>().FirstOrDefault(s => s.IsVisible && s.ScrollableHeight > .01 && s.ActualWidth > 300);
                if (sc == null)
                {
                    await Shot(id);
                    return;
                }
                Log(id + " start " + sc.VerticalOffset + " extent " + sc.ScrollableHeight);
                if (end)
                    sc.ScrollToEnd();
                else
                    sc.ScrollToTop();
                await Shot(id);
            }
            async Task Save(string name, bool locked)
            {
                await Shot(name);
                await Scroll(name + "-end", root, true);
                Log(name + " nav " + (NavWallets.IsEnabled != locked));
            }
            await Test("lists", async () =>
            {
                await Page("wallets");
                RefreshWalletList();
                await Shot("wallets");
                async Task Inspect(DataGrid table, string id)
                {
                    var row = (DataGridRow)table.ItemContainerGenerator.ContainerFromIndex(0);
                    var button = Descendants(row).OfType<Button>().Single();
                    Click(button);
                    await Shot(id + "-details");
                    Click(button);
                    await Layout();
                    Log(id + " after close " + table.SelectedIndex);
                }
                await Inspect(dashboard!.Records, "wallets");
                await Page("address_book");
                await Shot("book");
                await Inspect(addressBookView!.Contacts, "book");
                await Page("history");
                await ShowHistory((request, _) => Task.FromResult(new JsonObject { ["entries"] = new JsonArray(), ["next"] = "more" }));
                await Layout();
                historyRows!.Clear();
                foreach (var row in sample)
                    historyRows.Add(row);
                refreshHistorySummary?.Invoke();
                await Shot("history");
                await Inspect(transactionView!.Rows, "history");
            });
            await Test("normal", async () =>
            {
                await Page("wallets");
                selectedId = records.First(p => Network(p.Value) == "ethereum").Key;
                await OpenSendCrypto();
                await Shot("transfer");
                var v = sendView!;
                var left = Area(v.SourceCard);
                var right = Area(v.Overview);
                Click(v.OpenBook);
                await Layout();
                v.Contacts.SelectedIndex = 0;
                await Shot("recipient");
                if (left != Area(v.SourceCard) || right != Area(v.Picker))
                    throw new InvalidOperationException("Recipient picker changed card bounds.");
                var rec = (SavedRecipient)v.Contacts.SelectedItem;
                Click(v.UseAddress);
                await sendRecipientTask;
                await Shot("chosen");
                if (v.RecipientAddress.Text != rec.Address || v.Picker.IsVisible || left != Area(v.SourceCard) || right != Area(v.Overview))
                    throw new InvalidOperationException("Saved recipient layout or address changed.");
                Click(v.OpenBook);
                await Layout();
                v.Search.Text = "zzzzzz";
                await Shot("none");
                Click(v.CancelPicker);
                await Layout();
                if (v.RecipientAddress.Text != rec.Address || v.Picker.IsVisible)
                    throw new InvalidOperationException("Cancelled selection changed the recipient.");
            });
            await Test("sender", async () =>
            {
                await Page("address_book");
                await SendToContact(people[2]);
                await Shot("sender");
                var table = Descendants(PageHost).OfType<DataGrid>().Single();
                var caption = Descendants(PageHost).OfType<TextBlock>().Single(t => t.Text.Contains("Last checked:"));
                balanceTimes.Remove(records.First(entry => RecordNameOf(entry.Value) == "Cold wallet").Key);
                table.SelectedIndex = 1;
                await Shot("sender-unchecked");
                if (!caption.Text.Contains("has not been checked"))
                    throw new InvalidOperationException("Missing balance time");
            });
            await Test("new", async () => { await Page("address_book"); ShowRecipientEditor(null); await Layout(); Click(BackButton); await navigationTask; await Layout(); Log("add back " + (ContentHost.Content is AddressBookView)); });
            async Task EscapeToSecurity()
            {
                RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(this)!, 0, Key.Escape)
                    { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                await WaitForWizardCondition(() => !busy);
                await navigationTask;
                await Layout();
                if (page != "phone" || PageTitle.Text != "Security") throw new InvalidOperationException("Escape did not open Security.");
            }
            async Task SelectPhone(WizardFlowPage wizard, string name, bool passwordRequired = false)
            {
                var start = (Button)wizard.PhoneAction.Content;
                var picker = wizard.UsbDevices;
                if (start.IsEnabled || !wizard.Refresh.IsEnabled || !wizard.PhoneHint.IsVisible || wizard.PhoneState.IsVisible ||
                    Area(wizard.PhoneHint).Top < Area(picker).Bottom || Math.Abs(Area(wizard.PhoneHint).Left - Area(picker).Left) > 1)
                    throw new InvalidOperationException("USB initial state: " + name);
                var target = new UsbTarget("Test phone", "synthetic", true);
                picker.SetTargets([target]);
                if (start.IsEnabled) throw new InvalidOperationException("Start before selection");
                picker.SelectedItem = target;
                if (start.IsEnabled == passwordRequired) throw new InvalidOperationException("Start after selection");
                picker.SetTargets([]);
                if (start.IsEnabled) throw new InvalidOperationException("Disconnected phone left Start enabled");
                picker.SetTargets([target]);
                picker.SelectedItem = target;
                await Shot(name);
            }
            await Test("recovery-start", async () =>
            {
                await Page("phone");
                ShowRecoveryPhrase();
                await Shot("phrase-fresh");
                await SelectPhone((WizardFlowPage)PageHost.Content, "phrase-ready");
                await EscapeToSecurity();
            });
            await Test("pin", async () =>
            {
                await Page("phone");
                ShowVerifiedPinChange();
                await Shot("pin-fresh");
                await Scroll("pin-top", root, false);
                var pin = (WizardFlowPage)PageHost.Content;
                var start = (Button)pin.PhoneAction.Content;
                if (pin.PhoneState.IsVisible || !Equals(pin.Refresh.Content,"Refresh") || Area(start).Left <= Area(pin.Refresh).Right ||
                    Math.Abs(Area(start).Top - Area(pin.Refresh).Top) > 1)
                    throw new InvalidOperationException("PIN actions are not aligned.");
                await SelectPhone(pin, "pin-ready");
                var result = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
                core.ExecuteForSmokeTest = (request, optical, secret, token) => Equals(request["action"], "phone_maintenance")
                    ? result.Task : fixture(request, optical, secret, token);
                try
                {
                    Click(start);
                    await Shot("pin-started");
                    if (!start.IsVisible || start.IsEnabled || !Equals(start.Content, "Started"))
                        throw new InvalidOperationException("PIN Start state.");
                }
                finally
                {
                    result.TrySetResult(new());
                    core.ExecuteForSmokeTest = fixture;
                    await Layout();
                }
                if (start.IsEnabled || !Equals(start.Content, "Start")) throw new InvalidOperationException("PIN retry requires device.");
                await EscapeToSecurity();
                await Page("phone");
                ShowVerifiedPinChange();
                await Layout();
                pin = (WizardFlowPage)PageHost.Content;
                core.ExecuteForSmokeTest = async (request, optical, secret, token) =>
                {
                    if (!Equals(request["action"], "phone_maintenance")) return await fixture(request, optical, secret, token);
                    await optical!(new JsonObject { ["purpose"] = "change_pin", ["frames"] = new JsonArray(),
                        ["remaining_ms"] = 60000, ["response_transport"] = "encrypted_usb_file" });
                    return new JsonObject();
                };
                try
                {
                    await SelectPhone(pin, "pin-retry");
                    Click((Button)pin.PhoneAction.Content);
                    await Layout();
                    await Shot("pin-usb");
                    if (!pin.Refresh.IsEnabled || pin.PhoneState.IsVisible || pin.PhoneAction.Content is not Button { IsEnabled: false, Content: "Started" })
                        throw new InvalidOperationException("PIN USB actions.");
                    await EscapeToSecurity();
                }
                finally
                {
                    if (busy) CancelOperation();
                    core.ExecuteForSmokeTest = fixture;
                    await Layout();
                }
            });
            await Test("pairing change", async () =>
            {
                await Page("phone");
                ShowSecurityWorkspace("pairing");
                await Shot("pairing-editor");
                var choice = Descendants(PageHost).OfType<ComboBox>().Single();
                var next = Descendants(PageHost).OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Continue");
                if (PageTitle.Text != "Change phone pairing type" || Math.Abs(choice.ActualWidth * 2 - ((Grid)choice.Parent).ActualWidth) > 2 ||
                    Descendants(PageHost).OfType<Button>().Any(b => AutomationProperties.GetName(b) == "Save"))
                    throw new InvalidOperationException("Pairing editor layout.");
                choice.SelectedIndex = 0;
                var savedRecords = records.ToArray();
                records.Clear();
                var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                core.ExecuteForSmokeTest = async (request, optical, secret, token) =>
                {
                    if (request.ContainsKey("vault_id")) throw new InvalidOperationException("Pairing must not use a wallet.");
                    if (!Equals(request["action"], "check_pairing_type")) return await fixture(request, optical, secret, token);
                    await gate.Task.WaitAsync(token);
                    var reply = await optical!(new JsonObject { ["purpose"] = "check_pairing_type", ["response_expected"] = true,
                        ["frames"] = new JsonArray("WVQR1|synthetic-pairing|" + new string('a', 620)),
                        ["response_characters"] = 12, ["remaining_ms"] = 600000 });
                    if (Text(JsonNode.Parse(reply)?["response"]) != "ABCDEFGHIJKL") throw new InvalidOperationException("Expected all three QR groups.");
                    await secret!(new JsonObject { ["field"] = "password", ["remaining_ms"] = 60000 });
                    return new JsonObject { ["pairing_type_verified"] = true };
                };
                try
                {
                    Click(next);
                    await Shot("pairing-wait");
                    if (next.IsEnabled || !Equals(next.Content, "Please wait...")) throw new InvalidOperationException("Pairing pending state.");
                    gate.SetResult();
                    await Layout();
                    await Shot("pairing-qr");
                    var check = (WizardFlowPage)PageHost.Content;
                    var view = Descendants(check).OfType<PhoneAuthorization>().Single();
                    var scan = Descendants(check).OfType<TextBlock>().Single(x => x.Text == "Scan QR code with your phone");
                    if (Area(scan).Top < Area(check.PageScroll).Top - 1 || Area(view.CloseZoom).Bottom > Area(check.PageScroll).Bottom + 1 ||
                        !view.ZoomQr.IsVisible || view.ZoomQr.ActualWidth < 280 || Area(view.CloseZoom).Right + 6 > Area(view.ZoomQr).Left ||
                        Area((FrameworkElement)check.Steps.Children[1]).Top < Area(check.PageScroll).Bottom - 1)
                        throw new InvalidOperationException("QR scan card does not fit.");
                    if (!Descendants(check).OfType<TextBlock>().Any(x => x.Text == "Change phone pairing type") || check.FinalStep != 2 || check.ActiveStep != 0 || view.ZoomTitle.IsVisible || !scan.IsVisible)
                        throw new InvalidOperationException("Unexpected pairing steps.");
                    double small = view.ZoomQr.ActualWidth;
                    await Shot("pairing-tall", tall:true);
                    if (view.ZoomQr.ActualWidth < small + 100 || Area(view.CloseZoom).Bottom > Area(check.PageScroll).Bottom + 1 ||
                        Area(view.CloseZoom).IntersectsWith(Area(view.ZoomQr)))
                        throw new InvalidOperationException("QR did not grow in a taller window.");
                    await Fit();
                    if (Math.Abs(view.ZoomQr.ActualWidth - small) > 1) throw new InvalidOperationException("QR did not shrink back.");
                    Click(check.Back);
                    await WaitForWizardCondition(() => !busy);
                    await Layout();
                    if (!FluentTheme.UseUsbFiles || !next.IsEnabled) throw new InvalidOperationException("Pairing cancelled.");
                    Click(next);
                    await Layout();
                    view = Descendants(PageHost).OfType<PhoneAuthorization>().Single();
                    Click(view.CloseZoom);
                    await Shot("pairing-response");
                    view.Response.CodeBox.Text = "ABCD EFGH IJKL";
                    Click(view.Submit);
                    await WaitForWizardCondition(() => PageHost.Content is WizardFlowPage { ActiveStep: 2 });
                    await Layout();
                    var passwordStep = (WizardFlowPage)PageHost.Content;
                    if (passwordStep.ActiveStep != 2) throw new InvalidOperationException("PC confirmation is not step three.");
                    await Shot("pairing-password");
                    var (password, confirm) = CheckPcPasswordConfirmation(passwordStep, "synthetic-pairing-test");
                    password.Password = "synthetic-pairing-test";
                    Click(confirm);
                    await WaitForWizardCondition(() => !busy);
                    await Layout();
                    if (FluentTheme.UseUsbFiles || !Equals(next.Content, "Saved")) throw new InvalidOperationException("Pairing not saved.");
                    await EscapeToSecurity();
                }
                finally
                {
                    foreach (var item in savedRecords) records[item.Key] = item.Value;
                    gate.TrySetCanceled();
                    if (busy) CancelOperation();
                    core.ExecuteForSmokeTest = fixture;
                    FluentTheme.SetFileTransport(true, false);
                    await Layout();
                }
            });
            await Test("USB pairing change", async () =>
            {
                FluentTheme.SetFileTransport(false, false);
                await Page("phone");
                ShowSecurityWorkspace("pairing");
                await Layout();
                Descendants(PageHost).OfType<ComboBox>().Single().SelectedIndex = 1;
                var next = Descendants(PageHost).OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Continue");
                string folder = Path.Combine(CoreClient.DataRoot, "pairing-" + Guid.NewGuid().ToString("N"), "WalletVault");
                Directory.CreateDirectory(folder);
                var target = new UsbTarget("Synthetic phone", folder, false);
                string waitId = Guid.NewGuid().ToString();
                const string packet = "synthetic-pairing-test";
                string hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(packet)));
                string outgoing = Path.Combine(folder, "WV-" + waitId + ".wvrequest");
                void Waiting(int tick) => File.WriteAllText(Path.Combine(folder, "WalletVault.ready"), JsonSerializer.Serialize(new
                    { protocol = "WalletVault/USBReady/1", wait_id = waitId, state = "waiting", tick }));
                core.ExecuteForSmokeTest = async (request, optical, secret, token) =>
                {
                    if (request.ContainsKey("vault_id")) throw new InvalidOperationException("Pairing must not use a wallet.");
                    if (!Equals(request["action"], "check_pairing_type")) return await fixture(request, optical, secret, token);
                    await optical!(new JsonObject { ["purpose"] = "check_pairing_type", ["frames"] = new JsonArray(),
                        ["response_transport"] = "encrypted_usb_file", ["request_file"] = packet, ["request_hash"] = hash, ["remaining_ms"] = 60000 });
                    throw new InvalidOperationException("USB check completed without a reply.");
                };
                try
                {
                    approvalTargetForTest = null;
                    Click(next);
                    await WaitForWizardCondition(() => PageHost.Content is WizardFlowPage);
                    await Shot("pairing-usb");
                    var check = (WizardFlowPage)PageHost.Content;
                    var start = (Button)check.PhoneAction.Content;
                    if (!check.PhoneHint.IsVisible || check.PhoneState.IsVisible || start.IsEnabled || !check.Refresh.IsEnabled)
                        throw new InvalidOperationException("USB pairing must require a selected device.");
                    approvalTargetForTest = target;
                    Click(check.Refresh);
                    if (start.IsEnabled || check.UsbDevices.SelectedIndex != -1) throw new InvalidOperationException("USB phone auto-selected.");
                    check.UsbDevices.SelectedIndex = 0;
                    if (!start.IsEnabled) throw new InvalidOperationException("USB pairing Start disabled.");
                    approvalTargetForTest = null;
                    Click(check.Refresh);
                    if (start.IsEnabled || check.UsbDevices.SelectedIndex != -1) throw new InvalidOperationException("Stale USB selection.");
                    Waiting(1);
                    approvalTargetForTest = target;
                    Click(check.Refresh);
                    check.UsbDevices.SelectedIndex = 0;
                    await Shot("pairing-usb-ready");
                    if (!start.IsEnabled || File.Exists(outgoing)) throw new InvalidOperationException("USB pairing started before Start.");
                    Click(start);
                    await Shot("pairing-usb-started");
                    if (start.IsEnabled || check.Refresh.IsEnabled || check.UsbDevices.IsEnabled || !Equals(start.Content, "Started"))
                        throw new InvalidOperationException("USB pairing controls not locked.");
                    Waiting(2);
                    await WaitForWizardCondition(() => File.Exists(outgoing));
                    Click(check.Back);
                    await WaitForWizardCondition(() => !busy);
                    await Layout();
                    if (FluentTheme.UseUsbFiles || !next.IsEnabled) throw new InvalidOperationException("Cancelled USB change persisted.");
                    await EscapeToSecurity();
                }
                finally
                {
                    approvalTargetForTest = null;
                    if (busy) CancelOperation();
                    core.ExecuteForSmokeTest = fixture;
                    FluentTheme.SetFileTransport(true, false);
                    await Layout();
                }
            });
            foreach (var name in new[] { "backups", "phone", "starter", "about", "help", "settings", "appearance", "fiat", "connection", "storage", "reset", "providers", "create", "import" })
                await Test(name, async () => { await Page(name); await Shot(name); });
            foreach (var name in new[] { "pairing", "password", "lock", "pin", "phrase", "replace", "pc-mode", "pc-maximum-delay", "pc-factors", "pc-recovery", "pc-payments" })
                await Test(name, async () => { await Page("phone"); ShowSecurityWorkspace(name); await Shot("security-" + name); });
            await Test("storage", async () =>
            {
                await Page("phone");
                var task = ShowProfileStorageDialog();
                await Shot("local");
                var pc = Descendants(FormDialogHost).OfType<RadioButton>().Single(b => AutomationProperties.GetName(b) == "This PC (Local)");
                var sftp = Descendants(FormDialogHost).OfType<RadioButton>().Single(b => AutomationProperties.GetName(b) == "SFTP server");
                CheckStorageChoice(sftp, pc);
                await Shot("sftp");
                await Scroll("server-end", FormDialogHost, true);
                var disclosure = Descendants(FormDialogHost).OfType<Expander>().Single(x =>
                    AutomationProperties.GetName(x) == "Server setup & local backup");
                var surface = Descendants(disclosure).OfType<Border>().Single(x => x.Name == "HeaderSurface");
                if (surface.CornerRadius != new CornerRadius(7) || disclosure.Parent is not Border { CornerRadius.TopLeft: 8 })
                    throw new InvalidOperationException("Profile Location disclosure corners.");
                disclosure.IsExpanded = true;
                await Layout();
                if (surface.CornerRadius != new CornerRadius(7, 7, 0, 0))
                    throw new InvalidOperationException("Expanded disclosure corners.");
                disclosure.IsExpanded = false;
                CheckStorageChoice(pc, sftp);
                await Layout();
                Log("storage return " + pc.IsChecked);
                closeFormDialog!.Invoke();
                await task;
            });
            foreach (var name in new[] { "Status", "Activity", "Log" })
                await Test(name, async () => { await Page("wallets"); ShowActivityPanel(name); await Shot(name); CloseActivityPanel(); });
            await Test("donate", async () => { await Page("about"); var modal = ShowDonation(CreateDonationDialog()); await Shot("donate"); await Scroll("donate-end", FormDialogOverlay, true); closeFormDialog!.Invoke(); await modal; });

            await Test("rebind", async () =>
            {
                await Page("phone");
                ShowRebindTpmEditor(true);
                await Shot("rebind");
                var flow = (WizardFlowPage)PageHost.Content;
                var start = (Button)flow.PhoneAction.Content;
                if (flow.PhoneState.IsVisible || start.IsEnabled || AutomationProperties.GetName(start) != "Start" ||
                    Area(start).Left <= Area(flow.Refresh).Right || Math.Abs(Area(start).Top - Area(flow.Refresh).Top) > 1)
                    throw new InvalidOperationException("Replacement actions are not aligned.");
                await SelectPhone(flow,"rebind-selected",passwordRequired:true);
                Descendants(flow).OfType<PasswordBox>().Single().Password = "synthetic";
                flow.UsbDevices.SelectedItem = null;
                if (start.IsEnabled) throw new InvalidOperationException("Password alone enabled Start.");
                flow.UsbDevices.SelectedIndex = 0;
                await Shot("rebind-ready");
                var result = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
                core.ExecuteForSmokeTest = (request, optical, secret, token) => Equals(request["action"], "rebind_tpm_records")
                    ? result.Task : fixture(request, optical, secret, token);
                try
                {
                    if (!start.IsEnabled) throw new InvalidOperationException("Replacement Start disabled.");
                    Click(start);
                    await Shot("rebind-started");
                    if (!start.IsVisible || start.IsEnabled || !Equals(start.Content, "Started"))
                        throw new InvalidOperationException("Replacement Start state.");
                }
                finally
                {
                    result.TrySetCanceled();
                    core.ExecuteForSmokeTest = fixture;
                    await WaitForWizardCondition(() => !busy);
                    await Layout();
                }
            });
            await Test("backup", async () =>
            {
                await Page("backups");
                ShowPortableBackupForm();
                await Layout();
                var flow = (WizardFlowPage)PageHost.Content;
                var destination = Descendants(flow).OfType<ComboBox>().Single(b => b.Items.Contains("Local file"));
                foreach (var index in new[] { 1, 2, 0 })
                {
                    destination.SelectedIndex = index;
                    await Layout();
                    if (flow.FinalStep != (index == 0 ? 1 : 2))
                        throw new InvalidOperationException("Backup step count");
                    flow.PageScroll.ScrollToTop();
                    var slug = index == 0 ? "backup" : index == 1 ? "backup-server" : "backup-both";
                    await Shot(slug);
                    if (index != 0)
                    {
                        var instructions = Descendants(flow).OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Server setup instructions");
                        instructions.BringIntoView();
                        await Shot(slug + "-ssh");
                    }
                    await Scroll(slug + "-end", PageHost, true);
                }
            });
            await Test("solana", async () => { await Page("wallets"); await CheckOnlinePaymentWizard(Save); });
            await Test("tron", async () => { await Page("wallets"); await CheckOnlinePaymentWizard(Save, "tron"); Log("TRX OK"); });
            core.ExecuteForSmokeTest = (request, _, _, _) => Task.FromResult(new JsonObject());
            await Test("compact", async () =>
            {
                await Page("wallets");
                operation = new CancellationTokenSource();
                SetNavigationEnabled(false);
                var task = ShowQr(new JsonObject { ["purpose"] = "verify", ["response_expected"] = true, ["frames"] = new JsonArray("WVQ4:" + Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes("WVQ4" + new string('A', 2000)))), ["response_characters"] = 12, ["remaining_ms"] = 600000 });
                if (task.IsFaulted)
                    await task;
                await Shot("scan");
                await Scroll("scan-top", root, false);
                await Scroll("scan-end", root, true);
                var a = Descendants(PageHost).OfType<PhoneAuthorization>().Single();
                Click(a.CloseZoom);
                await Shot("enter-code");
                await Scroll("code-top", root, false);
                operation.Cancel();
                try
                {
                    await task;
                }
                catch (OperationCanceledException) { }
                operation.Dispose();
                operation = null;
                SetNavigationEnabled(true);
            });

            await Test("xmr", async () => { await Page("wallets"); selectedId = records.First(p => Network(p.Value) == "monero").Key; ShowMoneroAddress(); await Shot("xmr-address"); });
            await Test("scan-xmr", async () =>
            {
                await Page("wallets");
                var file = records.First(p => Network(p.Value) == "monero");
                long checkpoint = 0;
                async Task<JsonObject> Read(CancellationToken token, Action<JsonObject> progress)
                {
                    checkpoint += 128;
                    progress(new()
                    {
                        ["event"] = "monero_scan_progress",
                        ["phase"] = "saved",
                        ["saved_height"] = checkpoint,
                        ["scan_height"] = checkpoint,
                        ["chain_height"] = 10000L,
                        ["downloaded_bytes"] = 1024L * 1024
                    });
                    await Task.Delay(Timeout.Infinite, token);
                    throw new InvalidOperationException();
                }
                var scan = ShowMoneroScan(file.Value, file.Key, new ProviderConnection(), Read);
                await Shot("xmr-scan");
                Click(Descendants(ContentHost).OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Stop scan"));
                await scan.WaitAsync(TimeSpan.FromSeconds(4));
                await Shot("xmr-stop");
                var resume = Descendants(ContentHost).OfType<Button>().Single(b => Equals(b.Content, "Resume"));
                if (!resume.IsEnabled || Descendants(ContentHost).OfType<Button>().Any(b => AutomationProperties.GetName(b) == "Back to wallets"))
                    throw new InvalidOperationException("Unexpected paused scan actions.");
                Click(resume);
                await WaitForWizardCondition(() => balances.GetValueOrDefault(file.Key) == "Scanning 256/10000");
                await Shot("xmr-resume");
                Click(Descendants(ContentHost).OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Stop scan"));
                await balanceJobs[file.Key].Task.WaitAsync(TimeSpan.FromSeconds(4));
            });
            await Test("retry", async () => { await CheckPaymentUsbRetry(Save); Log("retry OK"); });
            await Test("restore", async () => { await CheckRecoveryPhraseRetry(Save); Log("restore OK"); });
            await Test("empty", async () =>
            {
                await Page("wallets");
                records.Clear();
                paired = standardProtection = masterPasswordConfigured = false;
                RefreshWalletList();
                ShowProtectionChoice();
                await Shot("first");
                ShowExistingSftpProfile();
                await Shot("existing-setup");
                Descendants(PageHost).OfType<Expander>().Single(e => e.Header as string == "Advanced").IsExpanded = true;
                await Layout();
                await Scroll("existing-end", root, true);
                ShowRestoreExistingProfile();
                await Shot("restore-choice");
                RestorePortableBackupFromServer();
                await Shot("restore-sftp");
                await Scroll("restore-end", root, true);
                await Page("phone");
                ShowPcProtectionEditor("setup");
                await Shot("pc-setup");
                var limits = Descendants(PageHost).OfType<UniformGrid>().Single(grid => grid.Columns == 3 &&
                    grid.Children.Count == StandardLimits.Length);
                foreach (var cell in limits.Children.OfType<StackPanel>())
                {
                    var input = cell.Children.OfType<TextBox>().Single();
                    if (Math.Abs(input.ActualWidth - cell.ActualWidth) > 1 ||
                        Math.Abs(cell.Margin.Right - VerticalBlockPanel.Gap) > 1)
                        throw new InvalidOperationException("A daily limit does not fit its wizard column.");
                }
                await Scroll("pc-end", root, true);
            });
            Log("DONE");
            Application.Current.Shutdown(failed ? 1 : 0);
        }
        catch (Exception e) { File.WriteAllText(Path.Combine(dir, "error-audit.txt"), e.ToString()); Application.Current.Shutdown(1); }
    }
}
