using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
namespace WalletVault;
public partial class MainWindow
{
    private sealed class QuoteHandler : HttpMessageHandler
    {
        internal int Calls;internal bool Old;internal decimal SolPerUsd=.01m;
        internal readonly List<string> Queries=[];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token) {
            Calls++;Queries.Add(request.RequestUri!.AbsoluteUri);
            if(request.RequestUri.Host=="api.coingecko.com")return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
            var response=new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(new JsonObject{["data"]=new JsonObject{["currency"]="USD",["rates"]=new JsonObject{["SOL"]=SolPerUsd.ToString(System.Globalization.CultureInfo.InvariantCulture),["EUR"]="0.9",["GBP"]="0.8"}}}.ToJsonString(),Encoding.UTF8,"application/json")};
            response.Headers.Date=DateTimeOffset.UtcNow.AddMinutes(Old?-30:0);return Task.FromResult(response);
        }
    }
    private async Task CheckQuoteFailures0330()
    {
        string fiat=FluentTheme.FiatCurrency;
        try {
            FluentTheme.SetFiatCurrency("USD",false);
            var handler=new QuoteHandler();using var http=new HttpClient(handler);var service=new PriceQuotes(http);
            var sol=NativeAsset("solana");var trx=NativeAsset("tron");
            if(await service.Get(trx)!=null)throw new InvalidOperationException("An absent TRX fallback price was invented.");
            var q=await service.Get(sol);if(q?.Usd!=100m)throw new InvalidOperationException("Independent SOL fallback was blocked by TRX failure.");
            if(!handler.Queries.Any(p=>p.Contains("vs_currencies=usd,eur"))||handler.Queries.Any(p=>p.Contains("vs_currencies=usd,aed")))throw new InvalidOperationException("Price requests fetch unrelated fiat currencies.");
            handler.SolPerUsd=.02m;q=await service.Get(sol,force:true);if(q?.Usd!=50m)throw new InvalidOperationException("Force refresh retained the previous rate.");
            if(service.LastKnown(sol)?.Usd!=50m)throw new InvalidOperationException("Last known quote was lost.");
            FluentTheme.SetFiatCurrency("GBP",false);q=await service.Get(sol);if(q?.Price("GBP")!=40m)throw new InvalidOperationException("Selected GBP rate is incorrect.");
            for(int i=1;i<=50;i++){
                var cents=new System.Numerics.BigInteger(i);var units=PriceQuotes.FromFiat(cents,9,40m);
                if(PriceQuotes.ToCents(units,9,40m)!=cents)throw new InvalidOperationException("Fiat/SOL precision changed the requested amount.");
            }
            var counterfeit=new RecipientAsset("solana","SOL","11111111111111111111111111111111",9);
            if(await service.Get(counterfeit)!=null)throw new InvalidOperationException("An unknown token inherited the native symbol quote.");
            handler.Old=true;using var other=new HttpClient(handler,false);var stale=new PriceQuotes(other);
            if(await stale.Get(sol)!=null)throw new InvalidOperationException("An old fallback response was accepted as a fresh signing quote.");
        }finally{FluentTheme.SetFiatCurrency(fiat,false);}
    }
}
