using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
namespace WalletVault;
public partial class MainWindow
{
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct SizingRect{public int Left,Top,Right,Bottom;}
    [System.Runtime.InteropServices.DllImport("user32.dll",EntryPoint="GetWindowRect")]
    private static extern bool SizingWindowRect(IntPtr handle,out SizingRect rect);
    [System.Runtime.InteropServices.DllImport("user32.dll",EntryPoint="GetClientRect")]
    private static extern bool SizingClientRect(IntPtr handle,out SizingRect rect);
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MonitorGeometry
    {
        public int Size;
        public SizingRect Bounds, Work;
        public int Flags;
    }
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr handle, uint flags);
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool QueryMonitor(IntPtr monitor, ref MonitorGeometry geometry);
    private Rect WindowWorkArea() => MonitorWorkArea(this);
    private static Rect MonitorWorkArea(Window window)
    {
        var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
        var geometry = new MonitorGeometry { Size = System.Runtime.InteropServices.Marshal.SizeOf<MonitorGeometry>() };
        if (handle == IntPtr.Zero || !QueryMonitor(MonitorFromWindow(handle, 2), ref geometry))
            return SystemParameters.WorkArea;
        var dpi = VisualTreeHelper.GetDpi(window);
        var work = geometry.Work;
        return new Rect(work.Left / dpi.DpiScaleX, work.Top / dpi.DpiScaleY,
            (work.Right - work.Left) / dpi.DpiScaleX, (work.Bottom - work.Top) / dpi.DpiScaleY);
    }
    internal static void TrackWindowScale(Window window)
    {
        window.UseLayoutRounding=true;
        window.SnapsToDevicePixels=true;
        void Fit()
        {
            if(!window.IsVisible || window.WindowState!=WindowState.Normal)return;
            var work=MonitorWorkArea(window);
            if(work.IsEmpty || work.Width<=0 || work.Height<=0)return;
            if(window is MainWindow main && main.initialLoadStarted)
            {
                main.AdaptNavigation();
                main.UpdateWindowMinimum();
                main.LayoutActivityPanel();
            }
            // WPF scales DIP-based content. Only constrain the outer frame when
            // the new monitor has less usable space. Never rescale the visual tree.
            bool oversized=window.ActualWidth>work.Width || window.ActualHeight>work.Height;
            if(window.ActualWidth>work.Width)window.Width=Math.Max(window.MinWidth,work.Width);
            if(window.ActualHeight>work.Height)window.Height=Math.Max(window.MinHeight,work.Height);
            if(window is not MainWindow || oversized)
            {
                window.Left=Math.Clamp(window.Left,work.Left,Math.Max(work.Left,work.Right-window.Width));
                window.Top=Math.Clamp(window.Top,work.Top,Math.Max(work.Top,work.Bottom-window.Height));
            }
            window.InvalidateMeasure();
        }
        window.DpiChanged+=(_,_)=>window.Dispatcher.InvokeAsync(Fit,System.Windows.Threading.DispatcherPriority.Loaded);
        if(window is not MainWindow)window.ContentRendered+=(_,_)=>Fit();
    }

    private double WindowFrameHeight()
    {
        var handle=new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if(handle!=IntPtr.Zero&&SizingWindowRect(handle,out var outer)&&SizingClientRect(handle,out var client))
            return Math.Max(0,((outer.Bottom-outer.Top)-(client.Bottom-client.Top))/VisualTreeHelper.GetDpi(this).DpiScaleY);
        return 39;
    }
    private double WindowFrameWidth()
    {
        var handle=new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if(handle!=IntPtr.Zero&&SizingWindowRect(handle,out var outer)&&SizingClientRect(handle,out var client))
            return Math.Max(0,((outer.Right-outer.Left)-(client.Right-client.Left))/VisualTreeHelper.GetDpi(this).DpiScaleX);
        return 16;
    }
    // A minimum-size workspace ends on a row boundary. Round each layout slot
    // separately, as WPF does at fractional DPI, before adding the native frame.
    private double TableMinimumHeight()
    {
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleY;
        double Pixels(double dip) => Math.Round(dip * scale);
        return (Pixels(WindowFrameHeight()) + Pixels(FooterArea.Height) + 2 * Pixels(16) +
                Pixels(32) + Pixels(VerticalBlockPanel.Gap) + Pixels(1) + Pixels(32) + 12 * Pixels(32) + Pixels(42)) / scale;
    }

    // Measure the same PC/Phone summary used on screen. Never estimate its
    // height from a hard-coded font size or hide overflowing status controls.
    private double SummaryMinimumHeight()
    {
        if(Content is not Panel shell)return TableMinimumHeight();
        var summary=BuildSecuritySummary();
        var heading=new StackPanel();var title=T("Security","Title");title.TextWrapping=TextWrapping.NoWrap;heading.Children.Add(title);
        var description=T("Manage this PC and your offline phone.","Caption");description.Margin=(Thickness)FindResource("PageSubtitleGap");heading.Children.Add(description);
        var probe=new StackPanel{Opacity=0,IsHitTestVisible=false,HorizontalAlignment=HorizontalAlignment.Left,VerticalAlignment=VerticalAlignment.Top};
        probe.Children.Add(heading);probe.Children.Add(summary);Panel.SetZIndex(probe,-1);shell.Children.Add(probe);
        try {
            double available=Math.Max(960,ActualWidth>0?ActualWidth:Width)-WindowFrameWidth()-Workspace.NavigationWidth-32;
            summary.Measure(new Size(available,double.PositiveInfinity));heading.Measure(new Size(available,double.PositiveInfinity));
            double chrome=WindowFrameHeight();
            return Math.Max(TableMinimumHeight(),Math.Ceiling(chrome+32+32+heading.DesiredSize.Height+VerticalBlockPanel.Gap+summary.DesiredSize.Height));
        } finally{shell.Children.Remove(probe);}
    }
    private void UpdateWindowMinimum(bool initial=false)
    {
        // The first-run protection chooser shares the Security route, but it does
        // not display the full PC/Phone summary or need its extra height.
        bool summaryVisible = page == "phone" && ContentHost.Content is ScrollViewer { Content: VerticalBlockPanel };
        double required = summaryVisible ? SummaryMinimumHeight() : TableMinimumHeight();
        if(page!="send")MinHeight=required;
        else MinHeight=Math.Max(MinHeight,required);
        if(initial) {
            // Win32 can enlarge the actual window to satisfy MinHeight without
            // updating the local Height value. Reassigning that same old value
            // after reducing the minimum is a no-op; first synchronize it.
            Width = MinWidth;
            Height=Math.Max(MinHeight,ActualHeight);Height=MinHeight;
        }
    }
}
