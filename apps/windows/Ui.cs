using System.Globalization;
using System.Resources;
using System.Windows.Markup;
namespace WalletVault;

internal static class Ui
{
    private static readonly ResourceManager Resources = new("WalletVault.UiStrings", typeof(Ui).Assembly);
    internal static string Get(string key) => Resources.GetString(key, CultureInfo.CurrentUICulture) ?? throw new MissingManifestResourceException(key);
    internal static string F(string key, params object?[] args) => string.Format(CultureInfo.CurrentCulture, Get(key), args);
}

[MarkupExtensionReturnType(typeof(string))]
public sealed class TrExtension(string key) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) => Ui.Get(key);
}
