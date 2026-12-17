using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;

namespace WalletVault;

internal sealed class ButtonFeedback
{
    private readonly Button button;
    private readonly string label;

    internal ButtonFeedback(Button button,string label)
    {
        this.button=button;
        this.label=label;
        Set(label);
    }
    private readonly DispatcherTimer timer = new() { Interval=TimeSpan.FromSeconds(3) };
    private EventHandler? tick;

    internal void Set(string text)
    {
        if(button.Content is TextBlock caption)caption.Text=text;
        else button.Content=text;
        AutomationProperties.SetName(button,text);
    }

    internal void Reset()
    {
        timer.Stop();
        if(tick!=null)timer.Tick-=tick;
        tick=null;
        Set(label);
    }

    internal void Show(string message, Action? complete=null)
    {
        Reset();
        Set(message);
        tick=(_,_)=>{Reset();complete?.Invoke();};
        timer.Tick+=tick;
        timer.Start();
    }

    internal void Copy(string value)
    {
        try { Clipboard.SetText(value);Show("✓ Copied"); }
        catch(ExternalException) { Show("Try again"); }
    }
}
