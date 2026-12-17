using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
namespace WalletVault;

public partial class MainWindow
{
    private static string FormatPcIdentity(string key)
    {
        if (key.Length != 64 || key.Any(c => !char.IsAsciiHexDigit(c))) throw new InvalidDataException("Invalid PC identity.");
        var groups = key.ToUpperInvariant().Chunk(8).Select(g => new string(g)).ToArray();
        return string.Join(' ', groups[..4]) + "\n" + string.Join(' ', groups[4..]);
    }
    // Display-only accessor. Complete bounded transport assembly, not peer authentication.
    private static string ReadPairIdentity(string[] frames)
    {
        if (frames.Length is < 1 or > 180)
            throw new InvalidDataException("Invalid pairing request envelope.");
        var chunks = new SortedDictionary<int, byte[]>();
        string? session = null, checksum = null;
        foreach (string frame in frames)
        {
            var parts = frame.Split('|');
            if (frame.Length > 1200 || parts.Length != 6 || parts[0] != "WVQR1" || !Guid.TryParse(parts[1], out _) || !int.TryParse(parts[2], out int index) || !int.TryParse(parts[3], out int count) || count != frames.Length || index < 0 || index >= count || parts[4].Length != 64 || parts[4].Any(c => !char.IsAsciiHexDigit(c)))
                throw new InvalidDataException("Invalid pairing request envelope.");
            session ??= parts[1];
            checksum ??= parts[4];
            if (session != parts[1] || checksum != parts[4])
                throw new InvalidDataException("Mixed pairing request parts.");
            byte[] data;
            try
            {
                data = Convert.FromBase64String(parts[5]);
            }
            catch (FormatException) { throw new InvalidDataException("Invalid pairing request data."); }
            if (data.Length is < 1 or > 700 || !chunks.TryAdd(index, data))
                throw new InvalidDataException("Invalid pairing request part.");
        }
        byte[] payload = chunks.Values.SelectMany(v => v).ToArray();
        if (payload.Length > 120000 || Convert.ToHexStringLower(SHA256.HashData(payload)) != checksum)
            throw new InvalidDataException("Pairing request checksum mismatch.");
        var packet = JsonNode.Parse(new UTF8Encoding(false, true).GetString(payload))!;
        if (Text(packet["protocol"]) == "WalletVault/USBRequest/1")
            packet = JsonNode.Parse(Text(packet["request"]))!;
        string key = Text(packet["desktop_public"]);
        if (Text(packet["protocol"]) is not ("WalletVault/ManualPair/3" or "WalletVault/ManualPair/4" or "WalletVault/ManualPair/5" or "WalletVault/ManualPair/6" or "WalletVault/RecoverFull/1" or "WalletVault/ReplacePhone/1") || key.Length != 64 || key.Any(c => !char.IsAsciiHexDigit(c)))
            throw new InvalidDataException("Invalid PC identity in pairing request.");
        var groups = Enumerable.Range(0, 8).Select(i => key.Substring(i * 8, 8).ToUpperInvariant()).ToArray();
        return string.Join(' ', groups[..4]) + "\n" + string.Join(' ', groups[4..]);
    }
}
