using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
namespace WalletVault;
internal sealed record WalletColumnPreference([property:JsonPropertyName("id")]string Id,[property:JsonPropertyName("visible")]bool Visible);
internal static partial class FluentTheme
{
    internal static readonly string[] WalletColumnIds=["label","currency","network","address","balance_crypto","balance_fiat"];
    internal static WalletColumnPreference[] DefaultWalletColumns()=>WalletColumnIds.Select(id=>new WalletColumnPreference(id,id is not ("label" or "balance_fiat"))).ToArray();
    internal static WalletColumnPreference[] WalletColumns {get;private set;}=DefaultWalletColumns();
    internal static void SetWalletColumns(IEnumerable<WalletColumnPreference> choices,bool persist=false)
    {
        var list=choices.Where(c=>c is not null&&WalletColumnIds.Contains(c.Id)).DistinctBy(c=>c.Id).Take(6).ToList();
        foreach(string id in WalletColumnIds)if(!list.Any(c=>c.Id==id))list.Add(new(id,id is not ("label" or "balance_fiat")));
        if(!list.Any(c=>c.Visible))list[0]=list[0] with{Visible=true};
        WalletColumns=list.ToArray();if(persist)Save();
    }
    internal static void ReadWalletColumns(JsonElement root)
    {
        if(root.TryGetProperty("wallet_columns",out var value)&&value.ValueKind==JsonValueKind.Array)
        {
            try
            {
                var saved=JsonSerializer.Deserialize<WalletColumnPreference[]>(value)??[];
                bool oldDefault=!root.TryGetProperty("table_layout_version",out _)&&
                    saved.SequenceEqual(WalletColumnIds.Select(id=>new WalletColumnPreference(id,id!="balance_fiat")));
                SetWalletColumns(oldDefault?DefaultWalletColumns():saved);
            }catch(JsonException){SetWalletColumns(DefaultWalletColumns());}
        }
    }
}
public partial class MainWindow
{
    private static DataGridColumn WalletColumn(WalletDashboard view,string id)=>view.Records.Columns[Array.IndexOf(FluentTheme.WalletColumnIds,id)];
    private void ConfigureWalletColumns(WalletDashboard view)
    {
        var choices=FluentTheme.WalletColumns;
        view.Records.Columns.Last().DisplayIndex=6;

        for(int i=0;i<choices.Length;i++)
        {
            var choice=choices[i];var column=WalletColumn(view,choice.Id);
            column.MinWidth=0;
            column.Visibility=choice.Visible?Visibility.Visible:Visibility.Collapsed;column.DisplayIndex=i;
            var style=new Style(typeof(DataGridColumnHeader),(Style)view.FindResource("RecordColumnHeader"));
            if(choice.Id.StartsWith("balance_"))style.Setters.Add(new Setter(ToolTipProperty,choice.Id=="balance_fiat"?"Balance in "+FluentTheme.FiatCurrency:"Balance in cryptocurrency units"));
            column.HeaderStyle=style;
        }
    }
    private void ShowWalletColumns(WalletDashboard view,Action fit)
    {
        ShowColumnSettingsMenu(view.ColumnSettings,()=>FluentTheme.WalletColumns,id=>(string)WalletColumn(view,id).Header,
            next=>RunUiAction(async()=>{
                var remote=core.Remote;if(core.RemoteRequired&&remote==null)throw new IOException("Unlock the SFTP profile before saving columns.");
                FluentTheme.SetWalletColumns(next,remote==null);ConfigureWalletColumns(view);fit();
                if(remote!=null)await remote.WriteDesktopAsync("desktop/appearance.json",AppearanceSnapshot());GuideFact("wallet-columns");
            }),PlacementMode.Top,alignRight:true);
    }
}
