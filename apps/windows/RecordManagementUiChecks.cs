using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
namespace WalletVault;
public partial class MainWindow
{
 private async Task CheckRecordManagementUi(string password,Action<string> save){
  var file=records.Values.Single();string id=Text(Header(file)["vault_id"]);selectedId=id;
  string original=File.ReadAllText(Path.Combine(CoreClient.DataRoot,"vaults",id+".wvlt"));
  ShowRecordEditor(false);UpdateLayout();BackButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));if(ContentHost.Content is not WalletDashboard)throw new InvalidOperationException("Edit record Back did not return to wallets");ShowRecordEditor(false);UpdateLayout();
  T FieldNamed<T>(string name)where T:FrameworkElement=>Descendants(ContentHost).OfType<T>().Single(e=>AutomationProperties.GetName(e)==name);
  FieldNamed<TextBox>("Record name").Text="Edited test record";FieldNamed<PasswordBox>("Current PC password").Password=password;
  FieldNamed<Button>("Save record").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
  async Task Dismiss(){ErrorPromptOk.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));while(ErrorOverlay.Visibility!=Visibility.Collapsed)await Task.Delay(10);}
  async Task Wait(){var until=DateTime.UtcNow.AddSeconds(45);while(!ErrorOverlay.IsVisible&&DateTime.UtcNow<until)await Task.Delay(30);if(!ErrorOverlay.IsVisible)throw new InvalidOperationException("Record action did not finish");UpdateLayout();}
  await Wait();if(ErrorPromptTitle.Text!="Record updated"||RecordNameOf(records[id])!="Edited test record"||File.ReadAllText(Path.Combine(CoreClient.DataRoot,"vaults",id+".wvlt"))!=original)throw new InvalidOperationException("Record editing altered ciphertext or failed persistence");
  await Dismiss();save("ui-wpf-record-renamed.png");
  selectedId=id;ShowRecordEditor(true);UpdateLayout();save("ui-wpf-record-delete.png");
  if(FieldNamed<Button>("Delete key").IsEnabled)throw new InvalidOperationException("Delete was enabled before confirmation");
  FieldNamed<TextBox>("Type DELETE to confirm").Text="DELETE";
  var secret=FieldNamed<PasswordBox>("Current PC password");secret.Password="incorrect synthetic password";FieldNamed<Button>("Delete key").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await Wait();
  if(ErrorPromptTitle.Text!="Key was not deleted"||!File.Exists(Path.Combine(CoreClient.DataRoot,"vaults",id+".wvlt")))throw new InvalidOperationException("Delete password gate failed");
  await Dismiss();secret.Password=password;FieldNamed<Button>("Delete key").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await Wait();
  if(ErrorPromptTitle.Text!="Key deleted"||File.Exists(Path.Combine(CoreClient.DataRoot,"vaults",id+".wvlt")))throw new InvalidOperationException("Password-only deletion failed");await Dismiss();
 }
}
