using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
namespace WalletVault;

public static class TableDetails
{
    internal const double ActionWidth=46;
    internal const double RowButtonSize=24;
    private static double ContentHeight=>Math.Max(28,28*TextScale.TableFactor);
    internal static double HeaderHeight=>Math.Max(32,ContentHeight);
    internal static double RowHeight=>ContentHeight+2*2; // Two extra DIP above and below centered content.
    // Use logical client width, already adjusted by WPF for the current monitor.
    internal static double InspectorWidth(double workspaceWidth) =>
        Math.Round(1.05 * Math.Clamp(Math.Round(workspaceWidth*.34),256,320));
    internal static double InspectorGap(double workspaceWidth) => workspaceWidth<800 ? 8 : 12;
    internal static string Mask(string value) => value.Length>10 ? value[..5]+"…"+value[^5..] : value;

    // Column widths at the two design viewports, indexed by source column (not display order).
    internal static void FitWallets(DataGrid grid) =>
        FitColumns(grid, [(135,190),(133,240),(149,240),(225,340),(173,312),(115,170)],
            [1,4,2],FluentTheme.WalletColumnIds,FluentTheme.WalletColumns);

    internal static void FitTransactions(DataGrid grid) =>
        FitColumns(grid, [(99,170),(135,190),(104,190),(101,190),(108,165),(95,190),(106,170),(146,202),(190,240)],
            [5,7,2,3],FluentTheme.TransactionColumnIds,FluentTheme.TransactionColumns);

    internal static void FitContacts(DataGrid grid) =>
        FitColumns(grid, [(164,320),(136,240),(158,280),(222,292)], [0,2,1]);

    private static void FitColumns(DataGrid grid,(int Open,int Closed)[] sizes,int[] compactColumns,
        string[]? ids=null,WalletColumnPreference[]? preferences=null)
    {
        double width=grid.ActualWidth;
        if(width<=0||grid.Columns.Count!=sizes.Length+1)return;
        bool compact=width<600;
        const double actionWidth=ActionWidth;
        void SetWidth(DataGridColumn column,double value)
        {
            if(column.MinWidth!=0)column.MinWidth=0;
            if(!column.Width.IsAbsolute||column.Width.Value!=value)column.Width=new DataGridLength(value);
        }
        SetWidth(grid.Columns[^1],actionWidth);
        var visible=Enumerable.Range(0,sizes.Length).Where(i=>preferences==null||
            preferences.Any(c=>c.Id==ids![i]&&c.Visible)).ToArray();
        if(compact&&visible.Length>2)
        {
            var preferred=compactColumns.Where(visible.Contains);
            double spacePerScale=(width-actionWidth)/TextScale.TableFactor;
            int count=spacePerScale>=400 ? compactColumns.Length : spacePerScale>=340 ? 3 : 2;
            visible=preferred.Concat(visible.OrderBy(i=>grid.Columns[i].DisplayIndex)).Distinct().Take(count).ToArray();
        }
        for(int i=0;i<sizes.Length;i++)
        {
            var state=visible.Contains(i)?Visibility.Visible:Visibility.Collapsed;
            if(grid.Columns[i].Visibility!=state)grid.Columns[i].Visibility=state;
        }
        double t=Math.Clamp((width-746)/452,0,1);
        // Leave room for the full decimal balance when only the currency and balance fit.
        double Weight(int i)
        {
            if(compact && sizes.Length==6 && visible.Contains(1) && visible.Contains(4))
                return i switch { 1=>96, 4=>158, _=>120 };
            if(compact && sizes.Length==9)
                return i switch { 2=>98, 3=>106, 5=>100, 7=>116, _=>112 };
            return sizes[i].Open+(sizes[i].Closed-sizes[i].Open)*t;
        }
        double sum=visible.Sum(Weight);
        double space=Math.Max(1,width-actionWidth);
        double used=0;
        foreach(int i in visible.OrderBy(i=>grid.Columns[i].DisplayIndex))
        {
            double next=used+space*Weight(i)/sum;
            SetWidth(grid.Columns[i],Math.Max(1,Math.Round(next)-Math.Round(used)));
            used=next;
        }
    }

    // Reserve a single footer row. When the remaining table is too narrow,
    // the same strip runs underneath both columns without resizing its buttons.
    internal static void FitFooter(Grid workspace,Border footer,Border details)
    {
        bool shared=details.Visibility==Visibility.Visible && workspace.ActualWidth<InspectorWidth(workspace.ActualWidth)+412;
        Grid.SetColumnSpan(footer,shared?2:1);
        Grid.SetRowSpan(details,shared?1:2);
    }

    internal static void DismissTooltip(FrameworkElement element)
    {
        if(element.ToolTip is ToolTip tooltip)tooltip.IsOpen=false;
        if(!element.IsMouseOver)return;
        ToolTipService.SetIsEnabled(element,false);
        MouseEventHandler? reset=null;
        reset=(_,_)=>{element.MouseLeave-=reset;ToolTipService.SetIsEnabled(element,true);};
        element.MouseLeave+=reset;
    }

    public static readonly DependencyProperty CloseTooltipOnClickProperty=DependencyProperty.RegisterAttached(
        "CloseTooltipOnClick",typeof(bool),typeof(TableDetails),new PropertyMetadata(false,(owner,args)=>
        {
            if(owner is Button button&&args.NewValue is true)button.Click+=(_,_)=>DismissTooltip(button);
        }));
    public static void SetCloseTooltipOnClick(DependencyObject element,bool value)=>element.SetValue(CloseTooltipOnClickProperty,value);
    public static bool GetCloseTooltipOnClick(DependencyObject element)=>(bool)element.GetValue(CloseTooltipOnClickProperty);

    public static readonly DependencyProperty KeepDetailsControlsWholeProperty=DependencyProperty.RegisterAttached(
        "KeepDetailsControlsWhole",typeof(bool),typeof(TableDetails),new PropertyMetadata(false,(owner,args)=>
        {
            if(owner is not ScrollViewer scroll||args.NewValue is not true)return;
            scroll.LayoutUpdated+=(_,_)=>UpdateDetailsControls(scroll);
        }));
    public static bool GetKeepDetailsControlsWhole(DependencyObject element)=>
        (bool)element.GetValue(KeepDetailsControlsWholeProperty);
    public static void SetKeepDetailsControlsWhole(DependencyObject element,bool value)=>
        element.SetValue(KeepDetailsControlsWholeProperty,value);

    private static void UpdateDetailsControls(ScrollViewer scroll)
    {
        if(!scroll.IsVisible||scroll.Content is not Panel content||
            scroll.Template.FindName("PART_ScrollContentPresenter",scroll) is not ScrollContentPresenter viewport)return;
        void Update(Panel panel)
        {
            foreach(var child in panel.Children.OfType<FrameworkElement>().Where(item=>item.IsVisible))
            {
                if(child is StackPanel stack)
                {
                    Update(stack);
                    continue;
                }
                var bounds=child.TransformToAncestor(viewport).TransformBounds(new Rect(child.RenderSize));
                bool whole=bounds.Top>=-.5&&bounds.Bottom<=viewport.ActualHeight+.5;
                child.Opacity=whole?1:0;
                child.IsHitTestVisible=whole;
            }
        }
        if(content is Grid)
            foreach(var section in content.Children.OfType<Panel>())Update(section);
        else Update(content);
    }

    internal const double FieldHeight=24;
    internal const double FieldGap=2;

    internal const double FooterHeight=28;
    internal static void BindClose(Button close,DataGrid table,Action dismiss)
    {
        void Close()
        {
            dismiss();
            table.Focus();
        }
        close.Click+=(_,_)=>Close();

    }
    internal static void UseSharedRows(DataGrid table)
    {
        AutoHideScrollbars.SetKeepVisible(table,true);
        table.GridLinesVisibility=DataGridGridLinesVisibility.None;
        table.LoadingRow+=(_,e)=>DesignState.SetRecordDivider(e.Row,e.Row.GetIndex()>0);
        table.Loaded+=(_,_)=>WalletTableVisuals.Overlay(table);
        table.RowHeight=RowHeight;
        table.ColumnHeaderHeight=HeaderHeight;
    }
    internal static void EnableRowToggle(DataGrid table,Action<object> toggle){
        table.MouseDoubleClick+=(_,e)=>{
            if(e.ChangedButton!=System.Windows.Input.MouseButton.Left||e.OriginalSource is not DependencyObject source)return;
            for(DependencyObject? node=source;node!=null&&node!=table;node=node is Visual?VisualTreeHelper.GetParent(node):LogicalTreeHelper.GetParent(node))if(node is ButtonBase)return;
            if(ItemsControl.ContainerFromElement(table,source) is DataGridRow row){e.Handled=true;toggle(row.Item);}
        };
    }
    internal static DataGridTemplateColumn Column(FrameworkElement resources,Action<object> toggle,string? actionNamePath=null)
    {
        var icon=new FrameworkElementFactory(typeof(TextBlock));
        icon.SetValue(TextBlock.TextProperty,"\uE712");
        icon.SetResourceReference(TextBlock.FontFamilyProperty,"SymbolThemeFontFamily");
        icon.SetValue(TextBlock.FontSizeProperty,14d);
        icon.SetResourceReference(TextBlock.ForegroundProperty,"TableActionIconBrush");
        icon.SetValue(UIElement.IsHitTestVisibleProperty,false);
        var button=new FrameworkElementFactory(typeof(Button));
        button.SetResourceReference(FrameworkElement.StyleProperty,"RecordActionButton");
        button.SetValue(Control.HorizontalContentAlignmentProperty,HorizontalAlignment.Center);
        button.SetValue(FrameworkElement.MinHeightProperty,RowButtonSize);
        button.SetValue(FrameworkElement.WidthProperty,RowButtonSize);
        button.SetValue(FrameworkElement.HeightProperty,RowButtonSize);
        button.SetValue(Control.PaddingProperty,new Thickness(0));
        button.SetValue(FrameworkElement.HorizontalAlignmentProperty,HorizontalAlignment.Center);
        button.SetValue(FrameworkElement.MarginProperty,new Thickness(0,0,WalletTableVisuals.ScrollbarWidth,0));
        button.SetValue(FrameworkElement.VerticalAlignmentProperty,VerticalAlignment.Center);
        button.SetValue(FrameworkElement.ToolTipProperty,"Show / hide details");
        button.SetValue(AutomationProperties.NameProperty,"Toggle row details");
        button.AppendChild(icon);
        if(actionNamePath!=null)button.SetBinding(AutomationProperties.NameProperty,new Binding(actionNamePath));
        button.AddHandler(Button.ClickEvent,new RoutedEventHandler((sender,e)=>{e.Handled=true;if(sender is Button {DataContext:{} row} button){DismissTooltip(button);toggle(row);}}));
        return new DataGridTemplateColumn{Header="",SortMemberPath="__details",Width=ActionWidth,MinWidth=ActionWidth,MaxWidth=ActionWidth,CanUserSort=false,CanUserResize=false,HeaderStyle=(Style)resources.FindResource("RecordColumnHeader"),CellTemplate=new DataTemplate{VisualTree=button}};
    }
}
