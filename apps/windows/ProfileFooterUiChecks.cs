using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
namespace WalletVault;
public partial class MainWindow
{
    private async Task CheckProfileFooterUi(Action<string> save)
    {
        double originalWidth=Width,originalHeight=Height;Width=900;Height=640;Navigate("wallets");UpdateLayout();
        if(ProfileLocation(false,false)!="Profile Local"||ProfileLocation(true,false)!="Profile SFTP"||ProfileLocation(true,true)!="Profile SFTP + Local")throw new InvalidOperationException("Profile location labels differ.");
        if(Summary.IsVisible||FooterEncryption.IsVisible)throw new InvalidOperationException("Old right footer labels remain visible.");
        Status.Text="Ready";UpdateLayout();if(Status.IsVisible)throw new InvalidOperationException("Ready remains visible.");
        using(var saving=ProfileSaveState.Begin())
        {
            UpdateLayout();
            if(ProfileSaveState.State!="saving"||ProfileSaveDot.Background is not SolidColorBrush{HasAnimatedProperties:true})throw new InvalidOperationException("Save indicator did not blink.");
            save("ui-wpf-profile-saving.png");
            // An inner failure cannot be erased by a successful sibling or outer scope.
            using(ProfileSaveState.Begin()){}
            using(var inner=ProfileSaveState.Begin()){inner.Complete();}
            saving.Complete();
        }
        UpdateLayout();if(ProfileSaveState.State!="error"||((SolidColorBrush)ProfileSaveDot.Background).Color!=Color.FromRgb(196,43,28))throw new InvalidOperationException("A failed profile save was shown as saved.");
        save("ui-wpf-profile-save-error.png");
        using(var saving=ProfileSaveState.Begin()){saving.Complete();}
        UpdateLayout();if(ProfileSaveState.State!="saved"||((SolidColorBrush)ProfileSaveDot.Background).Color!=Color.FromRgb(24,140,71)||ProfileLocationText.Text!="Profile Local")throw new InvalidOperationException("Successful profile save did not become green.");
        save("ui-wpf-profile-saved.png");
        string folder=Path.Combine(Path.GetTempPath(),"WalletVault-save-status-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
        try {
            string prior=CoreClient.DataRoot;
            try {
                CoreClient.DataRoot=Path.Combine(folder,"core-profile");
                var client=new CoreClient();
                await client.ExecuteAsync(new(){["action"]="set_pc_password",["password"]="synthetic-footer-passphrase"});
                try {await client.ExecuteAsync(new(){["action"]="storage_password_check",["password"]="incorrect-synthetic-password"});throw new InvalidOperationException("Wrong password unexpectedly passed.");}catch(InvalidOperationException e)when(e.Message.Contains("password is incorrect")){}
                if(ProfileSaveState.State!="saved")throw new InvalidOperationException("Wrong password turned saved profile red.");
            } finally {CoreClient.DataRoot=prior;}
            string blocker=Path.Combine(folder,"not-a-directory");File.WriteAllText(blocker,"public test fixture");
            try{RemoteProfileCrypto.AtomicLocal(Path.Combine(blocker,"profile"),[1]);throw new InvalidOperationException("Expected filesystem failure did not occur.");}catch(IOException){}
            if(ProfileSaveState.State!="error")throw new InvalidOperationException("Actual local write failure did not reach the footer.");
            RemoteProfileCrypto.AtomicLocal(Path.Combine(folder,"profile"),[1]);
            if(ProfileSaveState.State!="saved")throw new InvalidOperationException("Actual local write success did not reach the footer.");
        } finally {Directory.Delete(folder,true);}
        // Verify fitted native columns both with and without a real vertical scrollbar.
        var grid=dashboard!.Records;var rows=grid.Items.Cast<WalletRow>().ToArray();
        try
        {
            foreach(bool dark in new[]{false,true})
            foreach(bool crowded in new[]{false,true})
            {
                FluentTheme.Apply(this,dark,false);
                grid.Items.Clear();foreach(var row in (crowded?Enumerable.Range(0,30).SelectMany(i=>rows.Select(r=>r with{Id=r.Id+"-"+i})):rows))grid.Items.Add(row);
                await Dispatcher.InvokeAsync(()=>UpdateLayout(),System.Windows.Threading.DispatcherPriority.ContextIdle);
                await Dispatcher.InvokeAsync(()=>UpdateLayout(),System.Windows.Threading.DispatcherPriority.ContextIdle);
                var viewport=Descendants(grid).OfType<ScrollContentPresenter>().First(v=>v.Name=="PART_ScrollContentPresenter");
                if(Math.Abs(grid.Columns.Where(c=>c.Visibility==Visibility.Visible).Sum(c=>c.ActualWidth)-viewport.ActualWidth)>1.1)throw new InvalidOperationException("Unused right strip remains in wallet table.");
                if(ScrollViewer.GetHorizontalScrollBarVisibility(grid)!=ScrollBarVisibility.Disabled)throw new InvalidOperationException("Horizontal table scroll re-enabled.");
                save("ui-wpf-table-edges-"+(crowded?"crowded":"short")+(dark?"-dark":"")+".png");
            }
        }
        finally {FluentTheme.Apply(this,false,false);Width=originalWidth;Height=originalHeight;Navigate("wallets");}
    }
}
