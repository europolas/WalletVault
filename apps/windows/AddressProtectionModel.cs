using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace WalletVault;

internal sealed record VisibilityEvent(string Kind, string Network, string Tx, long At, string State, long Block = 0);
internal sealed record HistoryCheck(long At, string Range, bool Complete);
internal sealed record AddressIndicator(string Label, string Mark, string Resource, string Reason)
{
    public string Hint => Label + ". " + Reason;
}

internal sealed class KeyObservations
{
    public bool Generated { get; set; }
    public long Declared { get; set; }
    public VisibilityEvent? Evidence { get; set; }
    public Dictionary<string, HistoryCheck> Checks { get; set; } = [];
    public List<VisibilityEvent> Events { get; set; } = [];
    public const int Limit = 24;
    public bool Signed { get; set; }
    public bool MuteReceipts { get; set; }
    public long FirstSeen { get; set; }
    public long LastSeen { get; set; }
    // Keep an anchor per chain even when the visible timeline rolls over.
    // Evidence is retained for old v1 profiles with only one anchor.
    public Dictionary<string,VisibilityEvent> Proofs { get; set; } = [];
    public VisibilityEvent? Proof(string network) =>
        Proofs.GetValueOrDefault(network) ?? (Evidence?.Network==network ? Evidence : null);
    public bool AfterUse(VisibilityEvent e) =>
        e.Kind=="Receipt" && e.State=="Confirmed" && Proof(e.Network) is {} p && e.Tx!=p.Tx &&
        (e.Block>0 && p.Block>0 ? e.Block>p.Block : p.At>0 && e.At>p.At);
    [JsonIgnore] public bool ReceivedAgain => Events.Any(AfterUse);

    internal static bool Earlier(VisibilityEvent item, VisibilityEvent? old) =>
        old==null || old.Kind=="Submitted" && item.Kind=="Signer verified" ||
        old.Kind==item.Kind && (old.Network==item.Network && old.Tx==item.Tx ||
            item.At>0 && (old.At==0 || item.At<old.At));

    public bool Add(VisibilityEvent item)
    {
        if (!AddressMonitor.Valid(item)) return false;
        int previous = Events.FindIndex(v => v.Network == item.Network && v.Tx == item.Tx && v.Kind == item.Kind);
        if (previous >= 0 && Events[previous]==item || Proof(item.Network)==item) return false;
        if (item.Kind is "Submitted" or "Signer verified")
        {
            if (FirstSeen==0) FirstSeen=AddressMonitor.Now;
            LastSeen=AddressMonitor.Now;
            if (Earlier(item,Proof(item.Network))) Proofs[item.Network]=item;
            if (Earlier(item,Evidence)) Evidence=item;
        }
        if (item.Kind is "Signed locally" or "Exported" or "Submission attempted" or "Signed file") Signed = true;
        if (previous >= 0) Events.RemoveAt(previous);
        Events.Add(item);
        Events.Sort((a,b) => b.At.CompareTo(a.At));
        if (Events.Count > Limit) TrimTimeline(Limit);
        return true;
    }

    internal void TrimTimeline(int limit)
    {
        var retained = Events.Where(AfterUse).DistinctBy(e => e.Network).ToHashSet();
        int remaining = Math.Max(0, limit - retained.Count);
        Events = Events.Where(e => retained.Contains(e) || remaining-- > 0).ToList();
    }

    public AddressIndicator Indicator(string network, long now)
    {
        if (network == "solana") return new("Public by design", "i", "AccentBrush", "The Solana owner address is a public key.");
        if (network == "monero") return new("Monero privacy", "i", "AccentBrush", "Use subaddresses for separate receipts. No public address lookup.");
        if (Events.Any(e=>e.Network==network && AfterUse(e))) return new("Received again", "↩", "WarningBrush", "Funds arrived after public use. Review the source in address history.");
        if (Evidence != null) return new("Public key visible", "•", "WarningBrush", "A signature was shared or a public key was observed. This does not reveal the private key.");
        if (Signed) return new("Publication unknown", "?", "WarningBrush", "Signed locally. Publication has not been confirmed.");
        if (Declared > 0) return new("Used elsewhere", "?", "WarningBrush", "Reported by you. No independent proof.");
        if (Generated && network == "bitcoin" && Checks.TryGetValue(network, out var check) &&
            check.Complete && now >= check.At && now-check.At < 86400)
            return new("No exposure found", "✓", "SuccessBrush", "No matching spend in the checked history. Other signatures may exist.");
        return new("Unknown", "?", "SecondaryTextBrush", !Generated ? "Origin or earlier use is unknown." :
            Checks.Count == 0 ? "History has not been checked." : "Coverage is partial, incomplete or out of date.");
    }
}

// Suggestions only. A role is scoped to a wallet, chain and two exact
// verified native addresses. It cannot grant an approval or a spending right.
internal sealed record WalletRoles(string Vault, string Spending, bool Suggest)
{
    // Leave the v1 shape unchanged for profiles that only monitor.
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public string? AfterPayment { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public int? FeeBasisPoints { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public int? FeeCents { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public int? MinimumCents { get; init; }
    [JsonIgnore] internal bool LimitsValid => FeeBasisPoints==null && FeeCents==null && MinimumCents==null ||
        FeeBasisPoints is >0 and <=10000 && FeeCents is >0 and <=100000000 &&
        (MinimumCents==null || AfterPayment=="Prepare" && MinimumCents is >0 and <=100000000);

    internal static bool ValidId(string? id) => id is { Length:64 } && id.All(c=>char.IsAsciiHexDigit(c) && !char.IsAsciiLetterUpper(c));
    [JsonIgnore] internal bool Valid => ValidId(Vault) && ValidId(Spending) && Vault!=Spending && LimitsValid && AfterPayment is null or "Monitor" or "Ask" or "Prepare";
    internal string Role(string identity) => identity==Spending ? "Spending" : identity==Vault ? "Vault" : "";
}

internal sealed class AddressMonitor
{
    public const int Budget = 1024 * 1024;
    public int Version { get; set; } = 1;
    private bool enabled = true;
    public bool Enabled
    {
        get => enabled;
        set
        {
            if (!value || !enabled) InvalidateCoverage();
            enabled = value;
        }
    }
    public void InvalidateCoverage()
    {
        foreach (var key in Keys.Values)
            if (key.Checks.TryGetValue("bitcoin",out var prior) && prior.Complete)
                key.Checks["bitcoin"]=prior with { Complete=false };
    }
    public bool ShowIndicators { get; set; } = true;
    public bool AllowChecks { get; set; }
    public bool NotifyReceipts { get; set; } = true;
    public Dictionary<string, WalletRoles> Roles { get; set; } = [];
    public static string RoleScope(Guid wallet, string network) => Identity("roles",wallet.ToString("D")+"|"+network);
    public Dictionary<string, KeyObservations> Keys { get; set; } = [];
    public static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    public static string Identity(string network, string address)
    {
        string value = network is "ethereum" or "base" or "arbitrum" ?
            "evm|" + address.ToLowerInvariant() : network + "|" + address;
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }
    public KeyObservations Get(string key)
    {
        if (!Keys.TryGetValue(key,out var entry)) Keys.Add(key,entry = new());
        return entry;
    }
    public static bool Supported(string network) => network is "bitcoin" or "ethereum" or "base" or "arbitrum" or "tron";
    private static bool ValidTime(long t) => t is >= 0 and <= 253402214399;
    public static bool Valid(VisibilityEvent item)
    {
        if (!Supported(item.Network) || !ValidTime(item.At) || item.Block<0 || item.Tx == null ||
            item.Kind is not ("Submitted" or "Signer verified" or "Signed locally" or "Receipt" or "Exported" or "Submission attempted" or "Signed file") ||
            item.State is not ("Unconfirmed" or "Accepted" or "Observed" or "Confirmed" or "Failed" or "Pending")) return false;
        var id = item.Tx.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? item.Tx[2..] : item.Tx;
        return id.Length == 64 && id.All(char.IsAsciiHexDigit);
    }
    public byte[] Encode()
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(this);
        if (plain.Length <= Budget) return plain;
        // Only trim the display timeline. Never drop chain anchors, flags,
        // checks or the latest qualifying receipt on each chain.
        for (int limit = KeyObservations.Limit / 2; limit >= 1; limit /= 2)
        {
            CryptographicOperations.ZeroMemory(plain);
            foreach (var key in Keys.Values.Where(k => k.Events.Count > limit))
            {
                key.TrimTimeline(limit);
            }
            plain = JsonSerializer.SerializeToUtf8Bytes(this);
            if (plain.Length <= Budget) return plain;
        }
        CryptographicOperations.ZeroMemory(plain);
        throw new InvalidDataException("Address history exceeds the profile limit.");
    }
    private static readonly JsonSerializerOptions StrictMetadata = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };
    public static AddressMonitor Decode(byte[] plain)
    {
        try { return ReadMetadata(plain); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or FormatException)
        { throw new InvalidDataException("Unsupported Address Protection metadata.", ex); }
    }
    private static AddressMonitor ReadMetadata(byte[] plain)
    {
        if (plain.Length > Budget || JsonNode.Parse(plain) is not JsonObject saved || saved["Version"]?.GetValue<int>() != 1 || saved["Keys"] is not JsonObject ||
            JsonSerializer.Deserialize<AddressMonitor>(plain, StrictMetadata) is not { Keys: not null } monitor) throw new InvalidDataException();
        if (monitor.Roles == null || monitor.Roles.Count > 512 ||
            monitor.Roles.Any(p=>!WalletRoles.ValidId(p.Key) || p.Value is not { Valid:true }) ||
            monitor.Keys.Count > 4096) throw new InvalidDataException();
        foreach (var (key, value) in monitor.Keys)
        {
            if (key.Length != 64 || !key.All(c=>char.IsAsciiHexDigit(c) && !char.IsAsciiLetterUpper(c)) || value is not { Checks:not null, Events:not null, Proofs:not null } ||
                !ValidTime(value.Declared) || !ValidTime(value.FirstSeen) || !ValidTime(value.LastSeen) || value.Events.Count > KeyObservations.Limit || value.Events.Any(e=> e==null || !Valid(e)) ||
                value.Evidence is {} proof && (!Valid(proof) || proof.Kind is not ("Signer verified" or "Submitted")) ||
                value.Proofs.Any(pair=>pair.Value==null || !Valid(pair.Value) || pair.Key!=pair.Value.Network ||
                    pair.Value.Kind is not ("Signer verified" or "Submitted")) ||
                value.Checks.Any(pair => !Supported(pair.Key) || pair.Value == null || !ValidTime(pair.Value.At) ||
                    pair.Value.Range == null || pair.Value.Range.Length > 240 || pair.Value.Range.Any(char.IsControl)))
                throw new InvalidDataException();
            if(value.Evidence is {} anchor) value.Proofs.TryAdd(anchor.Network,anchor);
            else if(value.Proofs.Count>0) throw new InvalidDataException();
            foreach(var e in value.Events.Where(e=>e.Kind is "Submitted" or "Signer verified"))
                if(KeyObservations.Earlier(e,value.Proof(e.Network))) value.Proofs[e.Network]=e;
            value.Evidence??=value.Proofs.Values.FirstOrDefault();
        }
        if(!monitor.Enabled) monitor.InvalidateCoverage();
        return monitor;
    }
    private static bool Positive(string? amount)
    {
        if (amount is not {Length:>0 and <=96} || amount[0]=='.' || amount[^1]=='.') return false;
        return amount.Count(c=>c=='.')<=1 && amount.All(c=>c=='.' || char.IsAsciiDigit(c)) &&
            amount.Any(c=>c is >= '1' and <= '9');
    }
    public bool Observe(string key, string network, string address, JsonObject result, bool first, long now, Func<string,bool>? ownAddress=null)
    {
        if (!Enabled || !Supported(network) || !ValidTime(now) || now==0 ||
            key!=Identity(network,address) || string.IsNullOrWhiteSpace(address)) return false;
        static bool Yes(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) && b;
        static long Number(JsonNode? n) => n is JsonValue v && v.TryGetValue<long>(out var x) ? x : n==null ? 0 : -1;
        if (!Yes(result["mainnet_verified"]) || result["network"]?.ToString()!=network ||
            result["address"]?.ToString()!=address || result["entries"] is not JsonArray rows)
        {
            if(Keys.TryGetValue(key,out var existing) && existing.Checks.TryGetValue(network,out var last))
                existing.Checks[network]=last with {Complete=false};
            return false;
        }
        var data=Get(key);
        bool complete = first && network=="bitcoin" && result.ContainsKey("next") && result["next"]==null &&
            (!result.ContainsKey("history_limited") || result["history_limited"] is JsonValue flag &&
                flag.TryGetValue<bool>(out var limited) && !limited) && rows.Count<25;
        VisibilityEvent Event(JsonObject entry, string kind)
        {
            string state=entry["state"]?.ToString() switch {"Confirmed"=>"Confirmed","Failed"=>"Failed","Pending"=>"Pending",_=>"Observed"};
            return new(kind,network,entry["txid"]?.ToString()?.ToLowerInvariant()??"",Number(entry["time"]),state,Number(entry["block"]));
        }
        foreach(var row in rows)
        {
            if (row is not JsonObject entry) { complete=false; continue; }
            var proof=Event(entry,"Signer verified");
            if (!Valid(proof)) { complete=false; continue; }
            if (proof.At>now) complete=false;
            if (Yes(entry["key_visible"])) data.Add(proof);
            if (network=="bitcoin" && (!Yes(entry["inputs_checked"]) || proof.Tx.Length!=64 ||
                proof.State is not ("Confirmed" or "Pending") || entry["direction"]?.ToString()!="Received")) complete=false;
            if (entry["direction"]?.ToString()=="Received" && proof.State=="Confirmed" && proof.At<=now &&
                Positive(entry["amount"]?.ToString()) &&
                entry["sender"]?.ToString() is {Length:>0 and <=128} sender && !sender.Any(char.IsWhiteSpace) &&
                ownAddress!=null && Identity(network,sender)!=key && !ownAddress(sender) &&
                (network!="bitcoin" || Yes(entry["inputs_checked"]))) data.Add(proof with {Kind="Receipt"});
        }
        if(network=="tron" && result["signers"] is JsonArray signed)
            foreach(var entry in signed.OfType<JsonObject>()) data.Add(Event(entry,"Signer verified"));
        string range = result["scope"]?.ToString()??"Provider history";
        if (range.Length>240 || range.Any(char.IsControl)) range="Partial provider history";
        if (result["symbol"]?.ToString() is "USDC" or "USDT")
            range="Token events only. Signer coverage is incomplete. "+range;
        if(range.Length>240)range=range[..240];
        data.Checks[network]=new(now,range,complete);
        return true;
    }
}
