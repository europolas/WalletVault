using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Numerics;
using System.Text.Json.Nodes;
namespace WalletVault;

internal sealed record PriceQuote(decimal Usd, decimal Eur, DateTimeOffset UpdatedAt, long ReceivedAt)
{
    internal bool Fresh => Stopwatch.GetElapsedTime(ReceivedAt) < TimeSpan.FromMinutes(5) && DateTimeOffset.UtcNow-UpdatedAt<TimeSpan.FromMinutes(5) && UpdatedAt-DateTimeOffset.UtcNow<TimeSpan.FromMinutes(2);
    internal string Source {get;init;}="CoinGecko";
    internal IReadOnlyDictionary<string,decimal> Rates {get;init;}=new Dictionary<string,decimal>();
    internal decimal Price(string currency) => currency.ToUpperInvariant() switch {"EUR"=>Eur,"USD"=>Usd,_=>Rates.GetValueOrDefault(currency.ToUpperInvariant())};
}
internal sealed partial class PriceQuotes
{
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(10) };
    private readonly HttpClient http;
    internal PriceQuotes(HttpClient? client=null) {http=client??Http;}
    private readonly ConcurrentDictionary<string, PriceQuote> cache = new();
    private readonly SemaphoreSlim fetch = new(1, 1);
    private readonly ConcurrentDictionary<string,long> failedAt = new();
    internal static string Key(RecipientAsset a) => a.Network + ":" + (a.Contract == null ? a.Symbol : a.Network is "ethereum" or "base" or "arbitrum" ? a.Contract.ToLowerInvariant() : a.Contract);
    internal PriceQuote? Cached(RecipientAsset asset) => cache.TryGetValue(Key(asset), out var q) && q.Fresh ? q : null;
    internal PriceQuote? LastKnown(RecipientAsset asset) => cache.GetValueOrDefault(Key(asset));
    internal void SeedForUiChecks(RecipientAsset asset, decimal usd, decimal eur, IReadOnlyDictionary<string,decimal>? rates=null) => cache[Key(asset)] = new(usd, eur, DateTimeOffset.UtcNow, Stopwatch.GetTimestamp()){Rates=rates??new Dictionary<string,decimal>()};
    private static string? Coin(RecipientAsset a) => a.Contract != null ? TokenAssets.Coin(a) : (a.Network, a.Symbol) switch { ("bitcoin","BTC") => "bitcoin", ("ethereum" or "base" or "arbitrum","ETH") => "ethereum", ("solana","SOL") => "solana", ("tron","TRX") => "tron", ("monero","XMR") => "monero", _ => null };
    internal async Task<PriceQuote?> Get(RecipientAsset asset, CancellationToken token = default, bool force = false)
    {
        if (!force && Cached(asset) is { } hit && hit.Price(FluentTheme.FiatCurrency)>0) return hit;
        string failureKey=Key(asset)+":"+FluentTheme.FiatCurrency;
        if (!force && failedAt.TryGetValue(failureKey,out var failed) && Stopwatch.GetElapsedTime(failed)<TimeSpan.FromSeconds(15)) return null;
        await fetch.WaitAsync(token);
        try
        {
            if (!force && Cached(asset) is { } ready && ready.Price(FluentTheme.FiatCurrency)>0) return ready;
            string? coin = Coin(asset);
            string? platform = asset.Network switch { "ethereum" => "ethereum", "base" => "base", "arbitrum" => "arbitrum-one", "solana" => "solana", "tron" => "tron", _ => null };
            if (coin == null && (platform == null || asset.Contract == null)) return null;
            string path = coin != null ? "simple/price?ids=bitcoin,ethereum,solana,tron,monero,usd-coin,tether" : "simple/token_price/" + platform + "?contract_addresses=" + Uri.EscapeDataString(asset.Contract!);
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.coingecko.com/api/v3/" + path + "&vs_currencies=" + string.Join(",",new[]{"USD","EUR",FluentTheme.FiatCurrency}.Distinct().Select(c=>c.ToLowerInvariant())) + "&include_last_updated_at=true");
            request.Headers.UserAgent.ParseAdd("WalletVault/0.3.42");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            var json = await JsonNode.ParseAsync(stream, cancellationToken: token);
            var reference = response.Headers.Date ?? DateTimeOffset.UtcNow;
            PriceQuote? Parse(JsonNode? value)
            {
                if (value?["usd"]?.GetValue<decimal>() is not { } usd || value["eur"]?.GetValue<decimal>() is not { } eur || usd <= 0 || eur <= 0 || value["last_updated_at"]?.GetValue<long>() is not { } stamp) return null;
                var updated = DateTimeOffset.FromUnixTimeSeconds(stamp);
                if (reference - updated > TimeSpan.FromMinutes(10) || updated - reference > TimeSpan.FromMinutes(5)) return null;
                return new PriceQuote(usd, eur, updated, Stopwatch.GetTimestamp()){Rates=FiatCurrencies.Codes.Where(code=>value[code.ToLowerInvariant()] is JsonValue v&&v.TryGetValue<decimal>(out var price)&&price>0).ToDictionary(code=>code,code=>value[code.ToLowerInvariant()]!.GetValue<decimal>())};
            }
            if (coin != null)
            {
                foreach (var a in new[] { new RecipientAsset("bitcoin","BTC",null,8), new("ethereum","ETH",null,18), new("base","ETH",null,18), new("arbitrum","ETH",null,18), new("solana","SOL",null,9), new("tron","TRX",null,6), new("monero","XMR",null,12) }.Concat(TokenAssets.Tokens.Select(t=>new RecipientAsset(t.Network,t.Symbol,t.Contract,t.Decimals))))
                    if (Parse(json?[Coin(a)!]) is { } q) cache[Key(a)] = q;
            }
            else if (json is JsonObject entries)
            {
                var match = entries.FirstOrDefault(p => string.Equals(p.Key, asset.Contract, asset.Network is "ethereum" or "base" or "arbitrum" ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
                if (Parse(match.Value) is { } q) cache[Key(asset)] = q;
            }
            if(Cached(asset) is {} found && found.Price(FluentTheme.FiatCurrency)>0) return found;
            return await Fallback(asset,token);
        }
        catch (Exception e) when (e is System.IO.IOException or HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or InvalidOperationException or FormatException or ArgumentOutOfRangeException)
        {
            if (token.IsCancellationRequested) throw new OperationCanceledException(token);
            var alternative=await Fallback(asset,token);
            if(alternative==null)failedAt[failureKey]=Stopwatch.GetTimestamp();
            return alternative;
        }
        finally { fetch.Release(); }
    }
    // Only known native assets / registry-verified token contracts may use a
    // symbol feed. Arbitrary contracts must never inherit a familiar ticker's price.
    private async Task<PriceQuote?> Fallback(RecipientAsset asset,CancellationToken token)
    {
        if(Coin(asset)==null)return null;
        try {
            using var request=new HttpRequestMessage(HttpMethod.Get,"https://api.coinbase.com/v2/exchange-rates?currency=USD");
            request.Headers.UserAgent.ParseAdd("WalletVault/0.3.42");
            using var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,token);response.EnsureSuccessStatusCode();
            var date=response.Headers.Date;
            if(date==null||DateTimeOffset.UtcNow-date>TimeSpan.FromMinutes(5)||date-DateTimeOffset.UtcNow>TimeSpan.FromMinutes(2)||response.Headers.Age>TimeSpan.FromMinutes(2))return null;
            if(response.Content.Headers.ContentLength>262144)return null;
            await using var stream=await response.Content.ReadAsStreamAsync(token);
            var json=await JsonNode.ParseAsync(stream,cancellationToken:token);
            if(json?["data"]?["currency"]?.GetValue<string>()!="USD"||json["data"]?["rates"] is not JsonObject raw)return null;
            decimal Rate(string code)=>decimal.TryParse(raw[code]?.GetValue<string>(),NumberStyles.Float,CultureInfo.InvariantCulture,out var rate)&&rate>0?rate:0;
            decimal inverse=Rate(asset.Symbol);if(inverse<=0)return null;
            decimal usd=1/inverse,eur=usd*Rate("EUR");if(eur<=0)return null;
            var quote=new PriceQuote(usd,eur,date.Value,Stopwatch.GetTimestamp()){Source="Coinbase · response as of",Rates=FiatCurrencies.Codes.Where(c=>Rate(c)>0).ToDictionary(c=>c,c=>usd*Rate(c))};
            if(quote.Price(FluentTheme.FiatCurrency)<=0)return null;
            cache[Key(asset)]=quote;return quote;
        } catch(Exception e) when(e is HttpRequestException or TaskCanceledException or System.IO.IOException or System.Text.Json.JsonException or InvalidOperationException or FormatException or OverflowException) {
            if(token.IsCancellationRequested)throw new OperationCanceledException(token);return null;
        }
    }
    internal static (BigInteger Numerator, BigInteger Denominator) Fraction(decimal price)
    {
        int[] bits = decimal.GetBits(price);
        return ((BigInteger)(uint)bits[0] | (BigInteger)(uint)bits[1] << 32 | (BigInteger)(uint)bits[2] << 64, BigInteger.Pow(10, (bits[3] >> 16) & 255));
    }
    internal static BigInteger FromFiat(BigInteger cents, int decimals, decimal price)
    {
        var (n,d) = Fraction(price); return cents * BigInteger.Pow(10, decimals) * d / (100 * n);
    }
    internal static BigInteger ToCents(BigInteger units, int decimals, decimal price)
    {
        var (n,d) = Fraction(price); var divisor = BigInteger.Pow(10, decimals) * d; return (units * n * 100 + divisor / 2) / divisor;
    }
    internal static string Money(BigInteger cents, string currency)
    {
        var digits = BigInteger.Abs(cents).ToString(CultureInfo.InvariantCulture).PadLeft(3, '0');
        return (cents.Sign<0 ? "−" : "") + (currency == "EUR" ? "€" : currency=="USD" ? "$" : currency+" ") + digits[..^2] + "." + digits[^2..];
    }
}
