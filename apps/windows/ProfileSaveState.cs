namespace WalletVault;

// Storage operations can nest (remote commit -> bootstrap -> optional local copy).
// A failed nested write keeps the entire batch failed even if a later write succeeds.
internal static class ProfileSaveState
{
    private static readonly object gate = new();
    private static int pending;
    private static bool failed;
    internal static event Action? Changed;
    internal static string State { get { lock(gate) return pending>0?"saving":failed?"error":"saved"; } }
    internal static Write Begin()
    {
        lock(gate) { if(pending==0)failed=false;pending++; }
        Changed?.Invoke();return new Write();
    }
    internal sealed class Write : IDisposable
    {
        private bool completed,disposed;
        internal void Complete(bool success=true) { completed=success; }
        public void Dispose()
        {
            lock(gate) { if(disposed)return;disposed=true;failed|=!completed;pending--; }
            Changed?.Invoke();
        }
    }
}
