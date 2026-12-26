using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
namespace WalletVault;

public partial class MainWindow
{
    private static bool ValidPcPassword(string value) =>
        System.Text.Encoding.UTF8.GetByteCount(value) is >=12 and <=1024;

    private bool offlineCreationAvailable, masterPasswordConfigured;
    private void ShowKeySetupRequired(Panel body, bool creating)
    {
        var instructions = new StackPanel();
        instructions.Children.Add(T(masterPasswordConfigured ? "Set up your phone first" : "Create your PC password first", "Subtitle"));
        var steps = T("1. Open Security and set your PC password.\n2. Connect your phone and finish protection setup.\n3. Return here to " + (creating ? "create your wallet." : "import your keys."));
        steps.Margin = new Thickness(0, 8, 0, 12);
        instructions.Children.Add(steps);
        instructions.Children.Add(T(creating ? "This setup is required only once. Afterward, you can create keys offline without your phone connected." : "All imported keys use the same PC password and your paired phone's protection."));
        body.Children.Add(Card(instructions));
        body.Children.Add(Compact(ActionButton("Security", () => Navigate("phone"), true)));
    }
    internal static string NetworkDisplayName(string network)=>NetworkLabel(network);
    private CreateKeyView? createKeyView;
    private void ShowCreateKey()
    {
        Header("Create key","Choose networks and assets to create together. Private keys created and encrypted offline.");
        returnPage="wallets";BackButton.Visibility=Visibility.Visible;
        if(!masterPasswordConfigured||(!paired&&!standardProtection)||!offlineCreationAvailable){var setup=FormBody("Create key","Choose networks and assets to create together. Private keys created and encrypted offline.");ShowKeySetupRequired(setup,true);return;}
        var view=new CreateKeyView();createKeyView=view;ContentHost.Content=view;secrets.Add(view.Password);
        view.Password.PasswordChanged+=(_,_)=>{if(!secrets.Contains(view.Password))secrets.Add(view.Password);};
        var wallets=records.Values.GroupBy(WalletIdOf).Select(g=>g.First()).ToArray();view.Wallet.ItemsSource=new[]{"New wallet"}.Concat(wallets.Select(WalletNameOf));view.Wallet.SelectedIndex=wallets.Length>0?1:0;
        void Fit(){if(!ReferenceEquals(createKeyView,view)||!view.IsVisible)return;view.UpdateRows();view.Layout.Measure(new Size(view.ActualWidth>0?view.ActualWidth:680,double.PositiveInfinity));double needed=WindowFrameHeight()+32+32+PageHeading.ActualHeight+16+view.Layout.DesiredSize.Height;MinHeight=Math.Max(SummaryMinimumHeight(),Math.Ceiling(needed));}
        view.SizeChanged+=(_,_)=>Dispatcher.BeginInvoke(new Action(Fit),System.Windows.Threading.DispatcherPriority.Loaded);view.Loaded+=(_,_)=>Fit();
        view.Create.Click+=async(_,_)=>await RunUiAction(async()=>{
            string name=view.Wallet.SelectedIndex==0?view.WalletName.Text.Trim():WalletNameOf(wallets[view.Wallet.SelectedIndex-1]);var assets=view.Selection;int quantity=(int)view.Quantity.SelectedItem;
            string? invalid=name.Length==0?"Enter a name for the new wallet.":view.Label.Text.Trim().Length==0?"Enter a key label.":view.Password.Password.Length==0?"Enter your existing PC password.":assets.Length==0?"Choose at least one network and asset.":records.Count+view.Requested>512?$"This profile has room for {Math.Max(0,512-records.Count)} more keys. Choose fewer assets or a smaller quantity.":null;
            if(!ulong.TryParse(view.RestoreHeight.Text,out var height)&&assets.Any(a=>a.Network=="monero"))invalid="Enter a non-negative Monero restore height.";
            if(invalid!=null){await ShowErrorPrompt("Could not create keys",invalid,view.Password);return;}
            var request=new Dictionary<string,object?>{["action"]="create_offline",["wallet_id"]=view.Wallet.SelectedIndex==0?null:WalletIdOf(wallets[view.Wallet.SelectedIndex-1]),["name"]=name,["label"]=view.Label.Text.Trim(),["password"]=view.Password.Password,["recovery_policy"]="strict_pin",["restore_height"]=height,["_batch_assets"]=assets,["_batch_quantity"]=quantity};
            var result=await Run(request,[view.Password],false,progress:message=>{if(Text(message["event"])=="key_batch_progress"){view.Create.Content=$"Creating {message["completed"]}/{message["total"]} keys";Status.Text=view.Create.Content.ToString();}});
            if(result==null){view.Create.Content="Create "+view.Requested+" keys";await ShowErrorPrompt("Key creation did not finish",(lastOperationFailure??"Creation was cancelled. Your choices have been kept.")+"\n\nNo saved keys were acknowledged. After a timeout, cancellation or save failure, review Wallets before retrying.",view.Password);return;}
            int created=result["created"]!.AsArray().Count;bool incomplete=result["incomplete"]?.GetValue<bool>()==true;
            view.Password.Clear();await RefreshRecords();
            if(Monitoring)
            {
                foreach(var createdKey in result["created"]!.AsArray().OfType<JsonObject>())
                    if(records.TryGetValue(Text(createdKey["vault_id"]),out var createdFile))
                        monitor.Get(MonitorId(createdFile)).Generated=true;
                await SaveMonitor();
            }
            if(incomplete){view.Create.IsEnabled=false;Status.Text="Key creation stopped. Review the saved keys in Wallets.";lastStatusFailure=Text(result["error"]);await ShowErrorPrompt("Key creation stopped",$"{created} of {view.Requested} keys were confirmed saved. Saved keys were retained. The interrupted item may also have been saved; review Wallets before creating more.\n\n"+Text(result["error"]));Navigate("wallets");return;}
            Navigate("wallets");foreach(string network in assets.Select(a=>a.Network).Distinct()){await EnsureNetworkProvider(network);_ = RefreshNetworkBalances(network);}
            await ShowErrorPrompt(created==1?"Key created successfully":"Keys created successfully",
                created==1?$"One encrypted key was added to {name}.":$"{created} encrypted keys were added to {name}.",success:true);
        });
        var wizard=OpenFlow("Create key", "Generate and protect keys on this PC.", () => { if (!busy) Navigate("wallets"); else CancelOperation(); },
            new("Choose networks and assets", "Select the wallet, key label and requested assets."),
            new("Confirm and create", standardProtection ? "Use your PC password and a separate approval for each key. Authenticator codes can only be used once." : "Use your existing PC password to create encrypted keys."));
        wizard.SetStepContent(0,view);
        wizard.MoveTo(0,"Action needed");
        ContentHost.Content=wizard;
        PageHeading.Visibility=Visibility.Collapsed;
        HoldWizardNavigation(wizard);
    }

    private async Task<JsonObject> ExecuteCreateBatch(Dictionary<string,object?> request,TokenAsset[] assets,int quantity,CancellationToken token,Action<JsonObject>? progress,Func<Dictionary<string,object?>,CancellationToken,Task<JsonObject>>? executeForTest=null)
    {
        if(executeForTest!=null&&!testing)throw new InvalidOperationException("Synthetic key creation is unavailable.");
        if(request["action"]?.ToString()!="create_offline"||assets.Length==0||!new[]{1,2,3,4,5,6,7,8,9,10,15,20,30}.Contains(quantity)||assets.Distinct().Count()!=assets.Length||assets.Any(a=>!TokenAssets.ForNetwork(a.Network).Contains(a)))throw new InvalidOperationException("Invalid network/asset creation selection.");
        string name=request.GetValueOrDefault("name")?.ToString()?.Trim()??"",label=request.GetValueOrDefault("label")?.ToString()?.Trim()??"";
        if(name.Length==0||System.Text.Encoding.UTF8.GetByteCount(name)>128||label.Length==0||System.Text.Encoding.UTF8.GetByteCount(label+(quantity>1?" "+quantity:""))>128)throw new InvalidOperationException("Wallet names and generated labels must fit within 128 UTF-8 bytes. Shorten the name or label.");
        int total=checked(assets.Length*quantity);if(records.Count+total>512)throw new InvalidOperationException("The batch exceeds the 512-key profile limit.");
        bool reserve=request.Remove("_reserve_batch",out var marker) && marker is true;
        if(reserve && (assets.Length!=1 || assets[0].Contract!=null || !AddressMonitor.Supported(assets[0].Network)
            || !label.StartsWith("Reserve ",StringComparison.Ordinal) || !request.ContainsKey("wallet_id")))
            throw new InvalidOperationException("Invalid address batch.");
        var created=new JsonArray();object? wallet=request.GetValueOrDefault("wallet_id");
        try{
            foreach(var asset in assets)for(int index=0;index<quantity;index++){
                token.ThrowIfCancellationRequested();var item=new Dictionary<string,object?>(request){["asset"]=asset.Json(),["wallet_id"]=wallet,["restore_height"]=asset.Network=="monero"?request.GetValueOrDefault("restore_height")??0UL:0UL,["label"]=reserve ? $"{label} #{index+1}/{quantity}" : label+(quantity>1?" "+(index+1):"")};
                item.Remove("_batch_assets");item.Remove("_batch_quantity");
                JsonObject result;
                try{result=executeForTest!=null?await executeForTest(item,token):await core.ExecuteAsync(item,progress:progress,cancellation:token,secret:standardProtection?PromptPassword:null);}
                finally{item.Remove("password");}
                wallet??=Text(result["wallet_id"]);created.Add(result.DeepClone());
                progress?.Invoke(new(){["event"]="key_batch_progress",["completed"]=created.Count,["total"]=total});
            }
            return new(){["created"]=created,["requested"]=total,["incomplete"]=false};
        }catch(Exception error)when(error is not OutOfMemoryException){
            if(created.Count==0)throw;
            return new(){["created"]=created,["requested"]=total,["incomplete"]=true,["error"]=error is OperationCanceledException?"Creation was cancelled.":UserFacingFailure(error.Message)};
        }
    }

    private void ShowPasswordChange()
    {
        var body = FormBody("Change PC password", "This changes the common password for every current and future record. No per-record passwords are created.");
        if (!masterPasswordConfigured)
        {
            ShowPcPasswordEditor();
            return;
        }
        var wizard=FrameForm(body, LeaveSecurityWizard,
            new("Enter the current and new passwords", "Confirm the new password on this PC."),
            new("Authorize and update protection", standardProtection ? "Approve using your registered second factor." : "Existing keys require approval on your paired offline phone."),
            new("Create a new backup", "Save an independent archive with your new PC password."));
        var old = SecretField(body, "Current PC password");
        var next = SecretField(body, "New PC password (12 to 1024 UTF-8 bytes)");
        var repeat = SecretField(body, "Confirm new PC password");
        var note = T((standardProtection ? "Approve using your registered second factor. " : "Existing keys require approval on your offline phone. ") + "Existing backups and historical SFTP revisions keep their old protection. Create a new full backup afterward.");
        note.Margin = new Thickness(0, 8, 0, VerticalBlockPanel.Gap);
        body.Children.Add(note);
        var change = AsyncButton("Change password for all records", async () =>
        {
            if (!ValidPcPassword(next.Password) || next.Password != repeat.Password)
            {
                Notice("Enter matching new WalletVault passwords of 12 to 1024 UTF-8 bytes.");
                return;
            }
            var request = new Dictionary<string, object?> { ["action"] = "change_vault_password", ["old_password"] = old.Password, ["new_password"] = next.Password };
            old.Clear();
            next.Clear();
            repeat.Clear();
            var result = await Run(request, notifyFailure:false);
            if (lastOperationCancelled) { LeaveSecurityWizard(); return; }
            if (result == null) wizard.FailActive(lastOperationFailure ?? "The password change was not confirmed.");
            if (result != null)
            {
                Navigate("phone");
                Notice(standardProtection ? "WalletVault password changed for all records. Create a new full backup." : "WalletVault password changed for all records. Your phone PIN is unchanged. Create a new full backup.",PromptKind.Success);
            }
        }, true);
        WizardFlowPage.BindPcPasswordConfirmation(old,change,isDefault:false,additionalPasswords:[next,repeat]);
        body.Children.Add(change);
    }
}
