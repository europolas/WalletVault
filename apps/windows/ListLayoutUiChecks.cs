using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
namespace WalletVault;
public partial class MainWindow
{
    [DllImport("user32.dll")]private static extern bool SetCursorPos(int x,int y);
    [DllImport("user32.dll")]private static extern bool GetCursorPos(out NativeCursorPoint point);
    [StructLayout(LayoutKind.Sequential)]private struct NativeCursorPoint{public int X,Y;}
    [DllImport("user32.dll")]private static extern void mouse_event(uint flags,uint x,uint y,uint data,UIntPtr extra);
    [DllImport("user32.dll")]private static extern uint GetDoubleClickTime();
    private int nativeRowDoubleClickCases,routedRowDoubleClickCases;
    private bool nativeScrollbarHoverVerified,nativePointerChecksUnavailable;
    private async Task CheckRowDoubleClick(DataGrid table,Func<bool> isOpen,Action<string> save,string name){
        table.ScrollIntoView(table.Items[0]);UpdateLayout();var row=(DataGridRow)table.ItemContainerGenerator.ContainerFromIndex(0);GetCursorPos(out var oldCursor);
        Activate();await Task.Delay(180);bool native=QaForegroundWindow0343()!=IntPtr.Zero;
        if(!native)nativePointerChecksUnavailable=true;
        async Task Click(){
            if(native){Activate();await Task.Delay(180);UpdateLayout();var point=row.PointToScreen(new Point(24,row.ActualHeight/2));SetCursorPos((int)point.X,(int)point.Y);mouse_event(2,0,0,0,UIntPtr.Zero);mouse_event(4,0,0,0,UIntPtr.Zero);await Task.Delay(60);mouse_event(2,0,0,0,UIntPtr.Zero);mouse_event(4,0,0,0,UIntPtr.Zero);await Task.Delay(120);}
            else table.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice,Environment.TickCount,System.Windows.Input.MouseButton.Left){RoutedEvent=Control.MouseDoubleClickEvent,Source=row});
            await Dispatcher.InvokeAsync(()=>UpdateLayout(),System.Windows.Threading.DispatcherPriority.ContextIdle);
        }
        try{double width=ActualWidth,minimum=MinWidth;await Click();if(!isOpen()||Math.Abs(ActualWidth-width)>.1||MinWidth!=minimum)throw new InvalidOperationException("Row double click failed to open details without resizing: "+name+$" open={isOpen()} width={width}/{ActualWidth} min={minimum}/{MinWidth} active={IsActive} row={row.RenderSize} origin={row.PointToScreen(new Point())}");save("ui-wpf-"+name+"-row-double-click.png");if(native)await Task.Delay((int)GetDoubleClickTime()+50);await Click();if(isOpen())throw new InvalidOperationException("Row double click failed to close details: "+name);if(native)nativeRowDoubleClickCases++;else routedRowDoubleClickCases++;}
        finally{if(native)SetCursorPos(oldCursor.X,oldCursor.Y);}
    }
    private async Task CheckListLayout0333(Action<string> save,Func<Task> layout)
    {
        Width=1120;Height=720;Navigate("wallets");await layout();var view=dashboard!;
        if(view.InspectorCard.IsVisible||view.InspectorColumn.ActualWidth!=0||Math.Abs(view.Records.ActualWidth-view.WalletColumns.ActualWidth)>3)throw new InvalidOperationException("Wallets inspector is not hidden initially.");
        save("ui-wpf-wallets-full-width-light.png");
        Button Toggle(int index)=>Descendants((DataGridRow)view.Records.ItemContainerGenerator.ContainerFromIndex(index)).OfType<Button>().Single(b=>AutomationProperties.GetName(b).StartsWith("Toggle details for ",StringComparison.Ordinal));
        Toggle(0).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await layout();
        if(!view.InspectorCard.IsVisible||view.FiatValue.Text.Length==0)throw new InvalidOperationException("Wallet inspector / Fiat did not open.");
        if(view.Send.Style==FindResource("Primary"))throw new InvalidOperationException("Inspector Send must be a standard button.");
        save("ui-wpf-wallets-inspector-light.png");
        Toggle(1).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await layout();
        if(!view.InspectorCard.IsVisible||selectedId!=((WalletRow)view.Records.Items[1]).Id)throw new InvalidOperationException("A different row closed the inspector instead of switching details.");
        Toggle(1).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await layout();if(view.InspectorCard.IsVisible)throw new InvalidOperationException("Wallet inspector toggle did not close.");
        await CheckRowDoubleClick(view.Records,()=>view.InspectorCard.IsVisible,save,"wallets");
        Width=2600;await layout();
        var address=Descendants(view.Records).OfType<MiddleAddressTextBlock>().First(a=>a.Address.StartsWith("0x"));
        // Win32 caps a normal window at the test monitor's tracking width.
        // Also exercise an explicitly wide native cell when that cap prevents
        // the full-address state on this monitor.
        if(address.Text!=address.Address){view.Records.Columns[3].Width=new DataGridLength(600);await layout();}
        if(address.Text!=address.Address)throw new InvalidOperationException($"Wide address cell never reached full text: window={ActualWidth}, cell={view.Records.Columns[3].ActualWidth}, text={address.ActualWidth}, font={address.FontSize}.");
        Width=900;await layout();
        if(!address.Text.Contains('…')||address.Text==address.Address||!address.Address.EndsWith(address.Text.Split('…').Last()))throw new InvalidOperationException("Shrinking the table failed to restore middle masking.");
        save("ui-wpf-wallets-remasked-minimum.png");Width=900;Left=SystemParameters.WorkArea.Left;Top=SystemParameters.WorkArea.Top;await layout();
        // Real native hover: verify the Fluent track expands, then hides after 3 s.
        var initial=view.Records.Items.Cast<WalletRow>().ToArray();view.Records.Items.Clear();
        foreach(var row in Enumerable.Range(0,30).SelectMany(i=>initial.Select(r=>r with{Id=r.Id+"-scroll-"+i})))view.Records.Items.Add(row);
        await layout();view.OverlayVerticalScrollBar();await layout();
        var scroll=(ScrollViewer)view.Records.Template.FindName("DG_ScrollViewer",view.Records);
        var bar=(ScrollBar)scroll.Template.FindName("PART_VerticalScrollBar",scroll);
        if(Math.Abs(bar.TransformToAncestor(view.Records).Transform(new Point(bar.ActualWidth,0)).X-view.Records.ActualWidth)>1.1)throw new InvalidOperationException("Scrollbar is inset from the table right edge.");
        if(QaForegroundWindow0343()==IntPtr.Zero){nativePointerChecksUnavailable=true;save("ui-wpf-scrollbar-disconnected-structural.png");Navigate("wallets");await layout();return;}
        var track=Descendants(bar).OfType<Track>().First();GetCursorPos(out var oldCursor);
        void Move(FrameworkElement element,double x,double y){var screen=element.PointToScreen(new Point(x,y));SetCursorPos((int)screen.X,(int)screen.Y);}
        try{
            Activate();Move(view.Records,80,90);await Task.Delay(250);await layout();
            if(bar.Opacity<.99)throw new InvalidOperationException("Entering scrollable owner did not reveal its scrollbar.");
            double thin=track.ActualWidth;Move(bar,bar.ActualWidth/2,bar.ActualHeight/2);await Task.Delay(350);await layout();
            if(!bar.IsMouseOver||track.ActualWidth<=thin)throw new InvalidOperationException("Native scrollbar did not expand on hover.");
            save("ui-wpf-scrollbar-hover-light.png");Move(view.Records,80,90);await Task.Delay(350);await layout();
            if(track.ActualWidth>=12)throw new InvalidOperationException("Native scrollbar did not shrink after mouse leave.");
            await Task.Delay(3100);await layout();if(bar.Opacity!=0&&!SystemParameters.HighContrast)throw new InvalidOperationException("Scrollbar did not hide after 3 seconds idle.");
            Move(view.Records,90,90);await Task.Delay(120);if(bar.Opacity<.99)throw new InvalidOperationException("Owner movement did not restore scrollbar.");
            nativeScrollbarHoverVerified=true;
        }finally{SetCursorPos(oldCursor.X,oldCursor.Y);Navigate("wallets");await layout();}
    }
}
