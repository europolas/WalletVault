using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace WalletVault;

public partial class MainWindow
{
    private async Task CheckQaV66(Action<string> capture, int dpi)
    {
        if (dpi is not (96 or 168)) return;
        bool oldDark = FluentTheme.Dark;
        var original = (masterPasswordConfigured, paired, offlineCreationAvailable, standardProtection);
        var padding = (Thickness)FindResource("StandardCardPadding");
        async Task Layout() => await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ApplicationIdle);
        async Task Open(string target) { Navigate(target); await navigationTask; await Layout(); }
        Button ButtonNamed(DependencyObject root, string caption) => Descendants(root).OfType<Button>()
            .Single(button => AutomationProperties.GetName(button) == caption);
        Border NamedCard(string sector) => Descendants(ContentHost).OfType<Border>()
            .Single(border => AutomationProperties.GetName(border) == sector + " summary");
        Grid Surface(Border card, string action)
        {
            var button = ButtonNamed(card, action);
            return (Grid)((Grid)button.Parent).Parent;
        }
        void StandardCard(Border card)
        {
            if (card.Padding != padding) throw new InvalidOperationException("P303: inconsistent content padding on " + PageTitle.Text);
        }
        void SharedPagePadding()
        {
            var scroll = (ScrollViewer)ContentHost.Content;
            if (scroll.Padding != new Thickness(0) || Math.Abs(scroll.TranslatePoint(new Point(), AppContent).X) > 1)
                throw new InvalidOperationException("P303: page content has an extra left inset on " + PageTitle.Text);
        }
        try
        {
            foreach (bool dark in new[] { false, true })
            {
                FluentTheme.Apply(this, dark, false);
                string suffix = (dark ? "dark-" : "light-") + dpi;
                masterPasswordConfigured = paired = offlineCreationAvailable = standardProtection = false;
                foreach (string target in new[] { "create", "import" })
                {
                    await Open(target);
                    SharedPagePadding();
                    var setup = Descendants(ContentHost).OfType<Border>().Single(border => Equals(border.Style, FindResource("Card")));
                    StandardCard(setup);
                    var button = ButtonNamed(ContentHost, "Security");
                    if (button.HorizontalAlignment != HorizontalAlignment.Left || button.ActualWidth >= setup.ActualWidth / 2 ||
                        !Equals(button.Style, FindResource("Primary")) ||
                        Math.Abs(button.TranslatePoint(new Point(), ContentHost).X - setup.TranslatePoint(new Point(), ContentHost).X) > 1)
                        throw new InvalidOperationException("P302: the Security action is not a left-aligned compact primary action.");
                    capture("v66-" + target + "-setup-" + suffix);
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await navigationTask;
                    await Layout();
                    if (PageTitle.Text != "Security") throw new InvalidOperationException("P302: Security button did not navigate.");
                }
                var pc = NamedCard("PC");
                var phone = NamedCard("Phone");
                var disabled = (Brush)FindResource("LoginDisabledButtonBrush");
                if (!ReferenceEquals(Surface(pc, "Change password").Background, disabled) ||
                    !ButtonNamed(pc, "Change password").IsEnabled || Surface(pc, "Move profile").Background != null ||
                    !ReferenceEquals(Surface(phone, "Change phone PIN").Background, disabled) || ButtonNamed(phone, "Change phone PIN").IsEnabled)
                    throw new InvalidOperationException("P301: Security row shading does not match setup availability.");
                capture("v66-security-pending-" + suffix);

                masterPasswordConfigured = paired = offlineCreationAvailable = true;
                await Open("phone");
                pc = NamedCard("PC");
                phone = NamedCard("Phone");
                var pairedPhone = ButtonNamed(phone, "Change phone PIN");
                var pin = Surface(phone, "Change phone PIN");
                if (!pairedPhone.IsEnabled || pin.Background != null || Surface(pc, "Change password").Background != null)
                    throw new InvalidOperationException("P301: active Security rows kept an unavailable background.");
                pairedPhone.IsEnabled = false;
                if (!ReferenceEquals(pin.Background, disabled)) throw new InvalidOperationException("P301: disabling an existing row did not update its background.");
                pairedPhone.IsEnabled = true;
                if (pin.Background != null) throw new InvalidOperationException("P301: enabling an existing row did not clear its background.");
                capture("v66-security-ready-" + suffix);

                foreach (string target in new[] { "backups", "about", "settings", "appearance", "fiat", "providers" })
                {
                    await Open(target);
                    SharedPagePadding();
                    if (target == "settings")
                    {
                        var settings = ButtonNamed(ContentHost, "Display currency");
                        if (settings.Padding.Left != padding.Left || settings.Padding.Right != padding.Right)
                            throw new InvalidOperationException("P303: Settings rows do not share the card inset.");
                    }
                    else StandardCard(Descendants(ContentHost).OfType<Border>().First(border => Equals(border.Style, FindResource("Card"))));
                    capture("v66-" + target + "-" + suffix);
                }
                await Open("create");
                var createWizard = (WizardFlowPage)ContentHost.Content;
                StandardCard(createWizard.StepCard);
                if (createWizard.GetStepContent(0) is not CreateKeyView)
                    throw new InvalidOperationException("P303: Create key form is missing from the shared step card.");
                capture("v66-create-ready-" + suffix);
                await Open("import");
                var import = (WizardFlowPage)ContentHost.Content;
                var importCards = Descendants(import.GetStepContent(0)!).OfType<Border>()
                    .Where(border => Equals(border.Style, FindResource("Card"))).ToArray();
                if (importCards.Length != 2) throw new InvalidOperationException("P303: the Add keys form lost its input cards.");
                foreach (var card in importCards) StandardCard(card);
                capture("v66-import-ready-" + suffix);

                await Open("help");
                var topics = Descendants(ContentHost).OfType<ListBox>().Single();
                if (topics.Margin != new Thickness(0)) throw new InvalidOperationException("P289: Help topics gained an extra inset.");
                capture("v66-help-" + suffix);
                await Open("starter");
                foreach (var name in new[] { "Starter checklist", "Selected step instructions" })
                {
                    var reader = Descendants(ContentHost).OfType<ScrollViewer>().Single(scroll => AutomationProperties.GetName(scroll) == name);
                    if (((FrameworkElement)reader.Content).Margin != (name=="Starter checklist" ? new Thickness(0) : padding))
                        throw new InvalidOperationException("P303: Starter guide reader has inconsistent padding.");
                }
                capture("v66-starter-" + suffix);
                await Open("address_book");
                StandardCard(((AddressBookView)ContentHost.Content).EmptyCard);
                capture("v66-address-book-" + suffix);
                ShowRecipientEditor(null);
                await Layout();
                StandardCard(Descendants(ContentHost).OfType<Border>().First(border => Equals(border.Style, FindResource("Card"))));
                capture("v66-add-recipient-" + suffix);
                var message = ShowErrorPrompt("WalletVault", "Example of a standard information dialog.");
                await Layout();
                StandardCard(ErrorPromptCard);
                capture("v66-dialog-" + suffix);
                ErrorPromptOk.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await message;
                await Open("phone");
                ShowPcProtectionEditor("schedule_standard");
                await Layout();
                StandardCard((Border)FormDialogHost.Content);
                var factor = Descendants(FormDialogHost).OfType<AccessibleComboBox>().Single(box => AutomationProperties.GetName(box) == "Second factor");
                var clock = System.Diagnostics.Stopwatch.StartNew();
                factor.IsDropDownOpen = true;
                factor.UpdateLayout();
                double elapsed = clock.Elapsed.TotalMilliseconds;
                if (!factor.IsDropDownOpen || factor.Items.Count != 2)
                    throw new InvalidOperationException("P295: the Second factor list did not open.");
                System.IO.File.AppendAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "disclosure-v66-drop-down-ms.txt"),
                    suffix + ": " + elapsed.ToString("F2", System.Globalization.CultureInfo.InvariantCulture) + Environment.NewLine);
                factor.IsDropDownOpen = false;
                capture("v66-switch-protection-" + suffix);
                closeFormDialog!.Invoke();
                await Layout();
                await Open("settings");
                string moneroId = records.First(record => Network(record.Value) == "monero").Key;
                foreach (string role in new[] { "online", "offline" })
                {
                    ShowMoneroExchange(new() { Id = moneroId, Role = role });
                    await Layout();
                    string next = role == "online" ? "Start session…" : "Prepare this PC";
                    if (!ButtonNamed(ContentHost, next).IsEnabled ||
                        !Descendants(ContentHost).OfType<FrameworkElement>().Any(row =>
                            AutomationProperties.GetName(row).StartsWith("Step 4 of 4:", StringComparison.Ordinal)))
                        throw new InvalidOperationException("P292: missing shared Monero step or role action.");
                    capture("v66-monero-" + role + "-" + suffix);
                }
            }
        }
        finally
        {
            (masterPasswordConfigured, paired, offlineCreationAvailable, standardProtection) = original;
            FluentTheme.Apply(this, oldDark, false);
            await Open("wallets");
        }
    }
}
