using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
namespace WalletVault;

public partial class MainWindow
{
    private async Task CheckOfflineWorkflow0342(Action<string> save)
    {
        if(!testing)throw new InvalidOperationException("Isolated UI mode required.");
        double width=Width,height=Height;string mode=FluentTheme.Mode;
        try{
            foreach(bool dark in new[]{false,true})foreach(double scale in new[]{1.0,1.5,2.25})foreach(bool monero in new[]{false,true}){
                TextScale.Apply(this,scale);FluentTheme.Apply(this,dark,false);Width=1120;Height=800;
                Navigate("settings");
                if(monero)
                {
                    ShowMoneroExchange();
                    UpdateLayout();
                    Descendants(PageHost).OfType<Button>().Single(b=>AutomationProperties.GetName(b)=="Continue as offline PC")
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                else ShowOfflineTransferFiles();
                UpdateLayout();await Dispatcher.InvokeAsync(()=>UpdateLayout(),DispatcherPriority.ApplicationIdle);
                var scroll=(ScrollViewer)PageHost.Content;var key=Descendants(PageHost).OfType<ComboBox>().First();var selected=key.SelectedValue;
                var filename=monero?null:Descendants(PageHost).OfType<TextBox>().Last();if(filename!=null)filename.Text=@"C:\Synthetic payments\review.wvunsigned";
                var instructions=Descendants(PageHost).OfType<Expander>().Single(e=>AutomationProperties.GetName(e)=="Setup and step-by-step instructions");
                instructions.IsExpanded=true;UpdateLayout();await Dispatcher.InvokeAsync(()=>UpdateLayout(),DispatcherPriority.ApplicationIdle);
                string name="ui-wpf-offline-"+(monero?"monero":"files")+"-"+(dark?"dark":"light")+"-"+scale.ToString(System.Globalization.CultureInfo.InvariantCulture);
                save(name+"-instructions.png");instructions.IsExpanded=false;UpdateLayout();await Dispatcher.InvokeAsync(()=>UpdateLayout(),DispatcherPriority.ApplicationIdle);
                if(!Equals(key.SelectedValue,selected)||filename!=null&&filename.Text!=@"C:\Synthetic payments\review.wvunsigned")throw new InvalidOperationException("Opening instructions lost the selected wallet or file.");
                scroll.ScrollToEnd();await Dispatcher.InvokeAsync(()=>UpdateLayout(),DispatcherPriority.ApplicationIdle);
                foreach(var row in Descendants(PageHost).OfType<WrapPanel>().Where(p=>p.Tag as string=="natural_action_row")){
                    foreach(var button in row.Children.OfType<Button>()){
                        var point=button.TranslatePoint(new Point(),scroll);
                        if(point.X<-.5||point.X+button.ActualWidth>scroll.ActualWidth+1||button.Content is not TextBlock{TextWrapping:TextWrapping.NoWrap})throw new InvalidOperationException("Offline action is clipped or its label wraps.");
                    }
                    if(!monero&&scale==1){var actions=row.Children.OfType<Button>().ToArray();if(actions.Length!=2||Math.Abs(actions[0].TranslatePoint(new Point(),row).Y-actions[1].TranslatePoint(new Point(),row).Y)>1)throw new InvalidOperationException("File selection and inspection are not on the same action row.");}
                }
                if(monero){
                    foreach(var action in new[]{"Prepare this PC","Unlock saved sessions…"})
                    {
                        var button=Descendants(PageHost).OfType<Button>().Single(b=>AutomationProperties.GetName(b)==action);
                        var point=button.TranslatePoint(new Point(),scroll);
                        if(!button.IsVisible||point.X<-.5||point.X+button.ActualWidth>scroll.ActualWidth+1)
                            throw new InvalidOperationException($"Monero action is missing or clipped: {action}.");
                    }
                }
                scroll.ScrollToTop();await Dispatcher.InvokeAsync(()=>UpdateLayout(),DispatcherPriority.ApplicationIdle);save(name+".png");
            }
            TextScale.Apply(this,1);FluentTheme.Apply(this,false,false);Navigate("phone");UpdateLayout();
            if(PageTitle.Text!="Security"||!Descendants(NavPhone).OfType<TextBlock>().Any(t=>t.Text=="Security"))throw new InvalidOperationException("The Security title and navigation label differ.");
            save("ui-wpf-security-renamed.png");
        }finally{TextScale.Apply(this,1);FluentTheme.SetMode(this,mode,false);Width=width;Height=height;Navigate("wallets");}
    }
}
