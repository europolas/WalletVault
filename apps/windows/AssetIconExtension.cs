using System.Windows.Markup;
namespace WalletVault;
/// <summary>Local vector artwork also available in the XAML visual designer.</summary>
public sealed class AssetIconExtension : MarkupExtension
{
    public AssetIconExtension()
    {
    }
    public AssetIconExtension(string symbol) => Symbol = symbol;
    public string Symbol { get; set; } = "ETH";
    public double Size { get; set; } = 24;
    public override object ProvideValue(IServiceProvider serviceProvider) => AssetIcons.Image(Symbol, Size).Source;
}

public sealed class SymbolIconExtension : MarkupExtension
{
    public SymbolIconExtension(string glyph) => Glyph = glyph;
    public string Glyph
    {
        get; set;
    }
    public double Size { get; set; } = 24;
    public override object ProvideValue(IServiceProvider serviceProvider) => AssetIcons.Symbol(Glyph, Size);
}
