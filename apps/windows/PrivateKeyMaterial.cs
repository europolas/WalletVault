using System.Security.Cryptography;

namespace WalletVault;

// Deliberate plaintext export has a short lifetime independent of application-lock settings.
// CLR/control/OS copies cannot be guaranteed erased; own mutable buffers are cleared.
internal sealed class PrivateKeyMaterial : IDisposable
{
    private readonly char[] characters;
    private readonly TimeProvider clock;
    private readonly long started;
    private bool disposed;
    internal PrivateKeyMaterial(ReadOnlySpan<char> value, TimeProvider? clock = null)
    {
        if (value.Length is < 1 or > 8192) throw new InvalidDataException("Invalid private key size.");
        characters = value.ToArray(); this.clock = clock ?? TimeProvider.System; started = this.clock.GetTimestamp();
    }
    internal TimeSpan Remaining => disposed ? TimeSpan.Zero : TimeSpan.FromSeconds(Math.Max(0, 60 - clock.GetElapsedTime(started).TotalSeconds));
    internal ReadOnlySpan<char> Characters => Remaining > TimeSpan.Zero ? characters : throw new InvalidOperationException("The private key has expired. Unlock it again.");
    internal void WritePlaintext(string path)
    {
        PrivateFile.WriteUtf8New(path, Characters);
    }
    public void Dispose() { disposed = true; Array.Clear(characters); }
}
