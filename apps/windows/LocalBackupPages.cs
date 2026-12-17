using Microsoft.Win32;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
namespace WalletVault;

public partial class MainWindow
{
    private SftpProfileSession? backupWarningSession;
    private string? backupWarning;
    private async Task WarnLocalBackupFailure(SftpProfileSession session)
    {
        if(session.LocalBackupError==null){backupWarning=null;return;}
        if(sftpLocked||ErrorOverlay.Visibility==Visibility.Visible)return;
        if(ReferenceEquals(backupWarningSession,session)&&backupWarning==session.LocalBackupError)return;
        backupWarningSession=session;backupWarning=session.LocalBackupError;
        await ShowErrorPrompt("Local backup was not updated",session.LocalBackupError+" Check the backup disk/folder. The verified copy on the SFTP server remains saved.");
    }
    private FrameworkElement StorageOptions(SftpConnectionSettings? settings,SftpProfileSession? session)
    {
        const string title="Server setup & local backup";
        var header=new StackPanel{Orientation=Orientation.Horizontal};
        var icon=AssetIcons.Glyph("\uE965",16);
        icon.SetResourceReference(TextBlock.ForegroundProperty,"SecondaryTextBrush");
        icon.Margin=new(0,0,10,0);header.Children.Add(icon);
        var caption=T(title);caption.FontWeight=FontWeights.SemiBold;header.Children.Add(caption);

        var options=new StackPanel();
        var copy=T("Server setup");copy.FontWeight=FontWeights.SemiBold;
        var setup=new StackPanel();
        setup.Children.Add(copy);
        setup.Children.Add(T("OpenSSH hardening and recovery steps for your SFTP server.","Caption"));
        options.Children.Add(StorageOptionRow(setup,Compact(ActionButton("Open setup guide",()=>ShowSftpServerInstructions()))));
        if(settings!=null)options.Children.Add(LocalBackupOptions(settings,SaveSettings));
        async Task SaveSettings(bool enabled,string folder)
        {
            if(session==null)throw new InvalidOperationException("Connect to SFTP before saving backup settings.");
            await session.ConfigureLocalBackupAsync(enabled,folder);
            UpdateStorageIndicator();
            await WarnLocalBackupFailure(session);
        }
        var disclosure=new Expander{Header=header,Content=options,MinHeight=42,Padding=new(14,8,11,8)};
        AutomationProperties.SetName(disclosure,title);
        var surface=new Border{Child=disclosure,BorderThickness=new(1),CornerRadius=new(8),Margin=new(0,6,0,0)};
        surface.SetResourceReference(Border.BorderBrushProperty,"StrokeBrush");
        surface.SetResourceReference(Border.BackgroundProperty,"ControlBrush");
        return surface;
    }

    private FrameworkElement LocalBackupOptions(SftpConnectionSettings settings,Func<bool,string,Task> configure)
    {
        var labels=new StackPanel();
        var title=T("Local encrypted backup");
        title.FontWeight=FontWeights.SemiBold;labels.Children.Add(title);
        var enabled=new CheckBox{Content="Also save an encrypted backup on this PC",IsChecked=settings.LocalBackupEnabled};
        enabled.SetResourceReference(StyleProperty,"LocalBackupCheck");
        labels.Children.Add(enabled);
        labels.Children.Add(T("Saves a local encrypted copy after each verified SFTP save.","Caption"));

        var actions=new StackPanel {VerticalAlignment=VerticalAlignment.Center};
        bool saving=false;
        var save=Compact(ActionButton("Save local backup settings",()=>{},true));
        save.SetResourceReference(StyleProperty,"LocalBackupPrimary");
        save.Margin=new(0);
        actions.Children.Add(save);
        var turnOff=Compact(ActionButton("Turn off local backup",()=>{}));
        turnOff.Margin=new(0,4,0,0);
        actions.Children.Add(turnOff);
        save.Click+=async(_,_)=>await RunUiAction(async()=>
        {
            if(enabled.IsChecked!=true||saving)return;
            var chooser=new OpenFolderDialog{Title="Choose a local encrypted backup folder",
                InitialDirectory=Directory.Exists(settings.LocalBackupDirectory)?settings.LocalBackupDirectory:Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)};
            string? folder=testing&&qaLocalBackupFolder!=null?qaLocalBackupFolder():chooser.ShowDialog(this)==true?chooser.FolderName:null;
            if(folder!=null)await Save(true,folder);
        });
        turnOff.Click+=async(_,_)=>await RunUiAction(()=>Save(false,""));
        async Task Save(bool value,string path)
        {
            if(saving||!value&&(!settings.LocalBackupEnabled||enabled.IsChecked==true))return;
            saving=true;Refresh();
            try {await configure(value,path);}
            catch(Exception e)when(e is not OutOfMemoryException){await ShowErrorPrompt("Local backup settings were not saved",SafeStorageError(e));}
            finally{saving=false;Refresh();}
        }
        void Refresh()
        {
            enabled.IsEnabled=!saving;
            save.IsEnabled=!saving&&enabled.IsChecked==true;
            turnOff.IsEnabled=!saving;
            turnOff.Visibility=settings.LocalBackupEnabled&&enabled.IsChecked!=true?Visibility.Visible:Visibility.Collapsed;
        }
        enabled.Checked+=(_,_)=>Refresh();
        enabled.Unchecked+=(_,_)=>Refresh();
        Refresh();
        var row=new Border{Child=StorageOptionRow(labels,actions),BorderThickness=new(0,1,0,0)};
        row.SetResourceReference(Border.BorderBrushProperty,"StrokeBrush");
        return row;
    }

    private static FrameworkElement StorageOptionRow(FrameworkElement labels,FrameworkElement action)
    {
        var row=new DockPanel{Margin=new(14,10,14,10)};
        action.Margin=new(12,0,0,0);action.VerticalAlignment=VerticalAlignment.Center;
        DockPanel.SetDock(action,Dock.Right);
        row.Children.Add(action);row.Children.Add(labels);
        return row;
    }
    private async Task RestoreLocalSftpBackup(string password,Action<SftpConnectionSettings> edit)
    {
        if(storageBusy)return;
        var dialog=new OpenFileDialog{Title="Restore a local SFTP backup on this PC",Filter="Encrypted SFTP profile backup (*.wvsbackup)|*.wvsbackup"};
        if(dialog.ShowDialog(this)!=true)return;
        if(password.Length==0){await ShowErrorPrompt("Enter the PC password","Enter the PC password used when this backup was created. Your phone PIN stays on the phone.");return;}
        long epoch=storageEpoch;
        storageBusy=true;
        try {
            if(Directory.Exists(Path.Combine(CoreClient.DataRoot,"vaults"))&&Directory.EnumerateFiles(Path.Combine(CoreClient.DataRoot,"vaults")).Any())throw new IOException("The local wallet profile must be empty before SFTP recovery. No wallet files were deleted.");
            var session=await SftpProfileSession.RestoreLocalBackupAsync(dialog.FileName,password,edit);
            try{await new CoreClient{Remote=session,RemoteRequired=true}.ExecuteAsync(new(){["action"]="storage_password_check",["password"]=password});}catch{session.Dispose();throw;}
            if(epoch!=storageEpoch){session.Dispose();return;}
            core.Remote=session;core.RemoteRequired=true;StorageModeStore.Save(true);

            sftpLocked=false;ClearSecrets();LoadRemoteProviders();LoadRemoteAppearance(session);LoadRemoteAppLock(session);await RefreshRecords();
            if(epoch!=storageEpoch||sftpLocked)return;
            Navigate("wallets");DisplayUnlockedStorage();UpdateStorageIndicator();await WarnLocalBackupFailure(session);
        }catch(Exception e)when(e is not OutOfMemoryException){if(epoch!=storageEpoch)return;if(core.Remote!=null)await LockSftp();await ShowErrorPrompt("Local SFTP backup could not be restored",SafeStorageError(e));}
        finally{storageBusy=false;}
    }
}
