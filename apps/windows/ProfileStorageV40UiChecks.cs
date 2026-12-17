using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;
using System.Windows.Threading;

namespace WalletVault;

public partial class MainWindow
{
    private static void CheckStorageChoice(RadioButton choice, RadioButton other)
    {
        choice.Focus();
        void Space(RoutedEvent keyEvent) => choice.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,
            PresentationSource.FromVisual(choice)!, 0, Key.Space) { RoutedEvent = keyEvent });
        for (int i = 0; i < 2; i++)
        {
            Space(Keyboard.KeyDownEvent);
            Space(Keyboard.KeyUpEvent);
            if (choice.IsChecked != true || other.IsChecked != false || choice.FocusVisualStyle != null ||
                Descendants(choice).OfType<System.Windows.Shapes.Ellipse>().Any())
                throw new InvalidOperationException("Storage selection changed or the internal marker reappeared.");
        }
    }

    private async Task CheckSecurityV40(Action<string> capture)
    {
        bool oldMode=standardProtection,oldScheduled=standardSwitchScheduled,oldDark=FluentTheme.Dark;
        long oldReady=standardSwitchReady;
        var oldProviders=new Dictionary<string,ProviderConnection>(providers);
        var oldReads=publicReadStatus.ToArray();
        async Task Layout()=>await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ContextIdle);
        TControl InDialog<TControl>(string name) where TControl:FrameworkElement=>
            Descendants(FormDialogHost).OfType<TControl>().Single(c=>AutomationProperties.GetName(c)==name);
        var destinationRoot=Path.Combine(fixtureRoot!,$"move-destination-{Guid.NewGuid():N}");
        try
        {
            var preferred=Path.Combine(destinationRoot,"data");
            Directory.CreateDirectory(preferred);
            string preserved=Path.Combine(preferred,"fixture-note.txt");
            File.WriteAllText(preserved,"Keep the previous copy.");
            File.WriteAllText(preferred+"-2","Occupied by a file.");
            if(ProfileStorageTransfer.SuggestLocalDestination(preferred,null)!=preferred+"-3" ||
                ProfileStorageTransfer.SuggestLocalDestination(preferred,preferred)!=preferred ||
                File.ReadAllText(preserved)!="Keep the previous copy.")
                throw new InvalidOperationException("The default move destination would overwrite previous data.");
        }
        finally { if(Directory.Exists(destinationRoot))Directory.Delete(destinationRoot,true); }
        try
        {
            foreach(bool dark in new[]{false,true})
            {
                string theme=dark?"dark":"light";
                FluentTheme.Apply(this,dark,false);
                foreach(bool standard in new[]{false,true})
                {
                    standardProtection=standard;
                    Navigate("phone");await navigationTask;await Layout();
                    RefreshActivityStrip();await Layout();
                    var cards=Descendants(ContentHost).OfType<Border>().ToArray();
                    var mode=cards.Single(c=>AutomationProperties.GetName(c)=="Protection mode summary");
                    var phone=cards.Single(c=>AutomationProperties.GetName(c)=="Phone summary");
                    var modeTop=mode.TranslatePoint(new Point(),ContentHost).Y;
                    if(modeTop>=phone.TranslatePoint(new Point(),ContentHost).Y || phone.IsEnabled==standard
                        || priorityStrip.Children.Contains(statusButtons["phone"])==standard)
                        throw new InvalidOperationException("The Security mode or phone states are incorrect.");
                    if(Descendants(ContentHost).OfType<Button>().Count(b=>b.Content is TextBlock { Text: AssetIcons.SettingsCog, FontSize: 16 })!=(standard?8:6) ||
                        !Descendants(NavSettings).OfType<TextBlock>().Any(t=>t.Text==AssetIcons.SettingsCog))
                        throw new InvalidOperationException("The Security or Settings controls do not use the Fluent Settings cog.");
                    capture($"v40-security-{(standard?"standard":"maximum")}-{theme}");
                }
                standardProtection=false;standardSwitchScheduled=false;
                Navigate("phone");await navigationTask;ShowPcProtectionEditor("schedule_standard");await Layout();
                if(!FormDialogOverlay.IsVisible||Math.Abs(((FrameworkElement)FormDialogHost.Content).ActualWidth-(double)FindResource("DialogWidth"))>1
                    || InDialog<Button>("Switch to Standard").IsEnabled || Descendants(FormDialogHost).OfType<WizardFlowPage>().Any())
                    throw new InvalidOperationException("The Standard conversion dialog does not have the standard width and single password-gated action.");
                capture($"v40-standard-{theme}");
                var field=Descendants(FormDialogHost).OfType<PasswordBox>().Single();
                var escape=new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(field)!,0,Key.Escape)
                    {RoutedEvent=Keyboard.PreviewKeyDownEvent};
                field.RaiseEvent(escape);
                await Layout();
                if(FormDialogOverlay.IsVisible)
                    throw new InvalidOperationException("Escape did not close the Standard protection dialog.");
                standardSwitchScheduled=true;
                standardSwitchReady=DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds();
                ShowPcProtectionEditor("cancel_standard");await Layout();
                if(Descendants(FormDialogHost).OfType<Button>().Any(b=>AutomationProperties.GetName(b)=="Complete switch") ||
                    InDialog<Button>("Cancel scheduled switch").IsEnabled || !InDialog<Button>("Keep scheduled").IsEnabled)
                    throw new InvalidOperationException("The switch cancellation dialog mixes completing and cancelling the schedule.");
                capture($"v49-cancel-schedule-{theme}");
                closeFormDialog!.Invoke();await Layout();
                ShowPcProtectionEditor("schedule_standard");await Layout();
                if(InDialog<Button>("Complete switch").IsVisible||Descendants(FormDialogHost).OfType<ComboBox>().Any())
                    throw new InvalidOperationException("The scheduled switch shows stale enrollment inputs or permits completing too early.");
                standardSwitchReady=DateTimeOffset.UtcNow.AddSeconds(-1).ToUnixTimeSeconds();
                await Task.Delay(TimeSpan.FromMilliseconds(1250));await Layout();
                if(!InDialog<Button>("Complete switch").IsVisible||InDialog<Button>("Complete switch").IsEnabled)
                    throw new InvalidOperationException("A ready switch requires a PC password before completing.");
                capture($"v49-ready-to-switch-{theme}");
                closeFormDialog!.Invoke();await Layout();
                standardSwitchScheduled=false;
                var storage=ShowProfileStorageDialog();await Layout();
                var pcChoice=InDialog<RadioButton>("This PC (Local)");
                var sftpChoice=InDialog<RadioButton>("SFTP server");
                var descriptions=new[]{(pcChoice,"Encrypted profile in a folder on this PC."),(sftpChoice,"Encrypted profile on your own server.")};
                foreach(var (choice,description) in descriptions)
                {
                    var caption=Descendants(choice).OfType<TextBlock>().Single(t=>t.Text==description);
                    if(caption.ActualHeight>caption.FontSize*1.6 || choice.ActualHeight>56)
                        throw new InvalidOperationException($"Storage choice {description} measured {caption.ActualWidth} × {caption.ActualHeight} at font {caption.FontSize}, card {choice.ActualHeight}.");
                }
                if(Math.Abs(pcChoice.ActualHeight-sftpChoice.ActualHeight)>.5)
                    throw new InvalidOperationException("The profile storage choices have different heights.");
                CheckStorageChoice(sftpChoice,pcChoice);await Layout();
                if(!InDialog<Button>("Move profile to SFTP").IsVisible||!InDialog<TextBox>("Host").IsVisible)
                    throw new InvalidOperationException("Profile storage did not reveal its server form.");
                var auth=Descendants(FormDialogHost).OfType<RadioButton>().Where(b=>b.GroupName=="ProfileStorageAuthentication").ToArray();
                double fieldHeight=InDialog<TextBox>("Host").ActualHeight;
                if(auth.Length!=2||Math.Abs(auth[0].ActualHeight-fieldHeight)>3)
                    throw new InvalidOperationException("The SFTP authentication segments and input fields have different heights.");
                capture($"v40-storage-sftp-{theme}");
                CheckStorageChoice(pcChoice,sftpChoice);await Layout();
                if(!InDialog<TextBox>("Folder on this PC").IsVisible||InDialog<TextBox>("Folder on this PC").IsReadOnly||InDialog<TextBox>("Host").IsVisible)
                    throw new InvalidOperationException("Profile storage did not return to its PC form.");
                capture($"v40-storage-local-{theme}");
                closeFormDialog!.Invoke();await storage;
                var lockSettings=EditApplicationLock();await Layout();
                if(!FormDialogOverlay.IsVisible || Descendants(FormDialogHost).OfType<WizardFlowPage>().Any()
                    || InDialog<Button>("Save").IsEnabled || !InDialog<Button>("Lock now").IsEnabled)
                    throw new InvalidOperationException("Application lock did not use the standard password-gated modal.");
                capture($"v42-application-lock-{theme}");
                closeFormDialog!.Invoke();await lockSettings;
                var hub=activityHub!;
                var payment=hub.Start("transaction_received");
                hub.Finish(payment,ActivityOutcome.Completed);
                hub.LogCode("SFTP_HOST_INVALID","sftp");
                ShowActivityPanel("Activity");
                var panel=activityPanel!;
                ActivityPaneHost.Width=420;
                await Layout();
                panel.FocusOperation(payment);
                await Layout();
                var open=Descendants(panel).OfType<Button>().First(button=>button.IsVisible && Equals(button.Content,"Open Transactions"));
                var actions=(Panel)open.Parent;
                var copy=actions.Children.OfType<Button>().Single(button=>AutomationProperties.GetName(button)=="Copy redacted activity details");
                if(Math.Abs(open.TranslatePoint(new Point(),panel).Y-copy.TranslatePoint(new Point(),panel).Y)>1 ||
                    open.Style!=copy.Style)
                    throw new InvalidOperationException("Activity actions do not share one row and role style.");
                capture($"v44-activity-{theme}");
                ShowActivityPanel("Log");
                await Layout();
                capture($"v44-log-narrow-{theme}");
                ActivityPaneHost.Width=700;
                await Layout();
                capture($"v44-log-wide-{theme}");
                CloseActivityPanel();
                hub.Items.Remove(hub.Items.Single(item=>item.Id==payment));
            }
            publicReadStatus["solana"]=(2586,DateTimeOffset.UtcNow,true);
            providers["base"]=new(){ProviderId="publicnode"};
            publicReadStatus.Remove("base");
            UpdateStatusSnapshots();
            if(Segment("sol-rpc").Severity!=StatusSeverity.Warning||!Segment("sol-rpc").Detail.Contains("1.5 s")
                ||!Segment("other-rpc").Detail.Contains("no public read this session"))
                throw new InvalidOperationException("RPC status omitted the slow or unchecked explanation.");
            await CheckStorageMoveResult(capture);
            TestStorageTransferFiles();
        }
        finally
        {
            closeFormDialog?.Invoke();
            await Layout();
            standardProtection=oldMode;standardSwitchScheduled=oldScheduled;standardSwitchReady=oldReady;
            providers=oldProviders;publicReadStatus.Clear();foreach(var read in oldReads)publicReadStatus.Add(read.Key,read.Value);
            FluentTheme.Apply(this,oldDark,false);Navigate("wallets");
        }
    }

    private async Task CheckStorageMoveResult(Action<string> capture)
    {
        foreach(bool toSftp in new[]{false,true})
        {
            string location=toSftp?"example.test:22/profile/test":@"C:\WalletVault\QA\data";
            string? previous=toSftp?null:location+"-before-sftp";
            var placeholder=FormDialogCard("Moving profile…","",new StackPanel(),()=>{});
            var dialog=ShowFormDialog(placeholder);
            ShowStorageMoveResult(toSftp,location,7,previous,null);
            await RefreshRecords(preserveFormDialog:true);
            await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ContextIdle);
            var expected=toSftp?"Profile moved to SFTP":"Profile moved to this PC";
            if(!FormDialogOverlay.IsVisible||AutomationProperties.GetName((Border)FormDialogHost.Content)!=expected||
                !Descendants(FormDialogHost).OfType<TextBlock>().Any(text=>text.Text==location))
                throw new InvalidOperationException("The move result disappeared while refreshing the active profile.");
            capture(toSftp?"p192-move-result-sftp":"p192-move-result-local");
            Descendants(FormDialogHost).OfType<Button>().Single(b=>AutomationProperties.GetName(b)=="OK")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await dialog;
            if(FormDialogOverlay.IsVisible)throw new InvalidOperationException("The move result did not close on OK.");
        }
    }

    private void TestStorageTransferFiles()
    {
        string root=Path.Combine(fixtureRoot!,"v40-source"),destination=Path.Combine(fixtureRoot!,"v40-destination");
        Directory.CreateDirectory(root);
        byte[] credential=System.Text.Encoding.UTF8.GetBytes("""{"id":"fixture-pc"}""");
        File.WriteAllBytes(Path.Combine(root,"vault.credential"),credential);
        Directory.CreateDirectory(Path.Combine(root,"vaults"));
        File.WriteAllBytes(Path.Combine(root,"vaults","fixture.wvlt"),[1,2,3,4]);
        File.WriteAllBytes(Path.Combine(root,"pc-protection.json"),[7,8,9]);
        File.WriteAllBytes(Path.Combine(root,"independent.wvbackup"),[99]);
        byte[] captured=ProfileStorageTransfer.Capture(root,[],true,13,CancellationToken.None);
        try
        {
            var snapshot=JsonNode.Parse(captured)!.AsObject();
            if(snapshot["files"]!["independent.wvbackup"]!=null||snapshot["files"]!["pc-protection.json"]==null)
                throw new InvalidOperationException("The profile snapshot did not separate the app and independent archive.");
            string staged=ProfileStorageTransfer.PrepareLocalSnapshot(snapshot,destination,CancellationToken.None);
            ProfileStorageTransfer.PublishLocalSnapshot(staged,destination);
            if(!File.ReadAllBytes(Path.Combine(destination,"vault.credential")).SequenceEqual(credential)
                ||!File.ReadAllBytes(Path.Combine(destination,"vaults","fixture.wvlt")).SequenceEqual(new byte[]{1,2,3,4})
                ||!File.Exists(Path.Combine(destination,"app-lock.dpapi")))
                throw new InvalidOperationException("The local copy changed profile data or lost its lock setting.");
            try { ProfileStorageTransfer.PrepareLocalSnapshot(snapshot,destination,CancellationToken.None);throw new InvalidOperationException("A populated target was accepted."); }
            catch(IOException) { }
            string retained=ProfileStorageTransfer.RecognizeRetainedCopy(snapshot,destination)!;
            staged=ProfileStorageTransfer.PrepareLocalSnapshot(snapshot,destination,CancellationToken.None,keepPrevious:true);
            ProfileStorageTransfer.PublishLocalSnapshot(staged,destination,retained,snapshot);
            if(!File.Exists(Path.Combine(retained,"vault.credential"))||!File.Exists(Path.Combine(destination,"vault.credential")))
                throw new InvalidOperationException("The default profile move did not retain the old copy.");
            string vault=Path.Combine(destination,"vaults","fixture.wvlt");
            File.WriteAllBytes(vault,[5,6]);
            if(ProfileStorageTransfer.RecognizeRetainedCopy(snapshot,destination)!=retained)
                throw new InvalidOperationException("A repeated move did not reuse the previous profile slot.");
            staged=ProfileStorageTransfer.PrepareLocalSnapshot(snapshot,destination,CancellationToken.None,keepPrevious:true);
            try
            {
                ProfileStorageTransfer.PublishLocalSnapshot(staged,destination,retained,snapshot,()=>throw new IOException("Synthetic activation failure."));
                throw new InvalidOperationException("A failed activation was not rolled back.");
            }
            catch(IOException error)when(error.Message=="Synthetic activation failure.") { }
            if(!File.ReadAllBytes(vault).SequenceEqual(new byte[]{5,6})||
                !File.ReadAllBytes(Path.Combine(retained,"vaults","fixture.wvlt")).SequenceEqual(new byte[]{1,2,3,4}))
                throw new InvalidOperationException("A failed move changed an existing profile or its previous copy.");
            if(ProfileStorageTransfer.PublishLocalSnapshot(staged,destination,retained,snapshot)!=null||
                !File.ReadAllBytes(Path.Combine(retained,"vaults","fixture.wvlt")).SequenceEqual(new byte[]{5,6})||
                Directory.GetDirectories(Path.GetDirectoryName(destination)!,"v40-destination-before-sftp*").Length!=1)
                throw new InvalidOperationException("Repeated moves accumulated previous copies or retained the wrong data.");
            File.WriteAllText(Path.Combine(retained,"independent.wvbackup"),"synthetic archive");
            if(ProfileStorageTransfer.RecognizeRetainedCopy(snapshot,destination)!=retained ||
                !ProfileStorageTransfer.PreviousHasOtherFiles(retained))
                throw new InvalidOperationException("The same-profile previous copy was not recognized.");
            staged=ProfileStorageTransfer.PrepareLocalSnapshot(snapshot,destination,CancellationToken.None,keepPrevious:true);
            string preserved=ProfileStorageTransfer.PublishLocalSnapshot(staged,destination,retained,snapshot)
                ??throw new InvalidOperationException("The previous folder containing a separate archive was not retained.");
            if(File.ReadAllText(Path.Combine(preserved,"independent.wvbackup"))!="synthetic archive")
                throw new InvalidOperationException("The independent archive changed during rotation.");
            snapshot["files"]!["../outside.json"]="AA==";
            try { ProfileStorageTransfer.PrepareLocalSnapshot(snapshot,destination+"-bad",CancellationToken.None);throw new InvalidOperationException("An unsafe path was accepted."); }
            catch(InvalidDataException) { }
        }
        finally {CryptographicOperations.ZeroMemory(captured);}
    }
}
