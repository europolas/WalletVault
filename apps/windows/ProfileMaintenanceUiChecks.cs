using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
namespace WalletVault;
public partial class MainWindow
{
    private async Task CheckProfileMaintenance0336(Action<string> save)
    {
        string originalRoot=CoreClient.DataRoot,configuration=LocalProfileLocationStore.ConfigurationPath;var original=LocalProfileLocationStore.Current;bool oldPaired=paired,oldMaster=masterPasswordConfigured;double width=Width,height=Height;
        string sandbox=Path.Combine(Path.GetTempPath(),"WalletVault-maintenance-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(sandbox);
        try{
            string source=Path.Combine(sandbox,"source"),target=Path.Combine(sandbox,"usb-E"),relocated=Path.Combine(sandbox,"usb-D");Directory.CreateDirectory(source);
            LocalProfileLocationStore.ConfigurationPath=Path.Combine(sandbox,"location.json");LocalProfileLocationStore.Current=new(false,source,null,null,[]);
            string credential=Guid.NewGuid().ToString(),vault=Guid.NewGuid().ToString();File.WriteAllText(Path.Combine(source,"vault.credential"),JsonSerializer.Serialize(new{id=credential}));Directory.CreateDirectory(Path.Combine(source,"vaults"));File.WriteAllText(Path.Combine(source,"vaults",vault+".wvlt"),"synthetic encrypted-record placeholder");File.WriteAllText(Path.Combine(source,"independent.wvbackup"),"independent backup placeholder");
            LocalProfileLocationStore.Remember(source,[vault]);if(LocalProfileLocationStore.Missing(LocalProfileLocationStore.Load())!=null)throw new InvalidOperationException("Complete profile was reported missing.");
            if(LocalProfileLocationStore.Move(source,target)!=0||File.Exists(Path.Combine(source,"vault.credential"))||!File.Exists(Path.Combine(source,"independent.wvbackup")))throw new InvalidOperationException("Move failed verified-copy / independent backup contract.");
            Directory.Move(target,relocated);if(LocalProfileLocationStore.Missing(LocalProfileLocationStore.Load())==null||Directory.Exists(target))throw new InvalidOperationException("Missing USB path silently became an empty profile.");LocalProfileLocationStore.VerifyRelocation(relocated);LocalProfileLocationStore.Save(LocalProfileLocationStore.At(LocalProfileLocationStore.Current,relocated));if(LocalProfileLocationStore.Missing(LocalProfileLocationStore.Load())!=null)throw new InvalidOperationException("Relocated same profile failed to load.");
            File.WriteAllText(Path.Combine(relocated,"vault.credential"),JsonSerializer.Serialize(new{id=Guid.NewGuid().ToString()}));bool rejected=false;try{LocalProfileLocationStore.VerifyRelocation(relocated);}catch(IOException){rejected=true;}if(!rejected)throw new InvalidOperationException("Another PC credential was accepted as the same profile.");File.WriteAllText(Path.Combine(relocated,"vault.credential"),JsonSerializer.Serialize(new{id=credential}));File.Delete(Path.Combine(relocated,"vaults",vault+".wvlt"));if(LocalProfileLocationStore.Missing(LocalProfileLocationStore.Current)==null)throw new InvalidOperationException("Incomplete profile was accepted.");
            CoreClient.DataRoot=relocated;paired=masterPasswordConfigured=true;Width=1120;Height=610;
            foreach(bool dark in new[]{false,true}){
                FluentTheme.Apply(this,dark,false);Navigate("appearance");UpdateLayout();var selectors=Descendants(ContentHost).OfType<ComboBox>().ToArray();var theme=selectors.Single(c=>AutomationProperties.GetName(c)=="Theme");var scale=selectors.Single(c=>AutomationProperties.GetName(c)=="Text scale");if(Math.Abs(theme.TransformToAncestor(ContentHost).Transform(new Point()).Y-scale.TransformToAncestor(ContentHost).Transform(new Point()).Y)>.5)throw new InvalidOperationException("Theme and scale are not on the same row.");save($"ui-wpf-theme-paired-selectors-{(dark?"dark":"light")}.png");

                Navigate("settings");double titleY=PageTitle.TransformToAncestor(this).Transform(new Point()).Y;Navigate("starter");UpdateLayout();if(Math.Abs(PageTitle.TransformToAncestor(this).Transform(new Point()).Y-titleY)>.5)throw new InvalidOperationException("Full guide button shifts the Starter title.");save($"ui-wpf-starter-title-padding-{(dark?"dark":"light")}.png");
                Navigate("reset");UpdateLayout();save($"ui-wpf-reset-confirmation-{(dark?"dark":"light")}.png");var mode=Descendants(ContentHost).OfType<ComboBox>().Single();mode.SelectedIndex=1;UpdateLayout();save($"ui-wpf-reset-lost-phone-{(dark?"dark":"light")}.png");
            }
            // These injected calls never contact a provider. Verify queue and retry behavior.
            var queue=new BalanceProviderQueue();int active=0,max=0,calls=0;
            async Task<int> Read(){active++;max=Math.Max(max,active);await Task.Delay(10);active--;return ++calls;}
            await Task.WhenAll(Enumerable.Range(0,3).Select(_=>queue.Read("ethereum","https://synthetic.invalid",Read,CancellationToken.None)));if(max!=1||calls!=3)throw new InvalidOperationException("Balance provider calls were not serialized.");
            int attempts=0;int value=await queue.Read("ethereum","https://synthetic.invalid",()=>++attempts==1?Task.FromException<int>(new IOException("provider rate limit reached (429)")):Task.FromResult(7),CancellationToken.None);if(value!=7||attempts!=2)throw new InvalidOperationException("Rate-limited balance did not retry.");using var cancel=new CancellationTokenSource();cancel.Cancel();bool cancelled=false;try{await queue.Read("ethereum","https://synthetic.invalid",Read,cancel.Token);}catch(OperationCanceledException){cancelled=true;}if(!cancelled)throw new InvalidOperationException("Cancelled queued read executed.");
        }finally{CoreClient.DataRoot=originalRoot;LocalProfileLocationStore.ConfigurationPath=configuration;LocalProfileLocationStore.Current=original;paired=oldPaired;masterPasswordConfigured=oldMaster;FluentTheme.Apply(this,false,false);Width=width;Height=height;Navigate("wallets");Directory.Delete(sandbox,true);}
    }
}
