using System.Security.Cryptography;
using System.Text.Json;

namespace WalletVault;

internal sealed record ProviderPreset(string Id, string Name, string Kind, string Note, string Documentation, Dictionary<string, string> Endpoints)
{
    public override string ToString() => Name;
}

internal static class ProviderCatalog
{
    public static readonly ProviderPreset[] Presets = Load();
    public static readonly ProviderPreset Disabled = new("disabled", Ui.Get("Ui_ProviderModels_001"), "disabled", Ui.Get("Ui_ProviderModels_002"), "", []);
    public static readonly ProviderPreset MoneroLocal = new("monero_local", Ui.Get("Ui_ProviderModels_003"), "public", Ui.Get("Ui_ProviderModels_004"), "https://www.getmonero.org/resources/developer-guides/daemon-rpc.html", new() { ["monero"] = "http://127.0.0.1:18081" });
    public static readonly ProviderPreset Custom = new("custom", Ui.Get("Ui_ProviderModels_005"), "custom", Ui.Get("Ui_ProviderModels_006"), "", []);
    // The default uses only WalletVault’s own loopback monerod. Legacy forced
    // 0xRPC entries migrate to this mode; explicit custom endpoints are retained.
    public static readonly ProviderPreset MoneroOfficial = new("monero_official", "Official Monero wallet2", "public", "Local official wallet2 and a bundled pruned monerod. Blocks synchronize directly with Monero peers; no remote RPC provider or bootstrap fallback.", "https://www.getmonero.org/", new() { ["monero"] = "http://127.0.0.1:18089" });
    public static ProviderConnection DefaultMonero() => new() { ProviderId=MoneroOfficial.Id, Endpoint=MoneroOfficial.Endpoints["monero"] };
    public static ProviderConnection DefaultTron()=>new(){ProviderId="publicnode_tron",Endpoint=Find("publicnode_tron").Endpoints["tron"]};
    private static ProviderPreset[] Load()
    {
        using var stream = typeof(ProviderCatalog).Assembly.GetManifestResourceStream("WalletVault.ProviderPresets.json")
            ?? throw new InvalidDataException(Ui.Get("Ui_ProviderModels_007"));
        return JsonSerializer.Deserialize<ProviderPreset[]>(stream, ProviderSettingsStore.Options)
            ?? throw new InvalidDataException(Ui.Get("Ui_ProviderModels_008"));
    }
    public static ProviderPreset Find(string id) => id == "disabled" ? Disabled : id == "custom" ? Custom : id == "monero_local" ? MoneroLocal : id == MoneroOfficial.Id ? MoneroOfficial : Presets.FirstOrDefault(p => p.Id == id) ?? throw new InvalidDataException("Unknown network provider. Choose a supported provider again.");
    public static ProviderPreset[] ForNetwork(string network) => network=="monero" ? [MoneroOfficial,MoneroLocal,Custom] : new[] { Disabled }.Concat(Presets.Where(p => p.Endpoints.ContainsKey(network))).Append(Custom).ToArray();
}

internal sealed class SavedProviderConnection(string endpoint,string apiKey,bool tronHeader)
{
    public string Endpoint { get; }=endpoint;
    public string ApiKey { get; }=apiKey;
    public bool TronHeader { get; }=tronHeader;

    internal ProviderConnection Restore(string providerId) => new()
    {
        ProviderId=providerId,Endpoint=Endpoint,ApiKey=ApiKey,TronHeader=TronHeader
    };
}

internal sealed class ProviderConnection
{
    public string ProviderId { get; set; } = "disabled";
    public string Endpoint { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public bool TronHeader
    {
        get; set;
    }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string,SavedProviderConnection>? Remembered { get; set; }
    internal SavedProviderConnection Remember() => new(Endpoint,ApiKey,TronHeader);
    public ProviderConnection Copy() {
        var copy=Remember().Restore(ProviderId);
        copy.Remembered=Remembered==null?null:new(Remembered,StringComparer.Ordinal);
        return copy;
    }
    public string ResolveEndpoint() => Endpoint.Replace("{API_KEY}", Uri.EscapeDataString(ApiKey), StringComparison.Ordinal);
    public void Validate(string network)
    {
        ValidateFields(network);
        if(Remembered is not {} saved)return;
        var applicable=ProviderCatalog.ForNetwork(network);
        if(saved.Count>=applicable.Length)throw new InvalidDataException("Too many saved provider selections.");
        foreach(var (id,connection) in saved)
        {
            if(connection==null||id==ProviderId||!applicable.Any(p=>p.Id==id))
                throw new InvalidDataException("Invalid saved provider selection.");
            connection.Restore(id).ValidateFields(network);
        }
    }
    private void ValidateFields(string network)
    {
        if (ProviderId is null || Endpoint is null || ApiKey is null)
            throw new InvalidDataException("Provider configuration contains missing values.");
        if (!NetworkNames.Values.Contains(network))
            throw new InvalidDataException(Ui.Get("Ui_ProviderModels_009"));
        var preset = ProviderCatalog.Find(ProviderId);
        if (preset.Kind == "disabled")
        {
            if (Endpoint.Length != 0 || ApiKey.Length != 0 || TronHeader)
                throw new InvalidDataException(Ui.Get("Ui_ProviderModels_010"));
            return;
        }
        if (preset.Kind != "custom" && !preset.Endpoints.ContainsKey(network))
            throw new InvalidDataException(Ui.Get("Ui_ProviderModels_011"));
        if (preset.Kind is "public" or "url_key" or "tron_key" && Endpoint != preset.Endpoints[network])
            throw new InvalidDataException(Ui.Get("Ui_ProviderModels_012"));
        if (preset.Kind == "tron_key" && !TronHeader)
            throw new InvalidDataException(Ui.Get("Ui_ProviderModels_013"));
        if (TronHeader && (network != "tron" || preset.Kind is not ("custom" or "tron_key")))
            throw new InvalidDataException(Ui.Get("Ui_ProviderModels_014"));
        bool requiresKey = preset.Kind == "url_key" || TronHeader;
        if (requiresKey && (ApiKey.Length == 0 || ApiKey.Length > 1024 || ApiKey.Any(c => c < '!' || c > '~')))
            throw new InvalidDataException(Ui.Get("Ui_ProviderModels_015"));
        if (!requiresKey && ApiKey.Length != 0)
            throw new InvalidDataException(Ui.Get("Ui_ProviderModels_016"));
        if (Endpoint.Length == 0)
            throw new InvalidDataException("Enter the provider endpoint.");
        if (Endpoint.Length > 8192 || (preset.Kind != "url_key" && (Endpoint.Contains('{') || Endpoint.Contains('}'))))
            throw new InvalidDataException(Ui.Get("Ui_ProviderModels_017"));
        var resolved = ResolveEndpoint();
        if(!Uri.TryCreate(resolved,UriKind.Absolute,out var uri) || uri.Scheme is not ("http" or "https") || uri.Host.Length==0)
            throw new InvalidDataException("Enter a valid HTTP or HTTPS provider URL.");
        if(uri.UserInfo.Length!=0)throw new InvalidDataException("Credentials in the provider URL are not allowed.");
        if(uri.Fragment.Length!=0)throw new InvalidDataException("Remove the fragment from the provider URL.");
        if(uri.Scheme=="http" && uri.DnsSafeHost is not ("localhost" or "127.0.0.1" or "::1"))
            throw new InvalidDataException("Remote providers require HTTPS. HTTP is available only on this PC.");
    }
}

internal static class ProviderSettingsStore
{
    internal static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true };
    internal static readonly int[] CheckPeriods=[0,1,5,10,15,20,30,60,120];
    internal static int AutoCheckMinutes {get;set;}=20;
    internal static int ValidPeriod(int minutes)=>CheckPeriods.Contains(minutes)?minutes:throw new InvalidDataException("Invalid automatic balance check period.");
    private sealed class Envelope
    {
        public int Version { get; set; } = 2;
        public int AutoCheckPeriodMinutes {get;set;}=20;
        public Dictionary<string, ProviderConnection> Networks { get; set; } = [];
    }
    internal static Dictionary<string, ProviderConnection> Decode(ReadOnlySpan<byte> bytes)
    {
        if(bytes.Length is <2 or >1024*1024)throw new InvalidDataException("Provider preferences exceed the size limit.");
        using var doc = JsonDocument.Parse(bytes.ToArray());
        if(doc.RootElement.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Provider preferences must be an object.");
        Dictionary<string, ProviderConnection> networks;
        int period=20;
        if (doc.RootElement.TryGetProperty("version", out var version))
        {
            if (version.ValueKind!=JsonValueKind.Number || !version.TryGetInt32(out int formatVersion) || formatVersion != 2)
                throw new InvalidDataException(Ui.Get("Ui_ProviderModels_019"));
            var envelope=JsonSerializer.Deserialize<Envelope>(bytes, Options) ?? throw new InvalidDataException(Ui.Get("Ui_ProviderModels_020"));
            networks=envelope.Networks??throw new InvalidDataException("Provider network preferences are missing.");period=ValidPeriod(envelope.AutoCheckPeriodMinutes);
        }
        else
        {
            var legacy = JsonSerializer.Deserialize<Dictionary<string, string>>(bytes, Options) ?? throw new InvalidDataException(Ui.Get("Ui_ProviderModels_021"));
            networks = legacy.ToDictionary(kv => kv.Key, kv => new ProviderConnection { ProviderId = string.IsNullOrWhiteSpace(kv.Value) ? "disabled" : "custom", Endpoint = kv.Value.Trim() });
        }
        if(networks.Count>NetworkNames.Values.Length)throw new InvalidDataException("Too many network provider preferences.");
        foreach (var (network, connection) in networks)
        {
            if (connection is null)
                throw new InvalidDataException(Ui.Get("Ui_ProviderModels_022"));
            connection.Validate(network);
        }
        if(networks.TryGetValue("monero",out var monero)&&monero.ProviderId is "monero_0xrpc" or "disabled")networks["monero"]=ProviderCatalog.DefaultMonero();
        networks.TryAdd("monero",ProviderCatalog.DefaultMonero());networks.TryAdd("tron",ProviderCatalog.DefaultTron());AutoCheckMinutes=period;
        return networks;
    }
    public static Dictionary<string, ProviderConnection> Load(string path)
    {
        if (!File.Exists(path)){AutoCheckMinutes=20;return new(){["monero"]=ProviderCatalog.DefaultMonero(),["tron"]=ProviderCatalog.DefaultTron()};}
        var bytes = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
        try
        {
            return Decode(bytes);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
    internal static byte[] EncodeProtected(Dictionary<string, ProviderConnection> networks,int? period=null)
    {
        foreach(var (network, connection) in networks) connection.Validate(network);
        byte[] plain=JsonSerializer.SerializeToUtf8Bytes(new Envelope {Networks=networks,AutoCheckPeriodMinutes=ValidPeriod(period??AutoCheckMinutes)},Options);
        try{return ProtectedData.Protect(plain,null,DataProtectionScope.CurrentUser);}finally{CryptographicOperations.ZeroMemory(plain);}
    }
    public static void Save(string path, Dictionary<string, ProviderConnection> networks,int? period=null)
    {
        byte[] encrypted=EncodeProtected(networks,period);
        if(File.Exists(path))
        {
            byte[]? previous=null;
            byte[]? proposed=null;
            try
            {
                previous=ProtectedData.Unprotect(File.ReadAllBytes(path),null,DataProtectionScope.CurrentUser);
                proposed=ProtectedData.Unprotect(encrypted,null,DataProtectionScope.CurrentUser);
                if(System.Text.Json.Nodes.JsonNode.DeepEquals(System.Text.Json.Nodes.JsonNode.Parse(previous),
                    System.Text.Json.Nodes.JsonNode.Parse(proposed)))return;
            }
            catch(Exception error) when(error is CryptographicException or JsonException) { }
            finally
            {
                if(previous!=null)CryptographicOperations.ZeroMemory(previous);
                if(proposed!=null)CryptographicOperations.ZeroMemory(proposed);
            }
        }
        ProfileSaveAudit.SaveLocal("provider_settings",CoreClient.DataRoot,encrypted.Length,
            ()=>RemoteProfileCrypto.AtomicLocal(path,encrypted));
    }
}

internal static class NetworkNames
{
    public static readonly string[] Values = ["bitcoin", "ethereum", "solana", "tron", "base", "arbitrum", "monero"];
}
