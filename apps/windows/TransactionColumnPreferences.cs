using System.Text.Json;
namespace WalletVault;
internal static partial class FluentTheme
{
    internal static readonly string[] TransactionColumnIds=["wallet","label","currency","network","direction","amount_crypto","amount_fiat","status","time"];
    internal static WalletColumnPreference[] DefaultTransactionColumns()=>new[]{"time"}.Concat(TransactionColumnIds.Where(id=>id!="time")).Select(id=>new WalletColumnPreference(id,id is not ("time" or "direction" or "amount_fiat"))).ToArray();
    internal static WalletColumnPreference[] TransactionColumns {get;private set;}=DefaultTransactionColumns();
    internal static void SetTransactionColumns(IEnumerable<WalletColumnPreference> choices,bool persist=false)
    {
        var list=choices.Where(c=>c is not null&&TransactionColumnIds.Contains(c.Id)).DistinctBy(c=>c.Id).Take(9).ToList();
        foreach(string id in TransactionColumnIds)if(!list.Any(c=>c.Id==id))list.Add(new(id,true));
        if(!list.Any(c=>c.Visible))list[0]=list[0] with{Visible=true};
        TransactionColumns=list.ToArray();if(persist)Save();
    }
    internal static void ReadTransactionColumns(JsonElement root)
    {
        if(root.TryGetProperty("transaction_columns",out var value)&&value.ValueKind==JsonValueKind.Array) {
            try
            {
                var saved=JsonSerializer.Deserialize<WalletColumnPreference[]>(value)??[];
                var defaults=DefaultTransactionColumns();
                bool oldDefault=!root.TryGetProperty("table_layout_version",out _)&&
                    saved.SequenceEqual(defaults.Select(column=>column with{Visible=true}));
                SetTransactionColumns(oldDefault?defaults:saved);
            }
            catch(JsonException){SetTransactionColumns(DefaultTransactionColumns());}
        }
    }
}
