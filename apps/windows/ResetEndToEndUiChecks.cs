using System.Windows;
namespace WalletVault;
public partial class MainWindow
{
    private async Task CheckResetEndToEnd0336(Action<string> save)
    {
        if(!testing||core.Remote!=null)throw new InvalidOperationException("Reset check requires disposable local testing only.");
        string root=CoreClient.DataRoot;bool wasPaired=paired,wasMaster=masterPasswordConfigured;string temp=Path.Combine(Path.GetTempPath(),"WalletVault-reset-e2e-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(temp);
        try{
            CoreClient.DataRoot=temp;await core.ExecuteAsync(new(){["action"]="set_pc_password",["password"]="Synthetic disposable reset password 2026"});
            var result=await core.ExecuteAsync(new(){["action"]="app_reset",["mode"]="unpaired",["password"]="Synthetic disposable reset password 2026",["delete_monero"]=false});if(result["reset_complete"]?.GetValue<bool>()!=true||File.Exists(Path.Combine(temp,"vault.credential")))throw new InvalidOperationException("Native reset did not remove the disposable PC credential.");
            localLocationChanging=true;var finished=FinishApplicationReset(false);await Dispatcher.InvokeAsync(()=>UpdateLayout(),System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            if(!ErrorOverlay.IsVisible||masterPasswordConfigured||paired||records.Count!=0||FluentTheme.Mode!="light"||FluentTheme.TextScalePercent!=100||!FluentTheme.UseUsbFiles)throw new InvalidOperationException("Reset did not return the UI to initial setup.");save("ui-wpf-reset-completed-initial-state.png");ErrorPromptOk.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));await finished;
        }finally{localLocationChanging=false;CoreClient.DataRoot=root;paired=wasPaired;masterPasswordConfigured=wasMaster;await RefreshRecords();Navigate("wallets");Directory.Delete(temp,true);}
    }
}
