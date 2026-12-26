using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
namespace WalletVault;

public partial class MainWindow
{
    private void ShowBackups()
    {
        var body = FormBody("Backups", "One encrypted backup for the entire WalletVault profile.");
        BackButton.Visibility = Visibility.Collapsed;
        body.MaxWidth = 880;
        var information=new StackPanel();
        information.Children.Add(T(standardProtection ? "Restore a Standard backup on a new Windows TPM PC using the backup password and a recovery code. You will set up a new second factor and receive new recovery codes." : "Full recovery on a new PC requires ALL THREE: the PC password, the 24-word WalletVault recovery phrase, and the original WalletVault PIN for that phrase. TPM-protected backups use encrypted USB request and response files for full recovery; the daily 12-character code cannot carry all recovery keys. All wallet records are restored and the phone is paired automatically. Keep the recovery phrase separately from your backup."));
        var contents=T("The backup includes the common vault credential, all encrypted wallet keys, transaction history, operation audit log, Monero view state, provider settings, address book and appearance. All records use the same PC password. Machine identity and pairing are renewed during restore. A structural check does not verify the password or decryption.");contents.Margin=new Thickness(0,12,0,0);information.Children.Add(contents);
        var health=T(BackupHealth().Detail);health.Margin=new Thickness(0,12,0,0);information.Children.Add(health);
        var informationCard=Card(information);System.Windows.Automation.AutomationProperties.SetName(informationCard,"Backup information");body.Children.Add(informationCard);
        NaturalActionRow(body,ActionButton("Create full backup",CreatePortableBackup),
            AsyncButton("Restore full backup",RestoreBackup),
            ActionButton("Restore full backup from SFTP",RestorePortableBackupFromServer),
            AsyncButton("Check backup structure",CheckBackup));
    }

    private Border AuthorizationChoice(bool heading = true)
    {
        var box = new StackPanel();
        if (heading) box.Children.Add(T("Phone connection method", "Subtitle"));
        var choice = new AccessibleComboBox { ItemsSource = new[] { "QR + typed response — no USB cable", "USB request + USB response — recommended" }, SelectedIndex = FluentTheme.UseUsbFiles ? 1 : 0, Margin = new Thickness(0, 12, 0, 12) };
        var details = T("");
        void Describe()
        {
            details.Text = choice.SelectedIndex == 1
            ? "On Android press Start USB setup; first setup grants access only to local Download/WalletVault. Connect USB in MTP File transfer mode, then select the connected phone/USB storage in the Windows authorization page. Requests and encrypted responses move automatically; the phone still asks for WalletVault PIN and separate Android screen-lock approval. First pairing or new-device recovery needs one code comparison; later paired replies verify automatically. Manual file transfer remains a fallback. No code typing or camera is required. A fresh X25519 + ML-KEM-768 hybrid key protects each return file, bound to this request and its ten-minute session. This reduces future quantum-decryption risk; no software can promise immunity to every future attack. After the one-time TPM setup, supported records can use this encrypted USB exchange for daily approval, including PC password changes. A compromised OS can still capture live secrets. TPM 2.0 storage algorithms and blockchain signatures are not made post-quantum by this transport."
            : "Windows displays QR; the offline phone scans every part and returns the complete code to type here. New pairing uses 35 groups of four symbols instead of 48, preserving the full 256-bit channel secret, one required public recipient and authentication tag. Pairing still has a second QR confirmation. With TPM approvals enabled, new records use only three groups of four characters for daily approval. Enable it once using USB. Older compatibility records retain their original response format. Full recovery may require USB. The response must stay private. Existing Noise/PSK protection applies; this mode does not use the USB return file's hybrid KEM. Both methods keep the same common PC password, phone-only PIN and real second encryption layer.";
        }
        choice.SelectionChanged += async (_, _) => await RunUiAction(async () => { FluentTheme.SetFileTransport(choice.SelectedIndex == 1,core.Remote is null);await SaveRemoteAppearance();Describe(); });
        Describe();
        box.Children.Add(choice);
        box.Children.Add(T("USB is used for setup and recovery. Prepared wallets use one QR and 12 response characters for daily approval."));
        var technical = new StackPanel();
        technical.Children.Add(details);
        technical.Children.Add(T("Development build; not independently audited. USB files contain session-bound encrypted responses, never reusable financial private keys.", "Caption"));
        box.Children.Add(new Expander { Header = "Security details", Content = technical });
        return Card(box);
    }
    private void ShowPhone() => ShowSecurityWorkspace();
    private void ShowSettings()
    {
        var body = FormBody(Ui.Get("Ui_Label_001"), Ui.Get("Ui_ServicePages_026"));
        body.MaxWidth=double.PositiveInfinity;
        if (ContentHost.Content is ScrollViewer scroll) AutoHideScrollbars.SetKeepVisible(scroll, true);
        BackButton.Visibility = Visibility.Collapsed;
        Button Row(string title,string description,string glyph,Action open,string? value=null,bool destructive=false)
        {
            var cells=new Grid();
            foreach(var width in new[]{new GridLength(20),new GridLength(1,GridUnitType.Star),GridLength.Auto,new GridLength(16)})
                cells.ColumnDefinitions.Add(new ColumnDefinition{Width=width});
            var icon=new ContentControl{Content=AssetIcons.Symbol(glyph,18),VerticalAlignment=VerticalAlignment.Center,IsHitTestVisible=false};
            icon.SetResourceReference(ForegroundProperty,destructive?"ErrorBrush":"AccentBrush");cells.Children.Add(icon);
            var text=new StackPanel{Margin=new Thickness(12,0,12,0)};var label=T(title);label.FontWeight=FontWeights.SemiBold;
            if(destructive)label.SetResourceReference(ForegroundProperty,"ErrorBrush");
            text.Children.Add(label);var detail=T(description,"Caption");detail.Margin=new Thickness(0,2,0,0);text.Children.Add(detail);
            Grid.SetColumn(text,1);cells.Children.Add(text);
            if(value!=null)
            {
                var current=T(value,"Caption");current.VerticalAlignment=VerticalAlignment.Center;current.Margin=new Thickness(0,0,12,0);
                Grid.SetColumn(current,2);cells.Children.Add(current);
            }
            var arrow=new TextBlock();
            arrow.SetResourceReference(StyleProperty,"NativeRightChevron");
            Grid.SetColumn(arrow,3);cells.Children.Add(arrow);
            var cardPadding=(Thickness)FindResource("StandardCardPadding");
            var row=new Button{Content=cells,MinHeight=54,Padding=new Thickness(cardPadding.Left,8,cardPadding.Right,8),BorderThickness=new Thickness(0),
                Background=System.Windows.Media.Brushes.Transparent,HorizontalContentAlignment=HorizontalAlignment.Stretch};
            row.Click+=(_,_)=>{try{open();}catch(Exception error)when(error is not OutOfMemoryException){ShowFailure(error.Message);}};
            System.Windows.Automation.AutomationProperties.SetName(row,title);
            System.Windows.Automation.AutomationProperties.SetHelpText(row,description);
            return row;
        }
        void Group(params Button[] rows)
        {
            var list=new StackPanel();
            foreach(var row in rows){if(list.Children.Count>0)list.Children.Add(Rule());list.Children.Add(row);}
            body.Children.Add(Card(list,0));
        }
        Group(Row("Display currency","Fiat shown in totals and Send.","DISPLAY_CURRENCY",()=>Navigate("fiat"),FluentTheme.FiatCurrency),
            Row("App theme","Light or dark, text scale and fonts.","\uE706",()=>Navigate("appearance"),$"{System.Globalization.CultureInfo.CurrentCulture.TextInfo.ToTitleCase(FluentTheme.Mode)} · {FluentTheme.TextScalePercent}%"),
            Row(Ui.Get("Ui_ServicePages_032"),"RPC endpoints used to read balances.","\uE774",()=>Navigate("providers"),$"{providers.Values.Count(p=>p.ProviderId!="disabled")} configured"),
            Row("Offline payment files","Sign BTC, EVM, TRON or SOL on a separate PC.","\uE8A5",ShowOfflineTransferFiles),
            Row("Monero offline exchange","Sign Monero on a disconnected Windows PC.","OFFLINE_MONERO",()=>ShowMoneroExchange()),
            Row("Reset application","Deletes this PC profile after confirmation. Backups are retained.","\uE7BA",()=>Navigate("reset"),destructive:true));
        var closeToTray=new CheckBox{Content="Close to system tray",IsChecked=FluentTheme.CloseToTray,Margin=new Thickness(0,0,0,8)};var notifications=new CheckBox{Content="Notify about new transactions",IsChecked=FluentTheme.NotifyTransactions,Margin=new Thickness(0,0,0,8)};
        System.Windows.Automation.AutomationProperties.SetName(closeToTray,"Close to system tray");System.Windows.Automation.AutomationProperties.SetName(notifications,"Notify about new transactions");
        body.Children.Add(closeToTray);body.Children.Add(notifications);
        async void ChangedBackground(object sender,RoutedEventArgs e){await RunUiAction(async()=>{FluentTheme.SetBackgroundOptions(closeToTray.IsChecked==true,notifications.IsChecked==true,core.Remote==null);await SaveRemoteAppearance();ConfigureBackgroundFeatures();});}
        closeToTray.Checked+=ChangedBackground;closeToTray.Unchecked+=ChangedBackground;notifications.Checked+=ChangedBackground;notifications.Unchecked+=ChangedBackground;
    }
    private void ShowConnectionSettings()
    {
        var body = FormBody("Phone connection method", "Choose how setup and recovery files are transferred.");
        body.MaxWidth = 880;
        body.Children.Add(AuthorizationChoice(false));
    }
    private static string MoneroProviderDescription(ProviderPreset preset) => preset.Id==ProviderCatalog.MoneroOfficial.Id
        ? "Official Monero wallet2 scans on this PC. WalletVault starts its bundled official monerod locally and synchronizes a pruned blockchain directly with Monero peers. No third-party RPC provider or bootstrap fallback is used. Initial node synchronization needs substantial disk space, bandwidth and time; wallet scanning begins when the node is synchronized. Progress continues in the background."
        : "The official Monero wallet2 engine remains on this PC. This selection changes only the block daemon. Your view and spend keys are not sent to the daemon. Use your synchronized mainnet node; remote endpoints require HTTPS and loopback HTTP is allowed locally.";
    private bool providerSavePending,lastProviderSaveSucceeded;
    private event Action? ProviderSaveFinished;
    private Func<Task>? providerSaveDelayForSmokeTest;

    private void ShowProviders(string? preferredNetwork=null)
    {
        var hostBody = FormBody(Ui.Get("Ui_ServicePages_036"), Ui.Get("Ui_ServicePages_037"));
        var body=new StackPanel { Tag="form_body" };
        hostBody.Children.Add(Card(body));
        var network = NetworkSelector(preferredNetwork??(Selected != null ? Network(Selected) : "ethereum"));
        Field(body, Ui.Get("Ui_Label_006"), network);
        var period=new AccessibleComboBox{ItemsSource=ProviderSettingsStore.CheckPeriods.Select(m=>new KeyValuePair<int,string>(m,m==0?"Do not check":m+" min")).ToArray(),SelectedValuePath="Key",DisplayMemberPath="Value",SelectedValue=ProviderSettingsStore.AutoCheckMinutes};
        Field(body,"Auto check period",period);
        var periodNote=T("Check once after startup; this controls recurring checks. Refresh is always available.","Caption");periodNote.Margin=new Thickness(0);body.Children.Add(periodNote);
        var choice = new AccessibleComboBox();
        Field(body, Ui.Get("Ui_ServicePages_038"), choice);
        var endpoint = TextField(body, Ui.Get("Ui_ServicePages_039"));
        var api = SecretField(body, Ui.Get("Ui_ServicePages_040"));
        var validation=T("", "Caption");validation.TextWrapping=TextWrapping.Wrap;validation.Visibility=Visibility.Collapsed;
        validation.SetResourceReference(TextBlock.ForegroundProperty,"ErrorBrush");
        System.Windows.Automation.AutomationProperties.SetLiveSetting(validation,System.Windows.Automation.AutomationLiveSetting.Polite);
        body.Children.Add(validation);
        var tronHeader = new CheckBox { Content = Ui.Get("Ui_ServicePages_041"), Margin = new Thickness(0, 12, 0, 4) };
        tronHeader.SetResourceReference(ForegroundProperty, "TextBrush");
        body.Children.Add(tronHeader);
        var note = T("", "Caption");
        note.Margin = new Thickness(0, 4, 0, 12);
        foreach(var input in new FrameworkElement[]{network,choice,endpoint,api})input.Margin=new Thickness(0);
        body.Children.Add(note);
        string activeNetwork = (string)network.SelectedValue;
        var draft = providers.ToDictionary(k => k.Key, v => v.Value.Copy());
        bool loading=false,probing=false,saving=false;
        long configurationRevision=0;
        var testedNetworks=new HashSet<string>();
        var save=new Button {Content="Save"};
        save.SetResourceReference(StyleProperty,"Primary");
        var testConnection=new Button {Content="Test connection"};
        save.MinWidth=testConnection.MinWidth=152;
        var saveFeedback=new ButtonFeedback(save,"Save");
        var testFeedback=new ButtonFeedback(testConnection,"Test connection");
        object? probeHost=ContentHost.Content;
        bool Current()=>ReferenceEquals(ContentHost.Content,probeHost)&&!sftpLocked;
        void UpdateButtons()
        {
            testConnection.IsEnabled=!probing&&!saving&&!providerSavePending;

            bool MatchesSaved(string id,ProviderConnection connection) =>
                SameProvider(connection,providers.GetValueOrDefault(id)??(id switch
                { "monero"=>ProviderCatalog.DefaultMonero(),"tron"=>ProviderCatalog.DefaultTron(),_=>new ProviderConnection() }));
            bool providerChanged=draft.Any(pair=>!MatchesSaved(pair.Key,pair.Value));
            bool periodChanged=period.SelectedValue is int minutes&&minutes!=ProviderSettingsStore.AutoCheckMinutes;
            save.IsEnabled=!probing&&!saving&&!providerSavePending&&(providerChanged||periodChanged)
                &&draft.All(pair=>MatchesSaved(pair.Key,pair.Value)||testedNetworks.Contains(pair.Key));
        }
        void Edited(bool invalidateNetwork=true)
        {
            ClearValidation();
            Capture();
            configurationRevision++;
            if(invalidateNetwork)testedNetworks.Remove(activeNetwork);
            testFeedback.Reset();
            UpdateButtons();
        }
        void ClearValidation()=>validation.Visibility=Visibility.Collapsed;
        bool CheckConnection(string id,ProviderConnection connection)
        {
            try{connection.Validate(id);return true;}
            catch(InvalidDataException error)
            {
                validation.Text=error.Message;validation.Visibility=Visibility.Visible;
                if(api.IsVisible && (api.Password.Length==0 || error.Message.Contains("key",StringComparison.OrdinalIgnoreCase)))api.Focus();
                else if(endpoint.IsVisible)endpoint.Focus();
                return false;
            }
        }
        ProviderConnection ReadFields(ProviderPreset preset) => new()
        {
            ProviderId=preset.Id,Endpoint=endpoint.Text.Trim(),ApiKey=api.Password,
            TronHeader=preset.Kind=="tron_key"||preset.Kind=="custom"&&activeNetwork=="tron"&&tronHeader.IsChecked==true,
            Remembered=draft.GetValueOrDefault(activeNetwork)?.Remembered
        };
        void Capture()
        {
            if(!loading&&choice.SelectedItem is ProviderPreset preset)draft[activeNetwork]=ReadFields(preset);
        }
        bool IsValid(ProviderConnection connection)
        {
            try{connection.Validate(activeNetwork);return true;}
            catch(InvalidDataException){return false;}
        }
        void ApplyFields(ProviderPreset preset,ProviderConnection c)
        {
            endpoint.Text = c.Endpoint;
            api.Password = c.ApiKey;
            tronHeader.IsChecked = c.TronHeader;
            tronHeader.IsEnabled = activeNetwork == "tron" && preset.Kind=="custom";
            endpoint.IsEnabled = preset.Kind is "custom" or "dashboard_url";
            api.IsEnabled = preset.Kind is "url_key" or "tron_key" || tronHeader.IsChecked == true;
            FieldVisible(body,api,api.IsEnabled);FieldVisible(body,endpoint,choice.SelectedItem is ProviderPreset current&&current.Kind is "custom" or "dashboard_url");tronHeader.Visibility=tronHeader.IsEnabled?Visibility.Visible:Visibility.Collapsed;
            note.Text = activeNetwork=="monero"?MoneroProviderDescription(preset):preset.Note;
        }
        void LoadNetwork()
        {
            loading = true;
            activeNetwork = (string)network.SelectedValue;
            if(activeNetwork=="monero")draft.TryAdd(activeNetwork,ProviderCatalog.DefaultMonero());
            if(activeNetwork=="tron")draft.TryAdd(activeNetwork,ProviderCatalog.DefaultTron());
            var c = draft.GetValueOrDefault(activeNetwork) ?? new ProviderConnection();
            choice.ItemsSource = ProviderCatalog.ForNetwork(activeNetwork);
            choice.IsEnabled=true;
            var preset=ProviderCatalog.Find(c.ProviderId);
            choice.SelectedItem=preset;
            ApplyFields(preset,c);
            loading = false;
        }
        network.SelectionChanged += (_, _) => { if(!loading){Capture(); LoadNetwork(); Edited(false);} };
        period.SelectionChanged+=(_,_)=>{if(!loading)Edited(false);};
        choice.SelectionChanged += (_, e) =>
        {
            if(loading||choice.SelectedItem is not ProviderPreset next)return;
            var current=draft.GetValueOrDefault(activeNetwork);
            Dictionary<string,SavedProviderConnection> remembered=current?.Remembered==null?new(StringComparer.Ordinal):new(current.Remembered,StringComparer.Ordinal);
            if(e.RemovedItems.Count==1&&e.RemovedItems[0] is ProviderPreset old&&old.Kind is "custom" or "dashboard_url" or "tron_key" or "url_key")
            {
                var previous=ReadFields(old);
                if(IsValid(previous))remembered[old.Id]=previous.Remember();
                else if(current?.ProviderId==old.Id&&IsValid(current))remembered[old.Id]=current.Remember();
                else if(providers.GetValueOrDefault(activeNetwork) is {} saved&&saved.ProviderId==old.Id)
                    remembered[old.Id]=saved.Remember();
            }
            var selected=remembered.Remove(next.Id,out var cached)?cached.Restore(next.Id):
                new ProviderConnection { ProviderId=next.Id,Endpoint=next.Endpoints.GetValueOrDefault(activeNetwork,""),TronHeader=next.Kind=="tron_key" };
            selected.Remembered=remembered.Count==0?null:remembered;
            draft[activeNetwork]=selected;
            loading=true;
            ApplyFields(next,selected);
            loading=false;
            Edited();
        };
        tronHeader.Checked += (_, _) => {if(!loading){api.IsEnabled=true;FieldVisible(body,api,true);Edited();}};
        tronHeader.Unchecked += (_, _) => {if(!loading){api.Clear();api.IsEnabled=false;FieldVisible(body,api,false);Edited();}};
        endpoint.TextChanged+=(_,_)=>{if(!loading)Edited();};api.PasswordChanged+=(_,_)=>{if(!loading)Edited();};
        LoadNetwork();
        if(providerSavePending)saveFeedback.Set("Saving…");
        void OnProviderSaveFinished()
        {
            if(!Current()||saving)return;
            draft=providers.ToDictionary(k=>k.Key,v=>v.Value.Copy());
            loading=true;
            period.SelectedValue=ProviderSettingsStore.AutoCheckMinutes;
            LoadNetwork();
            if(lastProviderSaveSucceeded)saveFeedback.Show("Saved");
            else saveFeedback.Reset();
            UpdateButtons();
        }
        hostBody.Loaded+=(_,_)=>ProviderSaveFinished+=OnProviderSaveFinished;
        hostBody.Unloaded+=(_,_)=>ProviderSaveFinished-=OnProviderSaveFinished;
        save.Click+=async(_,_)=>await RunUiAction(Save);
        testConnection.Click+=async(_,_)=>await RunUiAction(Test);
        UpdateButtons();
        FinalActionRow(body,testConnection,save);
        async Task Save()
        {
            if(!save.IsEnabled)return;
            ClearValidation();Capture();
            foreach(var item in draft)
            {
                if(item.Key!=activeNetwork)
                {
                    try{item.Value.Validate(item.Key);continue;}
                    catch(InvalidDataException){network.SelectedValue=item.Key;}
                }
                if(!CheckConnection(item.Key,item.Value))return;
            }
            saving=true;
            saveFeedback.Reset();
            saveFeedback.Set("Saving…");
            UpdateButtons();
            try
            {
                await SaveProviderDraft(draft.ToDictionary(pair=>pair.Key,pair=>pair.Value.Copy()),api,(int)period.SelectedValue);
                testedNetworks.Clear();
                if(Current()&&lastProviderSaveSucceeded)saveFeedback.Show("Saved");
            }
            finally
            {
                saving=false;
                if(save.Content as string=="Saving…")saveFeedback.Reset();
                UpdateButtons();
            }
        }
        async Task Test()
        {
            if(probing||saving)return;
            ClearValidation();Capture();
            var connection=draft[activeNetwork].Copy();
            string testedNetwork=activeNetwork;
            if(!CheckConnection(testedNetwork,connection))return;
            long expected=configurationRevision,epoch=storageEpoch;
            bool SameForm()=>Current()&&expected==configurationRevision&&epoch==storageEpoch;
            probing=true;
            testedNetworks.Remove(testedNetwork);
            UpdateButtons();
            testFeedback.Set("Testing…");
            try
            {
                if(connection.ProviderId!="disabled")
                    await ReadCore(new() { ["action"]="probe_provider",["_managed_monero"]=connection.ProviderId==ProviderCatalog.MoneroOfficial.Id,
                        ["network"]=testedNetwork,["endpoint"]=connection.ResolveEndpoint(),["tron_api_key"]=connection.TronHeader?connection.ApiKey:null },CancellationToken.None);
                if(!SameForm())return;
                testedNetworks.Add(testedNetwork);
                testFeedback.Show(connection.ProviderId=="disabled"?"Checked":"Connected");
            }
            catch(OperationCanceledException) { }
            catch(Exception error)when(error is not OutOfMemoryException)
            {
                if(!SameForm())return;
                var failure=SafeActivityFailure("probe_provider",error);
                validation.Text=failure.Title+". "+failure.Message+" "+failure.Fix;
                validation.Visibility=Visibility.Visible;
            }
            finally
            {
                probing=false;
                if(!SameForm()||!testedNetworks.Contains(testedNetwork))testFeedback.Reset();
                UpdateButtons();
            }
        }
    }
    private async Task SaveProviderDraft(Dictionary<string,ProviderConnection> draft,PasswordBox api,int? period=null)
    {
        long epoch=storageEpoch;
        draft.TryAdd("monero",ProviderCatalog.DefaultMonero());
        int selectedPeriod=ProviderSettingsStore.ValidPeriod(period??ProviderSettingsStore.AutoCheckMinutes);
        foreach(var item in draft)item.Value.Validate(item.Key);
        var previous=providers;
        int previousPeriod=ProviderSettingsStore.AutoCheckMinutes;
        var changed=draft.Where(k=>!previous.TryGetValue(k.Key,out var old)||!SameProvider(old,k.Value)).Select(k=>k.Key).ToArray();
        if(providerSavePending||core.RemoteRequired&&core.Remote==null)
            throw new IOException("The profile is unavailable for another settings save.");
        var remote=core.Remote;
        providerSavePending=true;
        lastProviderSaveSucceeded=false;
        providers=draft.ToDictionary(k=>k.Key,v=>v.Value.Copy());
        ProviderSettingsStore.AutoCheckMinutes=selectedPeriod;
        try
        {
            if(testing&&providerSaveDelayForSmokeTest is {} wait)await wait();
            if(remote!=null)
                await remote.WriteDesktopAsync("desktop/providers.dpapi",ProviderSettingsStore.EncodeProtected(draft,selectedPeriod));
            else
                ProviderSettingsStore.Save(providerFile,draft,selectedPeriod);
            if(!ReferenceEquals(core.Remote,remote)||sftpLocked||storageEpoch!=epoch){api.Clear();return;}
            lastProviderSaveSucceeded=true;
        }
        catch(Exception error)when(remote!=null&&(!ReferenceEquals(core.Remote,remote)||sftpLocked||storageEpoch!=epoch)&&
            error is IOException or Renci.SshNet.Common.SshException or ObjectDisposedException or OperationCanceledException)
        {
            api.Clear();
            return;
        }
        catch
        {
            if(ReferenceEquals(core.Remote,remote)&&!sftpLocked&&storageEpoch==epoch)
            {
                providers=previous;
                ProviderSettingsStore.AutoCheckMinutes=previousPeriod;
            }
            throw;
        }
        finally
        {
            providerSavePending=false;
            ProviderSaveFinished?.Invoke();
        }
        foreach(string network in changed)
        {
            publicReadStatus.Remove(network);
            foreach(var key in providerOutages.Keys.Where(key=>key.Network==network).ToArray())providerOutages.Remove(key);
        }
        foreach(var provider in draft.Where(p=>p.Value.ProviderId!="disabled"))GuideFact("provider-saved:"+provider.Key);
        Status.Text="Network provider settings saved";
        if(changed.Length>0)ResetHistory();
        if(changed.Length>0)
        {
            _=RunUiAction(()=>Task.WhenAll(changed.Select(network=>RefreshChangedNetwork(network,epoch))));
            _=StartBackgroundHistory();
        }
    }
    private static bool SameProvider(ProviderConnection a,ProviderConnection b)=>a.ProviderId==b.ProviderId&&a.Endpoint==b.Endpoint&&a.ApiKey==b.ApiKey&&a.TronHeader==b.TronHeader;
    private async Task RefreshChangedNetwork(string network,long epoch){
        if(storageEpoch!=epoch||sftpLocked)return;
        var ids=records.Where(k=>Network(k.Value)==network).Select(k=>k.Key).ToArray();
        var running=ids.Where(id=>balanceJobs.TryGetValue(id,out var job)&&job.Running).Select(id=>balanceJobs[id]).ToArray();
        foreach(var job in running)job.Cancel.Cancel();
        await Task.WhenAll(running.Select(job=>job.Task));
        if(sftpLocked||storageEpoch!=epoch)return;
        if(network=="monero"&&providers.GetValueOrDefault(network)?.ProviderId!=ProviderCatalog.MoneroOfficial.Id&&moneroNode!=null)await moneroNode.Stop();
        await RefreshNetworkBalances(network);
    }
    private void ShowHelp()
    {
        GuideFact("help-viewed");
        Header(Ui.Get("Ui_ServicePages_047"), Ui.Get("Ui_ServicePages_048"));
        BackButton.Visibility = Visibility.Collapsed;
        using var resource = typeof(MainWindow).Assembly.GetManifestResourceStream("WalletVault.HelpTopics.json")!;
        using var document = JsonDocument.Parse(resource);
        var topics = document.RootElement.EnumerateArray().Select(x => x.Clone()).ToArray();
        var updated = T(HelpContentInfo.Label, "Caption");
        updated.Margin = new Thickness(8,0,0,0);
        System.Windows.Automation.AutomationProperties.SetName(updated, "Help last updated");
        PageSubtitleRow.Children.Add(updated);
        var root = new Grid();
        root.ColumnDefinitions.Add(new() { Width = new GridLength(200) });
        root.ColumnDefinitions.Add(new() { Width = new GridLength(1) });
        root.ColumnDefinitions.Add(new());
        root.SizeChanged += (_, _) => root.ColumnDefinitions[0].Width = new GridLength(Math.Clamp(root.ActualWidth - 505, 200, 260));
        var left = new DockPanel();
        var search = new TextBox { ToolTip = Ui.Get("Ui_ServicePages_049"), BorderThickness=new Thickness(0,0,0,1), Background=System.Windows.Media.Brushes.Transparent };
        search.SetResourceReference(StyleProperty,"HelpSearchField");
        System.Windows.Automation.AutomationProperties.SetName(search, "Search help");
        var searchBox = new Grid();
        var placeholder = T("Search help...");
        placeholder.SetResourceReference(ForegroundProperty, "SecondaryTextBrush");
        placeholder.Margin = new Thickness(12, 0, 12, 0);
        placeholder.VerticalAlignment = VerticalAlignment.Center;
        placeholder.IsHitTestVisible = false;
        searchBox.Children.Add(search);
        searchBox.Children.Add(placeholder);
        search.TextChanged += (_, _) => placeholder.Visibility = search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        DockPanel.SetDock(searchBox, Dock.Top);
        left.Children.Add(searchBox);
        var index = new ListBox();
        AutoHideScrollbars.Enable(index);
        left.Children.Add(index);
        index.Background = System.Windows.Media.Brushes.Transparent;
        index.BorderThickness = new Thickness(0);
        root.Children.Add(left);
        var rule = new Border { Width = 1 };
        rule.SetResourceReference(Border.BackgroundProperty, "StrokeBrush");
        System.Windows.Automation.AutomationProperties.SetName(rule, "Help divider");
        Grid.SetColumn(rule, 1);
        root.Children.Add(rule);
        var article = new StackPanel { Margin = (Thickness)FindResource("StandardCardPadding") };
        var scroll = new ScrollViewer { Content = article, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        System.Windows.Automation.AutomationProperties.SetName(scroll, "Help article");
        AutoHideScrollbars.Enable(scroll);
        Grid.SetColumn(scroll, 2);
        root.Children.Add(scroll);
        var card = Card(root, 0);
        card.Margin = new Thickness(0);
        System.Windows.Automation.AutomationProperties.SetName(card, "Help workspace");
        void Fill()
        {
            index.Items.Clear();
            foreach (var topic in topics.Where(t => t.ToString().Contains(search.Text, StringComparison.CurrentCultureIgnoreCase)))
                index.Items.Add(new ListBoxItem { Content = new TextBlock { Text = topic.GetProperty("title").GetString(), TextWrapping = TextWrapping.Wrap }, Tag = topic });
            if (index.Items.Count > 0)
                index.SelectedIndex = 0;
        }
        index.SelectionChanged += (_, _) => { article.Children.Clear(); if (index.SelectedItem is not ListBoxItem item) return; var topic = (JsonElement)item.Tag; article.Children.Add(T(topic.GetProperty("title").GetString()!, "Title")); foreach (var section in topic.GetProperty("sections").EnumerateArray()) { var heading = T(section.GetProperty("heading").GetString()!, "Subtitle"); heading.Margin = new Thickness(0, VerticalBlockPanel.Gap, 0, 8); article.Children.Add(heading); article.Children.Add(T(section.GetProperty("text").GetString()!)); } };
        pageSearch = search;
        System.Windows.Automation.AutomationProperties.SetName(search, Ui.Get("Ui_ServicePages_050"));
        search.TextChanged += (_, _) => Fill();
        Fill();
        ContentHost.Content = card;
    }
    private async Task<bool> Ask(string title, string message, string? confirmLabel=null, bool payment=false, bool keepPaymentWizard=false)
    {
        var host=PageHost;
        var previousContent = host.Content;
        var previousActions = PageHeading.Children.OfType<FrameworkElement>().Where(e => e.Tag as string == "page_action").ToArray();
        var previousTitle = PageTitle.Text;
        var previousSubtitle = PageSubtitle.Text;
        var previousHeading = PageHeading.Visibility;
        var previousBack = BackButton.Visibility;
        var previousReturnPage = returnPage;
        var body = FormBody(title, Ui.Get("Ui_ServicePages_051"));
        object? confirmationContent = host.Content;
        body.Children.Add(Card(T(message)));
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Action dismiss=()=>completion.TrySetResult(false);cancelInteraction=backInteraction=dismiss;
        var proceed = ActionButton(confirmLabel??Ui.Get("Ui_ServicePages_052"), () => completion.TrySetResult(true), true);
        if (payment) ActionRow(body, proceed);
        else ActionRow(body, proceed, ActionButton(Ui.Get("Ui_ServicePages_053"), () => completion.TrySetResult(false)));
        if (payment)
        {
            var wizard = FrameForm(body, dismiss, PaymentSteps());
            if (keepPaymentWizard) paymentWizard = wizard;
            confirmationContent = wizard;
        }
        try
        {
            return await completion.Task;
        }
        finally
        {
            if(ReferenceEquals(backInteraction,dismiss))backInteraction=null;
            if(ReferenceEquals(cancelInteraction,dismiss))cancelInteraction=null;
            if (ReferenceEquals(host.Content, confirmationContent) && !(keepPaymentWizard && completion.Task.IsCompletedSuccessfully && completion.Task.Result))
            {
                host.Content = previousContent;
                foreach (var action in previousActions.Reverse()) if (!PageHeading.Children.Contains(action)) PageHeading.Children.Insert(0, action);
                PageTitle.Text = previousTitle;
                PageSubtitle.Text = previousSubtitle;
                PageHeading.Visibility = previousHeading;
                BackButton.Visibility = previousBack;
                returnPage = previousReturnPage;
            }
        }
    }
    private async Task Pair()
    {
        if (paired)
        {
            Notice(Ui.Get("Ui_ServicePages_054"));
            return;
        }
        var result = await Run(new()
        {
            ["action"] = "pair"
        });
        var failure = lastOperationFailure;
        await RefreshRecords();
        Navigate("phone");
        if (result != null)
            Notice(tpmShortCompiled ? "Phone paired. Continue the Security setup once before adding keys. Your existing WalletVault PIN is kept." : "Phone paired successfully. WalletVault PIN stays on the phone.",PromptKind.Success);
        else
        {
            Notice("Phone was not paired. " + (failure ?? "The operation was not completed. Generate a new QR and try again."));
            Status.Text = "Phone was not paired.";
        }
    }

    private bool restoringFullProfile;
    private bool selectingRestoreBackup;
    private bool RestoreDestinationIsEmpty=>records.Count==0&&!paired&&!standardProtection&&missingLocalProfile==null;
    private async Task<bool> PrepareRestoreDestination()
    {
        if(!RestoreDestinationIsEmpty)
        {
            Notice(ActivityError.RestoreProfileNotEmpty);
            return false;
        }
        if(!masterPasswordConfigured)return true;
        if(core.RemoteRequired)
        {
            Notice("This SFTP profile is already configured. Keep it and restore your backup to an empty local profile or an empty SFTP destination.");
            return false;
        }
        if(!await ShowConfirmationPrompt("Use an empty profile for recovery?",
            "This PC has a password-only profile with no keys or paired phone. WalletVault will keep that folder and restore into a separate empty folder.",
            "Use an empty profile"))return false;
        string folder=Path.Combine(Path.GetDirectoryName(LocalProfileLocationStore.DefaultDirectory)!,"recovery-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var location=new LocalProfileLocation(false,folder,null,null,[]);
        LocalProfileLocationStore.Save(location);
        CoreClient.DataRoot=folder;
        masterPasswordConfigured=false;
        storageEpoch++;
        QueueActivityRefresh();
        return true;
    }
    private async Task RestoreBackup()
    {
        if (selectingRestoreBackup || busy) return;
        if (!RestoreDestinationIsEmpty){Notice(ActivityError.RestoreProfileNotEmpty);return;}
        selectingRestoreBackup = true;
        try
        {
            var dialog = new OpenFileDialog { Filter = "WalletVault full backup (*.wvbackup)|*.wvbackup" };
            if (dialog.ShowDialog(this) == true) await RestoreBackupFromPath(dialog.FileName);
        }
        finally { selectingRestoreBackup = false; }
    }
    private async Task RestoreBackupFromPath(string archivePath,bool removeAfter=false)
    {
        if(!await PrepareRestoreDestination())
        {
            if(removeAfter)RemoveTemporaryRecoveryArchive(archivePath);
            return;
        }
        long epoch=storageEpoch,generation=navigationGeneration;var origin=PageHost.Content;
        var inspection = await Run(new() { ["action"] = "check_backup", ["input"] = archivePath },notifyFailure:false);
        if(!ArchiveFormCurrent(epoch,generation,origin)){if(removeAfter)RemoveTemporaryRecoveryArchive(archivePath);return;}
        if (inspection == null)
        {
            if(removeAfter)RemoveTemporaryRecoveryArchive(archivePath);
            if(!lastOperationCancelled)
                Notice(lastOperationCode=="BACKUP_UNSUPPORTED_VERSION"
                    ?"This backup format is unsupported by this version of WalletVault. Open it in the version that created it or a compatible newer version."
                    :lastOperationFailure??"The backup could not be checked.",PromptKind.Error);
            return;
        }
        bool needsUsb = inspection["usb_restore_required"]?.GetValue<bool>() ?? false;
        bool standardArchive = inspection["standard"]?.GetValue<bool>() == true;
        var body = FormBody("Restore full WalletVault backup", standardArchive
            ? "Enter the backup PC password and a recovery code. Then set up a new second factor on this PC."
            : "Enter the PC password. Then open the request on your phone and enter the 24-word recovery phrase and its original WalletVault PIN ON THE PHONE.");
        void AddRestoreNote(string text)
        {
            var note = T(text);
            note.Margin = new Thickness(0, FormActionGap, 0, 0);
            body.Children.Add(note);
        }
        if (needsUsb) AddRestoreNote("This backup uses TPM protection. Connect USB for this one-time full recovery; all keys will receive fresh protection on this PC. Afterward, choose encrypted USB approval or one QR with a 12-character response in Security → Pairing type.");
        if(core.Remote!=null) AddRestoreNote("The SFTP profile must use the SAME PC password as this recovery archive. Reconfigure a fresh SFTP destination if necessary.");
        var password = SecretField(body, "PC password used when the backup was created");
        var passwordError = FormValidationMessage(body);
        var steps = new List<WizardStep>();
        if(removeAfter)
        {
            steps.Add(new("Connect to SFTP","The backup server identity has been verified."));
            steps.Add(new("Download the archive","The downloaded archive has passed the structural check."));
        }
        steps.AddRange([
            new("Confirm the backup", "Use the PC password from the time of backup."),
            standardArchive
                ? new("Set up Standard protection", "Use a recovery code, then enroll an authenticator or security key.")
                : new("Authorize recovery on your phone", "Verify the identity and recovery credentials on the phone."),
            new("Load the restored profile", "Review the wallet count and TPM binding after they load.")]);
        var recoveryWizard=FrameForm(body, () => { if (!busy) Navigate("backups"); else CancelOperation(); },steps.ToArray());
        int firstRestoreStep=removeAfter?2:0;
        if(firstRestoreStep>0){recoveryWizard.SetStepContent(0,null);recoveryWizard.SetStepContent(firstRestoreStep,body);}
        recoveryWizard.ExpandOnlyActiveStep = true;
        recoveryWizard.PasswordStep=firstRestoreStep;
        recoveryWizard.MoveTo(firstRestoreStep,"Action needed");
        var recoveryOrigin=PageHost.Content;
        Button retryRecovery=null!;
        retryRecovery=AsyncButton(standardArchive ? "Continue to Standard recovery" : "Continue to phone recovery", async () =>
        {
            if (restoringFullProfile || !WizardFlowPage.HasPassword(password)) return;
            RequireArchiveForm(epoch,generation,recoveryOrigin);
            if(records.Count>0||paired)throw new InvalidOperationException("The recovery destination changed. Start recovery again on an empty, unpaired profile.");
            recoveryWizard.MoveTo(firstRestoreStep, "Checking PC password…", true);
            var request = new Dictionary<string, object?> { ["action"] = "restore_full", ["input"] = archivePath, ["password"] = password.Password, ["_usb_transport"] = needsUsb };
            restoringFullProfile = true;
            bool restored = false;
            try
            {
                var result = await Run(request,retryInputs:[password],notifyFailure:false);
                if(epoch!=storageEpoch||generation!=navigationGeneration||sftpLocked)return;
                if (result == null)
                {
                    if (lastOperationCode is "BACKUP_PASSWORD_NOT_ACCEPTED" or "PASSWORD_NOT_ACCEPTED")
                    {
                        recoveryWizard.MoveTo(firstRestoreStep, "Action needed");
                        ShowFormValidation(passwordError, lastOperationCode == "BACKUP_PASSWORD_NOT_ACCEPTED"
                            ? "The PC password was not accepted for this backup. Enter the password used to create it."
                            : "The PC password was not accepted for the SFTP profile. The profile and backup must use the same password.");
                        password.Focus(); password.SelectAll();
                        return;
                    }
                    password.Clear();
                    retryRecovery.Content=T("Retry recovery");
                    System.Windows.Automation.AutomationProperties.SetName(retryRecovery,"Retry recovery");
                    if (lastOperationCancelled) recoveryWizard.MoveTo(firstRestoreStep, "Action needed");
                    else
                    {
                        recoveryWizard.FailActive(lastOperationFailure ?? (standardArchive ? "Check the backup and recovery code, then try again." : "Check the backup and phone response, then try again."));
                        if (recoveryWizard.ActiveStep != firstRestoreStep)
                            recoveryWizard.SetStep(firstRestoreStep, WizardFlowPage.StepState.Active, "Ready to retry");
                    }
                    return;
                }
                restored = true;
                ResetMonitor();
                recoveryWizard.MoveTo(firstRestoreStep+2, "Loading profile…", true);
                if(core.Remote is {} session)
                {
                    LoadRemoteProviders();
                    LoadRemoteAppearance(session);
                    LoadRemoteAppLock(session);
                }
                else
                {
                    providers = ProviderSettingsStore.Load(providerFile);
                    FluentTheme.Initialize(this,testing);
                    AdaptNavigation();
                }
                await RefreshRecords();
                if(epoch!=storageEpoch||generation!=navigationGeneration||sftpLocked)return;
                if((!paired && !standardProtection) || !masterPasswordConfigured)
                {
                    await ShowErrorPrompt("Recovery saved","Restart WalletVault to finish loading the restored profile.",kind:PromptKind.Warning);
                    return;
                }
                Navigate("wallets");
                await ShowErrorPrompt("Recovery complete",$"WalletVault restored {result["restored"]} records {(standardProtection ? "with Standard protection." : "and paired this phone.")}",success:true);
            }
            catch(Exception e) when(restored && e is IOException or JsonException or CryptographicException or InvalidOperationException)
            {
                if(epoch==storageEpoch&&!sftpLocked)
                    await ShowErrorPrompt("Recovery saved","WalletVault could not reload all restored settings. Restart WalletVault to load the restored profile.",kind:PromptKind.Warning);
            }
            finally
            {
                restoringFullProfile=false;
                storageInteraction=Environment.TickCount64;
                if(removeAfter && (restored || epoch!=storageEpoch || generation!=navigationGeneration))RemoveTemporaryRecoveryArchive(archivePath);
            }
        }, true);
        WizardFlowPage.BindPcPasswordConfirmation(password, retryRecovery);
        password.PasswordChanged += (_, _) => passwordError.Visibility = Visibility.Collapsed;
        body.Children.Add(retryRecovery);
    }
    private void ApplyLegacyRestoredSettings()
    {
        if(testing || StorageModeStore.SftpEnabled || !ApplicationLockStore.HasCredential)return;
        // A previous release may have committed the wallet while leaving these
        // settings staged. Install each stage before loading the profile.
        string restored = Path.Combine(CoreClient.DataRoot, "restored-providers.dpapi");
        if (File.Exists(restored))
        {
            RemoteProfileCrypto.AtomicLocal(providerFile,File.ReadAllBytes(restored));
            File.Delete(restored);
        }
        string audit = Path.Combine(CoreClient.DataRoot, "restored-operations.jsonl");
        if (File.Exists(audit))
        {
            string destination = Path.Combine(CoreClient.DataRoot,"desktop","logs","operations.jsonl");
            string original=File.ReadAllText(audit);
            string current=File.Exists(destination)?File.ReadAllText(destination):"";
            if(!current.StartsWith(original,StringComparison.Ordinal))
                RemoteProfileCrypto.AtomicLocal(destination,System.Text.Encoding.UTF8.GetBytes(original.TrimEnd('\r','\n')+"\n"+current));
            File.Delete(audit);
        }
        string appearance = Path.Combine(CoreClient.DataRoot, "restored-appearance.json");
        if (File.Exists(appearance))
        {
            RemoteProfileCrypto.AtomicLocal(Path.Combine(CoreClient.DataRoot,"desktop","appearance.json"),File.ReadAllBytes(appearance));
            File.Delete(appearance);
        }
    }
    private async Task CheckBackup()
    {
        var dialog = new OpenFileDialog { Filter = Ui.Get("Ui_ServicePages_061") };
        if (dialog.ShowDialog(this) != true)
            return;
        var result = await Run(new()
        {
            ["action"] = "check_backup",
            ["input"] = dialog.FileName
        });
        if (result != null)
            Notice("Full WalletVault backup structure is valid. This does not verify the password, phrase, PIN or decryption.",PromptKind.Success);
    }
    private async Task VerifyRecord()
    {
        if (Selected is not {} record)
            return;
        string id = selectedId!;
        var result = await Run(new()
        {
            ["action"] = "verify",
            ["vault_id"] = id,
            ["password"] = ""
        },notifyFailure:false);
        if (result != null)
        {
            recordsWithIntegrityErrors.Remove(id);
            verified.Add(id);
            QueueActivityRefresh();
        }
        else MarkRecordIntegrityFailure(id);
        if(sftpLocked)return;
        ShowWallets();
        if (result != null)
            Notice(Ui.Get("Ui_ServicePages_063"));
        else if(!lastOperationCancelled)
            await ExplainRecordBindingFailure("Key verification did not complete",
                RecordNameOf(record) + "\n\n" + (lastOperationFailure ?? "No key verification was confirmed."));
    }
    private void MarkRecordIntegrityFailure(string id)
    {
        if(lastOperationCode is not ("RECORD_INTEGRITY_FAILED" or "TPM_RECORD_INVALID"))return;
        verified.Remove(id);
        recordsWithIntegrityErrors.Add(id);
    }
    private async Task CheckRecordTpmBinding()
    {
        if(Selected is not {} record)return;
        string id=selectedId!;
        var result=await Run(new(){["action"]="check_tpm_binding",["vault_id"]=id},notifyFailure:false);
        if(sftpLocked)return;
        if(result?["binding_checked"]?.GetValue<bool>()==true)
        {
            if(recordsWithIntegrityErrors.Remove(id))RefreshWalletList();
            await ShowErrorPrompt("TPM binding matches", "The stored record matches this TPM storage key and the TPM reported sufficient lockout budget. No key was unlocked.", success:true);
            return;
        }
        MarkRecordIntegrityFailure(id);
        RefreshWalletList();
        if(!lastOperationCancelled)
            await ExplainRecordBindingFailure("TPM binding check did not pass",
                RecordNameOf(record) + "\n\n" + (lastOperationFailure ?? "The binding could not be confirmed."));
    }
    private async Task ExplainRecordBindingFailure(string title,string message)
    {
        if(lastOperationCode is "PHONE_PROFILE_MISMATCH" or "PHONE_NOT_PROVISIONED")
        {
            if(await ShowConfirmationPrompt("This phone is not paired with this profile",
                "Open Security → Change phone and use the recovery phrase and its original PIN on the phone.","Change phone"))
                ShowSecurityWorkspace("replace");
            return;
        }
        if(lastOperationCode is "PHONE_FACTOR_MISMATCH" or "TPM_REBIND_REQUIRED" or "TPM_AUTH_REJECTED")
        {
            if(await ShowConfirmationPrompt(title,message,"Re-bind records"))ShowRebindTpmEditor();
            return;
        }
        await ShowErrorPrompt(title,message);
    }
    private async Task VerifyAllRecords()
    {
        if (records.Count==0||busy)return;
        if (!standardProtection && (!paired||!tpmShortEnabled))
        {
            await ShowErrorPrompt("Phone setup required","Set up paired USB and native TPM protection to verify wallet addresses together.");
            return;
        }
        JsonObject? result;
        do
        {
            result = await Run(new() { ["action"]="verify_batch", ["_usb_transport"]=!standardProtection },notifyFailure:false);
            if (result != null) break;
            if (standardProtection)
            {
                if (!ActivityLocked && !lastOperationCancelled)
                    await ShowErrorPrompt("Verification did not finish", lastOperationFailure ?? "Verify all could not be completed.");
                return;
            }
            if(lastOperationCode is "PHONE_PROFILE_MISMATCH" or "PHONE_NOT_PROVISIONED")
            {
                if(!ActivityLocked)await ExplainRecordBindingFailure("Verification did not finish",lastOperationFailure??"Pair the phone again.");
                return;
            }
            var lastBatch = activityHub?.Items.FirstOrDefault(item => item.Action == "verify_batch");
            if(ActivityLocked||lastOperationCancelled)return;
            if(lastBatch?.Error?.Code!="APPROVAL_EXPIRED")
            {
                await ExplainRecordBindingFailure("Verification did not finish",lastOperationFailure??"No key verification was confirmed.");
                return;
            }
            if(!await ShowConfirmationPrompt("Session expired","Start a new USB request. The earlier phone response can no longer be used.","Start again"))return;
        } while (!ActivityLocked);
        if (result?["verified"] is not JsonArray ids) return;
        foreach(var id in ids.Select(Text).Where(records.ContainsKey))verified.Add(id);
        QueueActivityRefresh();
        ShowWallets();
        int total=result["total"]?.GetValue<int>()??records.Count;
        int confirmed=ids.Select(Text).Where(records.ContainsKey).Distinct().Count();
        bool complete=confirmed==total;
        await ShowErrorPrompt(complete?"Addresses verified":"Verification incomplete",
            complete?$"{confirmed} of {total} addresses verified." :
                $"Verified {confirmed} of {total} wallet addresses. Other records can be checked individually.",
            kind:complete?PromptKind.Success:PromptKind.Warning);
    }
    private void ShowMoneroAddress()
    {
        if (Selected is not { } file || Network(file) != "monero")
            return;
        var body = FormBody(Ui.Get("Ui_ServicePages_078"), Ui.Get("Ui_ServicePages_079"));
        var account = TextField(body, Ui.Get("Ui_Label_013"), "0");
        var index = TextField(body, Ui.Get("Ui_ServicePages_080"), "0");
        var address = T("");
        var result = Card(address);
        result.Margin = VerticalBlockPanel.Before;
        result.Visibility = Visibility.Collapsed;
        void ClearAddress() { address.Text = ""; result.Visibility = Visibility.Collapsed; }
        account.TextChanged += (_, _) => ClearAddress();
        index.TextChanged += (_, _) => ClearAddress();
        FinalActionRow(body, AsyncButton(Ui.Get("Ui_ServicePages_081"), async () =>
        {
            ClearAddress();
            if (!uint.TryParse(account.Text, out var a) || a > 1 || !uint.TryParse(index.Text, out var i) || i > 20)
            {
                Notice(Ui.Get("Ui_ServicePages_082"));
                return;
            }
            var data = await Run(new() { ["action"] = "monero_subaddress", ["vault_id"] = Text(Header(file)["vault_id"]), ["account"] = a, ["index"] = i });
            if (data == null || !uint.TryParse(account.Text, out var current) || current != a ||
                !uint.TryParse(index.Text, out var subaddress) || subaddress != i) return;
            address.Text = Text(data["address"]);
            result.Visibility = Visibility.Visible;
        }, true));
        body.Children.Add(result);
    }
}
