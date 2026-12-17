using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
namespace WalletVault;

internal sealed record RemoteEnvelope(int Version, string Salt, string Nonce, string Ciphertext, string Tag);
internal static class RemoteProfileCrypto
{
    internal const int Maximum = 64 * 1024 * 1024;
    internal static byte[] DomainKey(byte[] key, string domain) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes("WalletVault/SFTP/1/" + domain));
    internal static async Task<byte[]> DeriveAsync(string password, byte[] salt, CancellationToken token = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token); deadline.CancelAfter(TimeSpan.FromSeconds(30));
        using var process = Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,"walletvault-cli.exe"), "--profile-key") { UseShellExecute=false, CreateNoWindow=true, RedirectStandardInput=true, RedirectStandardOutput=true, RedirectStandardError=true, StandardInputEncoding=new UTF8Encoding(false) }) ?? throw new IOException("Cannot start storage protection.");
        using var stop = deadline.Token.Register(()=> { try { process.Kill(true); } catch (InvalidOperationException) { } });
        var diagnostics = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync(JsonSerializer.Serialize(new { password, salt=Convert.ToBase64String(salt) })); process.StandardInput.Close();
        string output = await process.StandardOutput.ReadToEndAsync(deadline.Token);
        await process.WaitForExitAsync(deadline.Token); await diagnostics;
        using var result=JsonDocument.Parse(output);
        if (!result.RootElement.GetProperty("ok").GetBoolean()) throw new CryptographicException("Cannot unlock storage.");
        return Convert.FromBase64String(result.RootElement.GetProperty("key").GetString()!);
    }
    internal static byte[] Seal(byte[] key, byte[] salt, ReadOnlySpan<byte> plain, string domain)
    {
        if (plain.Length>Maximum) throw new InvalidDataException("Profile exceeds the size limit.");
        byte[] nonce=RandomNumberGenerator.GetBytes(12), cipher=new byte[plain.Length], tag=new byte[16];
        using var aes=new AesGcm(key,16); aes.Encrypt(nonce,plain,cipher,tag,Encoding.UTF8.GetBytes("WalletVault/SFTP/1/"+domain+":"+Convert.ToBase64String(salt)));
        return JsonSerializer.SerializeToUtf8Bytes(new RemoteEnvelope(1,Convert.ToBase64String(salt),Convert.ToBase64String(nonce),Convert.ToBase64String(cipher),Convert.ToBase64String(tag)));
    }
    internal static RemoteEnvelope ReadEnvelope(byte[] bytes)
    {
        if (bytes.Length>Maximum*2) throw new InvalidDataException("Remote file exceeds the size limit.");
        var e=JsonSerializer.Deserialize<RemoteEnvelope>(bytes) ?? throw new InvalidDataException("Invalid encrypted profile.");
        if(e.Version!=1 || e.Salt==null || e.Nonce==null || e.Tag==null || e.Ciphertext==null || Convert.FromBase64String(e.Salt).Length!=16 || Convert.FromBase64String(e.Nonce).Length!=12 || Convert.FromBase64String(e.Tag).Length!=16 || e.Ciphertext.Length>Maximum*3/2) throw new InvalidDataException("Unsupported encrypted profile.");
        return e;
    }
    internal static byte[] Open(byte[] key, byte[] bytes, string domain)
    {
        var e=ReadEnvelope(bytes); byte[] cipher=Convert.FromBase64String(e.Ciphertext), plain=new byte[cipher.Length];
        try { using var aes=new AesGcm(key,16); aes.Decrypt(Convert.FromBase64String(e.Nonce),cipher,Convert.FromBase64String(e.Tag),plain,Encoding.UTF8.GetBytes("WalletVault/SFTP/1/"+domain+":"+e.Salt)); return plain; }
        catch { CryptographicOperations.ZeroMemory(plain); throw; }
    }
    // Older clients cannot open a configuration that uses a separate durable
    // operational state. This prevents a downgrade from skipping replay floors.
    internal static byte[] SealBootstrap(byte[] key,byte[] salt,byte[] plain) =>
        Seal(key,salt,plain,"bootstrap-with-runtime");
    internal static byte[] OpenBootstrap(byte[] key,byte[] encrypted)
    {
        try { return Open(key,encrypted,"bootstrap-with-runtime"); }
        catch(AuthenticationTagMismatchException) { return Open(key,encrypted,"bootstrap"); }
    }
    internal static void AtomicLocal(string path, byte[] bytes, bool trackSave=true)
    {
        using var saving=trackSave?ProfileSaveState.Begin():null;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!); string temporary=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try { using(var f=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None)) { f.Write(bytes); f.Flush(true); } File.Move(temporary,path,true);saving?.Complete(); }
        finally { if(File.Exists(temporary)) File.Delete(temporary); }
    }
}
