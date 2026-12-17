using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;

namespace WalletVault;

public partial class MainWindow
{
    private async Task CheckStorageV45(Action<string> capture)
    {
        bool wasDark=FluentTheme.Dark;
        async Task Layout()=>await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ContextIdle);
        TControl InDialog<TControl>(string name) where TControl:FrameworkElement=>
            Descendants(FormDialogHost).OfType<TControl>().Single(control=>AutomationProperties.GetName(control)==name);

        try
        {
            foreach(bool dark in new[]{false,true})
            {
                string theme=dark?"dark":"light";
                FluentTheme.Apply(this,dark,false);
                var dialog=ShowProfileStorageDialog(new SftpConnectionSettings{Host="vault.example.com",Directory="/profile/main-std"});
                await Layout();
                var disclosure=InDialog<Expander>("Server setup & local backup");
                if(disclosure.IsExpanded)
                    throw new InvalidOperationException("P207 storage options are not collapsed initially.");
                capture($"v45-storage-{theme}-collapsed");

                disclosure.IsExpanded=true;
                await Layout();
                var save=InDialog<Button>("Save local backup settings");
                disclosure.ApplyTemplate();
                var checkbox=Descendants(disclosure).OfType<CheckBox>().Single();
                var guide=InDialog<Button>("Open setup guide");
                var uncheckedPosition=save.TranslatePoint(new Point(),FormDialogHost);
                double height=disclosure.ActualHeight;
                if(save.IsEnabled||!guide.IsVisible)
                    throw new InvalidOperationException("P207 unchecked backup save should be disabled.");
                capture($"v45-storage-{theme}-unchecked");

                checkbox.IsChecked=true;
                await Layout();
                if(!save.IsEnabled||!Equals((save.Background as SolidColorBrush)?.Color,((SolidColorBrush)FindResource("FormDialogAccentBrush")).Color)
                    ||save.TranslatePoint(new Point(),FormDialogHost)!=uncheckedPosition||Math.Abs(height-disclosure.ActualHeight)>.5)
                    throw new InvalidOperationException("P207 checked backup save should use the blue style and preserve row geometry.");
                capture($"v45-storage-{theme}-checked");
                checkbox.IsChecked=false;
                await Layout();
                if(save.IsEnabled)throw new InvalidOperationException("P207 backup save stayed enabled after unchecking.");
                closeFormDialog!.Invoke();
                await dialog;
            }
            FluentTheme.Apply(this,false,false);
            var setup=CreateSftpServerDialog();
            setup.Show();
            try
            {
                if(setup.FullGuideButton.Content as string!="Full guide"||setup.ShowGuide() is not {} guide)
                    throw new InvalidOperationException("P208 English Full guide is unavailable.");
                try
                {
                    var view=(FlowDocumentScrollViewer)guide.Content;
                    await guide.Dispatcher.InvokeAsync(guide.UpdateLayout,DispatcherPriority.ApplicationIdle);
                    var body=view.Document;
                    var text=new TextRange(body.ContentStart,body.ContentEnd).Text;
                    if(guide.Title!="WalletVault · SFTP server setup and recovery"
                        ||!text.Contains("Choose the option that matches your access")||!text.Contains("Managed SFTP")
                        ||text.Contains("Šaltiniai")||text.Contains("Atnaujinimai")
                        ||body.Blocks.OfType<BlockUIContainer>().Any(block=>!AutomationProperties.GetName(block.Child).StartsWith("Command block ")))
                        throw new InvalidOperationException("P208 guide headings, table or command accessibility text differ.");
                    var bitmap=new System.Windows.Media.Imaging.RenderTargetBitmap(
                        (int)Math.Ceiling(view.ActualWidth),(int)Math.Ceiling(view.ActualHeight),96,96,PixelFormats.Pbgra32);
                    bitmap.Render(view);
                    var encoder=new System.Windows.Media.Imaging.PngBitmapEncoder();
                    encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                    using var file=File.Create(Path.Combine(AppContext.BaseDirectory,"disclosure-v45-full-guide.png"));
                    encoder.Save(file);
                }
                finally{guide.Close();}
            }
            finally{setup.Close();}
        }
        finally
        {
            closeFormDialog?.Invoke();
            FluentTheme.Apply(this,wasDark,false);
        }
    }
}
