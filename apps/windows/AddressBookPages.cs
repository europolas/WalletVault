using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
namespace WalletVault;

public partial class MainWindow
{
    private RecipientBook recipients = new(1, 0, []);
    private string contactSearch = "", contactNetwork = "all";
    private Guid? selectedContact;
    private AddressBookView? addressBookView;
    private static readonly JsonSerializerOptions RecipientJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true };
    private static RecipientAsset AssetOf(JsonObject file) => Record(file)["asset"]!.Deserialize<RecipientAsset>(RecipientJson)!;
    private async Task<bool> LoadRecipients()
    {
        JsonObject data;
        try{data=await ReadCore(new(){["action"]="list_recipients"},CancellationToken.None);}
        catch(OperationCanceledException){return false;}
        catch(Exception e)when(e is not OutOfMemoryException){Status.Text=UserFacingFailure(e.Message);return false;}
        recipients = data.Deserialize<RecipientBook>(RecipientJson) ?? throw new InvalidDataException("Invalid address book response.");
        return true;
    }
    private Button IconButton(string caption, string glyph, Action action, bool primary = false)
    {
        var button = ActionButton(caption, action, primary);
        button.Content = IconLabel(caption, glyph); button.Margin = new Thickness(0);
        return button;
    }
    private static Grid IconLabel(string caption, string glyph)
    {
        var row = new Grid(); row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) }); row.ColumnDefinitions.Add(new ColumnDefinition());
        row.Children.Add(AssetIcons.Symbol(glyph, 20));
        var text = new TextBlock { Text = caption, Margin = new Thickness(12, 0, 0, 0), TextAlignment = TextAlignment.Left };
        Grid.SetColumn(text, 1); row.Children.Add(text); return row;
    }
    private async Task ShowAddressBook()
    {
        PageHeading.Visibility = Visibility.Collapsed;
        BackButton.Visibility = Visibility.Collapsed;
        if(addressBookView is {} cached && (string?)cached.Tag=="loaded") {cached.SetInspector(false);cached.Contacts.SelectedItem=null;ContentHost.Content=cached;pageSearch=cached.Search;Summary.Text=$"{recipients.Entries.Length} recipients";return;}
        selectedContact=null;
        var view = new AddressBookView(); view.Contacts.RowHeight = view.Contacts.ColumnHeaderHeight = TableDetails.RowHeight;
        foreach (var column in view.Contacts.Columns) column.MinWidth *= TextScale.Factor; addressBookView = view; ContentHost.Content = view;
        view.EmptyTitle.Text="Loading recipients…";view.EmptyDescription.Text="";
        var add = view.AddRecipient; AutomationProperties.SetName(add,"Add recipient");add.IsEnabled = false; add.Click += (_, _) => ShowRecipientEditor(null);
        pageSearch = view.Search;
        view.Search.IsKeyboardFocusWithinChanged += (_,_) => view.SearchHint.Visibility = view.Search.Text.Length==0 && !view.Search.IsKeyboardFocusWithin ? Visibility.Visible : Visibility.Collapsed;
        view.Search.Text = contactSearch;
        view.Networks.ItemsSource = new[] { new NetworkChoice("all", "All networks") }.Concat(NetworkNames.Values.Select(n => new NetworkChoice(n, NetworkLabel(n)))).ToArray();
        view.Networks.DisplayMemberPath = "Label"; view.Networks.SelectedValuePath = "Id"; view.Networks.SelectedValue = contactNetwork;
        bool loading=true;
        void Filter()
        {
            if(loading)return;
            contactSearch = view.Search.Text; contactNetwork = view.Networks.SelectedValue as string ?? "all";
            view.SearchHint.Visibility = contactSearch.Length == 0 && !view.Search.IsKeyboardFocusWithin ? Visibility.Visible : Visibility.Collapsed;
            var list = recipients.Entries.Where(e => (contactNetwork == "all" || e.Asset.Network == contactNetwork) && (e.Name.Contains(contactSearch, StringComparison.OrdinalIgnoreCase) || e.Address.Contains(contactSearch, StringComparison.OrdinalIgnoreCase))).ToArray();
            view.Contacts.ItemsSource = list;
            view.Contacts.SelectedItem = list.FirstOrDefault(e => e.Id == selectedContact);
            bool emptyBook = recipients.Entries.Length == 0;
            view.EmptyCard.Visibility = emptyBook ? Visibility.Visible : Visibility.Collapsed;
            view.PageScroll.Visibility = emptyBook ? Visibility.Collapsed : Visibility.Visible;
            view.Empty.Text = "No matching recipients";
            view.Empty.Visibility = !emptyBook && list.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            view.Contacts.Visibility = list.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            Details();
        }
        void Details()
        {
            var entry = view.Contacts.SelectedItem as SavedRecipient; selectedContact = entry?.Id;
            view.DetailsHeader.Visibility = view.Information.Visibility = entry == null ? Visibility.Hidden : Visibility.Visible;
            view.Send.IsEnabled = view.Edit.IsEnabled = view.Delete.IsEnabled = entry != null;
            if (entry == null) {view.SetInspector(false);return;}
            view.RecipientName.Text = entry.Name; view.Symbol.Text = entry.Symbol; view.CurrencyIcon.Source = entry.Icon; view.Network.Text = entry.NetworkLabel;
            view.Address.Text = TableDetails.Mask(entry.Address);
        }
        view.Search.TextChanged += (_, _) => Filter(); view.Networks.SelectionChanged += (_, _) => Filter(); view.Contacts.SelectionChanged += (_, _) => Details();
        view.Copy.Click += (_, _) => { if (view.Contacts.SelectedItem is SavedRecipient e) { CopyPublicAddress(e.Address,"Recipient address copied."); } };
        view.Edit.Click += (_, _) => { if (view.Contacts.SelectedItem is SavedRecipient e) ShowRecipientEditor(e); };
        view.Send.Click += async (_, _) => { if (view.Contacts.SelectedItem is SavedRecipient e) await SendToContact(e); };
        view.Delete.Click += async (_,_)=> {
            if(view.Contacts.SelectedItem is not SavedRecipient entry)return;
            bool confirmed;
            try { confirmed=await Ask("Delete recipient?",$"Remove {entry.Name} from your address book? Wallet keys and funds are unchanged.","Delete recipient"); }
            catch(OperationCanceledException){return;}
            if(!confirmed)return;
            var result=await Run(new(){["action"]="delete_recipient",["id"]=entry.Id,["expected_revision"]=recipients.Revision});
            string? failure=lastOperationFailure;
            addressBookView=null;page="recipient_deleted";Navigate("address_book");await navigationTask;
            if(result==null)await ShowErrorPrompt("Recipient was not deleted",failure??"Please try again.");
        };
        if (await LoadRecipients() && ReferenceEquals(ContentHost.Content, view)) { loading=false;view.Tag="loaded";view.EmptyTitle.Text="No recipients added";view.EmptyDescription.Text="Use Add recipient to save an address for future payments.";add.IsEnabled = true; Summary.Text = $"{recipients.Entries.Length} recipients"; Filter(); }
        else { view.EmptyTitle.Text="Recipients could not be loaded";view.EmptyDescription.Text="Open Address book again to retry.";view.Information.Visibility = Visibility.Hidden; view.Send.IsEnabled = view.Edit.IsEnabled = view.Delete.IsEnabled = false; }
    }
    private static RecipientAsset RecipientToken(TokenAsset a) => new(a.Network, a.Symbol, a.Contract, a.Decimals);
    private static RecipientAsset NativeAsset(string network) => RecipientToken(TokenAssets.Native(network));
    private static IEnumerable<RecipientAsset> AvailableAssets(string network) =>
        TokenAssets.ForNetwork(network).Select(RecipientToken);
    private sealed record RecipientAssetChoice(RecipientAsset Asset,string Label)
    {
        public override string ToString()=>Label;
    }
    private void ShowRecipientEditor(SavedRecipient? entry)
    {
        var body = FormBody(entry == null ? "Add recipient" : "Edit recipient", "Save a public address. Standard payment approval applies."); returnPage = "address_book";
        var panel = new StackPanel { Tag = "form_body" };
        var name = TextField(panel, "Name", entry?.Name ?? ""); name.MaxLength = 80;
        TextBlock Validation(Control field)
        {
            var message=FormValidationMessage(panel);
            void Clear(){message.Visibility=Visibility.Collapsed;field.ClearValue(Control.BorderBrushProperty);}
            if(field is TextBox text)text.TextChanged+=(_,_)=>Clear();
            if(field is ComboBox choice)choice.SelectionChanged+=(_,_)=>Clear();
            return message;
        }
        void Invalid(Control field,TextBlock message,string text)
        {
            ShowFormValidation(message,text);field.SetResourceReference(Control.BorderBrushProperty,"ErrorBrush");field.Focus();
        }
        var nameError=Validation(name);
        var network = NetworkSelector(entry?.Asset.Network); Field(panel, "Network", network);
        var networkError=Validation(network);
        var asset = new AccessibleComboBox { DisplayMemberPath = "Label", SelectedValuePath = "Asset" }; Field(panel, "Asset", asset);
        var contract = T("", "Caption");
        contract.TextWrapping = TextWrapping.Wrap;
        contract.Visibility = Visibility.Collapsed;
        panel.Children.Add(contract);
        void ChangeAssets()
        {
            string? selectedNetwork=network.SelectedValue as string;
            RecipientAssetChoice[] options=selectedNetwork==null?[]:AvailableAssets(selectedNetwork)
                .Select(a=>new RecipientAssetChoice(a,AssetIcons.Name(a.Symbol)+" ("+a.Symbol+")"+(a.Contract==null?"":" · "+Short(a.Contract)))).ToArray();
            // Preserve a previously saved custom contract only on its own edit form.
            if (entry?.Asset is { } existing && existing.Network == selectedNetwork &&
                !options.Any(item => item.Asset.Matches(existing)))
                options = [..options, new(existing, existing.Symbol + (existing.Contract == null ? "" : " · " + Short(existing.Contract)))];
            asset.ItemsSource=options;
            asset.IsEnabled=options.Length>0;
            asset.SelectedValue=entry?.Asset is { } old&&old.Network==selectedNetwork?options.First(item => item.Asset.Matches(old)).Asset:options.FirstOrDefault()?.Asset;
        }
        asset.SelectionChanged += (_, _) =>
        {
            string? token = (asset.SelectedValue as RecipientAsset)?.Contract;
            contract.Text = token == null ? "" : "Token contract: " + token;
            contract.Visibility = token == null ? Visibility.Collapsed : Visibility.Visible;
        };
        network.SelectionChanged += (_, _) => ChangeAssets(); ChangeAssets();
        var address = TextField(panel, "Full recipient address", entry?.Address ?? ""); address.MaxLength = 200; address.TextWrapping = TextWrapping.Wrap;
        var addressError=Validation(address);
        network.SelectionChanged+=(_,_)=>{addressError.Visibility=Visibility.Collapsed;address.ClearValue(Control.BorderBrushProperty);};
        panel.Children.Add(T("Check the entire address and network before saving. A saved name does not replace payment verification.", "Caption"));
        var revision = recipients.Revision;
        var origin=PageHost.Content;
        bool saving=false;
        var save=AsyncButton("Save recipient", async () =>
        {
            if(saving)return;
            if(network.SelectedValue==null){Invalid(network,networkError,"Choose a network.");return;}
            if (asset.SelectedValue is not RecipientAsset selected) { Notice("Choose an asset."); return; }
            string label=name.Text.Trim(),destination=address.Text.Trim();
            if(label.Length==0){Invalid(name,nameError,"Name is required.");return;}
            if(label.Any(c=>char.IsControl(c)||c is >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069')){Invalid(name,nameError,"Remove control characters from the name.");return;}
            if(destination.Length==0){Invalid(address,addressError,"Address is required.");return;}
            saving=true;
            try
            {
                var validation=await ReadCore(new(){["action"]="validate_address",["network"]=selected.Network,["address"]=destination,["recipient"]=true},CancellationToken.None);
                if(!ReferenceEquals(origin,PageHost.Content)||label!=name.Text.Trim()||destination!=address.Text.Trim()||!Equals(selected,asset.SelectedValue))return;
                if(validation["valid"]?.GetValue<bool>()!=true)
                {
                    Invalid(address,addressError,Text(validation["code"]) switch {
                        "RECIPIENT_BURN_ADDRESS"=>"This is a recognized burn address.",
                        "ADDRESS_CHECKSUM_INVALID"=>"The address checksum does not match. Check the entire address.",
                        _=>$"Enter a valid {NetworkLabel(selected.Network)} address."
                    });return;
                }
                var comparison=selected.Network is "ethereum" or "base" or "arbitrum"?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal;
                var duplicate=recipients.Entries.FirstOrDefault(e=>e.Id!=entry?.Id&&e.Asset.Matches(selected)&&string.Equals(e.Address,destination,comparison));
                if(duplicate!=null){Invalid(address,addressError,$"This address is already saved as {duplicate.Name}.");return;}
                var result = await Run(new() { ["action"] = "save_recipient", ["id"] = entry?.Id, ["expected_revision"] = revision, ["recipient"] = JsonSerializer.SerializeToNode(new { name=label, asset=selected, address=destination }, RecipientJson) },notifyFailure:false);
                if(result==null){if(!lastOperationCancelled&&ReferenceEquals(origin,PageHost.Content))Invalid(address,addressError,lastOperationFailure??"The recipient could not be saved.");return;}
                addressBookView=null;selectedContact=Guid.Parse(Text(result["id"]));contactSearch="";contactNetwork="all";Navigate("address_book");
            }
            finally{saving=false;}
        }, true);
        var actions = new WrapPanel { Margin = VerticalBlockPanel.Before };
        save.Margin = new Thickness(0);
        actions.Children.Add(Compact(save));
        if (entry != null)
        {
            var cancel = Compact(ActionButton("Cancel", () => Navigate("address_book")));
            cancel.Margin = new Thickness(8, 0, 0, 0);
            actions.Children.Add(cancel);
        }
        panel.Children.Add(actions);
        body.Children.Add(Card(panel));
    }
    private async Task SendToContact(SavedRecipient entry)
    {
        var matches = records.Where(kv => AssetOf(kv.Value).Matches(entry.Asset)).ToArray();
        if (matches.Length == 1 && AssignedRole(matches[0].Value)=="") { selectedId = matches[0].Key; await OpenSendCrypto(entry); return; }
        var body = FormBody("Choose sending wallet", "Select the wallet that will fund this payment."); returnPage = "address_book";
        if (matches.Length == 0) { body.Children.Add(Card(T("No wallet matches this recipient's asset and network. Create or add a compatible key first."))); body.Children.Add(ActionButton("Create key", () => Navigate("create"), true)); return; }
        await ShowSendingWalletChooser(entry,matches);
    }
}
