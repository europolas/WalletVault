using System.Text.Json.Nodes;
namespace WalletVault;
internal sealed record TokenAsset(string Network,string Symbol,string? Contract,int Decimals)
{
    public override string ToString()=>Symbol+(Contract==null?" — native":" — "+(Network=="solana"?"SPL":Network=="tron"?"TRC-20":"ERC-20"));
    internal JsonObject Json()=>new(){["network"]=Network,["symbol"]=Symbol,["contract"]=Contract,["decimals"]=Decimals};
}
internal static class TokenAssets
{
    // Mainnet issuer contracts, verified against Circle / Tether on 2026-11-07.
    internal static readonly TokenAsset[] Tokens=Load();
    private static TokenAsset[] Load(){using var resource=typeof(TokenAssets).Assembly.GetManifestResourceStream("WalletVault.TokenAssets.json")!;return System.Text.Json.JsonSerializer.Deserialize<TokenAsset[]>(resource,new System.Text.Json.JsonSerializerOptions{PropertyNameCaseInsensitive=true})!;}
    internal static string? Coin(RecipientAsset asset)=>Tokens.Any(t=>asset.Matches(new(t.Network,t.Symbol,t.Contract,t.Decimals)))?asset.Symbol switch{"USDC"=>"usd-coin","USDT"=>"tether",_=>null}:null;
    internal static TokenAsset Native(string network)=>network switch{
        "bitcoin"=>new(network,"BTC",null,8),"solana"=>new(network,"SOL",null,9),"tron"=>new(network,"TRX",null,6),"monero"=>new(network,"XMR",null,12),_=>new(network,"ETH",null,18)};
    internal static TokenAsset[] ForNetwork(string network)=>new[]{Native(network)}.Concat(Tokens.Where(a=>a.Network==network)).ToArray();
}
