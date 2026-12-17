using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
namespace WalletVault;
public partial class MainWindow
{
    private async Task CheckPolish0329Ui(Action<string> save)
    {
        double width=Width,height=Height,systemScale=TextScale.SystemFactor;string? selection=selectedId;
        async Task Layout(){await Dispatcher.InvokeAsync(()=>UpdateLayout(),System.Windows.Threading.DispatcherPriority.ContextIdle);await Dispatcher.InvokeAsync(()=>UpdateLayout(),System.Windows.Threading.DispatcherPriority.ContextIdle);}
        T Named<T>(string name)where T:FrameworkElement=>Descendants(ContentHost).OfType<T>().Single(e=>System.Windows.Automation.AutomationProperties.GetName(e)==name);
        try
        {
            FluentTheme.SetTypography(this,100,14,"Segoe UI");TextScale.Apply(this,1);Width=1120;Height=720;Navigate("wallets");await Layout();
            var grid=dashboard!.Records;
            if(grid.Columns[4].ActualWidth<grid.Columns.Take(4).Max(c=>c.ActualWidth))throw new InvalidOperationException("Balance must have the largest column width.");
            var currency=Descendants(grid).OfType<DataGridColumnHeader>().Single(h=>h.Column?.Header?.ToString()=="Currency");
            var currencyText=Descendants(currency).OfType<TextBlock>().Single(t=>t.Text=="Currency");
            double needed=new FormattedText("Currency",CultureInfo.InvariantCulture,FlowDirection.LeftToRight,new Typeface(currencyText.FontFamily,FontStyles.Normal,FontWeights.Normal,FontStretches.Normal),currencyText.FontSize,Brushes.Black,VisualTreeHelper.GetDpi(currencyText).PixelsPerDip).WidthIncludingTrailingWhitespace;
            if(currencyText.ActualWidth+.5<needed)throw new InvalidOperationException("Currency header is clipped.");
            foreach(string title in new[]{"Label","Network","Public address"}){
                var heading=Descendants(grid).OfType<DataGridColumnHeader>().Single(h=>h.Column?.Header?.ToString()==title);
                var text=Descendants(heading).OfType<TextBlock>().Single(t=>t.Text==title);
                double minimum=new FormattedText(title,CultureInfo.InvariantCulture,FlowDirection.LeftToRight,new Typeface(text.FontFamily,FontStyles.Normal,FontWeights.Normal,FontStretches.Normal),text.FontSize,Brushes.Black,VisualTreeHelper.GetDpi(text).PixelsPerDip).WidthIncludingTrailingWhitespace;
                if(text.ActualWidth+.5<minimum)throw new InvalidOperationException(title+" header is clipped in the default layout.");
            }
            var balance=Descendants(grid).OfType<DataGridColumnHeader>().Single(h=>h.Column?.Header?.ToString()=="Balance"&&h.Column.Visibility==Visibility.Visible);
            if(balance.BorderThickness.Right!=1||balance.SeparatorVisibility!=Visibility.Visible)throw new InvalidOperationException("Balance still duplicates the right border.");
            var rows=grid.Items.Cast<WalletRow>().ToArray();grid.Items.Clear();foreach(var row in Enumerable.Range(0,30).SelectMany(i=>rows.Select(r=>r with{Id=r.Id+"-"+i})))grid.Items.Add(row);await Layout();
            var scroll=(ScrollViewer)grid.Template.FindName("DG_ScrollViewer",grid);var bar=(ScrollBar)scroll.Template.FindName("PART_VerticalScrollBar",scroll);
            if(Grid.GetColumn(bar)!=1||bar.HorizontalAlignment!=HorizontalAlignment.Right||Math.Abs(scroll.ViewportWidth-grid.ActualWidth)>1.1)throw new InvalidOperationException("Wallet scrollbar reserves a blank strip.");
            save("ui-wpf-autosize-overlay-table-light.png");FluentTheme.Apply(this,true,false);await Layout();save("ui-wpf-autosize-overlay-table-dark.png");
            FluentTheme.Apply(this,false,false);Navigate("wallets");await Layout();
            await CheckListLayout0333(save,Layout);
            await CheckWalletColumns0329(save,Layout);
            await CheckMoneroScan0329(save,Layout);
            await CheckBalanceNetwork0333();
            Navigate("appearance");await Layout();
            if(Descendants(ContentHost).OfType<Border>().Any(b=>b.Style==FindResource("Card")))throw new InvalidOperationException("Appearance selectors still enclosed in a card.");
            var scaleField=Named<ComboBox>("Text scale");var sizeField=Named<ComboBox>("Page font size");var fontField=Named<ComboBox>("Page font family");var themeField=Named<ComboBox>("Theme");
            scaleField.SelectedValue=125;sizeField.SelectedItem=16d;
            string font=FluentTheme.FontFamilies.Contains("Arial")?"Arial":"Segoe UI";fontField.SelectedItem=font;themeField.SelectedIndex=1;await Layout();
            FluentTheme.Initialize(this,true);await Layout();
            if(FluentTheme.TextScalePercent!=125||FluentTheme.BaseFontSize!=16||FluentTheme.FontFamilyName!=font||!FluentTheme.Dark||Math.Abs(TextScale.Factor-125d/100*16/14)>.01)throw new InvalidOperationException("Appearance options failed persistence or compounded text scale.");
            save("ui-wpf-appearance-options-dark.png");
            using(var snapshot=JsonDocument.Parse(AppearanceSnapshot()))if(snapshot.RootElement.GetProperty("text_scale").GetInt32()!=125||snapshot.RootElement.GetProperty("font_family").GetString()!=font)throw new InvalidOperationException("Remote/recovery appearance snapshot omits typography.");
            string selectedTheme=FluentTheme.Mode;
            Named<Button>("Reset appearance").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await Layout();
            if(FluentTheme.TextScalePercent!=100||FluentTheme.BaseFontSize!=14||FluentTheme.FontFamilyName!="Segoe UI"||FluentTheme.Mode!=selectedTheme)throw new InvalidOperationException("Appearance reset failed or changed the selected theme.");
            save("ui-wpf-appearance-reset-retains-dark.png");
            FluentTheme.Apply(this,false,false);await Layout();
            var culture=System.Globalization.CultureInfo.CurrentUICulture;
            try {System.Globalization.CultureInfo.CurrentUICulture=System.Globalization.CultureInfo.GetCultureInfo("de-DE");if(Ui.Get("Ui_Label_001")!="Settings")throw new InvalidOperationException("English UI fallback is missing.");}
            finally {System.Globalization.CultureInfo.CurrentUICulture=culture;}
            NavAbout.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await Layout();if(page!="about"||PageTitle.Text!="About WalletVault"||NavAbout.TransformToAncestor(NavigationPane).Transform(new Point()).Y>=NavHelp.TransformToAncestor(NavigationPane).Transform(new Point()).Y)throw new InvalidOperationException("About is missing or not above Help.");
            var aboutBody=Descendants(ContentHost).OfType<StackPanel>().Single(p=>p.Tag as string=="form_body");
            if(aboutBody.Children.OfType<Border>().Count()!=1||!Descendants(aboutBody).OfType<TextBlock>().Any(t=>t.Text=="What is this")||!Descendants(aboutBody).OfType<TextBlock>().SelectMany(t=>t.Inlines.OfType<System.Windows.Documents.Hyperlink>()).Any(l=>l.NavigateUri?.AbsoluteUri=="https://walletvault.dev/"))throw new InvalidOperationException("About requires one information block, What is this and the website link.");

            save("ui-wpf-about-light.png");
            foreach(bool dark in new[]{false,true})
            {
                FluentTheme.Apply(this,dark,false);Exception? failure=null;var dialog=CreateDonationDialog();
                dialog.Loaded+=async(_,_)=>{try{await Task.Delay(120);dialog.UpdateLayout();if(dialog.ActualWidth!=480||dialog.ActualHeight!=550)throw new InvalidOperationException("Donate must be compact and fixed size.");var qr=(FrameworkElement)System.Windows.Media.VisualTreeHelper.GetParent(dialog.Qr);var bitmap=new RenderTargetBitmap((int)qr.ActualWidth,(int)qr.ActualHeight,96,96,PixelFormats.Pbgra32);bitmap.Render(qr);var converted=new FormatConvertedBitmap(bitmap,PixelFormats.Bgra32,null,0);var bytes=new byte[converted.PixelWidth*converted.PixelHeight*4];converted.CopyPixels(bytes,converted.PixelWidth*4,0);string? decoded=new ZXing.BarcodeReaderGeneric().Decode(new ZXing.RGBLuminanceSource(bytes,converted.PixelWidth,converted.PixelHeight,ZXing.RGBLuminanceSource.BitmapFormat.BGRA32))?.Text;if(decoded!=DonationBitcoinAddress||dialog.Address.Text!=DonationBitcoinAddress||!dialog.Address.IsReadOnly)throw new InvalidOperationException("Donation QR/address mismatch.");ScreenCapture.Save(this,Path.Combine(AppContext.BaseDirectory,"ui-wpf-donate-"+(dark?"dark":"light")+".png"));}catch(Exception e){failure=e;}finally{dialog.CloseButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));}};
                await ShowDonation(dialog);if(failure!=null)throw failure;
            }
            FluentTheme.Apply(this,false,false);Navigate("help");await Layout();
            using(var resource=typeof(MainWindow).Assembly.GetManifestResourceStream("WalletVault.HelpTopics.json")!)using(var help=JsonDocument.Parse(resource)){
                var topics=help.RootElement.EnumerateArray().ToArray();if(topics.Select(t=>t.GetProperty("id").GetString()).Distinct().Count()!=topics.Length)throw new InvalidOperationException("Duplicate Help topics.");
                foreach(string id in new[]{"receive","storage","app-lock","about"})if(!topics.Any(t=>t.GetProperty("id").GetString()==id))throw new InvalidOperationException("New functionality missing from Help.");
                string text=help.RootElement.ToString();foreach(string stale in new[]{"Wallet tree and records","Approximate USD/EUR totals appear","Amount accepts crypto units, USD or EUR","table can scroll horizontally at narrow","On the first creation only, set and confirm"})if(text.Contains(stale))throw new InvalidOperationException("Obsolete Help instruction remains.");
            }
            save("ui-wpf-help-updated.png");
            selectedId=records.First(kv=>Network(kv.Value)=="solana").Key;Navigate("wallets");await OpenSendCrypto();await Layout();
            var send=sendView!;
            if(!send.Overview.IsVisible||send.SourceCard.ActualWidth<=send.Overview.ActualWidth||Math.Abs(send.SourceCard.ActualHeight-send.Overview.ActualHeight)>1||send.Continue.HorizontalAlignment!=HorizontalAlignment.Stretch)throw new InvalidOperationException("Send Crypto does not match the structured form / overview reference.");
            save("ui-wpf-send-compact-light.png");
            ShowReceiveCrypto();await Layout();receiveView!.Amount.Text="0.125";receiveView.Generate.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await Layout();
            if(receiveView.QrNeedsUpdate.IsVisible||Descendants(receiveView).OfType<TextBox>().Any(t=>t.Text.StartsWith("solana:"))||Descendants(receiveView).OfType<TextBlock>().Any(t=>t.IsVisible&&(t.Text.Contains(" requested")||t.Text.StartsWith("Scan with a wallet"))))throw new InvalidOperationException("Receive still displays removed captions.");
            save("ui-wpf-receive-minimal-light.png");
        }
        finally{FluentTheme.SetWalletColumns(FluentTheme.DefaultWalletColumns(),true);FluentTheme.SetTypography(this,100,14,"Segoe UI");FluentTheme.SetMode(this,"light");TextScale.Apply(this,systemScale);Width=width;Height=height;selectedId=selection;Navigate("wallets");}
    }
}
