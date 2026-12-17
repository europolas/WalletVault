using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;

namespace WalletVault;
public partial class MainWindow
{
    private sealed class ChartFixture(long time) : HttpMessageHandler
    {
        internal int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            if (!request.RequestUri!.AbsolutePath.EndsWith("/tron/market_chart/range"))
                throw new InvalidOperationException("Unexpected quote request.");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content=new StringContent(new JsonObject{["prices"]=new JsonArray(
                    new JsonArray((time-60)*1000,0.25m),new JsonArray((time+60)*1000,9m))}.ToJsonString())
            });
        }
    }

    private async Task CheckTransferValues()
    {
        // The initial status operation pauses public reads. Resume just as ShowHistory does.
        bool wasPaused=historyPaused;
        historyPaused=false;
        var asset = NativeAsset("tron");
        string id=new string('a',64);
        const string address="synthetic-address", amount="95.764726";
        long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var directory=Directory.CreateTempSubdirectory("walletvault-quote-");
        try
        {
            prices.SeedForUiChecks(asset,.25m,.2m);
            foreach(string direction in new[]{"Received","Sent"})
            {
                var value=TransferValue(asset,address,id,direction,amount,now,true);
                string key=TransactionValues.Key(asset,address,id,direction,amount);
                if(TransactionFiat.Cents(value,"USD")!=2394 ||
                   TransactionFiat.Cents(ValuesForProfile().Find(key,"EUR"),"EUR")!=1915)
                    throw new InvalidOperationException($"Missing first-observation value for {direction}.");
            }
            var store=ValuesForProfile();
            await store.Save(directory.FullName,null);
            transferValues=TransactionValues.Load(directory.FullName,null);
            prices.SeedForUiChecks(asset,1m,2m);
            if(TransactionFiat.Cents(TransferValue(asset,address,id,"Received",amount,now,true),"USD")!=2394 ||
               TransactionFiat.Cents(transferValues.Find(TransactionValues.Key(asset,address,id,"Sent",amount),"EUR"),"EUR")!=1915 ||
               TransferValue(asset,address,"other","Sent",amount,now-7200,true)!=null ||
               TransferValue(asset,address,"other","Received",amount,now,false)!=null)
                throw new InvalidOperationException("A past, unrelated or pending transaction was repriced.");
            long historic=now-172800;
            var fixture=new ChartFixture(historic);
            using var client=new HttpClient(fixture);
            var service=new PriceQuotes(client);
            if(await service.Historical(asset,historic,"USD",CancellationToken.None) is not {} point ||
               point.Time!=historic-60 || point.Rate!=.25m ||
               await service.Historical(asset,historic,"USD",CancellationToken.None)!=point || fixture.Calls!=1)
                throw new InvalidOperationException("Historical chart time or deduplication failed.");
        }
        finally { historyPaused=wasPaused; transferValues=null; directory.Delete(true); }
    }
}
