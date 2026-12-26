using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Utilities;

namespace WalletVault;

// The manifest contains only public values. Its expected digest must come
// from the independent administrator, never from the archive or server reply.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record RegistryEnrollment(string Host, int Port, string User, string Fingerprint,
    Guid Profile, Guid Wallet, Guid Generation, long Revision, Guid Batch, string Commitment,
    string Mode, bool Remote, string Network="bitcoin", string Purpose="Receive")
{
    private static readonly JsonSerializerOptions Strict = new()
    {
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true
    };

    internal static RegistryEnrollment Parse(byte[] data, string digest)
    {
        if (data.Length is <= 0 or > 8192 || digest.Length != 64 ||
            !string.Equals(Convert.ToHexString(SHA256.HashData(data)), digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
        var config = JsonSerializer.Deserialize<RegistryEnrollment>(data, Strict) ?? throw new InvalidDataException();
        if (!((config.Purpose is "Receive" or "Change" && config.Network=="bitcoin") ||
              (config.Purpose=="Transfer" && config.Network is "bitcoin" or "ethereum" or "base" or "arbitrum" or "tron")) ||
            config.Profile == Guid.Empty || config.Wallet == Guid.Empty || config.Generation == Guid.Empty ||
            config.Batch == Guid.Empty || config.Revision < 1 || config.Mode is not ("Standard" or "Maximum") ||
            config.Commitment.Length != 64 || !config.Commitment.All(c => char.IsAsciiHexDigit(c) && !char.IsAsciiLetterUpper(c)) ||
            config.Port is < 1 or > 65535 || config.Host.Length is < 1 or > 253 ||
            Uri.CheckHostName(config.Host) == UriHostNameType.Unknown || config.Host.Any(c => c > 127 || char.IsWhiteSpace(c) || char.IsControl(c)) ||
            config.User.Length is < 1 or > 128 || config.User.Equals("root", StringComparison.OrdinalIgnoreCase) ||
            !config.User.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') ||
            config.Fingerprint.Length != 50 || !config.Fingerprint.StartsWith("SHA256:", StringComparison.Ordinal) ||
            Convert.ToBase64String(Convert.FromBase64String(config.Fingerprint[7..] + "=")).TrimEnd('=') != config.Fingerprint[7..])
            throw new InvalidDataException();
        return config;
    }

    private static void RejectLinks(string path)
    {
        for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
            if (dir.Exists && dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException();
    }

    [SupportedOSPlatform("windows")]
    internal string? Apply(string root, string operation)
    {
        if (!Path.IsPathFullyQualified(root) || operation is not ("enroll" or "check" or "update" or "withdraw"))
            throw new InvalidDataException();
        string folder = Path.Combine(root, Profile.ToString("D"));
        string path = Path.Combine(folder, Wallet.ToString("D") + (Purpose=="Receive" ? "" : "."+Network+"."+Purpose) + ".dpapi");
        RejectLinks(folder);
        if (operation == "enroll") Directory.CreateDirectory(folder);
        RejectLinks(folder);
        string guardPath = path + ".lock";
        if (File.Exists(guardPath) && File.GetAttributes(guardPath).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException();
        using var guard = new FileStream(guardPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        string pem;
        if (operation == "enroll")
        {
            if (File.Exists(path)) throw new IOException();
            byte[] seed = RandomNumberGenerator.GetBytes(32);
            byte[]? der = null;
            try
            {
                der = OpenSshPrivateKeyUtilities.EncodePrivateKey(new Ed25519PrivateKeyParameters(seed, 0));
                pem = PemEncoding.WriteString("OPENSSH PRIVATE KEY", der) + "\n";
            }
            finally
            {
                CryptographicOperations.ZeroMemory(seed);
                if (der != null) CryptographicOperations.ZeroMemory(der);
            }
        }
        else
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
            byte[] cipher;
            using (var file = File.OpenRead(path))
            {
                if (file.Length is <= 0 or > 32768) throw new InvalidDataException();
                cipher = new byte[file.Length];
                file.ReadExactly(cipher);
            }
            byte[] plain = ProtectedData.Unprotect(cipher, null, DataProtectionScope.CurrentUser);
            try
            {
                var old = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(plain, Strict) ?? throw new InvalidDataException();
                if (!old.Remove("PrivateKey", out var key)) throw new InvalidDataException();
                pem = key.GetString() ?? throw new InvalidDataException();
                var stored = JsonSerializer.Deserialize<RegistryEnrollment>(JsonSerializer.SerializeToUtf8Bytes(old), Strict)
                    ?? throw new InvalidDataException();
                if (operation == "update")
                {
                    if (Revision <= stored.Revision ||
                        (stored with { Revision = Revision, Batch = Batch, Commitment = Commitment }) != this ||
                        (stored.Batch == Batch) != (stored.Commitment == Commitment))
                        throw new InvalidDataException();
                }
                else if (stored != this) throw new InvalidDataException();
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
            if (operation == "withdraw")
            {
                File.Move(path, path + "." + Guid.NewGuid().ToString("N") + ".withdrawn");
                return null;
            }
        }
        var fields = PemEncoding.Find(pem);
        byte[] bytes = new byte[fields.DecodedDataLength];
        string publicKey;
        try
        {
            if (!pem.AsSpan()[fields.Label].SequenceEqual("OPENSSH PRIVATE KEY") ||
                !Convert.TryFromBase64Chars(pem.AsSpan()[fields.Base64Data], bytes, out int decoded) || decoded != bytes.Length)
                throw new InvalidDataException();
            var key = (Ed25519PrivateKeyParameters)OpenSshPrivateKeyUtilities.ParsePrivateKeyBlob(bytes);
            publicKey = "ssh-ed25519 " + Convert.ToBase64String(OpenSshPublicKeyUtilities.EncodePublicKey(key.GeneratePublicKey())) + " WalletVault";
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        if (operation == "check") return publicKey;

        byte[] document = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Host, Port, User, Fingerprint, Profile, Wallet, Generation, Revision, Batch, Commitment, Mode, Remote, Network, Purpose, PrivateKey = pem
        });
        try
        {
            byte[] encrypted = ProtectedData.Protect(document, null, DataProtectionScope.CurrentUser);
            byte[] verify = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
            try
            {
                if (encrypted.Length > 32768 || !CryptographicOperations.FixedTimeEquals(document, verify))
                    throw new InvalidDataException();
            }
            finally { CryptographicOperations.ZeroMemory(verify); }
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    output.Write(encrypted);
                    output.Flush(true);
                }
                File.Move(temp, path, operation == "update");
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
            return publicKey;
        }
        finally { CryptographicOperations.ZeroMemory(document); }
    }
}
