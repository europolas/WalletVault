using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WalletVault;

internal static class RegistryEnrollmentChecks
{
    internal static void Run()
    {
        static void Reject(Action act)
        {
            try { act(); }
            catch(Exception e) when (e is IOException or InvalidDataException or FormatException or JsonException or CryptographicException) { return; }
            throw new InvalidOperationException("Accepted an invalid registration.");
        }
        static RegistryEnrollment Parse(byte[] bytes) =>
            RegistryEnrollment.Parse(bytes, Convert.ToHexString(SHA256.HashData(bytes)));
        static void Inventory(params object[][] rows) =>
            AddressRegistryClient.ValidateInventory(JsonSerializer.SerializeToNode(new {
                certified=true, count=3, used=2, ready=1, requests=rows })!.AsObject());
        var first=Guid.NewGuid();
        var second=Guid.NewGuid();
        Inventory([first,0],[second,1]);
        Inventory([first,1]);
        Reject(()=>Inventory([first,0],[second,0]));
        Reject(()=>Inventory([first,0],[first,1]));
        Reject(()=>Inventory([Guid.Empty,0],[second,1]));
        Reject(()=>Inventory([first,0],[second,3]));
        Reject(()=>AddressRegistryClient.ValidateInventory(JsonSerializer.SerializeToNode(new {
            certified=true, count=3, used=2, ready=2, requests=Array.Empty<object>() })!.AsObject()));
        Console.WriteLine("PASS inventory counts, retired slots, duplicate IDs and invalid indices");
        var original = new RegistryEnrollment("127.0.0.1", 2222, "qa-registry",
            "SHA256:" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('='),
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 5, Guid.NewGuid(), new string('a',64), "Standard", true);
        byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(original);
        var config = Parse(manifest);
        if (config != original) throw new InvalidDataException();
        var legacy=JsonSerializer.SerializeToNode(config)!.AsObject();
        legacy.Remove("Purpose"); legacy.Remove("Network");
        if(Parse(JsonSerializer.SerializeToUtf8Bytes(legacy))!=original)throw new InvalidDataException();
        foreach(var n in new[]{"bitcoin","ethereum","base","arbitrum","tron"})
        {
            var transfer=config with {Network=n,Purpose="Transfer"};
            if(Parse(JsonSerializer.SerializeToUtf8Bytes(transfer))!=transfer)throw new InvalidDataException();
        }
        var change=config with {Purpose="Change"};
        if(Parse(JsonSerializer.SerializeToUtf8Bytes(change))!=change)throw new InvalidDataException();
        foreach(var bad in new[]{config with {Network="tron"},config with {Purpose="Transfer",Network="../path"},
            config with {Purpose="Transfer",Network="solana"},config with {Purpose="Change",Network="ethereum"}})
            Reject(()=>Parse(JsonSerializer.SerializeToUtf8Bytes(bad)));
        Console.WriteLine("PASS legacy BTC enrollment, five transfer scopes and unsupported combinations");
        Reject(() => RegistryEnrollment.Parse(manifest, new string('b', 64)));
        Reject(() => Parse(JsonSerializer.SerializeToUtf8Bytes(config with { User="root" })));
        Reject(() => Parse(JsonSerializer.SerializeToUtf8Bytes(config with { Fingerprint="untrusted" })));
        Reject(() => Parse(JsonSerializer.SerializeToUtf8Bytes(config with { Batch=Guid.Empty })));
        var json = Encoding.UTF8.GetString(manifest);
        Reject(() => Parse(Encoding.UTF8.GetBytes(json.Replace(",\"Remote\":true",""))));
        Reject(() => Parse(Encoding.UTF8.GetBytes(json.Insert(1,"\"Host\":\"replacement\","))));
        Reject(() => Parse(Encoding.UTF8.GetBytes(json.Insert(1,"\"PrivateKey\":\"forbidden\","))));
        Console.WriteLine("PASS independent digest, required fields and rejection of duplicate, private or invalid values");
        if (!OperatingSystem.IsWindows()) return;
        // Only a new random test namespace is used. Never open a user's registry or vault.
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"WalletVaultRegistry");
        string folder = Path.Combine(root,config.Profile.ToString("D"));
        string path = Path.Combine(folder,config.Wallet.ToString("D") + ".dpapi");
        if (!Path.IsPathFullyQualified(root) || Directory.Exists(folder)) throw new IOException();
        LocalProfileLocationStore.RejectLinkedAncestors(root);
        try
        {
            string key = config.Apply(root, "enroll")!;
            var read = AddressRegistryClient.Load(config.Profile, config.Wallet) ?? throw new InvalidDataException();
            byte[] cipher = File.ReadAllBytes(path);
            if (!key.StartsWith("ssh-ed25519 ") || !read.Remote || read.Commitment != config.Commitment ||
                key != SftpSshPolicy.PublicFromPrivate(read.PrivateKey) || key != config.Apply(root, "check") ||
                cipher.AsSpan().IndexOf("PRIVATE KEY"u8) >= 0) throw new InvalidDataException();
            Console.WriteLine("PASS Windows DPAPI registration and WPF client agree on generated Ed25519 public key");
            Reject(() => config.Apply(root, "enroll"));
            Reject(() => config.Apply(root, "update"));
            Reject(() => (config with { Host = "localhost", Revision = 6 }).Apply(root, "update"));
            Reject(() => (config with { Commitment = new string('b', 64), Revision = 6 }).Apply(root, "update"));
            Reject(() => (config with { Generation = Guid.NewGuid(), Revision = 6 }).Apply(root, "update"));
            if (!File.ReadAllBytes(path).SequenceEqual(cipher)) throw new InvalidDataException();
            Console.WriteLine("PASS duplicate enrollment, stale revision, replaced generation, host or batch content preserve original");
            var newer = config with { Revision = 6, Batch = Guid.NewGuid(), Commitment = new string('b', 64) };
            if (newer.Apply(root,"update") != key ||
                AddressRegistryClient.Load(config.Profile,config.Wallet)?.Batch != newer.Batch) throw new InvalidDataException();
            Reject(() => config.Apply(root,"check"));
            Reject(() => config.Apply(root,"withdraw"));
            var committed = File.ReadAllBytes(path);
            var damaged = committed.ToArray();
            damaged[^1] ^= 1;
            File.WriteAllBytes(path, damaged);
            Reject(() => newer.Apply(root,"check"));
            Reject(() => AddressRegistryClient.Load(config.Profile,config.Wallet));
            File.WriteAllBytes(path, committed);
            if (newer.Apply(root,"withdraw") != null || AddressRegistryClient.Load(config.Profile,config.Wallet) != null)
                throw new InvalidDataException();
            Console.WriteLine("PASS approved revision keeps identity, corrupted DPAPI rejected and local withdrawal hides client configuration");
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                LocalProfileLocationStore.RejectLinkedAncestors(folder);
                foreach (string owned in Directory.EnumerateFiles(folder,Path.GetFileName(path)+"*")) File.Delete(owned);
                Directory.Delete(folder);
            }
        }
    }
}
