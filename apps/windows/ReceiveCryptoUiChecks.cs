using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ZXing;
namespace WalletVault;
public partial class MainWindow
{
    private async Task CheckReceiveCryptoUi(Action<string> save)
    {
        string? prior=selectedId; double width=Width,height=Height;
        string Decode()
        {
            var qr=receiveView!.Qr;
            var host=(FrameworkElement)Content;
            var rendered=new RenderTargetBitmap((int)Math.Ceiling(host.ActualWidth),(int)Math.Ceiling(host.ActualHeight),96,96,PixelFormats.Pbgra32);rendered.Render(host);
            var bounds=qr.TransformToAncestor(host).TransformBounds(new Rect(qr.RenderSize));
            var source=new CroppedBitmap(rendered,new Int32Rect((int)Math.Round(bounds.X),(int)Math.Round(bounds.Y),(int)Math.Floor(bounds.Width),(int)Math.Floor(bounds.Height)));
            var converted=new FormatConvertedBitmap(source,PixelFormats.Bgra32,null,0);
            var pixels=new byte[converted.PixelWidth*converted.PixelHeight*4];converted.CopyPixels(pixels,converted.PixelWidth*4,0);
            var reader=new BarcodeReaderGeneric{AutoRotate=true,Options=new ZXing.Common.DecodingOptions{TryHarder=true}};
            return reader.Decode(new RGBLuminanceSource(pixels,converted.PixelWidth,converted.PixelHeight,RGBLuminanceSource.BitmapFormat.BGRA32))?.Text??throw new InvalidOperationException("Receive QR could not be decoded.");
        }
        try
        {
            foreach(var file in records.Values)
            {
                selectedId=Text(Header(file)["vault_id"]);Navigate("wallets");
                moreButton!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));var menu=moreButton.ContextMenu!;menu.IsOpen=false;
                ((MenuItem)menu.Items.Cast<MenuItem>().Single(i=>i.Header?.ToString()=="Receive crypto")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                UpdateLayout();var view=receiveView!;var asset=AssetOf(file);string address=Text(Record(file)["address"]);
                if(ContentHost.Content!=view||Decode()!=address||view.PublicAddress.Text!=address)throw new InvalidOperationException("Receive opened wrong record or initial address QR.");
                var previousQr=view.Qr.Source;view.Amount.Text="1.25";UpdateLayout();
                if(!ReferenceEquals(view.Qr.Source,previousQr)||view.QrNeedsUpdate.Visibility!=Visibility.Visible||((SolidColorBrush)view.QrNeedsUpdate.Background).Color.A!=77)throw new InvalidOperationException("Editing receive amount must cover the previous QR with the 30% white layer.");
                if(view.Generate.HorizontalAlignment!=HorizontalAlignment.Center||view.Generate.VerticalAlignment!=VerticalAlignment.Center)throw new InvalidOperationException("Receive Generate must be centered over the QR.");
                save("ui-wpf-receive-regenerate-"+asset.Network+".png");
                view.Generate.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));UpdateLayout();
                if(view.QrNeedsUpdate.Visibility!=Visibility.Collapsed||Decode()!=ReceivePayload(asset,address,"1.25"))throw new InvalidOperationException("Amount QR did not roundtrip.");
                save("ui-wpf-receive-"+asset.Network+".png");
                view.Amount.Clear();view.Generate.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));UpdateLayout();if(Decode()!=address)throw new InvalidOperationException("Clearing amount did not restore address QR.");
                BackButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));if(ContentHost.Content is not WalletDashboard)throw new InvalidOperationException("Receive Back failed.");
            }
            const string evm="0x1111111111111111111111111111111111111111";
            foreach(var token in TokenAssets.Tokens)
            {
                var asset=new RecipientAsset(token.Network,token.Symbol,token.Contract,token.Decimals);
                string uri=ReceivePayload(asset,evm,"1.25");
                if(token.Network is "ethereum" or "base" or "arbitrum")
                {
                    string chain=token.Network switch{"base"=>"8453","arbitrum"=>"42161",_=>"1"};
                    if(uri!=$"ethereum:{token.Contract}@{chain}/transfer?address={evm}&uint256=1250000")throw new InvalidOperationException("EIP681 token units/chain mismatch.");
                }
                else if(token.Network=="solana" && uri!=$"solana:{evm}?amount=1.25&spl-token={token.Contract}")throw new InvalidOperationException("SPL mint missing.");
                else if(token.Network=="tron" && uri!=$"https://link.trustwallet.com/send?asset=c195_t{token.Contract}&address={evm}&amount=1.25")throw new InvalidOperationException("TRC20 identifier missing.");
            }
            if(ReceivePayload(NativeAsset("bitcoin"),"bc1qtest","0.00000001")!="bitcoin:bc1qtest?amount=0.00000001" || ReceivePayload(NativeAsset("ethereum"),evm,"0.000000000000000001")!=$"ethereum:{evm}@1?value=1" || ReceivePayload(NativeAsset("monero"),"4test","0.000000000001")!="monero:4test?tx_amount=0.000000000001")throw new InvalidOperationException("Smallest receive amount rounding.");
            foreach(string invalid in new[]{"0","-1","1e3","1,25","NaN","0.0000000001","18446744073.709551616"})
            {
                bool rejected=false;try{ReceivePayload(NativeAsset("solana"),"test",invalid);}catch(InvalidOperationException){rejected=true;}
                if(!rejected)throw new InvalidOperationException("Invalid/out-of-range receive amount accepted.");
            }
            selectedId=records.First(kv=>Network(kv.Value)=="solana").Key;
            foreach(bool dark in new[]{false,true})
            {
                FluentTheme.Apply(this,dark,false);Width=900;Height=640;Navigate("wallets");ShowReceiveCrypto();UpdateLayout();
                receiveView!.Amount.Text="0.125";receiveView.Generate.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));UpdateLayout();
                save("ui-wpf-receive-minimum-"+(dark?"dark":"light")+".png");
                if(Decode()!=ReceivePayload(NativeAsset("solana"),receiveView.PublicAddress.Text,"0.125"))throw new InvalidOperationException("Minimum-size QR failed.");
                receiveView.Amount.Text="0.25";UpdateLayout();
                await CheckReachable((ScrollViewer)receiveView.Content,receiveView.Generate);
                save("ui-wpf-receive-overlay-"+(dark?"dark":"light")+".png");
                receiveView.Generate.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));UpdateLayout();
                await Task.Delay(120);ScreenCapture.Save(this,Path.Combine(AppContext.BaseDirectory,"ui-wpf-receive-native-"+(dark?"dark":"light")+".png"));
                // Repeated navigation must not resurrect this view or Wallets during async recipient loading.
                Navigate("address_book");var pending=navigationTask;
                if(ContentHost.Content is not AddressBookView book||book.Tag as string!="loaded"&&(book.PageScroll.Visibility!=Visibility.Hidden||book.EmptyTitle.Text!="Loading recipients…"))throw new InvalidOperationException("Recipient loading exposed a wallet-like skeleton.");
                await pending;
                var stable=ContentHost.Content;Navigate("address_book");await navigationTask;if(!ReferenceEquals(stable,ContentHost.Content))throw new InvalidOperationException("Repeated Address book navigation rebuilt the view.");
            }
        }
        finally {Width=width;Height=height;selectedId=prior;FluentTheme.Apply(this,false,false);Navigate("wallets");}
    }
}
