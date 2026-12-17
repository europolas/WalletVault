using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace WalletVault;

public partial class MainWindow
{
    private async Task CheckSharedComboBoxes(Action<string> save)
    {
        if(!testing)throw new InvalidOperationException("Isolated UI mode required.");

        async Task Select(ComboBox combo,int index,string expected,string screenshot)
        {
            Activate();combo.BringIntoView();combo.Focus();
            await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ContextIdle);
            var peer=UIElementAutomationPeer.CreatePeerForElement(combo)!;
            var expansion=(IExpandCollapseProvider)peer.GetPattern(PatternInterface.ExpandCollapse)!;
            async Task<ISelectionItemProvider> Expand()
            {
                expansion.Expand();
                var elapsed=System.Diagnostics.Stopwatch.StartNew();
                while(combo.IsDropDownOpen&&elapsed.Elapsed<TimeSpan.FromSeconds(4))
                {
                    await Dispatcher.InvokeAsync(UpdateLayout,DispatcherPriority.ApplicationIdle);
                    if(combo.ItemContainerGenerator.ContainerFromIndex(index) is ComboBoxItem {IsVisible:true} visual&&
                        UIElementAutomationPeer.CreatePeerForElement(visual) is {} visualPeer&&visualPeer.GetName()==expected&&
                        visualPeer.GetPattern(PatternInterface.SelectionItem) is ISelectionItemProvider actual&&actual.SelectionContainer!=null)
                        return actual;
                    await Task.Delay(25);
                }
                throw new InvalidOperationException($"Visible dropdown item '{expected}' lacks named UIA selection. Open={combo.IsDropDownOpen}; generated={combo.ItemContainerGenerator.Status}.");
            }
            await Expand();
            if(peer.GetChildren()?.SingleOrDefault(p=>p.GetName()==expected) is not {} logicalPeer||
                logicalPeer.GetPattern(PatternInterface.SelectionItem) is not ISelectionItemProvider logical)
                throw new InvalidOperationException($"Logical dropdown item '{expected}' lacks UIA selection.");
            save(screenshot);
            if(combo.Template.FindName("PART_Popup",combo) is Popup {Child:System.Windows.FrameworkElement popup})
            {
                var area=new System.Windows.Rect(0,0,popup.ActualWidth,popup.ActualHeight);
                var scene=new DrawingVisual();
                using(var draw=scene.RenderOpen())draw.DrawRectangle(new VisualBrush(popup),null,area);
                var image=new RenderTargetBitmap((int)Math.Ceiling(area.Width),(int)Math.Ceiling(area.Height),96,96,PixelFormats.Pbgra32);
                image.Render(scene);
                var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(image));
                using var output=File.Create(Path.Combine(AppContext.BaseDirectory,Path.GetFileNameWithoutExtension(screenshot)+"-dropdown.png"));
                png.Save(output);
            }
            logical.Select();
            if(combo.SelectedIndex!=index||expansion.ExpandCollapseState!=ExpandCollapseState.Collapsed)
                throw new InvalidOperationException($"Logical selection left '{expected}' unselected or the dropdown open.");
            var actual=await Expand();
            actual.Select();
            if(combo.SelectedIndex!=index||expansion.ExpandCollapseState!=ExpandCollapseState.Collapsed)
                throw new InvalidOperationException($"Selecting visible '{expected}' did not close the dropdown.");
        }

        bool dark=FluentTheme.Dark;
        try
        {
            foreach(bool isDark in new[]{false,true})
            {
                FluentTheme.Apply(this,isDark,false);
                string theme=isDark?"dark":"light";
                Navigate("addressbook");await navigationTask;ShowRecipientEditor(null);UpdateLayout();
                var network=Descendants(ContentHost).OfType<ComboBox>().Single(c=>AutomationProperties.GetName(c)=="Network");
                int sol=network.Items.Cast<NetworkChoice>().ToList().FindIndex(c=>c.Id=="solana");
                await Select(network,sol,"Solana",$"ui-wpf-add-recipient-network-{theme}.png");
                if(network.SelectedValue as string!="solana")throw new InvalidOperationException("Recipient network value did not update.");

                Navigate("providers");await navigationTask;ShowProviders("solana");UpdateLayout();
                var provider=Descendants(ContentHost).OfType<ComboBox>().Single(c=>c.ItemsSource is ProviderPreset[]);
                int quick=provider.Items.Cast<ProviderPreset>().ToList().FindIndex(p=>p.Id=="quicknode");
                await Select(provider,quick,"QuickNode",$"ui-wpf-solana-provider-{theme}.png");
                if(provider.SelectedItem is not ProviderPreset {Id:"quicknode"})throw new InvalidOperationException("Provider value did not update.");
            }
        }
        finally{FluentTheme.Apply(this,dark,false);Navigate("wallets");}
    }
}
