using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
namespace WalletVault;
public partial class TransactionsView : UserControl
{
    internal TransactionsView(){InitializeComponent();Surface.SizeChanged+=(_,_)=>Surface.Clip=new RectangleGeometry(new Rect(Surface.RenderSize),7,7);Workspace.SizeChanged+=(_,_)=>ArrangeInspector();Rows.SizeChanged+=(_,_)=>FitColumns();Rows.AddHandler(ScrollViewer.ScrollChangedEvent,new ScrollChangedEventHandler((_,e)=>{if(e.ViewportWidthChange!=0)FitColumns();}));Loaded+=(_,_)=>FitColumns();AutoHideScrollbars.Enable(Rows);}
    internal void SetInspector(bool open){Details.Visibility=open?Visibility.Visible:Visibility.Collapsed;if(!open)MainWindow.ConfigureTransactionColumns(this);ArrangeInspector();}
    internal void SetLoading(bool loading){Rows.IsEnabled=!loading;Loading.Visibility=loading?Visibility.Visible:Visibility.Collapsed;}
    private void ArrangeInspector()
    {
        double gap=TableDetails.InspectorGap(Workspace.ActualWidth);
        DetailsColumn.Width=new GridLength(Details.Visibility==Visibility.Visible?TableDetails.InspectorWidth(Workspace.ActualWidth)+gap:0);
        Details.Margin=new Thickness(gap,0,0,0);
        FitColumns();
    }
    internal void FitColumns(){
        Older.Height=ColumnSettings.Height=TableDetails.FooterHeight;Rows.RowHeight=TableDetails.RowHeight;Rows.ColumnHeaderHeight=TableDetails.HeaderHeight;Rows.ApplyTemplate();WalletTableVisuals.Overlay(Rows);
        if(Rows.Columns.Count<10)return;
        TableDetails.FitTransactions(Rows);
        TableDetails.FitFooter(Workspace,TableFooter,Details);
    }
}
