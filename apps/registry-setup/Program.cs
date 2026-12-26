using WalletVault;

if (!OperatingSystem.IsWindows() || args.Length != 3 ||
    args[0] is not ("enroll" or "check" or "update" or "withdraw"))
{
    Console.Error.WriteLine("Usage: walletvault-registry-setup enroll|check|update|withdraw public-config.json independent-sha256");
    return 2;
}

try
{
    var userRoot = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    if (!Path.IsPathFullyQualified(userRoot)) throw new InvalidDataException();
    using var file = File.OpenRead(args[1]);
    if (file.Length is <= 0 or > 8192) throw new InvalidDataException();
    byte[] data = new byte[file.Length];
    file.ReadExactly(data);
    var settings = RegistryEnrollment.Parse(data, args[2]);
    string? key = settings.Apply(Path.Combine(userRoot, "WalletVaultRegistry"), args[0]);
    Console.WriteLine(key ?? "Local registration withdrawn. Revoke the public key on the server.");
    return 0;
}
catch (Exception error) when (error is not OutOfMemoryException)
{
    Console.Error.WriteLine("Registration unavailable. Verify the independent digest, identifiers, revision and local registration.");
    return 1;
}
