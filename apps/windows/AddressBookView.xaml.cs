using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
namespace WalletVault;
public partial class AddressBookView : UserControl
{
    internal bool Stacked { get; private set; }
    public AddressBookView()
    {
        InitializeComponent();
        object? openedRow=null;
        void Toggle(object row){
            bool close=Details.Visibility==Visibility.Visible&&ReferenceEquals(openedRow,row);
            SetInspector(!close);
            Contacts.SelectedItem=row;
            openedRow=close?null:row;
        }
        TableDetails.UseSharedRows(Contacts);
        TableDetails.BindClose(CloseDetails,Contacts,()=>SetInspector(false));
        Contacts.Columns.Add(TableDetails.Column(this,Toggle,nameof(SavedRecipient.DetailsActionName)));
        TableDetails.EnableRowToggle(Contacts,Toggle);
        // The initial loading view keeps this workspace Hidden (measured), not
        // Collapsed, so native column widths are ready before the first reveal.
        Loaded += (_, _) => ArrangeForViewport();
        SizeChanged += (_, _) => ArrangeForViewport();
        Contacts.SizeChanged += (_,_)=>FitColumns();
        Contacts.AddHandler(ScrollViewer.ScrollChangedEvent,new ScrollChangedEventHandler((_,e)=>{if(e.ViewportWidthChange!=0)FitColumns();}));
        PageScroll.ScrollChanged += (_, e) => { if (e.ViewportHeightChange != 0 || e.ViewportWidthChange != 0) ArrangeForViewport(); };
        // A rounded parent does not clip the native table's background by itself.
        ListSurface.SizeChanged += (_, _) =>
        {
            ListSurface.Clip = new RectangleGeometry(new Rect(ListSurface.RenderSize), 7, 7);
        };
    }
    internal void SetInspector(bool open){Details.Visibility=open?Visibility.Visible:Visibility.Collapsed;ArrangeForViewport();}
    internal void ArrangeForViewport()
    {
        double width = ActualWidth;
        double height = Math.Max(0, PageScroll.ViewportHeight);
        if (width <= 0) return;
        // Keep the inspector on the right at every size, just like Wallets.
        // Only the table scrolls; the inspector stays fixed inside the viewport.
        Stacked = false;
        Workspace.MinWidth = 0;
        Contacts.RowHeight = TableDetails.RowHeight;
        Contacts.ColumnHeaderHeight = TableDetails.HeaderHeight;
        Grid.SetRow(Details, 0); Grid.SetColumn(Details, 2);
        Grid.SetColumnSpan(Details, 1); Grid.SetColumnSpan(ListCard, 1);
        DetailsColumn.MinWidth = 0;
        DetailsColumn.Width = new GridLength(Details.Visibility==Visibility.Visible?TableDetails.InspectorWidth(width):0);
        DetailsGap.Width=new GridLength(Details.Visibility==Visibility.Visible?TableDetails.InspectorGap(width):0);
        Details.Margin = new Thickness(0);
        Workspace.RowDefinitions[0].Height = new GridLength(1, GridUnitType.Star);
        Workspace.Height = height;
        Contacts.Height=Math.Max(0,height-2);
        FitColumns();
    }
    private void FitColumns() {
        WalletTableVisuals.Overlay(Contacts);
        TableDetails.FitContacts(Contacts);
    }
}
