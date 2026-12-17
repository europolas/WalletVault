using System.Globalization;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WalletVault;

// One immutable minor-unit amount for each transfer and display currency.
// Use a non-JSON extension: the core enumerates transactions/*.json as signed submissions.
internal sealed class TransactionValues
{
    internal const string FileName = "transactions/fiat.snapshots";
    private const int Limit = 4 * 1024 * 1024;
    private readonly Dictionary<string, Value> saved = new();
    private sealed record Value(string Cents, long Time, string Source);
    private int written;
    internal bool Dirty => saved.Count != written;

    internal static string Key(RecipientAsset asset, string address, string id, string direction, string amount)
    {
        if (asset.Network is "ethereum" or "base" or "arbitrum") address = address.ToLowerInvariant();
        if (asset.Network != "solana") id = id.ToLowerInvariant();
        string material = string.Join('|', PriceQuotes.Key(asset), address, id, direction,
            MainWindow.ExactUnits(amount, asset.Decimals)?.ToString(CultureInfo.InvariantCulture));
        return Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(material)));
    }

    internal JsonObject? Find(string key, string currency)
    {
        if (!saved.TryGetValue(key + currency, out var value)) return null;
        return new JsonObject { ["values"] = new JsonObject { [currency] = value.Cents },
            ["quoted_unix"] = value.Time, ["source"] = value.Source, ["at_transfer"] = true };
    }

    internal bool Remember(string key, string currency, RecipientAsset asset, string amount, long time, decimal rate, string source)
    {
        if (time <= 0 || rate <= 0 || MainWindow.ExactUnits(amount, asset.Decimals) is not {} units || units <= 0) return false;
        string cents = PriceQuotes.ToCents(units, asset.Decimals, rate).ToString(CultureInfo.InvariantCulture);
        if (cents.Length > 80 || !saved.TryAdd(key + currency, new(cents, time, source))) return false;
        return true;
    }

    internal static TransactionValues Load(string root, SftpProfileSession? remote)
    {
        var store = new TransactionValues();
        byte[]? data;
        if (remote != null) data = remote.ReadDesktop(FileName);
        else
        {
            string path = Path.Combine(root, FileName);
            LocalProfileLocationStore.RejectLinkedAncestors(Path.GetDirectoryName(path)!);
            if (!File.Exists(path)) return store;
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 || new FileInfo(path).Length > Limit)
                throw new InvalidDataException();
            data = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
        }
        if (data == null) return store;
        if (data.Length > Limit) throw new InvalidDataException();
        foreach (var (key, value) in JsonSerializer.Deserialize<Dictionary<string, Value>>(data) ?? throw new InvalidDataException())
        {
            if (key.Length != 67 || !FiatCurrencies.Valid(key[64..]) || value is not { Time: > 0, Cents.Length: > 0 and <= 80, Source.Length: > 0 and <= 96 }
                || !value.Cents.All(char.IsAsciiDigit) || value.Source.Any(char.IsControl)) throw new InvalidDataException();
            store.saved.Add(key, value);
        }
        store.written=store.saved.Count;
        return store;
    }

    internal async Task Save(string root, SftpProfileSession? remote)
    {
        if (!Dirty) return;
        int count = saved.Count;
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(saved);
        if (data.Length > Limit - 1024) throw new InvalidDataException();
        if (remote != null) await remote.WriteDesktopAsync(FileName, data);
        else
        {
            string path = Path.Combine(root, FileName);
            LocalProfileLocationStore.RejectLinkedAncestors(Path.GetDirectoryName(path)!);
            RemoteProfileCrypto.AtomicLocal(path, ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser), false);
        }
        written = count;
    }
}

internal sealed partial class PriceQuotes
{
    private readonly SemaphoreSlim historicalGate = new(1,1);
    private readonly Dictionary<string, (long Checked, (long Time,decimal Rate)[] Points)> charts = new();
    private long historicalRetry;

    // Request a public UTC bucket, never the wallet, txid, amount or exact transaction timestamp.
    internal async Task<(long Time, decimal Rate)?> Historical(RecipientAsset asset, long time, string currency, CancellationToken token)
    {
        if (Coin(asset) is not {} coin || !FiatCurrencies.Valid(currency) || time <= 0) return null;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (time > now) return null;
        long day = time / 86400 * 86400;
        string path = FormattableString.Invariant($"coins/{coin}/market_chart/range?vs_currency={currency.ToLowerInvariant()}&from={day-3600}&to={Math.Min(now,day+86400)}");
        string key = coin + currency + day;
        await historicalGate.WaitAsync(token);
        try
        {
            if (!charts.TryGetValue(key, out var chart) || (day+86400 > chart.Checked && now-chart.Checked >= 300))
            {
                if (Environment.TickCount64 < historicalRetry) return null;
                using var request = new HttpRequestMessage(HttpMethod.Get,"https://api.coingecko.com/api/v3/"+path);
                request.Headers.UserAgent.ParseAdd("WalletVault/0.4.32");
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                historicalRetry = Environment.TickCount64 + (response.IsSuccessStatusCode ? 0 : 60000);
                response.EnsureSuccessStatusCode();
                await response.Content.LoadIntoBufferAsync(512 * 1024, token);
                using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
                var points = new List<(long Time,decimal Rate)>();
                if (!json.RootElement.TryGetProperty("prices", out var prices) || prices.GetArrayLength()>2000) return null;
                foreach (var point in prices.EnumerateArray())
                    if (point.GetArrayLength() >= 2 && point[0].TryGetInt64(out long stamp) &&
                        point[1].TryGetDecimal(out decimal price) && price>0) points.Add((stamp/1000, price));
                if (charts.Count>=64) charts.Remove(charts.Keys.First());
                charts[key] = chart = (now, points.ToArray());
            }
            var last = chart.Points.Where(p=>p.Time<=time && p.Time>=time-3600).OrderByDescending(p=>p.Time).FirstOrDefault();
            return last.Rate>0 ? last : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or InvalidOperationException or TaskCanceledException)
        {
            token.ThrowIfCancellationRequested();
            historicalRetry = Environment.TickCount64+60000;
            return null;
        }
        finally { historicalGate.Release(); }
    }
}

public partial class MainWindow
{
    private TransactionValues? transferValues;
    private (string Root, long Epoch) transferValuesScope;
    private readonly SemaphoreSlim valueWrites = new(1,1);
    private readonly HashSet<string> valueRequests = [];
    private CancellationTokenSource valueReads = new();

    private void CancelValueReads()
    {
        valueReads.Cancel();
        valueReads.Dispose();
        valueReads = new();
    }

    private TransactionValues ValuesForProfile()
    {
        var scope = (GuideScope,storageEpoch);
        if (transferValues == null || scope != transferValuesScope)
        {
            if (core.RemoteRequired && core.Remote == null) throw new InvalidOperationException();
            transferValues = testing ? new() : TransactionValues.Load(CoreClient.DataRoot, core.Remote);
            transferValuesScope = scope;
        }
        return transferValues;
    }

    private JsonObject? TransferValue(RecipientAsset asset, string address, string txid, string direction,
        string amount, long time, bool confirmed)
    {
        if (direction is not ("Received" or "Sent") || time <= 0 || time > DateTimeOffset.UtcNow.ToUnixTimeSeconds()+120 ||
            ExactUnits(amount, asset.Decimals) is not {} units || units <= 0 || ActivityLocked) return null;
        try
        {
            var store=ValuesForProfile();
            string key=TransactionValues.Key(asset,address,txid,direction,amount);
            string currency=FluentTheme.FiatCurrency;
            var found=store.Find(key,currency);
            if (!confirmed || historyPaused || !CanReadBackgroundHistory()) return found;
            if (found != null)
            {
                if (store.Dirty && !testing) _ = FlushTransferValues(store);
                return found;
            }
            var request = GuideScope + "|" + storageEpoch + "|" + key + currency;
            if (valueRequests.Add(request))
                _ = CaptureTransferValue(request, store, key, asset, amount, time, currency, valueReads.Token);
            return store.Find(key,currency);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
    }

    // A canceled lookup or a failed profile write must not discard a captured
    // price. Retry dirty snapshots on the next read, without requesting a new price.
    private async Task FlushTransferValues(TransactionValues store)
    {
        if (!await valueWrites.WaitAsync(0)) return;
        try
        {
            while (store.Dirty && ReferenceEquals(store,transferValues) &&
                transferValuesScope == (GuideScope,storageEpoch) && !ActivityLocked &&
                !storageBusy && !sftpLocked && (!core.RemoteRequired || core.Remote != null))
            {
                await store.Save(CoreClient.DataRoot,core.Remote);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { /* Dirty remains set for retry. */ }
        finally { valueWrites.Release(); }
    }

    private async Task CaptureTransferValue(string request, TransactionValues store, string key, RecipientAsset asset,
        string amount, long time, string currency, CancellationToken token)
    {
        var remote = core.Remote;
        string root = CoreClient.DataRoot;
        long epoch = storageEpoch;
        bool Current() => !token.IsCancellationRequested && epoch == storageEpoch && ReferenceEquals(remote,core.Remote) &&
            root == CoreClient.DataRoot && ReferenceEquals(store,transferValues) && CanReadBackgroundHistory();
        try
        {
            PriceQuote? quote=null;
            long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (time >= now-300)
            {
                quote = prices.Cached(asset);
                if (!testing && (quote == null || quote.Price(currency) <= 0))
                    quote = await prices.Get(asset,token);
                if (!Current()) return;
            }
            if (quote is {Fresh:true} && quote.Price(currency)>0 && quote.UpdatedAt.ToUnixTimeSeconds()-time is >= -300 and <= 120)
            {
                foreach (string code in FiatCurrencies.Codes)
                    if (quote.Price(code)>0)
                        store.Remember(key,code,asset,amount,quote.UpdatedAt.ToUnixTimeSeconds(),quote.Price(code),quote.Source);
            }
            else if (!testing)
            {
                using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(30));
                var point = await prices.Historical(asset,time,currency,deadline.Token);
                if (!Current() || point == null) return;
                store.Remember(key,currency,asset,amount,point.Value.Time,point.Value.Rate,"CoinGecko · historical");
            }
            if (!store.Dirty) return;
            // Group a burst of rows from one page into one atomic profile commit.
            await Task.Yield();
            if (!testing && epoch == storageEpoch && ReferenceEquals(remote,core.Remote) && root == CoreClient.DataRoot)
                await FlushTransferValues(store);
            if (!Current() || historyRows == null || currency!=FluentTheme.FiatCurrency) return;
            foreach (var row in historyRows.Where(r=>r.FiatCents==null && r.Amount==amount && r.Currency==asset.Symbol).ToArray())
            {
                if (!records.TryGetValue(row.VaultId,out var file) || !asset.Matches(AssetOf(file)) ||
                    TransactionValues.Key(asset,row.Address,row.Txid,row.Direction,row.Amount)!=key) continue;
                var snapshot=store.Find(key,currency);
                if (TransactionFiat.Cents(snapshot,currency) is not {} cents) continue;
                var updated=row with {Snapshot=snapshot, FiatCents=cents, Fiat=PriceQuotes.Money(cents,currency),
                    FiatInfo=TransactionFiat.Description(snapshot,currency)};
                bool selected=transactionView is {} current && ReferenceEquals(current.Rows.SelectedItem,row) && current.Details.IsVisible;
                historyRows[historyRows.IndexOf(row)]=updated;
                refreshHistorySummary?.Invoke();
                if (selected && transactionView is {} view) { view.Rows.SelectedItem=updated; view.SetInspector(true); }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException) { /* Price metadata must never block history or signing. */ }
        finally { valueRequests.Remove(request); }
    }

    private void ObserveTransferValues(JsonObject file, JsonObject result)
    {
        if (result["entries"] is not JsonArray entries) return;
        var asset = AssetOf(file);
        string address = Text(Record(file)["address"]);
        foreach (var entry in entries.OfType<JsonObject>())
        {
            if (entry["time"] is not JsonValue stamp || !stamp.TryGetValue<long>(out var time) ||
                time < DateTimeOffset.UtcNow.ToUnixTimeSeconds()-300 ||
                StarterGuideContent.ConfirmedTransfer(result,entry,asset.Network,address,asset.Symbol,asset.Decimals)==null) continue;
            TransferValue(asset,address,Text(entry["txid"]),Text(entry["direction"]),Text(entry["amount"]),time,true);
        }
    }
}
