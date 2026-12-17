using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;

namespace WalletVault;

// Keep the native Fluent controls and their layout/hit targets; fade only the
// idle scrollbar. Mouse, keyboard and touch scrolling reveal it again.
public static class AutoHideScrollbars
{
    public static readonly DependencyProperty ManagedProperty=DependencyProperty.RegisterAttached("Managed",typeof(bool),typeof(AutoHideScrollbars),new PropertyMetadata(false,(o,e)=>{if(e.NewValue is true&&o is FrameworkElement f)Enable(f);}));
    public static bool GetManaged(DependencyObject owner)=>(bool)owner.GetValue(ManagedProperty);
    public static void SetManaged(DependencyObject owner,bool value)=>owner.SetValue(ManagedProperty,value);
    public static readonly DependencyProperty KeepVisibleProperty=DependencyProperty.RegisterAttached(
        "KeepVisible",typeof(bool),typeof(AutoHideScrollbars),new FrameworkPropertyMetadata(false,FrameworkPropertyMetadataOptions.Inherits));
    public static bool GetKeepVisible(DependencyObject owner)=>(bool)owner.GetValue(KeepVisibleProperty);
    public static void SetKeepVisible(DependencyObject owner,bool value)=>owner.SetValue(KeepVisibleProperty,value);
    private static readonly DependencyProperty EnabledProperty=DependencyProperty.RegisterAttached("Enabled",typeof(bool),typeof(AutoHideScrollbars));
    public static void Enable(FrameworkElement owner)
    {
        if((bool)owner.GetValue(EnabledProperty))return;owner.SetValue(EnabledProperty,true);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        ScrollViewer? viewer = null;
        ScrollBar[] bars = [];
        bool hovered = false;
        void Hide()
        {
            timer.Stop();
            foreach (var bar in bars)
            {
                bool visible = GetKeepVisible(bar) || SystemParameters.HighContrast || hovered ||
                    bar.IsMouseCaptureWithin || bar.IsKeyboardFocusWithin;
                bar.Opacity = visible ? 1 : 0;
                bar.IsHitTestVisible = visible;
            }
        }
        void Reveal()
        {
            foreach (var bar in bars.Where(bar => bar.Visibility == Visibility.Visible && bar.Maximum > bar.Minimum))
            {
                bar.Opacity = 1;
                bar.IsHitTestVisible = true;
            }
            timer.Stop();
            if (!hovered) timer.Start();
        }
        void Changed(object sender, ScrollChangedEventArgs e)
        {
            if (e.VerticalChange != 0 || e.HorizontalChange != 0) Reveal();
        }
        void Enter(object sender, System.Windows.Input.MouseEventArgs e)
        {
            hovered = true;
            Reveal();
        }
        void Leave(object sender, System.Windows.Input.MouseEventArgs e)
        {
            hovered = false;
            Hide();
        }
        void Wheel(object sender, System.Windows.Input.MouseWheelEventArgs e) => Reveal();
        void Focus(object sender, RoutedEventArgs e) => Hide();
        void AccessibilityChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(SystemParameters.HighContrast)) Hide();
        }
        timer.Tick += (_, _) => Hide();
        owner.Loaded += (_, _) =>
        {
            viewer = owner as ScrollViewer ?? Descendants(owner).OfType<ScrollViewer>().FirstOrDefault();
            viewer?.ApplyTemplate();
            bars = Descendants(owner).OfType<ScrollBar>().ToArray();
            if (viewer != null) viewer.ScrollChanged += Changed;
            owner.PreviewMouseWheel += Wheel;owner.MouseEnter+=Enter;owner.MouseLeave+=Leave;owner.PreviewMouseMove+=Enter;
            SystemParameters.StaticPropertyChanged += AccessibilityChanged;
            foreach (var bar in bars) { bar.GotKeyboardFocus += Focus; bar.LostKeyboardFocus += Focus; }
            hovered = owner.IsMouseOver;
            Hide();
        };
        owner.Unloaded += (_, _) =>
        {
            timer.Stop();
            if (viewer != null) viewer.ScrollChanged -= Changed;
            owner.PreviewMouseWheel -= Wheel;owner.MouseEnter-=Enter;owner.MouseLeave-=Leave;owner.PreviewMouseMove-=Enter;
            SystemParameters.StaticPropertyChanged -= AccessibilityChanged;
            foreach (var bar in bars) { bar.GotKeyboardFocus -= Focus; bar.LostKeyboardFocus -= Focus; }
            bars = []; viewer = null;hovered = false;
        };
    }
    private static IEnumerable<DependencyObject> Descendants(DependencyObject node)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }
}
