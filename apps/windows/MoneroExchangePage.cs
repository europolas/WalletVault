using System.Net.NetworkInformation;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using Microsoft.Win32;
namespace WalletVault;
public partial class MainWindow
{
    private (Guid Activity, long Epoch, string RecordId)? lastOfflinePreparation;
    private Func<bool>? moneroExchangeNetworkForTest;
    private sealed class MoneroExchangeUi
    {
        internal string Id="",Session="",Recipient="",Amount="";
        internal string? Role;
        internal JsonObject? Summary,Eligible,Outgoing,Review,Payment;
        internal bool Running,Reading;
    }
    private sealed class MoneroOutputChoice
    {
        public string Id{get;init;}="";
        public string Label{get;init;}="";
        public bool Selected{get;set;}
    }
    private static string ExchangeStateLabel(string state)=>state switch{
        "online_export_outputs"=>"Choose outputs to send offline", "online_import_images"=>"Import the offline spend-status proof", "online_prepare"=>"Prepare the payment online", "online_import_signed"=>"Import the offline signature", "online_ready_to_broadcast"=>"Signed — ready for online validation", "offline_import_outputs"=>"Check outputs and authorize disclosure", "offline_import_payment"=>"Inspect and sign the encrypted payment", "offline_signature_exported"=>"Signed — send the encrypted file online", "aborted"=>"Aborted", "expired"=>"Expired",_=>"Unknown session state"};
    private static string ExchangeSessionId(JsonNode session)=>Text(session["descriptor"]?["session_id"]);
    private static void SelectMoneroExchangeSession(MoneroExchangeUi ui,string session){if(session.Length==0)return;if(session!=ui.Session)ui.Eligible=ui.Review=ui.Payment=ui.Outgoing=null;ui.Session=session;}
    private async Task AbortMoneroExchange(MoneroExchangeUi ui){long epoch=storageEpoch,generation=navigationGeneration;var origin=PageHost.Content;if(await Ask("Abort this exchange?","This erases this PC's session key and pending exchange context. It does not revoke an already exported signature or blockchain transaction.")&&ArchiveFormCurrent(epoch,generation,origin))await RunMoneroExchange(ui,new(){["step"]="abort",["session_id"]=ui.Session});}

    private static string ExchangeFinancialText(JsonNode summary)=>$"Recipient: {Text(summary["recipient"])}\nAmount: {Text(summary["amount"])} {Text(summary["symbol"])}\nFee: {Text(summary["fee"])} {Text(summary["fee_symbol"])}"+(summary["change"]!=null?"\nOwn change: "+Text(summary["change"])+" XMR":"")+(summary["expires_unix"] is {} expiry?"\nPayment expires: "+FluentTheme.FormatTimestamp(expiry.GetValue<long>())+" (local time)":"");
    private void ShowMoneroExchange(MoneroExchangeUi? state=null)
    {
        if(sftpLocked){Notice("Unlock the profile first.");return;}
        state??=new();var ui=state;
        var body=FormBody("Monero offline exchange","Sign one Monero payment on a disconnected Windows PC. Everyday Send Crypto does not need this.");returnPage="settings";
        body.Children.Add(Card(T("Use this when a second, disconnected Windows PC will sign Monero. Both PCs need the same protected Monero account and their own phone pairing.","Caption")));
        var guideHeading = T("Setup and step-by-step instructions");
        guideHeading.TextWrapping = TextWrapping.NoWrap;
        var instructions = new Expander { Header = guideHeading, Content = OfflineWorkflowGuide(monero:true,wrapInstructions:false) };
        instructions.SetResourceReference(BackgroundProperty,"CardBrush");AutomationProperties.SetName(instructions,"Setup and step-by-step instructions");
        void ChooseRole(string role){ui.Role=role;ShowMoneroExchange(ui);}
        if(ui.Role==null)
        {
            var roles=new Grid();roles.ColumnDefinitions.Add(new());roles.ColumnDefinitions.Add(new(){Width=new GridLength(12)});roles.ColumnDefinitions.Add(new());
            void RoleCard(string role,string title,string description,int column)
            {
                var content=new StackPanel();var heading=T(title);heading.FontWeight=FontWeights.SemiBold;content.Children.Add(heading);
                var copy=T(description,"Caption");copy.Margin=new Thickness(0,6,0,8);content.Children.Add(copy);
                string text="Continue as "+role+" PC";
                var action=Compact(ActionButton(text,()=>ChooseRole(role)));
                content.Children.Add(action);
                var card=Card(content);Grid.SetColumn(card,column);roles.Children.Add(card);
            }
            RoleCard("online","This PC is online","It stays on the network. It starts the session, prepares outputs, and broadcasts the signed payment.",0);
            RoleCard("offline","This PC is offline","It stays disconnected. It prepares its view, joins the session, and signs the payment.",2);
            body.Children.Add(roles);
            body.Children.Add(instructions);return;
        }
        var roleBadge=Card(T(ui.Role=="online"?"Online PC":"Offline PC","Caption"),0);
        roleBadge.Tag="page_action";roleBadge.Margin=new Thickness(8,0,0,0);roleBadge.Padding=new Thickness(8,2,8,2);
        roleBadge.CornerRadius=new CornerRadius(10);roleBadge.VerticalAlignment=VerticalAlignment.Center;PageTitleRow.Children.Add(roleBadge);
        var options=records.Where(p=>Network(p.Value)=="monero").Select(p=>new KeyValuePair<string,string>(p.Key,WalletNameOf(p.Value)+" / "+RecordNameOf(p.Value))).ToArray();
        var keys=new AccessibleComboBox{ItemsSource=options,DisplayMemberPath="Value",SelectedValuePath="Key",Margin=new Thickness(12,0,12,0)};
        AutomationProperties.SetName(keys,"Monero key");
        if(options.Any(p=>p.Key==ui.Id))keys.SelectedValue=ui.Id;else{ui.Id=options.FirstOrDefault().Key??"";keys.SelectedValue=ui.Id;}
        if(ui.Id.Length==0){body.Children.Add(T("Create or securely restore the matching Monero record first."));return;}
        keys.SelectionChanged+=(_,_)=>{if(keys.SelectedValue is string selected&&selected!=ui.Id)ShowMoneroExchange(new(){Id=selected,Role=ui.Role});};
        var address=Text(Record(records[ui.Id])["address"]);var addressRow=new Grid();
        foreach(var width in new[]{GridLength.Auto,new GridLength(1.7,GridUnitType.Star),new GridLength(1,GridUnitType.Star),GridLength.Auto})
            addressRow.ColumnDefinitions.Add(new ColumnDefinition{Width=width});
        var keyLabel=T("Monero key","Caption");keyLabel.VerticalAlignment=VerticalAlignment.Center;addressRow.Children.Add(keyLabel);
        Grid.SetColumn(keys,1);addressRow.Children.Add(keys);
        var publicAddress=new MiddleAddressTextBlock{Address=address,FontFamily=new System.Windows.Media.FontFamily("Consolas"),VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(0,0,6,0)};
        Grid.SetColumn(publicAddress,2);addressRow.Children.Add(publicAddress);
        var copyAddress=Compact(ActionButton("Copy Monero address",()=>CopyPublicAddress(address,"Monero address copied.")));
        copyAddress.Content=AssetIcons.Symbol("\uE8C8",16);copyAddress.SetResourceReference(StyleProperty,"TableToolbarButton");copyAddress.Width=32;copyAddress.MinWidth=32;copyAddress.MinHeight=32;copyAddress.Padding=new Thickness(0);copyAddress.Margin=new Thickness(0);
        Grid.SetColumn(copyAddress,3);addressRow.Children.Add(copyAddress);body.Children.Add(Card(addressRow));
        var sessions=ui.Summary?["sessions"]?.AsArray().OfType<JsonObject>().Where(s=>Text(s["role"])==ui.Role).ToArray()??[];
        if(!sessions.Any(s=>ExchangeSessionId(s)==ui.Session))ui.Session="";
        var activeSession=sessions.FirstOrDefault(s=>ExchangeSessionId(s)==ui.Session);
        string activeStage=Text(activeSession?["state"]);
        bool online=ui.Role=="online",viewReady=ui.Summary?["view_initialized"]?.GetValue<bool>()==true;
        int activeStep=online?(activeStage is "online_import_signed" or "online_ready_to_broadcast"?4:2):activeSession!=null?3:viewReady?2:1;
        string[] titles=online?["Prepare the offline PC","Start the session","Sign on the offline PC","Send from this PC"]:["Prepare this PC","Join the session","Sign the payment","Send from the online PC"];
        string[] descriptions=online?
            ["Use a matching Local profile on a disconnected PC and initialize its protected view.","Start the session and share the public descriptor. Send the prepared encrypted files to the offline PC.","The disconnected PC reviews the full payment and returns its encrypted signature.","Import the signed file and complete a fresh chain check before publishing the payment."]:
            ["Use a Local profile, disconnect network adapters, and initialize the view with your phone if needed. This PC opens no node.","Open the public descriptor from the online PC, enter the same passphrase, and compare the full session ID.","Review the verified amount, fee and change, then sign with your phone and PC password. Keep the signed file for the online PC.","Return the signed file. The online PC runs a fresh chain check before broadcasting."];
        var steps = new WizardFlowPage();
        steps.Configure("", "", null, false, false,
            titles.Select((title, index) => new WizardStep(title, descriptions[index])).ToArray());
        var controls = new StackPanel { Tag = "form_body" };
        for (int i = 1; i <= titles.Length; i++)
        {
            bool active = i == activeStep;
            bool onThisPc = online ? i is 2 or 4 : i != 4;
            string status = i == 1 && viewReady ? "View ready · Local profile" :
                !onThisPc ? "On the other PC" : active ? "Action needed" : "Next";
            steps.SetStep(i - 1, active ? WizardFlowPage.StepState.Active : WizardFlowPage.StepState.Next, status);
            if (active && activeSession == null)
            {
                var action = i == 1 ? AsyncButton("Prepare this PC", () => RunMoneroExchange(ui, new() { ["step"]="initialize_view" }, offline:true), true) :
                    online ? AsyncButton("Start session…", () => RunMoneroExchange(ui, new() { ["step"]="begin" }), true) :
                    AsyncButton("Join from a session file…", () => JoinMoneroExchange(ui), true);
                controls.Children.Add(Compact(action));
            }
        }
        body.Children.Add(steps.DetachStepCard());
        body.Children.Add(instructions);
        AddExchangeControls(controls, ui, sessions, online);
        if (controls.Children[^1] is FrameworkElement last) last.Margin = new Thickness(0);
        steps.SetStepContent(activeStep - 1, controls);
    }

    private void AddExchangeControls(StackPanel body, MoneroExchangeUi ui, JsonObject[] sessions, bool online)
    {
        body.Children.Add(Compact(AsyncButton(ui.Summary==null?"Unlock saved sessions…":"Reload saved sessions…",
            ()=>RunMoneroExchange(ui,new(){["step"]="list"}))));
        if(ui.Summary is null)return;
        if(ui.Summary["session_registry_partial"]?.GetValue<bool>()==true)
            body.Children.Add(T("Some saved sessions could not be read. They were kept on disk. Resume a readable session or start a new one.","Caption"));
        var saved=sessions.Where(s=>Text(s["state"]) is not ("aborted" or "expired")).ToArray();
        if(ui.Session.Length==0)
        {
            if(saved.LastOrDefault() is {} available)
            {
                var resume=new StackPanel();resume.Children.Add(T("Saved session","Subtitle"));resume.Children.Add(T(ExchangeStateLabel(Text(available["state"])),"Caption"));
                resume.Children.Add(Compact(ActionButton("Resume",()=>{SelectMoneroExchangeSession(ui,ExchangeSessionId(available));ShowMoneroExchange(ui);},true)));body.Children.Add(Card(resume));
            }
            return;
        }
        var choices=sessions.Select(s=>new KeyValuePair<string,string>(ExchangeSessionId(s),(Text(s["role"])=="online"?"Online":"Offline")+" · "+ExchangeSessionId(s)[..8]+" · "+ExchangeStateLabel(Text(s["state"])))).ToArray();
        var sessionSelect=new AccessibleComboBox{ItemsSource=choices,DisplayMemberPath="Value",SelectedValuePath="Key",SelectedValue=ui.Session};Field(body,"Exchange session",sessionSelect);
        sessionSelect.Margin = VerticalBlockPanel.After;
        sessionSelect.SelectionChanged+=(_,_)=>{if(sessionSelect.SelectedValue is string selected&&selected!=ui.Session){SelectMoneroExchangeSession(ui,selected);ShowMoneroExchange(ui);}};
        var current=sessions.Single(s=>ExchangeSessionId(s)==ui.Session);string stage=Text(current["state"]);
        body.Children.Add(Card(T(ExchangeStateLabel(stage)+"\nSession: "+ui.Session+"\nExpires: "+FluentTheme.FormatTimestamp(current["descriptor"]?["expires_unix"]?.GetValue<long>()??0)+" (local time)")));
        if(current["summary"] is {} summary)body.Children.Add(Card(T(ExchangeFinancialText(summary))));
        if(stage is "aborted" or "expired"){body.Children.Add(T("Start a new session. Old session IDs remain protected against replay. An expired payment needs new preparation and approval; its deadline is never extended automatically."));if(stage=="expired")body.Children.Add(Compact(AsyncButton("Clear expired session key",()=>AbortMoneroExchange(ui))));return;}
        NaturalActionRow(body,AsyncButton("Save public setup file",()=>SaveMoneroExchangeFile(current["descriptor"]!,true)),AsyncButton("Recover last encrypted file",()=>RunMoneroExchange(ui,new(){["step"]="last",["session_id"]=ui.Session})),AsyncButton("Abort this session",()=>AbortMoneroExchange(ui)));
        ((WrapPanel)body.Children[^1]).Margin = new Thickness(0, 0, 0, -8);
        if(ui.Outgoing is {} outgoing&&Text(outgoing["session_id"])==ui.Session)body.Children.Add(Compact(AsyncButton("Save encrypted transfer file",()=>SaveMoneroExchangeFile(outgoing,false),true)));
        switch(stage){
            case "online_export_outputs":
                body.Children.Add(Compact(AsyncButton("Load eligible outputs",()=>RunMoneroExchange(ui,new(){["step"]="eligible_outputs"},online:true))));
                if(ui.Eligible is {} eligible){
                    if(eligible["scan_complete"]?.GetValue<bool>()!=true){body.Children.Add(T("Complete the background wallet scan before choosing an output batch."));break;}
                    var outputs=eligible["outputs"]?.AsArray().OfType<JsonObject>().Select(o=>new MoneroOutputChoice{Id=Text(o["output_id"]),Label=Text(o["amount"])+" XMR · height "+(ulong.TryParse(o["height"]?.ToJsonString(),System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out var blockHeight)?blockHeight.ToString(System.Globalization.CultureInfo.InvariantCulture):throw new InvalidDataException("Invalid output height."))+" · "+Text(o["output_id"])}).ToArray()??[];
                    var check=new FrameworkElementFactory(typeof(CheckBox));check.SetBinding(ToggleButton.IsCheckedProperty,new Binding(nameof(MoneroOutputChoice.Selected)){Mode=BindingMode.TwoWay});check.SetBinding(ContentControl.ContentProperty,new Binding(nameof(MoneroOutputChoice.Label)));check.SetValue(FrameworkElement.MarginProperty,new Thickness(4));
                    var wrap=new FrameworkElementFactory(typeof(TextBlock));wrap.SetBinding(TextBlock.TextProperty,new Binding());wrap.SetValue(TextBlock.TextWrappingProperty,TextWrapping.Wrap);check.SetValue(ContentControl.ContentTemplateProperty,new DataTemplate{VisualTree=wrap});
                    var list=new ListBox{ItemsSource=outputs,ItemTemplate=new DataTemplate{VisualTree=check},MaxHeight=240,HorizontalContentAlignment=HorizontalAlignment.Stretch};ScrollViewer.SetHorizontalScrollBarVisibility(list,ScrollBarVisibility.Disabled);check.SetValue(Control.HorizontalContentAlignmentProperty,HorizontalAlignment.Stretch);VirtualizingPanel.SetIsVirtualizing(list,true);VirtualizingPanel.SetVirtualizationMode(list,VirtualizationMode.Recycling);ScrollViewer.SetCanContentScroll(list,true);Field(body,"Choose up to 64 outputs for this payment",list);
                    body.Children.Add(Compact(AsyncButton("Export selected encrypted outputs",async()=>{var ids=outputs.Where(o=>o.Selected).Select(o=>o.Id).ToArray();if(ids.Length is <1 or >64)throw new InvalidOperationException("Select between 1 and 64 outputs. Larger witnesses may require a smaller batch.");await RunMoneroExchange(ui,new(){["step"]="export_outputs",["session_id"]=ui.Session,["output_ids"]=new JsonArray(ids.Select(x=>JsonValue.Create(x)).ToArray())},online:true);},true)));
                }break;
            case "online_import_images":
                body.Children.Add(Compact(AsyncButton("Import encrypted key-image proof",()=>ImportMoneroExchange(ui,"import_images",online:true),true)));break;
            case "online_prepare":
                var fields = new StackPanel { Tag = "form_body" };
                SpaceFormAction(fields);
                body.Children.Add(fields);
                var recipient=TextField(fields,"Recipient Monero address",ui.Recipient);var amount=TextField(fields,"Amount (XMR)",ui.Amount);
                amount.Margin = new Thickness(0);
                recipient.TextChanged+=(_,_)=>ui.Recipient=recipient.Text;amount.TextChanged+=(_,_)=>ui.Amount=amount.Text;
                body.Children.Add(Compact(AsyncButton("Prepare encrypted payment",()=>RunMoneroExchange(ui,new(){["step"]="prepare",["session_id"]=ui.Session,["recipient"]=ui.Recipient,["amount"]=ui.Amount},online:true),true)));break;
            case "online_import_signed":
                body.Children.Add(Compact(AsyncButton("Import and validate encrypted signature",()=>ImportMoneroExchange(ui,"import_signed",online:true),true)));break;
            case "online_ready_to_broadcast":
                body.Children.Add(T("Signed is not sent. Recovering and validating a signature does not publish it. The next screen requires an explicit broadcast confirmation.","Caption"));
                body.Children.Add(Compact(AsyncButton("Review signed payment for broadcast",()=>RunMoneroExchange(ui,new(){["step"]="recover_signed",["session_id"]=ui.Session},online:true),true)));break;
            case "offline_import_outputs":
                body.Children.Add(T("Disconnect this PC first. The core independently re-scans your encrypted witnesses using its own view state. The phone separately approves disclosing spend-status key images, never a payment.","Caption"));
                body.Children.Add(Compact(AsyncButton("Check outputs and approve disclosure",()=>ImportMoneroExchange(ui,"images",offline:true),true)));break;
            case "offline_import_payment":
                body.Children.Add(Compact(AsyncButton("Inspect encrypted payment while disconnected",()=>ImportMoneroExchange(ui,"review_payment",offline:true),true)));
                if(ui.Review is {} review&&ui.Payment is {} payment&&Text(payment["session_id"])==ui.Session){body.Children.Add(Card(T(ExchangeFinancialText(review))));body.Children.Add(T("Compare the full recipient, amount and fee with the phone. This signs the exact inspected encrypted payment; no transaction is sent.","Caption"));body.Children.Add(Compact(AsyncButton("Authorize and sign this payment",()=>RunMoneroExchange(ui,new(){["step"]="sign",["packet"]=payment.DeepClone()},offline:true),true)));}break;
            case "offline_signature_exported":body.Children.Add(T("Export the last encrypted file and transfer it to the online PC. Nothing was broadcast from this offline signer."));break;
        }
    }
    private async Task JoinMoneroExchange(MoneroExchangeUi ui)
    {
        if(ui.Reading||ui.Running)return;ui.Reading=true;
        try{var descriptor=await OpenMoneroExchangeFile(true);if(descriptor!=null)await RunMoneroExchange(ui,new(){["step"]="join",["descriptor"]=descriptor},offline:true);}
        finally{ui.Reading=false;}
    }
    private async Task ImportMoneroExchange(MoneroExchangeUi ui,string step,bool online=false,bool offline=false)
    {
        long epoch=storageEpoch,generation=navigationGeneration;var origin=PageHost.Content;
        if(ui.Reading||ui.Running)return;ui.Reading=true;
        try{var packet=await OpenMoneroExchangeFile(false);
            if(packet==null||!ArchiveFormCurrent(epoch,generation,origin))return;
            await RunMoneroExchange(ui,new(){["step"]=step,["packet"]=packet},online,offline);
        }finally{ui.Reading=false;}
    }
    private async Task RunMoneroExchange(MoneroExchangeUi ui,JsonObject command,bool online=false,bool offline=false)
    {
        long epoch=storageEpoch,generation=navigationGeneration;var origin=PageHost.Content;
        bool Current()=>storageEpoch==epoch&&navigationGeneration==generation&&!sftpLocked&&records.ContainsKey(ui.Id);
        if(ui.Running||busy)return;ui.Running=true;
        bool paused=false,restartNode=false;
        CoreOperationException? rejected=null;
        bool Connected()=>testing&&moneroExchangeNetworkForTest!=null?moneroExchangeNetworkForTest():NetworkInterface.GetIsNetworkAvailable();
        void RequireDisconnected()
        {
            if(Connected())throw new CoreOperationException("MONERO_OFFLINE_NETWORK_ACTIVE","Disconnect Ethernet, Wi-Fi and VPN before this offline operation. No authorization or signing started.");
        }
        bool preparing=Text(command["step"])=="initialize_view";
        Guid? preparationActivity=null;
        try{
            if(!ArchiveFormCurrent(epoch,generation,origin))return;
            if(preparing && activityHub is {} hub)
            {
                preparationActivity=hub.Start("prepare_offline_monero_pc");
                lastOfflinePreparation=(preparationActivity.Value,epoch,ui.Id);
            }
            if(offline){
                if(core.RemoteRequired||core.Remote!=null)throw new CoreOperationException("MONERO_OFFLINE_LOCAL_REQUIRED","The disconnected signer must use a Local profile.");
                if(offlineSigning)throw new InvalidOperationException("Another offline operation is active.");
                RequireDisconnected();
                offlineSigning=paused=true;foreach(var pair in balanceJobs.Where(p=>p.Value.Running))offlinePausedBalances.Add(pair.Key);
                CancelReadOperations();await Task.WhenAll(balanceJobs.Values.Select(j=>j.Task));
                if(!ArchiveFormCurrent(epoch,generation,origin))return;
                RequireDisconnected();
                if(moneroNode is {} node)
                {
                    restartNode=node.Running;
                    await node.Stop();
                }
                if(!ArchiveFormCurrent(epoch,generation,origin))return;
                RequireDisconnected();
            }
            if(online){if(!providers.TryGetValue("monero",out var provider)||provider.ProviderId=="disabled")throw new InvalidOperationException("Configure your Monero node first.");command["endpoint"]=provider.ResolveEndpoint();}
            var result=await Run(new(){["action"]="monero_cross_pc",["vault_id"]=ui.Id,["command"]=command},notifyFailure:false,
                activityOverride:preparationActivity);
            if(!Current())return;
            if(result==null){ShowMoneroExchange(ui);if(!lastOperationCancelled)await ShowErrorPrompt("Monero exchange did not complete",lastOperationFailure??"Check the session before retrying; a committed packet may be recoverable.");return;}
            if(result["session_summary"] is JsonObject summary)ui.Summary=(JsonObject)summary.DeepClone();
            else if(Text(command["step"])=="list")ui.Summary=(JsonObject)result.DeepClone();
            if(ui.Summary?["session_registry_partial"]?.GetValue<bool>()==true)
                RecordActivity("monero_cross_pc","MONERO_EXCHANGE_STATUS_UNREADABLE",ActivityOutcome.Warning);
            if(Text(command["step"]) is "begin" or "join" or "abort")ui.Eligible=ui.Review=ui.Payment=ui.Outgoing=null;
            string nextSession=Text(result["descriptor"]?["session_id"]??result["session_id"]??result["packet"]?["session_id"]);SelectMoneroExchangeSession(ui,nextSession);
            if(result["packet"] is JsonObject packet)ui.Outgoing=(JsonObject)packet.DeepClone();
            if(result["outputs"]!=null)ui.Eligible=(JsonObject)result.DeepClone();
            if(Text(command["step"])=="images"&&result["key_images_exported"]?.GetValue<bool>()==true)GuideFact("monero-images-disclosed");
            if(Text(command["step"])=="review_payment")GuideFact("monero-payment-inspected");
            if(Text(command["step"])=="review_payment"){ui.Payment=(JsonObject)command["packet"]!.DeepClone();ui.Review=(JsonObject)result["summary"]!.DeepClone();}
            if(result["signed"] is JsonObject signed&&result["summary"] is {} financial){await ShowMoneroExchangeBroadcast(ui,(JsonObject)signed.DeepClone(),(JsonObject)financial.DeepClone());return;}
            if(result["session_summary_error"]!=null){
                RecordActivity("monero_cross_pc","MONERO_EXCHANGE_STATUS_UNREADABLE",ActivityOutcome.Warning);
                bool mutating=Text(command["step"]) is not ("list" or "eligible_outputs" or "review_payment" or "last" or "recover_signed");
                var recovery=FormBody("Exchange result retained",mutating?"The operation committed, but the session list could not be refreshed. Save its result before leaving.":"The checked result is available, but the session list could not be refreshed. No new signature or broadcast is implied.");returnPage="settings";
                if(result["packet"] is {} retained)recovery.Children.Add(Compact(AsyncButton("Save committed encrypted file",()=>SaveMoneroExchangeFile(retained,false),true)));
                if(result["descriptor"] is {} retainedDescriptor)recovery.Children.Add(Compact(AsyncButton("Save public setup file",()=>SaveMoneroExchangeFile(retainedDescriptor,true),true)));
                recovery.Children.Add(Compact(AsyncButton("Try loading sessions again",()=>RunMoneroExchange(ui,new(){["step"]="list"}))));return;
            }
            ShowMoneroExchange(ui);
        }
        catch(CoreOperationException error) when(error.Code is "MONERO_OFFLINE_NETWORK_ACTIVE" or "MONERO_OFFLINE_LOCAL_REQUIRED")
        {
            if(preparationActivity is {} failed)activityHub?.Finish(failed,ActivityOutcome.Failed,ActivityError.FromCode(error.Code));
            else RecordActivity("monero_cross_pc",error.Code,ActivityOutcome.Failed);
            rejected=error;
        }
        finally
        {
            if(preparationActivity is {} unfinished)activityHub?.Finish(unfinished,ActivityOutcome.Cancelled,ActivityError.FromCode("USER_CANCELLED"));
            ui.Running=false;
            if(paused)
            {
                offlineSigning=false;
                if(!testing&&epoch==storageEpoch&&!ActivityLocked&&Connected())
                {
                    CheckDueBalances(DateTimeOffset.UtcNow);
                    _=StartBackgroundHistory();
                    if(restartNode)_=ResumeManagedNodeAfterOfflineExchange();
                }
            }
        }
        if(rejected!=null&&Current())
            await ShowErrorPrompt(preparing?"Prepare offline PC":"Monero exchange did not complete",rejected.Message);
    }
    private async Task ResumeManagedNodeAfterOfflineExchange()
    {
        if(offlineSigning||providers.GetValueOrDefault("monero")?.ProviderId!=ProviderCatalog.MoneroOfficial.Id)return;
        try
        {
            await ReadCore(new(){["action"]="probe_provider",["network"]="monero",["endpoint"]=MoneroNode.Endpoint},CancellationToken.None);
        }
        catch(OperationCanceledException){}
        catch(CoreOperationException e)when(IsManagedNodeStartIssue(e.Code)){}
        catch(Exception e)when(e is not OutOfMemoryException)
        {
            RecordActivity("monero_node_sync",SafeActivityFailure("monero_node_sync",e).Code,ActivityOutcome.Failed);
        }
    }
    private async Task<JsonObject?> OpenMoneroExchangeFile(bool descriptor)
    {
        long epoch=storageEpoch,generation=navigationGeneration;var origin=PageHost.Content;
        var dialog=new OpenFileDialog{Filter=descriptor?"Monero public session (*.wvxmr-session)|*.wvxmr-session":"Encrypted Monero exchange (*.wvxmr)|*.wvxmr"};if(dialog.ShowDialog(this)!=true)return null;
        JsonObject value;
        try{value=await Task.Run(()=>{using var input=new FileStream(dialog.FileName,FileMode.Open,FileAccess.Read,FileShare.Read);int limit=descriptor?16384:1_800_000;using var bytes=new MemoryStream();byte[] block=new byte[32768];int read;while((read=input.Read(block))>0){if(bytes.Length+read>limit)throw new InvalidDataException("Monero exchange file exceeds its size limit.");bytes.Write(block,0,read);}return JsonNode.Parse(bytes.ToArray()) as JsonObject??throw new InvalidDataException("Expected a Monero exchange object.");});}
        catch(Exception error)when(error is not OutOfMemoryException&&!ArchiveFormCurrent(epoch,generation,origin)){return null;}
        return ArchiveFormCurrent(epoch,generation,origin)?value:null;
    }
    private async Task SaveMoneroExchangeFile(JsonNode data,bool descriptor)
    {
        long epoch=storageEpoch,generation=navigationGeneration;var origin=PageHost.Content;
        var dialog=new SaveFileDialog{Filter=descriptor?"Monero public session (*.wvxmr-session)|*.wvxmr-session":"Encrypted Monero exchange (*.wvxmr)|*.wvxmr",FileName="WalletVault-Monero-"+Text(data["session_id"])+(descriptor?".wvxmr-session":".wvxmr"),OverwritePrompt=false};if(dialog.ShowDialog(this)!=true||!ArchiveFormCurrent(epoch,generation,origin))return;
        byte[] encoded=JsonSerializer.SerializeToUtf8Bytes(data,new JsonSerializerOptions{Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping});
        if(encoded.Length>(descriptor?16384:1_800_000))throw new InvalidDataException("Monero exchange file exceeds its size limit.");
        string destination=dialog.FileName;
        try{
            await Task.Run(()=>{string temporary=destination+"."+Guid.NewGuid().ToString("N")+".tmp";try{using(var output=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None)){output.Write(encoded);output.Flush(true);}File.Move(temporary,destination,false);}finally{try{File.Delete(temporary);}catch(IOException){}catch(UnauthorizedAccessException){}}});
        }catch(Exception error)when(error is not OutOfMemoryException&&!ArchiveFormCurrent(epoch,generation,origin)){return;}
        if(!ArchiveFormCurrent(epoch,generation,origin))return;
        if(!descriptor&&Text(data["kind"])=="signed")GuideFact("monero-signed-file-exported");Status.Text=descriptor?"Public descriptor saved; keep the passphrase separate.":"Encrypted exchange saved; no transaction was broadcast.";
    }
    private Task ShowMoneroExchangeBroadcast(MoneroExchangeUi ui,JsonObject signed,JsonObject summary)
    {
        long epoch=storageEpoch,generation=navigationGeneration;var body=FormBody("Signed — not sent","Review the validated original transaction. Broadcasting never changes or re-signs these bytes.");returnPage="settings";var origin=PageHost.Content;
        body.Children.Add(Card(T(ExchangeFinancialText(summary)+"\nTransaction ID: "+Text(signed["txid"]))));
        bool submitting=false;
        ActionRow(body,AsyncButton("Validate and broadcast original payment",async()=>{
            if(submitting)return;submitting=true;
            try{
            if(!providers.TryGetValue("monero",out var provider)||provider.ProviderId=="disabled")throw new InvalidOperationException("Configure your Monero node first.");
            if(!await Ask("Broadcast this signed Monero payment?",ExchangeFinancialText(summary)+"\nTransaction ID: "+Text(signed["txid"])))return;
            if(!ArchiveFormCurrent(epoch,generation,origin))return;
            var fiat=await CaptureSubmissionFiat(AssetOf(records[ui.Id]),Text(summary["amount"]));if(!ArchiveFormCurrent(epoch,generation,origin))return;
            var sent=await Run(new(){["action"]="broadcast_transfer",["vault_id"]=ui.Id,["endpoint"]=provider.ResolveEndpoint(),["signed"]=signed.DeepClone(),["validate_current"]=true,["fiat"]=fiat},notifyFailure:false);
            if(epoch!=storageEpoch||generation!=navigationGeneration||sftpLocked)return;
            if(sent!=null){Navigate("history");Notice("Payment submitted. Follow confirmation in Transactions.",PromptKind.Success);}else{ShowMoneroExchange(ui);await ShowErrorPrompt("Submission not confirmed","Check the transaction ID before retrying. An uncertain network reply does not mean the payment failed.");}
            }finally{submitting=false;}
        },true),ActionButton("Back to exchange",()=>ShowMoneroExchange(ui)));
        return Task.CompletedTask;
    }
}
