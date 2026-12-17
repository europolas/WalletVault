using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
namespace WalletVault;
public partial class MainWindow
{
    private async Task<string> PromptExchangePassphrase(JsonObject message)
    {
        bool creating=message["new_exchange"]?.GetValue<bool>()==true;
        var body = FormBody(creating ? "Create passphrase" : "Join encrypted exchange",
            "Use the same passphrase on both PCs. Store it apart from the descriptor.");
        body.MaxWidth = double.PositiveInfinity;
        var password = SecretField(body, "Exchange passphrase");
        var repeat = SecretField(body, "Repeat exchange passphrase");
        var reveal = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 120,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Field(body, "Visible exchange passphrase", reveal);
        FieldVisible(body, reveal, false);
        var visibleFor = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        var saved = new CheckBox { Content = T("I saved the passphrase for the other PC."), Margin = new(0,4,0,0) };
        void Hide()
        {
            visibleFor.Stop();
            reveal.Clear();
            FieldVisible(body, reveal, false);
        }
        var show = ActionButton("Show for 60 seconds", () =>
        {
            if (visibleFor.IsEnabled) { Hide(); return; }
            reveal.Text = password.Password;
            FieldVisible(body, reveal, true);
            visibleFor.Start();
        });
        AutomationProperties.SetName(show, "Show passphrase for 60 seconds");
        reveal.IsVisibleChanged += (_, _) =>
        {
            ((TextBlock)show.Content).Text = reveal.IsVisible ? "Hide passphrase" : "Show for 60 seconds";
            AutomationProperties.SetName(show, reveal.IsVisible ? "Hide passphrase" : "Show passphrase for 60 seconds");
        };
        void Generate()
        {
            Hide();
            byte[] random = RandomNumberGenerator.GetBytes(24);
            try { password.Password = repeat.Password = Convert.ToBase64String(random); }
            finally { CryptographicOperations.ZeroMemory(random); }
            saved.IsChecked = false;
        }
        visibleFor.Tick += (_, _) => Hide();
        password.PasswordChanged += (_, _) => { saved.IsChecked = false; if (visibleFor.IsEnabled) reveal.Text = password.Password; };
        if (creating)
        {
            Generate();
            ActionRow(body, ActionButton("Generate passphrase", Generate), show);
            body.Children.Add(saved);
        }
        else ActionRow(body, show);
        var hint = T("Use a strong, unique passphrase (20–1024 bytes) to resist offline guessing. WalletVault never saves it or copies it to the clipboard.", "Caption");
        hint.Margin = new(0,4,0,0);
        body.Children.Add(hint);
        var completion=new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        cancelInteraction=()=>completion.TrySetCanceled();
        long ttl=Math.Clamp(message["remaining_ms"]?.GetValue<long>()??1,1,600000);var watch=Stopwatch.StartNew();
        var countdown=ShowPageCountdown(ttl);
        var timer=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(250)};
        timer.Tick+=(_,_)=>{long left=ttl-watch.ElapsedMilliseconds;countdown.SetCountdown(left);if(left<=0)completion.TrySetCanceled();};timer.Start();
        void Continue(){if(watch.ElapsedMilliseconds>=ttl){completion.TrySetCanceled();return;}if(Encoding.UTF8.GetByteCount(password.Password) is <20 or >1024||password.Password!=repeat.Password||creating&&saved.IsChecked!=true){Notice(creating?"Use matching strong passphrases (20 to 1024 UTF-8 bytes) and confirm that you kept this value for the offline PC.":"Enter the same exchange passphrase in both fields (20 to 1024 UTF-8 bytes).");return;}completion.TrySetResult(JsonSerializer.Serialize(new{password=password.Password}));}
        ActionRow(body,ActionButton("Continue",Continue,true),ActionButton("Cancel",()=>completion.TrySetCanceled()));
        password.KeyDown+=(_,e)=>{if(e.Key==System.Windows.Input.Key.Enter){e.Handled=true;Continue();}};repeat.KeyDown+=(_,e)=>{if(e.Key==System.Windows.Input.Key.Enter){e.Handled=true;Continue();}};
        using var registration=operation!.Token.Register(()=>completion.TrySetCanceled());
        try{return await completion.Task;}
        finally{timer.Stop();PageTitleRow.Children.Remove(countdown);Hide();password.Clear();repeat.Clear();cancelInteraction=null;}
    }
}
