using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Automation;
namespace WalletVault;
public partial class MainWindow
{
    private async Task CheckPolish0332(Action<string> save)
    {
        double width=Width,height=Height;bool pc=masterPasswordConfigured,phone=paired,offline=offlineCreationAvailable;
        async Task Layout(){await Dispatcher.InvokeAsync(()=>UpdateLayout(),System.Windows.Threading.DispatcherPriority.ContextIdle);await Dispatcher.InvokeAsync(()=>UpdateLayout(),System.Windows.Threading.DispatcherPriority.ContextIdle);}
        T Named<T>(string name)where T:FrameworkElement=>Descendants(ContentHost).OfType<T>().Single(e=>AutomationProperties.GetName(e)==name);
        try {
            FluentTheme.SetTypography(this,100,14,"Segoe UI");FluentTheme.SetRegionTypography(this,"Segoe UI",FluentTheme.DefaultNavigationFontSize,"Segoe UI",14);TextScale.Apply(this,1);
            Navigate("appearance");await Layout();
            foreach(string name in new[]{"Page","Navigation","Tables"}) {
                var family=Named<ComboBox>(name+" font family");var size=Named<ComboBox>(name+" font size");
                if(family.Parent!=size.Parent||Grid.GetRow(family)!=Grid.GetRow(size)||Grid.GetColumn(family)>=Grid.GetColumn(size))throw new InvalidOperationException("Font controls must share one row: "+name);
            }
            Named<ComboBox>("Page font size").SelectedItem=18d;await Layout();Named<ComboBox>("Navigation font size").SelectedItem=16d;await Layout();Named<ComboBox>("Tables font size").SelectedItem=12d;await Layout();
            string alternate=FluentTheme.FontFamilies.Contains("Consolas")?"Consolas":"Segoe UI";
            Named<ComboBox>("Navigation font family").SelectedItem=alternate;await Layout();Named<ComboBox>("Tables font family").SelectedItem=alternate;
            await Layout();FluentTheme.Initialize(this,true);await Layout();
            if(FluentTheme.BaseFontSize!=18||FluentTheme.NavigationFontSize!=16||FluentTheme.TableBaseFontSize!=12||FluentTheme.TableFontFamilyName!=alternate||Status.Text=="Appearance saved")throw new InvalidOperationException("Regional typography persistence failed.");
            using(var json=JsonDocument.Parse(AppearanceSnapshot()))if(json.RootElement.GetProperty("navigation_font_size").GetDouble()!=16||json.RootElement.GetProperty("table_font_family").GetString()!=alternate)throw new InvalidOperationException("SFTP typography snapshot is incomplete.");
            save("ui-wpf-three-font-pairs.png");Navigate("wallets");await Layout();
            if(Math.Abs(dashboard!.Records.FontSize-12)>.01||dashboard.Records.FontFamily.Source!=alternate)throw new InvalidOperationException("Table font inherited the Page override.");
            foreach(var button in new[]{NavWallets,NavAddressBook,NavTransactions,NavPhone}){CheckNavigationLabel(button);if(button.FontFamily.Source!=alternate||Math.Abs(button.FontSize-16)>.01)throw new InvalidOperationException("Navigation font override failed.");}
            Navigate("appearance");await Layout();Named<Button>("Reset appearance").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await Layout();
            if(FluentTheme.NavigationFontSize!=14||FluentTheme.TableBaseFontSize!=14||FluentTheme.NavigationFontFamilyName!="Segoe UI"||FluentTheme.TableFontFamilyName!="Segoe UI")throw new InvalidOperationException("Reset missed regional fonts.");
            masterPasswordConfigured=paired=offlineCreationAvailable=true;Width=1120;
            foreach(double scale in new[]{1d,1.5,2.25}) {
                TextScale.Apply(this,scale);Navigate("phone");UpdateWindowMinimum(initial:true);await Task.Delay(100);await Layout();
                var summary=Descendants(ContentHost).OfType<ScrollViewer>().Single(e=>AutomationProperties.GetName(e)=="PC and Phone status");
                if(summary.ExtentHeight>summary.ViewportHeight+1){save("ui-wpf-minimum-clip-error.png");throw new InvalidOperationException($"PC/Phone clipped: Height={Height}/{ActualHeight}, Min={MinHeight}, scale={scale}, extent={summary.ExtentHeight}/{summary.ViewportHeight}, heading={PageHeading.ActualHeight}, left={summary.ActualWidth}, frame={WindowFrameHeight()}.");}
                if(summary.ComputedVerticalScrollBarVisibility==Visibility.Visible)throw new InvalidOperationException("Left summary exposes a scrollbar.");
                foreach(var badge in Descendants(PageHeading).OfType<Border>().Where(b=>b.Child is TextBlock t&&t.Text is "1" or "2" or "3"))
                    if(((TextBlock)badge.Child).DesiredSize.Height>badge.ActualHeight-2)throw new InvalidOperationException("Setup step number clips inside its badge.");
                var last=Descendants(summary).OfType<Border>().Single(b=>AutomationProperties.GetName(b)=="Recovery summary");
                double bottom=last.TransformToAncestor(AppContent).Transform(new Point(0,last.ActualHeight)).Y;
                if(bottom>AppContent.ActualHeight+.5)
                    throw new InvalidOperationException("The Recovery card extends beyond the minimum-height workspace.");
                if(scale==1&&Height>=640)throw new InvalidOperationException("Default minimum height was not reduced.");
                save("ui-wpf-security-content-minimum-"+scale.ToString(System.Globalization.CultureInfo.InvariantCulture)+".png");
            }
            TextScale.Apply(this,1);Width=1120;Height=720;Navigate("wallets");FluentTheme.Apply(this,true,false);await Layout();
            AppContent.IsEnabled=false;await Layout();
            var table=dashboard!.Records;var image=new RenderTargetBitmap((int)table.ActualWidth,(int)table.ActualHeight,96,96,PixelFormats.Pbgra32);image.Render(table);
            var pixel=new byte[4];image.CopyPixels(new Int32Rect(image.PixelWidth/2,image.PixelHeight-15,1,1),pixel,4,0);
            save("ui-wpf-balances-busy-dark.png");
            if(pixel[0]>100&&pixel[1]>100&&pixel[2]>100){
                var border=table.Template.FindName("border",table) as Border;
                var groups=border==null?"no border":string.Join(";",VisualStateManager.GetVisualStateGroups(border).OfType<VisualStateGroup>().Select(g=>g.Name+"="+g.CurrentState?.Name+":"+string.Join(",",g.States.OfType<VisualState>().Select(s=>s.Name+"/"+s.Storyboard?.Children.Count))));
                throw new InvalidOperationException($"Disabled/busy dark table turns light. KeepTheme={WalletTableVisuals.GetKeepTheme(table)}; Background={table.Background}/{border?.Background}; states={groups}");
            }
            save("ui-wpf-balances-busy-dark.png");AppContent.IsEnabled=true;await Layout();save("ui-wpf-balances-after-refresh-dark.png");
        }finally{AppContent.IsEnabled=true;masterPasswordConfigured=pc;paired=phone;offlineCreationAvailable=offline;FluentTheme.SetTypography(this,100,14,"Segoe UI");FluentTheme.SetRegionTypography(this,"Segoe UI",FluentTheme.DefaultNavigationFontSize,"Segoe UI",14);TextScale.Apply(this,1);FluentTheme.Apply(this,false,false);Width=width;Height=height;Navigate("wallets");}
    }
}
