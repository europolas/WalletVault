using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Renci.SshNet;

namespace WalletVault;

// Provisioned independently, outside the profile and all recovery exports.
// A profile (including a restored SFTP snapshot) cannot nominate an SSH host.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record AddressRegistryClient(string Host, int Port, string User, string Fingerprint,
    Guid Profile, Guid Wallet, Guid Generation, long Revision, Guid Batch, string Commitment, string Mode,
    bool Remote, string PrivateKey, string Network="bitcoin", string Purpose="Receive")
{
    internal static string Location(Guid profile,Guid wallet,string? transferNetwork,bool change=false)
    {
        if (change && transferNetwork!="bitcoin" || transferNetwork is not (null or "bitcoin" or "ethereum" or "base" or "arbitrum" or "tron"))
            throw new InvalidDataException();
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WalletVaultRegistry", profile.ToString("D"),wallet.ToString("D") +
            (transferNetwork==null ? "" : "."+transferNetwork+(change?".Change":".Transfer")) + ".dpapi");
    }

    internal static AddressRegistryClient? Load(Guid profile, Guid wallet, string? transferNetwork=null,bool change=false)
    {
        if (!OperatingSystem.IsWindows() || profile == Guid.Empty || wallet == Guid.Empty) return null;
        string path=Location(profile,wallet,transferNetwork,change);
        string folder=Path.GetDirectoryName(path)!;
        if (!File.Exists(path)) return null;
        LocalProfileLocationStore.RejectLinkedAncestors(folder);
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
        using var stream = File.OpenRead(path);
        if (stream.Length is <= 0 or > 32768) throw new InvalidDataException();
        byte[] cipher = new byte[stream.Length];
        stream.ReadExactly(cipher);
        byte[] plain = ProtectedData.Unprotect(cipher, null, DataProtectionScope.CurrentUser);
        try
        {
            var client = JsonSerializer.Deserialize<AddressRegistryClient>(plain,
                new JsonSerializerOptions { AllowDuplicateProperties = false }) ?? throw new InvalidDataException();
            if (client.Profile != profile || client.Wallet != wallet ||
                client.Network!=(transferNetwork??"bitcoin") || client.Purpose!=(transferNetwork==null?"Receive":change?"Change":"Transfer")) throw new InvalidDataException();
            return client;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    // Keep an ambiguous request ID on the server. Reopening it never allocates
    // a second member. IDs are carried in the response even after a PC restart.
    internal async Task<JsonObject> Query(Guid? request, CancellationToken token, string? head=null, string? owner=null,string? intent=null)
    {
        if (Remote ? head?.Length!=64 || owner?.Length!=64 : head!=null || owner!=null)
            throw new InvalidDataException("Profile binding required.");
        if (Profile == Guid.Empty || Wallet == Guid.Empty || Batch == Guid.Empty || Generation == Guid.Empty ||
            Revision < 1 || Commitment.Length != 64 || !Commitment.All(char.IsAsciiHexDigit) ||
            Mode is not ("Standard" or "Maximum") || request == Guid.Empty) throw new InvalidDataException();
        if (Purpose=="Change" ? Network!="bitcoin" || request.HasValue && (intent==null || !ValidTx(intent) || request!=ChangeId(intent)) : intent!=null)
            throw new InvalidDataException();
        var plan = intent ?? Plan(request);
        object action = request.HasValue ? new { op="issue", request, plan } : new { op="inventory" };
        var data=await Exchange(action,token,head,owner).ConfigureAwait(false);
        if ((string?)data["network"] != Network || (string?)data["purpose"] != Purpose ||
            (Guid?)data["wallet"] != Wallet || (string?)data["mode"] != Mode) throw new InvalidDataException();
        if (request.HasValue && ((Guid?)data["request"] != request || (string?)data["plan"] != plan ||
            (string?)data["state"] != "Issued")) throw new InvalidDataException();
        if (!request.HasValue) ValidateInventory(data);
        return data;
    }

    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private string Plan(Guid? request) => Hash(Purpose=="Receive"
        ? $"WalletVault/Receive/1|{Profile:D}|{Wallet:D}|{Generation:D}|{Batch:D}|{request:D}"
        : $"WalletVault/Transfer/1|{Profile:D}|{Wallet:D}|{Network}|{Generation:D}|{Batch:D}|{request:D}");

    internal Guid ChangeId(string intent)
    {
        if(Purpose!="Change" || Network!="bitcoin" || !ValidTx(intent))throw new InvalidDataException();
        return Guid.ParseExact(Hash($"WalletVault/Change/1|{Profile:D}|{Wallet:D}|{Generation:D}|{Batch:D}|{intent}")[..32],"N");
    }

    // Status can be recovered from the original payment without issuing another address.
    // Never use an ordinal, destination or client-side transaction cache as an acknowledgement.
    internal async Task<JsonObject> TransferStatus(Guid request,CancellationToken token,string? head=null,string? owner=null)
    {
        if(Purpose is not ("Transfer" or "Change") || request==Guid.Empty)throw new InvalidDataException();
        var data=await Exchange(new {op="status",request},token,head,owner).ConfigureAwait(false);
        if((Guid?)data["request"]!=request || (string?)data["plan"] is not {} plan ||
            (Purpose=="Change" ? ChangeId(plan)!=request : plan!=Plan(request)) ||
            (Guid?)data["vault"] is not {} member || member==Guid.Empty || string.IsNullOrWhiteSpace((string?)data["address"]) ||
            (ulong?)data["key_revision"] is not >0 || (uint?)data["epoch"] is not >0 ||
            data["earlier"] is not JsonArray earlier || data["disputed"] is not JsonArray disputed ||
            !data.ContainsKey("tx") || !data.ContainsKey("sequence"))throw new InvalidDataException();
        var tx=(string?)data["tx"];
        var sequence=(string?)data["sequence"];
        bool valid=(string?)data["state"] switch
        {
            "Issued" or "Retired" => tx==null && sequence==null,
            "Attempted" or "Confirmed" or "NeedsReview" => tx!=null && ValidTx(tx) &&
                (Network=="bitcoin" ? sequence==null : sequence!=null && ValidTx(sequence)),
            _ => false
        };
        var prefix=earlier.Select(e=>(string?)e??"").ToArray();
        if(!valid || prefix.Length>2 || prefix.Distinct().Count()!=prefix.Length || prefix.Any(x=>!ValidTx(x) || x==tx) ||
            (prefix.Length>0 && (Network=="bitcoin" || tx==null)) ||
            disputed.Any(x=>!prefix.Contains((string?)x)) || disputed.Count!=0 && (string?)data["state"]!="NeedsReview")
            throw new InvalidDataException();
        if(sequence!=null) {
            var order=Orders().SingleOrDefault(o=>Sequence(request,member,o)==sequence);
            if(order==null || prefix.Length>=order.Length)throw new InvalidDataException();
            data["steps"]=JsonSerializer.SerializeToNode(order);
        }
        return data;
    }

    internal Guid TransferId(Guid source,string origin)
    {
        if (Purpose!="Transfer" || source==Guid.Empty || !ValidTx(origin)) throw new InvalidDataException();
        // One origin has one request across retries, even when the response is lost.
        return Guid.ParseExact(Hash($"WalletVault/Move/1|{Profile:D}|{Wallet:D}|{Network}|{source:D}|{origin}")[..32],"N");
    }

    private static bool ValidTx(string text)=>text.Length==64 && text.All(c=>char.IsAsciiHexDigit(c) && !char.IsAsciiLetterUpper(c));

    // Only the catalogued orders are accepted, including after a restart.
    // The digest commits to the source request, network, member and complete order.
    internal string[][] Orders()=>Network switch {
        "ethereum"=>[["ETH"],["USDC"],["USDT"],["USDC","USDT"],["USDC","ETH"],["USDT","ETH"],["USDC","USDT","ETH"]],
        "base" or "arbitrum"=>[["ETH"],["USDC"],["USDC","ETH"]],
        "tron"=>[["TRX"],["USDT"],["USDT","TRX"],["Activate","USDT"],["Activate","USDT","TRX"]],
        "bitcoin"=>[["BTC"]],
        _=>[]
    };
    private string? Sequence(Guid request,Guid member,string[] order)
    {
        if(!Orders().Any(o=>o.SequenceEqual(order)))throw new InvalidDataException();
        if(Network=="bitcoin")return null;
        return order.SequenceEqual(Orders()[0])
            ? Hash($"WalletVault/NativeMove/1|{Network}|{request:D}|{member:D}")
            : Hash($"WalletVault/MoveSteps/1|{Network}|{request:D}|{member:D}|{string.Join('|',order)}");
    }
    internal sealed record Attempt(Guid Request, Guid Member, string Tx, string? Outcome=null,string[]? Order=null,string[]? Previous=null);
    internal async Task<JsonObject> ResumeAsync(Guid request,string[] previous,CancellationToken token,string? head=null,string? owner=null)
    {
        if(Purpose!="Transfer" || Network=="bitcoin" || request==Guid.Empty || previous.Length is <1 or >2 ||
            previous.Distinct().Count()!=previous.Length || previous.Any(x=>!ValidTx(x)))throw new InvalidDataException();
        var current=await TransferStatus(request,token,head,owner).ConfigureAwait(false);
        if((string?)current["state"]!="Confirmed" || current["steps"] is not JsonArray steps || steps.Count<=previous.Length ||
            (string?)current["tx"]!=previous[^1] || !JsonNode.DeepEquals(current["earlier"],JsonSerializer.SerializeToNode(previous[..^1])))
            throw new InvalidDataException();
        var member=(Guid)current["vault"]!;
        var assignment=new {profile=Profile,generation=Generation,batch=Batch,request,member,commitment=Commitment};
        var expected=new {assignment,previous,address=(string?)current["address"],state="Confirmed",plan=Plan(request)};
        var result=await Exchange(new {op="resume_move",request,previous},token,head,owner).ConfigureAwait(false);
        if(!JsonNode.DeepEquals(result,JsonSerializer.SerializeToNode(expected)))throw new InvalidDataException();
        return current;
    }

    internal async Task<JsonObject> AttemptAsync(Attempt item,CancellationToken token,string? head=null,string? owner=null)
    {
        if (Purpose is not ("Transfer" or "Change") || Purpose=="Change" && Network!="bitcoin" || item.Member==Guid.Empty || item.Request==Guid.Empty || !ValidTx(item.Tx) ||
            item.Outcome is not (null or "Confirmed" or "NeedsReview")) throw new InvalidDataException();
        var request=item.Request;
        var tx=item.Tx;
        var nonce=Guid.NewGuid();
        var assignment=new {profile=Profile,generation=Generation,batch=Batch,request,member=item.Member,commitment=Commitment};
        var order=item.Order??Orders().First();
        var sequence=Sequence(request,item.Member,order);
        var previous=item.Previous??[];
        if(previous.Length>=order.Length || previous.Any(x=>!ValidTx(x) || x==tx) || previous.Distinct().Count()!=previous.Length)
            throw new InvalidDataException();
        object action=item.Outcome==null
            ? new {op="claim",assignment,nonce,tx,sequence,previous}
            : new {op="record",request,state=item.Outcome,tx};
        object expected=item.Outcome==null
            ? new {assignment,nonce,tx,sequence,previous,state="Attempted"}
            : new {recorded=true,request,state=item.Outcome,tx};
        var data=await Exchange(action,token,head,owner).ConfigureAwait(false);
        if(!JsonNode.DeepEquals(data,JsonSerializer.SerializeToNode(expected)))throw new InvalidDataException();
        return data;
    }

    private async Task<JsonObject> Exchange(object action,CancellationToken token,string? head,string? owner)
    {
        if (Remote ? head?.Length!=64 || owner?.Length!=64 : head!=null || owner!=null)
            throw new InvalidDataException("Profile binding required.");
        var settings = new SftpConnectionSettings { Host=Host, Port=Port, User=User, Fingerprint=Fingerprint, PrivateKey=PrivateKey };
        settings.Validate();
        using var key = SftpSshPolicy.ReadPrivate(PrivateKey);
        using var authentication = SftpSshPolicy.AuthenticateKey(User, key);
        var connection = SftpSshPolicy.Connection(settings,authentication);
        foreach (var name in connection.KeyExchangeAlgorithms.Keys.Where(n=>!SftpSshPolicy.IsHybrid(n)).ToArray())
            connection.KeyExchangeAlgorithms.Remove(name);
        using var client = new SshClient(connection);
        client.HostKeyReceived += (_, e) => e.CanTrust =
            "SHA256:" + Convert.ToBase64String(SHA256.HashData(e.HostKey)).TrimEnd('=') == Fingerprint.TrimEnd('=');
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        await client.ConnectAsync(timeout.Token).ConfigureAwait(false);
        if (!SftpSshPolicy.IsHybrid(connection.CurrentKeyExchangeAlgorithm)) throw new InvalidDataException();
        using var command = client.CreateCommand("registry");
        command.CommandTimeout = TimeSpan.FromSeconds(15);
        // The invoice ID is stable across retries. The response challenge is
        // new for every inventory read, issue or reopen operation.
        var nonce = Guid.NewGuid();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { version=2, nonce, lease=Remote ? new { head, owner } : null, profile=Profile, generation=Generation, revision=Revision, batch=Batch, action });
        var result = command.ExecuteAsync(timeout.Token);
        using (var input = command.CreateInputStream()) await input.WriteAsync(bytes, timeout.Token).ConfigureAwait(false);
        await result.ConfigureAwait(false);
        if (command.ExitStatus != 0 || command.Result.Length > 65536) throw new InvalidDataException();
        var reply = JsonSerializer.Deserialize<JsonObject>(command.Result,
            new JsonSerializerOptions { AllowDuplicateProperties = false }) ?? throw new InvalidDataException();
        if ((int?)reply["version"] != 2 || (Guid?)reply["nonce"] != nonce || (Guid?)reply["profile"] != Profile ||
            (Guid?)reply["generation"] != Generation || (Guid?)reply["batch"] != Batch ||
            (long?)reply["revision"] != Revision || (string?)reply["commitment"] != Commitment ||
            reply["result"] is not JsonObject data) throw new InvalidDataException();
        return data;
    }

    internal static void ValidateInventory(JsonObject data)
    {
        if ((bool?)data["certified"] != true || data["requests"] is not JsonArray requests ||
            (int?)data["count"] is not int count || count is < 1 or > 512 ||
            (int?)data["used"] is not int used || used < 0 || used > count ||
            (int?)data["ready"] != count - used || requests.Count > used)
            throw new InvalidDataException();
        // Retired slots count as used but must never become reopenable.
        var ids = new HashSet<Guid>();
        var slots = new HashSet<int>();
        foreach (var item in requests)
        {
            if (item is not JsonArray { Count: 2 } pair ||
                (Guid?)pair[0] is not Guid id || id == Guid.Empty || !ids.Add(id) ||
                (int?)pair[1] is not int index || index < 0 || index >= count || !slots.Add(index))
                throw new InvalidDataException();
        }
    }
}
