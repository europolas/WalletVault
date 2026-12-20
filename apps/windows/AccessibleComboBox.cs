using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace WalletVault;

// WPF exposes both a visual popup item and a logical selector item to UIA.
internal sealed class AccessibleComboBox : ComboBox
{
    private Window? owner;
    public bool TrimSelection { get; set; }

    protected override Size MeasureOverride(Size constraint)
    {
        Size size = base.MeasureOverride(constraint);
        if (IsEditable || SelectedIndex < 0 || !FormatSelection(this)) return size;
        return base.MeasureOverride(constraint);
    }

    // The closed Fluent selector generates a TextBlock for string and
    // DisplayMemberPath values. Leave custom item templates and popups alone.
    private bool FormatSelection(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); ++i)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is ContentPresenter presenter && presenter.TemplatedParent == this)
            {
                if (VisualTreeHelper.GetChildrenCount(presenter) == 1 &&
                    VisualTreeHelper.GetChild(presenter, 0) is TextBlock text &&
                    text.TextWrapping == TextWrapping.NoWrap && text.TextTrimming == TextTrimming.None &&
                    text.ReadLocalValue(TextBlock.TextWrappingProperty) == DependencyProperty.UnsetValue)
                {
                    if (TrimSelection)
                        text.TextTrimming = TextTrimming.CharacterEllipsis;
                    else
                        text.TextWrapping = TextWrapping.Wrap;
                    return true;
                }
            }
            else if (child is FrameworkElement element && element.TemplatedParent == this && FormatSelection(child))
                return true;
        }
        return false;
    }

    protected override DependencyObject GetContainerForItemOverride() => new AccessibleComboBoxItem();

    protected override void PrepareContainerForItemOverride(DependencyObject container,object item)
    {
        base.PrepareContainerForItemOverride(container,item);
        if(container is AccessibleComboBoxItem choice&&!ReferenceEquals(container,item)&&DisplayMemberPath.Length>0)
            BindingOperations.SetBinding(choice,AutomationProperties.NameProperty,new Binding(DisplayMemberPath){Source=item,Mode=BindingMode.OneWay});
    }

    protected override void ClearContainerForItemOverride(DependencyObject container,object item)
    {
        if(!ReferenceEquals(container,item))BindingOperations.ClearBinding(container,AutomationProperties.NameProperty);
        base.ClearContainerForItemOverride(container,item);
    }

    protected override AutomationPeer OnCreateAutomationPeer()=>new ComboPeer(this);

    protected override void OnDropDownOpened(EventArgs e)
    {
        owner=Window.GetWindow(this);
        if(owner!=null)owner.Deactivated+=OwnerDeactivated;
        base.OnDropDownOpened(e);
    }

    protected override void OnDropDownClosed(EventArgs e)
    {
        if(owner!=null)owner.Deactivated-=OwnerDeactivated;
        owner=null;
        base.OnDropDownClosed(e);
    }

    private void OwnerDeactivated(object? sender,EventArgs e) => SetCurrentValue(IsDropDownOpenProperty,false);

    internal void ChangeAutomationSelection(int index,bool add,bool remove=false)
    {
        if(!IsEnabled)throw new ElementNotEnabledException();
        if(index<0)throw new ElementNotAvailableException();
        if(remove)
        {
            if(SelectedIndex==index)SetCurrentValue(SelectedIndexProperty,-1);
            return;
        }
        if(add&&SelectedIndex>=0&&SelectedIndex!=index)
            throw new InvalidOperationException("The list supports one selected item.");
        SetCurrentValue(SelectedIndexProperty,index);
        SetCurrentValue(IsDropDownOpenProperty,false);
    }

    private sealed class ComboPeer(AccessibleComboBox combo) : ComboBoxAutomationPeer(combo)
    {
        protected override ItemAutomationPeer CreateItemAutomationPeer(object item)=>new LogicalChoicePeer(item,this,combo);
    }

    private sealed class LogicalChoicePeer(object item,SelectorAutomationPeer parent,AccessibleComboBox combo)
        :ListBoxItemAutomationPeer(item,parent),ISelectionItemProvider
    {
        private int Index=>combo.Items.IndexOf(Item);
        bool ISelectionItemProvider.IsSelected=>Index>=0&&combo.SelectedIndex==Index;
        IRawElementProviderSimple ISelectionItemProvider.SelectionContainer=>ProviderFromPeer(ItemsControlAutomationPeer);
        void ISelectionItemProvider.Select()=>Change(false);
        void ISelectionItemProvider.AddToSelection()=>Change(true);
        void ISelectionItemProvider.RemoveFromSelection()=>Change(false,remove:true);

        private void Change(bool add,bool remove=false)
        {
            if(!IsEnabled())throw new ElementNotEnabledException();
            combo.ChangeAutomationSelection(Index,add,remove);
        }
    }
}

internal sealed class AccessibleComboBoxItem : ComboBoxItem
{
    protected override AutomationPeer OnCreateAutomationPeer()=>new ChoicePeer(this);

    private sealed class ChoicePeer(AccessibleComboBoxItem item) : FrameworkElementAutomationPeer(item), ISelectionItemProvider
    {
        private AccessibleComboBox? Combo=>ItemsControl.ItemsControlFromItemContainer(item) as AccessibleComboBox;
        protected override string GetNameCore()=>base.GetNameCore() is {Length:>0} name?name:item.Content?.ToString()??"";
        protected override string GetClassNameCore() => nameof(ComboBoxItem);
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ListItem;
        public override object? GetPattern(PatternInterface patternInterface)=>
            patternInterface==PatternInterface.SelectionItem?this:base.GetPattern(patternInterface);

        bool ISelectionItemProvider.IsSelected => item.IsSelected;
        IRawElementProviderSimple? ISelectionItemProvider.SelectionContainer =>
            Combo is {} combo && CreatePeerForElement(combo) is {} peer ? ProviderFromPeer(peer) : null;

        void ISelectionItemProvider.Select()=>Change(false);
        void ISelectionItemProvider.AddToSelection()=>Change(true);
        void ISelectionItemProvider.RemoveFromSelection()=>Change(false,remove:true);

        private void Change(bool add,bool remove=false)
        {
            if(!item.IsEnabled)throw new ElementNotEnabledException();
            var combo=Combo??throw new ElementNotAvailableException();
            combo.ChangeAutomationSelection(combo.ItemContainerGenerator.IndexFromContainer(item),add,remove);
        }
    }
}
