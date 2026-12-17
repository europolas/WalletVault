using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
namespace WalletVault;
public partial class MainWindow
{
    private void UpdateFooterStates()
    {
        UpdateProfileFooter();
        FooterStates.Children.Clear();
        void State(string text,bool ready,string help,string destination){var row=new StackPanel{Orientation=Orientation.Horizontal};row.Children.Add(new Border{Width=6,Height=6,CornerRadius=new(3),Background=ready?new SolidColorBrush(Color.FromRgb(24,140,71)):(Brush)FindResource("SecondaryTextBrush"),Margin=new(0,0,5,0)});var caption=T(text,"Caption");caption.TextWrapping=TextWrapping.NoWrap;caption.FontSize=12*Math.Min(TextScale.Factor,1.15);row.Children.Add(caption);var button=new Button{Content=row,Padding=new(0),MinHeight=20,MinWidth=0,BorderThickness=new(0),Background=Brushes.Transparent,Margin=new(0,0,14,0),ToolTip=help};button.Click+=(_,_)=>{if(!busy)Navigate(destination);};FooterStates.Children.Add(button);}
        State(paired?"Phone paired":"Phone not paired",paired,"Offline phone connection and settings","phone");
        int count=verified.Count(id=>records.ContainsKey(id));
        State($"Keys unlocked {count}/{records.Count}",records.Count>0&&count==records.Count,"Keys successfully unlocked in this session. New or changed keys need verification.","wallets");
        bool exported=core.Remote?.Settings.RecoveryExported!=null;
        State(exported?"Backup exported":"Check backups",exported,"Keep an independent full recovery backup, recovery phrase, original phone PIN and PC password. Exported does not prove the copy is still available.","backups");
        foreach (var caption in Descendants(FooterStates).OfType<TextBlock>().Append(ProfileLocationText))
            caption.FontSize = 12 * Math.Min(TextScale.Factor, 1.15);
    }
}
