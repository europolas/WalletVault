using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace WalletVault;

internal sealed class SftpOwnedLease(string path)
{
    private sealed record Receipt(string Token,int ProcessId,long ProcessStarted);
    private static readonly ConcurrentDictionary<string,byte> Active = new(StringComparer.Ordinal);
    private static readonly long Started = Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks;

    internal void Remember(string token)
    {
        LocalProfileLocationStore.RejectLinkedAncestors(Path.GetDirectoryName(path)!);
        if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("The local SFTP lock receipt is linked.");
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(new Receipt(token, Environment.ProcessId, Started));
        try
        {
            RemoteProfileCrypto.AtomicLocal(path, ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser), trackSave:false);
            Active.TryAdd(token, 0);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    internal void Release(string token) => Active.TryRemove(token, out _);

    internal bool IsAbandoned(string serverToken)
    {
        if (!Guid.TryParseExact(serverToken,"N",out _) || Active.ContainsKey(serverToken)) return false;
        try
        {
            LocalProfileLocationStore.RejectLinkedAncestors(Path.GetDirectoryName(path)!);
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false;
            using var file = File.OpenRead(path);
            if (file.Length is <=0 or >4096) return false;
            var sealedBytes = new byte[(int)file.Length];
            file.ReadExactly(sealedBytes);
            byte[] plain = ProtectedData.Unprotect(sealedBytes, null, DataProtectionScope.CurrentUser);
            try
            {
                var receipt = JsonSerializer.Deserialize<Receipt>(plain);
                if (receipt == null || receipt.Token != serverToken || receipt.ProcessId <= 0 || receipt.ProcessStarted <= 0)
                    return false;
                if (receipt.ProcessId == Environment.ProcessId && receipt.ProcessStarted == Started) return true;
                try
                {
                    using var owner = Process.GetProcessById(receipt.ProcessId);
                    return owner.HasExited || owner.StartTime.ToUniversalTime().Ticks != receipt.ProcessStarted;
                }
                catch (ArgumentException) { return true; }
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or JsonException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // Corrupt local state or unverifiable process ownership always requires manual recovery.
            return false;
        }
    }
}
