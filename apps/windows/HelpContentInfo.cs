using System.Security.Cryptography;
using System.Text.Json;
namespace WalletVault;
internal static class HelpContentInfo
{
    internal static readonly DateTimeOffset UpdatedAt;
    internal static readonly string Version,TopicsHash;
    static HelpContentInfo()
    {
        using var stream=typeof(HelpContentInfo).Assembly.GetManifestResourceStream("WalletVault.HelpRevision.json")!;
        using var data=JsonDocument.Parse(stream);var root=data.RootElement;
        UpdatedAt=DateTimeOffset.Parse(root.GetProperty("updated_at_utc").GetString()!,System.Globalization.CultureInfo.InvariantCulture);
        Version=root.GetProperty("reviewed_version").GetString()!;TopicsHash=root.GetProperty("topics_sha256").GetString()!;
    }
    internal static string Label=>"Last updated: "+FluentTheme.FormatDateTime(UpdatedAt)+" (UTC"+UpdatedAt.ToLocalTime().ToString("zzz")+")";
    internal static bool MatchesContent(){using var stream=typeof(HelpContentInfo).Assembly.GetManifestResourceStream("WalletVault.HelpTopics.json")!;return Convert.ToHexString(SHA256.HashData(stream)).Equals(TopicsHash,StringComparison.OrdinalIgnoreCase);}
}
