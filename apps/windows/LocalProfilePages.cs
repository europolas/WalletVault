using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;
namespace WalletVault;
public partial class MainWindow
{
    private string? missingLocalProfile;
    private bool localLocationChanging;
    private void InitializeLocalLocation()
    {
        if(testing)return;
        try{var saved=LocalProfileLocationStore.Load();CoreClient.DataRoot=saved.Directory;if(StorageModeStore.SftpEnabled)return;missingLocalProfile=LocalProfileLocationStore.Missing(saved);if(missingLocalProfile==null)MigrateLegacyLocalPreferences();}
        catch(Exception e)when(e is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException or KeyNotFoundException){missingLocalProfile="The saved profile location could not be read. Locate your existing profile; no empty replacement will be created.";}
    }
    private void MigrateLegacyLocalPreferences(){if(!LocalProfileLocationStore.Current.DefaultLocation)return;string parent=Path.GetDirectoryName(LocalProfileLocationStore.DefaultDirectory)!;foreach(string name in new[]{"providers.dpapi","appearance.json","logs/operations.jsonl"}){string old=Path.Combine(parent,name),target=Path.Combine(CoreClient.DataRoot,"desktop",name);if(!File.Exists(old)||File.Exists(target))continue;Directory.CreateDirectory(Path.GetDirectoryName(target)!);File.Copy(old,target,false);if(File.ReadAllBytes(old).AsSpan().SequenceEqual(File.ReadAllBytes(target)))File.Delete(old);}}
    private static string? PickProfileDirectory(string current,string title)
    {
        var dialog=new OpenFolderDialog{Title=title,InitialDirectory=Directory.Exists(current)?current:Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),Multiselect=false};
        return dialog.ShowDialog()==true?dialog.FolderName:null;
    }
    private void ShowMissingLocalProfile()
    {
        sftpLocked=true;
        ShowLocalUnlock();
    }

    private async Task LocateLockedLocalProfile()
    {
        var folder=PickProfileDirectory("", "Locate your existing WalletVault profile");
        if(folder==null)return;
        try
        {
            LocalProfileLocationStore.RejectLinks(folder);
            LocalProfileLocationStore.VerifyRelocation(folder);
            if(!File.Exists(Path.Combine(folder,"vault.credential"))&&!File.Exists(Path.Combine(folder,LocalProfileLocationStore.Marker)))
                throw new IOException("The PC credential file was not found.");
            LocalProfileLocationStore.Save(LocalProfileLocationStore.At(LocalProfileLocationStore.Current,folder));
            CoreClient.DataRoot=LocalProfileLocationStore.Current.Directory;
            missingLocalProfile=null;
            ExitLoginSettings();
            ShowLocalUnlock();
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            await ShowErrorPrompt("Profile could not be loaded","Select the folder containing the existing WalletVault profile.");
        }
    }
}
