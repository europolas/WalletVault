using System.Windows;
using System.Security.Principal;
namespace WalletVault;

internal static class Program
{
    internal static void UiStage(string name){if(Environment.GetCommandLineArgs().Contains("--ui-smoke-test"))File.WriteAllText(Path.Combine(AppContext.BaseDirectory,"ui-wpf-stage.txt"),name);}
    [STAThread]
    static void Main(string[] args)
    {
        bool smokeTest=args.Contains("--ui-smoke-test");
        bool openNotification=args.Contains("--open-notification");
        if(!smokeTest)TransactionToast.SetCurrentProcessExplicitAppUserModelID(TransactionToast.AppId);
        // Use a stable machine-wide name before initializing any profile or node.
        bool ownsMachineSlot = true;
        Mutex? machineSlot = null;
        if (!smokeTest)
        {
            try { machineSlot = new Mutex(false, @"Global\WalletVault.Desktop.SingleInstance", out ownsMachineSlot); }
            catch (UnauthorizedAccessException) { ownsMachineSlot = false; }
        }
        using var instance = machineSlot;
        bool firstInSession = true;
        using var identity = smokeTest ? null : WindowsIdentity.GetCurrent();
        string userScope=identity?.User?.Value??"";
        string activationName = @"Local\WalletVault.Activate." + userScope;
        string notificationActivationName = activationName+".Notification";
        if (!ownsMachineSlot)
        {
            // A different Windows session may own the machine slot. Only the
            // same user's interactive session can receive its activation event.
            EventWaitHandle? existing = null;
            try { EventWaitHandle.TryOpenExisting(openNotification?notificationActivationName:activationName, out existing); existing?.Set(); }
            catch (UnauthorizedAccessException) { }
            finally { existing?.Dispose(); }
            return;
        }
        using var activation = smokeTest ? null : new EventWaitHandle(false, EventResetMode.AutoReset,
            activationName, out firstInSession);
        if (!firstInSession) { activation!.Set(); return; }
        using var notificationActivation=smokeTest?null:new EventWaitHandle(false,EventResetMode.AutoReset,notificationActivationName);

        // Explicit isolated UI QA may run in a disconnected interactive VPS
        // session with no enumerated display. Let WPF draw those test views;
        // normal launches and native sensitive-window capture policy stay as
        // configured. An external fixture is still required before profile I/O.
        if(smokeTest)AppContext.SetSwitch("Switch.System.Windows.Media.ShouldRenderEvenWhenNoDisplayDevicesAreAvailable",true);
        FluentTheme.CaptureRegionalCulture();
        System.Globalization.CultureInfo.DefaultThreadCurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("en-US");
        System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("en-US");
        UiStage("app initialize");
        var app = new App { ShutdownMode = ShutdownMode.OnMainWindowClose };
        app.InitializeComponent();UiStage("app initialized");
        // Official WPF Fluent controls, shipped in the self-contained .NET runtime.
#pragma warning disable WPF0001 // ThemeMode is version-pinned to .NET 10; isolated here and in FluentTheme.
        app.ThemeMode = ThemeMode.Light;
#pragma warning restore WPF0001
        app.DispatcherUnhandledException += (_, e) =>
        {
            // Never serialize exception payloads that might include user input.
            if (app.MainWindow is MainWindow main)
                main.ShowInterfaceFailure(e.Exception);
            e.Handled = e.Exception is not OutOfMemoryException;
        };
        UiStage("window initialize");
        MainWindow window;
        try {window=new MainWindow(args);}
        catch(Exception error)when(smokeTest&&error is not OutOfMemoryException){File.WriteAllText(Path.Combine(AppContext.BaseDirectory,"ui-wpf-error.txt"),"Synthetic UI initialization failed: "+error.GetType().Name+". No user profile was opened.");Environment.ExitCode=2;return;}
        var activationWait=activation==null?null:ThreadPool.RegisterWaitForSingleObject(activation,
            (_,_)=>window.RequestTrayOpen(),null,Timeout.Infinite,false);
        var notificationWait=notificationActivation==null?null:ThreadPool.RegisterWaitForSingleObject(notificationActivation,
            (_,_)=>window.RequestTransactionNotificationOpen(),null,Timeout.Infinite,false);
        if(openNotification)window.Loaded+=(_,_)=>window.RequestTransactionNotificationOpen();
        try{UiStage("window initialized");app.Run(window);}
        finally{activationWait?.Unregister(null);notificationWait?.Unregister(null);}
    }
}
