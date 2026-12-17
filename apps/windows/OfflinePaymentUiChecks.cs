using System.Net.NetworkInformation;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
namespace WalletVault;
public partial class MainWindow
{
    private async Task CheckOfflineSigningUi0338(Action<string> save)
    {
        var file=records.First(k=>Network(k.Value)=="ethereum");
        var prepared=new JsonObject{["plan"]=new JsonObject{["kind"]="evm"},["summary"]=new JsonObject{["recipient"]="0x0000000000000000000000000000000000000001",["amount"]="0.01",["symbol"]="ETH",["fee"]="0.000021",["fee_symbol"]="ETH"}};
        foreach(bool dark in new[]{false,true}){
            FluentTheme.Apply(this,dark,false);var flow=CompleteOfflinePayment(file.Value,file.Key,new(){ProviderId="custom",Endpoint="https://rpc.synthetic.invalid"},prepared);await Dispatcher.InvokeAsync(()=>UpdateLayout(),System.Windows.Threading.DispatcherPriority.ContextIdle);
            if(!offlineSigning||!PageTitle.Text.Contains("Sign offline"))throw new InvalidOperationException("Offline signing did not enter a separate disconnected review.");
            save("ui-wpf-offline-sign-review-"+(dark?"dark":"light")+".png");
            if(NetworkInterface.GetIsNetworkAvailable()){
                Descendants(ContentHost).OfType<Button>().Single(b=>AutomationProperties.GetName(b)=="Sign while disconnected").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await Dispatcher.InvokeAsync(()=>UpdateLayout());
                if(ErrorOverlay.Visibility!=Visibility.Visible||!ErrorPromptMessage.Text.Contains("Disconnect"))throw new InvalidOperationException("Offline signing accepted a connected PC.");ErrorPromptOk.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            Descendants(ContentHost).OfType<Button>().Single(b=>AutomationProperties.GetName(b)=="Cancel").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await flow;
            if(offlineSigning)throw new InvalidOperationException("Cancelling left the app network jobs paused.");
        }
        FluentTheme.Apply(this,false,false);Navigate("wallets");
    }
}
