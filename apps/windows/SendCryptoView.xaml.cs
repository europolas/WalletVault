using System.Windows;
using System.Windows.Controls;
namespace WalletVault;
public partial class SendCryptoView : UserControl
{
    private bool validationLayoutQueued;
    internal void SetQuoteLoading(bool loading){ConversionContent.IsEnabled=!loading;QuoteLoading.Visibility=QuoteLoadingText.Visibility=loading?Visibility.Visible:Visibility.Collapsed;}
    internal bool Stacked { get; private set; }
    internal void SetPickerVisible(bool show) { Picker.Visibility = show ? Visibility.Visible : Visibility.Collapsed; ArrangeForViewport(); }
    internal void ArrangeForViewport()
    {
        double width = PageScroll.ViewportWidth > 0 ? PageScroll.ViewportWidth : ActualWidth;
        double height = PageScroll.ViewportHeight;
        if (width <= 0 || height <= 0) return;
        Stacked = false;
        bool show = Picker.Visibility == Visibility.Visible;
        double left = Math.Max(1, (width - 12) * .62);
        Columns.ColumnDefinitions[0].Width=new GridLength(left);SourceCard.MaxWidth=double.PositiveInfinity;SourceCard.Width=left;
        Grid.SetColumn(Picker,2);Grid.SetColumnSpan(Picker,1);Grid.SetColumnSpan(SourceCard,1);
        // Keep the same measured card bounds when the picker covers the overview.
        Overview.Visibility = show ? Visibility.Hidden : Visibility.Visible;
        SourceCard.Visibility=Visibility.Visible;
        SourceCard.Padding=Picker.Padding=new Thickness(16);
        // The form grids stretch each row to the tallest native control.
        double controlHeight = Math.Ceiling(Math.Max(32, Amount.FontSize * 1.35 + 12));
        Continue.MinHeight = controlHeight;
        OpenBook.Width = Math.Max(40, controlHeight);
        CopySource.Height = controlHeight;
        CopySource.Width = controlHeight;
        SourceAddress.MaxWidth=double.PositiveInfinity;
        double iconSize = Math.Min(24, 16 * TextScale.Factor);
        // The Contact glyph needs its natural line height at fractional display scales.
        foreach (var button in new[] { CopySource, RefreshQuote })
            if (button.Content is FrameworkElement icon) icon.Width = icon.Height = iconSize;
        RefreshQuote.MinHeight = Math.Max(28, controlHeight - 8);
        NetworkHeader.MaxWidth = Math.Max(1, SourceCard.Width - 26);
        SourceNetwork.MaxWidth = Math.Max(1, SourceCard.Width - 26);
        SourceIcon.Width=SourceIcon.Height=32;
        RecipientHint.FontSize = RecipientAddress.FontSize;
        RecipientRow.Margin = new Thickness(0);
        AmountRow.Margin = new Thickness(0);


        SourceWallet.Visibility=Visibility.Visible;ApprovalHint.Visibility=Visibility.Collapsed;
        ConversionCard.Margin=FeeHint.Margin=new Thickness(0,8,0,0);
        if(SourceCard.Child is FrameworkElement body) {
            double reviewBottom=(Problem.IsVisible||RecipientProblem.IsVisible||ProviderIssue.IsVisible||FeeHint.IsVisible)&&Continue.ActualHeight>0
                ? Continue.TranslatePoint(new Point(0,Continue.ActualHeight),SourceCard).Y : 0;
            body.Measure(new Size(Math.Max(1,SourceCard.Width-34),double.PositiveInfinity));
            double natural=Math.Ceiling(body.DesiredSize.Height+34);
            if (Overview.Child is FrameworkElement overview)
            {
                overview.Measure(new Size(Math.Max(1, width - left - 46), double.PositiveInfinity));
                natural = Math.Max(natural, Math.Ceiling(overview.DesiredSize.Height + 34));
            }
            // A wrapped validation line can push the action below the previous
            // card height before the manual measure reflects the new layout.
            if(reviewBottom>0)
                natural=Math.Max(natural,Math.Ceiling(reviewBottom+SourceCard.Padding.Bottom+SourceCard.BorderThickness.Bottom));
            SourceCard.MinHeight=Columns.MinHeight=natural;SourceCard.Height=Overview.Height=Picker.Height=natural;
        }

    }
    public SendCryptoView()
    {
        InitializeComponent();BuildOverview();
        Problem.IsVisibleChanged += (_, _) => QueueValidationLayout();
        Problem.SizeChanged += (_, _) => QueueValidationLayout();
        RecipientProblem.IsVisibleChanged += (_, _) => QueueValidationLayout();
        RecipientProblem.SizeChanged += (_, _) => QueueValidationLayout();
        ProviderIssue.IsVisibleChanged += (_, _) => QueueValidationLayout();
        ProviderIssue.SizeChanged += (_, _) => QueueValidationLayout();
        FeeHint.IsVisibleChanged += (_, _) => QueueValidationLayout();
        FeeHint.SizeChanged += (_, _) => QueueValidationLayout();
        SourceCard.SizeChanged += (_,_) => ArrangeForViewport();
        Loaded += (_, _) => ArrangeForViewport(); SizeChanged += (_, _) => ArrangeForViewport();
        PageScroll.ScrollChanged += (_, e) => { if (e.ViewportHeightChange != 0 || e.ViewportWidthChange != 0) ArrangeForViewport(); };
    }

    private void QueueValidationLayout()
    {
        if(validationLayoutQueued)return;
        validationLayoutQueued=true;
        Dispatcher.InvokeAsync(() =>
        {
            validationLayoutQueued=false;
            if(IsLoaded)ArrangeForViewport();
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }
}
