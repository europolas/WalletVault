namespace WalletVault;

public partial class MainWindow
{
    private (string Title,string Caption,string Detail,StatusSeverity Severity,DateTimeOffset? Created) BackupHealth()
    {
        var remote = core.Remote;
        var created = remote == null ? lastArchiveAt : remote.Settings.RecoveryExported;
        string next = " Create a full recovery archive and keep it on a separate device or server.";
        if (created is not {} at)
        {
            string missing = remote != null
                ? "SFTP active: no independent recovery export recorded. Server revisions are not a backup."
                : "No full recovery archive recorded for this profile.";
            return (lastArchiveFailed ? "Backup failed" : "Backup needed", "Backup", missing + next,
                lastArchiveFailed ? StatusSeverity.Error : remote != null || records.Count > 0 ? StatusSeverity.Warning : StatusSeverity.Info, null);
        }
        var age = DateTimeOffset.UtcNow - at;
        string caption = $"Backup {Math.Max(0, (int)age.TotalHours)}h";
        string details = (remote != null ? "Independent SFTP profile export recorded " : "Full recovery archive recorded ")
            + FluentTheme.FormatDateTime(at) + ". ";
        if (lastArchiveCheckFailed)
            return ("Backup check failed",caption,details + "The latest structure check failed." + next,StatusSeverity.Warning,at);
        if (age >= TimeSpan.FromHours(72))
            return ("Backup older than 72 h",caption,details + "The archive is more than 72 hours old." + next,StatusSeverity.Warning,at);
        if (lastArchiveCheckAt is not {} check || check < at)
            return ("Backup not checked",caption,details + "No structure check has been recorded since the most recent export.",StatusSeverity.Warning,at);
        // A structure check can inspect any chosen archive. It cannot certify
        // that this profile's latest export is recoverable.
        return ("Backup recorded",caption,details + "A structure check is recorded. Recoverability requires a separate restore test.",StatusSeverity.Info,at);
    }
}
