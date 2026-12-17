using System.Text;
using WalletVault;

internal static class ConnectionValidationChecks
{
    internal static void Run()
    {
        int checks = 0;
        SftpConnectionSettings Valid() => new() { Host = "127.0.0.1", User = "walletvault", Directory = "/profile", Fingerprint = "SHA256:" + Convert.ToBase64String(new byte[32]).TrimEnd('='), PrivateKey = "synthetic validation-only marker" };
        void Reject(Action<SftpConnectionSettings> change, string expected)
        {
            var settings = Valid(); change(settings);
            try { settings.Validate(); throw new Exception("Invalid SFTP settings were accepted."); }
            catch (SftpProfileFailure error) { if (!error.Message.Contains(expected, StringComparison.OrdinalIgnoreCase)) throw new Exception("The SFTP error does not identify its failing field."); }
            checks++;
        }
        Valid().Validate(); checks++;
        Reject(s => s.User = "root", "root account is not allowed");
        Reject(s => s.User = " ROOT ", "root account is not allowed");
        Reject(s => s.Host = "", "server IP address");
        Reject(s => s.Host = "https://example.test/profile", "without a URL");
        Reject(s => s.Port = 0, "port from 1 to 65535");
        Reject(s => s.Port = 65536, "port from 1 to 65535");
        Reject(s => s.User = "", "account name");
        Reject(s => s.Directory = "profile", "absolute remote directory");
        Reject(s => s.Directory = "/profile/../other", "absolute remote directory");
        Reject(s => s.Fingerprint = "unverified", "server fingerprint");
        Reject(s => { s.PrivateKey = ""; s.Password = ""; }, "SSH key or enter");
        var unpinned = Valid(); unpinned.Fingerprint = ""; unpinned.Validate(allowUnpinned: true); checks++;
        var password = Valid(); password.PrivateKey = ""; password.Password = "synthetic-only"; password.Validate(); checks++;
        Console.WriteLine($"{checks} SFTP field-validation checks passed; no connection attempted.");
    }
}
