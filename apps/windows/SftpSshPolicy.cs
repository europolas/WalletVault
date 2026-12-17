using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Utilities;
using Renci.SshNet;
using Renci.SshNet.Security;

namespace WalletVault;

internal static class SftpSshPolicy
{
    private static readonly string[] HybridKeyExchanges =
        ["mlkem768x25519-sha256", "sntrup761x25519-sha512@openssh.com", "sntrup761x25519-sha512"];

    internal static ConnectionInfo Connection(SftpConnectionSettings settings, AuthenticationMethod authentication)
    {
        var connection = new ConnectionInfo(settings.Host, settings.Port, settings.User, authentication)
            { Timeout = TimeSpan.FromSeconds(15) };
        var exchanges = connection.KeyExchangeAlgorithms;
        int position = 0;
        foreach (var algorithm in HybridKeyExchanges)
            if (exchanges.ContainsKey(algorithm)) exchanges.SetPosition(algorithm, position++);
        foreach (var algorithm in exchanges.Keys.Where(n => n.Contains("sha1", StringComparison.OrdinalIgnoreCase)).ToArray())
            exchanges.Remove(algorithm);
        foreach (string algorithm in new[] { "ssh-rsa", "ssh-rsa-cert-v01@openssh.com", "ssh-dss" })
            connection.HostKeyAlgorithms.Remove(algorithm);
        return connection;
    }

    internal sealed class HybridExchangeRequired(Exception? inner = null) : IOException(
        "The SFTP server did not negotiate hybrid key exchange. Enable hybrid exchange on the server or explicitly allow classical exchange for this verified server in Security.", inner);

    internal static bool IsHybrid(string? algorithm) => HybridKeyExchanges.Contains(algorithm, StringComparer.Ordinal);

    internal static void Connect(SftpClient client, SftpConnectionSettings settings)
    {
        bool allowClassical = settings.AllowsClassicalExchange;
        var exchanges = client.ConnectionInfo.KeyExchangeAlgorithms;
        if (!allowClassical)
            foreach (string algorithm in exchanges.Keys.Where(name => !IsHybrid(name)).ToArray())
                exchanges.Remove(algorithm);
        try { client.Connect(); }
        catch (Renci.SshNet.Common.SshConnectionException error) when (!allowClassical &&
            (error.Message.Contains("key exchange algorithm", StringComparison.OrdinalIgnoreCase) ||
             error.Message.Contains("key exchange negotiation", StringComparison.OrdinalIgnoreCase)))
        { throw new HybridExchangeRequired(error); }
        if (allowClassical || IsHybrid(client.ConnectionInfo.CurrentKeyExchangeAlgorithm)) return;
        client.Disconnect();
        throw new HybridExchangeRequired();
    }

    internal static PrivateKeyFile ReadPrivate(string pem)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(pem);
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            return new PrivateKeyFile(stream);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static (string Private, string Public) GenerateKey()
    {
        byte[] seed = RandomNumberGenerator.GetBytes(32);
        byte[]? der = null;
        try
        {
            der = OpenSshPrivateKeyUtilities.EncodePrivateKey(new Ed25519PrivateKeyParameters(seed, 0));
            string pem = PemEncoding.WriteString("OPENSSH PRIVATE KEY", der) + "\n";
            return (pem, PublicFromPrivate(pem));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
            if (der != null) CryptographicOperations.ZeroMemory(der);
        }
    }

    internal static string PublicFromPrivate(string pem)
    {
        using var key = ReadPrivate(pem);
        var algorithm = key.HostKeyAlgorithms.FirstOrDefault() ?? throw new InvalidDataException("This SSH key has no public key.");
        // The serialized key format can be ssh-rsa even when authentication
        // uses an rsa-sha2-* signature. Preserve that format in authorized_keys.
        var data = algorithm.Data;
        int length = data.Length >= 4 ? System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(data) : 0;
        if (length <= 0 || length > data.Length - 4) throw new InvalidDataException("Invalid SSH public key.");
        return Encoding.ASCII.GetString(data, 4, length) + " " + Convert.ToBase64String(data) + " WalletVault";
    }

    internal static PrivateKeyAuthenticationMethod AuthenticateKey(string user, PrivateKeyFile key) =>
        new(user, new ModernSignatureKey(key));

    private sealed class ModernSignatureKey(PrivateKeyFile key) : IPrivateKeySource
    {
        public IReadOnlyCollection<HostAlgorithm> HostKeyAlgorithms { get; } =
            key.HostKeyAlgorithms.Where(algorithm => algorithm.Name is not ("ssh-rsa" or "ssh-rsa-cert-v01@openssh.com" or "ssh-dss"))
                .ToArray();
    }
}
