using System.Numerics;
using System.Windows.Controls;
namespace WalletVault;
public partial class MainWindow
{
    private static string ScanPercent(long height,long chain,string caption="Scanning") => chain>0 ? $"{caption} {Math.Clamp((long)((decimal)Math.Max(0,height)*100/chain),0,99)}%" : caption+"…";
    private string PortfolioTotal(IEnumerable<System.Text.Json.Nodes.JsonObject> files)
    {
        BigInteger total = 0;string currency=FluentTheme.FiatCurrency; int known = 0, missing = 0;
        var seen = new HashSet<string>();
        var amounts = new Dictionary<string, (BigInteger Units, RecipientAsset Asset, PriceQuote Quote)>();
        foreach (var file in files.OrderByDescending(f => balanceTimes.GetValueOrDefault(Text(Header(f)["vault_id"]))))
        {
            var asset = AssetOf(file); string address = Text(Record(file)["address"]);
            if (asset.Network is "ethereum" or "base" or "arbitrum") address = address.ToLowerInvariant();
            if (!seen.Add(PriceQuotes.Key(asset) + ":" + address)) continue;
            string id = Text(Header(file)["vault_id"]);
            string amount = balances.GetValueOrDefault(id, "").Split(' ')[0];
            if (!balanceTimes.TryGetValue(id, out var time) || ExactUnits(amount, asset.Decimals) is not { } units) { missing++; continue; }
            if (units == 0) { known++; continue; }
            if (prices.LastKnown(asset) is not { } price || price.Price(currency)<=0) { missing++; continue; }
            known++; string key = PriceQuotes.Key(asset);
            amounts[key] = (units + (amounts.TryGetValue(key, out var previous) ? previous.Units : BigInteger.Zero), asset, price);
        }
        foreach (var value in amounts.Values)total+=PriceQuotes.ToCents(value.Units,value.Asset.Decimals,value.Quote.Price(currency));
        return known == 0 ? "Total —" : "Total " + PriceQuotes.Money(total, currency);
    }
    private string BalanceDisplay(System.Text.Json.Nodes.JsonObject file) {
        string id=Text(Header(file)["vault_id"]),value=balances.GetValueOrDefault(id,"—");

        if(value.StartsWith("Syncing node ")&&value.Split(' ').Last().Split('/') is [var nodeHeight,var nodeTarget]&&long.TryParse(nodeHeight,out var nh)&&long.TryParse(nodeTarget,out var nt))return ScanPercent(nh,nt,"Syncing node");
        if(value.StartsWith("Scanning ")||value.StartsWith("Syncing headers ")||value.StartsWith("Scan paused ")){
            string[] parts=value.Split(' ').Last().Split('/');if(parts.Length==2&&long.TryParse(parts[0],out var height)&&long.TryParse(parts[1],out var chain))return ScanPercent(height,chain,value.StartsWith("Scan paused")?"Scan paused":"Scanning");
        }
        return value;
    }
    private string FiatBalanceOf(System.Text.Json.Nodes.JsonObject file)
    {
        string id=Text(Header(file)["vault_id"]),balance=balances.GetValueOrDefault(id,"Not queried"),currency=FluentTheme.FiatCurrency;var asset=AssetOf(file);
        if(ExactUnits(balance.Split(' ')[0],asset.Decimals) is not {} units)return "—";
        if(units==0)return PriceQuotes.Money(System.Numerics.BigInteger.Zero,currency);
        var quote=prices.LastKnown(asset);if(quote==null||quote.Price(currency)<=0)return "—";
        return PriceQuotes.Money(PriceQuotes.ToCents(units,asset.Decimals,quote.Price(currency)),currency);

    }
    private void UpdateBalanceAppearance(WalletRow row,System.Text.Json.Nodes.JsonObject file){
        bool known=ExactUnits(balances.GetValueOrDefault(row.Id,"").Split(' ')[0],AssetOf(file).Decimals)!=null;
        bool old=known&&(!balanceTimes.TryGetValue(row.Id,out var time)||DateTimeOffset.UtcNow-time>BalanceAgeLimit);
        row.BalanceOpacity=old ? .72 : 1;row.FiatOpacity=(old||known&&prices.LastKnown(AssetOf(file)) is {Fresh:false}) ? .72 : 1;
        row.BalanceChecked=balanceTimes.TryGetValue(row.Id,out var checkedAt)?"Last checked: "+FluentTheme.FormatDateTime(checkedAt):"Balance has not been checked";
    }
    private void UpdateWalletTotals()
    {
        if (dashboard is not {} view) return;
        var scope=new List<System.Text.Json.Nodes.JsonObject>();
        foreach(var row in view.Records.Items.OfType<WalletRow>())if(records.TryGetValue(row.Id,out var file)){scope.Add(file);row.Balance=BalanceDisplay(file);row.FiatBalance=FiatBalanceOf(file);UpdateBalanceAppearance(row,file);}
        view.ScopeTotal.Text=PortfolioTotal(scope);
        view.ScopeTotal.ToolTip="Indicative "+FluentTheme.FiatCurrency+" value using the last successful balances and available rates, excluding fees. Duplicate addresses counted once. Unknown values are excluded; the total can be incomplete. Refresh to check current values.";
        UpdateFooterStates();
    }

    private long refreshTotalsAllowedAt;
    private void UpdateTotalsCooldown(WalletDashboard view){long remaining=refreshTotalsAllowedAt-Environment.TickCount64;view.RefreshTotals.IsEnabled=!busy&&remaining<=0;view.RefreshTotals.ToolTip=remaining>0?$"Refresh available in {(remaining+999)/1000} s":"Refresh public balances and totals";}
    private Task RefreshPortfolio(WalletDashboard view,bool continueMonero=false,Func<string,Task>? readForTest=null)
    {
        if(readForTest!=null&&!testing)throw new InvalidOperationException("Synthetic totals require test mode.");
        if(busy||Environment.TickCount64<refreshTotalsAllowedAt)return Task.CompletedTask;
        refreshTotalsAllowedAt=Environment.TickCount64+30000;UpdateTotalsCooldown(view);
        return Task.WhenAll(records.Keys.ToArray().Select(readForTest??RefreshKey));
    }
}
