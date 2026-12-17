using System.Windows;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Animation;
namespace WalletVault;
public partial class MainWindow
{
    private string? profileFooterState;
    private void InitializeProfileFooter()
    {
        void Changed() { if(Dispatcher.CheckAccess())UpdateProfileFooter();else Dispatcher.BeginInvoke(new Action(UpdateProfileFooter)); }
        ProfileSaveState.Changed+=Changed;
        Closed+=(_,_)=>ProfileSaveState.Changed-=Changed;
        UpdateProfileFooter();
    }
    private static string ProfileLocation(bool sftp,bool localCopy) => sftp?localCopy?"Profile SFTP + Local":"Profile SFTP":"Profile Local";
    private void UpdateProfileFooter()
    {
        ProfileLocationText.Text=ProfileLocation(core.RemoteRequired,core.Remote?.Settings.LocalBackupEnabled==true);
        string state=core.RemoteRequired&&(core.Remote is not {Connected:true}||core.Remote.LocalBackupError!=null)?"error":ProfileSaveState.State;
        string description=state switch{"saving"=>"Saving profile…","error"=>core.Remote?.LocalBackupError??"Profile save or connection was not confirmed. Check the latest error before continuing.",_=>"Profile saved"};
        FooterSummary.ToolTip=description;AutomationProperties.SetName(FooterSummary,ProfileLocationText.Text+" · "+description);
        AutomationProperties.SetItemStatus(ProfileLocationText,description);
        if(state==profileFooterState)return;profileFooterState=state;
        var brush=new SolidColorBrush(state switch{"saving"=>Color.FromRgb(226,166,0),"error"=>Color.FromRgb(196,43,28),_=>Color.FromRgb(24,140,71)});
        ProfileSaveDot.Background=brush;
        if(state=="saving")brush.BeginAnimation(SolidColorBrush.ColorProperty,new ColorAnimation(brush.Color,Colors.White,TimeSpan.FromMilliseconds(450)){AutoReverse=true,RepeatBehavior=RepeatBehavior.Forever});
    }
}
