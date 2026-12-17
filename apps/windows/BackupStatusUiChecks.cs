using System.Security.Cryptography;
using System.Text.Json;

namespace WalletVault;

public partial class MainWindow
{
    private async Task CheckBackupStatusAfterReload(Action<string> save)
    {
        if(!testing||fixtureRoot==null||activityHub==null||ActivityLocked||core.RemoteRequired)
            throw new InvalidOperationException("Backup status QA requires an isolated unlocked Local profile.");
        await SaveActivityReferences();
        string previousRoot=CoreClient.DataRoot;
        var root=Path.Combine(fixtureRoot,"backup-status-reload");
        var referencePath=Path.Combine(root,"desktop","activity-references.dpapi");
        try
        {
            ClearActivityReferences();CoreClient.DataRoot=root;
            var local=activityHub.Start("backup_full");
            var older=DateTimeOffset.UtcNow.AddHours(-2);
            var legacy=new SavedActivityReference(local,"file",Path.Combine(root,"synthetic-local.wvbackup"));
            activityHub.Finish(local,ActivityOutcome.Completed);
            activityHub.Items.Single(i=>i.Id==local).Finished=older;
            Directory.CreateDirectory(Path.GetDirectoryName(referencePath)!);
            File.WriteAllBytes(referencePath,ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(new[]{legacy}),null,DataProtectionScope.CurrentUser));
            await LoadActivityReferences();
            if(lastArchiveAt!=older)throw new InvalidOperationException("Legacy Local confirmation was not migrated.");

            var uploaded=activityHub.Start("backup_full");
            activityHub.LogCode("BACKUP_VERIFIED","sftp",uploaded);
            RecordPortableBackupOutcome(uploaded,ActivityOutcome.Completed,null,root);
            await ConfirmPortableBackup(uploaded:true);
            var confirmed=lastArchiveAt;
            if(confirmed is not {} recorded||recorded<=older||activityHub.Items.Single(i=>i.Id==uploaded).Reference!=null)
                throw new InvalidOperationException("SFTP-only confirmation requires a date and no local file reference.");
            var failed=activityHub.Start("backup_full");
            RecordPortableBackupOutcome(failed,ActivityOutcome.Failed,ActivityError.FromCode("SFTP_DIRECTORY_MISSING"),root);
            RecordPortableBackupOutcome(null,ActivityOutcome.Cancelled,ActivityError.FromCode("USER_CANCELLED"),root);
            lastArchiveFailed=true;UpdateStatusSnapshots();
            if(Segment("backups").FullText=="Backup failed")throw new InvalidOperationException("A later failed attempt hid the verified copy.");

            ClearActivityReferences();await LoadActivityReferences();UpdateStatusSnapshots();
            if(lastArchiveAt!=confirmed||Segment("backups").Facts.Single(f=>f.Name=="Last create").Value!=FluentTheme.FormatDateTime(recorded))
                throw new InvalidOperationException("The SFTP-only confirmation did not survive reloading the saved profile metadata.");
            OpenStatusSegment("backups");
            await Dispatcher.InvokeAsync(UpdateLayout,System.Windows.Threading.DispatcherPriority.ContextIdle);
            save("ui-wpf-backups-sftp-confirmation-reloaded.png");

            using var audit=JsonDocument.Parse("["+string.Join(',',File.ReadLines(Path.Combine(root,"desktop","logs","operations.jsonl")))+"]");
            var entries=audit.RootElement.EnumerateArray().ToArray();
            if(entries.Length!=3||entries.Any(e=>e.GetProperty("action").GetString()!="backup_full")||
                !entries.Select(e=>e.GetProperty("success").GetBoolean()).SequenceEqual(new[]{true,false,false}))
                throw new InvalidOperationException("Confirmation, failure and cancellation were not audited exactly once with the correct result.");

            ClearActivityReferences();CoreClient.DataRoot=Path.Combine(root,"different-profile");await LoadActivityReferences();
            if(lastArchiveAt!=null)throw new InvalidOperationException("A different profile exposed the SFTP confirmation.");
        }
        finally
        {
            CloseActivityPanel();ClearActivityReferences();CoreClient.DataRoot=previousRoot;await LoadActivityReferences();
        }
    }
}
