using System.Globalization;
using System.Windows.Controls;
namespace WalletVault;
internal static class FiatCurrencies
{
    // All fiat quote currencies supported by the configured CoinGecko price provider.
    internal static readonly string[] Codes="USD AED ARS AUD BDT BHD BMD BRL CAD CHF CLP CNY CZK DKK EUR GBP GEL HKD HUF IDR ILS INR JPY KRW KWD LKR MMK MXN MYR NGN NOK NZD PHP PKR PLN RUB SAR SEK SGD THB TRY TWD UAH VEF VND ZAR XDR".Split(' ');
    internal static bool Valid(string code)=>Codes.Contains(code.ToUpperInvariant());
    internal static string Label(string code){
        foreach(var culture in CultureInfo.GetCultures(CultureTypes.SpecificCultures))try{var region=new RegionInfo(culture.Name);if(region.ISOCurrencySymbol==code)return code+" — "+region.CurrencyEnglishName;}catch(ArgumentException){}
        return code;
    }
}
public partial class MainWindow
{
    private bool fiatSavePending;
    private event Action<bool>? FiatSaveFinished;

    private void ShowFiatSettings()
    {
        var host=FormBody("Display currency","Choose one fiat currency for wallet totals and Send Crypto. Crypto balances remain in their original units.");
        var body=new StackPanel { Tag="form_body" };
        host.Children.Add(Card(body));
        var choice=new AccessibleComboBox{ItemsSource=FiatCurrencies.Codes.Select(c=>new {Code=c,Label=FiatCurrencies.Label(c)}).OrderBy(x=>x.Label),DisplayMemberPath="Label",SelectedValuePath="Code",SelectedValue=FluentTheme.FiatCurrency,IsTextSearchEnabled=true};
        Field(body,"Fiat currency",choice);
        body.Children.Add(T("USD is the default. Prices are indicative; missing prices remain unavailable.","Caption"));
        var save=Compact(new Button {Content="Save display currency"});
        save.SetResourceReference(StyleProperty,"Primary");
        var feedback=new ButtonFeedback(save,"Save display currency");
        bool savingHere=false;
        void UpdateButton()=>save.IsEnabled=!fiatSavePending&&choice.SelectedValue is string code&&code!=FluentTheme.FiatCurrency;
        void OnSaveFinished(bool success)
        {
            if(savingHere)return;
            choice.SelectedValue=FluentTheme.FiatCurrency;
            if(success)feedback.Show("Saved");
            else feedback.Reset();
            UpdateButton();
        }
        body.Loaded+=(_,_)=>FiatSaveFinished+=OnSaveFinished;
        body.Unloaded+=(_,_)=>FiatSaveFinished-=OnSaveFinished;
        choice.SelectionChanged+=(_,_)=>{if(!fiatSavePending)feedback.Reset();UpdateButton();};
        if(fiatSavePending)feedback.Set("Saving…");
        UpdateButton();
        save.Click+=async(_,_)=>await RunUiAction(async()=>
        {
            if(!save.IsEnabled||choice.SelectedValue is not string selected)return;
            if(core.RemoteRequired&&core.Remote==null)throw new IOException("Unlock the SFTP profile before saving settings.");
            var before=FluentTheme.FiatCurrency;
            var remote=core.Remote;
            long epoch=storageEpoch;
            bool success=false;
            savingHere=fiatSavePending=true;
            feedback.Set("Saving…");
            UpdateButton();
            try
            {
                FluentTheme.SetFiatCurrency(selected,remote==null);
                await SaveRemoteAppearance();
                if(storageEpoch!=epoch||sftpLocked||!ReferenceEquals(core.Remote,remote))return;
                ReformatHistory();
                UpdateWalletTotals();
                GuideComplete(14,"The display currency preference was saved.");
                success=true;
                feedback.Show("Saved");
            }
            catch
            {
                if(storageEpoch==epoch&&!sftpLocked&&ReferenceEquals(core.Remote,remote))FluentTheme.SetFiatCurrency(before,false);
                throw;
            }
            finally
            {
                fiatSavePending=false;
                FiatSaveFinished?.Invoke(success);
                savingHere=false;
                if(!success)feedback.Reset();
                UpdateButton();
            }
        });
        FinalActionRow(body,save);
    }
}
