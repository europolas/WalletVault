using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
namespace WalletVault;

internal static partial class FluentTheme
{
    public static bool Dark
    {
        get; private set;
    }
    public static string Mode { get; private set; } = "light";
    public static string FiatCurrency {get;private set;}="USD";
    public static void SetFiatCurrency(string code,bool persist=true){FiatCurrency=FiatCurrencies.Valid(code)?code.ToUpperInvariant():"USD";if(persist)Save();}
    public static bool UseUsbFiles { get; private set; } = true;
    public static void SetFileTransport(bool enabled, bool persist = true)
    {
        UseUsbFiles = enabled;
        if(persist) Save();
    }
    public static bool CloseToTray{get;private set;}
    public static bool NotifyTransactions{get;private set;}
    public static void SetBackgroundOptions(bool close,bool notify,bool persist=true){CloseToTray=close;NotifyTransactions=notify;if(persist)Save();}
    private static string path = "";
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    public static void Initialize(Window window, bool testing)
    {
        path = testing ? Path.Combine(AppContext.BaseDirectory, "ui-test-appearance.json") : Path.Combine(CoreClient.DataRoot,"desktop","appearance.json");
        string mode = "light";SetBackgroundOptions(false,false,false);UseUsbFiles=true;FiatCurrency="USD";SetDateTimeFormats("system","system");SetRegionTypography(window,"Segoe UI",DefaultNavigationFontSize,"Segoe UI",14);SetTypography(window,100,14,"Segoe UI");SetWalletColumns(DefaultWalletColumns());SetTransactionColumns(DefaultTransactionColumns());
        try
        {
            if (File.Exists(path))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                mode = doc.RootElement.GetProperty("theme").GetString() ?? "light";ReadTypography(doc.RootElement,window);ReadDateTimeFormats(doc.RootElement);ReadWalletColumns(doc.RootElement);ReadTransactionColumns(doc.RootElement);
                if(doc.RootElement.TryGetProperty("fiat_currency",out var fiat))SetFiatCurrency(fiat.GetString()??"USD",false);
                SetBackgroundOptions(doc.RootElement.TryGetProperty("close_to_tray",out var close)&&close.ValueKind==JsonValueKind.True,doc.RootElement.TryGetProperty("notify_transactions",out var notify)&&notify.ValueKind==JsonValueKind.True,false);
                UseUsbFiles = !doc.RootElement.TryGetProperty("usb_files", out var usb) || usb.GetBoolean();
            }
        }
        catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException or InvalidOperationException) { }
        SetMode(window, mode, false);
    }
    public static void SetMode(Window window, string mode, bool persist = true)
    {
        Mode = mode is "dark" or "system" ? mode : "light";
        bool dark = Mode == "dark";
        if (Mode == "system")
        {
            using var settings = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            dark = settings?.GetValue("AppsUseLightTheme") is int value && value == 0;
        }
        Apply(window, dark, false);
        if (persist)
            Save();
    }
    private static void Save()
    {
        var bytes=JsonSerializer.SerializeToUtf8Bytes(new
        {
            theme = Mode,close_to_tray=CloseToTray,notify_transactions=NotifyTransactions,date_format=DateFormat,time_format=TimeFormat,
            usb_files=UseUsbFiles,fiat_currency=FiatCurrency,text_scale=TextScalePercent,
            font_size=BaseFontSize,font_family=FontFamilyName,navigation_font_family=NavigationFontFamilyName,
            navigation_font_size=NavigationFontSize,table_font_family=TableFontFamilyName,table_font_size=TableBaseFontSize,
            table_layout_version=2,wallet_columns=WalletColumns,transaction_columns=TransactionColumns
        });
        if(File.Exists(path)&&File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))return;
        ProfileSaveAudit.SaveLocal("appearance_settings",CoreClient.DataRoot,bytes.Length,
            ()=>RemoteProfileCrypto.AtomicLocal(path,bytes));
    }

    public static void Apply(Window window, bool dark, bool persist = true)
    {
        Dark = dark;
        window.FontFamily=new FontFamily(FontFamilyName);TextScale.Apply(window,TextScale.SystemFactor);
#pragma warning disable WPF0001
        var nativeTheme=dark ? ThemeMode.Dark : ThemeMode.Light;
        if(!Application.Current.ThemeMode.Equals(nativeTheme))Application.Current.ThemeMode=nativeTheme;
#pragma warning restore WPF0001
        string[] keys = ["Canvas", "Navigation", "Card", "Control", "Input", "Stroke", "Text", "SecondaryText", "Accent", "OnAccent", "Hover", "Selected"];
        string[] light = ["#F3F3F3", "#F3F3F3", "#FFFFFF", "#FBFBFB", "#FFFFFF", "#E5E5E5", "#1A1A1A", "#616161", "#0067C0", "#FFFFFF", "#EAEAEA", "#E5F1FB"];
        string[] night = ["#202020", "#202020", "#282828", "#333333", "#1F1F1F", "#404040", "#F5F5F5", "#C0C0C0", "#60CDFF", "#002C45", "#383838", "#304252"];
        for (int i = 0; i < keys.Length; i++)
        {
            var color = (Color)ColorConverter.ConvertFromString((dark ? night : light)[i]);
            if (SystemParameters.HighContrast)
                color = keys[i] switch
                {
                    "Text" or "SecondaryText" => SystemColors.WindowTextColor,
                    "Accent" or "Selected" => SystemColors.HighlightColor,
                    "OnAccent" => SystemColors.HighlightTextColor,
                    "Stroke" => SystemColors.WindowTextColor,
                    _ => SystemColors.WindowColor
                };
            window.Resources[keys[i] + "Brush"] = new SolidColorBrush(color);
        }
        window.Resources["RowSelectedBrush"] = SystemParameters.HighContrast ? SystemColors.HighlightBrush : new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark ? "#233A50" : "#EDF5FC"));
        window.Resources["DisabledTextBrush"] = SystemParameters.HighContrast ? SystemColors.GrayTextBrush :
            new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark ? "#858585" : "#8A8A8A"));
        window.Resources["ErrorBrush"]=SystemParameters.HighContrast?SystemColors.WindowTextBrush:new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark?"#FF99A4":"#C42B1C"));
        window.Resources["WarningBrush"]=SystemParameters.HighContrast?SystemColors.WindowTextBrush:new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark?"#FCE100":"#9D5D00"));
        window.Resources["SuccessBrush"] = SystemParameters.HighContrast ? SystemColors.WindowTextBrush : new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark ? "#6CCB5F" : "#0F7B0F"));
        void SecurityBrush(string name, string lightColor, string darkColor, Brush highContrast) =>
            window.Resources[name + "Brush"] = SystemParameters.HighContrast ? highContrast :
                new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark ? darkColor : lightColor));
        SecurityBrush("SecurityPositiveChip", "#EAF5EA", "#243D26", SystemColors.WindowBrush);
        SecurityBrush("SecurityNeutralChip", "#F0F0F0", "#3A3A3A", SystemColors.WindowBrush);
        SecurityBrush("SecurityChipText", "#4A4A4A", "#DFDFDF", SystemColors.WindowTextBrush);
        SecurityBrush("SecurityRecoveryText", "#8A5A00", "#FFD479", SystemColors.WindowTextBrush);
        SecurityBrush("SecurityRecoveryStroke", "#F0DCB0", "#806638", SystemColors.WindowTextBrush);
        SecurityBrush("SecurityRecoverySurface", "#FFFCF3", "#2B261E", SystemColors.WindowBrush);
        SecurityBrush("DetailsSubtitle", "#767676", "#C0C0C0", SystemColors.WindowTextBrush);
        SecurityBrush("DetailsCopyStroke", "#E3E3E3", "#404040", SystemColors.WindowTextBrush);
        SecurityBrush("DetailsStatus", "#EEF7EE", "#243D26", SystemColors.WindowBrush);
        SecurityBrush("TableActionIcon", "#616161", "#C8C8C8", SystemColors.ControlTextBrush);
        SecurityBrush("SecurityGear", "#414141", "#E0E0E0", SystemColors.ControlTextBrush);
        SecurityBrush("FormDialogAccent", "#106ABC", "#61A4F5", SystemColors.HighlightBrush);
        SecurityBrush("FormDialogOnAccent", "#FFFFFF", "#0A2039", SystemColors.HighlightTextBrush);
        SecurityBrush("LoginCanvas", "#F1F1F1", "#202020", SystemColors.WindowBrush);
        SecurityBrush("LoginPill", "#F1F1F1", "#333333", SystemColors.ControlBrush);
        SecurityBrush("LoginButton", "#FFFFFF", "#333333", SystemColors.ControlBrush);
        SecurityBrush("LoginButtonStroke", "#D1D1D1", "#4A4A4A", SystemColors.ControlTextBrush);
        SecurityBrush("StorageLocation", "#F3F6FA", "#303844", SystemColors.WindowBrush);
        SecurityBrush("LoginThemeTrack", "#EAEAEA", "#1F1F1F", SystemColors.ControlBrush);
        SecurityBrush("LoginThemeSelection", "#FFFFFF", "#3A3A3A", SystemColors.HighlightBrush);
        SecurityBrush("LoginDisabledButton", "#F0F0F0", "#2F2F2F", SystemColors.ControlBrush);
        SecurityBrush("LoginDisabledText", "#A0A0A0", "#777777", SystemColors.GrayTextBrush);
        SecurityBrush("LoginDangerStroke", "#F0C9C4", "#5A3036", SystemColors.ControlTextBrush);
        SecurityBrush("UnlockCard", "#FFFFFF", "#2B2B2B", SystemColors.WindowBrush);
        SecurityBrush("UnlockStroke", "#E5E5E5", "#3D3D3D", SystemColors.WindowTextBrush);
        SecurityBrush("UnlockInputStroke", "#C8C8C8", "#4B4B4B", SystemColors.WindowTextBrush);
        SecurityBrush("UnlockShield", "#106ABC", "#106ABC", SystemColors.HighlightBrush);
        SecurityBrush("UnlockOnShield", "#FFFFFF", "#FFFFFF", SystemColors.HighlightTextBrush);
        SecurityBrush("UnlockAction", "#4546B6", "#BDBAE7", SystemColors.HighlightBrush);
        SecurityBrush("UnlockOnAction", "#FFFFFF", "#1A1A1A", SystemColors.HighlightTextBrush);
        SecurityBrush("FirstRunCanvas", "#F0F0F0", "#1C1C1C", SystemColors.WindowBrush);
        SecurityBrush("FirstRunCard", "#F8F8F8", "#282828", SystemColors.WindowBrush);
        SecurityBrush("FirstRunFooter", "#EEEEEE", "#222222", SystemColors.ControlBrush);
        SecurityBrush("FirstRunActionStroke", "#D1D1D1", "#4B4B4B", SystemColors.ControlTextBrush);
        SecurityBrush("FirstRunSetupIndicator", "#BF7E20", "#BF7E20", SystemColors.WindowTextBrush);
        window.Resources["SelectionTextBrush"] = new SolidColorBrush(SystemParameters.HighContrast ? SystemColors.HighlightTextColor : (Color)ColorConverter.ConvertFromString(dark ? "#EFF5FF" : "#0B1230"));
        // Native Fluent cells paint an internal border from these theme brushes;
        // setting DataGridRow.Background alone does not change that border.
        window.Resources["DataGridRowSelectedBackgroundThemeBrush"]=window.Resources["RowSelectedBrush"];
        window.Resources["DataGridRowSelectedForegroundThemeBrush"]=SystemParameters.HighContrast?SystemColors.HighlightTextBrush:window.Resources["TextBrush"];
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd != IntPtr.Zero && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            int value = dark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, 20, ref value, sizeof(int));
            int rounded = 2;
            DwmSetWindowAttribute(hwnd, 33, ref rounded, sizeof(int));
        }
        if (persist)
        {
            Mode = dark ? "dark" : "light";
            Save();
        }
    }
}
