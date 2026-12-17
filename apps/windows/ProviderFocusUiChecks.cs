using System.Windows;
namespace WalletVault;
public partial class MainWindow
{
    private void SaveFocusVisual(string name){UpdateLayout();var target=(FrameworkElement)Content;var bitmap=new System.Windows.Media.Imaging.RenderTargetBitmap((int)target.ActualWidth,(int)target.ActualHeight,96,96,System.Windows.Media.PixelFormats.Pbgra32);bitmap.Render(target);var encoder=new System.Windows.Media.Imaging.PngBitmapEncoder();encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));using var output=File.Create(Path.Combine(AppContext.BaseDirectory,name));encoder.Save(output);}
    private async Task RunSendFocusChecks(){try{storageTimer.Stop();await CheckBackground0339(SaveFocusVisual);await CheckAddressBookUi(SaveFocusVisual);File.WriteAllText(Path.Combine(AppContext.BaseDirectory,"ui-send-focus-result.txt"),"PASS");}catch(Exception error){File.WriteAllText(Path.Combine(AppContext.BaseDirectory,"ui-send-focus-result.txt"),error.ToString());}finally{Close();}}
    private async Task RunProviderFocusChecks()
    {
        try{
            await Dispatcher.InvokeAsync(()=>UpdateLayout());
            await CheckProviderAndHelp0338(name=>ScreenCapture.Save(this,Path.Combine(AppContext.BaseDirectory,name)));await CheckOfflineSigningUi0338(SaveFocusVisual);
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory,"ui-provider-focus-result.txt"),"PASS");
        }catch(Exception error){File.WriteAllText(Path.Combine(AppContext.BaseDirectory,"ui-provider-focus-result.txt"),error.ToString());}
        finally{Close();}
    }
}
