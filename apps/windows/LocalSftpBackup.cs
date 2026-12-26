using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
namespace WalletVault;

// Only authenticated, already-encrypted SFTP envelopes reach the local filesystem.
// This is a same-PC profile snapshot, not the portable .wvbackup recovery format.
internal static class LocalSftpBackup
{
    private sealed record Bundle(int Version,Guid Id,byte[] Configuration,byte[] Profile);
    internal static string CurrentMachine=>Environment.UserDomainName+"\\"+Environment.UserName+"@"+Environment.MachineName;
    private const int Maximum=RemoteProfileCrypto.Maximum*3;
    internal static string FileName(Guid id)=>$"WalletVault-SFTP-{id:N}.wvsbackup";
    internal static void ValidateDirectory(string directory)
    {
        if(string.IsNullOrWhiteSpace(directory)||!Path.IsPathFullyQualified(directory)||directory.StartsWith(@"\\",StringComparison.Ordinal))throw new InvalidDataException("Choose an absolute local backup folder on this PC.");
        string full=Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        foreach(string excluded in new[]{AppContext.BaseDirectory,Path.GetDirectoryName(SftpProfileSession.BootstrapPath)!}) {
            string root=Path.TrimEndingDirectorySeparator(Path.GetFullPath(excluded));
            if(full.Equals(root,StringComparison.OrdinalIgnoreCase)||full.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Choose a backup folder outside the WalletVault application and profile folders.");
        }
        if(OperatingSystem.IsWindows()&&new DriveInfo(Path.GetPathRoot(full)!).DriveType==DriveType.Network)throw new InvalidDataException("Choose a local disk or removable drive, not a network share.");
        SafePath(full);
    }
    private static void SafePath(string path)
    {
        for(string? p=Path.GetFullPath(path);p!=null;p=Path.GetDirectoryName(p)) {
            if(Path.GetFileName(p).Equals(".git",StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("A source-control folder cannot contain a profile backup.");
            if((File.Exists(p)||Directory.Exists(p))&&(File.GetAttributes(p)&FileAttributes.ReparsePoint)!=0)throw new IOException("Linked backup files and folders are not supported.");
        }
    }
    private static Bundle Read(string path)
    {
        SafePath(path);using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(file.Length is <1 or >Maximum)throw new InvalidDataException("Local SFTP backup exceeds the size limit.");
        try {
            var bundle=JsonSerializer.Deserialize<Bundle>(file)??throw new InvalidDataException("Invalid local SFTP backup.");
            if(bundle.Version!=1||bundle.Id==Guid.Empty||bundle.Configuration is not {Length:>0}||bundle.Profile is not {Length:>0})throw new InvalidDataException("Unsupported local SFTP backup.");
            RemoteProfileCrypto.ReadEnvelope(bundle.Configuration);RemoteProfileCrypto.ReadEnvelope(bundle.Profile);return bundle;
        }catch(Exception e)when(e is JsonException or FormatException or ArgumentException){throw new InvalidDataException("Invalid or damaged local SFTP backup file.",e);}
    }
    internal static DateTimeOffset? LastWritten(SftpConnectionSettings settings)
    {
        string path=Path.Combine(settings.LocalBackupDirectory,FileName(settings.LocalBackupId));
        return File.Exists(path)?File.GetLastWriteTimeUtc(path):null;
    }

    internal static void Write(SftpConnectionSettings settings,byte[] configuration,byte[] encryptedProfile)
    {
        ValidateDirectory(settings.LocalBackupDirectory);
        if(settings.LocalBackupId==Guid.Empty)throw new InvalidDataException("Local backup identity is missing.");
        Directory.CreateDirectory(settings.LocalBackupDirectory);SafePath(settings.LocalBackupDirectory);
        string path=Path.Combine(settings.LocalBackupDirectory,FileName(settings.LocalBackupId)),previous=Path.Combine(settings.LocalBackupDirectory,$"WalletVault-SFTP-{settings.LocalBackupId:N}.previous.wvsbackup");
        SafePath(path);SafePath(previous);SafePath(path+".lock");
        using var lease=new FileStream(path+".lock",FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        foreach(string existing in new[]{path,previous})if(File.Exists(existing)&&Read(existing).Id!=settings.LocalBackupId)throw new IOException("An unrelated backup already uses this filename. Choose another folder.");
        byte[] bytes=JsonSerializer.SerializeToUtf8Bytes(new Bundle(1,settings.LocalBackupId,configuration,encryptedProfile));
        if(bytes.Length>Maximum)throw new InvalidDataException("Local SFTP backup exceeds the size limit.");
        if(File.Exists(path))RemoteProfileCrypto.AtomicLocal(previous,File.ReadAllBytes(path));
        RemoteProfileCrypto.AtomicLocal(path,bytes);
        if(!CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes),SHA256.HashData(File.ReadAllBytes(path))))throw new IOException("Local backup verification failed.");
    }
    internal static async Task<(SftpConnectionSettings Settings,byte[] Snapshot)> OpenAsync(string path,string password)
    {
        var bundle=Read(path);var envelope=RemoteProfileCrypto.ReadEnvelope(bundle.Configuration);
        byte[] salt=Convert.FromBase64String(envelope.Salt),master=await RemoteProfileCrypto.DeriveAsync(password,salt),key=RemoteProfileCrypto.DomainKey(master,"bootstrap"),profileKey=RemoteProfileCrypto.DomainKey(master,"profile");
        SftpConnectionSettings? settings=null;
        try {
            byte[] configuration=RemoteProfileCrypto.OpenBootstrap(key,bundle.Configuration);
            try {settings=JsonSerializer.Deserialize<SftpConnectionSettings>(configuration)??throw new InvalidDataException("Invalid backup configuration.");}finally{CryptographicOperations.ZeroMemory(configuration);}
            settings.Validate();
            if(settings.LocalBackupId!=bundle.Id||settings.Machine!=CurrentMachine)throw new InvalidDataException("This SFTP backup belongs to another Windows PC/account. Use a full .wvbackup archive with phone recovery on another PC.");
            if(Convert.ToHexStringLower(SHA256.HashData(bundle.Profile))!=settings.HeadHash)throw new CryptographicException("Local backup profile does not match its authenticated revision.");
            byte[] plain=RemoteProfileCrypto.Open(profileKey,bundle.Profile,"profile");
            try {
                var stored=JsonSerializer.Deserialize<SftpProfileSession.StoredProfile>(plain)??throw new InvalidDataException("Invalid backup profile.");
                if(!stored.Supported()||stored.Revision!=settings.Revision||stored.Machine!=settings.Machine||stored.Profile["files"] is not JsonObject)throw new InvalidDataException("Local backup revision or PC identity is invalid.");
                return(settings,JsonSerializer.SerializeToUtf8Bytes(stored.Profile));
            }finally{CryptographicOperations.ZeroMemory(plain);}
        }catch {if(settings!=null)settings.Password=settings.PrivateKey="";throw;}
        finally {CryptographicOperations.ZeroMemory(master);CryptographicOperations.ZeroMemory(key);CryptographicOperations.ZeroMemory(profileKey);}
    }
}
