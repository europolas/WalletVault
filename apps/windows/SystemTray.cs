using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
namespace WalletVault;

// Native Windows notification-area icon and notification banner. No WebView,
// registration of a third-party service, startup task, or extra process.
internal sealed class SystemTray : IDisposable
{
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    private struct IconData {
        public uint Size;public IntPtr Window;public uint Id,Flags,Callback;public IntPtr Icon;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=128)]public string Tip;
        public uint State,StateMask;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=256)]public string Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=64)]public string Title;
        public uint InfoFlags;public Guid Guid;public IntPtr BalloonIcon;
    }
    [StructLayout(LayoutKind.Sequential)]private struct Point{public int X,Y;}
    [DllImport("shell32.dll",CharSet=CharSet.Unicode)]private static extern bool Shell_NotifyIcon(uint message,ref IconData data);
    [DllImport("shell32.dll",CharSet=CharSet.Unicode)]private static extern uint ExtractIconEx(string path,int index,out IntPtr large,out IntPtr small,uint count);
    [DllImport("user32.dll")]private static extern bool DestroyIcon(IntPtr icon);
    [DllImport("user32.dll")]private static extern IntPtr LoadIcon(IntPtr module,IntPtr name);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]private static extern uint RegisterWindowMessage(string value);
    [DllImport("user32.dll")]private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]private static extern bool AppendMenu(IntPtr menu,uint flags,nuint id,string text);
    [DllImport("user32.dll")]private static extern bool DestroyMenu(IntPtr menu);
    [DllImport("user32.dll")]private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")]private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")]private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")]private static extern bool ShowWindow(IntPtr window,int command);
    [DllImport("user32.dll")]private static extern uint TrackPopupMenu(IntPtr menu,uint flags,int x,int y,int reserved,IntPtr owner,IntPtr rectangle);
    [DllImport("user32.dll")]private static extern bool PostMessage(IntPtr window,uint message,IntPtr wParam,IntPtr lParam);
    private readonly HwndSource source;private readonly Action open,exit,transaction;
    private IconData data;private bool ownedIcon,disposed;private readonly uint taskbarCreated;
    private TaskCompletionSource<bool>? bannerVisible;
    internal bool Visible {get;private set;}
    internal int NativeBannerShown {get;private set;}
    internal SystemTray(Window window,Action open,Action exit,Action transaction){
        this.open=open;this.exit=exit;this.transaction=transaction;
        var handle=new WindowInteropHelper(window).EnsureHandle();source=HwndSource.FromHwnd(handle)!;
        IntPtr large=IntPtr.Zero,small=IntPtr.Zero;
        if(ExtractIconEx(Path.Combine(AppContext.BaseDirectory,"WalletVault.exe"),0,out large,out small,1)>0){if(large!=IntPtr.Zero)DestroyIcon(large);ownedIcon=small!=IntPtr.Zero;}
        if(small==IntPtr.Zero)small=LoadIcon(IntPtr.Zero,new IntPtr(32512));
        data=new(){Size=(uint)Marshal.SizeOf<IconData>(),Window=handle,Id=1,Flags=1|2|4|128,Callback=0x8001,Icon=small,Tip="WalletVault",Info="",Title=""};
        taskbarCreated=RegisterWindowMessage("TaskbarCreated");source.AddHook(Message);Add();
    }
    private void Add(){Visible=Shell_NotifyIcon(0,ref data);if(Visible){var version=data;version.Version=4;Shell_NotifyIcon(4,ref version);}}
    internal bool Notify(string title,string message){if(disposed)return false;if(!Visible)Add();if(!Visible)return false;var notification=data;notification.Flags=16;notification.Title=title.Length>63?title[..63]:title;notification.Info=message.Length>255?message[..255]:message;notification.InfoFlags=1;return Shell_NotifyIcon(1,ref notification);}
    internal async Task<bool> NotifyWhenShown(string title,string message,CancellationToken cancel)
    {
        if(bannerVisible!=null)return false;
        var shown=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bannerVisible=shown;
        try
        {
            if(!Notify(title,message))return false;
            return await shown.Task.WaitAsync(TimeSpan.FromSeconds(8),cancel);
        }
        catch(TimeoutException){return false;}
        finally{bannerVisible=null;}
    }
    private IntPtr Message(IntPtr hwnd,int message,IntPtr wParam,IntPtr lParam,ref bool handled){
        if(disposed)return IntPtr.Zero;
        if((uint)message==taskbarCreated){Add();return IntPtr.Zero;}
        // A native ShowWindow on the main HWND does not update WPF's Visibility.
        // Defer the reconciliation until the native visibility message returns.
        if(message==0x0018&&wParam!=IntPtr.Zero){source.Dispatcher.InvokeAsync(()=>NativeShown?.Invoke());return IntPtr.Zero;}
        if(message!=data.Callback)return IntPtr.Zero;handled=true;int code=(int)(lParam.ToInt64()&0xffff);
        if(code is 0x400 or 0x401 or 0x203)open();
        else if(code==0x405)transaction();
        else if(code==0x402){NativeBannerShown++;bannerVisible?.TrySetResult(true);}
        else if(code is 0x7b or 0x205){var menu=CreatePopupMenu();try{AppendMenu(menu,0,1,"Open WalletVault");AppendMenu(menu,0,2,"Exit WalletVault");GetCursorPos(out var point);SetForegroundWindow(data.Window);uint selected=TrackPopupMenu(menu,0x100|2,point.X,point.Y,0,data.Window,IntPtr.Zero);if(selected==1)open();else if(selected==2)exit();PostMessage(data.Window,0,IntPtr.Zero,IntPtr.Zero);}finally{DestroyMenu(menu);}}
        return IntPtr.Zero;
    }
    internal Action? NativeShown {get;set;}
    internal void HideNativeWindowIfVisible()
    {
        if(!disposed&&IsWindowVisible(data.Window))ShowWindow(data.Window,0);
    }
    public void Dispose(){if(disposed)return;disposed=true;bannerVisible?.TrySetResult(false);Shell_NotifyIcon(2,ref data);Visible=false;if(!source.IsDisposed)source.RemoveHook(Message);if(ownedIcon)DestroyIcon(data.Icon);}
}
