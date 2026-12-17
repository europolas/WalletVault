using Renci.SshNet.Common;

namespace WalletVault;

internal static class ProfileSaveAudit
{
    internal static string FailureCode(Exception error) => error switch
    {
        UnauthorizedAccessException or SftpPermissionDeniedException => "PROFILE_SAVE_PERMISSION",
        OperationCanceledException or TimeoutException or SshOperationTimeoutException => "PROFILE_SAVE_TIMEOUT",
        SshConnectionException or System.Net.Sockets.SocketException => "PROFILE_SAVE_CONNECTION",
        SftpPathNotFoundException or DirectoryNotFoundException => "PROFILE_SAVE_FOLDER",
        IOException when (error.HResult & 0xFFFF) is 39 or 112 => "PROFILE_SAVE_SPACE",
        _ when error is SshException && (error.Message.Contains("disk full",StringComparison.OrdinalIgnoreCase)||
            error.Message.Contains("no space left",StringComparison.OrdinalIgnoreCase)||
            error.Message.Contains("quota exceeded",StringComparison.OrdinalIgnoreCase))
            => "PROFILE_SAVE_SPACE",
        _ => "PROFILE_SAVE_UNCONFIRMED"
    };

    internal static event Action<ProfileSaveReceipt>? Saved;
    internal static void Record(ProfileSaveReceipt receipt) => Saved?.Invoke(receipt);
    internal static void RecordLocal(string cause,string root,long bytes,string? failure=null,Guid? operationId=null)
    {
        // Local writes are atomic files. The audit timestamp identifies this
        // change without writing a second profile file to increment a counter.
        Record(new(DateTimeOffset.UtcNow,cause,null,root,null,bytes,failure,OperationId:operationId));
    }
    internal static void SaveLocal(string cause,string root,long bytes,Action write)
    {
        string? failure=null;
        try { write(); }
        catch(Exception error) when(error is not OutOfMemoryException) { failure=ProfileSaveAudit.FailureCode(error);throw; }
        finally { RecordLocal(cause,root,bytes,failure); }
    }
}
