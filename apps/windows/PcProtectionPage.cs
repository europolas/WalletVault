using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Media;

namespace WalletVault;

public partial class MainWindow
{
    private bool standardProtection;
    private bool standardSwitchScheduled;
    private long standardSwitchReady;
    private int maximumDelayDays;
    private int? pendingMaximumDelayDays;
    private string MaximumDelayState => maximumDelayDays == 0 ? "Off" :
        $"On · {maximumDelayDays} {(maximumDelayDays == 1 ? "day" : "days")}";
    private string MaximumDelayDescription => pendingMaximumDelayDays is int days
        ? $"{MaximumDelayState} · Pending: {(days == 0 ? "Off" : $"{days} {(days == 1 ? "day" : "days")}")}"
        : MaximumDelayState;
    private bool StandardSwitchReady => standardSwitchReady > 0 && DateTimeOffset.UtcNow.ToUnixTimeSeconds() >= standardSwitchReady;

    private string StandardSwitchDeadline()
    {
        if (standardSwitchReady <= 0) return "Switch to Standard is scheduled.";
        if (StandardSwitchReady) return "Ready to switch · Confirm";
        var remaining = TimeSpan.FromSeconds(Math.Clamp(standardSwitchReady-DateTimeOffset.UtcNow.ToUnixTimeSeconds(),0,7*86400));
        string wait = $"{remaining.Days} d {remaining.Hours} h {remaining.Minutes} min remaining";
        return $"Switch available after {FormatProtectionTime(standardSwitchReady)} · {wait}";
    }

    private async Task EditMaximumDelay()
    {
        var body = new StackPanel();
        var enabled = new CheckBox { Content = "Delay leaving Maximum", IsChecked = (pendingMaximumDelayDays ?? maximumDelayDays) > 0 };
        body.Children.Add(enabled);
        var days = new AccessibleComboBox { ItemsSource = Enumerable.Range(1, 7), SelectedItem = Math.Max(1, pendingMaximumDelayDays ?? maximumDelayDays), IsEnabled = enabled.IsChecked == true };
        Field(body, "Delay in days", days);
        enabled.Checked += (_, _) => days.IsEnabled = true;
        enabled.Unchecked += (_, _) => days.IsEnabled = false;
        var password = SecretField(body, WizardFlowPage.PcPasswordLabel);
        int? selected = null;
        string entered = "";
        var save = ActionButton("Save delay", () =>
        {
            selected = enabled.IsChecked == true ? (int)days.SelectedItem : 0;
            entered = password.Password;
            closeFormDialog?.Invoke();
        }, true);
        save.SetResourceReference(StyleProperty, "FormDialogPrimary");
        save.Margin=new(0,8,0,0);
        WizardFlowPage.BindPcPasswordConfirmation(password, save);
        body.Children.Add(new StackPanel { HorizontalAlignment = HorizontalAlignment.Right, Children = { save } });
        try
        {
            await ShowFormDialog(FormDialogCard("Maximum protection delay",
                MaximumDelayDescription + ". The current delay applies until a change is confirmed.",
                body, () => closeFormDialog?.Invoke()), password);
        }
        finally { password.Clear(); secrets.Remove(password); }
        if (selected == null) return;
        var result = await Run(new() { ["action"] = "configure_pc_protection", ["operation"] = "set_maximum_delay",
            ["delay_days"] = selected.Value, ["_usb_transport"] = true, ["password"] = entered }, notifyFailure: false);
        var failure = lastOperationFailure;
        bool cancelled = lastOperationCancelled;
        await RefreshRecords();
        if (sftpLocked) return;
        LeaveSecurityWizard();
        if (result?["change_at"] is JsonValue ready)
            await ShowErrorPrompt("Change scheduled", "The current delay remains active. Open this setting again after "
                + FormatProtectionTime(ready.GetValue<long>()) + " to confirm the new setting.", kind: PromptKind.Information);
        else if (result != null)
            await ShowErrorPrompt("Maximum protection delay saved", selected == 0 ? "The delay is off." : $"The delay is {selected} day(s).", success: true);
        else if (!cancelled)
            await ShowErrorPrompt("Delay was not changed", failure ?? "The action could not be completed.");
    }
    private string? onboardingProtection;
    private bool ShowingProtectionChoice => PageHeading.Visibility == Visibility.Visible && PageTitle.Text == "Choose protection mode";
    private static readonly (string Symbol, string Suggested)[] StandardLimits =
        [("BTC","0.01"),("ETH","0.1"),("SOL","1"),("TRX","100"),("XMR","0.1"),("USDT","100"),("USDC","100")];

    private void ShowProtectionChoice()
    {
        if (standardProtection || paired || records.Count>0 && !testing) { Navigate("phone"); return; }
        page = "phone";
        var body = FormBody("Choose protection mode", "Choose how to approve access to your wallet keys.");
        body.MaxWidth=double.PositiveInfinity;
        body.HorizontalAlignment=HorizontalAlignment.Stretch;
        if (body.Parent is ScrollViewer scroll) scroll.Padding=new(0);
        returnPage = "wallets";
        BackButton.Visibility = Visibility.Visible;
        NavWallets.SetResourceReference(BackgroundProperty,"NavigationBrush");
        NavWallets.SetResourceReference(ForegroundProperty,"TextBrush");
        NavWallets.ClearValue(BorderBrushProperty);
        double previousNavigationWidth=Workspace.NavigationWidth;
        NavigationPane.SetResourceReference(BackgroundProperty,"FirstRunCanvasBrush");
        Workspace.SetResourceReference(BackgroundProperty,"FirstRunCanvasBrush");
        FooterArea.SetResourceReference(BackgroundProperty,"FirstRunFooterBrush");
        AdaptNavigation();
        RoutedEventHandler? restore=null;
        restore=(_,_)=>{
            Workspace.NavigationWidth=previousNavigationWidth;
            NavigationPane.SetResourceReference(BackgroundProperty,"NavigationBrush");
            Workspace.SetResourceReference(BackgroundProperty,"CanvasBrush");
            FooterArea.SetResourceReference(BackgroundProperty,"CanvasBrush");
            body.Unloaded-=restore;
        };
        body.Unloaded+=restore;
        var columns = new Grid();
        columns.ColumnDefinitions.Add(new());
        columns.ColumnDefinitions.Add(new() { Width = new(VerticalBlockPanel.Gap) });
        columns.ColumnDefinitions.Add(new());
        void Add(string name, string description, string mode, int column, bool recommended)
        {
            var panel = new DockPanel();
            var select = FirstRunButton("Choose " + name, () => ContinueProtectionSetup(mode), recommended);
            select.HorizontalAlignment=HorizontalAlignment.Left;
            select.Margin=VerticalBlockPanel.Before;
            DockPanel.SetDock(select,Dock.Bottom);panel.Children.Add(select);
            var copy=new StackPanel();
            var line=new WrapPanel();
            var icon=AssetIcons.Symbol("\uEA18",17);
            icon.SetResourceReference(ForegroundProperty,"SecondaryTextBrush");icon.Margin=new(0,0,10,0);
            line.Children.Add(icon);
            var title=T(name,"Subtitle");title.FontWeight=FontWeights.SemiBold;line.Children.Add(title);
            if(recommended)
            {
                var badge=Card(T("Recommended","Caption"),0);
                badge.SetResourceReference(BackgroundProperty,"SecurityNeutralChipBrush");
                badge.BorderThickness=new(0);badge.CornerRadius=new(8);badge.Padding=new(8,0,8,0);
                badge.Margin=new(9,1,0,0);badge.VerticalAlignment=VerticalAlignment.Center;
                line.Children.Add(badge);
            }
            copy.Children.Add(line);
            var caption=T(description,"Caption");caption.Margin=new(0,4,0,0);copy.Children.Add(caption);
            panel.Children.Add(copy);
            var card=FirstRunCard(panel);
            Grid.SetColumn(card,column);
            columns.Children.Add(card);
        }
        Add("Maximum", "PC password, TPM and offline Android phone.", "maximum", 0, true);
        Add("Standard", "PC password, TPM and TOTP or FIDO2.", "standard", 2, false);
        body.Children.Add(columns);
        var existing=new Grid();
        existing.ColumnDefinitions.Add(new());existing.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        var labels=new StackPanel{VerticalAlignment=VerticalAlignment.Center,Margin=new(0,0,12,0)};
        var heading=T("Already have a WalletVault profile?");heading.FontWeight=FontWeights.SemiBold;
        labels.Children.Add(heading);
        var reconnectHint=T("Reconnect an existing SFTP server profile or restore from a full backup.","Caption");
        reconnectHint.Margin=new(0,4,0,0);
        labels.Children.Add(reconnectHint);
        existing.Children.Add(labels);
        var actions=new WrapPanel{VerticalAlignment=VerticalAlignment.Center,HorizontalAlignment=HorizontalAlignment.Right};
        var connect=FirstRunButton("Connect existing SFTP",ShowExistingSftpProfile,false,"SERVER");
        connect.Margin=new(0,0,8,0);actions.Children.Add(connect);
        actions.Children.Add(FirstRunButton("Restore from backup",ShowRestoreExistingProfile,false,"\uEA35"));
        Grid.SetColumn(actions,1);existing.Children.Add(actions);
        existing.RowDefinitions.Add(new() { Height = GridLength.Auto });
        existing.RowDefinitions.Add(new() { Height = GridLength.Auto });
        existing.SizeChanged += (_, e) =>
        {
            bool stacked = e.NewSize.Width < 650 * TextScale.Factor;
            Grid.SetColumnSpan(labels, stacked ? 2 : 1);
            Grid.SetRow(actions, stacked ? 1 : 0);
            Grid.SetColumn(actions, stacked ? 0 : 1);
            Grid.SetColumnSpan(actions, stacked ? 2 : 1);
            actions.HorizontalAlignment = stacked ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            actions.Margin = stacked ? VerticalBlockPanel.Before : new Thickness(0);
        };
        var recovery=FirstRunCard(existing);
        recovery.Margin=VerticalBlockPanel.Before;
        body.Children.Add(recovery);
        QueueActivityRefresh();
    }

    private Border FirstRunCard(FrameworkElement content)
    {
        var card=Card(content);
        card.Margin=new(0);
        card.SetResourceReference(BackgroundProperty,"FirstRunCardBrush");
        return card;
    }

    private Button FirstRunButton(string label,Action action,bool primary=false,string? glyph=null)
    {
        var button=ActionButton(label,action);
        button.SetResourceReference(StyleProperty,"FirstRunAction");
        button.MinWidth=0;
        if(primary)
        {
            button.SetResourceReference(BackgroundProperty,"FormDialogAccentBrush");
            button.SetResourceReference(BorderBrushProperty,"FormDialogAccentBrush");
            button.SetResourceReference(ForegroundProperty,"FormDialogOnAccentBrush");
        }
        var caption=(TextBlock)button.Content;
        caption.FontSize=12 * TextScale.Factor;
        caption.FontWeight=primary?FontWeights.SemiBold:FontWeights.Normal;
        caption.ClearValue(TextBlock.StyleProperty);
        caption.SetBinding(TextBlock.ForegroundProperty,new System.Windows.Data.Binding(nameof(Foreground)){Source=button});
        button.Margin=new(0);
        if(glyph!=null)
        {
            button.Content=null;
            var line=new StackPanel{Orientation=Orientation.Horizontal};
            var icon=AssetIcons.Symbol(glyph,12);icon.Margin=new(0,0,3,0);
            line.Children.Add(icon);line.Children.Add(caption);button.Content=line;
        }
        return button;
    }

    private void ShowRestoreExistingProfile()
    {
        Navigate("backups");
        if(!RestoreDestinationIsEmpty)return;
        var body=FormBody("Restore from backup","Choose where you saved the full WalletVault recovery archive.");
        ActionRow(body,AsyncButton("Choose a local backup",RestoreBackup,true),
            ActionButton("Restore from SFTP",RestorePortableBackupFromServer),
            ActionButton("Cancel",ShowProtectionChoice));
    }

    private void ContinueProtectionSetup(string mode)
    {
        onboardingProtection=mode;
        if (!masterPasswordConfigured) { ShowSecurityWorkspace("password"); return; }
        onboardingProtection=null;
        if (mode=="standard") ShowPcProtectionEditor("setup");
        else ShowSetupWizard();
    }

    private static string FormatProtectionTime(long value)
    {
        var instant=DateTimeOffset.FromUnixTimeSeconds(value);
        return FluentTheme.FormatDateTime(instant)+" (UTC"+instant.ToLocalTime().ToString("zzz",CultureInfo.InvariantCulture)+")";
    }

    private async Task ShowProtectionSystemNotice(string action, long value)
    {
        string message = (action=="configure_pc_protection" ? "A protection change can be reviewed after " : "A delayed payment can be reviewed after ")
            + FormatProtectionTime(value) + ".";
        try
        {
            var notifier=transactionToast??=new(Dispatcher, OpenTransactionNotification);
            await notifier.TryShow(Guid.NewGuid().ToString("N")[..16], "WalletVault protection", message,CancellationToken.None);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException) { }
    }

    private static string PaymentDelayReason(JsonNode? reasons)
    {
        var codes = (reasons as JsonArray)?.Select(Text).ToArray() ?? [];
        var messages = new List<string>();
        if (codes.Contains("new_recipient")) messages.Add("The waiting period for this recipient is active.");
        if (codes.Contains("daily_limit")) messages.Add("The payment exceeds the current daily limit.");
        return string.Join(" ", messages);
    }

    private void ShowPcProtectionEditor(string action, JsonObject? status=null)
    {
        bool cancelScheduled=action=="cancel_standard";
        bool switchToStandard=action=="schedule_standard"||cancelScheduled;
        bool newSwitch=action=="schedule_standard"&&!standardSwitchScheduled;
        if(switchToStandard && records.Count==0 && !paired) { ShowProtectionChoice(); return; }
        bool setup=action=="setup" || newSwitch;
        bool policies=action is "status" or "payment_policy" or "setup" || newSwitch;
        string title=action switch
        {
            "setup" => "Set up Standard protection",
            "enable_maximum" => "Switch to Maximum",
            "schedule_standard" or "enable_standard" => "Switch to Standard protection",
            "cancel_standard" => "Cancel scheduled switch?",
            "recovery_codes" => "Recovery codes",
            "status" or "payment_policy" => "Payment safeguards",
            _ => "Second factor",
        };
        var body = switchToStandard ? new StackPanel() : FormBody(title, action=="setup" ? "Use an authenticator on another device or a security key." :
            "Confirm this change with your current protection.");
        var authentication = switchToStandard ? new UniformGrid { Columns=2, Margin=new(0,0,-8,0) } : null;
        StackPanel AuthColumn()
        {
            if(authentication==null)return body;
            var column=new StackPanel { Margin=new(0,0,8,0) };
            authentication.Children.Add(column);
            return column;
        }
        if(authentication!=null)body.Children.Add(authentication);
        var password = SecretField(AuthColumn(), WizardFlowPage.PcPasswordLabel);
        if(switchToStandard){password.MinWidth=0;password.Margin=new(0);}
        AccessibleComboBox? method = null;
        if (setup || action=="add_factor")
        {
            method = new AccessibleComboBox { ItemsSource=new[]{"Authenticator app (TOTP)","Windows Hello / FIDO2 security key"}, SelectedIndex=0 };
            Field(AuthColumn(),"Second factor",method);
            if(policies)method.Margin=new(0);
            method.Loaded+=(_,_) =>
            {
                method.ApplyTemplate();
                if(method.Template.FindName("PART_Popup",method) is Popup popup)
                    popup.PopupAnimation=PopupAnimation.None;
            };
            if(switchToStandard)method.MinWidth=0;
        }
        else if(switchToStandard)authentication!.Columns=1;
        if (action=="enable_maximum" && !tpmShortEnabled)
        {
            body.Children.Add(T("First pair your Android phone and complete native TPM setup.", "Caption"));
            body.Children.Add(Compact(AsyncButton("Set up phone", async () =>
            {
                await RunSetupWizard(true);
                if (tpmShortEnabled) ShowPcProtectionEditor("enable_maximum");
            })));
        }

        if (action=="enable_maximum" && tpmShortEnabled)
            body.Children.Add(T("Confirm with your Standard second factor. After the switch, use your paired phone to approve wallet access.", "Caption"));
        const string recoveryExplanation = "Have the 24-word WalletVault recovery phrase and its original PIN ready. Enter both on your paired phone. WalletVault uses them to verify the protected factor for each wallet key before changing how it is approved.";

        Dictionary<string,TextBox> values = [];
        TextBox? wait = null;
        CheckBox? trusted = null;
        if (policies && action != "status")
        {
            var group = new UniformGrid { Columns = 3, Margin = new(0, 0, -VerticalBlockPanel.Gap, 0) };
            foreach (var (symbol,suggested) in StandardLimits)
            {
                var cell = new StackPanel { Margin=new(0,0,VerticalBlockPanel.Gap,0) };
                values[symbol] = TextField(cell, symbol + " daily limit", Text(status?["policy"]?["limits"]?[symbol]) is { Length: >0 } prior ? prior : suggested);
                values[symbol].Margin=new(0);
                values[symbol].MinWidth=0;
                group.Children.Add(cell);
            }
            body.Children.Add(group);
            trusted = new CheckBox { Content="Wait before paying a new recipient", IsChecked=status?["policy"]?["trusted_only"]?.GetValue<bool>() ?? true };
            var waitSettings = switchToStandard ? new UniformGrid { Columns=2, Margin=new(0,0,-8,0) } : null;
            if(waitSettings!=null)
            {
                trusted.Margin=new(0,4,8,0);
                trusted.VerticalAlignment=VerticalAlignment.Center;
                trusted.Content=T("Wait before paying a new recipient");
                waitSettings.Children.Add(trusted);
                body.Children.Add(waitSettings);
            }
            else { trusted.Margin=VerticalBlockPanel.Before; body.Children.Add(trusted); }
            var waitColumn=body;
            if(waitSettings!=null)
            {
                waitColumn=new StackPanel { Margin=new(0,0,8,0) };
                waitSettings.Children.Add(waitColumn);
            }
            wait=TextField(waitColumn,"Payment waiting period (hours)",((status?["policy"]?["wait_seconds"]?.GetValue<int>() ?? 86400) / 3600).ToString(CultureInfo.InvariantCulture));
            wait.IsEnabled = trusted.IsChecked == true;
            trusted.Checked += (_, _) => wait.IsEnabled = true;
            trusted.Unchecked += (_, _) => wait.IsEnabled = false;
            if(switchToStandard)wait.MinWidth=0;
        }

        bool modalExecuting=false;
        var modalResult = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<JsonObject?> Execute(string command, string parameter, JsonObject? policy)
        {
            if(switchToStandard)
            {
                if(modalExecuting)return null;
                string entered=password.Password;
                modalExecuting=true;
                closeFormDialog?.Invoke();
                await modalResult.Task;
                var modeResult=await Run(new() { ["action"]="configure_pc_protection",["_usb_transport"]=true,
                    ["operation"]=command,["method"]=parameter,["policy"]=policy,["password"]=entered },
                    notifyFailure:false);
                var failure = lastOperationFailure;
                bool cancelled = lastOperationCancelled;
                await RefreshRecords();
                if (sftpLocked) return null;
                LeaveSecurityWizard();
                if(modeResult==null && !cancelled)
                    await ShowErrorPrompt("Protection action failed", failure??"The action could not be completed.");
                return modeResult;
            }
            var result=await Run(new() { ["action"]="configure_pc_protection",["_usb_transport"]=command is "schedule_standard" or "enable_standard",
                ["operation"]=command,["method"]=parameter,["policy"]=policy,["password"]=password.Password }, [password], notifyFailure:false);
            if (result==null && !lastOperationCancelled)
                await ShowErrorPrompt("Protection action failed", lastOperationFailure??"The action could not be completed.",password);
            return result;
        }

        string Selection() => method?.SelectedIndex==1 ? "fido2" : "totp";
        JsonObject? Policy()
        {
            if (wait==null) return null;
            int hours = 0;
            if (trusted!.IsChecked == true && (!int.TryParse(wait.Text,NumberStyles.None,CultureInfo.InvariantCulture,out hours) || hours is <0 or >168))
                throw new InvalidOperationException("Enter a waiting period from 0 to 168 hours.");
            var limits = new JsonObject();
            foreach (var (symbol, input) in values)
            {
                string amount=input.Text.Trim();
                if (amount.Length==0) continue;
                string[] parts=amount.Split('.');
                if (parts.Length>2 || parts.Any(part=>part.Length==0 || part.Any(c=>!char.IsAsciiDigit(c)))
                    || (parts.Length==2 && parts[1].Length>18)
                    || !decimal.TryParse(amount,NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out var parsed)
                    || parsed<=0 || parsed>340282366920938463463m)
                    throw new InvalidOperationException("Enter a positive amount for " + symbol + " with up to 18 decimal places, or leave the limit blank.");
                limits[symbol]=amount;
            }
            return new JsonObject { ["limits"]=limits, ["trusted_only"]=trusted!.IsChecked==true,
                ["wait_seconds"]=hours*3600 };
        }

        Button Done(string label, string command, bool primary=false, string? id=null)
        {
            var button=Compact(AsyncButton(label,async()=>
            {
                JsonObject? policy;
                try { policy=command is "setup" or "schedule_standard" or "payment_policy" ? Policy() : null; }
                catch (InvalidOperationException failure) { await ShowErrorPrompt("Check the daily limits",failure.Message); return; }
                var result=await Execute(command,id??Selection(),policy);
                if (result==null) return;
                if(switchToStandard)
                {
                    if (result["pending"]?.GetValue<bool>()==true)
                    {
                        string when=StandardSwitchDeadline();
                        await ShowErrorPrompt(result["created"]?.GetValue<bool>()==true?"Change scheduled":"Switch is still scheduled",
                            $"{when}. Maximum protection stays active until you complete the switch.",kind:PromptKind.Information);
                    }
                    else if(command!="cancel_standard")
                    {
                        await ShowErrorPrompt("Protection updated","WalletVault now uses Standard protection.",success:true);
                    }
                    else await ShowErrorPrompt("Switch cancelled", "Maximum protection remains active.", kind: PromptKind.Information);
                    return;
                }
                await RefreshRecords();
                if (command=="status")
                {
                    ShowPcProtectionEditor("payment_policy",result["payments"] as JsonObject);
                    return;
                }
                if (command=="scheduled_standard_status")
                {
                    if (result["scheduled"]?.GetValue<bool>() != true)
                        await ShowErrorPrompt("No mode change scheduled","There is no scheduled switch to Standard.",kind:PromptKind.Information);
                    else
                        await ShowErrorPrompt("Scheduled mode change","The switch can be completed after "
                            +FormatProtectionTime(result["ready_at"]!.GetValue<long>())+".",kind:PromptKind.Information);
                    return;
                }
                if (command=="inspect_factors") { ShowPcProtectionEditor("add_factor",result); return; }
                if (result["pending"]?.GetValue<bool>()==true)
                {
                    string when = FormatProtectionTime(result["ready_at"]!.GetValue<long>());
                    await ShowErrorPrompt("Change scheduled", command=="payment_policy"
                        ? $"This change takes effect after {when}. Your current safeguards remain active until then."
                        : $"You can complete the change after {when}. Your current protection stays active until then.",kind:PromptKind.Information);
                    return;
                }
                Navigate("phone");
                await ShowErrorPrompt("Protection updated","WalletVault saved your protection settings.",success:true);
            },primary));
            var update = WizardFlowPage.BindPcPasswordConfirmation(password,button,
                command=="enable_standard" ? () => StandardSwitchReady : null);
            if(command=="enable_standard")
            {
                var timer=new System.Windows.Threading.DispatcherTimer{Interval=TimeSpan.FromSeconds(1)};
                void RefreshAvailability()
                {
                    button.Visibility=StandardSwitchReady?Visibility.Visible:Visibility.Collapsed;
                    update();
                }
                timer.Tick+=(_,_)=>RefreshAvailability();
                button.Loaded+=(_,_)=>{RefreshAvailability();timer.Start();};
                RefreshAvailability();
                button.Unloaded+=(_,_)=>timer.Stop();
            }
            return button;
        }

        if (action=="payment_policy")
        {
            var network=NetworkSelector();
            Field(body,"Trusted recipient network",network);
            var address=TextField(body,"Full recipient address");
            var trust=Compact(AsyncButton("Start recipient waiting period",async()=>
            {
                if (network.SelectedValue is not string chain || address.Text.Trim().Length==0)
                { await ShowErrorPrompt("Choose the recipient","Enter the full address and choose its network.",address); return; }
                var result=await Execute("trust_recipient",chain+":"+address.Text.Trim(),null);
                if (result?["ready_at"] is JsonValue ready)
                    await ShowErrorPrompt("Recipient scheduled","The recipient can be used after "+FormatProtectionTime(ready.GetValue<long>())+".",kind:PromptKind.Information);
            }));
            WizardFlowPage.BindPcPasswordConfirmation(password,trust);
            body.Children.Add(trust);
        }

        if (status?["payments"] is JsonArray pending)
        {
            foreach (var item in pending.OfType<JsonObject>())
            {
                body.Children.Add(T($"{Text(item["amount"])} {Text(item["symbol"])} · {Text(item["recipient"])}", "Caption"));
                body.Children.Add(T("Available after "+FormatProtectionTime(item["ready"]!.GetValue<long>()),"Caption"));
                string reason=PaymentDelayReason(item["reasons"]);
                if (reason.Length>0) body.Children.Add(T(reason,"Caption"));
                body.Children.Add(Done("Cancel delayed payment","cancel_payment",id:Text(item["id"])));
            }
        }
        if(switchToStandard)
        {
            var actions=new DockPanel { LastChildFill=false, Margin=new(0,8,0,0) };
            var primary=cancelScheduled ? Done("Cancel scheduled switch","cancel_standard",true) :
                standardSwitchScheduled ? Done("Complete switch","enable_standard",true) :
                Done(maximumDelayDays>0?"Schedule switch":"Switch to Standard","schedule_standard",true);
            primary.SetResourceReference(StyleProperty,"FormDialogPrimary");
            primary.Margin=new Thickness(0);

            DockPanel.SetDock(primary,Dock.Right);
            actions.Children.Add(primary);
            if(standardSwitchScheduled)
            {
                var close=Compact(ActionButton(cancelScheduled?"Keep scheduled":"Close",()=>closeFormDialog?.Invoke()));
                close.Margin=new(0,0,8,0);
                DockPanel.SetDock(close,Dock.Right);
                actions.Children.Add(close);
            }
            body.Children.Add(actions);
            _=OpenStandardDialog();
            return;
        }
        if (action != "enable_maximum" || tpmShortEnabled)
            body.Children.Add(Done(action=="status"?"Open safeguards":action=="schedule_standard"?"Schedule switch":"Continue",action,true));
        if (action=="add_factor")
        {
            body.Children.Add(Done("View enrolled factors","inspect_factors"));
            if (status != null)
            {
                body.Children.Add(T($"Authenticator app  {(status["has_totp"]?.GetValue<bool>() == true ? "Set" : "Off")} · Security keys  {status["security_keys"]} · Recovery codes  {status["remaining_recovery_codes"]}","Caption"));
                if (status["disable_totp_at"] is JsonValue disable)
                {
                    body.Children.Add(T("Authenticator removal scheduled for "+FormatProtectionTime(disable.GetValue<long>()),"Caption"));
                    ActionRow(body,Done("Remove authenticator","remove_totp"),Done("Cancel removal","cancel_remove_totp"));
                }
                else if (status["has_totp"]?.GetValue<bool>() == true && status["security_keys"]?.GetValue<int>() > 0)
                    body.Children.Add(Done("Schedule authenticator removal","schedule_remove_totp"));
            }
        }
        if (action=="payment_policy" && status?["policy_at"] is JsonValue pendingAt)
        {
            body.Children.Add(T("Policy change scheduled for "+FormatProtectionTime(pendingAt.GetValue<long>()),"Caption"));
            body.Children.Add(Done("Cancel policy change","cancel_payment",id:"policy"));
        }
        FrameForm(body,LeaveSecurityWizard,new WizardStep(title,"Use your current WalletVault protection."));

        async Task OpenStandardDialog()
        {
            var deadlineText=T("", "Caption");
            var timer=new System.Windows.Threading.DispatcherTimer{Interval=TimeSpan.FromSeconds(1)};
            if(standardSwitchScheduled)
            {
                deadlineText.Text=StandardSwitchDeadline();
                body.Children.Insert(0,deadlineText);
                timer.Tick+=(_,_)=>deadlineText.Text=StandardSwitchDeadline();
                timer.Start();
            }
            try
            {
                await ShowFormDialog(FormDialogCard(title,cancelScheduled
                    ? "Use your PC password to cancel. Maximum protection will remain active."
                    : maximumDelayDays>0&&!standardSwitchScheduled
                        ? $"Maximum remains active during the configured {maximumDelayDays}-day delay. {recoveryExplanation}"
                        : recoveryExplanation,
                    body,()=>closeFormDialog?.Invoke()),password);
            }
            finally { timer.Stop(); password.Clear(); secrets.Remove(password); modalResult.TrySetResult(); }
        }
    }

    private async Task<string> PromptPcProtection(JsonObject request)
    {
        string field=Text(request["field"]);
        string purpose=Text(request["purpose"]);
        var owner=operation ?? throw new InvalidOperationException("The protection session is closed.");
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(owner.Token);
        long duration=Math.Clamp(request["remaining_ms"]?.GetValue<long>() ?? 600000,1,600000);
        limit.CancelAfter(TimeSpan.FromMilliseconds(duration));
        using var cancellation=limit.Token.Register(() => Dispatcher.BeginInvoke(() => dismissErrorPrompt?.Invoke()));
        limit.Token.ThrowIfCancellationRequested();

        if (field=="pc_fido_registration")
        {
            JsonObject? result=await PcWebAuthn.InvokeAsync(new WindowInteropHelper(this).Handle, request, true, limit.Token);
            return (result??throw new OperationCanceledException()).ToJsonString();
        }
        if (field=="pc_recovery_codes")
        {
            string codes=string.Join("\n",request["codes"]!.AsArray().Select(Text));
            var display=new TextBox { Text=codes, IsReadOnly=true, FontFamily=new System.Windows.Media.FontFamily("Consolas"),
                MaxHeight=230, VerticalScrollBarVisibility=ScrollBarVisibility.Auto, HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled };
            try
            {
                if (!await ShowModalPrompt("Save your recovery codes","Store these ten single-use codes separately. They are shown during this setup.",null,
                    false,true,"I saved the codes",PromptKind.Information,display)) throw new OperationCanceledException();
                return JsonSerializer.Serialize(new { saved=true });
            }
            finally { display.Clear(); request.Remove("codes"); }
        }
        if (field=="pc_restore_method")
        {
            var choice=new AccessibleComboBox { ItemsSource=new[]{"Authenticator app (TOTP)","Windows Hello / FIDO2 security key"},SelectedIndex=0 };
            if (!await ShowModalPrompt("Set up new protection","Choose a factor for the restored profile.",choice,false,true,"Continue",PromptKind.Information,choice))
                throw new OperationCanceledException();
            return JsonSerializer.Serialize(new { method=choice.SelectedIndex==0?"totp":"fido2" });
        }
        if (field=="pc_factor" && paymentWizard is {} wizard && purpose=="sign")
        {
            wizard.MoveTo(4,"Second factor required");
        }
        var panel=new StackPanel();
        var input=new PasswordBox { MaxLength=96 };
        var message=purpose=="audit_backup" ? "Enter a recovery code from this backup. The test leaves the code and your profile unchanged." : purpose=="sign"&&request["summary"] is JsonObject summary
            ? $"{Text(summary["amount"])} {Text(summary["symbol"])}\nRecipient\n{Text(summary["recipient"])}\nFee  {Text(summary["fee"])} {Text(summary["fee_symbol"])}"+BitcoinChangeDetails(summary)
            : "Confirm approval before unlocking the requested WalletVault operation.";
        bool retry=request["retry"]?.GetValue<bool>()==true;
        var factors=new List<string>();
        AccessibleComboBox? type=null;
        if (field=="pc_totp_enrollment")
        {
            message="Scan this QR with an authenticator on another device, or enter the setup key there. Then enter its six-digit code.";
            var qr = new PixelQrImage
            {
                Source = QrImage(Text(request["uri"])),
                // Include the four-module quiet zone in the spacing around the code.
                Width = 184, Height = 184, Margin = new Thickness(0, -18, 0, -6),
                HorizontalAlignment = HorizontalAlignment.Center,
                SnapsToDevicePixels = true, UseLayoutRounding = true
            };
            RenderOptions.SetBitmapScalingMode(qr, BitmapScalingMode.NearestNeighbor);
            AutomationProperties.SetName(qr, "Authenticator setup QR code");
            panel.Children.Add(qr);
            var manual=new TextBox { Text=Text(request["manual"]),IsReadOnly=true,TextWrapping=TextWrapping.Wrap,Margin=new(0,6,0,0) };
            AutomationProperties.SetName(manual,"Authenticator setup key");
            panel.Children.Add(manual);
        }
        if (field=="pc_factor")
        {
            if (request["totp"]?.GetValue<bool>()==true) factors.Add("Authenticator code");
            if (request["credential_ids"]!.AsArray().Count>0) factors.Add("Windows Hello / security key");
            if (request["recovery"]?.GetValue<bool>()==true) factors.Add("Recovery code");
            if (factors.Count==1 && factors[0]=="Windows Hello / security key" && purpose!="sign")
            {
                var assertion=await PcWebAuthn.InvokeAsync(new WindowInteropHelper(this).Handle,request,false,limit.Token);
                return new JsonObject { ["factor"]="security_key",["assertion"]=assertion??throw new OperationCanceledException() }.ToJsonString();
            }
            type=new AccessibleComboBox { ItemsSource=factors,SelectedIndex=0 };
            Field(panel,"Approval method",type);
            type.SelectionChanged += (_,_) =>
            {
                input.Clear();
                FieldVisible(panel,input,(string?)type.SelectedItem!="Windows Hello / security key");
            };
        }
        if (retry) message = (field == "pc_totp_enrollment"
            ? "The code did not match. Enter the current six-digit code and try again."
            : "The code or security key was not accepted. Use a fresh code or your registered key.") + "\n\n" + message;
        Field(panel,field=="pc_backup_recovery"?"Recovery code":"Code",input);
        if ((string?)type?.SelectedItem=="Windows Hello / security key") FieldVisible(panel,input,false);
        try
        {
            if (!await ShowModalPrompt(field=="pc_totp_enrollment"?"Set up authenticator":
                        purpose=="sign"?"Approve this payment":"Confirm Standard protection",message,
                    input.Visibility==Visibility.Visible?input:type,false,true,"Confirm",retry?PromptKind.Warning:PromptKind.Information,panel,
                    () => (string?)type?.SelectedItem=="Windows Hello / security key" || input.Password.Length>0))
                throw new OperationCanceledException();
            limit.Token.ThrowIfCancellationRequested();
            if ((string?)type?.SelectedItem=="Windows Hello / security key")
            {
                var assertion=await PcWebAuthn.InvokeAsync(new WindowInteropHelper(this).Handle,request,false,limit.Token);
                return new JsonObject { ["factor"]="security_key",["assertion"]=assertion??throw new OperationCanceledException() }.ToJsonString();
            }
            return field=="pc_factor"
                ? JsonSerializer.Serialize(new {factor=(string?)type?.SelectedItem=="Recovery code"?"recovery":"totp",code=input.Password})
                : JsonSerializer.Serialize(new { code=input.Password });
        }
        finally
        {
            input.Clear();
            if (field=="pc_totp_enrollment")
            {
                foreach (var image in panel.Children.OfType<Image>()) image.Source=null;
                foreach (var entry in panel.Children.OfType<TextBox>()) entry.Clear();
                request.Remove("uri");request.Remove("manual");
            }
        }
    }
}
