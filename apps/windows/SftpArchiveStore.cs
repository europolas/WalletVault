using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;
namespace WalletVault;

// Portable full archives are independent of current.wvs and its machine-bound
// revision journal. No configuration, private key or local path is stored remotely.
internal sealed class SftpArchiveStore : IDisposable
{
    internal const long Maximum = 64L * 1024 * 1024;
    private readonly SftpClient client;
    private readonly ConnectionInfo connection;
    private readonly AuthenticationMethod authentication;
    private readonly PrivateKeyFile? privateKeyFile;
    private readonly string directory;
    private readonly SftpConnectionSettings settings;
    private static readonly Regex Name = new(@"^WalletVault-[0-9a-f]{32}-[0-9a-f]{64}\.wvbackup$", RegexOptions.CultureInvariant);
    internal sealed record Archive(string Name, long Bytes, DateTime Modified)
    {
        public string Label => $"{Modified.ToLocalTime():yyyy-MM-dd HH:mm zzz} · Archive {Name[12..20]} · {Bytes:N0} bytes";
        public override string ToString() => Label;
    }
    internal sealed class Failure(string code, string message, Exception? inner = null) : IOException(message, inner)
    {
        internal string Code { get; } = code;
    }
    internal SftpArchiveStore(SftpConnectionSettings settings)
    {
        settings.Validate(); this.settings=settings; directory=settings.Directory.TrimEnd('/');
        if (settings.PrivateKey.Length > 0) privateKeyFile = SftpSshPolicy.ReadPrivate(settings.PrivateKey);
        authentication = privateKeyFile == null ? new PasswordAuthenticationMethod(settings.User, settings.Password)
            : SftpSshPolicy.AuthenticateKey(settings.User, privateKeyFile);
        connection = SftpSshPolicy.Connection(settings, authentication);
        client=new SftpClient(connection){OperationTimeout=TimeSpan.FromSeconds(30)};
        bool hostKeyMismatch=false;
        client.HostKeyReceived+=(_,e)=>{
            e.CanTrust=CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes("SHA256:"+Convert.ToBase64String(SHA256.HashData(e.HostKey)).TrimEnd('=')),Encoding.ASCII.GetBytes(settings.Fingerprint.TrimEnd('=')));
            hostKeyMismatch=!e.CanTrust;
        };
        try
        {
            SftpSshPolicy.Connect(client, settings);
            string path="";
            foreach(string part in directory.Split('/',StringSplitOptions.RemoveEmptyEntries))
            {
                var attributes=ReadDirectory(path.Length==0?"/":path).SingleOrDefault(f=>f.Name==part);
                if(attributes==null)throw new Failure("SFTP_DIRECTORY_MISSING", "The backup directory was not found on the server.");
                if(attributes.IsSymbolicLink||!attributes.IsDirectory)throw new IOException("The backup directory must be a directory without symbolic links.");
                path+="/"+part;
            }
        }
        catch(SshConnectionException error) when(hostKeyMismatch)
        {
            Dispose();
            throw new Failure("SFTP_HOSTKEY_MISMATCH", "The host fingerprint does not match. Verify it through your server console.", error);
        }
        catch{Dispose();throw;}
    }
    // SSH.NET's synchronous ListDirectory eagerly buffers every server entry.
    // Stream asynchronously with a total deadline and an explicit entry limit,
    // including while checking parent directories for symbolic links.
    private IReadOnlyList<ISftpFile> ReadDirectory(string path)=>ReadDirectoryAsync(path).GetAwaiter().GetResult();
    private async Task<IReadOnlyList<ISftpFile>> ReadDirectoryAsync(string path)
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(30));var files=new List<ISftpFile>();
        await foreach(var file in client.ListDirectoryAsync(path,deadline.Token).ConfigureAwait(false)){
            if(files.Count>=10000||file.Name.Length>1024)throw new InvalidDataException("The backup directory exceeds the safe listing limit.");files.Add(file);
        }
        return files;
    }
    private string Remote(string name){if(!Name.IsMatch(name))throw new InvalidDataException("Invalid full backup filename.");return directory+"/"+name;}
    internal DateTime? WorkingProfileModifiedUtc() =>
        ReadDirectory(directory.Length==0?"/":directory).FirstOrDefault(file=>file.Name=="current.wvs"&&file.IsRegularFile&&!file.IsSymbolicLink)?.LastWriteTimeUtc;

    internal IReadOnlyList<Archive> List()=>ReadDirectory(directory.Length==0?"/":directory).Where(f=>Name.IsMatch(f.Name)&&f.IsRegularFile&&!f.IsSymbolicLink&&f.Length is >0 and <=Maximum).Select(f=>new Archive(f.Name,f.Length,f.LastWriteTimeUtc)).OrderByDescending(f=>f.Modified).Take(500).ToArray();
    private string HashRemote(string path,long size,CancellationToken cancellation)
    {
        using var input=client.OpenRead(path);if(input.Length!=size||size is <=0 or >Maximum)throw new InvalidDataException("Backup size changed or exceeds the limit.");
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);byte[] block=new byte[65536];long count=0;int n;
        while((n=input.Read(block))>0){cancellation.ThrowIfCancellationRequested();count+=n;if(count>size)throw new InvalidDataException("Backup changed while reading.");hash.AppendData(block,0,n);}
        if(count!=size)throw new EndOfStreamException("Backup download was incomplete.");return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
    internal string Upload(string localPath,CancellationToken cancellation,IProgress<long> progress)
    {
        using var source=new FileStream(localPath,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(source.Length is <=0 or >Maximum)throw new InvalidDataException("Full backup exceeds the size limit.");
        string hash=Convert.ToHexStringLower(SHA256.HashData(source));source.Position=0;
        string name=$"WalletVault-{Guid.NewGuid():N}-{hash}.wvbackup",destination=Remote(name),stage=directory+"/.WalletVault-upload-"+Guid.NewGuid().ToString("N")+".tmp";
        bool owned=false,publishing=false;
        try
        {
            cancellation.ThrowIfCancellationRequested();
            using(var output=client.Open(stage,FileMode.CreateNew,FileAccess.Write))
            {
                owned=true;
                byte[] block=new byte[65536];
                int count;
                while((count=source.Read(block))>0)
                {
                    cancellation.ThrowIfCancellationRequested();
                    output.Write(block,0,count);
                    progress.Report(source.Position);
                }
                output.Flush();
            }
            if(HashRemote(stage,source.Length,cancellation)!=hash)throw new IOException("The uploaded full backup could not be verified.");
            cancellation.ThrowIfCancellationRequested();
            // Once publication starts, verify the final name even if Stop was pressed.
            publishing=true;
            client.RenameFile(stage,destination);owned=false;
            if(HashRemote(destination,source.Length,CancellationToken.None)!=hash)throw new IOException("The saved full backup could not be verified. Check the destination before retrying.");
            return name;
        }
        catch(Exception error) when(error is not OutOfMemoryException)
        {
            if(owned && !TryRemoveStage(stage))
                throw new Failure("SFTP_STAGE_CLEANUP_PENDING", "An incomplete encrypted temporary upload may remain on the backup server. Check the backup directory before retrying.", error);
            if(publishing && error is SshException or System.Net.Sockets.SocketException)
                throw new Failure("SFTP_UPLOAD_UNCONFIRMED", "The connection failed while confirming the final archive. Check the backup directory before retrying.", error);
            if(error is SshConnectionException or System.Net.Sockets.SocketException)
                throw new Failure("SFTP_SESSION_INTERRUPTED", "The SFTP connection ended during the upload.", error);
            throw;
        }
    }
    private bool TryRemoveStage(string stage)
    {
        try
        {
            if(!client.IsConnected)SftpSshPolicy.Connect(client, settings);
            client.DeleteFile(stage);
            return true;
        }
        catch(SftpPathNotFoundException){return true;}
        catch(Exception error) when(error is SshException or IOException or System.Net.Sockets.SocketException or InvalidOperationException){return false;}
    }
    internal void Download(string name,string destination)
    {
        string path=Remote(name);var f=ReadDirectory(directory.Length==0?"/":directory).SingleOrDefault(f=>f.Name==name)??throw new IOException("Full backup was not found.");if(f.IsSymbolicLink||!f.IsRegularFile||f.Length is <=0 or >Maximum)throw new InvalidDataException("Invalid remote full backup.");
        // CreateNew and cleanup belong only to our own newly created file.
        bool owned=false,complete=false;
        try{
            using(var output=new FileStream(destination,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None)){
                owned=true;using var input=client.OpenRead(path);byte[] block=new byte[65536];long count=0;int n;
                while((n=input.Read(block))>0){count+=n;if(count>f.Length)throw new InvalidDataException("Backup changed while downloading.");output.Write(block,0,n);}
                if(count!=f.Length)throw new EndOfStreamException("Backup download was incomplete.");output.Flush(true);output.Position=0;
                if(Convert.ToHexStringLower(SHA256.HashData(output))!=name.Substring(45,64))throw new InvalidDataException("The full backup checksum does not match its filename.");
            }complete=true;
        }finally{if(owned&&!complete)File.Delete(destination);}
    }
    public void Dispose(){try{client.Dispose();}finally{authentication.Dispose();privateKeyFile?.Dispose();}}
}
