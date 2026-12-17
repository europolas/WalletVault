using System.Text.Json.Serialization;
using System.Windows.Media;
namespace WalletVault;
internal sealed record RecipientAsset(string Network, string Symbol, string? Contract, int Decimals)
{
    internal bool Matches(RecipientAsset other) => Network == other.Network && Symbol == other.Symbol && Decimals == other.Decimals && string.Equals(Contract, other.Contract, Network is "ethereum" or "base" or "arbitrum" ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
internal sealed record SavedRecipient(Guid Id, string Name, RecipientAsset Asset, string Address)
{
    [JsonIgnore] public string Symbol => Asset.Symbol;
    [JsonIgnore] public string NetworkLabel => Asset.Network switch { "bitcoin" => "Bitcoin", "ethereum" => "Ethereum", "solana" => "Solana", "monero" => "Monero", "tron" => "Tron", "base" => "Base", "arbitrum" => "Arbitrum", _ => Asset.Network };
    [JsonIgnore] public string ShortAddress => Address.Length > 18 ? Address[..6] + "..." + Address[^5..] : Address;
    [JsonIgnore] public string PickerCaption => NetworkLabel + " · " + ShortAddress;
    [JsonIgnore] public ImageSource Icon => AssetIcons.Image(Asset.Symbol, 24).Source;
    [JsonIgnore] public string SpokenAddress => Address.Length > 6 ? "Address ending " + Address[^6..] : "Address";
    [JsonIgnore] public string AccessibleName => $"{Name} · {NetworkLabel} · {SpokenAddress}";
    [JsonIgnore] public string DetailsActionName => "Toggle details for " + AccessibleName;

    // WPF can stringify the data item when a virtualized row or cell has no visual peer.
    public override string ToString() => AccessibleName;
}
internal sealed record RecipientBook(uint Version, ulong Revision, SavedRecipient[] Entries);
