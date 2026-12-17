using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace WalletVault;

public partial class MainWindow
{
    private ContextMenu? statusVisibilityMenu;

    private void InitializeStatusStripMenu()
    {
        FooterArea.AddHandler(MouseRightButtonUpEvent,new MouseButtonEventHandler((_,e)=>
        {
            e.Handled=true;
            if(!ActivityLocked)OpenStatusVisibilityMenu(StatusButtonAt(e.OriginalSource as DependencyObject),keyboard:false,e.GetPosition(FooterArea));
        }),handledEventsToo:true);
        AddHandler(Keyboard.PreviewKeyDownEvent,new KeyEventHandler((_,e)=>
        {
            var key=e.Key==Key.System?e.SystemKey:e.Key;
            if(key!=Key.Apps && (key!=Key.F10 || Keyboard.Modifiers!=ModifierKeys.Shift))return;
            if(ActivityLocked)return;
            var button=StatusButtonAt(e.OriginalSource as DependencyObject);
            if(button==null && FooterArea.IsKeyboardFocusWithin)
                button=StatusButtonAt(Keyboard.FocusedElement as DependencyObject);
            if(button==null)return;
            e.Handled=true;
            OpenStatusVisibilityMenu(button,keyboard:true);
        }),handledEventsToo:true);
        FooterArea.AddHandler(ContextMenuService.ContextMenuOpeningEvent,new ContextMenuEventHandler((_,e)=>
        {
            if(ActivityLocked||e.CursorLeft!=-1||e.CursorTop!=-1||
                StatusButtonAt(Keyboard.FocusedElement as DependencyObject) is not {} button)return;
            e.Handled=true;
            OpenStatusVisibilityMenu(button,keyboard:true);
        }),handledEventsToo:true);
    }

    private AdaptiveStatusButton? StatusButtonAt(DependencyObject? source)
    {
        while(source!=null && !ReferenceEquals(source,FooterArea))
        {
            if(source is AdaptiveStatusButton button)return button;
            source=source is Visual ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
        }
        return null;
    }

    private MenuItem StatusMenuItem(string title)
    {
        var item=new MenuItem { Header=title, Padding=new Thickness(0) };
        item.SetResourceReference(StyleProperty,"StatusContextMenuItem");
        return item;
    }

    private ContextMenu BuildStatusVisibilityMenu(AdaptiveStatusButton? button)
    {
        var menu=new ContextMenu {
            MinWidth=216, UseLayoutRounding=true,
            Template=(ControlTemplate)FindResource("StatusMenuTemplate"),
            ItemsPanel=(ItemsPanelTemplate)FindResource("StatusMenuPanel"),
            Background=(Brush)FindResource("ControlBrush"),
            BorderBrush=(Brush)FindResource("StrokeBrush")
        };
        var preferences=activityPanel!.Preferences;
        void AddAction(string title,Action execute)
        {
            var item=StatusMenuItem(title);
            item.Click+=(_,_)=>execute();
            menu.Items.Add(item);
        }
        if(button!=null && statusButtons.ContainsKey(button.Key))
        {
            string key=button.Key;
            var model=Segment(key=="sol-rpc"?rpcStatusKey:key);
            AddAction("Copy value (redacted)",()=>Clipboard.SetText(ActivityRedaction.MaskPersonal(model.AccessibleText)));
            if(key=="auto-lock")
            {
                AddAction("Lock now · Ctrl+Shift+L",()=>_=LockSftp());
                AddAction("Application lock settings",()=>OpenActivityDestination(key));
            }
            else
            {
                AddAction("Open in Activity & Status",()=>
                {
                    ShowActivityPanel("Status");
                    activityPanel?.FocusStatus(model.Key);
                });
                AddAction("Open settings or page",()=>OpenActivityDestination(key));
            }
        }
        else if(button?.Key=="activity")
            AddAction("Open Activity & Status",()=>ShowActivityPanel("Activity"));
        else if(button?.Key=="chip" && focusedActivity is {} current)
            AddAction("Open operation in Activity",()=>{ShowActivityPanel("Activity");activityPanel?.FocusOperation(current);});
        if(menu.Items.Count>0)menu.Items.Add(new Separator());
        AddAction("Reset to default",()=>
        {
            preferences.HiddenStatusItems=[];
            preferences.Save();
            RefreshActivityStrip();
        });
        menu.Items.Add(new Separator());
        foreach(var (key,title) in ActivityPanelPreferences.StatusItems)
        {
            var item=StatusMenuItem(title);
            item.IsCheckable=true;
            item.IsChecked=preferences.ShowsStatusItem(key);
            item.IsEnabled=key!="activity";
            item.StaysOpenOnClick=true;
            System.Windows.Automation.AutomationProperties.SetName(item,title);
            void UpdateVisibility(object sender,RoutedEventArgs e)
            {
                preferences.SetStatusItem(key,item.IsChecked);
                preferences.Save();
                RefreshActivityStrip();
            }
            item.Checked+=UpdateVisibility;
            item.Unchecked+=UpdateVisibility;
            menu.Items.Add(item);
        }
        return menu;
    }

    private void OpenStatusVisibilityMenu(AdaptiveStatusButton? button,bool keyboard,Point? click=null)
    {
        if(activityPanel==null || statusVisibilityMenu?.IsOpen==true)return;
        var menu=statusVisibilityMenu=BuildStatusVisibilityMenu(button);
        menu.PlacementTarget=FooterArea;
        menu.Placement=PlacementMode.Custom;
        var dpi=VisualTreeHelper.GetDpi(FooterArea);
        var origin=FooterArea.PointToScreen(new Point());
        var work=WindowWorkArea();
        double left=Math.Max(0,work.Left-origin.X/dpi.DpiScaleX);
        double right=Math.Min(FooterArea.ActualWidth,work.Right-origin.X/dpi.DpiScaleX);
        double anchorY=origin.Y/dpi.DpiScaleY;
        double bottom=Math.Min(anchorY-4,work.Bottom-4);
        // Fit complete rows above the strip. Leave room for the border and DPI rounding.
        double available=Math.Max(1,Math.Floor(bottom-work.Top)-4);
        var items=menu.Items.OfType<MenuItem>().ToArray();
        var dividers=menu.Items.OfType<Separator>().ToArray();
        foreach(var divider in dividers)
        {
            divider.Template=(ControlTemplate)FindResource("StatusMenuDivider");
            divider.Background=menu.BorderBrush;
            divider.Height=1;
            divider.Margin=new Thickness(0,4,0,4);
        }
        double height=Math.Floor((available-9*dividers.Length)/items.Length);
        double minimum=Math.Ceiling(20*TextScale.Factor);
        double rowHeight=Math.Clamp(height,minimum,Math.Max(32,minimum));
        foreach(var item in items)item.Height=rowHeight;
        menu.MaxHeight=available+2;
        menu.PreviewKeyDown+=(_,e)=>
        {
            if(e.Key is not (Key.Home or Key.End))return;
            var enabled=items.Where(item=>item.IsEnabled);
            var target=e.Key==Key.End?enabled.LastOrDefault():enabled.FirstOrDefault();
            if(target==null)return;
            e.Handled=true;
            target.Focus();
            target.BringIntoView();
        };
        double pointerX=keyboard&&button!=null?button.TranslatePoint(new Point(),FooterArea).X:
            (click??Mouse.GetPosition(FooterArea)).X;
        double anchorX=Math.Clamp(pointerX,left,Math.Max(left,right));
        menu.PlacementRectangle=new Rect(anchorX,0,0,0);
        menu.CustomPopupPlacementCallback=(size,_,_)=>
        [
            new CustomPopupPlacement(new Point(anchorX-left>=size.Width?-size.Width:0,
                bottom-anchorY-size.Height),PopupPrimaryAxis.Horizontal)
        ];
        menu.Closed+=(_,_)=>
        {
            statusVisibilityMenu=null;
            if(!keyboard||ActivityLocked)return;
            if(button?.IsVisible==true)button.Focus();
            else activityToggle.Focus();
        };
        if(keyboard)menu.Opened+=(_,_)=> menu.Dispatcher.InvokeAsync(() =>
        {
            if(menu.IsOpen&&menu.Items.OfType<MenuItem>().FirstOrDefault(item=>item.IsEnabled) is {} first)
            {
                FocusManager.SetFocusedElement(menu,first);
                first.Focus();
            }
        },System.Windows.Threading.DispatcherPriority.Input);
        menu.IsOpen=true;
    }

    private void SetStatusStripItems(bool setup,bool showOperation)
    {
        var preferences=activityPanel!.Preferences;
        var visible=setup?new List<AdaptiveStatusButton>{setupNeeded}:
            statusButtons.Values.Where(button=>preferences.ShowsStatusItem(button.Key) && (button.Key!="phone" || !standardProtection)).ToList();
        if(!setup)visible.Add(statusOverflow);
        if(!setup && showOperation && preferences.ShowsStatusItem("chip"))visible.Add(activityChip);
        visible.Add(activityToggle);
        foreach(var button in priorityStrip.Children.OfType<AdaptiveStatusButton>().ToArray())
            if(!visible.Contains(button))priorityStrip.Children.Remove(button);
        for(int i=0;i<visible.Count;i++)
            if(!priorityStrip.Children.Contains(visible[i]))priorityStrip.Children.Insert(i,visible[i]);
    }
}
