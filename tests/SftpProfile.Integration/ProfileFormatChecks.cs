using System.Text.Json;
using System.Text.Json.Nodes;
using WalletVault;
using Stored = WalletVault.SftpProfileSession.StoredProfile;

internal static class ProfileFormatChecks
{
    internal static void Run()
    {
        JsonObject legacy=new() { ["vault.credential"]="YQ==" };
        var modern=legacy.DeepClone().AsObject();
        modern[Stored.Monitor]="Yg==";
        Stored RoundTrip(JsonObject previous, JsonObject next)
        {
            var profile=new Stored(Stored.Format(previous,next),2,"head","machine",new() { ["files"]=next.DeepClone() });
            return JsonSerializer.Deserialize<Stored>(JsonSerializer.SerializeToUtf8Bytes(profile))!;
        }
        var original=RoundTrip(legacy,legacy);
        var upgraded=RoundTrip(legacy,modern);
        if (!original.Supported() || original.Version!=1 || !upgraded.Supported() || upgraded.Version!=2 ||
            !RoundTrip(modern,modern).Supported() || (upgraded with {Version=3}).Supported() ||
            (upgraded with {Version=1}).Supported() || (original with {Version=2}).Supported())
            throw new InvalidDataException("Profile version mismatch.");
        var replacement=modern.DeepClone().AsObject();
        replacement[Stored.Monitor]="Yw==";
        if (Stored.Format(modern,replacement,monitorWrite:true)!=2) throw new InvalidDataException();
        foreach (var bad in new [] {legacy, replacement, new JsonObject{[Stored.Monitor]=null}, new JsonObject{[Stored.Monitor]=""}})
        {
            try { RoundTrip(modern,bad);throw new InvalidOperationException("Downgrade accepted."); }
            catch(InvalidDataException) {}
        }
        Console.WriteLine("PASS SFTP v1 retained without history, v2 required with history, downgrade and unknown formats refused");
    }
}
