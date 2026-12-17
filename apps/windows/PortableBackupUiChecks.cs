using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
namespace WalletVault;
public partial class MainWindow
{
    private async Task CheckPortableBackupUi(Action<string> save)
    {
        if(!testing)throw new InvalidOperationException("Isolated UI mode required.");
        var old=records.ToDictionary(p=>p.Key,p=>p.Value);bool oldPair=paired,oldMaster=masterPasswordConfigured;
        try{
            string cleanupFolder=Path.Combine(fixtureRoot!,"temporary-archive-cleanup");Directory.CreateDirectory(cleanupFolder);
            string owned=Path.Combine(cleanupFolder,Guid.NewGuid().ToString("N")+".wvbackup"),unowned=Path.Combine(cleanupFolder,Guid.NewGuid().ToString("N")+".wvbackup");File.WriteAllText(owned,"synthetic encrypted archive marker");File.WriteAllText(unowned,"independent archive marker");
            RemoveTemporaryRecoveryArchive(unowned);if(!File.Exists(unowned))throw new InvalidOperationException("Cleanup removed an unowned archive.");
            TrackTemporaryRecoveryArchive(owned);
            using(var held=new FileStream(owned,FileMode.Open,FileAccess.Read,FileShare.None)){ClearTemporaryRecoveryArchive();if(OperatingSystem.IsWindows()&&(!temporaryRecoveryArchives.Contains(owned)||!File.Exists(owned)))throw new InvalidOperationException("A sharing violation lost the pending encrypted archive cleanup.");}
            ClearTemporaryRecoveryArchive();if(File.Exists(owned)||temporaryRecoveryArchives.Contains(owned))throw new InvalidOperationException("Encrypted archive cleanup did not retry after the reader closed.");File.Delete(unowned);
            masterPasswordConfigured=true;
            await RestoreBackup();
            string refusal=ErrorPromptMessage.Text;
            if(refusal!=ActivityError.RestoreProfileNotEmpty)throw new InvalidOperationException("Local restore did not refuse a populated profile.");
            ErrorPromptOk.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.InvokeAsync(()=>{},System.Windows.Threading.DispatcherPriority.ContextIdle);
            RestorePortableBackupFromServer();
            if(ErrorPromptMessage.Text!=refusal)throw new InvalidOperationException("Local and SFTP restore refusal text differs.");
            ErrorPromptOk.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.InvokeAsync(()=>{},System.Windows.Threading.DispatcherPriority.ContextIdle);
            masterPasswordConfigured=oldMaster;
            foreach(bool dark in new[]{false,true}){
                FluentTheme.Apply(this,dark,false);ShowPortableBackupForm();UpdateLayout();
                var choice=Descendants(ContentHost).OfType<ComboBox>().Single(c=>c.Items.Contains("Both local file and SFTP server"));
                var host=Descendants(ContentHost).OfType<TextBox>().Single(c=>AutomationProperties.GetName(c)=="Backup server");
                if(host.IsVisible)throw new InvalidOperationException("Remote fields must be hidden for Local backup.");
                save("ui-wpf-portable-backup-local-"+(dark?"dark":"light")+".png");
                choice.SelectedIndex=2;UpdateLayout();if(!host.IsVisible)throw new InvalidOperationException("Both destination must show remote fields.");
                save("ui-wpf-portable-backup-both-"+(dark?"dark":"light")+".png");
                ShowOfflineTransferFiles();UpdateLayout();
                if(!PageTitle.Text.Contains("Offline payment files")||!Descendants(ContentHost).OfType<Button>().Any(b=>AutomationProperties.GetName(b)=="Inspect payment"))throw new InvalidOperationException("Offline file workflow unavailable.");
                save("ui-wpf-offline-file-import-"+(dark?"dark":"light")+".png");
                records.Clear();paired=masterPasswordConfigured=false;RestorePortableBackupFromServer();UpdateLayout();
                if(!PageTitle.Text.Contains("Restore full backup from SFTP"))throw new InvalidOperationException("SFTP full recovery form unavailable for empty new-PC profile.");
                save("ui-wpf-portable-restore-sftp-"+(dark?"dark":"light")+".png");
                foreach(var p in old)records[p.Key]=p.Value;paired=oldPair;masterPasswordConfigured=oldMaster;
            }
            await CheckPortableBackupLifetimes(save);
        }finally{records.Clear();foreach(var p in old)records[p.Key]=p.Value;paired=oldPair;masterPasswordConfigured=oldMaster;FluentTheme.Apply(this,false,false);Navigate("wallets");}
    }
}
