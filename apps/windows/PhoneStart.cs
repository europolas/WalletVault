using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;

namespace WalletVault;

public partial class MainWindow
{
    // Discover devices before opening a protected operation. The approval flow
    // takes over polling only after the user starts with a specific device.
    private void BindPhoneStart(WizardFlowPage wizard, Func<UsbTarget,Task> run,
        PasswordBox? password = null, CancellationToken lifetime = default, Task? approval = null)
    {
        var devices = wizard.UsbDevices;
        string hint = wizard.PhoneHint.Text;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        CancellationTokenSource? discovery = null;
        bool started = false, scanning = false;
        Button start = null!;
        start = Compact(AsyncButton("Start", Start, true));
        wizard.SetPhoneStart(start);
        if (password != null)
        {
            start.IsDefault = true;
            password.PasswordChanged += (_, _) => Update();
        }
        void Update()
        {
            if (started) return;
            bool available = approval?.IsCompleted != true && !lifetime.IsCancellationRequested && !wizard.NavigationUnlocked;
            wizard.Refresh.IsEnabled = available && !scanning;
            devices.IsEnabled = available && devices.HasItems;
            start.IsEnabled = available && devices.SelectedItem is UsbTarget &&
                (password == null || WizardFlowPage.HasPassword(password));
        }

        async Task Refresh()
        {
            if (approval?.IsCompleted == true || started || scanning || discovery == null || discovery.IsCancellationRequested) return;
            var token = discovery.Token;
            scanning = true;
            Update();
            try
            {
                if (testing) devices.SetTargets(approvalTargetForTest is {} item ? [item] : []);
                else
                {
                    using var exchange = new UsbExchange();
                    var targets = await exchange.Targets(token);
                    if (!started && !token.IsCancellationRequested)
                    {
                        wizard.PhoneHint.Text = hint;
                        devices.SetTargets(targets);
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (started || token.IsCancellationRequested) return;
                devices.SetTargets([]);
                wizard.PhoneHint.Text = "Device discovery unavailable. Reconnect in File transfer mode and select Refresh.";
            }
            finally { scanning = false; Update(); }
        }

        async Task Start()
        {
            if ((busy && approval == null) || approval?.IsCompleted == true || started || !start.IsEnabled || lifetime.IsCancellationRequested ||
                devices.SelectedItem is not UsbTarget target) return;
            started = true;
            timer.Stop();
            start.IsEnabled = devices.IsEnabled = wizard.Refresh.IsEnabled = false;
            start.Content = "Started";
            AutomationProperties.SetName(start, "Started");
            try { await run(target); }
            finally
            {
                if (approval?.IsCompleted != true && !wizard.NavigationUnlocked && !lifetime.IsCancellationRequested &&
                    ReferenceEquals(PageHost.Content, wizard) && !(wizard.StableSteps && pinChangeReceiptVerified))
                {
                    started = false;
                    start.Content = "Start";
                    AutomationProperties.SetName(start, "Start");
                    Update();
                    if (wizard.IsLoaded) { timer.Start(); await Refresh(); }
                }
            }
        }

        void Load()
        {
            if (discovery != null) return;
            discovery = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            if (!started) { timer.Start(); _ = Refresh(); }
        }
        wizard.Loaded += (_, _) => Load();
        wizard.Unloaded += (_, _) =>
        {
            timer.Stop();
            discovery?.Cancel();
            discovery?.Dispose();
            discovery = null;
        };
        timer.Tick += async (_, _) => await Refresh();
        wizard.Refresh.Click += async (_, _) => await Refresh();
        devices.SelectionChanged += (_, _) => Update();
        if (lifetime.CanBeCanceled)
            lifetime.Register(() => Dispatcher.InvokeAsync(() => { timer.Stop(); Update(); }));
        Update();
        if (wizard.IsLoaded) Load();
    }
}
