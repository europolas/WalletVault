using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace WalletVault;

public partial class MainWindow
{
    private async Task CheckSecurityHandoffLayout(int dpi, Action<string> capture)
    {
        var nav = new[] { NavWallets, NavAddressBook, NavTransactions, NavBackups, NavPhone, NavStarter, NavAbout, NavHelp, NavSettings };
        string[] labels = ["Wallets", "Address book", "Transactions", "Backups", "Security", "Starter guide", "About", "Help", "Settings"];
        string[] names = ["Change password", "Move profile", "Lock settings", "Change pairing", "Change phone PIN", "Change phone", "Show recovery phrase"];
        string[] files = ["pc-password", "profile-location", "application-lock", "pairing-type", "pin", "change-phone", "recovery-phrase"];
        var oldUsb = FluentTheme.UseUsbFiles;
        string prefix = "v28-dpi" + dpi + "-";
        Task Layout() => Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ContextIdle).Task;
        Rect Bounds(FrameworkElement element)
        {
            var scale = VisualTreeHelper.GetDpi(Workspace).DpiScaleY;
            var rect = element.TransformToAncestor(Workspace).TransformBounds(new Rect(element.RenderSize));
            return new Rect(Math.Round(rect.X * scale), Math.Round(rect.Y * scale), Math.Round(rect.Width * scale), Math.Round(rect.Height * scale));
        }
        void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        void Escape() => RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(this)!, 0, Key.Escape)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent });
        Button GetButton(DependencyObject root, string name) => Descendants(root).OfType<Button>().Single(b => AutomationProperties.GetName(b) == name);
        Button DialogClose() => Descendants(FormDialogHost).OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Close" && !Equals(b.Content, "Close"));
        void VerifyHome()
        {
            if (page != "phone" || PageTitle.Text != "Security" || ContentHost.Content is not ScrollViewer scroll ||
                AutomationProperties.GetName(scroll) != "PC and Phone status" || nav.Any(button => !button.IsEnabled))
                throw new InvalidOperationException("The wizard exit did not restore Security home and navigation.");
        }
        try
        {
            FluentTheme.SetFileTransport(true, false);
            Navigate("phone"); await Layout(); VerifyHome();
            Rect homeTitle = Bounds(PageTitle);
            Rect[] chrome = nav.Select(Bounds).Append(Bounds(FooterArea)).ToArray();
            for (int i = 0; i < nav.Length; i++)
                if (nav[i].ToolTip != null || ToolTipService.GetIsEnabled(nav[i]) || AutomationProperties.GetName(nav[i]) != labels[i])
                    throw new InvalidOperationException("Redundant nav tooltip or missing accessible name for " + labels[i]);
            capture(prefix + "security-home");
            for (int i = 0; i < names.Length; i++)
            {
                foreach (bool escape in new[] { false, true })
                {
                    Click(GetButton(ContentHost, names[i])); await Layout();
                    if(files[i] is "profile-location" or "application-lock")
                    {
                        if(!FormDialogOverlay.IsVisible||nav.Any(button=>button.IsEnabled)||
                            !nav.Select(Bounds).Append(Bounds(FooterArea)).SequenceEqual(chrome))
                            throw new InvalidOperationException("The Security modal moved or uncovered the app chrome.");
                        if(!escape)capture(prefix+files[i]);
                        if(escape)Escape();else Click(DialogClose());
                        await Layout();VerifyHome();
                        continue;
                    }
                    if (files[i] == "pairing-type")
                    {
                        if (PageTitle.Text != "Change phone pairing type" || !BackButton.IsVisible)
                            throw new InvalidOperationException("Missing pairing editor.");
                        if (escape) Escape();
                        else { capture(prefix + files[i]); Click(BackButton); }
                        await Layout();
                        VerifyHome();
                        continue;
                    }
                    if (ContentHost.Content is not WizardFlowPage wizard || !wizard.Back.IsVisible ||
                        PageHeading.IsVisible || nav.Any(button => button.IsEnabled) ||
                        Descendants(wizard).OfType<Button>().Any(b => names.Contains(AutomationProperties.GetName(b))))
                        throw new InvalidOperationException("Security did not open a standalone wizard for " + names[i]);
                    var stepCard = (Border)VisualTreeHelper.GetParent(VisualTreeHelper.GetParent(wizard.Steps));
                    var width = Bounds(stepCard).Width / VisualTreeHelper.GetDpi(Workspace).DpiScaleX;
                    if (width < 620 || Math.Abs(Bounds(wizard.Title).Top-homeTitle.Top)>1 ||
                        wizard.PageScroll.ComputedHorizontalScrollBarVisibility == Visibility.Visible ||
                        !nav.Select(Bounds).Append(Bounds(FooterArea)).SequenceEqual(chrome))
                        throw new InvalidOperationException($"Security layout changed at {dpi} DPI for {names[i]}: width {width}, title {Bounds(wizard.Title).Top}, expected {homeTitle.Top}.");
                    if (!escape) capture(prefix + files[i]);
                    if (files[i] == "recovery-phrase")
                    {
                        var refresh = wizard.Refresh;
                        var send = GetButton(wizard, "Start");
                        if (Descendants(wizard).OfType<Button>().Any(b => AutomationProperties.GetName(b)=="Done") ||
                            !Equals(refresh.Content,"Refresh") || !send.IsVisible ||
                            Math.Abs(refresh.ActualHeight - wizard.UsbDevices.ActualHeight) > 1)
                            throw new InvalidOperationException("Recovery actions are duplicated, wrapped, or misaligned.");
                        if (send.IsEnabled || !wizard.PhoneHint.IsVisible) throw new InvalidOperationException("Recovery requires a device.");
                    }
                    if (escape && files[i] == "pin" && IsActive)
                    {
                        if (!wizard.IsKeyboardFocusWithin || Keyboard.FocusedElement is not UIElement focused)
                            throw new InvalidOperationException("Change phone PIN requires a click before Escape.");
                        focused.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(this)!, 0, Key.Escape)
                            { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                    }
                    else if (escape) Escape(); else Click(wizard.Back);
                    await Layout(); VerifyHome();
                }
            }
            OpenActivityDestination("profile"); await Layout();
            Click(DialogClose()); await Layout(); VerifyHome();
            Navigate("providers"); await Layout();
            if (!BackButton.IsVisible || !BackButton.IsEnabled) throw new InvalidOperationException("Networks lost Back.");
            Click(BackButton); await Layout();
            if (page != "settings") throw new InvalidOperationException("Networks did not return to Settings.");

            Navigate("starter"); await Layout();
            double starterBottom = Bounds(starterWorkspace!.Children.OfType<Border>().Last()).Bottom;
            Navigate("help"); await Layout();
            var updated = Descendants(PageHeading).OfType<TextBlock>().Single(t => AutomationProperties.GetName(t)=="Help last updated");
            var card = (Border)ContentHost.Content;
            var divider = Descendants(card).OfType<Border>().Single(b => AutomationProperties.GetName(b)=="Help divider");
            if (Math.Abs(Bounds(updated).Top-Bounds(PageSubtitle).Top)>2 || Bounds(updated).Left < Bounds(PageSubtitle).Right ||
                Math.Abs(Bounds(card).Bottom-starterBottom)>1 || divider.Width!=1 || divider.ActualHeight<card.ActualHeight-3 ||
                !Descendants(card).OfType<TextBox>().Any(b => AutomationProperties.GetName(b)=="Search help"))
                throw new InvalidOperationException($"Help date or card geometry is wrong at {dpi} DPI.");
            capture(prefix + "help");
            var prior = FluentTheme.Dark;
            FluentTheme.Apply(this, true, false);
            await Layout(); capture(prefix + "help-dark");
            FluentTheme.Apply(this, prior, false);

            Navigate("settings"); ShowMoneroExchange(); await Layout();
            var expander = Descendants(ContentHost).OfType<Expander>().Single(e => AutomationProperties.GetName(e)=="Setup and step-by-step instructions");
            if (expander.Header is not TextBlock { TextWrapping: TextWrapping.NoWrap } header || header.ActualHeight>32 ||
                expander.Template.FindName("HeaderSite",expander) is not ToggleButton toggle || !toggle.IsVisible ||
                Math.Abs(toggle.ActualHeight - expander.MinHeight) > 1)
                throw new InvalidOperationException("Monero instructions header is not a single line.");
            capture(prefix + "monero");

            Navigate("wallets"); ShowActivityPanel("Activity"); await Layout();
            var filter = Descendants(activityPanel!).OfType<ComboBox>().Single(b => AutomationProperties.GetName(b) == "Activity filters");
            var activity = Descendants(activityPanel!).OfType<ScrollViewer>().FirstOrDefault(scroll => scroll.IsVisible && scroll.Content is StackPanel);
            var search = Descendants(activityPanel!).OfType<TextBox>().Single(b => AutomationProperties.GetName(b)=="Filter activity");
            Keyboard.Focus(search); await Layout();
            var before = Bounds(filter);
            var list = activity == null ? Rect.Empty : Bounds(activity);
            Keyboard.Focus(filter); await Layout();
            filter.IsDropDownOpen = true; await Layout();
            if (!filter.IsDropDownOpen || filter.Items.Count != 5 || Math.Abs(filter.ActualHeight - search.ActualHeight) > 1 || Bounds(filter) != before || (activity != null && Bounds(activity)!=list))
                throw new InvalidOperationException("Opening Activity Filters changed its layout.");
            Escape(); await Layout();
            if (filter.IsDropDownOpen || !filter.IsVisible)
                throw new InvalidOperationException("Escape should only close the Activity filter list.");
            Keyboard.Focus(filter); await Layout();
            if (Bounds(filter)!=before) throw new InvalidOperationException("Focusing Activity Filters changed its layout.");
            capture(prefix + "activity-filters");
            CloseActivityPanel();

            Navigate("phone"); ShowSecurityWorkspace("pin"); await Layout();
            var pin = (WizardFlowPage)PageHost.Content;
            // The viewport can follow the focused form. The final row grows to hold the password form. Its top and width must stay put.
            Rect[] PinPositions()
            {
                var rows = pin.Steps.Children.OfType<Grid>().Select(layer => (FrameworkElement)layer.Children[1]).ToArray();
                return new FrameworkElement[] { pin.Title, pin.Subtitle, pin.Back, pin.WizardHeader.CountdownLabel }
                    .Concat(rows).Select(element =>
                    {
                        var root = pin.WizardHeader.IsAncestorOf(element) ? pin : (Visual)pin.PageScroll.Content;
                        var bounds = element.TransformToAncestor(root).TransformBounds(new Rect(element.RenderSize));
                        if (element == rows[^1]) bounds.Height = 0;
                        return bounds;
                    }).ToArray();
            }
            var ready = PinPositions();
            void Unmoved()
            {
                if (!ready.SequenceEqual(PinPositions()) || ScrollViewer.GetHorizontalScrollBarVisibility(pin.PageScroll)==ScrollBarVisibility.Visible)
                    throw new InvalidOperationException($"PIN wizard moved at {dpi} DPI in step {pin.ActiveStep}: before {string.Join(";",ready)} after {string.Join(";",PinPositions())}.");
            }
            operation = new CancellationTokenSource();
            Task<string>? pending = null;
            try
            {
                var testTarget = new UsbTarget("Synthetic phone", "fixture-usb-device", true);
                pending = ShowQr(new JsonObject { ["purpose"]="change_pin", ["frames"]=new JsonArray(), ["remaining_ms"]=60000, ["response_transport"]="encrypted_usb_file" });
                await Layout(); Unmoved();
                if (!ReferenceEquals(pin, PageHost.Content)) throw new InvalidOperationException("PIN approval replaced its page.");
                capture(prefix + "pin-waiting-for-device");
                pin.MoveTo(1,"Waiting for phone",true); await Layout(); Unmoved();
                capture(prefix + "pin-waiting-for-phone");
                pin.MoveTo(2,"On your phone"); await Layout(); Unmoved();
                pin.MoveTo(3,"Verifying…",true); await Layout(); Unmoved();
                capture(prefix + "pin-verifying");
                operation.Cancel(); await IgnoreCancellation(pending); pending=null;
                operation.Dispose(); operation = new CancellationTokenSource();
                pin.UsbDevices.SetTargets([testTarget]); pin.UsbDevices.SelectedItem = testTarget;
                lastOperationActionForPinChange = true;
                pending = PromptWizardPassword(pin, new JsonObject { ["remaining_ms"]=60000 });
                // RevealFinalStep queues scrolling at ContextIdle after the password receives focus.
                await Layout();
                await Layout(); Unmoved();
                if (!Descendants(pin).OfType<TextBlock>().Any(t=>t.Text=="Phone saved the new PIN. Enter your PC password to finish.") ||
                    Descendants(pin).OfType<TextBlock>().Any(t=>t.Text==PinAlreadyChanged) || pin.UsbDevices.IsEnabled || pin.UsbDevices.SelectedItem as UsbTarget != testTarget ||
                    Bounds(pin.Steps).Bottom>Bounds(pin.PageScroll).Bottom)
                    throw new InvalidOperationException("PIN password instructions, device selection or final step are incorrect.");
                var confirm = GetButton(pin, "Confirm");
                if (Bounds(confirm).Bottom > Bounds(pin.PageScroll).Bottom)
                    throw new InvalidOperationException("PIN confirmation button is outside the minimum window.");
                capture(prefix + "pin-confirm-password");
                operation.Cancel(); await IgnoreCancellation(pending); pending=null;
                pin.MoveTo(pin.FinalStep+1,"Done"); pin.HideCountdown(); await Layout(); Unmoved();
                capture(prefix + "pin-done");
                Click(pin.Back); await Layout(); VerifyHome();
            }
            finally
            {
                operation?.Cancel(); if (pending != null) await IgnoreCancellation(pending);
                operation?.Dispose(); operation=null; lastOperationActionForPinChange=pinChangeReceiptVerified=false;
            }
            static async Task IgnoreCancellation(Task<string> task)
            {
                try { await task; } catch (OperationCanceledException) { }
            }
        }
        finally
        {
            CloseActivityPanel(); FluentTheme.SetFileTransport(oldUsb,false); Navigate("wallets");
        }
    }
}
