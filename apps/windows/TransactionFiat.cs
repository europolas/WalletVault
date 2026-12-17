using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;
namespace WalletVault;
internal static class TransactionFiat
{
    internal static Dictionary<string,object?>? Capture(PriceQuote? quote,string amount,RecipientAsset asset)
    {
        if(quote is not {Fresh:true}||MainWindow.ExactUnits(amount,asset.Decimals) is not {} units)return null;
        var values=new Dictionary<string,string>();
        foreach(string code in FiatCurrencies.Codes)if(quote.Price(code)>0)
            values[code]=PriceQuotes.ToCents(units,asset.Decimals,quote.Price(code)).ToString(CultureInfo.InvariantCulture);
        return values.Count==0?null:new(){["values"]=values,["quoted_unix"]=quote.UpdatedAt.ToUnixTimeSeconds(),["source"]=quote.Source};
    }
    internal static BigInteger? Cents(JsonObject? snapshot,string currency)
    {
        string? raw=snapshot?["values"]?[currency]?.GetValue<string>();
        return raw is {Length:>0 and <=80} && raw.All(char.IsAsciiDigit) && BigInteger.TryParse(raw,NumberStyles.None,CultureInfo.InvariantCulture,out var value)?value:null;
    }
    internal static string Description(JsonObject? snapshot,string currency)
    {
        if(Cents(snapshot,currency)==null)return "No recorded "+currency+" value for this transfer. Today's price is not used for past payments.";
        long time=snapshot?["quoted_unix"]?.GetValue<long>()??0;
        return (snapshot?["at_transfer"]?.GetValue<bool>()==true ? "Indicative value at transfer · " : "Indicative value recorded at submission · ")+(snapshot?["source"]?.GetValue<string>()??"")+
            (time>0?" · quote "+FluentTheme.FormatTimestamp(time):"")+". Not repriced on refresh.";
    }
}
public partial class MainWindow
{
    private async Task<Dictionary<string,object?>?> CaptureSubmissionFiat(RecipientAsset asset,string amount)
    {
        PriceQuote? quote=prices.Cached(asset);
        if((quote==null||quote.Price(FluentTheme.FiatCurrency)<=0)&&!testing) {
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try{quote=await prices.Get(asset,timeout.Token);}
            catch(OperationCanceledException){} // Fiat metadata must not prevent crypto submission.
        }
        return TransactionFiat.Capture(quote,amount,asset);
    }
}
