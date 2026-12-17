using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Security.Cryptography;

// Inspect metadata only. Do not load the target assembly or execute its code.
if (args.Length != 1) return 2;
try
{
    using var stream = File.OpenRead(args[0]);
    using var pe = new PEReader(stream);
    if (!pe.HasMetadata) return 2;
    var reader = pe.GetMetadataReader();
    var pins = new List<string?>();
    foreach (var handle in reader.GetAssemblyDefinition().GetCustomAttributes())
    {
        var attribute = reader.GetCustomAttribute(handle);
        if (attribute.Constructor.Kind != HandleKind.MemberReference) continue;
        var constructor = reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
        if (constructor.Parent.Kind != HandleKind.TypeReference) continue;
        var type = reader.GetTypeReference((TypeReferenceHandle)constructor.Parent);
        if (reader.GetString(type.Namespace) != "System.Reflection" || reader.GetString(type.Name) != "AssemblyMetadataAttribute") continue;
        if (type.ResolutionScope.Kind != HandleKind.AssemblyReference || reader.GetString(reader.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope).Name) != "System.Runtime") return 2;
        var blob = reader.GetBlobReader(attribute.Value);
        if (blob.Length > 65536 || blob.ReadUInt16() != 1) return 2;
        var key = blob.ReadSerializedString();
        var value = blob.ReadSerializedString();
        if (key == "WalletVault.MoneroDaemonSha256") pins.Add(value);
    }
    stream.Position = 0;
    var sha256 = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    Console.WriteLine(JsonSerializer.Serialize(new { pins, sha256 }));
    return 0;
}
catch (Exception e) when (e is IOException or BadImageFormatException or ArgumentException)
{
    Console.Error.WriteLine("Cannot inspect compiled daemon metadata.");
    return 2;
}
