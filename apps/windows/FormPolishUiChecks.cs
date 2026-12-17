using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Media;
namespace WalletVault;
public partial class MainWindow
{
    private async Task CheckFormPolishUi(Action<string> save)
    {
        bool oldConfigured=masterPasswordConfigured,oldOffline=offlineCreationAvailable,oldPaired=paired;string fiat=FluentTheme.FiatCurrency;double oldWidth=Width,oldHeight=Height;
        T Named<T>(string name)where T:FrameworkElement{UpdateLayout();return Descendants(PageHost).OfType<T>().SingleOrDefault(e=>AutomationProperties.GetName(e)==name)??throw new InvalidOperationException("Form control not rendered: "+name);}
        try{
            Width=1120;Height=720;paired=offlineCreationAvailable=masterPasswordConfigured=true;
            FluentTheme.Apply(this,false,false);
            var dialog=new ServerSetupDialog(fingerprintInfo:true){Owner=this};FluentTheme.Apply(dialog,false,false);dialog.Show();await Task.Delay(200);dialog.UpdateLayout();
            if(dialog.Method.IsVisible||!dialog.Commands.Text.Contains("ssh-keygen -lf")||!dialog.Commands.IsReadOnly||!dialog.CopyButton.IsVisible)throw new InvalidOperationException("Fingerprint information lacks copyable server instructions.");
            dialog.CopyButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));if(Clipboard.GetText()!=ServerSetupDialog.FingerprintCommands)throw new InvalidOperationException("Fingerprint copy includes prose instead of executable server commands.");
            ScreenCapture.Save(dialog,Path.Combine(AppContext.BaseDirectory,"ui-wpf-host-fingerprint-info.png"));dialog.Close();
            Navigate("create");UpdateLayout();
            var matrix=Descendants(ContentHost).OfType<CreateKeyView>().Single();matrix.Assets[TokenAssets.ForNetwork("ethereum").Single(a=>a.Symbol=="USDC")].Focus();UpdateLayout();save("ui-wpf-create-token-network-focus.png");
            var success=ShowErrorPrompt("Key created successfully","Your new encrypted key is ready and has been added to the wallet.",success:true);UpdateLayout();if(!PromptSuccessIcon.IsVisible)throw new InvalidOperationException("Creation confirmation has no success mark.");save("ui-wpf-key-created-success.png");ErrorPromptOk.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await success;
            foreach(var kind in new[]{PromptKind.Error,PromptKind.Warning,PromptKind.Success}){var message=ShowErrorPrompt("Synthetic "+kind,"Typed message presentation check.",kind:kind);UpdateLayout();if(!PromptSuccessIcon.IsVisible||System.Windows.Automation.AutomationProperties.GetName(PromptSuccessIcon)!=kind.ToString()||InfoBar.IsVisible)throw new InvalidOperationException("Prompt type icon missing.");save("ui-wpf-message-"+kind.ToString().ToLowerInvariant()+".png");ErrorPromptOk.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await message;}
            Navigate("fiat");UpdateLayout();var currency=Named<ComboBox>("Fiat currency");if(currency.Items.Count<40)throw new InvalidOperationException("Fiat selection omits supported currencies.");currency.SelectedValue="EUR";save("ui-wpf-fiat-currency-settings.png");
            Navigate("wallets");var mono=records.First(kv=>Network(kv.Value)=="monero");
            var scanning=ShowMoneroScan(mono.Value,mono.Key,new ProviderConnection{ProviderId="custom",Endpoint="http://127.0.0.1:1"});
            var clock=System.Diagnostics.Stopwatch.StartNew();while(PageTitle.Text!="Initialize Monero balance scanning"&&clock.Elapsed<TimeSpan.FromSeconds(40))await Task.Delay(30);
            if(PageTitle.Text!="Initialize Monero balance scanning")throw new InvalidOperationException("Monero did not ask for local scan initialization before contacting the node.");
            await Dispatcher.InvokeAsync(()=>UpdateLayout(),System.Windows.Threading.DispatcherPriority.ContextIdle);
            Named<Button>(Ui.Get("Ui_ServicePages_053")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await scanning;UpdateLayout();
            if(balances.GetValueOrDefault(mono.Key)!="Approval needed"||!Descendants(PageHost).OfType<TextBlock>().Any(t=>t.Text=="Phone approval needed"))throw new InvalidOperationException("Declining Monero initialization became zero or remained stuck preparing.");
            save("ui-wpf-monero-awaiting-approval.png");
            FluentTheme.SetFiatCurrency("USD",false);Navigate("wallets");UpdateWalletTotals();UpdateLayout();save("ui-wpf-wallets-single-currency-gray-selection.png");
            var cell=Descendants(recordList!).OfType<DataGridCell>().First(c=>c.IsSelected);
            if(cell.Template.FindName("Border",cell)!=null || recordList!.SelectionUnit!=DataGridSelectionUnit.FullRow)throw new InvalidOperationException("Per-cell focus decoration must not return.");
            foreach(var selectedCell in Descendants(recordList!).OfType<DataGridCell>().Where(c=>c.IsSelected))if(selectedCell.Template.FindName("CellSurface",selectedCell) is not Panel surface||surface.Background is not SolidColorBrush brush||brush.Color!=((SolidColorBrush)FindResource("RowSelectedBrush")).Color)throw new InvalidOperationException("Selected row surface is not painted across all cells.");

        }
        finally{Width=oldWidth;Height=oldHeight;FluentTheme.SetFiatCurrency(fiat,false);FluentTheme.Apply(this,false,false);paired=oldPaired;offlineCreationAvailable=oldOffline;masterPasswordConfigured=oldConfigured;Navigate("wallets");}
    }
}
