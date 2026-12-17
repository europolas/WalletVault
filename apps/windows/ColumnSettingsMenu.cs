using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
namespace WalletVault;
public partial class MainWindow
{
    private void ShowColumnSettingsMenu(Button anchor,Func<WalletColumnPreference[]> get,Func<string,string> label,
        Func<WalletColumnPreference[],Task> persist,PlacementMode placement,string? pinnedFirst=null,bool alignRight=false)
    {
        var menu=new ContextMenu{FontFamily=FontFamily,PlacementTarget=anchor,Placement=placement,VerticalOffset=placement==PlacementMode.Top?-8:4};
        if(alignRight)
        {
            menu.Placement=PlacementMode.Custom;menu.VerticalOffset=0;
            menu.CustomPopupPlacementCallback=(popup,target,_)=>
            [
                new(new(target.Width-popup.Width,-popup.Height-8),PopupPrimaryAxis.Vertical),
                new(new(target.Width-popup.Width,target.Height+4),PopupPrimaryAxis.Vertical)
            ];
        }
        menu.Resources.MergedDictionaries.Add(Resources);
        var checks=new Dictionary<string,CheckBox>();
        bool updating=false;
        void UpdateChecks() {
            var columns=get();
            int visible=columns.Count(c=>c.Visible);
            updating=true;
            try{foreach(var column in columns){
                var check=checks[column.Id];
                check.IsChecked=column.Visible;
                check.IsEnabled=column.Id!=pinnedFirst&&(!column.Visible||visible>1);
                check.ToolTip=column.Id==pinnedFirst?"This column stays visible":column.Visible&&visible==1?"Keep at least one column visible":null;
            }}finally{updating=false;}
        }
        void Fill() {
            checks.Clear();
            menu.Items.Clear();var choices=get();
            for(int i=0;i<choices.Length;i++) {
                int index=i;var choice=choices[i];string title=label(choice.Id);
                var row=new Grid();row.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});row.ColumnDefinitions.Add(new(){Width=GridLength.Auto});row.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
                bool last=choice.Visible&&choices.Count(c=>c.Visible)==1;
                var check=new CheckBox{Content=title,IsChecked=choice.Visible,IsEnabled=!last&&choice.Id!=pinnedFirst,VerticalAlignment=VerticalAlignment.Center,MinWidth=174,Margin=new(0,0,12,0),ToolTip=choice.Id==pinnedFirst?"Time stays visible in the first column":last?"Keep at least one column visible":null};
                System.Windows.Automation.AutomationProperties.SetName(check,title);row.Children.Add(check);
                string earlierDirection=alignRight?"up":"left",laterDirection=alignRight?"down":"right";
                var earlier=new Button{Content="↑",MinWidth=28,MinHeight=28,Padding=new(4,0,4,0),Margin=new(0,0,4,0),ToolTip="Move column "+earlierDirection,IsEnabled=index>(pinnedFirst==null?0:1)};
                var later=new Button{Content="↓",MinWidth=28,MinHeight=28,Padding=new(4,0,4,0),ToolTip="Move column "+laterDirection,IsEnabled=choice.Id!=pinnedFirst&&index<choices.Length-1};
                System.Windows.Automation.AutomationProperties.SetName(earlier,"Move "+title+" "+earlierDirection);System.Windows.Automation.AutomationProperties.SetName(later,"Move "+title+" "+laterDirection);
                Grid.SetColumn(earlier,1);Grid.SetColumn(later,2);row.Children.Add(earlier);row.Children.Add(later);
                var item=new ColumnVisibilityMenuItem(check){Header=row,StaysOpenOnClick=true};
                AutomationProperties.SetName(item,title);
                menu.Items.Add(item);checks.Add(choice.Id,check);
                async Task Toggle(bool visible){await persist(get().Select(c=>c.Id==choice.Id?c with{Visible=visible}:c).ToArray());if(menu.IsOpen)UpdateChecks();}
                check.Checked+=async(_,_)=>{if(!updating)await Toggle(true);};
                check.Unchecked+=async(_,_)=>{if(!updating)await Toggle(false);};
                check.Click+=(_,e)=>e.Handled=true;
                async Task Move(int offset){var next=get().ToArray();(next[index],next[index+offset])=(next[index+offset],next[index]);await persist(next);if(menu.IsOpen)Fill();}
                earlier.Click+=async(_,e)=>{e.Handled=true;await Move(-1);};later.Click+=async(_,e)=>{e.Handled=true;await Move(1);};
            }
        }
        Fill();anchor.ContextMenu=menu;menu.IsOpen=true;
    }
}

// The checkbox and move buttons share a Fluent menu row. Expose the same
// visibility check on the row's UIA element without drawing a second check.
internal sealed class ColumnVisibilityMenuItem : MenuItem
{
    private readonly CheckBox visibility;

    internal ColumnVisibilityMenuItem(CheckBox visibility)
    {
        this.visibility=visibility;
        visibility.Checked+=(_,_)=>RaiseToggleChanged(ToggleState.Off,ToggleState.On);
        visibility.Unchecked+=(_,_)=>RaiseToggleChanged(ToggleState.On,ToggleState.Off);
    }

    protected override void OnClick()
    {
        if(visibility.IsEnabled)ToggleVisibility();
        base.OnClick();
    }

    protected override AutomationPeer OnCreateAutomationPeer()=>new ColumnVisibilityPeer(this);

    private void ToggleVisibility()=>visibility.SetCurrentValue(ToggleButton.IsCheckedProperty,visibility.IsChecked!=true);

    private void RaiseToggleChanged(ToggleState oldState,ToggleState state)=>
        UIElementAutomationPeer.FromElement(this)?.RaisePropertyChangedEvent(TogglePatternIdentifiers.ToggleStateProperty,oldState,state);

    private sealed class ColumnVisibilityPeer(ColumnVisibilityMenuItem item) : MenuItemAutomationPeer(item),IToggleProvider
    {
        public override object? GetPattern(PatternInterface pattern)=>pattern==PatternInterface.Toggle?this:base.GetPattern(pattern);
        protected override string GetHelpTextCore()=>item.visibility.ToolTip as string??base.GetHelpTextCore();
        ToggleState IToggleProvider.ToggleState=>item.visibility.IsChecked==true?ToggleState.On:ToggleState.Off;

        void IToggleProvider.Toggle()
        {
            if(!item.visibility.IsEnabled)throw new ElementNotEnabledException();
            item.ToggleVisibility();
        }
    }
}
