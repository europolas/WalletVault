using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;
namespace WalletVault;
public static class WalletTableVisuals {
    public static readonly DependencyProperty KeepThemeProperty=DependencyProperty.RegisterAttached("KeepTheme",typeof(bool),typeof(WalletTableVisuals),new PropertyMetadata(false,ThemeChanged));
    public static bool GetKeepTheme(DependencyObject element)=>(bool)element.GetValue(KeepThemeProperty);
    public static void SetKeepTheme(DependencyObject element,bool value)=>element.SetValue(KeepThemeProperty,value);
    private static void ThemeChanged(DependencyObject element,DependencyPropertyChangedEventArgs e) {
        if(element is not DataGrid table)return;
        if((bool)e.NewValue){AutoHideScrollbars.Enable(table);table.Loaded+=Loaded;table.IsEnabledChanged+=Enabled;}
        else{table.Loaded-=Loaded;table.IsEnabledChanged-=Enabled;}
    }
    private static void Loaded(object sender,RoutedEventArgs e){KeepNativeBackground((DataGrid)sender);Overlay((DataGrid)sender);}
    private static void Enabled(object sender,DependencyPropertyChangedEventArgs e){KeepNativeBackground((DataGrid)sender);Overlay((DataGrid)sender);}
    private static void KeepNativeBackground(DataGrid table) {
        table.ApplyTemplate();
        if(table.Template?.FindName("border",table) is not FrameworkElement border)return;
        foreach(var group in VisualStateManager.GetVisualStateGroups(border).OfType<VisualStateGroup>())
        foreach(var state in group.States.OfType<VisualState>().Where(s=>s.Name=="Disabled")) {
            if(state.Storyboard is not {} original)continue;
            var storyboard=original.Clone();
            var changes=storyboard.Children.Where(a=>a is ColorAnimationUsingKeyFrames && Storyboard.GetTargetName(a)=="border" && Storyboard.GetTargetProperty(a) is {} path &&
                // Compiled BAML uses "(0).(1)" with DependencyProperty
                // parameters instead of retaining the XAML property names.
                (path.Path.Contains("Background") || path.PathParameters.OfType<DependencyProperty>().Any(p=>p.Name=="Background"))).ToArray();
            if(changes.Length==0)continue;
            // .NET 10 Fluent animates the disabled grid to its template-scoped
            // white ControlLightColor. A Window brush override cannot replace
            // that scoped animation. Remove only this background animation from
            // this instantiated template; keep native layout/input/automation
            // and any other visual states or animations intact.
            foreach(var animation in changes)storyboard.Children.Remove(animation);
            state.Storyboard=storyboard;
            VisualStateManager.GoToState(table,"Normal",false);
            if(!table.IsEnabled)VisualStateManager.GoToState(table,"Disabled",false);
        }
    }
    internal const double ScrollbarWidth=12;
    internal static void Overlay(DataGrid table) {
        // Preserve the native Fluent scrollbar, input and automation. Its
        // default grid column reserves a blank header/row strip; overlay it.
        if(table.Template?.FindName("DG_ScrollViewer",table) is not ScrollViewer scroll)return;
        scroll.ApplyTemplate();
        if(scroll.Template.FindName("PART_ColumnHeadersPresenter",scroll) is System.Windows.Controls.Primitives.DataGridColumnHeadersPresenter presenter){
            presenter.ApplyTemplate();
            if(presenter.Template?.FindName("PART_FillerColumnHeader",presenter) is System.Windows.Controls.Primitives.DataGridColumnHeader filler){
                // Fluent gives this native header remainder a separate local
                // background. Match real headers, including disabled/loading.
                filler.SetResourceReference(Control.BackgroundProperty,"CanvasBrush");
                filler.SetResourceReference(Control.BorderBrushProperty,"StrokeBrush");
                filler.BorderThickness=new Thickness(0,0,0,1);
                filler.SeparatorVisibility=Visibility.Collapsed;
            }
        }
        if(scroll.Template.FindName("PART_VerticalScrollBar",scroll) is not System.Windows.Controls.Primitives.ScrollBar bar)return;
        if(Grid.GetColumn(bar)==1 && bar.Width==ScrollbarWidth)return;
        Grid.SetColumn(bar,1);bar.HorizontalAlignment=HorizontalAlignment.Right;
        bar.Margin=new Thickness(0);bar.Width=ScrollbarWidth;Panel.SetZIndex(bar,10);
    }
}
