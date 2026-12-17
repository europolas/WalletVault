using WalletVault;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Runtime.Versioning;

string root = Path.Combine(Path.GetTempPath(), "WalletVault-key-export-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
int checks = 0;
void Check(bool condition, string label) { if (!condition) throw new InvalidOperationException(label); checks++; Console.WriteLine("PASS " + label); }
bool Reject(Action action) { try { action(); return false; } catch (Exception e) when (e is IOException or InvalidOperationException) { return true; } }
try
{
    var clock = new Clock();
    using var key = new PrivateKeyMaterial("SYNTHETIC-NON-FINANCIAL-KEY", clock);
    Check(key.Remaining.TotalSeconds == 60, "key lifetime is sixty seconds");
    string file = Path.Combine(root, "key.txt"); key.WritePlaintext(file);
    Check(File.ReadAllText(file) == "SYNTHETIC-NON-FINANCIAL-KEY", "explicit plaintext export preserves the complete key without encoding markers");
    Check(Reject(() => key.WritePlaintext(file)) && File.ReadAllText(file) == "SYNTHETIC-NON-FINANCIAL-KEY", "existing files cannot be overwritten");
    if (!OperatingSystem.IsWindows()) Check((File.GetUnixFileMode(file) & (UnixFileMode.OtherRead | UnixFileMode.GroupRead | UnixFileMode.OtherWrite | UnixFileMode.GroupWrite)) == 0, "new Unix file is owner-only");
    else Check(HasOnlyOwnerAndSystemAccess(file), "new Windows file grants only the current account and SYSTEM, without inherited permissions");
    clock.Seconds = 60;
    Check(key.Remaining == TimeSpan.Zero && Reject(() => { _ = key.Characters.Length; }), "expired key cannot be read");
    string expired = Path.Combine(root, "expired.txt");
    Check(Reject(() => key.WritePlaintext(expired)) && !File.Exists(expired), "expired lease cannot create a file");
    key.Dispose();
    Check(Reject(() => { _ = key.Characters.Length; }), "cleared key cannot be read again");
    Check(Reject(() => key.WritePlaintext(Path.Combine(root, "cleared.txt"))), "cleared key cannot be exported");
    Console.WriteLine($"{checks} checks passed; 0 failed");
}
finally { Directory.Delete(root, true); }
[SupportedOSPlatform("windows")]
static bool HasOnlyOwnerAndSystemAccess(string path)
{
    var security = new FileInfo(path).GetAccessControl();
    string owner = WindowsIdentity.GetCurrent().User!.Value;
    bool ownerSeen = false;
    foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
    {
        if (rule.AccessControlType != AccessControlType.Allow) continue;
        string identity = rule.IdentityReference.Value;
        if (identity == owner) ownerSeen = true;
        else if (identity != "S-1-5-18") return false;
    }
    return security.AreAccessRulesProtected && ownerSeen;
}
sealed class Clock : TimeProvider
{
    internal long Seconds;
    public override long TimestampFrequency => 1;
    public override long GetTimestamp() => Seconds;
}
