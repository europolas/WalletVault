using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
namespace WalletVault;
public partial class MainWindow
{
    private void CheckPortfolioAndToolbar(Action<string> save)
    {
        var source = records.First(kv => Network(kv.Value) == "solana");
        string id = Guid.NewGuid().ToString(); var duplicate = (JsonObject)source.Value.DeepClone(); Header(duplicate)["vault_id"] = id;
        var oldBalances = balances.ToArray(); var oldTimes = balanceTimes.ToArray();
        string? oldWallet = walletId, oldNetwork = walletNetwork;
        records[id] = duplicate;
        try
        {
            balances.Clear(); balanceTimes.Clear();
            prices.SeedForUiChecks(NativeAsset("solana"), 100m, 90m);
            balances[source.Key] = balances[id] = "1 SOL"; balanceTimes[source.Key] = balanceTimes[id] = DateTimeOffset.UtcNow;
            if (PortfolioTotal(new[] { source.Value, duplicate }) != "Total $100.00") throw new InvalidOperationException("Duplicate address was counted twice in portfolio total.");
            if (!PortfolioTotal(records.Values).StartsWith("Total $100.00")) throw new InvalidOperationException("Unknown balances must produce a partial total.");
            balances[id] = "Unavailable"; balanceTimes.Remove(id);
            if (!PortfolioTotal(new[] { duplicate }).Contains("—")) throw new InvalidOperationException("Failed balance became zero.");
            walletId = null; walletNetwork = null; ShowWallets(); UpdateLayout();
            dashboard!.WalletSelector.SelectedValue=WalletIdOf(source.Value);UpdateLayout();
            if(recordList!.Items.Count!=records.Values.Count(f=>WalletIdOf(f)==WalletIdOf(source.Value)) || !recordList.Items.Cast<WalletRow>().Any(r=>r.Id==id))throw new InvalidOperationException("Wallet selector did not show all its keys.");
            if(dashboard.ScopeTotal.Text!="Total $100.00"&&dashboard.ScopeTotal.Text!="Total $100.00")throw new InvalidOperationException("Selected scope total missing.");
            save("ui-wpf-wallet-grouped-totals.png");
        }
        finally
        {
            records.Remove(id); balances.Clear(); balanceTimes.Clear(); foreach (var kv in oldBalances) balances[kv.Key] = kv.Value; foreach (var kv in oldTimes) balanceTimes[kv.Key] = kv.Value;
            walletId = oldWallet; walletNetwork = oldNetwork; ShowWallets(); UpdateLayout();
        }
    }
}
