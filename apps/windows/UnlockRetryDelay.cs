using System.Diagnostics;
namespace WalletVault;

// Non-destructive UI pacing, independent of native TPM anti-hammering.
internal sealed class UnlockRetryDelay
{
    private int failures;
    private long retryAfter;
    internal TimeSpan Remaining(long now)=>TimeSpan.FromMilliseconds(Math.Max(0,retryAfter-now));
    internal void Failed(long now)
    {
        failures=Math.Min(8,failures+1);
        retryAfter=now+(failures<3?0:Math.Min(30_000,2_000L<<(failures-3)));
    }
    internal void Succeeded(){failures=0;retryAfter=0;}
}
