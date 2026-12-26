using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace WalletVault;

// Isolated fixture screens. No password collection, profile writes, service
// calls or external destinations. Never make these available in a real vault.
public partial class MainWindow
{
    private bool CanRehearseProtection => IsMonitorFixture && (testing || previewRunning) && !ActivityLocked;

    private static Grid ProtectionColumns(params UIElement[] cells)
    {
        var row = new Grid();
        for (int i = 0; i < cells.Length; i++)
        {
            if (i > 0) row.ColumnDefinitions.Add(new() { Width = new(VerticalBlockPanel.Gap) });
            row.ColumnDefinitions.Add(new());
            Grid.SetColumn(cells[i], 2 * i);
            row.Children.Add(cells[i]);
        }
        return row;
    }

    private void PreviewReserve(Action back)
    {
        if (!CanRehearseProtection) return;
        void Here() => PreviewReserve(back);
        var body = ProtectionPage("Address reserve", "Synthetic preview · Savings · Bitcoin", back);
        ProtectionHeader("Prepare addresses", () => PreviewBatch(Here));
        body.Children.Add(ProtectionCard(
            ProtectionColumns(ProtectionTitle("Purpose"), ProtectionTitle("Ready"), ProtectionTitle("Issued"), ProtectionTitle("Awaiting test")),
            Rule(), ProtectionColumns(T("Receive"), T("0"), T("12"), T("0")),
            Rule(), ProtectionColumns(T("Change"), T("0"), T("16"), T("4"))));
        var warning = ProtectionTitle("No change addresses ready");
        warning.SetResourceReference(ForegroundProperty,"WarningBrush");
        body.Children.Add(ProtectionCard(warning, T("Batch 04 still requires an independent recovery test. Issuance is locked.")));
        var backup = ActionButton("Open Backups", () => {});
        backup.IsEnabled = false;
        body.Children.Add(ProtectionCard(
            ProtectionColumns(T("Batch 04"), T("4 Bitcoin change keys")),
            ProtectionColumns(T("Archive"), T("Full backup · synthetic")),
            ProtectionColumns(T("Recovery test"), T("Not verified")),
            ProtectionActions(ActionButton("Test recovery", () => PreviewReserveTest(Here), true), backup)));
    }

    private void PreviewReserveTest(Action back)
    {
        if (!CanRehearseProtection) return;
        var body = ProtectionPage("Test reserve recovery", "Synthetic preview · No archive is opened.", back);
        var import = ActionButton("Import test result", () => {});
        import.IsEnabled = false;
        var wizard = FrameForm(body, back,
            new WizardStep("Identify the archive", "Batch 04 · 4 change keys · synthetic backup"),
            new WizardStep("Verify the recovery result", "Compare the batch and archive on the independent verifier."),
            new WizardStep("Enable verified keys", "Keys remain locked until the independent checks pass."));
        wizard.SetStepContent(0,null);
        var panel = new VerticalBlockPanel();
        panel.Children.Add(ProtectionColumns(T("Test reference"), T("Batch 04 · Test 724")));
        panel.Children.Add(ProtectionColumns(T("Result"), T("Waiting for verified evidence")));
        panel.Children.Add(ProtectionActions(import,ActionButton("Cancel test",back)));
        wizard.SetStepContent(1,panel);
        wizard.MoveTo(1,"Action needed");
    }

    private void PreviewBatch(Action back)
    {
        if (CanRehearseProtection) PrepareReserve(null,back);
    }

    private void PreviewOffer(Action back)
    {
        if (!CanRehearseProtection) return;
        var body = ProtectionPage("Payment confirmed", "Synthetic preview · Everyday · Ethereum",back);
        var confirmed = ProtectionTitle("Confirmed");
        confirmed.SetResourceReference(ForegroundProperty,"SuccessBrush");
        var details = ActionButton("View transaction", () => {});
        details.IsEnabled = false;
        body.Children.Add(ProtectionCard(
            ProtectionColumns(ProtectionTitle("Sent 1 ETH"),confirmed),
            ProtectionColumns(T("Network fee"),T("0.002 ETH")),
            ProtectionColumns(T("Remaining balance"),T("3.998 ETH")),
            ProtectionActions(details,ActionButton("Done",back))));
        body.Children.Add(ProtectionCard(ProtectionTitle("Public key visible"),
            T("Review moving remaining funds to a new address you control. Each transfer needs separate approval."),
            ProtectionActions(ActionButton("Review transfer",()=>PreviewMove(back,true,true),true),ActionButton("Not now",back))));
    }

    private void PreviewMove(Action back, bool tokens, bool native)
    {
        if (!CanRehearseProtection) return;
        var body = ProtectionPage("Move remaining funds", "Synthetic preview · Everyday · Ethereum", back);
        var usdc = new CheckBox{ Content="840 USDC", IsChecked=tokens };
        var eth = new CheckBox{ Content="3.998 ETH · after token transfers and fees", IsChecked=native };
        var destination = new AccessibleComboBox{ItemsSource=new[]{"Savings · synthetic address 06"},SelectedIndex=0,IsEnabled=false};
        var box = new StackPanel{Tag="form_body"};
        Field(box,"Destination",destination);
        destination.Margin = new(0);
        var next = ActionButton("Review plan", () =>
        {
            if (usdc.IsChecked==true || eth.IsChecked==true) PreviewMoveReview(back,usdc.IsChecked==true,eth.IsChecked==true);
        },true);
        void Update() => next.IsEnabled=usdc.IsChecked==true || eth.IsChecked==true;
        usdc.Click+=(_,_)=>Update();
        eth.Click+=(_,_)=>Update();
        Update();
        var panel = new VerticalBlockPanel();
        panel.Children.Add(usdc);
        panel.Children.Add(eth);
        panel.Children.Add(box);
        panel.Children.Add(T("Base balances stay in place. Token permissions and contract positions do not move.","Caption"));
        panel.Children.Add(ProtectionActions(next,ActionButton("Cancel",back)));
        body.Children.Add(panel);
        FrameForm(body,back,new WizardStep("Choose assets","Source · 0xDEMO…0015"),
            new WizardStep("Review transfers","Check the destination, order and fee limits."),
            new WizardStep("Approve each transfer","No transfer can be signed in this preview."));
    }

    private void PreviewMoveReview(Action back,bool tokens,bool native,bool remaining=false)
    {
        if (!CanRehearseProtection) return;
        void Edit()
        {
            if(remaining) PreviewProgress(back,false);
            else PreviewMove(back,tokens,native);
        }
        var body=ProtectionPage("Review transfer plan","Synthetic preview · Ethereum mainnet · No payment will be sent.",Edit);
        var wizard=FrameForm(body,Edit,new WizardStep("Choose assets",tokens && native?"840 USDC and remaining ETH":tokens?"840 USDC":"Remaining ETH"),
            new WizardStep("Review transfers","Each transfer requires a separate approval."),
            new WizardStep("Approve each transfer","Transfers are disabled in this preview."));
        wizard.SetStepContent(0,null);
        var panel=new VerticalBlockPanel();
        panel.Children.Add(ProtectionColumns(T("From"),T("0xDEMO000000000000000000000000000000000015")));
        panel.Children.Add(ProtectionColumns(T("To"),T("0xDEMO000000000000000000000000000000000062")));
        if(tokens)panel.Children.Add(ProtectionColumns(T("1 · USDC"),T("840 USDC · fee up to 0.0008 ETH")));
        if(native)panel.Children.Add(ProtectionColumns(T(tokens?"2 · ETH":"1 · ETH"),T("Recalculate · fee up to 0.0004 ETH")));
        panel.Children.Add(ProtectionColumns(ProtectionTitle("Total fee limit"),T(tokens && native?"0.0012 ETH":tokens?"0.0008 ETH":"0.0004 ETH")));
        var approve=ActionButton(tokens?"Review USDC transfer":"Review ETH transfer",()=>{},true);
        approve.IsEnabled=false;
        panel.Children.Add(ProtectionActions(approve,ActionButton("Edit plan",Edit),ActionButton("Cancel",back)));
        if(tokens && native)
        {
            void ReturnToPlan()=>PreviewMoveReview(back,true,true);
            panel.Children.Add(ProtectionActions(
                ActionButton("Preview progress",()=>PreviewProgress(ReturnToPlan,true)),
                ActionButton("Preview expired quote",()=>PreviewProgress(ReturnToPlan,false)),
                ActionButton("Preview fee limit",()=>PreviewFees(ReturnToPlan)),
                ActionButton("Preview completion",()=>PreviewCompletion(ReturnToPlan))));
        }
        wizard.SetStepContent(1,panel);
        wizard.MoveTo(1,"Action needed");
    }

    private void PreviewProgress(Action back, bool unknown)
    {
        if (!CanRehearseProtection) return;
        var body = ProtectionPage("Transfer progress", "Synthetic preview · Everyday · Ethereum mainnet", back);
        var wizard = FrameForm(body, back, new WizardStep("USDC transferred", "840 USDC · confirmed"),
            unknown ? new WizardStep("Check ETH transfer", "The provider did not return a final result.")
                    : new WizardStep("Move remaining ETH", "The fee quote expired before signing. No ETH transaction was sent."));
        wizard.SetStepContent(0, null);
        var panel = new VerticalBlockPanel();
        var next = ActionButton("Continue remaining", () =>
        {
            if (!unknown) PreviewMoveReview(back, false, true, remaining:true);
        }, !unknown);
        var close = ActionButton("Close", back);
        if (unknown)
        {
            next.IsEnabled = false;
            var checkedAt = T("Today, 11:53");
            panel.Children.Add(ProtectionColumns(T("Submission"), T("Sent for broadcast · result unknown")));
            panel.Children.Add(ProtectionColumns(T("Last check"), checkedAt));
            panel.Children.Add(ProtectionColumns(T("Transaction"), T("0xd3c0…1f72")));
            panel.Children.Add(T("Do not send again. Check the original transaction and pending account activity.", "Caption"));
            var check = ActionButton("Check status", () => checkedAt.Text = "Just now · still unknown", true);
            panel.Children.Add(ProtectionActions(check, next, close));
        }
        else
        {
            panel.Children.Add(ProtectionColumns(T("Remaining"), T("3.9972 ETH before fees")));
            panel.Children.Add(ProtectionColumns(T("Destination"), T("0xDEMO000000000000000000000000000000000062")));
            panel.Children.Add(ProtectionActions(next, close));
        }
        wizard.SetStepContent(1, panel);
        wizard.MoveTo(1, unknown ? "Status unknown" : "Partially completed");
    }

    private void PreviewCompletion(Action back)
    {
        if(!CanRehearseProtection)return;
        var body=ProtectionPage("Transfer completed","Synthetic preview · Ethereum mainnet · No payment was sent.",back);
        var result=ProtectionTitle("Completed");
        result.SetResourceReference(ForegroundProperty,"SuccessBrush");
        var tx=ActionButton("View transactions",()=>{});
        tx.IsEnabled=false;
        var eth=records.First(p=>Network(p.Value)=="ethereum" && AssetOf(p.Value).Symbol=="ETH");
        body.Children.Add(ProtectionCard(ProtectionColumns(ProtectionTitle("Both transfers confirmed"),result),
            ProtectionColumns(T("New address"),T("0xDEMO000000000000000000000000000000000062")),
            ProtectionColumns(T("Received"),T("840 USDC and 3.9968 ETH")),
            ProtectionColumns(T("Total fees"),T("0.0011 ETH")),
            ProtectionColumns(T("Previous address"),T("0.0001 ETH remaining · still monitored")),
            Rule(),T("Base was not included. Update any saved payment destinations before receiving again.","Caption"),
            ProtectionActions(ActionButton("Done",back,true),tx,ActionButton("Address history",()=>ProtectionHistory(eth.Key,()=>PreviewCompletion(back))))));
    }

    private void PreviewFees(Action back, bool refreshed = false,decimal percent=0.5m,decimal dollars=2.50m)
    {
        if (!CanRehearseProtection) return;
        decimal maximum=Math.Min(5m*percent,dollars);
        decimal estimate=refreshed?2.50m:3m;
        bool within=estimate<=maximum;
        var body = ProtectionPage("Review transfer plan", "Synthetic preview · Base · Everyday", back);
        var wizard = FrameForm(body, back, new WizardStep("Choose assets", "500 USDC · Base"),
            new WizardStep("Review fees", within ? "The estimate is within your limit." : "The estimated fees are above your limit."),
            new WizardStep("Approve transfer", "Transfers are disabled in this preview."));
        wizard.SetStepContent(0, null);
        var panel = new VerticalBlockPanel();
        panel.Children.Add(ProtectionColumns(T("Transfer value"), T("$500.00")));
        panel.Children.Add(ProtectionColumns(T("Your limit"), T(FormattableString.Invariant($"{percent:0.##}% · ${maximum:0.00}"))));
        panel.Children.Add(ProtectionColumns(T("Estimated maximum"), T(FormattableString.Invariant($"${estimate:0.00} · includes the L1 data fee"))));
        var refresh = ActionButton("Refresh estimate", () => PreviewFees(back, true,percent,dollars), true);
        refresh.IsEnabled = !refreshed;
        panel.Children.Add(ProtectionActions(refresh,ActionButton("Edit rules",()=>EditFeePreview(back,refreshed,percent,dollars)), ActionButton("Not now", back)));
        wizard.SetStepContent(1, panel);
        wizard.MoveTo(1, within ? "Within limit" : "On hold");
    }

    private void EditFeePreview(Action back,bool refreshed,decimal percent,decimal dollars)
    {
        if(!CanRehearseProtection)return;
        var culture=System.Globalization.CultureInfo.InvariantCulture;
        var body=ProtectionPage("Fee limits","Synthetic preview · Applies only to this estimate.",()=>PreviewFees(back,refreshed,percent,dollars));
        var p=new TextBox{Text=percent.ToString(culture),MaxLength=6};
        var d=new TextBox{Text=dollars.ToString("0.00",culture),MaxLength=10};
        var panel=new StackPanel{Tag="form_body"};
        Field(panel,"Percentage of transfer value",p);
        Field(panel,"Maximum total fee in USD",d);
        d.Margin=new(0);
        static bool Parse(string text,decimal max,out decimal value)=>
            decimal.TryParse(text,System.Globalization.NumberStyles.AllowDecimalPoint,System.Globalization.CultureInfo.InvariantCulture,out value) &&
            value>0 && value<=max && decimal.Round(value,2)==value;
        var apply=ActionButton("Apply limits",()=>{
            if(Parse(p.Text,100,out var rate) && Parse(d.Text,1000000,out var money))PreviewFees(back,refreshed,rate,money);
        },true);
        void Validate()=>apply.IsEnabled=Parse(p.Text,100,out _) && Parse(d.Text,1000000,out _);
        p.TextChanged+=(_,_)=>Validate();d.TextChanged+=(_,_)=>Validate();Validate();
        body.Children.Add(ProtectionCard(panel,T("Both limits apply. Use a decimal point and up to two decimal places.","Caption"),
            ProtectionActions(apply,ActionButton("Cancel",()=>PreviewFees(back,refreshed,percent,dollars)))));
    }
}
