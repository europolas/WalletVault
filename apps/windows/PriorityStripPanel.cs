using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace WalletVault;

internal class AdaptiveStatusButton : Button
{
    internal readonly string Key;
    private readonly Border dot=new(){Width=6,Height=6,CornerRadius=new(3),Margin=new(0,0,5,0),VerticalAlignment=VerticalAlignment.Center};
    private readonly TextBlock label=new(){VerticalAlignment=VerticalAlignment.Center,TextWrapping=TextWrapping.NoWrap};
    private readonly TextBlock shortcut=new(){VerticalAlignment=VerticalAlignment.Center,FontFamily=new("Consolas")};
    private readonly Border keycap=new(){Margin=new(8,0,0,0),Padding=new(4,0,4,0),CornerRadius=new(3),BorderThickness=new(1),VerticalAlignment=VerticalAlignment.Center,Visibility=Visibility.Collapsed};
    private readonly TextBlock suffix=new(){VerticalAlignment=VerticalAlignment.Center,FontWeight=FontWeights.SemiBold,Margin=new(5,0,0,0)};
    private readonly ContentControl icon=new(){Name="StatusIcon",Width=16,MinHeight=16,HorizontalContentAlignment=HorizontalAlignment.Center,VerticalContentAlignment=VerticalAlignment.Center,Margin=new(0,0,5,0),VerticalAlignment=VerticalAlignment.Center};
    private readonly TextBlock badgeText=new(){FontWeight=FontWeights.SemiBold,VerticalAlignment=VerticalAlignment.Center,HorizontalAlignment=HorizontalAlignment.Center};
    private readonly Border badge=new(){CornerRadius=new(10),MinWidth=16,Padding=new(4,0,4,0),Margin=new(4,0,0,0),VerticalAlignment=VerticalAlignment.Center,Visibility=Visibility.Collapsed};
    private string full="",shortText="",minimumText="";
    internal int Level {get;private set;}
    internal bool Alert {get;private set;}
    internal bool Failure {get;private set;}
    public bool PointerFocus {get=> (bool)GetValue(PointerFocusProperty); set=>SetValue(PointerFocusProperty,value);}
    public static readonly DependencyProperty PointerFocusProperty=DependencyProperty.Register(
        nameof(PointerFocus),typeof(bool),typeof(AdaptiveStatusButton),new PropertyMetadata(false));
    internal string FullLabel=>full;
    internal string VisibleLabel=>label.Text;
    internal AdaptiveStatusButton(string key,string glyph)
    {
        Key=key;MinWidth=0;MinHeight=0;Padding=new(11,0,11,0);Margin=new(0);
        BorderThickness=key is "activity" or "chip"?new(0):new(0,0,1,0);
        SetResourceReference(StyleProperty,"StatusStripPointerButton");
        HorizontalContentAlignment=HorizontalAlignment.Left;
        SetResourceReference(BackgroundProperty,"CanvasBrush");SetResourceReference(BorderBrushProperty,"StrokeBrush");
        SetResourceReference(ForegroundProperty,"TextBrush");
        icon.Content=AssetIcons.Symbol(glyph,14);
        var row=new StackPanel{Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center};
        badge.Child=badgeText;row.Children.Add(dot);row.Children.Add(icon);row.Children.Add(label);row.Children.Add(badge);row.Children.Add(suffix);Content=row;
        if(key=="activity")
        {
            keycap.SetResourceReference(Border.BorderBrushProperty,"StrokeBrush");
            shortcut.SetResourceReference(TextBlock.ForegroundProperty,"SecondaryTextBrush");
            keycap.Child=shortcut;
            row.Children.Add(keycap);
        }
        if(key is "activity" or "chip")icon.Visibility=Visibility.Collapsed;
        if(key=="overflow")
        {
            var chevron=new TextBlock{Width=12,Height=12,Margin=new(4,0,0,0),VerticalAlignment=VerticalAlignment.Center};
            chevron.SetResourceReference(StyleProperty,"NativeDropdownChevron");
            row.Children.Add(chevron);
        }
        if(key is "activity" or "overflow")dot.Visibility=Visibility.Collapsed;
        if(key is "verified" or "auto-lock")
        {
            row.Children.Remove(icon);row.Children.Add(icon);icon.Margin=new(5,0,0,0);
        }
        suffix.Visibility=Visibility.Collapsed;
        label.LineHeight=suffix.LineHeight=14;
        label.LineStackingStrategy=suffix.LineStackingStrategy=LineStackingStrategy.BlockLineHeight;
        label.FontSize=suffix.FontSize=12;KeyboardNavigation.SetDirectionalNavigation(this,KeyboardNavigationMode.Continue);
        PreviewMouseDown+=(_,_)=>PointerFocus=true;
        LostKeyboardFocus+=(_,_)=>PointerFocus=false;
        PreviewKeyDown+=(_,_)=>PointerFocus=false;
    }
    internal void Update(string fullValue,string shortValue,string minimumValue,string detail,StatusSeverity severity,double? percent=null,string action="")
    {
        if(Key=="chip"&&minimumValue.Length>0)detail+=" · "+minimumValue;
        full=fullValue;shortText=shortValue;minimumText=minimumValue;ToolTip=detail;Alert=severity is StatusSeverity.Error or StatusSeverity.Warning;Failure=severity==StatusSeverity.Error;
        dot.SetResourceReference(Border.BackgroundProperty,Key=="setup"?"FirstRunSetupIndicatorBrush":DotBrush(severity));
        suffix.Text=Key=="activity"?"":action;
        suffix.Visibility=suffix.Text.Length>0?Visibility.Visible:Visibility.Collapsed;
        if(Key=="activity")shortcut.Text=action;
        if(Key=="verified")icon.Visibility=severity==StatusSeverity.Healthy?Visibility.Visible:Visibility.Hidden;
        AutomationProperties.SetName(this,detail);AutomationProperties.SetHelpText(this,detail);
        if(Key=="chip")
        {
            SetResourceReference(ForegroundProperty,severity==StatusSeverity.Error&&!SystemParameters.HighContrast?"ErrorBrush":"TextBrush");
            AutomationProperties.SetLiveSetting(this,severity==StatusSeverity.Error?AutomationLiveSetting.Assertive:AutomationLiveSetting.Polite);
        }
        Apply(Level);
    }
    internal void SetBadge(int count)
    {
        badgeText.Text=count.ToString();badge.Visibility=count>0?Visibility.Visible:Visibility.Collapsed;
        badgeText.FontSize=10*Math.Clamp(TextScale.Factor,1,2);badge.Height=Math.Max(16,12*Math.Clamp(TextScale.Factor,1,2)+4);
        badge.SetResourceReference(Border.BackgroundProperty,"ErrorBrush");badgeText.Foreground=SystemParameters.HighContrast?SystemColors.WindowBrush:FluentTheme.Dark?Brushes.Black:Brushes.White;
    }
    internal static string DotBrush(StatusSeverity severity)=>severity switch
    {
        StatusSeverity.Healthy=>"SuccessBrush",StatusSeverity.Running=>"AccentBrush",
        StatusSeverity.Warning=>"WarningBrush",StatusSeverity.Error=>"ErrorBrush",_=>"SecondaryTextBrush"
    };
    internal double MeasureWidth(int level,string? overflowText=null,bool compactPadding=false)
    {
        if(level>=3)return 0;
        var dpi=VisualTreeHelper.GetDpi(this);
        double Width(string value,TextBlock style,double size)
        {
            if(value.Length==0)return 0;
            var text=new FormattedText(value,Language.GetSpecificCulture(),FlowDirection,
                new Typeface(style.FontFamily,style.FontStyle,style.FontWeight,style.FontStretch),
                size,Brushes.Black,null,TextOptions.GetTextFormattingMode(this),dpi.PixelsPerDip);
            return Math.Ceiling(text.WidthIncludingTrailingWhitespace*dpi.DpiScaleX)/dpi.DpiScaleX;
        }
        double size=12*Math.Clamp(TextScale.Factor,1,2);
        double width=Math.Min(Width(overflowText??TextAt(level),label,size),LabelLimit(level))+2*HorizontalPadding(compactPadding)+
            BorderThickness.Left+BorderThickness.Right+Margin.Left+Margin.Right;
        if(dot.Visibility!=Visibility.Collapsed)width+=dot.Width+dot.Margin.Left+dot.Margin.Right;
        if(icon.Visibility!=Visibility.Collapsed)width+=icon.Width+icon.Margin.Left+icon.Margin.Right;
        if(badge.Visibility!=Visibility.Collapsed)width+=badge.Margin.Left+
            Math.Max(badge.MinWidth,Width(badgeText.Text,badgeText,badgeText.FontSize)+badge.Padding.Left+badge.Padding.Right);
        if(ShowSuffix(level))width+=Width(suffix.Text,suffix,size)+suffix.Margin.Left;
        if(Key=="activity"&&level==0&&shortcut.Text.Length>0)
            width+=Width(shortcut.Text,shortcut,size-1)+keycap.Padding.Left+keycap.Padding.Right+keycap.BorderThickness.Left+keycap.BorderThickness.Right+keycap.Margin.Left;
        if(Key=="overflow")width+=16;
        return Math.Ceiling(width*dpi.DpiScaleX)/dpi.DpiScaleX;
    }
    private string TextAt(int level)=>Key=="chip"?(level==0?full:level==1||suffix.Text.Length==0&&!Alert?shortText:minimumText):shortText;
    private bool ShowSuffix(int level)=>suffix.Text.Length>0&&(Key!="chip"||level<2||Alert);
    private double LabelLimit(int level)=>Key=="chip"&&level>=2?128:double.PositiveInfinity;
    private double HorizontalPadding(bool compact) => compact && Key != "activity" ? 5 : 11;
    internal void Apply(int level, bool? compactPadding = null)
    {
        Level=level;
        if (compactPadding is bool compact) Padding = new(HorizontalPadding(compact), 0, HorizontalPadding(compact), 0);
        Visibility=level>=3?Visibility.Collapsed:Visibility.Visible;
        label.Text=TextAt(level);
        suffix.Visibility=ShowSuffix(level)?Visibility.Visible:Visibility.Collapsed;
        label.MaxWidth=LabelLimit(level);
        label.TextTrimming=Key=="chip"&&level>=2?TextTrimming.CharacterEllipsis:TextTrimming.None;
        label.FontSize=suffix.FontSize=12*Math.Clamp(TextScale.Factor,1,2);
        if(Key=="activity")
        {
            shortcut.FontSize=label.FontSize-1;
            keycap.Visibility=level==0&&shortcut.Text.Length>0?Visibility.Visible:Visibility.Collapsed;
        }
    }

}

internal sealed class StatusOverflowButton : AdaptiveStatusButton
{
    internal Action? BeforeOpen;
    internal StatusOverflowButton():base("overflow","\uE712"){}
    internal void Open()
    {
        if(ContextMenu?.IsOpen==true)return;
        BeforeOpen?.Invoke();
        if(ContextMenu is not {} menu)return;
        menu.PlacementTarget=this;menu.Placement=System.Windows.Controls.Primitives.PlacementMode.Top;
        menu.VerticalOffset=-4;
        RoutedEventHandler? opened=null;
        opened=(_,_)=>{menu.Opened-=opened;menu.Dispatcher.InvokeAsync(()=>menu.Items.OfType<MenuItem>().FirstOrDefault(item=>item.Focusable)?.Focus(),System.Windows.Threading.DispatcherPriority.Input);};
        menu.Opened+=opened;menu.IsOpen=true;
    }
    protected override AutomationPeer OnCreateAutomationPeer()=>new OverflowPeer(this);
    private sealed class OverflowPeer(StatusOverflowButton owner):ButtonAutomationPeer(owner),IExpandCollapseProvider
    {
        protected override AutomationControlType GetAutomationControlTypeCore()=>AutomationControlType.SplitButton;
        public override object? GetPattern(PatternInterface pattern)=>pattern==PatternInterface.ExpandCollapse?this:base.GetPattern(pattern);
        public ExpandCollapseState ExpandCollapseState=>owner.ContextMenu?.IsOpen==true?ExpandCollapseState.Expanded:ExpandCollapseState.Collapsed;
        public void Expand()=>owner.Open();public void Collapse(){if(owner.ContextMenu is {} menu)menu.IsOpen=false;}
    }
}

internal sealed class PriorityStripPanel : Panel
{
    internal event Action? OverflowChanged;
    private string hiddenKey="";
    internal IReadOnlyList<AdaptiveStatusButton> Hidden=>InternalChildren.OfType<AdaptiveStatusButton>()
        .Where(b=>b.Key is not ("activity" or "chip" or "overflow")&&b.Level>=3).ToArray();
    private static readonly string[] HideFirst=["backups","monero-node","tpm","verified","phone","sol-rpc","profile","protection","auto-lock"];
    internal double LastAvailableWidth {get;private set;}
    internal double LastPredictedWidth {get;private set;}
    protected override Size MeasureOverride(Size available)
    {
        double width=LastAvailableWidth=available.Width;
        var buttons=InternalChildren.OfType<AdaptiveStatusButton>().ToDictionary(b=>b.Key);
        var levels=buttons.Keys.ToDictionary(key=>key,_=>0);
        var overflow=buttons.GetValueOrDefault("overflow");
        var chip=buttons.GetValueOrDefault("chip");
        var activity=buttons.GetValueOrDefault("activity");
        var widths=new Dictionary<(string,int),double>();
        bool compactPadding = false;
        int HiddenCount()=>HideFirst.Count(key=>levels.GetValueOrDefault(key)==3);
        double Measure()
        {
            int hidden=HiddenCount();
            double total=hidden==0||overflow==null?0:overflow.MeasureWidth(0,$"+{hidden}",compactPadding);
            foreach(var button in buttons.Values)
            {
                if(button.Key=="overflow")continue;
                int level=levels[button.Key];
                var slot=(button.Key,level);
                if(!widths.TryGetValue(slot,out double measured))
                    widths[slot]=measured=button.MeasureWidth(level,compactPadding:compactPadding);
                total+=measured;
            }
            return total;
        }
        double predicted=Measure();
        void Fit(AdaptiveStatusButton? button,int level)
        {
            if(predicted<=width+.01||button==null)return;
            levels[button.Key]=level;
            predicted=Measure();
        }
        Fit(chip,1);
        if (predicted > width + .01)
        {
            double normal = predicted;
            compactPadding = true;
            widths.Clear();
            predicted = Measure();
            if (predicted > width + .01)
            {
                compactPadding = false;
                widths.Clear();
                predicted = normal;
            }
        }
        Fit(chip,2);
        Fit(activity,1);
        if(predicted>width+.01)
        {
            compactPadding=true;
            widths.Clear();
            predicted=Measure();
        }
        foreach (string key in HideFirst)
        {
            if(buttons.TryGetValue(key,out var button)&&!button.Alert)Fit(button,3);
        }
        Fit(chip,3);
        if (predicted > width + .01)
        {
            compactPadding = true;
            widths.Clear();
            predicted = Measure();
        }
        foreach (string key in HideFirst)
        {
            if(buttons.TryGetValue(key,out var button)&&button.Alert)Fit(button,3);
        }
        LastPredictedWidth=predicted;
        if(overflow!=null)
        {
            int hidden=HiddenCount();
            string caption=$"+{hidden}";
            if(overflow.FullLabel!=caption)overflow.Update(caption,caption,caption,$"More status, {hidden} items",StatusSeverity.Info);
            levels["overflow"]=hidden==0?3:0;
        }
        double actual=0;
        foreach(var button in buttons.Values)
        {
            button.Apply(levels[button.Key],compactPadding);
            button.Measure(new Size(double.PositiveInfinity,29));
            actual+=button.DesiredSize.Width;
        }
        string next=string.Join(',',Hidden.Select(b=>b.Key));
        if(next!=hiddenKey){hiddenKey=next;Dispatcher.InvokeAsync(()=>OverflowChanged?.Invoke());}
        // Honour the finite measure constraint so the layout is recomputed when this
        // host is narrower than the window (for example with enlarged text).
        return new Size(Math.Min(width,actual),Math.Max(29,buttons.Values.Select(b=>b.DesiredSize.Height).DefaultIfEmpty(29).Max()));
    }
    protected override Size ArrangeOverride(Size final)
    {
        var buttons=InternalChildren.OfType<AdaptiveStatusButton>().Where(b=>b.Visibility==Visibility.Visible).ToArray();
        double remaining=Math.Max(0,final.Width-buttons.Sum(b=>b.DesiredSize.Width)),x=0;
        var rightGroup=buttons.FirstOrDefault(b=>b.Key is "chip" or "activity");
        foreach(var b in buttons){if(ReferenceEquals(b,rightGroup))x+=remaining;b.Arrange(new Rect(x,0,Math.Max(0,b.DesiredSize.Width),final.Height));x+=b.DesiredSize.Width;}
        return final;
    }
}
