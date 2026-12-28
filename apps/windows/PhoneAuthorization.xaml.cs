using System.Windows;
using System.Windows.Controls;
using System.IO;
namespace WalletVault;

public partial class PhoneAuthorization : UserControl
{
    private bool embeddedLayout;
    private bool waitForComparison;
    internal void UseUsbLayout()
    {
        // Keep the same response, comparison and cancel controls in both transports.
        AuthorizationColumns.Visibility = Visibility.Collapsed;
        AuthorizationColumns.Children.Remove(ApprovalPanel);
        UsbApproval.Child = ApprovalPanel;
        ApprovalScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        if (Identity.Visibility == Visibility.Visible)
        {
            var identityPanel = (StackPanel)RequestCard.Child;
            identityPanel.Children.Remove(IdentityLabel);
            identityPanel.Children.Remove(Identity);
            Identity.Margin = new Thickness(0, 8, 0, 12);
            ApprovalContent.Children.Insert(2, IdentityLabel);
            ApprovalContent.Children.Insert(3, Identity);
        }
        ManualImport.Content = null;
        ManualImport.Visibility = Visibility.Collapsed;
        ManualButtons.Children.Add(ImportResponse);
        ApprovalActions.HorizontalAlignment = HorizontalAlignment.Right;
        FileStatus.Margin = new Thickness(0);
        FileStatus.Text = "Waiting for a phone or USB storage.";
        if (Submit.Visibility == Visibility.Collapsed)
        {
            // Keep the cancel action beside the status for automatic approvals.
            ApprovalContent.Children.Remove(ApprovalActions);
            FileReturn.Children.Remove(FileStatus);
            DockPanel.SetDock(ApprovalActions, Dock.Right);
            ApprovalActions.Margin = new Thickness(12, 0, 0, 0);
            TransferRow.Children.Add(ApprovalActions);
            TransferRow.Children.Add(FileStatus);
            TransferFooter.Visibility = Visibility.Visible;
        }
        FileCode.Margin = new Thickness(0, 12, 0, 12);
        UsbPage.Visibility = Visibility.Visible;
        UsbDevices.IsEnabled = false;
        UsbDevices.SelectionChanged += (_, _) =>
        {
            DevicePrompt.Visibility = UsbState.Visibility = UsbDevices.SelectedIndex < 0 ? Visibility.Visible : Visibility.Collapsed;
            FileStatus.Text = UsbDevices.SelectedIndex < 0 ? "Waiting for a device selection." : "Connecting to the selected device…";
        };
    }

    internal void SetUsbTargets(UsbTarget[] targets)
    {
        UsbDevices.SetTargets(targets);
        if (UsbDevices.SelectedIndex < 0) UsbState.Visibility = Visibility.Visible;
        DevicePrompt.Text = targets.Length > 0 ? "Choose a device" : "No devices found";
    }

    internal void UseStackedLayout(ScrollViewer pageScroll)
    {
        embeddedLayout = true;
        AuthorizationColumns.ColumnDefinitions.Clear();
        AuthorizationColumns.RowDefinitions.Add(new() { Height = GridLength.Auto });
        AuthorizationColumns.RowDefinitions.Add(new() { Height = GridLength.Auto });
        Grid.SetColumn(ApprovalPanel, 0);
        Grid.SetRow(ApprovalPanel, 1);
        RequestCard.Margin = new Thickness(0);
        ApprovalPanel.Margin = VerticalBlockPanel.Before;
        // Keep the entire scan card, including its action, in the scrolling viewport.
        ZoomPanel.SetBinding(MaxHeightProperty, new System.Windows.Data.Binding(nameof(ScrollViewer.ViewportHeight)) { Source = pageScroll });
        ZoomPanel.MinHeight = 320;
        foreach (var button in new[] { RefreshUsb, SaveRequest, ImportResponse, Submit, Cancel, Previous, Next, RestartQr })
        {
            button.HorizontalAlignment = HorizontalAlignment.Left;
            button.MinWidth = 0;
        }
        Qr.Width = Qr.Height = 240;
        ApprovalScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
    }

    internal void UsePairingScan(ScrollViewer pageScroll)
    {
        ZoomTitle.Visibility = Visibility.Collapsed;
        ZoomPanel.Padding = new Thickness(12);
        ZoomPanel.MinHeight = 0;
        var grid = (Grid)ZoomPanel.Child;
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new());
        // Release the balancing space as the square grows, then use the full row
        // once there is enough height for the response button below the image.
        var balance = new ColumnDefinition();
        grid.ColumnDefinitions.Add(balance);
        Grid.SetRow(CloseZoom, 1);
        CloseZoom.HorizontalAlignment = HorizontalAlignment.Left;
        CloseZoom.VerticalAlignment = VerticalAlignment.Bottom;
        CloseZoom.Margin = new Thickness(0);
        Grid.SetColumn(ZoomQr, 1);
        ZoomQr.Margin = new Thickness(8, 0, 8, 0);
        ZoomQr.MaxWidth = ZoomQr.MaxHeight = double.PositiveInfinity;
        ZoomQr.FillAvailableArea = true;
        // Reserve the first step heading, subtitle and card insets above the QR.
        void FitScan()
        {
            double height = Math.Max(320, pageScroll.ActualHeight - 88);
            ZoomPanel.Height = height;
            double width = grid.ActualWidth;
            if (width <= 0) return;
            double adjacent = width - CloseZoom.DesiredSize.Width - 16;
            bool stacked = height - 26 >= adjacent + CloseZoom.DesiredSize.Height - CloseZoom.Margin.Top + 12;
            balance.Width = new GridLength(stacked ? 0 : Math.Clamp(adjacent - (height - 26), 0, 88));
            Grid.SetRow(CloseZoom, stacked ? 2 : 1);
            CloseZoom.Margin = stacked ? new Thickness(0, 12, 0, 0) : new Thickness(0);
            Grid.SetColumn(ZoomQr, stacked ? 0 : 1);
            Grid.SetColumnSpan(ZoomQr, stacked ? 3 : 1);
            ZoomQr.Margin = stacked ? new Thickness(0) : new Thickness(8, 0, 8, 0);
        }
        grid.SizeChanged += (_, _) => FitScan();
        pageScroll.SizeChanged += (_, _) => FitScan();
        FitScan();
    }

    public PhoneAuthorization()
    {
        InitializeComponent();
        void FitActions(){
            double width=ApprovalScroll.ViewportWidth;
            if(width<=0)return;
            double maximum=Math.Max(1,width-Cancel.DesiredSize.Width-8);
            if(Math.Abs(Submit.MaxWidth-maximum)>.1)Submit.MaxWidth=maximum;
        }
        Loaded+=(_,_)=>FitActions();
        ApprovalScroll.ScrollChanged+=(_,e)=>{if(e.ViewportWidthChange!=0)FitActions();};
        Cancel.SizeChanged+=(_,_)=>FitActions();
        ShowQrCode.Click += (_, _) => ShowEnlargedQr();
        QrButton.Click += (_, _) => { if (sequenceWizard != null) ToggleSequenceZoom(); else ShowEnlargedQr(); };
        CloseZoom.Click += (_, _) => CloseEnlargedQr();
    }
    internal string? SelectedResponseFile
    {
        get; private set;
    }
    internal void ArrangeRequest(bool deferComparison)
    {
        if (Identity.Visibility == Visibility.Visible)
        {
            QrButton.Margin = new Thickness(0, 12, 0, 0);
        }
        else if (embeddedLayout && QrButton.Visibility == Visibility.Collapsed && ShowQrCode.Visibility == Visibility.Collapsed)
        {
            RequestCard.Visibility = Visibility.Collapsed;
            ApprovalPanel.Margin = new Thickness(0);
        }

        // The wizard shows progress. Keep the identity visible while waiting for a file.
        waitForComparison = embeddedLayout && deferComparison && PaymentSummary.Visibility != Visibility.Visible;
        if (waitForComparison) ClearResponseFile();
    }

    internal void ClearResponseFile()
    {
        if (waitForComparison)
        {
            ApprovalPanel.Visibility = Visibility.Collapsed;
            Visibility = RequestCard.Visibility;
        }
        if (sequenceWizard != null)
            FileCode.Visibility = FileCompared.Visibility = ApprovalActions.Visibility = Visibility.Collapsed;
        SelectedResponseFile = null;
        FileCompared.IsChecked = false;
        FileCompared.IsEnabled = false;
        Submit.IsEnabled = false;
        FileCode.Text = "";
    }
    internal void ShowSetupComparison()
    {
        FileCompared.Visibility = System.Windows.Visibility.Collapsed;
        Visibility = Visibility.Visible;
        FileStatus.Text = "Compare every group with the phone.";
        Submit.Content = "Codes match — finish setup";
        Submit.Visibility = System.Windows.Visibility.Visible;
        Submit.IsEnabled = SelectedResponseFile != null;
    }
    internal bool LoadResponseFile(byte[] bytes, string expectedHash, bool compare = true)
    {
        ClearResponseFile();
        if (sequenceWizard != null) FileStatus.Visibility = Visibility.Visible;
        try
        {
            var text = UsbExchange.ReadMatchingResponse(bytes, expectedHash)
                ?? throw new InvalidDataException();
            SelectedResponseFile = text;
            if (!compare) return true;
            FileCode.Text = string.Join("\n", MainWindow.UsbFileCode(text).Split(' ').Chunk(4).Select(groups => string.Join(" ", groups)));
            FileStatus.Text = "File loaded. Compare every group with the phone. Import completes cryptographic verification.";
            FileCompared.IsEnabled = true;
            if (sequenceWizard != null)
            {
                ApprovalActions.Visibility = FileCode.Visibility = FileCompared.Visibility = Visibility.Visible;
                Dispatcher.InvokeAsync(() => { if (ApprovalActions.IsVisible) ApprovalActions.BringIntoView(); }, System.Windows.Threading.DispatcherPriority.Loaded);
            }
            if (waitForComparison)
                Visibility = ApprovalPanel.Visibility = Visibility.Visible;
            return true;
        }
        catch (Exception e) when (e is IOException or InvalidDataException)
        {
            FileStatus.Text = "Invalid, oversized or different-session response. Select the file for this PC request.";
            return false;
        }
    }
    internal void ShowSingleQr()
    {
        ZoomTitle.Text = "Scan QR";
        CloseZoom.Content = "Enter response";
        QrButton.Visibility = QrHint.Visibility = FrameCaption.Visibility = Visibility.Collapsed;
        ShowQrCode.Visibility = Visibility.Visible;
        ShowEnlargedQr();
    }

    private string? approvalTitle;
    internal void ShowEnlargedQr()
    {
        if (StandaloneHeader.Visibility == Visibility.Visible)
        {
            // Reserve the available height for whole QR modules on short windows.
            approvalTitle ??= StandaloneHeader.Title.Text;
            StandaloneHeader.Title.Text = ZoomTitle.Text;
            ZoomTitle.Visibility = Visibility.Collapsed;
        }
        ZoomPanel.Visibility = System.Windows.Visibility.Visible;
        AuthorizationColumns.IsEnabled = false;
        AuthorizationColumns.Visibility = Visibility.Collapsed;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!ZoomPanel.IsVisible) return;
            CloseZoom.Focus();
            ZoomPanel.BringIntoView();
        }), System.Windows.Threading.DispatcherPriority.Loaded);
    }
    public bool CloseEnlargedQr()
    {
        if (sequenceEnlarged) { ToggleSequenceZoom(); return true; }
        if (ZoomPanel.Visibility != System.Windows.Visibility.Visible)
            return false;
        if (approvalTitle != null)
        {
            StandaloneHeader.Title.Text = approvalTitle;
            approvalTitle = null;
        }
        ZoomPanel.Visibility = System.Windows.Visibility.Collapsed;
        AuthorizationColumns.IsEnabled = true;
        AuthorizationColumns.Visibility = System.Windows.Visibility.Visible;
        if (ShowQrCode.Visibility == Visibility.Visible)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!AuthorizationColumns.IsVisible) return;
                if (Response.CodeBox.IsVisible) Response.CodeBox.Focus();
                else ShowQrCode.Focus();
                AuthorizationColumns.BringIntoView();
            }), System.Windows.Threading.DispatcherPriority.Loaded);
        }
        else QrButton.Focus();
        return true;
    }
}
