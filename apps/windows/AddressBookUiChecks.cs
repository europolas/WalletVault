using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
namespace WalletVault;
public partial class MainWindow
{
    private static void CheckSendOverviewLayout(SendCryptoView send)
    {
        if (send.OverviewRows.Children.Count != 8 || send.OverviewRows.Children.OfType<Grid>().Count() != 8)
            throw new InvalidOperationException("The transaction overview must contain eight rows without separators.");
        CheckBlockSpacing(send.OverviewRows);
        if (send.OpenBook.Content is not TextBlock { Text: "\uE77B" } contact ||
            !double.IsNaN(contact.Height) || !double.IsNaN(contact.Width))
            throw new InvalidOperationException("The Contact glyph must use the font's natural dimensions.");
        if (send.SecuritySignals.Children.Count != 3 || send.SignalsSection.Children.Count != 1)
            throw new InvalidOperationException("The send form must show the three checks without a separate title.");
    }

    private void CaptureReferenceClient(string name)
    {
        // Actual running WPF client at the reference's approximately 125% DPI.
        // Do not substitute an accessibility stress capture for this comparison.
        var client = (FrameworkElement)Content;
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)Math.Ceiling(client.ActualWidth * 1.25), (int)Math.Ceiling(client.ActualHeight * 1.25), 120, 120, System.Windows.Media.PixelFormats.Pbgra32);
        bitmap.Render(client);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(AppContext.BaseDirectory, name)); encoder.Save(file);
    }
    private async Task CheckReachable(ScrollViewer scroll, FrameworkElement element)
    {
        element.BringIntoView();
        await Dispatcher.InvokeAsync(() => UpdateLayout(), System.Windows.Threading.DispatcherPriority.ContextIdle);
        var bounds = element.TransformToAncestor(scroll).TransformBounds(new Rect(element.RenderSize));
        if (bounds.Height < 1 || bounds.Top < -1 || bounds.Bottom > scroll.ViewportHeight + 1 || bounds.Left < -1 || bounds.Right > scroll.ViewportWidth + 1)
            throw new InvalidOperationException($"Visible content is clipped: {element.Name}, {bounds}, viewport={scroll.ViewportWidth}x{scroll.ViewportHeight}.");
    }

    private static void CheckRecipientAutomation(DataGrid table)
    {
        var peer=UIElementAutomationPeer.CreatePeerForElement(table);
        var rows=peer?.GetChildren()?.OfType<DataGridItemAutomationPeer>().ToArray()??[];
        if(rows.Length==0)throw new InvalidOperationException("Saved recipients has no accessible rows.");
        foreach(var row in rows)
        {
            if(row.Item is not SavedRecipient entry||row.GetName()!=entry.AccessibleName||entry.ToString()!=entry.AccessibleName)
                throw new InvalidOperationException("The recipient row and the virtualized fallback must use the same accessible name.");
            string[] expected=[entry.Name,entry.Symbol,entry.NetworkLabel,"Address ending "+entry.Address[^6..],entry.AccessibleName];
            var cells=row.GetChildren()?.OfType<DataGridCellItemAutomationPeer>().ToArray()??[];
            if(cells.Length!=expected.Length)throw new InvalidOperationException("Saved recipient row has missing accessible cells.");
            foreach(var cell in cells)
            {
                var location=(IGridItemProvider)cell.GetPattern(PatternInterface.GridItem)!;
                string name=cell.GetName();
                if(name!=expected[location.Column]||name.Contains(entry.Address,StringComparison.Ordinal)||name.Contains(entry.Id.ToString(),StringComparison.Ordinal)||name.Contains("System.Windows",StringComparison.Ordinal))
                    throw new InvalidOperationException("A recipient cell has an unexpected or overexposed UI Automation name.");
                if(location.Column==4)
                {
                    var action=cell.GetChildren()?.SingleOrDefault(p=>p.GetAutomationControlType()==AutomationControlType.Button);
                    if(action?.GetName()!="Toggle details for "+entry.AccessibleName||action.GetPattern(PatternInterface.Invoke) is not IInvokeProvider)
                        throw new InvalidOperationException("The details button must expose its recipient context and Invoke pattern.");
                }
            }
        }
    }

    private async Task CheckRecipientDetailsActions(AddressBookView book)
    {
        var previousSelection=book.Contacts.SelectedItem;
        book.SetInspector(false);UpdateLayout();
        var firstTwo=book.Contacts.Items.Cast<SavedRecipient>().Take(2).ToArray();
        if(firstTwo.Length!=2)throw new InvalidOperationException("Details QA requires two synthetic recipients.");
        async Task Invoke(SavedRecipient entry)
        {
            var row=(DataGridRow)book.Contacts.ItemContainerGenerator.ContainerFromItem(entry);
            var button=Descendants(row).OfType<Button>().Single();
            var peer=UIElementAutomationPeer.CreatePeerForElement(button);
            if(peer?.GetPattern(PatternInterface.Invoke) is not IInvokeProvider action)
                throw new InvalidOperationException("Recipient details Invoke pattern is missing.");
            action.Invoke();
            await Dispatcher.InvokeAsync(UpdateLayout,System.Windows.Threading.DispatcherPriority.ContextIdle);
        }
        await Invoke(firstTwo[0]);
        if(!book.Details.IsVisible||book.RecipientName.Text!=firstTwo[0].Name)throw new InvalidOperationException("Recipient details did not open.");
        await Invoke(firstTwo[1]);
        if(!book.Details.IsVisible||book.RecipientName.Text!=firstTwo[1].Name)throw new InvalidOperationException("Recipient details did not switch rows.");
        await Invoke(firstTwo[1]);
        if(book.Details.IsVisible||book.DetailsColumn.ActualWidth!=0||book.DetailsGap.ActualWidth!=0)
            throw new InvalidOperationException("Repeated Invoke did not close the details and release the space.");
        book.Contacts.SelectedItem=previousSelection;
    }

    private async Task CheckSharedInspectorWidths(Action<string> save)
    {
        double previousWidth=Width,previousHeight=Height;
        int[] widths=[960,1120,1680,2200];
        string theme=FluentTheme.Dark?"dark":"light";
        async Task Settle()=>await Dispatcher.InvokeAsync(UpdateLayout,System.Windows.Threading.DispatcherPriority.ContextIdle);
        async Task<(double Window,double Content,double Panel,double Gap)[]> Measure(
            string pageName,FrameworkElement workspace,FrameworkElement list,FrameworkElement details)
        {
            var measurements=new (double Window,double Content,double Panel,double Gap)[widths.Length];
            for(int i=0;i<widths.Length;i++)
            {
                Width=widths[i];await Settle();
                var listOrigin=list.TranslatePoint(new Point(),workspace);
                var detailsOrigin=details.TranslatePoint(new Point(),workspace);
                double gap=detailsOrigin.X-listOrigin.X-list.ActualWidth;
                if(!details.IsVisible||Math.Abs(gap-TableDetails.InspectorGap(workspace.ActualWidth))>1||Math.Abs(details.ActualWidth-TableDetails.InspectorWidth(workspace.ActualWidth))>1||
                    Math.Abs(detailsOrigin.X+details.ActualWidth-workspace.ActualWidth)>1)
                    throw new InvalidOperationException($"{pageName} inspector geometry differs at {ActualWidth:F0} DIP.");
                measurements[i]=(ActualWidth,workspace.ActualWidth,details.ActualWidth,gap);
                save($"ui-wpf-inspector-{pageName}-{theme}-{widths[i]}.png");
            }
            return measurements;
        }
        try
        {
            Width=widths[0];Height=780;
            Navigate("wallets");await navigationTask;await Settle();
            var wallets=dashboard!;SetWalletInspector(true);
            var wallet=await Measure("wallets",wallets.WalletColumns,wallets.WalletWorkspace,wallets.InspectorCard);

            Width=widths[0];Navigate("address_book");await navigationTask;await Settle();
            var book=addressBookView!;book.SetInspector(true);
            var recipients=await Measure("address-book",book.Workspace,book.ListCard,book.Details);
            for(int i=0;i<widths.Length;i++)
                if(Math.Abs(wallet[i].Content-recipients[i].Content)>1||Math.Abs(wallet[i].Panel-recipients[i].Panel)>1)
                    throw new InvalidOperationException($"Wallet and recipient inspector widths differ at {wallet[i].Window:F0} DIP.");
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory,$"ui-wpf-inspector-widths-{theme}.json"),
                JsonSerializer.Serialize(widths.Select((requested,i)=>new{requested,actual=wallet[i].Window,content=wallet[i].Content,
                    wallets=wallet[i].Panel,address_book=recipients[i].Panel,wallet_gap=wallet[i].Gap,address_book_gap=recipients[i].Gap})));
        }
        finally{Width=previousWidth;Height=previousHeight;}
    }

    private async Task CheckAddressBookUi(Action<string> save)
    {
        // Metadata must load while a background scan holds the core gate.
        Navigate("wallets");addressBookView=null;await coreGate.WaitAsync();Task pending;
        try {
            NavAddressBook.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));pending=navigationTask;
            UpdateLayout();
            if(ContentHost.Content is not AddressBookView loading||loading.PageScroll.Visibility!=Visibility.Hidden||loading.EmptyCard.Visibility!=Visibility.Visible)throw new InvalidOperationException("Old Wallets/skeleton remained during Address book load.");
            await Dispatcher.InvokeAsync(()=>UpdateLayout(),System.Windows.Threading.DispatcherPriority.ContextIdle);
            save("ui-wpf-address-book-loading.png");
            await pending.WaitAsync(TimeSpan.FromSeconds(5));
        } finally {coreGate.Release();}
        await pending;
        string? previousSource = selectedId;
        double previousWidth = Width, previousHeight = Height;
        Width = 1284; Height = 793; UpdateLayout();
        foreach (var name in new[] { "Olivia Martin", "James Wilson", "Personal Monero", "Savings", "Office" })
        {
            var n = name switch { "James Wilson" => "bitcoin", "Personal Monero" => "monero", "Savings" => "solana", "Office" => "arbitrum", _ => "ethereum" };
            var file = records.Values.First(f => Network(f) == n); var a = AssetOf(file);
            string address = name == "Office" ? "0x2b6a1111111111111111111111111111111141c8" : name == "Daniel Cooper" ? "0x2b6a1111111111111111111111111111111141c8" : name == "My second wallet" ? "0x91c41111111111111111111111111111111178e2" : Text(Record(file)["address"]);
            var result = await Run(new() { ["action"] = "save_recipient", ["id"] = null, ["expected_revision"] = recipients.Revision, ["recipient"] = JsonSerializer.SerializeToNode(new { name, asset = a, address }, RecipientJson) });
            if (result == null) throw new InvalidOperationException($"Synthetic recipient save failed: {lastOperationFailure}; busy={busy}; rootExists={Directory.Exists(CoreClient.DataRoot)}; page={page}; locked={sftpLocked}");
            if (!await LoadRecipients()) throw new InvalidOperationException("Recipient reload failed.");
        }
        await CheckSharedInspectorWidths(save);
        // Shared shell measurements must be identical on every navigation page.
        Width = 1120; Height = 720;
        string? commonMetrics = null; Rect? walletActionBounds = null;double inspectorWidth=0;
        foreach (string target in new[] { "wallets", "address_book", "backups", "phone" })
        {
            Navigate(target);
            if (target == "address_book" && BackButton.Visibility != Visibility.Collapsed) throw new InvalidOperationException("Address book briefly exposes a Back button while loading.");
            await navigationTask; UpdateLayout();
            if (target == "wallets"){walletActionBounds = dashboard!.AddKeys.TransformToAncestor((FrameworkElement)Content).TransformBounds(new Rect(dashboard.AddKeys.RenderSize));SetWalletInspector(true);UpdateLayout();inspectorWidth=dashboard.InspectorCard.ActualWidth;}
            if (target == "address_book")
            {
                if(addressBookView!.Details.IsVisible)throw new InvalidOperationException("Address book initially exposed its inspector.");
                save("ui-wpf-address-book-full-width-light.png");addressBookView.SetInspector(true);UpdateLayout();
                if(Math.Abs(inspectorWidth-addressBookView.Details.ActualWidth)>.1)throw new InvalidOperationException("Wallet and recipient inspector widths differ.");
                var rect = addressBookView!.AddRecipient.TransformToAncestor((FrameworkElement)Content).TransformBounds(new Rect(addressBookView.AddRecipient.RenderSize));
                if (walletActionBounds is not { } baseline || Math.Abs(rect.Y - baseline.Y) > .1 || Math.Abs(rect.Height - baseline.Height) > .1 || Math.Abs(rect.Right - baseline.Right) > .1) throw new InvalidOperationException("Add recipient and Add keys must share top/right alignment and height.");
            }
            string metrics = JsonSerializer.Serialize(new { body=Resources["BodyFontSize"], caption=Resources["CaptionFontSize"], title=Resources["TitleFontSize"], nav=Workspace.NavigationWidth, brand=Brand.FontSize, icon=BrandIcon.Width, footer=FooterArea.Height, navHeight=NavWallets.MinHeight, padding=NavigationPane.Padding, margin=AppContent.Margin });
            commonMetrics ??= metrics;
            if (metrics != commonMetrics || Brand.Visibility != Visibility.Visible)
                throw new InvalidOperationException("Navigation changed shared scale or collapsed the default-size menu: " + target);
            save("ui-wpf-shared-scale-" + target + ".png");
            await Task.Delay(200);
            ScreenCapture.Save(this, Path.Combine(AppContext.BaseDirectory, "ui-wpf-shared-native-" + target + ".png"));
        }
        Width = 1024; UpdateLayout();
        if (Brand.Visibility != Visibility.Visible || Workspace.NavigationWidth != 184) throw new InvalidOperationException("Expanded navigation must fit a 1024-DIP display.");
        Width = 1284; Height = 793;
        // Capture the approved five-contact composition before adding picker fixtures.
        Navigate("address_book"); await navigationTask; UpdateLayout();
        var book = addressBookView!;
        if(book.Details.IsVisible)throw new InvalidOperationException("Address book must open with a full width table.");
        await CheckRowDoubleClick(book.Contacts,()=>book.Details.IsVisible,save,"address-book");
        book.SetInspector(true);UpdateLayout();
        if (book.EmptyCard.Visibility != Visibility.Collapsed || book.PageScroll.Visibility != Visibility.Visible || book.Contacts.Items.Count != 5 || Summary.Text != "5 recipients") throw new InvalidOperationException("Address book did not reload persisted recipients.");
        var nativeArrow = Descendants(book.Networks).OfType<TextBlock>().Single(t => t.Name == "ChevronIcon");
        if(Descendants(book).OfType<Button>().Any(b=>AutomationProperties.GetName(b)=="More")||!book.Delete.IsVisible)throw new InvalidOperationException("Delete recipient must be outside a More menu.");
        if (Math.Abs(book.Contacts.Columns.Sum(c => c.ActualWidth) - book.Contacts.ActualWidth) > 24)
            throw new InvalidOperationException("Recipient columns did not fill the list viewport.");
        CheckRecipientAutomation(book.Contacts);
        await CheckRecipientDetailsActions(book);
        book.SetInspector(true);UpdateLayout();
        save("ui-wpf-address-book-light.png");
        CaptureReferenceClient("ui-wpf-address-book-reference-client.png");
        await Task.Delay(200);
        ScreenCapture.Save(this, Path.Combine(AppContext.BaseDirectory,"ui-wpf-address-book-actual-light.png"));
        book.Search.Text = "Olivia"; UpdateLayout();
        if (book.Contacts.Items.Count != 1) throw new InvalidOperationException("Name search failed.");
        book.Search.Text = ""; book.Networks.SelectedValue = "monero"; UpdateLayout();
        if (book.Contacts.Items.Count != 1 || ((SavedRecipient)book.Contacts.Items[0]).Symbol != "XMR") throw new InvalidOperationException("Network filter failed.");
        book.Search.Text = "not-a-recipient"; UpdateLayout();
        if (book.Empty.Visibility != Visibility.Visible || book.Send.IsEnabled) throw new InvalidOperationException("Empty results retained an active contact action.");
        book.Search.Text = ""; book.Networks.SelectedValue = "all"; contactSearch = ""; contactNetwork = "all";
        book.Contacts.SelectedIndex = 0; UpdateLayout();
        book.Delete.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(30); UpdateLayout();
        if (PageTitle.Text != "Delete recipient?") throw new InvalidOperationException("Delete did not ask for confirmation.");
        Descendants(ContentHost).OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Cancel").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(30); UpdateLayout();
        if (ContentHost.Content != book || !book.AddRecipient.IsVisible || recipients.Entries.Length != 5)
            throw new InvalidOperationException("Cancel delete lost the address book or its Add action.");
        book.Contacts.SelectedIndex = 0; UpdateLayout();
        book.Delete.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(30);
        Navigate("address_book"); await navigationTask; await Task.Delay(30);
        book = addressBookView!;
        if (recipients.Entries.Length != 5 || ContentHost.Content != book)
            throw new InvalidOperationException("Navigating away from delete did not cancel it safely.");
        var olivia = recipients.Entries.Single(e => e.Name == "Olivia Martin");
        ShowRecipientEditor(olivia); UpdateLayout(); save("ui-wpf-address-book-edit.png");
        var input = Descendants(ContentHost).OfType<TextBox>().Single(t => AutomationProperties.GetName(t) == "Name"); input.Text = "Olivia edited";
        var editorCard = Descendants(ContentHost).OfType<Border>().Single(b => b.Style == FindResource("Card"));
        var editorButtons = Descendants(editorCard).OfType<Button>();
        var saveButton = editorButtons.Single(b => AutomationProperties.GetName(b) == "Save recipient");
        var cancelButton = editorButtons.Single(b => AutomationProperties.GetName(b) == "Cancel");
        if (saveButton.Parent is not WrapPanel actions || cancelButton.Parent != actions || actions.Margin != VerticalBlockPanel.Before)
            throw new InvalidOperationException("Keep the editor actions together inside the recipient card.");
        saveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var until = System.Diagnostics.Stopwatch.StartNew();
        while ((busy || ContentHost.Content is not AddressBookView) && until.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(20);
        await navigationTask;
        if (recipients.Entries.Single(e => e.Id == olivia.Id).Name != "Olivia edited") throw new InvalidOperationException("Edit did not persist.");
        var reverted = await Run(new() { ["action"]="save_recipient",["id"]=olivia.Id,["expected_revision"]=recipients.Revision,["recipient"]=JsonSerializer.SerializeToNode(new { name="Olivia Martin",asset=olivia.Asset,address=olivia.Address },RecipientJson) });
        if (reverted == null || !await LoadRecipients()) throw new InvalidOperationException("Edit restore failed.");
        foreach (var extra in new[] { ("Daniel Cooper", "0x2b6a1111111111111111111111111111111141c8"), ("My second wallet", "0x91c41111111111111111111111111111111178e2") })
        {
            var result = await Run(new() { ["action"]="save_recipient",["id"]=null,["expected_revision"]=recipients.Revision,["recipient"]=JsonSerializer.SerializeToNode(new{name=extra.Item1,asset=olivia.Asset,address=extra.Item2},RecipientJson) });
            if(result==null || !await LoadRecipients()) throw new InvalidOperationException("Additional picker recipient failed.");
        }
        // Two lookalike EVM addresses on different chains must remain distinct.
        if (olivia.Asset.Matches(new RecipientAsset("base","ETH",null,18))) throw new InvalidOperationException("Different EVM chain matched a saved recipient.");
        if (olivia.Asset.Matches(new RecipientAsset("ethereum","USDC","0x1111111111111111111111111111111111111111",6))) throw new InvalidOperationException("Different asset matched.");
        var listener = new TcpListener(IPAddress.Loopback,0); listener.Start();
        int port=((IPEndPoint)listener.LocalEndpoint).Port; using var stopping=new CancellationTokenSource();
        var rpc = Task.Run(async () =>
        {
            try { while (!stopping.IsCancellationRequested) {
                using var client=await listener.AcceptTcpClientAsync(stopping.Token); using var stream=client.GetStream();
                var data=new List<byte>(); var one=new byte[1];
                while (data.Count<16384) { if(await stream.ReadAsync(one,stopping.Token)==0)break;data.Add(one[0]); if(data.Count>=4 && data.TakeLast(4).SequenceEqual(new byte[]{13,10,13,10}))break; }
                string header=Encoding.ASCII.GetString(data.ToArray());
                int length=int.Parse(header.Split("\r\n").Single(l=>l.StartsWith("Content-Length:",StringComparison.OrdinalIgnoreCase)).Split(':')[1].Trim());
                var body=new byte[length]; await stream.ReadExactlyAsync(body,stopping.Token); var method=JsonNode.Parse(body)!["method"]!.GetValue<string>();
                object value=method switch { "getGenesisHash"=>"5eykt4UsFv8P8NJdTREpY1vzqKqZKvdpKuc147dw2N9d", "getSignaturesForAddress"=>new[]{new{signature="99eUso3aSbE9tqGSTXzo3TLfKb9RkMTURrHKQ1K7Zh3BbeqPevr5E1iCbpTjqHuTFLtfxTTD5ekfVuZFzQyEQf8",slot=4,err=(object?)null,blockTime=1700000000,confirmationStatus="finalized"}}, "getTransaction"=>new{transaction=new{message=new{accountKeys=new[]{new{pubkey="other"},new{pubkey="AKnL4NNf3DGWZJS6cPknBuEGnVsV4A4m5tgebLHaRSZ9"}}}},meta=new{preBalances=new[]{1,500000},postBalances=new[]{1,1000000},fee=5000}}, "getLatestBlockhash"=>new {value=new {blockhash="11111111111111111111111111111111",lastValidBlockHeight=1000}}, "getFeeForMessage"=>new {value=5000}, "getBalance"=>new {value=2500000000L}, "eth_blockNumber"=>"0x0","eth_getLogs"=>Array.Empty<object>(),"eth_getBlockByNumber"=>new{timestamp="0x6553f100",transactions=Array.Empty<object>()},"eth_chainId"=>"0x1","eth_getBalance"=>"0x22002604f3b50000","eth_getTransactionCount"=>"0x0","eth_gasPrice"=>"0x3b9aca00","eth_estimateGas"=>"0x5208","eth_getCode"=>"0x",_=>throw new InvalidOperationException("Unexpected mock RPC: "+method) };
                var response=Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new{jsonrpc="2.0",id=1,result=value}));
                await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: "+response.Length+"\r\nConnection: close\r\n\r\n"),stopping.Token);await stream.WriteAsync(response,stopping.Token);
            }} catch(OperationCanceledException){} catch(SocketException)when(stopping.IsCancellationRequested){}
        });
        var oldProvider=providers.GetValueOrDefault("ethereum");
        try
        {
            providers["ethereum"]=new ProviderConnection{ProviderId="custom",Endpoint="http://127.0.0.1:"+port};
            selectedId=records.First(kv=>Network(kv.Value)=="ethereum").Key;
            string previousFiat=FluentTheme.FiatCurrency;FluentTheme.SetFiatCurrency("USD",false);
            prices.SeedForUiChecks(NativeAsset("ethereum"), 2000m, 1800m);
            await OpenSendCrypto(); UpdateLayout(); var send=sendView!;
            CheckSendOverviewLayout(send);
            send.OpenBook.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); UpdateLayout();
            if(send.SourceAddress.Address!=Text(Record(Selected!)["address"]) || send.SourceNetwork.Text!="Ethereum (ETH)" || !send.SourceBalance.Text.StartsWith("2.45")) throw new InvalidOperationException("Exact sender details/current RPC balance missing: "+send.SourceBalance.Text + "; " + send.Problem.Text);
            if(send.Contacts.Items.Count!=3 || send.Contacts.Items.Cast<SavedRecipient>().Any(e=>e.Asset.Network!="ethereum")) throw new InvalidOperationException("Picker includes incompatible recipients.");
            if (send.SourceBalance.FontSize != send.SourceNetwork.FontSize || send.SourceBalance.FontWeight != FontWeights.Bold)
                throw new InvalidOperationException("Balance must use the regular value size and bold weight.");
            if (send.OpenBook.ActualWidth != 40 || AutomationProperties.GetName(send.OpenBook) != "Address book" || Descendants(send.OpenBook).OfType<TextBlock>().Any(t => t.Text == "Address book"))
                throw new InvalidOperationException("Address book shortcut must contain only its accessible icon.");
            send.PageScroll.ScrollToTop(); send.ArrangeForViewport(); UpdateLayout();
            if (send.Stacked || Grid.GetRow(send.Picker) != 0 || send.PageScroll.ScrollableHeight > 1)
                throw new InvalidOperationException($"Reference payment must show both complete cards: stacked={send.Stacked}, scroll={send.PageScroll.ScrollableHeight}.");
            var selectedItem = (ListBoxItem)send.Contacts.ItemContainerGenerator.ContainerFromItem(send.Contacts.SelectedItem);
            var pickerText = Descendants(selectedItem).OfType<TextBlock>().ToArray();
            if (pickerText.Any(t => t.Text is "✓" or "\uE77B") ||
                pickerText.Single(t => t.Text == olivia.PickerCaption).Foreground != FindResource("TextBrush"))
                throw new InvalidOperationException("Use the primary text brush for the selected address and omit recipient glyphs.");
            save("ui-wpf-send-picker-light.png"); CaptureReferenceClient("ui-wpf-send-reference-client.png"); await Task.Delay(200); ScreenCapture.Save(this,Path.Combine(AppContext.BaseDirectory,"ui-wpf-send-picker-actual-light.png"));
            send.UseAddress.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if(send.RecipientAddress.Text!=olivia.Address || send.Picker.Visibility!=Visibility.Collapsed || send.Continue.IsEnabled) throw new InvalidOperationException("Full destination copy/amount gate failed.");
            var sendingContact=recipients.Entries.Single(e=>e.Name=="Savings");
            prices.SeedForUiChecks(NativeAsset("solana"),100m,90m);
            foreach(var pair in records.Where(k=>Network(k.Value)=="solana")){balances[pair.Key]="0.125 SOL";balanceTimes[pair.Key]=DateTimeOffset.UtcNow;}
            // One SOL key is present in the shared fixture. Add an in-memory
            // second public record to exercise the actual multi-wallet route.
            string chooserFixtureId=Guid.NewGuid().ToString();
            records[chooserFixtureId]=(JsonObject)records.First(k=>Network(k.Value)=="solana").Value.DeepClone();
            balances[chooserFixtureId]="0.125 SOL";balanceTimes[chooserFixtureId]=DateTimeOffset.UtcNow;
            await SendToContact(sendingContact);
            await Dispatcher.InvokeAsync(()=>UpdateLayout(),System.Windows.Threading.DispatcherPriority.ContextIdle);
            await Dispatcher.InvokeAsync(()=>UpdateLayout(),System.Windows.Threading.DispatcherPriority.ContextIdle);
            if(page!="choose_sender"||!Descendants(ContentHost).OfType<DataGrid>().Any(g=>g.Items.Count>=2)||!Descendants(ContentHost).OfType<TextBox>().Any(t=>t.IsReadOnly&&t.Text==sendingContact.Address))throw new InvalidOperationException("Sending wallet chooser lacks compatible keys / full recipient address.");
            var rendered=Descendants(ContentHost).OfType<TextBlock>().Select(t=>t.Text).ToArray();
            if(!rendered.Contains("$12.50")||!rendered.Contains("0.125 SOL")||!rendered.Contains("Wallet"))throw new InvalidOperationException("Sending wallet table values are not visibly rendered.");
            var chooserTable=Descendants(ContentHost).OfType<DataGrid>().Single();
            var chooserSurface=Descendants(ContentHost).OfType<Grid>().Single(g=>g.Tag as string=="sender_table_surface");
            if(chooserSurface.Clip is not System.Windows.Media.RectangleGeometry clip||clip.RadiusX!=7||chooserTable.RowHeight!=chooserTable.ColumnHeaderHeight||chooserTable.CanUserResizeRows)throw new InvalidOperationException("Sending chooser does not use the canonical clipped table surface.");
            if(Descendants(chooserTable).OfType<DataGridCell>().Any(c=>c.Focusable||c.FocusVisualStyle!=null))throw new InvalidOperationException("Sending chooser has cell focus.");
            save("ui-wpf-choose-sending-wallet-light.png");
            double chooserWidth=Width,chooserHeight=Height;
            foreach(bool chooserDark in new[]{false,true})foreach(double chooserScale in new[]{1d,1.5,2.25}) {
                FluentTheme.Apply(this,chooserDark,false);TextScale.Apply(this,chooserScale);AdaptNavigation();Width=1120;Height=720;
                await Dispatcher.InvokeAsync(()=>UpdateLayout(),System.Windows.Threading.DispatcherPriority.ContextIdle);
                if(chooserSurface.Clip is not System.Windows.Media.RectangleGeometry c||c.RadiusX!=7||chooserTable.RowHeight!=chooserTable.ColumnHeaderHeight)throw new InvalidOperationException("Sending table corners / rows changed under theme or scale.");
                save("ui-wpf-choose-sending-wallet-"+(chooserDark?"dark":"light")+"-"+(int)(chooserScale*100)+".png");
            }
            TextScale.Apply(this,1);FluentTheme.Apply(this,false,false);Width=chooserWidth;Height=chooserHeight;AdaptNavigation();
            await Dispatcher.InvokeAsync(()=>UpdateLayout(),System.Windows.Threading.DispatcherPriority.ContextIdle);
            var chooser=Descendants(ContentHost).OfType<DataGrid>().Single();
            if(chooser.Items.Cast<SenderChoice>().Any(c=>c.Crypto!="0.125 SOL"||c.Fiat!="$12.50"))throw new InvalidOperationException("Chooser crypto / selected fiat balances are missing.");
            records.Remove(chooserFixtureId);balances.Remove(chooserFixtureId);balanceTimes.Remove(chooserFixtureId);
            selectedId=records.First(kv=>Network(kv.Value)=="ethereum").Key;await OpenSendCrypto();send=sendView!;
            // The visual reference intentionally uses the source address for Olivia.
            // Fee estimation must use another destination: native core rejects self-transfers.
            if(send.Max.IsEnabled)throw new InvalidOperationException("Max requires a valid recipient.");
            send.RecipientAddress.Text = recipients.Entries.Single(e => e.Name == "Daniel Cooper").Address;
            await sendRecipientTask.WaitAsync(TimeSpan.FromSeconds(8));
            if(!send.Max.IsEnabled||send.Continue.IsEnabled)throw new InvalidOperationException("A valid recipient should enable Max without an amount.");
            string originalAmount=send.Amount.Text;
            send.Max.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if(send.Max.IsEnabled||send.Continue.IsEnabled||send.Amount.Text!=originalAmount)
                throw new InvalidOperationException("Fetching the fee for Max should block review and preserve the draft.");
            await sendMaxTask.WaitAsync(TimeSpan.FromSeconds(15));
            if(send.Amount.Text!="2.4499748"||!send.Continue.IsEnabled)throw new InvalidOperationException("Recipient-only ETH Max did not reserve the verified network fee.");
            save("ui-wpf-send-max-without-amount-light.png");
            send.Amount.Text = "0.01";
            if(send.Max.IsEnabled)throw new InvalidOperationException("Max was enabled before the ETH fee returned.");
            send.Max.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if(send.Amount.Text!="0.01")throw new InvalidOperationException("Max overwrote the amount while the fee was unknown.");
            await sendFeeTask;
            if(!send.Max.IsEnabled)throw new InvalidOperationException("A verified ETH quote did not enable Max.");
            send.Max.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await sendMaxTask.WaitAsync(TimeSpan.FromSeconds(10));await sendFeeTask;
            if (send.Amount.Text!="2.4499748" || !send.FeeHint.Text.StartsWith("Network fee: 0.0000252 ETH"))
                throw new InvalidOperationException("Max did not subtract an actual estimated native fee: " + send.Amount.Text + "; " + lastOperationFailure + "; " + send.Problem.Text + "; " + Status.Text);
            TextBlock Signal(string key)=>Descendants(send.SecuritySignals).OfType<TextBlock>()
                .Single(t=>AutomationProperties.GetAutomationId(t)=="Security signal "+key);
            void AssertSignal(string key, string name, bool passed)
            {
                var signal=Signal(key);
                var peer=System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(signal);
                bool green=ReferenceEquals(signal.Foreground,send.FindResource("SuccessBrush"));
                if (signal.Text!=name || peer?.GetName()!=name || peer.GetHelpText().Length==0 || green!=passed)
                    throw new InvalidOperationException("Screen-reader signal differs from the visual state for "+key);
            }
            send.Amount.Text="0";
            AssertSignal("network","Mainnet network verified",true);
            AssertSignal("recipient","Recipient address format checked",true);
            AssertSignal("amount","Amount and fee coverage not confirmed",false);
            send.RecipientAddress.Text="invalid";
            await sendRecipientTask.WaitAsync(TimeSpan.FromSeconds(8));
            AssertSignal("recipient","Recipient check not passed",false);
            AssertSignal("amount","Amount and fee coverage not confirmed",false);
            save("ui-wpf-send-signals-invalid-recipient.png");
            send.RecipientAddress.Text=send.SourceAddress.Address;
            await sendRecipientTask.WaitAsync(TimeSpan.FromSeconds(8));
            AssertSignal("recipient","Recipient check not passed",false);
            if (!send.RecipientProblem.Text.Contains("source wallet")) throw new InvalidOperationException("Missing self-send error.");
            send.RecipientAddress.Text=recipients.Entries.Single(e=>e.Name=="Daniel Cooper").Address;
            await sendRecipientTask.WaitAsync(TimeSpan.FromSeconds(8));
            AssertSignal("recipient","Recipient address format checked",true);
            send.Amount.Text="5";
            AssertSignal("amount","Amount and fee coverage not confirmed",false);
            save("ui-wpf-send-signals-insufficient-balance.png");
            send.Amount.Text="0.01"; await sendFeeTask;
            AssertSignal("amount","Amount and fee covered by balance",true);
            var overviewTexts=Descendants(send).OfType<TextBlock>().ToArray();
            foreach(string label in new[]{"Balance","Amount","Estimated fee","Estimated received"})if(!overviewTexts.Any(t=>AutomationProperties.GetAutomationId(t)=="Overview "+label+" fiat"&&t.IsVisible&&t.Text.Contains("$")))throw new InvalidOperationException("Send overview is missing fiat for "+label);
            if(overviewTexts.Where(t=>AutomationProperties.GetAutomationId(t).StartsWith("Security signal ")).Any(t=>!ReferenceEquals(t.Foreground,send.FindResource("SuccessBrush"))))throw new InvalidOperationException("Successful checks do not have green security signals.");
            save("ui-wpf-send-overview-verified-light.png");
            // Keep the entire native window inside the remote desktop before PrintWindow.
            // WPF does not always paint off-screen compositor tiles on this host.
            double referenceWidth=Width,referenceHeight=Height;Width=1120;Height=720;Left=0;Top=0;
            foreach(bool overviewDark in new[]{false,true}){FluentTheme.SetMode(this,overviewDark?"dark":"light",false);await Dispatcher.InvokeAsync(()=>UpdateLayout(),System.Windows.Threading.DispatcherPriority.ContextIdle);await Task.Delay(500);if(((System.Windows.Media.SolidColorBrush)send.SourceCard.Background).Color!=((System.Windows.Media.SolidColorBrush)FindResource("CardBrush")).Color)throw new InvalidOperationException("Send surface retained the previous theme.");var bounds=send.Overview.TransformToAncestor(send).TransformBounds(new Rect(send.Overview.RenderSize));if(bounds.Right>send.ActualWidth+1)throw new InvalidOperationException("Send overview is outside the page viewport.");ScreenCapture.Save(this,Path.Combine(AppContext.BaseDirectory,"ui-wpf-send-reference-native-"+(overviewDark?"dark":"light")+".png"));}FluentTheme.SetMode(this,"light",false);Width=referenceWidth;Height=referenceHeight;

            send.SetQuoteLoading(true);UpdateLayout();if(send.ConversionCard.IsVisible||send.RefreshQuote.IsVisible||!send.SecuritySignals.IsVisible||!Descendants(send.SourceCard).Contains(send.SecuritySignals))throw new InvalidOperationException("Approved send layout has hidden controls or misplaced signals.");save("ui-wpf-send-quote-loading.png");send.SetQuoteLoading(false);

            send.AmountUnit.SelectedItem = "USD";
            if (send.Amount.Text != "20") throw new InvalidOperationException("Fiat mode changed the crypto amount.");
            send.Amount.Text = "40"; await sendFeeTask;
            if (!send.CryptoEquivalent.Text.StartsWith("0.02 ETH") || send.FiatEquivalent.Text!="≈ $40.00"||send.AmountUnit.Items.Count!=2) throw new InvalidOperationException("Exact fiat conversion failed.");
            send.Max.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await sendMaxTask.WaitAsync(TimeSpan.FromSeconds(15));await sendFeeTask;
            if(send.AmountUnit.SelectedItem as string!="USD"||send.Amount.Text!="4899.94")throw new InvalidOperationException("Fee refinement changed Max unit or exceeded the fiat limit.");
            send.Amount.Text="40.00";await sendFeeTask;
            for(int restore=0;restore<2;restore++){
                await sendRecipientTask.WaitAsync(TimeSpan.FromSeconds(8));
                await sendFeeTask.WaitAsync(TimeSpan.FromSeconds(10));
                if(!send.Continue.IsEnabled)throw new InvalidOperationException("The fee quote did not enable the restored review action.");
                send.Continue.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                for(int wait=0;wait<200&&backInteraction==null;wait++)await Task.Delay(30);
                if(backInteraction==null)throw new InvalidOperationException("Prepared review did not open: enabled="+send.Continue.IsEnabled+", problem="+send.Problem.Text+", title="+PageTitle.Text+", status="+Status.Text);
                await Dispatcher.InvokeAsync(()=>UpdateLayout(),System.Windows.Threading.DispatcherPriority.ContextIdle);
                if (ContentHost.Content is not WizardFlowPage reviewWizard) throw new InvalidOperationException("Payment review did not use the shared wizard.");
                reviewWizard.Back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                for(int wait=0;wait<200&&(ReferenceEquals(send,sendView)||backInteraction!=null);wait++)await Task.Delay(30);
                await navigationTask;send=sendView!;await sendFeeTask;
                if(send.Amount.Text!="40.00"||send.AmountUnit.SelectedItem as string!="USD"||send.RecipientAddress.Text!=recipients.Entries.Single(e=>e.Name=="Daniel Cooper").Address||InfoBar.IsVisible||ErrorOverlay.IsVisible)throw new InvalidOperationException("Back lost the entered draft or opened an error prompt.");
                save("ui-wpf-send-review-return-"+restore+".png");
            }
            send.AmountUnit.SelectedItem = "ETH";
            if (send.Amount.Text != "0.02") throw new InvalidOperationException("Crypto units did not survive fiat toggles.");
            foreach(var currency in new[]{"EUR","GBP"}){
                FluentTheme.SetFiatCurrency(currency,false);prices.SeedForUiChecks(NativeAsset("ethereum"),2000m,1800m,new Dictionary<string,decimal>{{"GBP",1600m}});
                await OpenSendCrypto();send=sendView!;send.RecipientAddress.Text=recipients.Entries.Single(e=>e.Name=="Daniel Cooper").Address;
                send.Amount.Text="0.01";await sendFeeTask;
                if(!send.AmountUnit.Items.Cast<string>().SequenceEqual(new[]{"ETH",currency}))throw new InvalidOperationException("Send offers unrelated fiat currencies");
                send.AmountUnit.SelectedItem=currency;
                string expected=currency=="EUR"?"18":"16";
                if(send.Amount.Text!=expected)throw new InvalidOperationException("Selected fiat conversion is incorrect");
                send.Amount.Text="32";await sendFeeTask;
                if(currency=="GBP"&&send.CryptoEquivalent.Text!="0.02 ETH")throw new InvalidOperationException("GBP entry did not update crypto units");
                prices.SeedForUiChecks(NativeAsset("ethereum"),2000m,1800m,new Dictionary<string,decimal>{{"GBP",800m}});
                send.RefreshQuote.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await sendFeeTask;
                if(currency=="GBP"&&(send.Amount.Text!="32"||send.CryptoEquivalent.Text!="0.04 ETH"))throw new InvalidOperationException("Refreshing GBP changed the entered fiat value or kept stale crypto units");
                UpdateLayout();save("ui-wpf-send-selected-fiat-"+currency+".png");
            }
            prices.SeedForUiChecks(NativeAsset("ethereum"),2000m,1800m);await OpenSendCrypto();send=sendView!;
            send.AmountUnit.SelectedItem="GBP";
            if(send.AmountUnit.SelectedItem as string!="ETH"||send.FiatEquivalent.Text!="—")throw new InvalidOperationException("Missing selected fiat quote became zero or selectable");
            FluentTheme.SetFiatCurrency(previousFiat,false);await OpenSendCrypto();send=sendView!;
            send.RecipientAddress.Text=recipients.Entries.Single(e=>e.Name=="Daniel Cooper").Address;
            await sendRecipientTask.WaitAsync(TimeSpan.FromSeconds(8));
            send.Amount.Text = "0.01"; await sendFeeTask; if(!send.Continue.IsEnabled)throw new InvalidOperationException("Valid payment remains disabled.");
            send.RecipientAddress.Text="0x1111111111111111111111111111111111111111";
            if(send.SelectedName.Visibility!=Visibility.Collapsed)throw new InvalidOperationException("Edited address retained misleading saved-recipient identity.");
            send.OpenBook.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));send.UseAddress.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            save("ui-wpf-send-selected-light.png");
            foreach(bool dark in new[]{true,false}) { FluentTheme.Apply(this,dark,false); Navigate("address_book");await navigationTask;UpdateLayout();save("ui-wpf-address-book-"+(dark?"dark":"light-picker-context")+".png");await OpenSendCrypto();sendView!.SetPickerVisible(true);UpdateLayout();save("ui-wpf-send-picker-"+(dark?"dark":"light")+".png"); }
            foreach (double factor in new[] { 1d, 1.5, 2.25 })
            {
                TextScale.Apply(this, factor); Width = 960; Height = 720;
                await OpenSendCrypto(); UpdateLayout(); var compact = sendView!;
                if (compact.PageScroll.ScrollableWidth > 1 || factor == 1 && compact.PageScroll.ScrollableHeight > 1)
                    throw new InvalidOperationException("The default payment form should fit, with vertical scrolling available for larger text.");
                foreach (var element in new FrameworkElement[] { compact.SourceAddress, compact.SourceBalance, compact.RecipientAddress, compact.Amount, compact.Continue })
                    await CheckReachable(compact.PageScroll, element);
                foreach (var button in new[] { NavWallets, NavAddressBook, NavTransactions, NavBackups, NavPhone, NavStarter, NavAbout, NavHelp, NavSettings }) CheckNavigationLabel(button);
                if (Descendants(FooterStates).OfType<TextBlock>().Any(t=>t.FontSize>13.81))
                    throw new InvalidOperationException("Footer text escaped the compact status bar scale.");
                if (compact.SourceAddress.Address != Text(Record(Selected!)["address"]))
                    throw new InvalidOperationException("Sender address must remain complete and selectable.");
                if (Math.Abs(compact.OpenBook.ActualHeight-compact.RecipientAddress.ActualHeight)>1 ||
                    Math.Abs(compact.AmountUnit.ActualHeight-compact.Amount.ActualHeight)>1 ||
                    Math.Abs(compact.AmountUnit.ActualHeight-compact.Max.ActualHeight)>1)
                    throw new InvalidOperationException("Companion actions do not match their input heights.");
                save("ui-wpf-send-fixed-"+factor+".png");
                var sourceBounds = compact.SourceCard.TransformToAncestor(compact.Columns).TransformBounds(new Rect(compact.SourceCard.RenderSize));
                var overviewBounds = compact.Overview.TransformToAncestor(compact.Columns).TransformBounds(new Rect(compact.Overview.RenderSize));
                compact.OpenBook.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); UpdateLayout();
                if (!compact.Picker.IsVisible || compact.Overview.IsVisible || !compact.SourceCard.IsVisible ||
                    compact.SourceCard.TransformToAncestor(compact.Columns).TransformBounds(new Rect(compact.SourceCard.RenderSize)) != sourceBounds ||
                    compact.Picker.TransformToAncestor(compact.Columns).TransformBounds(new Rect(compact.Picker.RenderSize)) != overviewBounds)
                    throw new InvalidOperationException("Choosing a recipient must replace only the overview without moving either card.");
                foreach (var element in new FrameworkElement[] { compact.Search, compact.UseAddress, compact.CancelPicker }) await CheckReachable(compact.PageScroll, element);
                save("ui-wpf-send-picker-fixed-"+factor+".png");
                compact.CancelPicker.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); UpdateLayout();
                if (compact.Picker.IsVisible || !compact.Overview.IsVisible ||
                    compact.SourceCard.TransformToAncestor(compact.Columns).TransformBounds(new Rect(compact.SourceCard.RenderSize)) != sourceBounds ||
                    compact.Overview.TransformToAncestor(compact.Columns).TransformBounds(new Rect(compact.Overview.RenderSize)) != overviewBounds)
                    throw new InvalidOperationException("Closing the picker changed the payment layout.");
                save("ui-wpf-send-minimum-" + factor + ".png");
            }
            TextScale.Apply(this,1);Width=1120;Height=720;
            var solProvider=providers.GetValueOrDefault("solana");
            try {
                FluentTheme.SetFiatCurrency("USD",false);providers["solana"]=new ProviderConnection{ProviderId="custom",Endpoint="http://127.0.0.1:"+port};
                var saved=await Run(new(){["action"]="save_recipient",["id"]=null,["expected_revision"]=recipients.Revision,["recipient"]=JsonSerializer.SerializeToNode(new{name="Authorized SOL test recipient",asset=NativeAsset("solana"),address="2upYfxRAx5t6NBCnpXDNq5TfcigMdi87oCYpng2zTdwn"},RecipientJson)});
                if(saved==null||!await LoadRecipients())throw new InvalidOperationException("SOL picker fixture failed.");
                selectedId=records.First(k=>Network(k.Value)=="solana").Key;prices.SeedForUiChecks(NativeAsset("solana"),100m,90m);
                await OpenSendCrypto();var sol=sendView!;
                sol.RecipientAddress.Text="2upYfxRAx5t6NBCnpXDNq5TfcigMdi87oCYpng2zTdwn";
                await sendRecipientTask.WaitAsync(TimeSpan.FromSeconds(8));
                if(!sol.Max.IsEnabled||sol.Continue.IsEnabled)throw new InvalidOperationException("A valid SOL recipient alone should enable Max.");
                sol.Max.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await sendMaxTask.WaitAsync(TimeSpan.FromSeconds(10));
                if(sol.Amount.Text!="2.499995"||!sol.Continue.IsEnabled)throw new InvalidOperationException("SOL Max did not reserve the verified network fee.");
                for(int i=1;i<=50;i++){
                    sol.RecipientAddress.Text="2upYfxRAx5t6NBCnpXDNq5TfcigMdi87oCYpng2zTdwn";
                    if(i%3==0){
                        sol.OpenBook.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));sol.Contacts.SelectedItem=recipients.Entries.Single(r=>r.Name=="Authorized SOL test recipient");UpdateLayout();
                        var item=(ListBoxItem)sol.Contacts.ItemContainerGenerator.ContainerFromItem(sol.Contacts.SelectedItem);
                        sol.Contacts.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice,Environment.TickCount,System.Windows.Input.MouseButton.Left){RoutedEvent=Control.MouseDoubleClickEvent,Source=item});
                        if(sol.Picker.IsVisible||sol.RecipientAddress.Text!="2upYfxRAx5t6NBCnpXDNq5TfcigMdi87oCYpng2zTdwn")throw new InvalidOperationException("Double-click did not choose and close the recipient picker.");
                    }
                    await sendRecipientTask.WaitAsync(TimeSpan.FromSeconds(8));
                    sol.AmountUnit.SelectedItem=i%2==0?"USD":"SOL";sol.Amount.Text=i%2==0?"0.0"+(i%5+1):"0.0000"+(i%5+1);await sendFeeTask;
                    if(!sol.Continue.IsEnabled||!sol.FeeHint.Text.StartsWith("Network fee:")||sol.FiatEquivalent.Text.Contains("unavailable"))throw new InvalidOperationException("SOL/fiat form regression on case "+i+": "+sol.Problem.Text);
                }
                save("ui-wpf-sol-fifty-form-cases.png");
                historyFilter=selectedId;await ShowHistory();UpdateLayout();
                var transactionRows=Descendants(ContentHost).OfType<DataGrid>().Single().Items.Cast<HistoryRow>().ToArray();
                if(transactionRows.Length!=1||transactionRows[0].Direction!="Received"||!transactionRows[0].State.StartsWith("Confirmed")||transactionRows[0].Amount!="0.0005"||transactionRows[0].Currency!="SOL")throw new InvalidOperationException("Production history read / native transaction table lost the public incoming payment.");
                save("ui-wpf-transactions-filtered-light.png");historyFilter=null;
            }finally{if(solProvider==null)providers.Remove("solana");else providers["solana"]=solProvider;FluentTheme.SetFiatCurrency(previousFiat,false);}
            TextScale.Apply(this,1); Width = 1284; Height = 793;
        }
        finally { if(oldProvider==null)providers.Remove("ethereum");else providers["ethereum"]=oldProvider;stopping.Cancel();listener.Stop();await rpc; }
        Navigate("address_book"); await navigationTask; var beforeDelete = addressBookView!;
        var last = recipients.Entries.Last(); beforeDelete.Contacts.SelectedItem = last;
        beforeDelete.Delete.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Dispatcher.InvokeAsync(UpdateLayout,System.Windows.Threading.DispatcherPriority.ContextIdle);
        if(PageTitle.Text!="Delete recipient?")throw new InvalidOperationException("Delete did not show its confirmation.");
        Descendants(ContentHost).OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Delete recipient").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var deleteWait = System.Diagnostics.Stopwatch.StartNew();
        while ((busy || ReferenceEquals(addressBookView, beforeDelete) || ContentHost.Content is not AddressBookView || recipients.Entries.Any(e=>e.Id==last.Id)) && deleteWait.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(20);
        await navigationTask;
        if (!await LoadRecipients() || recipients.Entries.Any(e=>e.Id==last.Id)) throw new InvalidOperationException("Confirmed UI delete did not persist: " + lastOperationFailure);
        foreach (double factor in new[] { 1d, 1.5, 2.25 })
        {
            TextScale.Apply(this, factor); Width = 900; Height = 640;
            Navigate("address_book"); await navigationTask; UpdateLayout();
            var detail = addressBookView!;
            detail.Contacts.SelectedIndex = 0;
            detail.SetInspector(true);
            UpdateLayout();
            if (detail.PageScroll.ScrollableHeight > 1 || detail.PageScroll.ScrollableWidth > 1 || detail.PageScroll.VerticalScrollBarVisibility != ScrollBarVisibility.Disabled || !Descendants(detail.Details).OfType<ScrollViewer>().Any())
                throw new InvalidOperationException("Only the recipient details viewport may scroll.");
            var infoBottom = detail.Information.TransformToAncestor(detail.DetailLayout).Transform(new Point(0, detail.Information.ActualHeight)).Y;
            var actionsTop = detail.Actions.TransformToAncestor(detail.DetailLayout).Transform(new Point()).Y;
            if (infoBottom > actionsTop + 1) throw new InvalidOperationException("Compact recipient information overlaps its actions.");
            if (detail.Stacked || Grid.GetRow(detail.Details) != 0 || Grid.GetColumn(detail.Details) != 2)
                throw new InvalidOperationException("Address book inspector moved below its list.");
            var inspectorBounds = detail.Details.TransformToAncestor(detail.PageScroll).TransformBounds(new Rect(detail.Details.RenderSize));
            if (inspectorBounds.Left < 0 || inspectorBounds.Right > detail.PageScroll.ViewportWidth + 1 || detail.PageScroll.ScrollableWidth > 1)
                throw new InvalidOperationException("Right inspector moved outside the horizontal viewport.");
            // The name stays in the fixed header above the details scroller.
            await CheckReachable(detail.PageScroll, detail.RecipientName);
            foreach (var element in new FrameworkElement[] { detail.Network, detail.Address, detail.Send, detail.Edit, detail.Delete })
                await CheckReachable(Descendants(detail.Details).OfType<ScrollViewer>().Single(), element);
            detail.PageScroll.ScrollToTop(); UpdateLayout();
            save("ui-wpf-address-book-minimum-" + factor + ".png");
        }
        TextScale.Apply(this,1); Width = 1284; Height = 793;

        foreach(var entry in recipients.Entries.ToArray()) { var removed=await Run(new(){["action"]="delete_recipient",["id"]=entry.Id,["expected_revision"]=recipients.Revision});if(removed==null||!await LoadRecipients())throw new InvalidOperationException("Synthetic cleanup failed."); }
        Width = 1120; Height = 720;
        addressBookView = null;
        Navigate("address_book");await navigationTask;UpdateLayout();save("ui-wpf-address-book-empty.png");
        if (Math.Abs(addressBookView!.EmptyCard.ActualWidth - addressBookView.ActualWidth) > 1 || addressBookView.Empty.IsVisible || addressBookView.Details.IsVisible)
            throw new InvalidOperationException("Empty book must be one full-width card without a separate list strip or inspector.");
        await Task.Delay(200); ScreenCapture.Save(this, Path.Combine(AppContext.BaseDirectory, "ui-wpf-address-book-empty-native.png"));
        FluentTheme.Apply(this, true, false); UpdateLayout(); save("ui-wpf-address-book-empty-dark.png");
        FluentTheme.Apply(this, false, false);
        balances.Clear(); balanceTimes.Clear(); selectedId = previousSource;
        Width = previousWidth; Height = previousHeight;
        if(addressBookView!.EmptyCard.Visibility!=Visibility.Visible || addressBookView.PageScroll.Visibility!=Visibility.Collapsed || addressBookView.Send.IsEnabled)throw new InvalidOperationException("Empty address book state failed.");
    }
}
