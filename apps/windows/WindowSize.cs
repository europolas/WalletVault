using System.Text.Json;
using System.Windows;
namespace WalletVault;
internal sealed record SavedWindowSize(double Width,double Height,bool Maximized,double? Left=null,double? Top=null);
internal static class WindowSizeStore
{
    internal static string FilePath=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"WalletVault","window-size.json");
    internal static bool Valid(SavedWindowSize value)=>double.IsFinite(value.Width)&&double.IsFinite(value.Height)&&value.Width>=100&&value.Height>=100&&value.Width<=20000&&value.Height<=20000;
    internal static SavedWindowSize? Load()
    {
        try{if(!File.Exists(FilePath)||new FileInfo(FilePath).Length>1024)return null;var value=JsonSerializer.Deserialize<SavedWindowSize>(File.ReadAllBytes(FilePath));return value!=null&&Valid(value)?value:null;}
        catch(Exception e)when(e is IOException or UnauthorizedAccessException or JsonException){return null;}
    }
    internal static void Save(SavedWindowSize value){if(Valid(value))RemoteProfileCrypto.AtomicLocal(FilePath,JsonSerializer.SerializeToUtf8Bytes(value));}
}
public partial class MainWindow
{
    private bool restoredWindowSize;
    private void RestoreWindowSize(SavedWindowSize? saved)
    {
        SourceInitialized += (_, _) =>
        {
            MinHeight = TableMinimumHeight();
            // Clamp the saved height against the measured frame, not the XAML fallback.
            if (saved == null) Height = MinHeight;
            else if (!saved.Maximized) Height = Math.Max(MinHeight, Math.Min(saved.Height, WindowWorkArea().Height));
        };
        if (saved != null)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            ApplySavedWindowSize(saved);
            return;
        }
        Width = MinWidth;
        Height = MinHeight;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
    }
    private void ApplySavedWindowSize(SavedWindowSize? value)
    {
        if(value==null||!WindowSizeStore.Valid(value))return;
        var work=WindowWorkArea();
        Width=Math.Max(MinWidth,Math.Min(value.Width,work.Width));Height=Math.Max(MinHeight,Math.Min(value.Height,work.Height));
        bool positionOnScreen=value.Left is double left && value.Top is double top &&
            double.IsFinite(left) && double.IsFinite(top) &&
            new Rect(left,top,Math.Min(Width,128),32).IntersectsWith(new Rect(
                SystemParameters.VirtualScreenLeft,SystemParameters.VirtualScreenTop,
                SystemParameters.VirtualScreenWidth,SystemParameters.VirtualScreenHeight));
        Left=positionOnScreen?value.Left!.Value:work.Left+Math.Max(0,(work.Width-Width)/2);
        Top=positionOnScreen?value.Top!.Value:work.Top+Math.Max(0,(work.Height-Height)/2);
        restoredWindowSize=true;
        if(value.Maximized)WindowState=WindowState.Maximized;
    }
    private void SaveWindowSize()
    {
        if(testing||!initialLoadStarted)return;
        var bounds=WindowState==WindowState.Normal?new Rect(Left,Top,ActualWidth,ActualHeight):RestoreBounds;
        try{WindowSizeStore.Save(new(bounds.Width,bounds.Height,WindowState==WindowState.Maximized,bounds.Left,bounds.Top));}
        catch(Exception e)when(e is IOException or UnauthorizedAccessException){ /* A size preference cannot prevent closing. */ }
    }
}
