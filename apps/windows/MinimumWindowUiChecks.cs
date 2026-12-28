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
            // An interactive walkthrough belongs to the current monitor. Only
            // the screenshot matrix may force a test DPI and minimum size.
            var args = Environment.GetCommandLineArgs();
            bool preview = args.Contains("--ui-qa-protection") && args.Contains("--ui-protection-preview");
            if (!preview) Height = MinHeight;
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
            KeyValuePair<string,JsonObject> Add(string group, string label, string network, string symbol, string balance, decimal rate, string who, string transfer)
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
                return new(id,item);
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
            int dpi = preview ? (int)Math.Round(VisualTreeHelper.GetDpi(root).PixelsPerInchX)
                : int.Parse(Environment.GetEnvironmentVariable("QA_DPI")!);
            double scale = dpi / 96d;
            string theme = Environment.GetEnvironmentVariable("QA_THEME")!;
            if (theme is not ("light" or "dark") || (!preview && dpi is not (96 or 120 or 144 or 168 or 192)))
                throw new InvalidOperationException("Unsupported QA theme or DPI.");
            string folder = Path.Combine(dir, "minimum", theme + "-" + dpi);
            Directory.CreateDirectory(folder);
            void Log(string text) => File.AppendAllText(Path.Combine(folder, "log.txt"), text + "\n");
            void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (!preview)
            {
                bounds.Right = bounds.Left + (int)(960 * scale);
                bounds.Bottom = bounds.Top + (int)(604 * scale);
                SendDpiChange(handle, 0x02E0, (IntPtr)(dpi | dpi << 16), ref bounds);
            }
            FluentTheme.SetMode(this, theme, false);
            await Layout();
            async Task Fit()
            {
                await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ApplicationIdle);
                UpdateWindowMinimum();
                if (preview) return;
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
            async Task Shot(string name, bool tall = false, bool keepSize = false)
            {
                if (keepSize) await Layout();
                else if (!tall) await Fit();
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
                    if (w.StepCard.IsVisible) CheckWizardStepLabels(w);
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
            if (args.Contains("--ui-qa-sequence"))
            {
                await Page("phone");
                paired = false;
                setupWizardActive = true;
                SetNavigationEnabled(false);
                var fixturePath = Path.Combine(dir, "setup-unified-fixture.public.json");
                var setup = JsonNode.Parse(File.ReadAllText(fixturePath))!;
                var request = setup["event"]!.AsObject();
                request["qr_enrollment"] = true;
                request["file_comparison_required"] = true;
                request["remaining_ms"] = 530000;
                using var lifetime = new CancellationTokenSource();
                operation = lifetime;
                var pending = ShowQr(request);
                await Layout();
                if (pending.IsCompleted) throw new InvalidOperationException("No QR sequence", pending.Exception);
                var flow = (WizardFlowPage)PageHost.Content;
                var approval = (PhoneAuthorization)flow.GetStepContent(1)!;
                int count = request["frames"]!.AsArray().Count;
                if (count < 5) throw new InvalidOperationException("Use a multipart synthetic pairing request.");
                async Task Resize(int height)
                {
                    if (!SetQaWindowBounds(handle, IntPtr.Zero, bounds.Left, bounds.Top, (int)Math.Round(960 * scale),
                        (int)Math.Round(height * scale), 0x0014)) throw new InvalidOperationException("Resize failed");
                    await Layout();
                    await Layout();
                }
                async Task CheckSlide(string name, bool big, int n)
                {
                    await Layout();
                    var image = Area(approval.Qr);
                    var zone = Area(flow.PageScroll);
                    var buttons = new[] { approval.Previous, approval.PauseQr, approval.Next, approval.RestartQr };
                    if (!approval.Qr.IsVisible || image.Width < 135 || Math.Abs(image.Width - image.Height) > 1 ||
                        n > 0 && approval.FrameCaption.Text != $"QR {n} of {count}" ||
                        Rect.Intersect(Area(approval.FrameCaption), image).Width > 1 ||
                        Area(approval.PauseQr).Bottom > zone.Bottom + 1 || image.Top < zone.Top - 1 ||
                        !big && (!approval.ImportResponse.IsVisible || Area(approval.ImportResponse).Bottom > zone.Bottom + 1))
                        throw new InvalidOperationException("QR layout failed: " + name + " " + image + " " + zone + " " + Area(approval.PauseQr));
                    for (int j = 1; j < buttons.Length; j++)
                        if (Math.Abs(Area(buttons[j]).Left - Area(buttons[j-1]).Right - 12) > 1)
                            throw new InvalidOperationException("QR control spacing.");
                    await Shot(name, keepSize: true);
                }
                await Resize(856);
                Click(approval.RestartQr);
                for (int j = 1; j < 5; j++) Click(approval.Next);
                await CheckSlide("pair-phone", false, 5);
                double pauseWidth = approval.PauseQr.ActualWidth;
                Click(approval.PauseQr);
                await CheckSlide("pair-phone-paused", false, 5);
                if (Math.Abs(pauseWidth - approval.PauseQr.ActualWidth) > 0.1)
                    throw new InvalidOperationException("Playback button moved while paused.");
                double side = approval.Qr.ActualWidth;
                Click(approval.QrButton);
                await CheckSlide("pair-phone-enlarged", true, 5);
                if (approval.Qr.ActualWidth <= side || !approval.CloseEnlargedQr()) throw new InvalidOperationException("Enlarge");
                Click(approval.Previous);
                Click(approval.Next);
                if (approval.FrameCaption.Text != $"QR 5 of {count}") throw new InvalidOperationException("Manual step");
                if (dpi == 96 && theme == "light")
                {
                    var before = flow.WizardHeader.Countdown.Text;
                    await Task.Delay(3200);
                    if (approval.FrameCaption.Text != $"QR 5 of {count}" || before == flow.WizardHeader.Countdown.Text)
                        throw new InvalidOperationException("Pause must only stop playback.");
                    Click(approval.PauseQr);
                    var until = System.Diagnostics.Stopwatch.StartNew();
                    while (approval.FrameCaption.Text == $"QR 5 of {count}" && until.ElapsedMilliseconds < 8000) await Layout();
                    if (approval.FrameCaption.Text == $"QR 5 of {count}") throw new InvalidOperationException("Play");
                    Click(approval.RestartQr);
                    Click(approval.PauseQr);
                    Click(approval.Previous);
                    if (approval.FrameCaption.Text != $"QR {count} of {count}") throw new InvalidOperationException("Wrap");
                    for (int j = 0; j < count; j++)
                    {
                        Click(approval.Next);
                        await Layout();
                        var r = Area(approval.Qr);
                        var frame = new RenderTargetBitmap((int)r.Width, (int)r.Height, 96, 96, PixelFormats.Pbgra32);
                        var visual = new DrawingVisual();
                        using (var dc = visual.RenderOpen())
                            dc.DrawRectangle(new VisualBrush(approval.Qr), null, new Rect(0, 0, r.Width, r.Height));
                        frame.Render(visual);
                        var encoder = new PngBitmapEncoder();
                        encoder.Frames.Add(BitmapFrame.Create(frame));
                        using var output = File.Create(Path.Combine(folder, $"frame-{j}.png"));
                        encoder.Save(output);
                    }
                }
                Click(approval.RestartQr);
                Click(approval.PauseQr);
                for (int j = 1; j < 5; j++) Click(approval.Next);
                await Resize(604);
                await CheckSlide("pair-phone-compact", false, 5);
                Click(approval.QrButton);
                await CheckSlide("pair-phone-compact-enlarged", true, 5);
                if (!approval.CloseEnlargedQr()) throw new InvalidOperationException("Restore");
                await Layout();
                var hash = Text(request["request_hash"]);
                var file = System.Text.Encoding.UTF8.GetBytes(Text(setup["response_file"]));
                if (approval.LoadResponseFile(file, new string('0',64)) || approval.Submit.IsEnabled ||
                    !approval.LoadResponseFile(file, hash)) throw new InvalidOperationException("Response matching");
                approval.ShowSetupComparison();
                await Layout();
                if (pending.IsCompleted || !approval.Submit.IsEnabled || !approval.FileCode.IsVisible ||
                    approval.FileCompared.IsChecked == true) throw new InvalidOperationException("Premature approval");
                await Shot("pair-compare", keepSize: true);
                Click(approval.Submit);
                if (JsonNode.Parse(await pending.WaitAsync(TimeSpan.FromSeconds(5)))!["file_compared"]?.GetValue<bool>() != true)
                    throw new InvalidOperationException("File comparison missing");
                Log("DONE");
                Application.Current.Shutdown(0);
                return;
            }
            if(Environment.GetCommandLineArgs().Contains("--ui-qa-protection"))
            {
                async Task Choose(string name)
                {
                    await Layout();
                    var button=Descendants(PageHeading).Concat(Descendants(ContentHost)).OfType<Button>().First(b=>b.IsVisible && b.IsEnabled && AutomationProperties.GetName(b)==name);
                    Click(button);
                    await Layout();
                }
                void AssertProtection(bool ok,string name)
                {
                    if(!ok)throw new InvalidOperationException(name);
                    Log("PASS "+name);
                }
                ResetMonitor();
                LoadMonitor();
                Add("Studio","Stable Tether","ethereum","USDT","122.0",1m,"Aster Studio","12.0");
                Add("Studio","Travel Tether","solana","USDT","160.0",1m,"Ada Brooks","3.0");
                AssertProtection(records.Values.Select(file=>(Network(file),AssetOf(file).Symbol)).Distinct().Count()==14,"All fourteen catalog pairs");
                var eth=records.First(pair=>Network(pair.Value)=="ethereum");
                var btc=records.First(pair=>Network(pair.Value)=="bitcoin");
                var tron=records.First(pair=>Network(pair.Value)=="tron");
                var linked=records.First(pair=>Network(pair.Value)=="base" && AssetOf(pair.Value).Symbol=="ETH");
                Record(linked.Value)["address"]=Text(Record(eth.Value)["address"]);
                var sameToken=records.First(pair=>Network(pair.Value)=="ethereum" && AssetOf(pair.Value).Symbol=="USDC");
                Record(sameToken.Value)["address"]=Text(Record(eth.Value)["address"]);
                AssertProtection(!Monitoring && !monitor.Enabled,"Monitoring requires opt-in on a profile without settings");
                monitor.Enabled=true;
                var common=monitor.Get(MonitorId(eth.Value));
                AssertProtection(IsMonitorFixture && Monitoring && !File.Exists(Path.Combine(CoreClient.DataRoot,MonitorFile)),"Old profile opens without a migration write");
                long now=AddressMonitor.Now;
                common.Add(new("Signer verified","ethereum","0x"+new string('a',64),now-300,"Confirmed"));
                common.Add(new("Receipt","ethereum","0x"+new string('b',64),now-120,"Confirmed"));
                common.Checks["ethereum"]=new(now,"Blocks 22,015,120–22,015,139. Direct transactions only.",false);
                var bitcoin=monitor.Get(MonitorId(btc.Value));
                bitcoin.Generated=true;
                bitcoin.Checks["bitcoin"]=new(now,"Esplora address history · latest page",true);
                await Page("wallets");
                RefreshWalletList();
                if (preview)
                {
                    if (!IsMonitorFixture) throw new InvalidOperationException("Isolated profile required.");
                    await PreviewAddressProtection(btc.Key, eth.Key, Layout, Log);
                    return;
                }
                await Shot("W01");
                AssertProtection(VisibilityOf(linked.Value).Label=="Public key visible","Shared EVM identity");
                AssertProtection(VisibilityOf(btc.Value).Label=="No exposure found","Scoped Bitcoin result");
                AssertProtection(records.Values.Count(x=>MonitorId(x)==MonitorId(eth.Value))==3 && VisibilityOf(sameToken.Value).Label=="Received again","Shared token, network-scoped receipt");
                AssertProtection(records.Values.All(x=>IndicatorFor(x)!=null),"Every pair has an indicator");
                var table=dashboard!.Records;
                var first=table.Items.OfType<WalletRow>().First(r=>r.Id==eth.Key);
                var row=(DataGridRow)table.ItemContainerGenerator.ContainerFromItem(first);
                var indicator=Descendants(row).OfType<AddressShield>().Single();
                AssertProtection(indicator.DataContext is AddressIndicator {Label:"Received again"},"Bound shield");
                var link=Descendants(row).OfType<TextBlock>().SelectMany(t=>t.Inlines.OfType<System.Windows.Documents.Hyperlink>()).Single();
                link.RaiseEvent(new RoutedEventArgs(System.Windows.Documents.Hyperlink.ClickEvent));
                await Layout();
                AssertProtection(PageTitle.Text=="Address visibility","Wallet shield opens details");
                Click(BackButton);
                await Layout();
                table=dashboard!.Records;
                row=(DataGridRow)table.ItemContainerGenerator.ContainerFromItem(table.Items.OfType<WalletRow>().First(r=>r.Id==eth.Key));
                Click(Descendants(row).OfType<Button>().Single());
                await Shot("W02");
                Click(dashboard.AddressVisibility);
                await Shot("W05");
                await Choose("Review receipt");
                await Shot("W24");
                var mute=Descendants(ContentHost).OfType<CheckBox>().Single(b=>b.IsVisible);
                mute.IsChecked=true;
                await Choose("Save preference");
                UpdateStatusSnapshots();
                AssertProtection(common.MuteReceipts && common.ReceivedAgain && Segment("address-protection").FullText=="Monitor only","Mute keeps the evidence");
                await Choose("Review receipt");
                Descendants(ContentHost).OfType<CheckBox>().Single(b=>b.IsVisible).IsChecked=false;
                await Choose("Save preference");
                await Choose("Address history");
                await Shot("W06");
                Click(BackButton);await Layout();
                Click(BackButton);await Layout();
                AssertProtection(dashboard!.Records.SelectedItem is WalletRow selected && selected.Id==eth.Key,"Back restores selection");
                await Page("phone");
                await Shot("W03");
                await Choose("Address protection");
                await Shot("W04");
                await Choose("How it works");
                await Shot("W32",true);
                Click(BackButton);
                await Choose("Settings");
                await Shot("W07");
                CheckBox Pref(string label) => Descendants(ContentHost).OfType<CheckBox>().Single(c=>c.Content?.ToString()==label);
                Pref("Show shields in Wallets").IsChecked=false;
                Pref("Flag later receipts in Activity & status").IsChecked=false;
                await Choose("Cancel");
                AssertProtection(monitor.ShowIndicators && monitor.NotifyReceipts,"Cancel settings keeps both preferences");
                await Choose("Settings");
                Pref("Show shields in Wallets").IsChecked=false;
                await Choose("Save settings");
                UpdateStatusSnapshots();
                AssertProtection(IndicatorFor(eth.Value)==null && Segment("address-protection").FullText=="Review receipts","Hide shields independently");
                await Choose("Settings");
                Pref("Show shields in Wallets").IsChecked=true;
                Pref("Flag later receipts in Activity & status").IsChecked=false;
                await Choose("Save settings");
                UpdateStatusSnapshots();
                AssertProtection(IndicatorFor(eth.Value)!=null && Segment("address-protection").FullText=="Monitor only","Mute receipt notices independently");
                await Choose("Settings");
                Pref("Flag later receipts in Activity & status").IsChecked=true;
                Descendants(ContentHost).OfType<ComboBox>().Single().SelectedIndex=1;
                await Choose("Save settings");
                AssertProtection(!monitor.Enabled && common.Evidence!=null,"Off retains evidence");
                AssertProtection(!bitcoin.Checks["bitcoin"].Complete,"Off invalidates old coverage");
                await Shot("W07-off");
                await Page("wallets");
                AssertProtection(!Descendants(ContentHost).OfType<AddressShield>().Any(e=>e.IsVisible),"Off hides shields");
                await Shot("W01-off");
                ResetMonitor();LoadMonitor();
                AssertProtection(!Monitoring && Observations(eth.Value).Evidence==common.Evidence,"Off persists across reload without discarding history");
                var offFile=File.ReadAllBytes(Path.Combine(CoreClient.DataRoot,MonitorFile));
                int ordinaryPairs=0;
                foreach(var entry in records.GroupBy(p=>(Network(p.Value),AssetOf(p.Value).Symbol)).Select(g=>g.First()).ToArray())
                {
                    AssertProtection(PaymentRole(entry.Key,entry.Value)=="" && !ReserveShortcut(entry.Value),"Ordinary sender and receiver "+entry.Key);
                    MonitorSigned(entry.Key,new string('d',64),"Signed locally");
                    if(Network(entry.Value)=="monero")continue; // Dedicated Monero flow.
                    selectedId=entry.Key;
                    await OpenSendCrypto();
                    await Layout();
                    AssertProtection(sendView is {} ordinary && !ordinary.RecipientAddress.IsReadOnly && ordinary.RecipientAddress.Text=="" &&
                        ordinary.ChangeOptions.Visibility==Visibility.Collapsed && !ordinary.OfflineSigning.IsChecked.GetValueOrDefault() && pendingSendDraft==null && moveOffers.Count==0,
                        "Ordinary Send Crypto with no registered destination "+Network(entry.Value)+" "+AssetOf(entry.Value).Symbol);
                    ordinaryPairs++;
                    if(entry.Key==eth.Key)await Shot("W07-send");
                    await Page("wallets");
                }
                AssertProtection(ordinaryPairs==13 && File.ReadAllBytes(Path.Combine(CoreClient.DataRoot,MonitorFile)).SequenceEqual(offFile),
                    "Off leaves monitoring data unchanged for all catalog pairs");
                common=Observations(eth.Value);
                bitcoin=Observations(btc.Value);
                await Page("phone");
                await Choose("Address protection");
                await Choose("Settings");
                Descendants(ContentHost).OfType<ComboBox>().Single().SelectedIndex=0;
                await Choose("Save settings");
                await Choose("Check history");
                await Shot("W31-permission");
                await Choose("Settings");
                Descendants(ContentHost).OfType<CheckBox>().First(c=>c.Content?.ToString()=="Allow additional history checks").IsChecked=true;
                await Choose("Save settings");
                await Shot("W31-check");
                await Choose("Check now");
                await Shot("W31-failed");
                AssertProtection(common.Evidence!=null && balances.ContainsKey(eth.Key),"Invalid result retains evidence and balance");
                await Choose("Cancel");
                int requests=0;
                core.ExecuteForSmokeTest=(request,_,_,_)=>{
                    if(request.GetValueOrDefault("action")?.ToString()!="address_history")return Task.FromResult(new JsonObject());
                    requests++;
                    return Task.FromResult(new JsonObject {["entries"]=new JsonArray(),["address"]=Text(Record(eth.Value)["address"]),
                        ["network"]="ethereum",["mainnet_verified"]=true,["scope"]="Last 20 blocks · direct transactions"});
                };
                ShowKeyProtection(eth.Key,()=>ShowAddressProtection());
                await Choose("Check history");
                AssertProtection(requests==0,"No request before Check now");
                await Choose("Check now");
                await Layout();
                AssertProtection(requests==1 && common.Checks["ethereum"].Range.StartsWith("Last 20") && PageTitle.Text=="Address visibility","One explicit history request");
                await Shot("W31-checked");
                core.ExecuteForSmokeTest=async (_,_,_,token)=>{await Task.Delay(20000,token);return new JsonObject();};
                await Choose("Check history");
                await Choose("Check now");
                await Choose("Cancel");
                await Layout();
                AssertProtection(Descendants(ContentHost).OfType<TextBlock>().Any(t=>t.Text=="Check cancelled."),"Manual check cancellation");
                await Shot("W31-cancel");
                core.ExecuteForSmokeTest=fixture;
                void Overview()=>ShowAddressProtection();
                ShowKeyProtection(tron.Key,Overview);
                await Shot("W31");
                await Choose("Used elsewhere");
                await Shot("W33");
                await Choose("Cancel");
                AssertProtection(Observations(tron.Value).Declared==0,"Cancel manual report");
                await Choose("Used elsewhere");
                await Choose("Mark as used");
                AssertProtection(VisibilityOf(tron.Value).Label=="Used elsewhere","User report");
                await Shot("W33-saved");
                ShowKeyProtection(records.First(p=>Network(p.Value)=="solana").Key,Overview);
                await Shot("W31-sol");
                ShowKeyProtection(records.First(p=>Network(p.Value)=="monero").Key,Overview);
                await Shot("W31-xmr");
                await Choose("Receiving subaddress");
                AssertProtection(BackButton.IsVisible,"Monero subaddress back navigation");
                await Shot("W31-subaddress");
                Click(BackButton);
                MonitorSigned(btc.Key,new string('d',64),"Signed locally");
                await Page("wallets");
                selectedId=btc.Key;
                await OpenSendCrypto();await Layout();
                AssertProtection(sendView is {} ordinaryBtc && ordinaryBtc.ChangeOptions.IsVisible && ordinaryBtc.FreshChange.IsChecked==false,
                    "Bitcoin change remains optional when monitoring is on");
                sendView!.FreshChange.IsChecked=true;
                AssertProtection(!sendView.OfflineSigning.IsEnabled,"No offline downgrade for registered change");
                await Shot("W15-change");
                await Page("phone");ShowChangeStatus(btc.Key,Overview);await Shot("W22-change");
                await Page("wallets");
                var previewBtc=new JsonObject{["recipient"]="SYNTHETIC-DEMO",["amount"]="0.001",["symbol"]="BTC",
                    ["fee"]="0.00001",["fee_symbol"]="BTC",["change"]="0.00019",["change_address"]="SYNTHETIC-CHANGE-00000000000000000000000000"};
                var noChange=previewBtc.DeepClone();
                noChange["change"]="0";
                AssertProtection(BitcoinChangeDetails(noChange).Trim()=="Change: None","No fictitious output for zero BTC change");
                string PaymentExample(JsonNode s)=>Ui.F("Ui_PaymentPages_041","Bitcoin",Text(s["recipient"]),Text(s["amount"]),"BTC",Text(s["fee"]),"BTC")+BitcoinChangeDetails(s);
                foreach(var example in new JsonNode[]{previewBtc,noChange})
                {
                    var decision=Ask("Review payment",PaymentExample(example),payment:true);
                    await Shot(example==previewBtc?"W16":"W18");
                    AssertProtection(Descendants(ContentHost).OfType<TextBlock>().Any(x=>x.Text.Contains(BitcoinChangeDetails(example))),"Bitcoin change in review");
                    cancelInteraction!();
                    AssertProtection(!await decision,"Cancel payment review without signing");
                }
                ShowOfflineSigned(btc.Value,btc.Key,providers["bitcoin"],previewBtc,new JsonObject(),new string('d',64),storageEpoch,false);
                await Shot("W29");
                ShowKeyProtection(btc.Key,Overview);
                AssertProtection(VisibilityOf(btc.Value).Label=="Publication unknown","Local signature only");
                await Shot("W29-observation");
                MonitorSigned(btc.Key,new string('d',64),"Submitted");
                AssertProtection(VisibilityOf(btc.Value).Label=="Public key visible","Accepted submission");
                ShowKeyProtection(btc.Key,Overview);
                await Shot("W05-visible");
                await Choose("Test recovery");
                await Shot("W12");
                AssertProtection(PageHost.Content is WizardFlowPage && Descendants(PageHost).OfType<Button>().Any(b=>AutomationProperties.GetName(b)=="Test recovery" && !b.IsEnabled),"Audit requires a backup and password");
                ShowAddressAuditResult(btc.Key,()=>ShowKeyProtection(btc.Key,Overview));
                await Shot("W12-result");
                await Choose("Done");
                AssertProtection(PageTitle.Text=="Address visibility","Audit returns to selected key");
                void ReceivePreview()=>ShowReceivingRequest("SYNTHETIC-DEMO-NOT-A-BITCOIN-ADDRESS",
                    Guid.Parse("12000000-1111-2222-3333-444444444444"),Overview,Overview,
                    ()=>ShowReceiveUnavailable(ReceivePreview,Overview,Overview));
                ReceivePreview();
                await Shot("W14");
                AssertProtection(Descendants(ContentHost).OfType<PixelQrImage>().Count()==1,"Single receiving QR in the card");
                await Choose("New request");
                await Shot("W34-receive");
                AssertProtection(!Descendants(ContentHost).OfType<PixelQrImage>().Any(),"Blocked request never reveals a QR");
                await Choose("Retry");
                AssertProtection(Descendants(ContentHost).OfType<TextBlock>().Any(x=>x.Text=="Receiving request 12000000"),"Retry keeps original request");
                ShowKeyProtection(btc.Key,Overview);
                await Choose("Bitcoin addresses");
                await Shot("W09-addresses");
                var prevTime=balanceTimes.GetValueOrDefault(btc.Key);
                balanceTimes[btc.Key]=DateTimeOffset.UtcNow.AddDays(-1);
                BitcoinAddresses(btc.Key,Overview);
                await Shot("W09-stale");
                AssertProtection(Descendants(ContentHost).OfType<TextBlock>().Any(x=>x.Text=="Total unavailable"),"Missing balances never treated as zero");
                if(prevTime==default)balanceTimes.Remove(btc.Key);else balanceTimes[btc.Key]=prevTime;
                ShowKeyProtection(btc.Key,Overview);
                await Choose("Address reserve");
                await Shot("W09");
                await Choose("Prepare addresses");
                await Shot("W10");
                var amountField=Descendants(ContentHost).OfType<TextBox>().Single(b=>b.Text=="4" && b.IsVisible);
                amountField.Text="481";
                await Layout();
                AssertProtection(Descendants(ContentHost).OfType<TextBlock>().Any(x=>x.Text.StartsWith("Choose between 1 and 10")),"Reserve capacity refusal");
                await Shot("W10-limit");
                amountField.Text="0";
                await Layout();
                AssertProtection(!Descendants(ContentHost).OfType<Button>().Single(b=>AutomationProperties.GetName(b)=="Create keys").IsEnabled,"No empty reserve");
                amountField.Text="2";
                var reserveId=Guid.NewGuid();
                var reserveLabels=new List<string>();
                var sampleReserve=await ExecuteCreateBatch(new(){["action"]="create_offline",["name"]="QA",["wallet_id"]=Guid.NewGuid().ToString(),
                    ["label"]="Reserve Receive "+reserveId,["_reserve_batch"]=true},[TokenAssets.ForNetwork("bitcoin").First()],2,
                    CancellationToken.None,null,(item,_)=>{
                        reserveLabels.Add((string)item["label"]!);
                        return Task.FromResult(new JsonObject{["vault_id"]=Guid.NewGuid().ToString()});
                    });
                AssertProtection(reserveLabels.SequenceEqual(new[]{"Reserve Receive "+reserveId+" #1/2","Reserve Receive "+reserveId+" #2/2"}) &&
                    sampleReserve["created"]!.AsArray().Count==2,"Prepared key labels bind the batch and sequence");
                Click(((WizardFlowPage)PageHost.Content).Back);
                await Choose("Test recovery");
                await Shot("W12-reserve");
                await Choose("Cancel test");
                AssertProtection(PageTitle.Text=="Address reserve","Reserve test can be dismissed");
                var guarded=(JsonObject)btc.Value.DeepClone();
                AssertProtection(!IsReserveEntry(guarded),"Ordinary record keeps its receive shortcut");
                foreach(var kind in new[]{"Change","Transfer","Receive"})
                {
                    Record(guarded)["label"]="Reserve "+kind+" "+reserveId+" #1";
                    AssertProtection(ReserveShortcut(guarded) && !RoleEligible(btc.Key,guarded) &&
                        !Descendants(ContentHost).OfType<PixelQrImage>().Any(),"Unissued "+kind+" cannot be offered as a receiving request or Vault");
                }
                await Shot("W08-locked");
                var auditId=Guid.Parse("12500000-1111-2222-3333-444444444444");
                var fixtures=new List<string>();
                try
                {
                    for(int position=1;position<=2;position++)
                    {
                        var entry=(JsonObject)btc.Value.DeepClone();
                        string key=Guid.NewGuid().ToString();
                        Header(entry)["vault_id"]=key;
                        Record(entry)["label"]=$"Reserve Change {auditId:D} #{position}/2";
                        Record(entry)["address"]="SYNTHETIC-DEMO-ADDRESS-"+position;
                        fixtures.Add(key);
                        records[key]=entry;
                        ShowAddressAudit(key,Overview);
                        await Layout();
                        if(position==1)
                        {
                            AssertProtection(Descendants(ContentHost).OfType<TextBlock>().Any(x=>x.Text=="Incomplete reserve"),"Missing member blocks reserve recovery");
                            await Shot("W12-incomplete");
                        }
                    }
                    var slot=ParseReserve(records[fixtures[0]])!;
                    AssertProtection(ReserveMembers(slot,records[fixtures[0]])!.SequenceEqual(fixtures) && PageHost.Content is WizardFlowPage,"Full batch follows creation order in recovery wizard");
                    await Shot("W12-batch");
                    var optical=Descendants(ContentHost).OfType<CheckBox>().SingleOrDefault(c=>c.Content as string=="Scan the request by QR");
                    AssertProtection((optical!=null)==!standardProtection,"Only Maximum reserves offer QR + encrypted return");
                    if(optical!=null)
                    {
                        optical.IsChecked=true;
                        await Layout();
                        await Shot("W12-qr");
                    }
                    ShowReserveAuditResult(slot,new string('1',64),new string('2',64),new JsonObject(),Overview);
                    await Layout();
                    AssertProtection(Descendants(ContentHost).OfType<Button>().Any(b=>AutomationProperties.GetName(b)=="Save address list" && !b.IsEnabled),"Synthetic results cannot be exported");
                    await Shot("W12-batch-result");
                    Record(records[fixtures[1]])["label"]=$"Reserve Change {auditId:D} #1/2";
                    AssertProtection(ReserveMembers(slot,records[fixtures[0]])==null,"Duplicate batch slot blocks proof");
                }
                finally{foreach(string key in fixtures)records.Remove(key);}
                ShowKeyProtection(eth.Key,Overview);
                await Choose("Preview payment");
                await Shot("W19");
                await Choose("Not now");
                AssertProtection(PageTitle.Text=="Address visibility","No follow-up after decline");
                await Choose("Preview payment");
                await Choose("Review transfer");
                await Shot("W20");
                await Choose("Review plan");
                await Shot("W21");
                await Choose("Preview progress");
                await Shot("W22");
                await Choose("Check status");
                AssertProtection(!Descendants(ContentHost).OfType<Button>().Single(x=>x.IsVisible && AutomationProperties.GetName(x)=="Continue remaining").IsEnabled,"No repeat after unknown submission");
                await Choose("Close");
                await Choose("Preview expired quote");
                await Shot("W37");
                await Choose("Continue remaining");
                AssertProtection(!Descendants(ContentHost).OfType<TextBlock>().Any(x=>x.IsVisible && x.Text.Contains("USDC")),"Already confirmed tokens cannot be repeated");
                await Choose("Edit plan");
                await Choose("Close");
                await Choose("Preview fee limit");
                await Shot("W35");
                await Choose("Edit rules");
                await Shot("W35-rules");
                var cap=Descendants(ContentHost).OfType<TextBox>().Single(b=>b.Text=="2.50" && b.IsVisible);
                cap.Text="0";
                await Layout();
                AssertProtection(!Descendants(ContentHost).OfType<Button>().Single(b=>AutomationProperties.GetName(b)=="Apply limits").IsEnabled,"Reject zero fee cap");
                cap.Text="2.00";
                await Choose("Apply limits");
                AssertProtection(Descendants(ContentHost).OfType<TextBlock>().Any(x=>x.Text.Contains("$2.00")),"Both fee limits enforced");
                await Choose("Not now");
                await Choose("Preview completion");
                await Shot("W23");
                await Choose("Done");
                await Choose("Preview fee limit");
                await Choose("Refresh estimate");
                AssertProtection(Descendants(ContentHost).OfType<TextBlock>().Any(x=>x.IsVisible && x.Text.StartsWith("$2.50")),"Refresh recomputes fee preview");
                await Choose("Not now");
                await Choose("Edit plan");
                var token=Descendants(ContentHost).OfType<CheckBox>().Single(x=>x.IsVisible && Equals(x.Content,"840 USDC"));
                token.IsChecked=false;
                await Choose("Review plan");
                AssertProtection(Descendants(ContentHost).OfType<TextBlock>().Any(x=>x.IsVisible && x.Text=="0.0004 ETH"),"Transfer preview excludes unchecked token fee");
                await Choose("Cancel");
                AssertProtection(PageTitle.Text=="Address visibility","Transfer preview cancel");
                UpdateStatusSnapshots();
                ShowActivityPanel("Status");activityPanel?.FocusStatus("address-protection");
                await Layout();
                await Shot("W26");
                CloseActivityPanel();
                OpenActivityDestination("address-protection");
                AssertProtection(PageTitle.Text=="Address protection","Status deep link");
                await Page("history");
                await ShowHistory((request, _) => Task.FromResult(new JsonObject { ["entries"] = new JsonArray(), ["next"] = "more" }));
                await Layout();
                historyRows!.Clear();
                foreach(var item in sample)historyRows.Add(item);
                refreshHistorySummary?.Invoke();
                await Layout();
                var txRow=(DataGridRow)transactionView!.Rows.ItemContainerGenerator.ContainerFromIndex(0);
                Click(Descendants(txRow).OfType<Button>().Single());
                await Shot("W25");
                await Choose("Address visibility");
                AssertProtection(PageTitle.Text=="Address visibility","Transaction to key details");
                var selectedTx=((HistoryRow)txRow.Item).Key;
                Click(BackButton);
                await Layout();
                AssertProtection(transactionView!.Rows.SelectedItem is HistoryRow restoredTx && restoredTx.Key==selectedTx && transactionView.Details.IsVisible,"Transaction selection restored");
                var exported=activityHub!.ExportRedacted()+activityHub.ExportText();
                AssertProtection(!exported.Contains(Text(Record(eth.Value)["address"])) && !exported.Contains(MonitorId(eth.Value)) && !exported.Contains(common.Evidence!.Tx),"Activity exports omit address links");
                activityHub.ClearNonRunning();
                AssertProtection(Observations(eth.Value).Evidence==common.Evidence && common.ReceivedAgain,"Clearing Activity keeps evidence");
                await SaveMonitor();
                var stored=Path.Combine(CoreClient.DataRoot,MonitorFile);
                AssertProtection(IsMonitorFixture && File.Exists(stored) && !System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(stored)).Contains("Signer verified"),"Fixture DPAPI file");
                PrivacyOverlay.Visibility=Visibility.Visible;
                UpdateActivityPrivacy();
                UpdateStatusSnapshots();
                AssertProtection(!Monitoring && IndicatorFor(eth.Value)==null && Segment("address-protection").Facts.All(f=>f.Value=="Hidden"),"Privacy overlay hides address data");
                ResetMonitor();
                LoadMonitor();
                Navigate("wallets");
                AssertProtection(monitorScope==null && dashboard!.Records.Items.OfType<WalletRow>().All(r=>r.Indicator==null),"No monitor load behind lock screen");
                DisplayUnlockedStorage();
                await Layout();
                AssertProtection(dashboard!.Records.Items.OfType<WalletRow>().First(r=>r.Id==eth.Key).Indicator?.Label=="Received again","Unlock restores wallet shields without navigation");
                AssertProtection(VisibilityOf(btc.Value).Label=="Public key visible" && monitor.AllowChecks && Observations(tron.Value).Declared>0,"Reload after DPAPI save");
                Add("Personal","Savings","ethereum","ETH","9.5",2842m,"Atlas Travel","0.7");
                var savings=records.Last(p=>Network(p.Value)=="ethereum" && AssetOf(p.Value).Symbol=="ETH");
                await Page("phone");
                ShowAddressProtection();
                await Choose("Vault and spending");
                var roles=Descendants(ContentHost).OfType<AccessibleComboBox>().Where(c=>c.IsVisible).ToArray();
                roles[0].SelectedItem=roles[0].Items.Cast<string>().First(x=>x.EndsWith(" · Ethereum"));
                roles[1].SelectedIndex=0;
                roles[2].SelectedIndex=0;
                await Layout();
                AssertProtection(!Descendants(ContentHost).OfType<Button>().Single(b=>AutomationProperties.GetName(b)=="Save roles").IsEnabled,"Duplicate role assignment blocked");
                roles[1].SelectedIndex=1;
                roles[3].SelectedIndex=2;
                await Shot("W35-auto");
                roles[3].SelectedIndex=1;
                await Choose("Save roles");
                ResetMonitor();LoadMonitor();
                AssertProtection(PaymentRole(eth.Key,eth.Value)=="Spending" && PaymentRole(savings.Key,savings.Value)=="Vault","Verified roles persist under DPAPI");
                ShowAddressProtection();
                await Choose("Vault and spending");
                await Shot("W27");
                await Choose("Review top-up");
                await Shot("W27-review");
                AssertProtection(!Descendants(ContentHost).OfType<Button>().Single(b=>AutomationProperties.GetName(b)=="Enter amount").IsEnabled,"Top-up cannot send from the fixture");
                await Page("address_book");
                var recipient=people.Last(p=>p.Name=="Atlas Travel" && p.Symbol=="ETH");
                var offerTx="0x"+new string('e',64);
                TrackMoveOffer(eth.Key,offerTx,Text(Record(savings.Value)["address"]));
                AssertProtection(moveOffers.Count==0,"Internal payment does not prompt");
                TrackMoveOffer(eth.Key,offerTx,recipient.Address);
                AssertProtection(moveOffers.Count==1 && !moveOffers.Values.Single().Confirmed,"No review before confirmation");
                ConfirmMoveOffer(eth.Key,offerTx);
                ConfirmMoveOffer(eth.Key,offerTx);
                ShowAddressProtection();
                await Shot("W19-ask");
                await Choose("Review transfer");
                await Shot("W20-review");
                await Choose("Use a fresh destination");
                await Shot("W20-reserve");
                AssertProtection(PageHost.Content is WizardFlowPage && !Descendants(ContentHost).OfType<Button>().Single(b=>AutomationProperties.GetName(b)=="Reserve address").IsEnabled,
                    "Synthetic transfer preview cannot allocate or sign");
                ShowAddressProtection();
                await Choose("Not now");
                ConfirmMoveOffer(eth.Key,offerTx);
                AssertProtection(moveOffers.Count==0,"Not now dismisses repeated confirmation");
                var originEvent=new VisibilityEvent("Submitted","ethereum",offerTx,AddressMonitor.Now,"Accepted");
                var originData=monitor.Get(MonitorId(eth.Value));
                originData.Add(originEvent);
                ProtectionHistory(eth.Key,()=>ShowAddressProtection());
                await Choose("Transfer status");
                await Shot("W22-status");
                AssertProtection(!Descendants(ContentHost).OfType<Button>().Single(b=>AutomationProperties.GetName(b)=="Check registry").IsEnabled,
                    "Transfer status is read only in a synthetic profile");
                AssertProtection(MoveTx(offerTx)==MoveTx(offerTx.ToUpperInvariant()) && MoveTx(offerTx)==new string('e',64),
                    "Stable transaction ID after restart");
                var transferEntry=new JsonObject{["txid"]=offerTx,["direction"]="Sent",["amount"]="1",
                    ["symbol"]="ETH",["state"]="Confirmed",["confirmations"]=2L};
                var transferHistory=new JsonObject{["entries"]=new JsonArray(transferEntry),["network"]="ethereum",
                    ["address"]="test",["symbol"]="ETH",["mainnet_verified"]=true};
                string Observation()=>TransferObservation(transferHistory,AssetOf(eth.Value),"test",MoveTx(offerTx));
                AssertProtection(Observation().Contains("confirmed outgoing"),"Confirmed transfer requires a matching outgoing transaction");
                transferEntry["state"]="Pending";
                AssertProtection(Observation().Contains("pending transfer"),"Pending transfer is not confirmed");
                transferEntry["txid"]=new string('f',64);
                AssertProtection(Observation().Contains("unknown"),"Missing transaction is not a failure or a confirmation");
                transferHistory["network"]="base";
                bool rejectedNetwork=false;
                try{Observation();}catch(InvalidDataException){rejectedNetwork=true;}
                AssertProtection(rejectedNetwork,"Transfer status rejects a different network");
                originData.Events.Remove(originEvent);
                ShowAddressProtection();
                TrackMoveOffer(eth.Key,offerTx,recipient.Address);
                ConfirmMoveOffer(eth.Key,offerTx);
                TrackMoveOffer(eth.Key,"0x"+new string('a',64),Text(Record(savings.Value)["address"]));
                AssertProtection(moveOffers.Count==0,"A later internal payment withdraws the previous review");
                var roleScope=RoleGroup(eth.Value)!;
                monitor.Roles[roleScope]=monitor.Roles[roleScope] with {AfterPayment="Prepare"};
                TrackMoveOffer(eth.Key,offerTx,recipient.Address);
                ConfirmMoveOffer(eth.Key,offerTx);
                ShowAddressProtection();
                await Layout();
                AssertProtection(!Descendants(ContentHost).OfType<Button>().Single(b=>AutomationProperties.GetName(b)=="Review in Send Crypto").IsEnabled,
                    "Auto preparation stops at review");
                await Choose("Not now");
                await Page("address_book");
                await ShowSendingWalletChooser(recipient,[savings,eth]);
                await Shot("W28");
                var pick=Descendants(ContentHost).OfType<DataGrid>().Single(t=>t.IsVisible);
                AssertProtection(pick.SelectedItem is SenderChoice { Role:"Spending" } c && c.Id==eth.Key,"Spending suggested even when Vault appears first");
                verified.Remove(savings.Key);
                AssertProtection(PaymentRole(eth.Key,eth.Value)=="","Unverified peer disables role suggestions");
                await ShowSendingWalletChooser(recipient,[savings,eth]);
                await Layout();
                AssertProtection(Descendants(ContentHost).OfType<DataGrid>().Single(t=>t.IsVisible).SelectedItem==null,
                    "No Vault fallback when the pair is not verified");
                verified.Add(savings.Key);
                foreach(var n in new[]{"bitcoin","base","arbitrum","tron"})
                {
                    var primary=records.First(p=>Network(p.Value)==n && AssetOf(p.Value).Contract==null);
                    var peer=Add("Personal","Role QA",n,AssetOf(primary.Value).Symbol,"1",1m,"Role QA","0.1");
                    var scope=RoleGroup(primary.Value);
                    AssertProtection(scope!=null && scope==RoleGroup(peer.Value),"Native role group "+n);
                    monitor.Roles[scope!]=new(MonitorId(peer.Value),MonitorId(primary.Value),true);
                    AssertProtection(PaymentRole(primary.Key,primary.Value)=="Spending" && PaymentRole(peer.Key,peer.Value)=="Vault",
                        "Verified role pair "+n);
                    verified.Remove(peer.Key);
                    AssertProtection(PaymentRole(primary.Key,primary.Value)=="","Unverified peer blocks "+n);
                    monitor.Roles.Remove(scope!);
                    records.Remove(peer.Key);
                }
                AssertProtection(records.Values.Where(f=>AssetOf(f).Contract!=null || Network(f) is "solana" or "monero")
                    .All(f=>RoleGroup(f)==null),"Roles do not cross token or unsupported networks");
                foreach(var family in new[]{"bitcoin","ethereum","base","arbitrum","tron"}){
                    var pay=records.First(p=>Network(p.Value)==family && AssetOf(p.Value).Contract==null && !IsReserveEntry(p.Value));
                    var payKey=pay.Key;
                    var asset=AssetOf(pay.Value);
                    var scopeQA=RoleGroup(pay.Value)!;
                    var profileQA=Guid.NewGuid();
                    var walletQA=Guid.Parse(WalletIdOf(pay.Value));
                    var keeper=Add("Personal","New Vault QA",family,asset.Symbol,"1",1m,"Spending QA","0.1");
                    var batchQA=Guid.NewGuid();
                    var memberQA=Guid.NewGuid();
                    var memberIdQA=memberQA.ToString("D");
                    var reserveQA=pay.Value.DeepClone().AsObject();
                    var hQA=Header(reserveQA);
                    hQA["vault_id"]=memberIdQA;
                    hQA["credential_id"]=profileQA.ToString("D");
                    hQA["revision"]=3UL;hQA["factor_epoch"]=4U;
                    hQA["wallet_id"]=walletQA.ToString("D");
                    var destQA=people.Last().Address;
                    Record(reserveQA)["address"]=destQA;
                    Record(reserveQA)["label"]=$"Reserve Transfer {batchQA:D} #1/1";
                    var clientQA=new AddressRegistryClient("localhost",22,"test","",profileQA,walletQA,Guid.NewGuid(),1,batchQA,new string('d',64),"Standard",false,"",family,"Transfer");
                    var rolesQA=new WalletRoles(MonitorId(keeper.Value),MonitorId(pay.Value),true);
                    var oldQA=monitor.Roles.GetValueOrDefault(scopeQA);
                    monitor.Roles[scopeQA]=rolesQA;
                    var txQA=new string('a',64);
                    var offeredQA=new MoveOffer(payKey,keeper.Key,scopeQA,rolesQA,txQA,"external-fixture",storageEpoch,true);
                    var moveQA=new RegisteredMove(offeredQA,profileQA,walletQA,clientQA.Generation,batchQA,clientQA.Commitment,clientQA.TransferId(Guid.Parse(payKey),txQA),memberQA,destQA,3UL,4U,[asset.Symbol],[]);
                    records.Add(memberIdQA,reserveQA);verified.Add(memberIdQA);
                    AssertProtection(CurrentOffer(offeredQA)&&CurrentDestination(moveQA,clientQA),"Eligible verified Transfer reserve "+family);
                    AssertProtection(!CurrentDestination(moveQA with {Revision=2UL},clientQA) && !CurrentDestination(moveQA with {FactorEpoch=5U},clientQA),"Reject key revision and epoch mismatch "+family);
                    AssertProtection(!CurrentDestination(moveQA with {Address=destQA+"0"},clientQA)&& !CurrentDestination(moveQA,clientQA with {Purpose="Receive"}),"Reject address or purpose mismatch "+family);
                    AssertProtection(!CurrentDestination(moveQA with {Generation=Guid.NewGuid()},clientQA)&& !CurrentDestination(moveQA with {Request=Guid.NewGuid()},clientQA),"Reject generation or request mismatch "+family);
                    verified.Remove(memberIdQA);
                    AssertProtection(!CurrentDestination(moveQA,clientQA),"Reject unverified reserve member "+family);
                    verified.Add(memberIdQA);
                    Record(reserveQA)["label"]=$"Reserve Transfer {batchQA:D} #1/2";
                    AssertProtection(!CurrentDestination(moveQA,clientQA),"Reject incomplete destination batch "+family);
                    Record(reserveQA)["label"]=$"Reserve Transfer {batchQA:D} #1/1";
                    AssertProtection(CurrentDestination(moveQA,clientQA),"Restored exact member "+family);
                    var tmpQA=Guid.NewGuid().ToString();
                    records[tmpQA]=reserveQA.DeepClone().AsObject();
                    Record(records[tmpQA])["label"]="Duplicate";Header(records[tmpQA])["vault_id"]=tmpQA;
                    AssertProtection(!CurrentDestination(moveQA,clientQA),"Reject duplicate address "+family);
                    records.Remove(tmpQA);
                    if(family!="bitcoin")
                    {
                        var tokenQA=TokenAssets.ForNetwork(family).First(a=>a.Contract!=null);
                        string newId=Guid.NewGuid().ToString();
                        var linkedQA=reserveQA.DeepClone().AsObject();
                        Header(linkedQA)["vault_id"]=newId;
                        Record(linkedQA)["asset"]=JsonSerializer.SerializeToNode(tokenQA.Json());
                        Record(linkedQA)["label"]=$"Transfer asset {memberIdQA} {tokenQA.Symbol}";
                        records.Add(newId,linkedQA);
                        AssertProtection(SenderFor(memberIdQA,tokenQA.Symbol)==null,"Unverified token blocked "+family);
                        verified.Add(newId);
                        AssertProtection(SenderFor(memberIdQA,tokenQA.Symbol)==newId && IsReserveEntry(linkedQA),
                            "Verified matched companion "+family);
                        Record(linkedQA)["asset"]!["contract"]="invalid";
                        AssertProtection(SenderFor(memberIdQA,tokenQA.Symbol)==null,"Unknown contract blocked "+family);
                        verified.Remove(newId);records.Remove(newId);
                    }
                    var prevId=selectedId;
                    var prevProvider=providers[family];
                    providers.Remove(family);
                    selectedId=payKey;
                    pendingSendDraft=new(payKey,storageEpoch,destQA,"",asset.Symbol,false,null,false,"",moveQA);
                    await OpenSendCrypto();await Layout();
                    AssertProtection(sendView is {} formQA && ReferenceEquals(ContentHost.Content,formQA) &&
                     formQA.RecipientAddress.IsReadOnly && formQA.RecipientAddress.Text==destQA && !formQA.OpenBook.IsEnabled &&
                     !formQA.OfflineSigning.IsVisible && !formQA.Continue.IsEnabled,"Recipient locked and no provider prevents send "+family);
                    await Shot("transfer-"+family);
                    providers[family]=prevProvider;
                    await Page("address_book");
                    selectedId=prevId;
                    monitor.Get(MonitorId(reserveQA)).Add(new VisibilityEvent("Submitted",family,family is "ethereum" or "base" or "arbitrum"?"0x"+txQA:txQA,AddressMonitor.Now,"Accepted"));
                    AssertProtection(!CurrentDestination(moveQA,clientQA),"Reject previously active destination "+family);
                    monitor.Keys.Remove(MonitorId(reserveQA));
                    records.Remove(memberIdQA);verified.Remove(memberIdQA);
                    records.Remove(keeper.Key);verified.Remove(keeper.Key);
                    if(oldQA==null)monitor.Roles.Remove(scopeQA);else monitor.Roles[scopeQA]=oldQA;
                }
                AssertProtection(WithinLimits(50000,2,1,250,2,1,50,250,false,50000) &&
                    !WithinLimits(4999999,4,1,1,2,1,50,250,false,50000) &&
                    WithinLimits(1,6,1,1,2,1,50,250,true,50000) &&
                    !WithinLimits(50000,2,1,251,2,1,50,250,false) && !WithinLimits(50000,2,1,250001,5,1,50,250,false) &&
                    !WithinLimits(50000,2,0,1,2,1,50,250,false),"Both transfer fee caps without rounding");
                var quoteQA=JsonNode.Parse("""{"summary":{"fee":"0.2","recipient":"demo"},"plan":{"nonce":2},"supplement":{"extra_fee":"0.01"}}""")!.AsObject();
                var quoteCopy=quoteQA.DeepClone().AsObject();
                AssertProtection(SameMoveQuote(quoteQA,quoteCopy,"base"),"Retain reviewed fee and nonce");
                quoteCopy["supplement"]!["extra_fee"]="0.02";
                AssertProtection(!SameMoveQuote(quoteQA,quoteCopy,"base"),"Reject updated posting charges");
                quoteCopy=quoteQA.DeepClone().AsObject();
                quoteCopy["plan"]!["nonce"]=3;
                AssertProtection(!SameMoveQuote(quoteQA,quoteCopy,"ethereum"),"Reject stale EVM nonce");
                File.WriteAllBytes(stored,System.Security.Cryptography.ProtectedData.Protect("""{"Version":2,"Keys":{}}"""u8.ToArray(),null,System.Security.Cryptography.DataProtectionScope.CurrentUser));
                byte[] original=File.ReadAllBytes(stored);
                await SaveMonitor();
                AssertProtection(monitorWriteFailed && original.SequenceEqual(File.ReadAllBytes(stored)),"Stale writer cannot replace new metadata before reload");
                ResetMonitor();LoadMonitor();await SaveMonitor();
                AssertProtection(monitorUnavailable && original.SequenceEqual(File.ReadAllBytes(stored)),"Future version cannot be overwritten");
                await Page("phone");
                ShowAddressProtection();
                await Shot("W34");
                File.Delete(stored);ResetMonitor();LoadMonitor();monitor.Enabled=true;
                await Page("phone");
                records.Clear();
                ShowAddressProtection();
                await Shot("W39");
                Log("DONE");
                Application.Current.Shutdown(0);
                return;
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
