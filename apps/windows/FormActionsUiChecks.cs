using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
namespace WalletVault;
public partial class MainWindow
{
    private async Task CheckFormActionsUi(Action<string> save)
    {
        bool configured=masterPasswordConfigured, phone=paired, offline=offlineCreationAvailable;
        bool usb=FluentTheme.UseUsbFiles;double width=Width,height=Height,originalScale=TextScale.Factor;
        string? selected=selectedId;
        async Task Check(string name)
        {
            await Dispatcher.InvokeAsync(()=>UpdateLayout(),System.Windows.Threading.DispatcherPriority.ContextIdle);
            await Dispatcher.InvokeAsync(()=>UpdateLayout(),System.Windows.Threading.DispatcherPriority.ContextIdle);
            var host=PageHost;
            var candidates=Descendants(host).OfType<FrameworkElement>().Where(e=>e.IsVisible&&
                (e is StackPanel p&&p.Tag as string=="action_row" || e is WrapPanel w&&w.Tag as string=="natural_action_row" || e is Button b&&b.Parent is StackPanel{Orientation:Orientation.Vertical})).ToArray();
            foreach(var action in candidates)
            {
                if(action.Parent is not StackPanel parent)continue;
                int index=parent.Children.IndexOf(action);
                var previous=parent.Children.Cast<UIElement>().Take(index).OfType<FrameworkElement>().LastOrDefault(e=>e.Visibility==Visibility.Visible);
                if(previous==null)continue;
                double top=action.TransformToAncestor(parent).Transform(new Point()).Y;
                double bottom=previous.TransformToAncestor(parent).Transform(new Point(0,previous.ActualHeight)).Y;
                // Wrapping rows reserve trailing space for a potential next
                // line. Check the visible button edges, not that empty space.
                if(action is WrapPanel{Tag:"natural_action_row"} natural)
                    top=natural.Children.OfType<Button>().Min(b=>b.TransformToAncestor(parent).Transform(new Point()).Y);
                if(previous is WrapPanel{Tag:"natural_action_row"} prior)
                    bottom=prior.Children.OfType<Button>().Max(b=>b.TransformToAncestor(parent).Transform(new Point(0,b.ActualHeight)).Y);
                if(Math.Abs(top-bottom-FormActionGap)>1)throw new InvalidOperationException($"Wrong action gap on {name}: {top-bottom} DIP, {AutomationProperties.GetName(action)}.");
                if(action is Panel row)
                {
                    var buttons=row.Children.OfType<Button>().ToArray();
                    foreach(var button in buttons)if(button.HorizontalAlignment!=HorizontalAlignment.Left||button.ActualWidth>row.ActualWidth+.5)throw new InvalidOperationException("Action button stretches or overflows its row on "+name);
                }
            }
            if(TextScale.Factor==1){save("ui-wpf-action-spacing-"+name+"-"+(FluentTheme.Dark?"dark":"light")+".png");}
        }
        try
        {
            masterPasswordConfigured=paired=offlineCreationAvailable=true;
            selectedId=records.Keys.First();FluentTheme.SetFileTransport(true,false);
            foreach(double factor in new[]{1d,1.5,2.25})
            {
                TextScale.Apply(this,factor);Width=1120;Height=720;
                foreach(bool dark in new[]{false,true})
                {
                    FluentTheme.Apply(this,dark,false);
                    foreach(string editor in new[]{"pairing","password","lock","pin","phrase","replace"})
                    {
                        Navigate("phone");ShowSecurityWorkspace(editor);UpdateLayout();
                        await Check("security-"+editor);
                    }
                    foreach(string target in new[]{"providers","fiat","backups","import"}){Navigate(target);await Check(target);}
                    Navigate("address_book");await navigationTask;ShowRecipientEditor(null);await Check("add-recipient");
                    Navigate("wallets");ShowPrivateKeyAccess();await Check("private-key");
                    foreach(bool delete in new[]{false,true}){Navigate("wallets");ShowRecordEditor(delete);await Check(delete?"delete-key":"edit-record");}
                }
            }
        }
        finally
        {
            masterPasswordConfigured=configured;paired=phone;offlineCreationAvailable=offline;selectedId=selected;
            FluentTheme.SetFileTransport(usb,false);TextScale.Apply(this,originalScale);Width=width;Height=height;FluentTheme.Apply(this,false,false);Navigate("wallets");
        }
    }
}
