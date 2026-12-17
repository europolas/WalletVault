using System.Text.Json;

namespace WalletVault;

// Window-user preferences only. No operation context, search text, credentials,
// file paths, wallet labels or other activity data are written to this file.
internal sealed class ActivityPanelPreferences
{
    internal static string? PathOverride { get; set; }
    private static string FileName => PathOverride ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WalletVault", "activity-panel-ui.json");
    public string Mode { get; set; } = "floating";
    public double Width { get; set; } = 640;
    public double Height { get; set; } = 800;
    public double? Left { get; set; }
    public double? Top { get; set; }
    public string Tab { get; set; } = "activity";
    public string ActivityFilter { get; set; } = "all";
    // Start upgraded profiles at INFO once. Subsequent choices use the new key.
    public string MinimumLogLevel { get; set; } = "INFO";
    public string LogSource { get; set; } = "all";
    public bool MaskAddresses { get; set; } = true;
    internal static readonly (string Key,string Title)[] StatusItems =
    [
        ("protection","Protection"),("profile","Profile (Local / SFTP)"),("phone","Phone"),
        ("tpm","TPM"),("monero-node","XMR"),("sol-rpc","RPC"),("backups","Backup"),
        ("verified","Addresses verified"),("auto-lock","Auto-lock"),("chip","Operation hint"),("activity","Activity")
    ];
    public string[] HiddenStatusItems { get; set; } = [];
    internal bool ShowsStatusItem(string key)=>key=="activity"||!HiddenStatusItems.Contains(key,StringComparer.Ordinal);
    internal void SetStatusItem(string key,bool visible)
    {
        HiddenStatusItems=visible?HiddenStatusItems.Where(item=>item!=key).ToArray():[..HiddenStatusItems,key];
        NormalizeStatusItems();
    }
    private void NormalizeStatusItems()=>HiddenStatusItems=(HiddenStatusItems??[])
        .Where(key=>key!="activity" && StatusItems.Any(item=>item.Key==key)).Distinct(StringComparer.Ordinal).ToArray();


    private void Normalize()
    {
        NormalizeStatusItems();
        if (Mode is not ("floating" or "pinned" or "popout")) Mode = "floating";
        Width = double.IsFinite(Width) ? Math.Clamp(Width, 420, 1000) : 640;
        Height = double.IsFinite(Height) ? Math.Clamp(Height, 320, 2400) : 800;
        if (Left is { } left && (!double.IsFinite(left) || Math.Abs(left) > 100000)) Left = null;
        if (Top is { } top && (!double.IsFinite(top) || Math.Abs(top) > 100000)) Top = null;
        if (Tab is not ("activity" or "status" or "log")) Tab = "activity";
        if (ActivityFilter is not ("all" or "running" or "failed" or "warnings" or "completed")) ActivityFilter = "all";
        if (MinimumLogLevel is not ("DEBUG" or "INFO" or "WARN" or "ERROR")) MinimumLogLevel = "INFO";
        if (LogSource is not ("all" or "app" or "cli" or "tpm" or "monerod" or "sftp" or "rpc" or "phone")) LogSource = "all";
    }
    internal static ActivityPanelPreferences Load()
    {
        try
        {
            if (!File.Exists(FileName) || new FileInfo(FileName).Length > 8192) return new();
            var value = JsonSerializer.Deserialize<ActivityPanelPreferences>(File.ReadAllBytes(FileName)) ?? new();
            value.Normalize(); return value;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { return new(); }
    }
    internal void Save()
    {
        Normalize(); string? temporary = null;
        try
        {
            string path = FileName; Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            temporary = path + "." + Guid.NewGuid().ToString("N") + ".pending";
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(this));
            File.Move(temporary, path, true); temporary = null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
        finally { if (temporary != null) try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }
}
