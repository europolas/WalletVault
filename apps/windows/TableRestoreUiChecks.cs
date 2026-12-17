using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace WalletVault;

public partial class MainWindow
{
    private static void CheckStatusMenuBounds(ContextMenu menu)
    {
        if (Descendants(menu).OfType<System.Windows.Controls.Primitives.ScrollBar>().Any(b=>b.IsVisible))
            throw new InvalidOperationException("The status menu has a scrollbar.");
        var items=menu.Items.OfType<MenuItem>().ToArray();
        double extent=0;
        foreach(var item in items)
        {
            var point=item.TranslatePoint(new Point(),menu);
            extent=Math.Max(extent,point.Y+item.ActualHeight);
            if(!item.IsVisible || item.ActualHeight<1 || point.Y<0 || point.X<0 ||
               point.X+item.ActualWidth>menu.ActualWidth+1 || extent>menu.ActualHeight+1)
                throw new InvalidOperationException($"Clipped status item {item.Header}: {point} {item.RenderSize} in {menu.RenderSize}");
        }
        if(menu.ActualHeight-extent>2)
            throw new InvalidOperationException($"Extra bottom space in status menu: {menu.ActualHeight-extent}.");
    }

    private Point? firstVisibleLocation;
    private SavedWindowSize? TestWindowPlacement(string[] args)
    {
        if (!args.Contains("--ui-qa-table-restore")) return null;
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) firstVisibleLocation ??= new Point(Left, Top);
        };
        var work = WindowWorkArea();
        return new SavedWindowSize(960, 604, false, work.Left + 17, work.Top + 19);
    }

    private async Task RunTableRestoreChecks()
    {
        const string prefix = "table-restore";
        string directory = AppContext.BaseDirectory;
        var measurements = new List<object>();
        async Task Layout() => await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ApplicationIdle);

        async Task CheckDropDown(ComboBox combo, string name, string theme, int dpi)
        {
            int selected = combo.SelectedIndex;
            combo.IsDropDownOpen = true;
            try
            {
                await Layout();
                if (combo.Template.FindName("PART_Popup", combo) is not Popup { IsOpen: true, Child: Border popup } menu)
                    throw new InvalidOperationException($"{name}: no Fluent popup.");
                popup.UpdateLayout();
                if (selected < 0 || combo.ItemContainerGenerator.ContainerFromIndex(selected) is not ComboBoxItem item ||
                    item.Template.FindName("ActiveRectangle", item) is not FrameworkElement { Visibility: Visibility.Visible } ||
                    item.Padding != (Thickness)FindResource("ComboBoxItemContentMargin") ||
                    item.Margin != (Thickness)FindResource("ComboBoxItemMargin"))
                    throw new InvalidOperationException($"{name}: missing Fluent list item or selection indicator at {dpi} DPI.");

                // A popup lives in its own HWND. Render the live control and its popup at the same scale.
                await Task.Delay(250);
                var offset = combo.ActualHeight + menu.VerticalOffset;
                double scale = dpi / 96d;
                var visual = new DrawingVisual();
                using (var context = visual.RenderOpen())
                {
                    static VisualBrush Capture(FrameworkElement element) => new(element)
                    {
                        ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(element.RenderSize)
                    };
                    context.DrawRectangle(Capture(combo), null, new Rect(combo.RenderSize));
                    context.DrawRectangle(Capture(popup), null, new Rect(new Point(0, offset), popup.RenderSize));
                }
                var image = new RenderTargetBitmap((int)Math.Ceiling(popup.ActualWidth * scale),
                    (int)Math.Ceiling((offset + popup.ActualHeight) * scale), dpi, dpi, PixelFormats.Pbgra32);
                image.Render(visual);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(image));
                using var output = File.Create(Path.Combine(directory, $"dropdown-{theme}-{dpi}-{name}.png"));
                encoder.Save(output);
            }
            finally
            {
                combo.IsDropDownOpen = false;
                await Layout();
            }
            if (combo.IsDropDownOpen || combo.SelectedIndex != selected)
                throw new InvalidOperationException($"{name}: closing the list changed selection.");
        }

        try
        {
            var handle = new WindowInteropHelper(this).Handle;
            if (!SizingWindowRect(handle, out var original))
                throw new InvalidOperationException("No table-test window bounds.");

            var workOnShow = WindowWorkArea();
            if (firstVisibleLocation is not Point first || Math.Abs(first.X - workOnShow.Left - 17) > 1 ||
                Math.Abs(first.Y - workOnShow.Top - 19) > 1 || Math.Abs(first.X - Left) > 1 || Math.Abs(first.Y - Top) > 1)
                throw new InvalidOperationException($"Unexpected startup position {firstVisibleLocation} then {Left},{Top}.");

            var recipient = new SavedRecipient(Guid.Parse("10000000-0000-0000-0000-000000000001"),
                "Phantom SOL", NativeAsset("solana"), "9kLmQv8p11111111111111111111111Tz3Wd");
            var second = new SavedRecipient(Guid.Parse("10000000-0000-0000-0000-000000000002"),
                "QA recipient", NativeAsset("ethereum"), "0x5aAeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeBeAed");
            FluentTheme.SetWalletColumns(FluentTheme.DefaultWalletColumns());
            FluentTheme.SetTransactionColumns(FluentTheme.DefaultTransactionColumns());
            FluentTheme.SetFiatCurrency("USD",false);
            var sol=records.Values.First(file=>Network(file)=="solana");
            foreach(string label in new[]{"Payroll SOL","Trading SOL","Reserve SOL","Ops SOL","Savings SOL","Main SOL"}
                .Concat(Enumerable.Range(1,12).Select(i=>$"Wallet {i:D2}")))
            {
                var copy=sol.DeepClone().AsObject();
                string id=Guid.NewGuid().ToString();
                Header(copy)["vault_id"]=id;
                Record(copy)["label"]=label;
                records[id]=copy;
            }
            foreach(var pair in records)
            {
                Header(pair.Value)["metadata"]!["name"]="testname";
                if(Network(pair.Value)=="ethereum")Record(pair.Value)["label"]="Ops ETH";
                var asset=AssetOf(pair.Value);
                prices.SeedForUiChecks(asset,5000m,4500m);
                balances[pair.Key]=(asset.Symbol switch { "ETH"=>"0.001", "SOL"=>"0.048419579", _=>"0" })+" "+asset.Symbol;
                balanceTimes[pair.Key]=DateTimeOffset.UtcNow;
            }
            core.ExecuteForSmokeTest = (request, _, _, _) =>
                Task.FromResult(request.GetValueOrDefault("action")?.ToString() == "list_recipients"
                    ? JsonSerializer.SerializeToNode(new RecipientBook(1, 1, [recipient,second, ..Enumerable.Range(1,23).Select(i=>
                        second with {Id=Guid.NewGuid(), Name=$"Recipient {i:D2}", Address=$"0x{i:x40}"})]), RecipientJson)!.AsObject()
                    : new JsonObject());
            providers = records.Values.Select(Network).Distinct().ToDictionary(network => network,
                _ => new ProviderConnection { ProviderId = "custom", Endpoint = "http://127.0.0.1:1" });

            await CheckTransferValues();
            foreach (int dpi in new[] { 96, 120, 144, 168, 192 })
            {

                var bounds = original;
                bounds.Right = bounds.Left + (int)Math.Ceiling(MinWidth * dpi / 96d);
                bounds.Bottom = bounds.Top + (int)Math.Ceiling(MinHeight * dpi / 96d);
                SendDpiChange(handle, 0x02E0, (IntPtr)(dpi | dpi << 16), ref bounds);
                await Layout();
                UpdateWindowMinimum();
                bounds.Bottom = bounds.Top + (int)Math.Round(MinHeight * dpi / 96d);
                if (!SetQaWindowBounds(handle, IntPtr.Zero, bounds.Left, bounds.Top,
                    bounds.Right - bounds.Left, bounds.Bottom - bounds.Top, 0x0014))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());

                foreach (string theme in new[] { "light", "dark" })
                {
                    FluentTheme.SetMode(this, theme, false);
                    Navigate("wallets");
                    await navigationTask;
                    await Layout();
                    if (!SetQaWindowBounds(handle, IntPtr.Zero, bounds.Left, bounds.Top,
                        bounds.Right - bounds.Left, (int)Math.Round(MinHeight*dpi/96d), 0x0014))
                        throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                    await Layout();

                    double walletDetailWidth = 0, walletGap = 0;
                    async Task Check(string name, FrameworkElement toolbar, DataGrid table, Border details, double expectedDetailWidth)
                    {
                        var root = (FrameworkElement)Content;
                        var scale = VisualTreeHelper.GetDpi(root);
                        if (Math.Abs(scale.PixelsPerInchY - dpi) > .01 || PageHeading.IsVisible)
                            throw new InvalidOperationException($"{name}: unexpected DPI or page heading.");
                        if (Math.Abs(toolbar.TranslatePoint(new Point(), AppContent).Y) > 1)
                            throw new InvalidOperationException($"{name}: the page heading still consumes space.");
                        FrameworkElement next = name switch
                        {
                            "wallets" => dashboard!.SearchBox,
                            "address-book" => addressBookView!.Search,
                            _ => transactionView!.Direction
                        };
                        Control[] controls = name switch
                        {
                            "wallets" => [dashboard!.WalletSelector, dashboard.SearchBox, dashboard.CreateKey, dashboard.AddKeys],
                            "address-book" => [addressBookView!.Networks, addressBookView.Search, addressBookView.AddRecipient],
                            _ => [transactionView!.Scope, transactionView.Direction]
                        };
                        foreach (var control in controls)
                        {
                            var padding = control switch
                            {
                                Button => (Thickness)FindResource("ButtonPadding"),
                                ComboBox => (Thickness)FindResource("ComboBoxPadding"),
                                _ => new Thickness(34, 5, 6, 6)
                            };
                            if (Math.Abs(control.ActualHeight - 32) * scale.DpiScaleY > 1.01 || control.Padding != padding)
                                throw new InvalidOperationException($"{control.Name}: height {control.ActualHeight}, padding {control.Padding} at {dpi} DPI.");
                        }
                        double gap = next.TranslatePoint(new Point(), toolbar).X - toolbar.ActualWidth;
                        if(name=="wallets")walletGap=gap;
                        if(Math.Abs(gap-walletGap)*scale.DpiScaleX>.51)
                            throw new InvalidOperationException($"{name}: filter gap {gap}, expected {walletGap} at {dpi} DPI.");
                        if (Math.Abs(toolbar.ActualWidth-170)*scale.DpiScaleX>1.01 || Math.Abs(gap-12)*scale.DpiScaleX>1.01)
                            throw new InvalidOperationException($"{name}: filter {toolbar.ActualWidth}, gap {gap} DIP.");
                        if (details.IsVisible || table.SelectedIndex != -1 || table.Items.Count == 0 || table.RowHeight != 32 ||
                            table.ColumnHeaderHeight != 32 || table.Columns[^1].Width.Value != 46)
                            throw new InvalidOperationException($"{name}: unexpected table dimensions or initial state.");

                        var row = (DataGridRow)table.ItemContainerGenerator.ContainerFromIndex(0);
                        var toggle = Descendants(row).OfType<Button>().Single();
                        if (!AutomationProperties.GetName(toggle).Contains("details", StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException($"{name}: the row action is inaccessible.");

                        var firstText = Descendants(row).OfType<TextBlock>().First(t => t.Text.Length > 0);
                        if (Math.Abs(firstText.FontSize-14) > .01 || Math.Abs(toggle.ActualHeight-24) > .5 ||
                            Math.Abs(toggle.ActualWidth-24) > .5)
                            throw new InvalidOperationException($"{name}: wrong scale {firstText.FontSize}, {toggle.RenderSize}.");
                        if (name == "transactions" &&
                            (!Descendants(row).OfType<TextBlock>().Any(t => t.Text=="Confirmed") ||
                             Descendants(transactionView!.TableFooter).OfType<TextBlock>().Any(t =>
                                 t.Text.Contains("unavailable",StringComparison.OrdinalIgnoreCase))))
                            throw new InvalidOperationException("Unexpected status or history notice in the transaction list.");

                        void Capture(string state)
                        {
                            var buttons=name switch
                            {
                                "wallets"=>new[] {dashboard!.VerifyAll,dashboard.RefreshTotals,dashboard.ColumnSettings},
                                "transactions"=>new[] {transactionView!.Refresh,transactionView.Older,transactionView.ColumnSettings},
                                _=>Array.Empty<Button>()
                            };
                            var footer=name=="wallets"?dashboard!.TableFooter:name=="transactions"?transactionView!.TableFooter:null;
                            if(footer!=null&&Math.Abs(footer.ActualHeight-42)*scale.DpiScaleY>1)
                                throw new InvalidOperationException($"{name}: footer height {footer.ActualHeight}.");
                            if(name=="address-book"&&Math.Abs(table.ActualHeight+2-addressBookView!.Workspace.ActualHeight)>1)
                                throw new InvalidOperationException("The recipient table does not fill the workspace.");
                            if (name=="transactions")
                            {
                                var history=transactionView!;
                                if(history.Progress.ToolTip!=null)
                                    throw new InvalidOperationException("The transaction count must not display a history sources tooltip.");
                                var pos=history.Older.TranslatePoint(new Point(),history.Refresh);
                                if(history.Refresh.Style!=history.Older.Style || Math.Abs(pos.Y)>.5 ||
                                    Math.Abs(pos.X-history.Refresh.ActualWidth-8)*scale.DpiScaleX>1.01)
                                    throw new InvalidOperationException("Refresh and Load older need the same layout.");
                            }
                            foreach(var button in buttons)
                            {
                                if(!button.IsVisible || button.ActualWidth<27 ||
                                   (button.Name=="ColumnSettings" && Math.Abs(button.ActualWidth-28)*scale.DpiScaleX>1) ||
                                   Math.Abs(button.ActualHeight-28)*scale.DpiScaleY>1)
                                    throw new InvalidOperationException($"{button.Name}: {button.ActualWidth} x {button.ActualHeight} at {dpi} DPI.");
                            }
                            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth * scale.DpiScaleX),
                                (int)Math.Ceiling(root.ActualHeight * scale.DpiScaleY), scale.PixelsPerInchX,
                                scale.PixelsPerInchY, PixelFormats.Pbgra32);
                            bitmap.Render(root);
                            var encoder = new PngBitmapEncoder();
                            encoder.Frames.Add(BitmapFrame.Create(bitmap));
                            using var output = File.Create(Path.Combine(directory, $"{prefix}-{name}-{theme}-{dpi}-{state}.png"));
                            encoder.Save(output);
                            measurements.Add(new { name, theme, dpi, state, width = bitmap.PixelWidth, height = bitmap.PixelHeight,
                                minWidth=MinWidth,minHeight=MinHeight,windowWidth=ActualWidth,windowHeight=ActualHeight, font = firstText.FontSize, rowButton = toggle.ActualHeight, header = table.ColumnHeaderHeight, row = table.RowHeight, action = table.Columns[^1].ActualWidth,
                                tableWidth = table.ActualWidth, tableHeight = table.ActualHeight,
                                footerHeight=footer?.ActualHeight,footerButtons=buttons.Select(b=>new{b.Name,b.ActualWidth,b.ActualHeight}).ToArray(),
                                detailsHeight=details.ActualHeight, filterWidth=toolbar.ActualWidth, filterGap=gap,
                                columnWidths=table.Columns.Where(c=>c.Visibility==Visibility.Visible).OrderBy(c=>c.DisplayIndex).Select(c=>c.ActualWidth).ToArray(),
                                toolbarControls = controls.Select(c => new { c.Name, c.ActualHeight, c.ActualWidth, padding = c.Padding.ToString() }).ToArray(),
                                toolbarTop = toolbar.TranslatePoint(new Point(), AppContent).Y,
                                scrollbarHover=Descendants(table).OfType<ScrollBar>().Any(b=>b.IsMouseOver),
                                detailsWidth = details.IsVisible ? details.ActualWidth : 0,
                                columns = table.Columns.Where(column => column.Visibility == Visibility.Visible).Count() });
                        }

                        int visibleColumns = table.Columns.Count(column => column.Visibility == Visibility.Visible);
                        Capture("closed");
                        toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        await Layout();
                        if(visibleColumns!=(name=="transactions"?7:5) ||
                            table.Columns.Count(column => column.Visibility == Visibility.Visible) != (name=="transactions"?5:4))
                            throw new InvalidOperationException($"{name}: missing columns at {dpi} DPI, width {table.ActualWidth}.");
                        if (!details.IsVisible || Math.Abs(details.ActualWidth - expectedDetailWidth)*scale.DpiScaleX > 1.01)
                            throw new InvalidOperationException($"{name}: restored Details width {details.ActualWidth}, expected {expectedDetailWidth} DIP.");
                        var detailFields=Descendants(details).OfType<TextBlock>()
                            .Where(t=>t.Text=="Address" || t.Text=="Network" || t.Text.Contains('…')).ToArray();
                        if(detailFields.Length<3 || detailFields.Any(t=>Math.Abs(t.FontSize-firstText.FontSize)>.01))
                            throw new InvalidOperationException($"{name}: Details and table font sizes differ.");
                        var symbolFamily = FindResource("SymbolThemeFontFamily");
                        if (!Descendants(details).OfType<Button>().Any(b => b.Content is TextBlock { Text: "\uE8C8" } copy &&
                                Equals(copy.FontFamily, symbolFamily)))
                            throw new InvalidOperationException($"{name}: native Copy icon missing.");
                        foreach (var key in new[] { "protection", "sol-rpc", "auto-lock" })
                        {
                            var icon = Descendants(statusButtons[key]).OfType<ContentControl>().Single(c => c.Name == "StatusIcon");
                            if (icon.Content is not TextBlock glyph || glyph.Text != (key == "sol-rpc" ? "\uE753" : "\uE72E") ||
                                !Equals(glyph.FontFamily, symbolFamily) || System.Windows.Controls.Primitives.LayoutInformation.GetLayoutClip(glyph) != null)
                                throw new InvalidOperationException($"{key}: status glyph missing or clipped.");
                        }
                        if (name == "wallets") walletDetailWidth = details.ActualWidth;
                        if (Math.Abs(walletDetailWidth - details.ActualWidth) * scale.DpiScaleX > 1.01)
                            throw new InvalidOperationException($"{name}: Details width differs from Wallets ({details.ActualWidth} vs {walletDetailWidth} DIP).");
                        if (name == "transactions" &&
                            (!Descendants(details).OfType<TextBlock>().Any(label => label.Text == "Address") ||
                             Descendants(details).OfType<Button>().Count(b => AutomationProperties.GetName(b).StartsWith("Copy")) != 2))
                            throw new InvalidOperationException("Transaction details lost their address label or copyable identifiers.");
                        if (name == "transactions" && table.SelectedItem is HistoryRow tx)
                        {
                            var v=transactionView!;
                            if (!v.DetailStatusBadge.IsVisible || v.DetailStatus.Text!="Confirmed" ||
                                v.TransactionId.Text!=TableDetails.Mask(tx.Txid) || v.WalletAddress.Text!=TableDetails.Mask(tx.Address) ||
                                !v.CopyTransactionId.IsEnabled || !v.CopyWalletAddress.IsEnabled || v.FindName("Source")!=null)
                                throw new InvalidOperationException("Transaction details lost status or identifier behavior.");
                        }
                        if (name=="wallets" && (!dashboard!.RecordLabel.IsVisible ||
                            dashboard.AddressValue.Text!=TableDetails.Mask(((WalletRow)table.SelectedItem).FullAddress)))
                            throw new InvalidOperationException("Wallet label or address is missing.");
                        if (name=="address-book" && (addressBookView!.Address.Text!=TableDetails.Mask(recipient.Address) ||
                            Descendants(details).OfType<TextBlock>().Any(t=>t.Text=="Standard payment approval applies.")))
                            throw new InvalidOperationException("Unexpected recipient information.");
                        if(Descendants(details).OfType<ScrollViewer>().Any(scroll=>scroll.ScrollableHeight>1))
                            throw new InvalidOperationException($"{name}: details overflow at {dpi} DPI in {details.RenderSize}.");
                        var viewer=(ScrollViewer)table.Template.FindName("DG_ScrollViewer",table);
                        var bar=(ScrollBar)viewer.Template.FindName("PART_VerticalScrollBar",viewer);
                        var viewport=(ScrollContentPresenter)viewer.Template.FindName("PART_ScrollContentPresenter",viewer);
                        if (!bar.IsVisible || viewer.ScrollableHeight<=0 ||
                            Math.Abs(bar.TranslatePoint(new Point(bar.ActualWidth,0),table).X-table.ActualWidth)*scale.DpiScaleX>1.01 ||
                            bar.TranslatePoint(new Point(),toggle).X<toggle.ActualWidth+2)
                            throw new InvalidOperationException($"{name}: scrollbar or button outside its lane at {dpi} DPI. {bar.RenderSize} {table.RenderSize} ({table.Items.Count} rows).");
                        double pixel=1/scale.DpiScaleY;
                        if(Math.Abs(viewport.TranslatePoint(new Point(0,viewport.ActualHeight),table).Y-table.ActualHeight)>pixel)
                            throw new InvalidOperationException($"{name}: viewport ends before the table.");
                        var divider=Descendants(table).OfType<TableRule>().First(d=>d.IsVisible && d.Name=="RowDivider");
                        if(Math.Abs(divider.ActualHeight-pixel)>.01)
                            throw new InvalidOperationException($"{name}: separator is {divider.ActualHeight*scale.DpiScaleY} pixels.");
                        if (name != "address-book" && Math.Abs(viewport.ActualHeight - table.RowHeight * 12) > .1 * pixel)
                            throw new InvalidOperationException($"{name}: minimum viewport {viewport.ActualHeight} at {dpi} DPI, window {ActualHeight}, minimum {MinHeight}, frame {WindowFrameHeight()}.");
                        int lastIndex=(int)Math.Ceiling((viewport.ActualHeight-.1*pixel)/table.RowHeight)-1;
                        if(table.ItemContainerGenerator.ContainerFromIndex(lastIndex) is not DataGridRow last ||
                           last.TranslatePoint(new Point(),viewport).Y>=viewport.ActualHeight)
                            throw new InvalidOperationException($"{name}: partially visible row {lastIndex} missing at {dpi} DPI.");
                        if(theme=="light" && dpi<=168 && GetCursorPos(out var cursor))
                        {
                            try
                            {
                                Activate();
                                var over=bar.PointToScreen(new Point(bar.ActualWidth/2,bar.ActualHeight/3));
                                SetCursorPos((int)over.X,(int)over.Y);
                                await Task.Delay(350);
                                await Layout();
                            }
                            finally { SetCursorPos(cursor.X,cursor.Y); }
                        }
                        Capture("open");
                        viewer.ScrollToBottom();
                        await Layout();
                        if(viewer.VerticalOffset<viewer.ScrollableHeight-pixel ||
                           table.ItemContainerGenerator.ContainerFromIndex(table.Items.Count-1) is not DataGridRow bottom ||
                           bottom.TranslatePoint(new Point(0,bottom.ActualHeight),viewport).Y>viewport.ActualHeight+pixel)
                            throw new InvalidOperationException($"{name}: cannot scroll to the final row.");
                        viewer.ScrollToTop();
                        await Layout();
                        toggle=Descendants((DataGridRow)table.ItemContainerGenerator.ContainerFromIndex(0)).OfType<Button>().Single();
                        var close=Descendants(details).OfType<Button>().Single(b=>AutomationProperties.GetName(b)=="Close details");
                        (theme=="dark"?toggle:close).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        await Layout();
                        if (details.IsVisible)
                            throw new InvalidOperationException($"{name}: the row action did not close Details.");
                        foreach (var combo in controls.OfType<ComboBox>())
                            await CheckDropDown(combo, combo.Name, theme, dpi);
                    }

                    Navigate("wallets");
                    await navigationTask;
                    await Layout();
                    var wallets = dashboard!;
                    double filterWidth=wallets.WalletSelector.ActualWidth;
                    if(wallets.CreateKey.Content as string!="Create key" || wallets.AddKeys.Style!=wallets.CreateKey.Style)
                        throw new InvalidOperationException("Wallet actions differ.");
                    await Check("wallets", wallets.WalletSelector, wallets.Records, wallets.InspectorCard,
                        269);

                    addressBookView = null;
                    Navigate("address_book");
                    await navigationTask;
                    await Layout();
                    var book = addressBookView!;
                    if(Math.Abs(book.Networks.ActualWidth-filterWidth)>1 || book.AddRecipient.Style!=wallets.AddKeys.Style)
                        throw new InvalidOperationException($"Inconsistent table toolbars: {filterWidth}, {book.Networks.ActualWidth}, {book.AddRecipient.Style==wallets.AddKeys.Style}.");
                    await Check("address-book", book.Networks, book.Contacts, book.Details,
                        269);

                    Navigate("history");
                    await navigationTask;
                    historyFilter = null;
                    historyDirection = "All";
                    await ShowHistory((request, _) => Task.FromResult(new JsonObject
                    {
                        ["entries"] = request.GetValueOrDefault("action")?.ToString() == "address_history"
                            ? new JsonArray(new JsonObject { ["txid"] = "synthetic-qa-transaction-id", ["direction"] = "Received",
                                ["amount"] = "0.001", ["state"] = "Confirmed", ["confirmations"] = 12L, ["time"] = 1765908000L })
                            : new JsonArray(),
                        ["history_limited"]=request.GetValueOrDefault("vault_id")?.ToString()==records.First(k=>Network(k.Value)=="ethereum").Key,
                        ["next"]="synthetic-page", ["scope"] = "Synthetic history"
                    }));
                    await Layout();
                    var history = transactionView!;
                    var samples=historyRows!;
                    var sample=samples.First(r=>r.Currency=="SOL");
                    samples[samples.IndexOf(sample)]=sample with { Timestamp=sample.Timestamp+100,
                        Wallet="testname", Label="Main", Fiat=PriceQuotes.Money(500,"USD"), FiatCents=500,
                        Date="2026-12-11 13:08:01",Txid="5Xg9m111111111111111111111111111k2Lpe" };
                    refreshHistorySummary?.Invoke();
                    await Layout();
                    await Check("transactions", history.Scope, history.Rows, history.Details,
                        269);
                    history.Rows.SelectedIndex=0;
                    history.SetInspector(true);
                    Navigate("wallets");
                    await navigationTask;
                    Navigate("history");
                    await navigationTask;
                    await Layout();
                    if(transactionView!.Rows.SelectedIndex!=-1 || transactionView.Details.IsVisible)
                        throw new InvalidOperationException("Transactions kept the previous selection on return.");
                    if (dpi<=168)
                    {
                        foreach(string destination in new[]{"backups","phone","starter","about","help","settings","appearance","fiat","create","import","status","recovery"})
                        {
                            Navigate(destination switch { "recovery"=>"phone", "status"=>"history", _=>destination });
                            await navigationTask;
                            await Layout();
                            if(destination=="status")
                            {
                                ShowActivityPanel("Status");
                                await Layout();
                                var panel=activityPanel ?? throw new InvalidOperationException("Missing status panel.");
                                var cards=Descendants(panel).OfType<Border>().Where(b=>b.Focusable && b.MinHeight==92).ToArray();
                                if (cards.Length==0 || cards.Length!=statusSegments.Count || cards.Any(card=>
                                    card.ToolTip!=null || Descendants(card).OfType<FrameworkElement>().Any(e=>e.ToolTip!=null)))
                                    throw new InvalidOperationException($"Missing status cards or unexpected tooltip ({cards.Length}/{statusSegments.Count}).");
                                panel.FocusStatus("other-rpc");
                                await Layout();
                            }
                            if(destination=="recovery")
                            {
                                masterPasswordConfigured = true;
                                ShowRecoveryPhrase();
                                await Layout();
                                var wizard=(WizardFlowPage)ContentHost.Content;
                                var phone=wizard.DeviceSlot.Children.OfType<ComboBox>().Single();
                                if (phone.SelectedItem is not UsbTarget || !wizard.WizardHeader.Session.IsVisible)
                                    throw new InvalidOperationException("Recovery phone or session layout missing.");
                                await CheckDropDown(phone,"recovery",theme,dpi);
                                wizard.NavigationUnlocked=true;
                            }
                            if(destination=="appearance")
                            {
                                var scroll=(ScrollViewer)PageHost.Content;
                                await CheckDropDown(Descendants(scroll).OfType<ComboBox>().First(), "appearance", theme, dpi);
                                if(scroll.ScrollableHeight>.01 || scroll.ComputedVerticalScrollBarVisibility==Visibility.Visible ||
                                   FluentTheme.NavigationFontSize!=14)
                                    throw new InvalidOperationException($"App theme: {scroll.ScrollableHeight} DIP overflow at {dpi} DPI, navigation {FluentTheme.NavigationFontSize}.");
                            }
                            if(destination=="starter")
                            {
                                var list=Descendants(ContentHost).OfType<ScrollViewer>().Single(v=>AutomationProperties.GetName(v)=="Starter checklist");
                                if(((FrameworkElement)list.Content).Margin!=new Thickness(0))
                                    throw new InvalidOperationException("Extra padding in the starter checklist.");
                            }
                            var visual=(FrameworkElement)Content;
                            var scale=VisualTreeHelper.GetDpi(visual);
                            var image=new RenderTargetBitmap((int)Math.Ceiling(visual.ActualWidth*scale.DpiScaleX),
                                (int)Math.Ceiling(visual.ActualHeight*scale.DpiScaleY),
                                scale.PixelsPerInchX,scale.PixelsPerInchY,PixelFormats.Pbgra32);
                            image.Render(visual);
                            var encoder=new PngBitmapEncoder();
                            encoder.Frames.Add(BitmapFrame.Create(image));
                            using var output=File.Create(Path.Combine(directory,$"page-{theme}-{dpi}-{destination}.png"));
                            encoder.Save(output);
                            if(destination=="status") CloseActivityPanel();
                        }
                        Navigate("wallets");await navigationTask;await Layout();
                    }
                    foreach(var where in new[]{"blank","lock"})
                    {
                        OpenStatusVisibilityMenu(where=="blank"?null:statusButtons["auto-lock"],false,
                            new Point(FooterArea.ActualWidth-40,10));
                        await Layout();
                        var menu=statusVisibilityMenu??throw new InvalidOperationException("Status menu missing.");
                        try
                        {
                            // Popups use the physical monitor DPI. Inspect the live controls
                            // there and rasterize the WPF visual at the owner window's DPI.
                            menu.UpdateLayout();
                            var scale=VisualTreeHelper.GetDpi(FooterArea);
                            var image=new RenderTargetBitmap((int)Math.Ceiling(menu.ActualWidth*scale.DpiScaleX),
                                (int)Math.Ceiling(menu.ActualHeight*scale.DpiScaleY),
                                scale.PixelsPerInchX,scale.PixelsPerInchY,PixelFormats.Pbgra32);
                            image.Render(menu);
                            var encoder=new PngBitmapEncoder();
                            encoder.Frames.Add(BitmapFrame.Create(image));
                            using var output=File.Create(Path.Combine(directory,$"status-menu-{theme}-{dpi}-{where}.png"));
                            encoder.Save(output);
                            CheckStatusMenuBounds(menu);
                        }
                        finally {menu.IsOpen=false;}
                        await Layout();
                    }
                }
            }

            File.WriteAllText(Path.Combine(directory, prefix + ".json"), JsonSerializer.Serialize(measurements));
            Application.Current.Shutdown();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            File.WriteAllText(Path.Combine(directory, prefix + ".error"), error.ToString());
            Application.Current.Shutdown(1);
        }
    }
}
