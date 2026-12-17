using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
namespace WalletVault;

public partial class MainWindow
{
    private enum PromptKind { Error,Warning,Success,Information }
    private Action? dismissErrorPrompt;
    private async Task ShowErrorPrompt(string title,string message,Control? focusAfter=null,bool success=false,PromptKind? kind=null,ActivityError? redactedDetails=null)
    {
        var copy=redactedDetails==null?null:Compact(ActionButton("Copy redacted details",()=>
            Clipboard.SetText($"WalletVault · {redactedDetails.Code}\n{redactedDetails.Message}\n{redactedDetails.Fix}")));
        await ShowModalPrompt(title,message,focusAfter,success,false,"OK",kind,copy);
    }
    private Task<bool> ShowConfirmationPrompt(string title,string message,string accept="Confirm")=>ShowModalPrompt(title,message,null,false,true,accept);
    private async Task<bool> ShowModalPrompt(string title,string message,Control? focusAfter,bool success,bool confirmation,string accept,PromptKind? kind=null,FrameworkElement? fields=null,Func<bool>? allowAccept=null)
    {
        if (dismissErrorPrompt != null) return false;
        var content = ContentHost.Content;
        var focus = Keyboard.FocusedElement;
        var popout = activityPopout is { IsVisible: true } ? activityPopout : null;
        bool navigationEnabled = NavigationPane.IsEnabled, contentEnabled = AppContent.IsEnabled, privacyEnabled=PrivacyContent.IsEnabled;
        bool footerEnabled = FooterArea.IsEnabled, activityEnabled = ActivityPaneHost.IsEnabled;
        bool loginSettingsEnabled=LoginSettingsHost.IsEnabled;
        var previousCancel=cancelInteraction;
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Action dismiss = () => completion.TrySetResult(false);
        dismissErrorPrompt = dismiss; cancelInteraction = dismiss;
        var type=kind??(success?PromptKind.Success:confirmation?PromptKind.Warning:PromptKind.Error);
        PromptSuccessIcon.Text=type switch{PromptKind.Success=>"\uE73E",PromptKind.Warning=>"\uE7BA",PromptKind.Information=>"\uE946",_=>"\uEA39"};
        PromptSuccessIcon.SetResourceReference(ForegroundProperty,type switch{PromptKind.Success=>"SuccessBrush",PromptKind.Warning=>"WarningBrush",PromptKind.Information=>"AccentBrush",_=>"ErrorBrush"});
        System.Windows.Automation.AutomationProperties.SetName(PromptSuccessIcon,type.ToString());PromptSuccessIcon.Visibility=Visibility.Visible;
        ErrorPromptCancel.Visibility=confirmation?Visibility.Visible:Visibility.Collapsed;ErrorPromptOk.Content=accept;
        System.Windows.Automation.AutomationProperties.SetName(ErrorPromptOk,accept);
        ErrorPromptTitle.Text = title; ErrorPromptMessage.Text = message;
        PromptFields.Content=fields;
        PromptFields.Visibility=fields==null?Visibility.Collapsed:Visibility.Visible;
        NavigationPane.IsEnabled = AppContent.IsEnabled = PrivacyContent.IsEnabled = false;
        FooterArea.IsEnabled = ActivityPaneHost.IsEnabled = LoginSettingsHost.IsEnabled = false;
        ErrorOverlay.Visibility = Visibility.Visible;
        RoutedEventHandler close = (_, _) => { if (allowAccept?.Invoke() ?? true) completion.TrySetResult(true); };
        RoutedEventHandler cancel = (_,_)=>dismiss();
        ErrorPromptOk.Click += close;
        ErrorPromptCancel.Click+=cancel;
        if (popout != null)
        {
            popout.Hide();
            if (IsVisible) Activate();
        }
        if (fields != null && focusAfter != null) focusAfter.Focus();
        else if(confirmation)ErrorPromptCancel.Focus();else ErrorPromptOk.Focus();
        try { return await completion.Task; }
        finally
        {
            ErrorPromptOk.Click -= close;ErrorPromptCancel.Click-=cancel;ErrorPromptCancel.Visibility=Visibility.Collapsed;ErrorPromptOk.Content="OK";
            System.Windows.Automation.AutomationProperties.SetName(ErrorPromptOk,"OK");
            ErrorOverlay.Visibility = Visibility.Collapsed;
            PromptFields.Content=null;PromptFields.Visibility=Visibility.Collapsed;
            ErrorPromptTitle.Text = ErrorPromptMessage.Text = "";PromptSuccessIcon.Visibility=Visibility.Collapsed;
            NavigationPane.IsEnabled = navigationEnabled; AppContent.IsEnabled = contentEnabled;PrivacyContent.IsEnabled=privacyEnabled;
            FooterArea.IsEnabled = footerEnabled; ActivityPaneHost.IsEnabled = activityEnabled; LoginSettingsHost.IsEnabled=loginSettingsEnabled;
            if (ReferenceEquals(cancelInteraction, dismiss)) cancelInteraction = previousCancel;
            dismissErrorPrompt = null;
            if (popout != null && ReferenceEquals(popout, activityPopout)
                && activityPanelOpen && !ActivityLocked && IsVisible && !hiddenInTray)
                PopOutActivityPanel();
            if (ReferenceEquals(ContentHost.Content, content))
            {
                if (focusAfter is { IsVisible: true, IsEnabled: true })
                {
                    focusAfter.Focus();
                    if (focusAfter is PasswordBox password) password.SelectAll();
                }
                else if (focus != null) Keyboard.Focus(focus);
            }
        }
    }
}
