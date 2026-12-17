using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace WalletVault;

public partial class MainWindow
{
    private async Task CheckQaV65(Action<string> capture,Action<string,FrameworkElement> captureVisual,int dpi)
    {
        if(dpi is not (96 or 168))return;
        var priorProviders=providers;
        bool oldDark=FluentTheme.Dark;
        bool originalMethod=FluentTheme.UseUsbFiles;
        int originalPeriod=ProviderSettingsStore.AutoCheckMinutes;
        providers=new() {["solana"]=new ProviderConnection { ProviderId="custom",Endpoint="http://127.0.0.1:41410" }};
        bool testedQr=false;
        core.ExecuteForSmokeTest=(request,_,_,_)=>request.GetValueOrDefault("action")?.ToString() switch
        {
            "probe_provider"=>Task.FromResult(new JsonObject{["network"]="solana"}),
            "verify"=>Task.FromResult(new JsonObject{["verified"]=testedQr=request.GetValueOrDefault("_qr_transport") is true}),
            "transfer_history"=>Task.FromResult(new JsonObject{["entries"]=new JsonArray()}),
            "address_history"=>Task.FromResult(new JsonObject{["entries"]=new JsonArray(),["scope"]="Synthetic history"}),
            _=>Task.FromResult(new JsonObject())
        };
        bool timerRunning=activityTimer.IsEnabled;
        activityTimer.Stop();
        async Task Layout()=>await Dispatcher.InvokeAsync(UpdateLayout,System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        void Click(Button button)=>button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Button Find(string name)=>Descendants(ContentHost).OfType<Button>().FirstOrDefault(button=>AutomationProperties.GetName(button)==name)
            ??throw new InvalidOperationException("Missing QA button: "+name+" on "+PageTitle.Text);
        try
        {
            foreach(bool dark in new[]{false,true})
            {
                FluentTheme.Apply(this,dark,false);
                var suffix=(dark?"dark-":"light-")+dpi;
                Navigate("settings");await navigationTask;await Layout();
                if(Descendants(ContentHost).OfType<Button>().Any(b=>AutomationProperties.GetName(b)=="Exit WalletVault")||
                    Descendants(ContentHost).OfType<StackPanel>().Count(panel=>panel.Children.OfType<Button>().Count()==6)!=1)
                    throw new InvalidOperationException("P287/P288: Settings has the wrong rows.");
                capture("v65-settings-"+suffix);
                Navigate("help");await navigationTask;await Layout();
                capture("v65-help-"+suffix);
                NavigateTo("providers",providerNetwork:"solana");await navigationTask;await Layout();
                var save=Find("Save");
                if(save.IsEnabled||ContentHost.Content is WizardFlowPage||!BackButton.IsVisible)throw new InvalidOperationException("P283 initial state.");
                capture("v65-providers-"+suffix);
                var test=Find("Test connection");
                Click(test);await Layout();
                if(save.IsEnabled||AutomationProperties.GetName(test)!="Connected")throw new InvalidOperationException("P283 testing saved settings must not enable Save.");
                var endpoint=Descendants(ContentHost).OfType<TextBox>().Single(box=>box.Text.Contains("127.0.0.1"));
                endpoint.Text=endpoint.Text.EndsWith(":41411",StringComparison.Ordinal)
                    ?"http://127.0.0.1:41410":"http://127.0.0.1:41411";
                await Layout();
                if(save.IsEnabled)throw new InvalidOperationException("P283 edits did not invalidate a successful test.");
                Click(test);await Layout();Click(save);await Layout();
                if(save.IsEnabled||AutomationProperties.GetName(save)!="Saved"||!File.Exists(providerFile))
                    throw new InvalidOperationException("P283 save failed.");
                capture("v65-providers-saved-"+suffix);
                await Task.Delay(TimeSpan.FromSeconds(3.1));await Layout();
                if(save.IsEnabled||AutomationProperties.GetName(save)!="Save")
                    throw new InvalidOperationException("P283 Save was enabled after the confirmation cleared.");

                Navigate("settings");await navigationTask;ShowMoneroExchange();await Layout();
                var expander=Descendants(ContentHost).OfType<Expander>().Single(item=>AutomationProperties.GetName(item)=="Setup and step-by-step instructions");
                expander.IsExpanded=true;await Layout();
                if(Descendants(ContentHost).OfType<Expander>().Count(item=>AutomationProperties.GetName(item)=="Setup and step-by-step instructions")!=1)
                    throw new InvalidOperationException("P284 duplicate expander.");
                capture("v65-monero-"+suffix);

                var donate=CreateDonationDialog();
                Exception? failure=null;
                donate.Loaded+=async(_,_)=>
                {
                    try
                    {
                        await Layout();
                        donate.UpdateLayout();
                        captureVisual("v65-donate-"+suffix,donate);
                        if(donate.Qr.Source==null||donate.Address.Text!=DonationBitcoinAddress||!donate.Address.IsReadOnly)
                            throw new InvalidOperationException("P290 missing donation address or QR at "+suffix+".");
                        donate.CopyButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        if(donate.CopyButton.Content is string copied && copied=="✓ Copied")
                            captureVisual("v65-donate-copied-"+suffix,donate);
                    }
                    catch(Exception error){failure=error;}
                    finally{closeFormDialog?.Invoke();}
                };
                await ShowDonation(donate);
                if(failure!=null)throw failure;

                ResetHistory();
                historyFilter=null;historyDirection="All";
                await ShowHistory((request,_)=>Task.FromResult(request["action"]?.ToString()=="address_history"
                    ? new JsonObject{["entries"]=new JsonArray(new JsonObject{["txid"]="synthetic-v65-transaction-id-for-copy",["direction"]="Received",
                        ["amount"]="0.001",["state"]="Confirmed",["confirmations"]=12L,["time"]=1765908000L}),["scope"]="Finalized on-chain transfer by signature."}
                    : new JsonObject{["entries"]=new JsonArray()}));
                await Layout();
                var transactions=transactionView!;
                transactions.Rows.SelectedIndex=0;
                transactions.SetInspector(true);
                await Layout();
                if(transactions.DetailStatus.Text!="Confirmed"||!transactions.TransactionId.Text.Contains('…')||
                   transactions.Issues.ToolTip!=null)
                    throw new InvalidOperationException("P279/P297/P300: details or compact status are missing.");
                capture("v65-transactions-details-"+suffix);
                transactions.CopyTransactionId.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Layout();
                if(Equals(transactions.CopyTransactionId.Content,"✓ Copied"))capture("v65-transactions-copied-"+suffix);
                ResetHistory();

                Navigate("phone");await navigationTask;
                ShowSecurityWorkspace("pairing");await Layout();
                if(ContentHost.Content is WizardFlowPage||!BackButton.IsVisible||Find("Save").IsEnabled)
                    throw new InvalidOperationException("P294 initial paired connection state.");
                Descendants(ContentHost).OfType<ComboBox>().Single().SelectedIndex=0;
                Click(Find("Test connection"));await Layout();
                if(!testedQr||!Find("Save").IsEnabled)throw new InvalidOperationException("P294 paired QR was not tested.");
                Click(Find("Save"));await Layout();
                if(FluentTheme.UseUsbFiles||AutomationProperties.GetName(Find("Saved"))!="Saved")
                    throw new InvalidOperationException("P294 verified QR was not saved.");
                capture("v65-phone-connection-"+suffix);
                bool wasPaired=paired;
                try
                {
                    paired=false;
                    ShowSecurityWorkspace("pairing");await Layout();
                    Descendants(ContentHost).OfType<ComboBox>().Single().SelectedIndex=0;
                    if(!Descendants(ContentHost).OfType<TextBlock>().Any(label=>label.Text.Contains("return the encrypted response file")))
                        throw new InvalidOperationException("P294 first QR enrollment steps are missing.");
                    capture("v65-phone-first-qr-"+suffix);
                }
                finally{paired=wasPaired;}
                Navigate("wallets");await navigationTask;await Layout();
            }
        }
        finally
        {
            core.ExecuteForSmokeTest=null;providers=priorProviders;
            ProviderSettingsStore.AutoCheckMinutes=originalPeriod;
            FluentTheme.SetFileTransport(originalMethod,true);
            FluentTheme.Apply(this,oldDark,false);
            if(timerRunning)activityTimer.Start();
        }
    }
}
