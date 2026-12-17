using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Xml.Linq;
using System.Windows.Threading;
using Microsoft.Win32;
using Windows.UI.Notifications;

namespace WalletVault;

internal enum NotificationDelivery { Shown, Suppressed, Unavailable }
internal readonly record struct ToastResult(NotificationDelivery Delivery,int? HResult=null);

internal sealed class TransactionToast(Dispatcher dispatcher, Action openTransactions, bool test = false) : IDisposable
{
    internal const string AppId = "WalletVault.Desktop";
    private const string Protocol = "walletvault-notification";
    private static readonly Guid ToastActivator = new("dd22963a-32cd-412e-a011-11a545cd7af2");
    private const string Group = "transactions";
    private static readonly TimeSpan Retention = TimeSpan.FromDays(3);
    private const int TrackedNotifications = 128;
    private string SenderId => test ? AppId + ".Qa0372" : AppId;
    private string ProtocolName=>test?Protocol+"-qa0372":Protocol;
    private string RegistrationPath => @"Software\Classes\AppUserModelId\" + SenderId;
    private ToastNotifier? notifier;
    private bool registered;
    private readonly List<ToastNotification> notifications = [];
    internal NotificationSetting? Setting
    {
        get { try{return notifier?.Setting;}catch(COMException){return null;} }
    }
    internal string? TestFailure { get; private set; }
    internal bool IsInNotificationCenter(string tag) =>
        ToastNotificationManager.History.GetHistory(SenderId).Any(toast => toast.Group == Group && toast.Tag == tag);

    internal DateTimeOffset? NotificationExpiryForTest(string tag) =>
        test ? ToastNotificationManager.History.GetHistory(SenderId)
            .FirstOrDefault(toast => toast.Group == Group && toast.Tag == tag)?.ExpirationTime : null;

    internal static NotificationDelivery? DeliveryForSetting(NotificationSetting setting) => setting switch
    {
        NotificationSetting.Enabled => null,
        NotificationSetting.DisabledByManifest => NotificationDelivery.Unavailable,
        _ => NotificationDelivery.Suppressed,
    };

    private bool WindowsNotificationsAreBlocked()
    {
        const string pushSettings = @"Software\Microsoft\Windows\CurrentVersion\PushNotifications";
        const string policy = @"Software\Policies\Microsoft\Windows\CurrentVersion\PushNotifications";
        return Registry.GetValue(@"HKEY_CURRENT_USER\" + pushSettings, "ToastEnabled", null) is 0
            || Registry.GetValue(@"HKEY_CURRENT_USER\" + pushSettings + @"\Settings\" + SenderId, "Enabled", null) is 0
            || Registry.GetValue(@"HKEY_CURRENT_USER\" + policy, "NoToastApplicationNotification", null) is 1
            || Registry.GetValue(@"HKEY_LOCAL_MACHINE\" + policy, "NoToastApplicationNotification", null) is 1;
    }

    internal async Task<ToastResult> TryShow(string tag, string title, string message,CancellationToken cancel)
    {
        string step = "shortcut";
        ToastNotification? submitted = null;
        try
        {
            // Unpackaged senders can fail before the WinRT Settings property
            // is available. Honor explicit Windows opt-outs before fallback.
            if (WindowsNotificationsAreBlocked()) return new(NotificationDelivery.Suppressed);
            if (notifier == null)
            {
                if (!registered)
                {
                    using var registration = Registry.CurrentUser.CreateSubKey(RegistrationPath);
                    registration.SetValue("DisplayName", test ? "WalletVault QA" : "WalletVault");
                    registration.SetValue("CustomActivator",ToastActivator.ToString("B"));
                    RegisterShortcut();
                    registered = true;
                }
                step = "notifier";
                notifier = ToastNotificationManager.CreateToastNotifier(SenderId);
            }
            step = "settings";
            try
            {
                if (DeliveryForSetting(notifier.Setting) is {} blocked) return new(blocked);
            }
            catch(COMException error) when(error.HResult==unchecked((int)0x80070490))
            {
                // A new portable sender may not have a settings entry yet.
                // Its registry policy was checked above. Require history proof.
            }
            step = "content";
            var xml = new Windows.Data.Xml.Dom.XmlDocument();
            xml.LoadXml(new XElement("toast", new XAttribute("activationType","protocol"),
                new XAttribute("launch",ProtocolName+":transactions"), new XElement("visual",
                new XElement("binding", new XAttribute("template", "ToastGeneric"),
                    new XElement("text", title), new XElement("text", message)))).ToString(SaveOptions.DisableFormatting));
            var toast = new ToastNotification(xml)
            {
                Tag = tag, Group = Group, ExpirationTime = DateTimeOffset.UtcNow + Retention,
            };
            toast.Activated += (_, _) => dispatcher.InvokeAsync(openTransactions);
            var failure = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            toast.Failed += (_,args) => failure.TrySetResult(args.ErrorCode.HResult);
            step = "show";
            submitted = toast;
            notifier.Show(toast);
            notifications.RemoveAll(previous => previous.ExpirationTime <= DateTimeOffset.UtcNow);
            notifications.Add(toast);
            if (notifications.Count > TrackedNotifications) notifications.RemoveAt(0);
            step = "history";
            for (int attempt = 0; attempt < 20; attempt++)
            {
                if (failure.Task.IsCompletedSuccessfully)
                    return AbandonSubmittedToast(toast, failure.Task.Result);
                if (IsInNotificationCenter(tag)) return new(NotificationDelivery.Shown);
                await Task.Delay(250, cancel);
            }
            if (IsInNotificationCenter(tag)) return new(NotificationDelivery.Shown);
            var outcome = AbandonSubmittedToast(toast, unchecked((int)0x800705B4));
            return WindowsNotificationsAreBlocked() ? outcome with { Delivery = NotificationDelivery.Suppressed } : outcome;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            if (submitted != null) AbandonSubmittedToast(submitted, unchecked((int)0x800704C7));
            throw;
        }
        catch (Exception error) when (error is COMException or IOException or UnauthorizedAccessException or
            InvalidOperationException or ArgumentException or System.Security.SecurityException)
        {
            if (test) TestFailure = $"{step}: {error.GetType().Name} 0x{error.HResult:X8}";
            var result = submitted == null ? new ToastResult(NotificationDelivery.Unavailable, error.HResult)
                : AbandonSubmittedToast(submitted, error.HResult);
            notifier = null;
            return result;
        }
    }

    private ToastResult AbandonSubmittedToast(ToastNotification toast, int error)
    {
        if (notifier == null) return new(NotificationDelivery.Suppressed, error);
        // Once Show was called, hand off to the tray only after withdrawing this
        // exact toast. If withdrawal fails, it can still arrive through Windows.
        try
        {
            notifier.Hide(toast);
            ToastNotificationManager.History.Remove(toast.Tag, toast.Group, SenderId);
            notifications.Remove(toast);
            return new(NotificationDelivery.Unavailable, error);
        }
        catch (Exception failure) when (failure is COMException or InvalidOperationException or UnauthorizedAccessException)
        {
            return new(NotificationDelivery.Suppressed, failure.HResult);
        }
    }

    internal void Withdraw()
    {
        if (notifier != null)
        {
            foreach (var toast in notifications)
                try { notifier.Hide(toast); } catch (COMException) { }
            try { ToastNotificationManager.History.RemoveGroup(Group, SenderId); } catch (COMException) { }
        }
        notifications.Clear();
    }

    public void Dispose()
    {
        if (test)
        {
            Withdraw();
            try { File.Delete(ShortcutPath(SenderId)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            try { Registry.CurrentUser.DeleteSubKey(RegistrationPath, false); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\"+ProtocolName,false); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private static string ShortcutPath(string senderId)
    {
        string folder = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        if (string.IsNullOrEmpty(folder)) throw new IOException("Windows Start menu is unavailable.");
        return Path.Combine(folder, senderId == AppId ? "WalletVault notifications.lnk" : senderId + ".lnk");
    }

    private void RegisterShortcut()
    {
        string shortcut = ShortcutPath(SenderId);
        Directory.CreateDirectory(Path.GetDirectoryName(shortcut)!);
        string launcher = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "WalletVault.exe"));
        if (!File.Exists(launcher)) launcher = Environment.ProcessPath ?? throw new IOException("WalletVault executable is unavailable.");
        using(var protocol=Registry.CurrentUser.CreateSubKey(@"Software\Classes\"+ProtocolName))
        {
            protocol.SetValue("","URL:WalletVault notification");
            protocol.SetValue("URL Protocol","");
            using var command=protocol.CreateSubKey(@"shell\open\command");
            command.SetValue("",$"\"{launcher}\" --open-notification");
        }
        object link = new ShellLink();
        try
        {
            var shortcutLink = (IShellLink)link;
            Marshal.ThrowExceptionForHR(shortcutLink.SetPath(launcher));
            var store = (IPropertyStore)link;
            var property = new Guid("9f4c2855-9f79-4b39-a8d0-e1d42de1d5f3");
            var name = new PropertyKey(property, 5);
            var activation = new PropertyKey(property, 26);
            var value = new PropVariant { Type = 31, Pointer = Marshal.StringToCoTaskMemUni(SenderId) };
            var clsid = new PropVariant { Type = 72, Pointer = Marshal.AllocCoTaskMem(16) };
            try
            {
                Marshal.StructureToPtr(ToastActivator,clsid.Pointer,false);
                Marshal.ThrowExceptionForHR(store.SetValue(ref name, ref value));
                Marshal.ThrowExceptionForHR(store.SetValue(ref activation, ref clsid));
                Marshal.ThrowExceptionForHR(store.Commit());
                ((IPersistFile)link).Save(shortcut, true);
                SHChangeNotify(0x00002000, 0x0005 | 0x2000, shortcut, IntPtr.Zero);
                VerifyShortcut(shortcut, name, activation);
            }
            finally { Marshal.FreeCoTaskMem(value.Pointer);Marshal.FreeCoTaskMem(clsid.Pointer); }
        }
        finally { Marshal.FinalReleaseComObject(link); }
    }

    private void VerifyShortcut(string shortcut,PropertyKey name,PropertyKey activation)
    {
        object link=new ShellLink();
        try
        {
            ((IPersistFile)link).Load(shortcut,0);
            var store=(IPropertyStore)link;
            Marshal.ThrowExceptionForHR(store.GetValue(ref name,out var appId));
            try
            {
                if(appId.Type!=31||Marshal.PtrToStringUni(appId.Pointer)!=SenderId)
                    throw new IOException("Windows shortcut has an unexpected application ID.");
            }
            finally{PropVariantClear(ref appId);}
            Marshal.ThrowExceptionForHR(store.GetValue(ref activation,out var clsid));
            try
            {
                if(clsid.Type!=72||clsid.Pointer==IntPtr.Zero||Marshal.PtrToStructure<Guid>(clsid.Pointer)!=ToastActivator)
                    throw new IOException("Windows shortcut has an unexpected notification activator.");
            }
            finally{PropVariantClear(ref clsid);}
        }
        finally{Marshal.FinalReleaseComObject(link);}
    }

    // Tell Explorer about the per-user shortcut before the first notification.
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(uint eventId, uint flags, string item, IntPtr secondary);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    internal static extern int SetCurrentProcessExplicitAppUserModelID(string appId);
    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant value);

    [ComImport, Guid("00021401-0000-0000-c000-000000000046")]
    private class ShellLink { }

    [ComImport, Guid("000214f9-0000-0000-c000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLink
    {
        void GetPath(); void GetIDList(); void SetIDList(); void GetDescription(); void SetDescription();
        void GetWorkingDirectory(); void SetWorkingDirectory(); void GetArguments(); void SetArguments();
        void GetHotkey(); void SetHotkey(); void GetShowCmd(); void SetShowCmd(); void GetIconLocation();
        void SetIconLocation(); void SetRelativePath(); void Resolve();
        [PreserveSig] int SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PropertyKey(Guid format, uint id)
    {
        public Guid Format = format;
        public uint Id = id;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public IntPtr Pointer;
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        void GetCount(); void GetAt();
        [PreserveSig] int GetValue(ref PropertyKey key,out PropVariant value);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int Commit();
    }
}
