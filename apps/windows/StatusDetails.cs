using System.Windows;
namespace WalletVault;
public partial class MainWindow
{
    private string? lastStatusFailure;
    private string? lastFailureAction;
    private void FailureStatus(string message,string? action=null,bool alreadyDescribed=false)
    {
        string reason=alreadyDescribed ? message : UserFacingFailure(message,action);
        Status.Text=reason;
        lastStatusFailure=lastOperationFailure=reason;
        lastFailureAction=action;
        Status.ToolTip=reason;
    }
    internal void ShowInterfaceFailure(Exception error){
        if(error is OperationCanceledException)return;
        string category=error.GetType().Name;
        ShowFailure("The interface could not finish the current action. Page: "+page+". Error category: "+category+". Retry the action; if it repeats, report this category and page. No success was confirmed.");
    }
    private Task ExplainStatus()
    {
        ShowActivityPanel("Activity");
        if(focusedActivity is {} id){activityHub?.MarkSeen(id);activityPanel?.FocusOperation(id);}
        return Task.CompletedTask;
    }
    private void OpenProfileLocation(){OpenStatusSegment("profile");}
}
