using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
namespace WalletVault;
public partial class MainWindow
{
    private async Task CheckMoneroExchangeUi(Action<string> save)
    {
        if(!testing)throw new InvalidOperationException("Isolated UI mode required.");
        string id=records.First(p=>Network(p.Value)=="monero").Key;
        string session="5681c066-9bad-4b73-b701-2b4f895baaf9";double width=Width,height=Height;string theme=FluentTheme.Mode;
        var priorOperation=operation;
        try{
            Navigate("settings");
            foreach(var role in new[]{"online","offline"})
            {
                ShowMoneroExchange(new(){Id=id,Role=role});
                UpdateLayout();
                var actions=Descendants(PageHost).OfType<Button>().Select(AutomationProperties.GetName).ToArray();
                if(!actions.Contains("Unlock saved sessions…")||!actions.Contains(role=="online"?"Start session…":"Prepare this PC"))
                    throw new InvalidOperationException("Saved Monero session loading blocked a new exchange.");
                save("ui-wpf-monero-exchange-first-"+role+".png");
            }
            var existingJob=balanceJobs.GetValueOrDefault(id);
            bool previouslyPaused=offlinePausedBalances.Contains(id);
            var probeJob=new BalanceJob();
            balanceJobs[id]=probeJob;
            moneroExchangeNetworkForTest=()=>true;
            try
            {
                var preparation=new MoneroExchangeUi{Id=id,Role="offline"};
                ShowMoneroExchange(preparation);
                var attempt=RunMoneroExchange(preparation,new(){["step"]="initialize_view"},offline:true);
                if(offlineSigning||probeJob.Cancel.IsCancellationRequested||offlinePausedBalances.Contains(id)!=previouslyPaused||
                    ErrorOverlay.Visibility!=Visibility.Visible||!ErrorPromptMessage.Text.Contains("Disconnect Ethernet",StringComparison.Ordinal))
                    throw new InvalidOperationException("Connected Monero preparation paused network work or opened the protected operation.");
                save("ui-wpf-monero-online-preflight-refused.png");
                ErrorPromptOk.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await attempt.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                dismissErrorPrompt?.Invoke();
                moneroExchangeNetworkForTest=null;
                if(existingJob==null)balanceJobs.Remove(id);
                else balanceJobs[id]=existingJob;
                probeJob.Cancel.Dispose();
            }
            foreach(bool dark in new[]{false,true})foreach(string stage in new[]{"online_export_outputs","online_import_images","online_prepare","online_import_signed","online_ready_to_broadcast","offline_import_outputs","offline_import_payment","offline_signature_exported","expired","aborted"}){
                FluentTheme.Apply(this,dark,false);Width=1120;Height=720;
                var financial=new JsonObject{["network"]="monero",["recipient"]=Text(Record(records[id])["address"]),["amount"]="0.02",["symbol"]="XMR",["fee"]="0.00012",["fee_symbol"]="XMR",["expires_unix"]=DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds()};
                var descriptor=new JsonObject{["session_id"]=session,["expires_unix"]=DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()};
                string role=stage.StartsWith("online")?"online":"offline";
                var state=new MoneroExchangeUi{Id=id,Role=role,Session=session,Summary=new(){["view_initialized"]=true,["sessions"]=new JsonArray(new JsonObject{["descriptor"]=descriptor,["role"]=role,["state"]=stage,["summary"]=financial})},Recipient=Text(financial["recipient"]),Amount="0.02"};
                if(stage=="online_export_outputs")state.Eligible=new(){["scan_complete"]=true,["outputs"]=new JsonArray(new JsonObject{["output_id"]=new string('a',64)+":0",["amount"]="0.03",["height"]=100})};
                if(stage=="offline_import_payment"){state.Review=(JsonObject)financial.DeepClone();state.Payment=new(){["session_id"]=session,["ciphertext"]="synthetic encrypted marker"};}
                ShowMoneroExchange(state);UpdateLayout();await Dispatcher.InvokeAsync(()=>UpdateLayout(),System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                if(PageTitle.Text!="Monero offline exchange")throw new InvalidOperationException("Missing Monero exchange page.");
                var active = Descendants(PageHost).OfType<Grid>().Single(row =>
                    AutomationProperties.GetItemStatus(row) == "Action needed");
                if (!Descendants(active).OfType<ComboBox>().Any(box => AutomationProperties.GetName(box) == "Exchange session") ||
                    stage == "online_prepare" && (!Descendants(active).OfType<TextBox>().Any(box => AutomationProperties.GetName(box) == "Amount (XMR)") ||
                    !Descendants(active).OfType<Button>().Any(button => AutomationProperties.GetName(button) == "Prepare encrypted payment")))
                    throw new InvalidOperationException("Exchange controls must stay inside the active step.");
                if(stage=="expired"&&!Descendants(PageHost).OfType<Button>().Any(b=>AutomationProperties.GetName(b)=="Clear expired session key"))throw new InvalidOperationException("Expired session lacks explicit key cleanup.");
                if(stage=="online_export_outputs"){
                    var list=Descendants(PageHost).OfType<ListBox>().Single();var input=Descendants(list).OfType<CheckBox>().First();input.IsChecked=true;UpdateLayout();
                    if(!((MoneroOutputChoice)list.Items[0]).Selected||ScrollViewer.GetHorizontalScrollBarVisibility(list)!=ScrollBarVisibility.Disabled)throw new InvalidOperationException("Monero output selection binding or horizontal bounds are wrong.");
                }
                var scroll=(ScrollViewer)PageHost.Content;scroll.ScrollToEnd();await Dispatcher.InvokeAsync(()=>UpdateLayout(),System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                foreach(var button in Descendants(PageHost).OfType<Button>().Where(b=>b.IsVisible&&AutomationProperties.GetName(b).Contains("encrypted"))){var point=button.TranslatePoint(new Point(),scroll);if(point.X<-.5||point.X+button.ActualWidth>scroll.ActualWidth+1)throw new InvalidOperationException("Exchange action is horizontally clipped.");}
                save("ui-wpf-monero-exchange-"+stage+"-"+(dark?"dark":"light")+".png");
            }
            foreach(double scale in new[]{1.0,1.5,2.25}){
                TextScale.Apply(this,scale);Width=900;Height=720;ShowMoneroExchange(new(){Id=id});UpdateLayout();var scroll=(ScrollViewer)PageHost.Content;scroll.ScrollToEnd();await Dispatcher.InvokeAsync(()=>UpdateLayout(),System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                save("ui-wpf-monero-exchange-minimum-"+scale.ToString(System.Globalization.CultureInfo.InvariantCulture)+".png");
            }
            var stale=new MoneroExchangeUi{Session=session,Review=new(){["amount"]="999"},Payment=new(){["session_id"]=session},Outgoing=new(){["session_id"]=session},Eligible=new()};
            SelectMoneroExchangeSession(stale,"d69c711d-6853-445f-bfe0-6b04079eeedb");
            if(stale.Review!=null||stale.Payment!=null||stale.Outgoing!=null||stale.Eligible!=null)throw new InvalidOperationException("Session change retained another payment's review or encrypted file.");
            TextScale.Apply(this,1);Width=1120;Height=720;FluentTheme.Apply(this,false,false);
            operation=new CancellationTokenSource();var prompt=PromptExchangePassphrase(new(){["new_exchange"]=true,["remaining_ms"]=60000L});UpdateLayout();
            if(prompt.IsFaulted)await prompt;
            CheckPageCountdown();
            if (PageTitle.Text != "Create passphrase" || Math.Abs(BackButton.ActualHeight - PageTitle.ActualHeight) > 1)
                throw new InvalidOperationException("The exchange form lost its compact title or Back button.");
            if(prompt.IsCompleted)throw new InvalidOperationException("Exchange passphrase prompt must wait for an explicit action.");
            var fields=Descendants(PageHost).OfType<PasswordBox>().ToArray();var saved=Descendants(PageHost).OfType<CheckBox>().Single();
            if(fields.Length!=2||fields[0].Password.Length!=32||fields[0].Password!=fields[1].Password||saved.IsChecked==true)throw new InvalidOperationException("A new exchange must generate a strong separate value and require explicit retention confirmation.");
            saved.IsChecked=true;fields[0].Password=fields[1].Password="Edited synthetic exchange passphrase 041!";
            if(saved.IsChecked==true)throw new InvalidOperationException("Editing an exchange passphrase retained the old saved confirmation.");
            save("ui-wpf-monero-exchange-passphrase-masked.png");
            Descendants(PageHost).OfType<Button>().Single(b=>AutomationProperties.GetName(b)=="Continue").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if(prompt.IsCompleted||ErrorOverlay.Visibility!=Visibility.Visible)throw new InvalidOperationException("Generated exchange passphrase was accepted without explicit retention confirmation.");
            ErrorPromptOk.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.InvokeAsync(()=>UpdateLayout(),System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            if(ErrorOverlay.Visibility!=Visibility.Collapsed||!AppContent.IsEnabled)throw new InvalidOperationException("Exchange validation message did not restore its active prompt.");
            Descendants(PageHost).OfType<Button>().Single(b=>AutomationProperties.GetName(b)=="Show passphrase for 60 seconds").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            UpdateLayout();
            var revealed=Descendants(PageHost).OfType<TextBox>().Single(b=>b.IsReadOnly);
            if(revealed.Text!=fields[0].Password)throw new InvalidOperationException("Exchange passphrase reveal did not show the generated value.");
            Descendants(PageHost).OfType<Button>().Single(b=>AutomationProperties.GetName(b)=="Hide passphrase").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (revealed.IsVisible || revealed.Text.Length != 0)
                throw new InvalidOperationException("Hiding the exchange passphrase must clear the visible field.");
            cancelInteraction?.Invoke();try{await prompt.WaitAsync(TimeSpan.FromSeconds(2));}catch(OperationCanceledException){}
            if(revealed.Text.Length!=0||fields.Any(p=>p.Password.Length!=0))throw new InvalidOperationException("Cancelled exchange prompt retained a secret.");
        }finally{operation?.Dispose();operation=priorOperation;TextScale.Apply(this,1);FluentTheme.SetMode(this,theme,false);Width=width;Height=height;Navigate("wallets");}
    }
}
