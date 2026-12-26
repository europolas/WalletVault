using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Renci.SshNet;
namespace WalletVault;

internal sealed class SftpProfileFailure(string code, string message) : IOException(message)
{
    internal string Code { get; } = code;
}

internal sealed class SftpConnectionSettings
{
    public string Host {get;set;}="";
    public int Port {get;set;}=22;
    public string User {get;set;}="walletvault";
    public string Directory {get;set;}="/profile";
    public string Fingerprint {get;set;}="";
    public string PrivateKey {get;set;}="";
    public string? ClassicalExchangeIdentity {get;set;}
    internal string ExchangeIdentity => $"{Host.ToLowerInvariant()}|{Port}|{Fingerprint.TrimEnd('=')}";
    internal bool AllowsClassicalExchange => ClassicalExchangeIdentity != null
        && StringComparer.Ordinal.Equals(ClassicalExchangeIdentity, ExchangeIdentity);
    public string Password {get;set;}="";
    public long Revision {get;set;}
    public string HeadHash {get;set;}="";
    public long RuntimeRevision {get;set;}
    public string RuntimeHash {get;set;}="";
    public string Machine {get;set;}="";
    public bool LocalCleanupPending {get;set;}
    public DateTimeOffset? RecoveryExported {get;set;}
    public bool LocalBackupEnabled {get;set;}
    public string LocalBackupDirectory {get;set;}="";
    public Guid LocalBackupId {get;set;}=Guid.NewGuid();
    public void Validate(bool allowUnpinned=false)
    {
        if(string.Equals(User?.Trim(),"root",StringComparison.OrdinalIgnoreCase)) throw new SftpProfileFailure("SFTP_ROOT_NOT_ALLOWED","The root account is not allowed. Use a dedicated SFTP account limited to one directory; Server setup instructions show how to create it.");
        if(string.IsNullOrWhiteSpace(Host)||Host.Length>253||Host.Any(char.IsControl)||Host.Any(char.IsWhiteSpace)||Uri.CheckHostName(Host)==UriHostNameType.Unknown) throw new SftpProfileFailure("SFTP_HOST_INVALID","Enter the SFTP server IP address or hostname, without a URL, path or spaces.");
        if(Port is <1 or >65535) throw new SftpProfileFailure("SFTP_PORT_INVALID","Enter an SFTP port from 1 to 65535.");
        if(string.IsNullOrWhiteSpace(User)||User.Length>128||User.Any(char.IsControl)||User.Any(char.IsWhiteSpace)) throw new SftpProfileFailure("SFTP_USER_INVALID","Enter the dedicated SFTP account name, without spaces. This is not your PC password or the server administrator account.");
        if(string.IsNullOrWhiteSpace(Directory)||!Directory.StartsWith('/')||Directory.Contains("..")||Directory.Any(char.IsControl)||Directory.Length>512) throw new SftpProfileFailure("SFTP_DIRECTORY_INVALID","Enter an absolute remote directory without '..'. With the recommended chroot recipe use /profile, not /srv/walletvault/profile.");
        if(!(allowUnpinned&&string.IsNullOrEmpty(Fingerprint))){
            try{if(Fingerprint is null||!Fingerprint.StartsWith("SHA256:")||Convert.FromBase64String(Fingerprint[7..].PadRight(44,'=')).Length!=32)throw new FormatException();}
            catch(FormatException){throw new SftpProfileFailure("SFTP_FINGERPRINT_INVALID","Enter a valid server fingerprint in SHA256:… format, or leave it blank to confirm the detected key.");}
        }
        if(string.IsNullOrEmpty(PrivateKey)&&string.IsNullOrEmpty(Password)) throw new SftpProfileFailure("SFTP_PASSWORD_REQUIRED","Choose an SSH key or enter the SFTP account password.");
    }
}
internal sealed class SftpProfileSession : IDisposable
{
    internal const string ProfileIdentityPath = "desktop/local-profile-id.json";
    internal static string BootstrapPath=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"WalletVault","sftp-storage.json");
    internal SftpConnectionSettings Settings {get;}
    // Virtual namespace identifier only: no directory is created. --memory-*
    // activates profile_fs, whose bounded buffers live in RAM and reject an
    // already existing OS path. Explicit archive exports use separate paths.
    internal string MemoryRoot {get;}=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"WalletVault","WalletVault-RAM-Namespace",Guid.NewGuid().ToString("N"));
    internal bool Connected => !faulted && !disposed && Volatile.Read(ref disposing)==0 && client.IsConnected;
    internal bool UsesHybridExchange => SftpSshPolicy.IsHybrid(client.ConnectionInfo.CurrentKeyExchangeAlgorithm);
    internal DateTimeOffset? LastVerifiedSync {get;private set;}
    internal string PublicKey => Settings.PrivateKey.Length==0?"":PublicFromPrivate(Settings.PrivateKey);
    internal string Status => Connected ? RevisionHistoryNeedsAttention?"SFTP saved · server history needs attention":LocalBackupError==null?"SFTP connected · saved":"SFTP saved · local backup needs attention" : "SFTP disconnected · locked";
    internal bool RevisionHistoryNeedsAttention {get;private set;}
    internal bool LeaseReleaseNeedsAttention {get;private set;}
    private static readonly Regex RuntimeNamePattern=new(@"^runtime-(\d{12})\.wvr$",RegexOptions.CultureInvariant);
    private static readonly Regex RevisionName=new(@"^revision-(\d{12})-[0-9a-f]{16}\.wvs$",RegexOptions.CultureInvariant);
    private readonly HashSet<string> temporaryUploads = new(StringComparer.Ordinal);
    internal string? LocalBackupError {get;private set;}
    internal DateTimeOffset? LastLocalBackup {get;private set;}
    private readonly SftpClient client;
    private readonly PrivateKeyFile? privateKeyFile;
    private readonly byte[] bootstrapKey, profileKey, salt;
    private readonly ProfileSnapshotBuffer profile=new();
    private JsonObject runtimeChanges=new(), cacheChanges=new();
    private const int CacheLimit=RemoteProfileCrypto.Maximum;
    private string CachePath=>BootstrapPath+$".{Settings.LocalBackupId:N}.cache";
    private sealed record StoredRuntime(int Version,long Revision,string PreviousHash,string ProfileHash,JsonObject Changes);
    private string RuntimePath => Remote($"runtime-{Settings.Revision:D12}.wvr");
    private string token=Guid.NewGuid().ToString("N");
    private readonly SftpOwnedLease leaseOwner;
    private bool leased, faulted, disposed;
    private string bootstrapDestination=BootstrapPath;
    private byte[]? nextBootstrapKey,nextProfileKey,nextSalt;
    private string? credentialBeforeRekey;
    private bool rekeyCommitted;
    internal static string PendingPasswordPath=>BootstrapPath+".password-change";
    internal async Task PreparePasswordChangeAsync(string oldPassword,string newPassword)
    {
        await VerifyPasswordAsync(oldPassword);
        if(System.Text.Encoding.UTF8.GetByteCount(newPassword) is <12 or >1024)throw new InvalidDataException("PC password must contain 12 to 1024 UTF-8 bytes.");
        if(nextBootstrapKey!=null)throw new InvalidOperationException("A password change is already pending.");
        nextSalt=RandomNumberGenerator.GetBytes(16);byte[] master=await RemoteProfileCrypto.DeriveAsync(newPassword,nextSalt);
        try {nextBootstrapKey=RemoteProfileCrypto.DomainKey(master,"bootstrap");nextProfileKey=RemoteProfileCrypto.DomainKey(master,"profile");credentialBeforeRekey=Snapshot()["files"]!["vault.credential"]?.GetValue<string>()??throw new InvalidDataException("Set the PC password first.");WriteNextBootstrap();}
        catch {AbortPasswordChange();throw;}
        finally {CryptographicOperations.ZeroMemory(master);}
    }
    private void WriteNextBootstrap()
    {
        byte[] plain=JsonSerializer.SerializeToUtf8Bytes(Settings);
        try{RemoteProfileCrypto.AtomicLocal(PendingPasswordPath,RemoteProfileCrypto.SealBootstrap(nextBootstrapKey!,nextSalt!,plain));}finally{CryptographicOperations.ZeroMemory(plain);}
    }
    internal void FinishPasswordChange()
    {
        if(!rekeyCommitted)throw new IOException("The new vault credential was not committed. Password was not changed.");
        try {File.Move(PendingPasswordPath,BootstrapPath,true);nextBootstrapKey!.CopyTo(bootstrapKey,0);nextProfileKey!.CopyTo(profileKey,0);nextSalt!.CopyTo(salt,0);ClearRekey();}
        catch {faulted=true;throw;}
    }
    internal void AbortPasswordChange()
    {
        if(rekeyCommitted){faulted=true;ClearRekey();return;} // Keep encrypted recovery config after an interrupted commit.
        if(nextBootstrapKey!=null&&File.Exists(PendingPasswordPath))File.Delete(PendingPasswordPath);
        ClearRekey();
    }
    private void ClearRekey(){foreach(var key in new[]{nextBootstrapKey,nextProfileKey,nextSalt})if(key!=null)CryptographicOperations.ZeroMemory(key);nextBootstrapKey=nextProfileKey=nextSalt=null;credentialBeforeRekey=null;rekeyCommitted=false;}
    internal void PromotePasswordRecovery(){if(bootstrapDestination!=PendingPasswordPath)return;File.Move(PendingPasswordPath,BootstrapPath,true);bootstrapDestination=BootstrapPath;}

    private int disposing;
    private readonly SemaphoreSlim gate=new(1,1);
    private readonly SemaphoreSlim profileGate=new(1,1);
    private sealed class ProfileOperation(SemaphoreSlim semaphore) : IDisposable
    {
        private SemaphoreSlim? owned=semaphore;
        public void Dispose()=>Interlocked.Exchange(ref owned,null)?.Release();
    }
    internal async Task<IDisposable> AcquireProfileAsync(CancellationToken cancellation=default)
    {
        await profileGate.WaitAsync(cancellation);
        try {EnsureConnected();return new ProfileOperation(profileGate);}
        catch {profileGate.Release();throw;}
    }
    private string Remote(string name)=>Settings.Directory.TrimEnd('/')+"/"+name;
    internal sealed record StoredProfile(int Version,long Revision,string PreviousHash,string Machine,JsonObject Profile)
    {
        internal const string Monitor = "desktop/address-protection.dpapi";

        // The envelope upgrade and the first monitoring write must be published
        // together. A 0.4.44 client accepts version 1 only.
        internal static int Format(JsonObject previous, JsonObject next, bool monitorWrite=false)
        {
            if (previous.ContainsKey(Monitor) && !monitorWrite && !JsonNode.DeepEquals(previous[Monitor],next[Monitor]))
                throw new InvalidDataException("A profile snapshot cannot replace address history.");
            if (next.ContainsKey(Monitor))
            {
                if (next[Monitor] is not JsonValue data || !data.TryGetValue<string>(out var text) ||
                    string.IsNullOrWhiteSpace(text)) throw new InvalidDataException("Missing address history.");
                return 2;
            }
            if (previous.ContainsKey(Monitor))
                throw new InvalidDataException("The update would discard address history.");
            return 1;
        }

        // Do not serialize a computed property into the authenticated wire format.
        internal bool Supported() => Profile?["files"] is JsonObject files && Version switch
        {
            1 => !files.ContainsKey(Monitor),
            2 => files[Monitor] is JsonValue data && data.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text),
            _ => false
        };
    }
    internal static Task<string> ProbeFingerprintAsync(SftpConnectionSettings settings)=>Task.Run(()=>{
        settings.Validate(allowUnpinned:true);
        // Reject at host-key exchange, before account authentication. No real account secret is used.
        var connection = SftpSshPolicy.Connection(settings, new PasswordAuthenticationMethod(settings.User, ""));
        using var probe=new SftpClient(connection);string? found=null;
        probe.HostKeyReceived+=(_,e)=>{found="SHA256:"+Convert.ToBase64String(SHA256.HashData(e.HostKey)).TrimEnd('=');e.CanTrust=false;};
        try{probe.Connect();}catch(Renci.SshNet.Common.SshConnectionException)when(found!=null){}
        return found??throw new IOException("Could not retrieve the server host key. Check the server address, port and connectivity.");
    });
    private SftpProfileSession(SftpConnectionSettings settings, byte[] master, byte[] salt)
    {
        Settings=settings; settings.Validate(); this.salt=salt;
        bootstrapKey=RemoteProfileCrypto.DomainKey(master,"bootstrap"); profileKey=RemoteProfileCrypto.DomainKey(master,"profile");
        if (settings.PrivateKey.Length > 0) privateKeyFile = SftpSshPolicy.ReadPrivate(settings.PrivateKey);
        AuthenticationMethod authentication = privateKeyFile == null ? new PasswordAuthenticationMethod(settings.User, settings.Password)
            : SftpSshPolicy.AuthenticateKey(settings.User, privateKeyFile);
        var connection = SftpSshPolicy.Connection(settings, authentication);
        string identity=Path.GetFileNameWithoutExtension(MigrationAnchorPath(settings));
        leaseOwner=new SftpOwnedLease(Path.Combine(OwnedLeaseDirectory,identity+".dpapi"));
        client=new SftpClient(connection) { OperationTimeout=TimeSpan.FromSeconds(20), KeepAliveInterval=TimeSpan.FromSeconds(15) };
    }
    private static void ConnectPinned(SftpClient connection, SftpConnectionSettings settings)
    {
        bool mismatch = false;
        connection.HostKeyReceived += Check;
        try { SftpSshPolicy.Connect(connection, settings); }
        catch (Renci.SshNet.Common.SshConnectionException) when (mismatch)
        { throw new SftpProfileFailure("SFTP_HOSTKEY_MISMATCH", "The server key differs from the verified fingerprint. Verify it through your server console."); }

        void Check(object? sender, Renci.SshNet.Common.HostKeyEventArgs args)
        {
            string actual = "SHA256:" + Convert.ToBase64String(SHA256.HashData(args.HostKey)).TrimEnd('=');
            args.CanTrust = CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(actual),
                Encoding.ASCII.GetBytes(settings.Fingerprint.TrimEnd('=')));
            mismatch = !args.CanTrust;
        }
    }

    internal sealed record Destination(bool Hybrid, string Directory, string[] Folders, bool HasProfile = false, IReadOnlySet<string>? ProfileFolders = null);
    internal static Task<Destination> InspectDestinationAsync(
        SftpConnectionSettings settings,bool listFolders,bool createDirectory,CancellationToken cancellation,bool markProfiles=false,bool readOnly=false)
        => Task.Run(()=>{
            settings.Validate();
            using var key=settings.PrivateKey.Length>0?SftpSshPolicy.ReadPrivate(settings.PrivateKey):null;
            AuthenticationMethod authentication=key==null?new PasswordAuthenticationMethod(settings.User,settings.Password):
                SftpSshPolicy.AuthenticateKey(settings.User,key);
            using var connection=new SftpClient(SftpSshPolicy.Connection(settings,authentication)){OperationTimeout=TimeSpan.FromSeconds(15)};
            ConnectPinned(connection,settings);
            string directory=settings.Directory;
            if(listFolders&&!connection.Exists(directory))
                directory=directory.TrimEnd('/').LastIndexOf('/') is >0 and var slash?directory[..slash]:"/";
            EnsureProfileDirectory(connection,directory,createDirectory && !listFolders,cancellation);
            if(!listFolders)
            {
                var entries = DirectoryEntries(connection, directory, cancellation);
                bool hasProfile = entries.Any(f => f.Name == "current.wvs" && f.IsRegularFile && !f.IsSymbolicLink);
                if (!readOnly)
                {
                    if (!hasProfile) EnsureEmptyProfileDirectory(connection,directory,cancellation);
                    VerifyDirectoryWritable(connection,directory);
                }
                return new Destination(SftpSshPolicy.IsHybrid(connection.ConnectionInfo.CurrentKeyExchangeAlgorithm),directory,[],hasProfile);
            }
            var entriesAtDirectory=DirectoryEntries(connection,directory,cancellation);
            var folders=entriesAtDirectory.Where(f=>f.IsDirectory&&!f.IsSymbolicLink&&f.Name is not ("." or ".."))
                .Select(f=>f.Name).Order(StringComparer.Ordinal).ToArray();
            bool hybrid=SftpSshPolicy.IsHybrid(connection.ConnectionInfo.CurrentKeyExchangeAlgorithm);
            if(!markProfiles)return new Destination(hybrid,directory,folders);
            var profiles=new HashSet<string>(StringComparer.Ordinal);
            if(ContainsProfile(entriesAtDirectory))profiles.Add(directory);
            using var scanDeadline=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            scanDeadline.CancelAfter(TimeSpan.FromSeconds(4));
            foreach(string name in folders.Take(24))
            {
                string child=directory.TrimEnd('/')+"/"+name;
                try
                {
                    if(ContainsProfile(DirectoryEntries(connection,child,scanDeadline.Token)))profiles.Add(child);
                }
                catch(OperationCanceledException)when(!cancellation.IsCancellationRequested){break;}
                catch(Renci.SshNet.Common.SshOperationTimeoutException){break;}
                catch(Exception error)when(error is Renci.SshNet.Common.SftpPermissionDeniedException or Renci.SshNet.Common.SftpPathNotFoundException or IOException){}
            }
            return new Destination(hybrid,directory,folders,ProfileFolders:profiles);

            static bool ContainsProfile(IEnumerable<Renci.SshNet.Sftp.ISftpFile> entries) =>
                entries.Any(entry=>entry.Name=="current.wvs"&&entry.IsRegularFile&&!entry.IsSymbolicLink);
        },cancellation);

    private static IReadOnlyList<Renci.SshNet.Sftp.ISftpFile> DirectoryEntries(SftpClient connection,string path,CancellationToken cancellation) =>
        ReadDirectory(connection,path,cancellation).GetAwaiter().GetResult();

    private static async Task<IReadOnlyList<Renci.SshNet.Sftp.ISftpFile>> ReadDirectory(SftpClient connection,string path,CancellationToken cancellation)
    {
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        var files=new List<Renci.SshNet.Sftp.ISftpFile>();
        await foreach(var entry in connection.ListDirectoryAsync(path,limit.Token).ConfigureAwait(false))
        {
            if(files.Count>=4096||entry.Name.Length>512)throw new IOException("The server folder listing is too large.");
            files.Add(entry);
        }
        return files;
    }

    private static void EnsureProfileDirectory(SftpClient connection,string directory,bool create,CancellationToken cancellation)
    {
        string parent="/";
        string[] parts=directory.Split('/',StringSplitOptions.RemoveEmptyEntries);
        for(int index=0;index<parts.Length;index++)
        {
            cancellation.ThrowIfCancellationRequested();
            var name=parts[index];
            if(name is "." or ".."||name.Contains('\\'))throw new IOException("Choose a regular server folder.");
            var entry=DirectoryEntries(connection,parent,cancellation).SingleOrDefault(f=>f.Name==name);
            string path=parent.TrimEnd('/')+"/"+name;
            if(entry==null&&create&&index==parts.Length-1)connection.CreateDirectory(path);
            else if(entry==null)throw new SftpProfileFailure("SFTP_DIRECTORY_MISSING","The server folder does not exist. Choose an existing parent folder before creating it.");
            else if(!entry.IsDirectory||entry.IsSymbolicLink)throw new SftpProfileFailure("SFTP_DIRECTORY_INVALID","Choose a server folder without symbolic links.");
            parent=path;
        }
    }

    private static void EnsureEmptyProfileDirectory(SftpClient connection,string directory,CancellationToken cancellation)
    {
        if(DirectoryEntries(connection,directory,cancellation).Any(f=>f.Name is not ("." or "..")))
            throw new SftpProfileFailure("SFTP_DIRECTORY_NOT_EMPTY","Choose an empty server folder. Existing files are kept.");
    }

    private static void VerifyDirectoryWritable(SftpClient connection,string directory)
    {
        string filename=directory.TrimEnd('/')+"/.walletvault-test-"+Guid.NewGuid().ToString("N");
        bool created=false;
        try { using var file=connection.Open(filename,FileMode.CreateNew,FileAccess.Write);created=true;file.WriteByte(0); }
        finally { if(created)connection.DeleteFile(filename); }
    }
    internal static async Task ConfigureAsync(string password, Action<SftpConnectionSettings> edit, bool save=true)
    {
        byte[] encrypted=File.ReadAllBytes(BootstrapPath);var header=RemoteProfileCrypto.ReadEnvelope(encrypted);byte[] salt=Convert.FromBase64String(header.Salt),master=await RemoteProfileCrypto.DeriveAsync(password,salt),key=RemoteProfileCrypto.DomainKey(master,"bootstrap");
        SftpConnectionSettings? settings=null;
        try {byte[] plain=RemoteProfileCrypto.OpenBootstrap(key,encrypted);try{settings=JsonSerializer.Deserialize<SftpConnectionSettings>(plain)!;}finally{CryptographicOperations.ZeroMemory(plain);}edit(settings);settings.Validate();if(save){byte[] updated=JsonSerializer.SerializeToUtf8Bytes(settings);try{RemoteProfileCrypto.AtomicLocal(BootstrapPath,RemoteProfileCrypto.SealBootstrap(key,salt,updated));}finally{CryptographicOperations.ZeroMemory(updated);}}}
        finally {CryptographicOperations.ZeroMemory(master);CryptographicOperations.ZeroMemory(key);if(settings!=null)settings.PrivateKey=settings.Password="";}
    }
    internal static async Task<SftpProfileSession> StartRecoveryDestinationAsync(string password)
    {
        SftpConnectionSettings? settings=null;
        await ConfigureAsync(password,s=>settings=JsonSerializer.Deserialize<SftpConnectionSettings>(JsonSerializer.Serialize(s)),false);
        settings!.Revision=0;settings.HeadHash="";settings.RuntimeRevision=0;settings.RuntimeHash="";settings.LocalCleanupPending=false;settings.RecoveryExported=null;settings.LocalBackupId=Guid.NewGuid();
        // Connection material only, not a profile copy. Retain the previous encrypted config for recovery.
        RemoteProfileCrypto.AtomicLocal(BootstrapPath+".previous",File.ReadAllBytes(BootstrapPath));
        return await CreateAsync(settings,password,Encoding.UTF8.GetBytes("{\"files\":{}}"));
    }
    internal static async Task<SftpProfileSession> OpenAsync(string password, CancellationToken cancellation=default, bool pendingPassword=false)
    {
        byte[] envelope=File.ReadAllBytes(pendingPassword?PendingPasswordPath:BootstrapPath); var header=RemoteProfileCrypto.ReadEnvelope(envelope); byte[] salt=Convert.FromBase64String(header.Salt);
        byte[] master=await RemoteProfileCrypto.DeriveAsync(password,salt,cancellation), key=RemoteProfileCrypto.DomainKey(master,"bootstrap");
        SftpProfileSession? session=null;
        try { byte[] plain=RemoteProfileCrypto.OpenBootstrap(key,envelope); SftpConnectionSettings settings; try { settings=JsonSerializer.Deserialize<SftpConnectionSettings>(plain)!; } finally { CryptographicOperations.ZeroMemory(plain); }
            session=new(settings,master,salt){bootstrapDestination=pendingPassword?PendingPasswordPath:BootstrapPath};
            await Task.Run(()=>session.Connect(false,cancellation:cancellation),cancellation); return session; }
        catch { session?.Dispose(); throw; }
        finally { CryptographicOperations.ZeroMemory(master);CryptographicOperations.ZeroMemory(key); }
    }
    internal static async Task<SftpProfileSession> CreateAsync(SftpConnectionSettings settings,string password,byte[] snapshot,CancellationToken cancellation=default,
        bool migrating=false,bool createDirectory=false,IProgress<int>? stages=null)
    {
        byte[] salt=RandomNumberGenerator.GetBytes(16), master=await RemoteProfileCrypto.DeriveAsync(password,salt,cancellation);
        SftpProfileSession? session=null;
        try {
            settings.Machine=Environment.UserDomainName+"\\"+Environment.UserName+"@"+Environment.MachineName;
            session=new(settings,master,salt);
            if(migrating)session.bootstrapDestination=BootstrapPath+".move-"+Guid.NewGuid().ToString("N");
            await Task.Run(()=>session.Connect(true,migrating,createDirectory,cancellation),cancellation);
            stages?.Report(1);
            await session.CommitAsync(JsonNode.Parse(snapshot)!.AsObject(),cancellation,stages,cause:migrating?"profile_move":"profile_create");
            return session;
        }
        catch { session?.Dispose();throw; }
        finally {CryptographicOperations.ZeroMemory(master);}
    }
    internal static async Task<SftpProfileSession> ReplaceOwnedAsync(SftpConnectionSettings destination,
        string password, byte[] snapshot, CancellationToken cancellation, IProgress<int>? stages,
        Func<long,long,DateTime,Task<bool>>? confirm=null)
    {
        string anchor=MigrationAnchorPath(destination);
        byte[] salt=[],master=[];
        SftpProfileSession? session = null;
        try
        {
            SftpConnectionSettings? saved=null;
            foreach(string bootstrap in new[]{BootstrapPath,anchor})
            {
                if(!File.Exists(bootstrap))continue;
                byte[] envelope=File.ReadAllBytes(bootstrap);
                salt=Convert.FromBase64String(RemoteProfileCrypto.ReadEnvelope(envelope).Salt);
                CryptographicOperations.ZeroMemory(master);
                master=await RemoteProfileCrypto.DeriveAsync(password,salt,cancellation);
                byte[] key=RemoteProfileCrypto.DomainKey(master,"bootstrap");
                byte[]? plain=null;
                try
                {
                    plain=RemoteProfileCrypto.OpenBootstrap(key,envelope);
                    var candidate=JsonSerializer.Deserialize<SftpConnectionSettings>(plain);
                    if(candidate!=null&&MigrationAnchorPath(candidate)==anchor)
                    {
                        saved=candidate;
                        break;
                    }
                }
                catch(CryptographicException) { }
                finally
                {
                    if(plain!=null)CryptographicOperations.ZeroMemory(plain);
                    CryptographicOperations.ZeroMemory(key);
                }
            }
            if(saved==null)throw DestinationNotOwned();

            saved.PrivateKey = destination.PrivateKey;
            saved.Password = destination.Password;
            saved.ClassicalExchangeIdentity = destination.ClassicalExchangeIdentity;
            saved.LocalCleanupPending = false;
            session = new(saved, master, salt) { bootstrapDestination = BootstrapPath + ".move-" + Guid.NewGuid().ToString("N") };
            await Task.Run(() => session.Connect(false, cancellation: cancellation, replacing: true), cancellation);
            var proposed = JsonNode.Parse(snapshot)!.AsObject();
            var local = proposed["files"]!;
            var remote = session.Snapshot()["files"]!;
            if (Identity(local, ProfileIdentityPath) is not {} id || id != Identity(remote, ProfileIdentityPath)
                || Identity(local, "vault.credential") is not {} credential || credential != Identity(remote, "vault.credential"))
                throw DestinationNotOwned();

            if(confirm!=null)
            {
                var info=await session.client.GetAttributesAsync(session.Remote("current.wvs"),cancellation);
                if(!await confirm(saved.Revision,info.Size,info.LastWriteTimeUtc))throw new OperationCanceledException();
                cancellation.ThrowIfCancellationRequested();
            }
            // The authenticated head must still match the locally remembered hashes.
            // Keep the old anchor until the regular migration activation step.
            session.PersistBootstrap();
            stages?.Report(1);
            await session.CommitAsync(proposed, cancellation, stages, cause: "profile_move");
            stages?.Report(3);
            return session;
        }
        catch { session?.Dispose(); throw; }
        finally { CryptographicOperations.ZeroMemory(master); }

        static Guid? Identity(JsonNode files, string path)
        {
            if (files[path] is not JsonValue json || !json.TryGetValue<string>(out string? encoded) || encoded.Length > 16384)
                return null;
            byte[] payload = Convert.FromBase64String(encoded);
            try
            {
                using var document = JsonDocument.Parse(payload);
                return document.RootElement.TryGetProperty("id", out var value) && value.TryGetGuid(out var id) ? id : null;
            }
            finally { CryptographicOperations.ZeroMemory(payload); }
        }

        static SftpProfileFailure DestinationNotOwned() => new("SFTP_PROFILE_NOT_OWNED",
            "The existing server copy could not be matched to this WalletVault profile. Choose an empty server folder.");
    }

    internal static string MigrationAnchorDirectory => BootstrapPath+".migration-anchors";
    internal static string OwnedLeaseDirectory => BootstrapPath+".owned-leases";

    private static string MigrationAnchorPath(SftpConnectionSettings settings)
    {
        byte[] identity=JsonSerializer.SerializeToUtf8Bytes(new[]
        {
            settings.Host.ToLowerInvariant(),settings.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            settings.User,settings.Directory.TrimEnd('/'),settings.Fingerprint.TrimEnd('=')
        });
        return Path.Combine(MigrationAnchorDirectory,Hash(identity)+".json");
    }

    internal void RememberMigrationAnchor(CancellationToken cancellation=default)
    {
        gate.Wait(cancellation);
        try
        {
            EnsureConnected();
            // The destination provides fresh SFTP account credentials on a later
            // move. The older anchor retains only identity and integrity metadata.
            var metadata=new SftpConnectionSettings
            {
                Host=Settings.Host,Port=Settings.Port,User=Settings.User,Directory=Settings.Directory,
                Fingerprint=Settings.Fingerprint,ClassicalExchangeIdentity=Settings.ClassicalExchangeIdentity,
                Revision=Settings.Revision,HeadHash=Settings.HeadHash,Machine=Settings.Machine,
                RuntimeRevision=Settings.RuntimeRevision,RuntimeHash=Settings.RuntimeHash,
                LocalBackupEnabled=Settings.LocalBackupEnabled,LocalBackupDirectory=Settings.LocalBackupDirectory,
                LocalBackupId=Settings.LocalBackupId,RecoveryExported=Settings.RecoveryExported,
            };
            byte[] plain=JsonSerializer.SerializeToUtf8Bytes(metadata);
            try
            {
                RemoteProfileCrypto.AtomicLocal(MigrationAnchorPath(Settings),
                    RemoteProfileCrypto.SealBootstrap(bootstrapKey,salt,plain),trackSave:false);
            }
            finally{CryptographicOperations.ZeroMemory(plain);}
        }
        finally{gate.Release();}
    }

    internal sealed record StaleLease(string Token,DateTime ModifiedUtc);
    private static readonly TimeSpan MinimumStaleLeaseAge=TimeSpan.FromMinutes(10);

    internal static async Task<StaleLease?> StaleLeaseAsync(string password,StaleLease? confirmed=null,
        CancellationToken cancellation=default)
    {
        byte[] envelope=File.ReadAllBytes(BootstrapPath);
        byte[] salt=Convert.FromBase64String(RemoteProfileCrypto.ReadEnvelope(envelope).Salt);
        byte[] master=await RemoteProfileCrypto.DeriveAsync(password,salt,cancellation);
        byte[] key=RemoteProfileCrypto.DomainKey(master,"bootstrap");
        try
        {
            byte[] plain=RemoteProfileCrypto.OpenBootstrap(key,envelope);
            SftpConnectionSettings settings;
            try{settings=JsonSerializer.Deserialize<SftpConnectionSettings>(plain)??throw new InvalidDataException("Invalid SFTP configuration.");}
            finally{CryptographicOperations.ZeroMemory(plain);}
            using var session=new SftpProfileSession(settings,master,salt);
            return await Task.Run(()=>session.InspectStaleLease(confirmed,cancellation),cancellation);
        }
        finally{CryptographicOperations.ZeroMemory(key);CryptographicOperations.ZeroMemory(master);}
    }

    private StaleLease? InspectStaleLease(StaleLease? confirmed,CancellationToken cancellation)
    {
        ConnectPinned(client,Settings);
        EnsureProfileDirectory(client,Settings.Directory,false,cancellation);
        string path=Remote("session.lock");
        StaleLease? CurrentLease()
        {
            var entry=DirectoryEntries(client,Settings.Directory,cancellation).SingleOrDefault(item=>item.Name=="session.lock");
            if(entry==null)return null;
            if(!entry.IsRegularFile||entry.IsSymbolicLink||entry.Length!=32)
                throw InvalidLease();
            string owner=ReadLease();
            if(!Guid.TryParseExact(owner,"N",out _))throw InvalidLease();
            DateTime lastWrite=entry.LastWriteTimeUtc;
            return new(owner,lastWrite);
        }
        var candidate=CurrentLease();
        if(confirmed==null||candidate==null)return candidate;
        if(DateTime.UtcNow-candidate.ModifiedUtc<MinimumStaleLeaseAge)
            throw new SftpProfileFailure("SFTP_SESSION_IN_USE",$"Clear stale lock is available after {FluentTheme.FormatDateTime(candidate.ModifiedUtc.Add(MinimumStaleLeaseAge))}.");
        if(confirmed!=candidate)throw new SftpProfileFailure("SFTP_SESSION_IN_USE","The server lock changed. Inspect it again before attempting recovery.");
        byte[] encrypted=ReadBounded(Remote("current.wvs"),cancellation:cancellation);
        byte[] plain=RemoteProfileCrypto.Open(profileKey,encrypted,"profile");
        try
        {
            var stored=JsonSerializer.Deserialize<StoredProfile>(plain);
            bool original=stored?.Revision==Settings.Revision&&Hash(encrypted)==Settings.HeadHash;
            bool next=stored?.Revision==Settings.Revision+1&&stored.PreviousHash==Settings.HeadHash;
            if(stored==null||!stored.Supported()||(!original&&!next)||stored.Machine!=LocalSftpBackup.CurrentMachine||stored.Machine!=Settings.Machine)
                throw new SftpProfileFailure("SFTP_PROFILE_NOT_OWNED","The server profile must match this Windows account and the saved revision before clearing its lock.");
        }
        finally{CryptographicOperations.ZeroMemory(plain);}
        using var barrier=new ProfileHeadLock(this);
        if(CurrentLease()!=confirmed)throw new SftpProfileFailure("SFTP_SESSION_IN_USE","The server lock changed. Inspect it again before attempting recovery.");
        cancellation.ThrowIfCancellationRequested();
        string quarantine=Remote("session.lock.stale-"+Guid.NewGuid().ToString("N"));
        client.RenameFile(path,quarantine);
        if(Encoding.ASCII.GetString(ReadBounded(quarantine,128))!=confirmed.Token)
        {
            if(!client.Exists(path))client.RenameFile(quarantine,path);
            throw new SftpProfileFailure("SFTP_SESSION_IN_USE","The server lock changed during recovery. Close all sessions and inspect the server before retrying.");
        }
        return candidate;

        static SftpProfileFailure InvalidLease()=>new("SFTP_SESSION_IN_USE","The server lock is not a standard WalletVault lock. Use the server recovery guide to inspect it.");
    }

    internal sealed record ExistingProfile(long Revision, DateTime ModifiedUtc, long Bytes, string Hash);
    internal static async Task<(SftpProfileSession Session, ExistingProfile Info)> ConnectExistingAsync(
        SftpConnectionSettings settings,string password,ExistingProfile? confirmed,CancellationToken cancellation)
    {
        settings.Validate();
        using var keyFile=settings.PrivateKey.Length>0?SftpSshPolicy.ReadPrivate(settings.PrivateKey):null;
        AuthenticationMethod authentication=keyFile==null?new PasswordAuthenticationMethod(settings.User,settings.Password):
            SftpSshPolicy.AuthenticateKey(settings.User,keyFile);
        using var connection=new SftpClient(SftpSshPolicy.Connection(settings,authentication)){OperationTimeout=TimeSpan.FromSeconds(20)};
        string path=settings.Directory.TrimEnd('/')+"/current.wvs";
        var (entry, encrypted)=await Task.Run(()=>
        {
            ConnectPinned(connection,settings);
            EnsureProfileDirectory(connection,settings.Directory,false,cancellation);
            var file=DirectoryEntries(connection,settings.Directory,cancellation).SingleOrDefault(item=>item.Name=="current.wvs");
            if(file is not {IsRegularFile:true,IsSymbolicLink:false} || file.Length is <1 or >RemoteProfileCrypto.Maximum*2)
                throw new SftpProfileFailure("SFTP_DIRECTORY_MISSING","This folder does not contain a readable WalletVault profile (current.wvs).");
            var buffer=new byte[(int)file.Length];
            using var output=new MemoryStream(buffer,0,buffer.Length,writable:true,publiclyVisible:false);
            connection.DownloadFileAsync(path,output,cancellation).GetAwaiter().GetResult();
            if(output.Position!=buffer.Length)throw new IOException("The server profile changed. Test again.");
            return (file,buffer);
        },cancellation);
        byte[] salt=Convert.FromBase64String(RemoteProfileCrypto.ReadEnvelope(encrypted).Salt);
        byte[] master=await RemoteProfileCrypto.DeriveAsync(password,salt,cancellation);
        SftpProfileSession? session=null;
        try
        {
            // The profile password authenticates the envelope before any preview
            // metadata is trusted or a local bootstrap is persisted.
            session=new(settings,master,salt){bootstrapDestination=BootstrapPath+".move-"+Guid.NewGuid().ToString("N")};
            byte[] plain=RemoteProfileCrypto.Open(session.profileKey,encrypted,"profile");
            try
            {
                var stored=JsonSerializer.Deserialize<StoredProfile>(plain);
                if(stored is not {Revision:>0}||!stored.Supported()||stored.Profile["files"]?["vault.credential"]==null)
                    throw new InvalidDataException("This server file does not contain a configured WalletVault profile.");
                if(stored.Machine!=LocalSftpBackup.CurrentMachine)
                    throw new SftpProfileFailure("SFTP_PROFILE_NOT_OWNED","This working profile belongs to another Windows PC or account. Restore a full backup on this PC.");
                var info=new ExistingProfile(stored.Revision,entry.LastWriteTimeUtc,entry.Length,Hash(encrypted));
                if(confirmed==null)return (session,info);
                if(confirmed!=info)throw new IOException("The server copy changed. Test the connection and review the new revision.");
                settings.Revision=stored.Revision;
                settings.HeadHash=info.Hash;
                settings.Machine=stored.Machine;
                await Task.Run(()=>session.Connect(false,cancellation:cancellation,replacing:true,reconnecting:true),cancellation);
                session.PersistBootstrap();
                return (session,info);
            }
            finally{CryptographicOperations.ZeroMemory(plain);}
        }
        catch {session?.Dispose();throw;}
        finally{CryptographicOperations.ZeroMemory(master);}
    }

    internal static async Task VerifyConnectionRevisionAsync(SftpConnectionSettings settings,string password,CancellationToken cancellation)
    {
        long revision=settings.Revision;
        string hash=settings.HeadHash;
        var (session, info)=await ConnectExistingAsync(settings,password,null,cancellation);
        using(session)
        {
            if(info.Revision!=revision || !string.Equals(info.Hash,hash,StringComparison.Ordinal))
                throw new SftpProfileFailure("SFTP_PROFILE_NOT_OWNED","The server profile does not match the last verified revision. The saved connection was kept.");
        }
    }

    private void Connect(bool create,bool migrating=false,bool createDirectory=false,CancellationToken cancellation=default, bool replacing=false,bool reconnecting=false)
    {
        ConnectPinned(client, Settings);
        if(migrating || replacing)
        {
            EnsureProfileDirectory(client,Settings.Directory,createDirectory,cancellation);
            if (!replacing) EnsureEmptyProfileDirectory(client,Settings.Directory,cancellation);
        }
        if(!client.Exists(Settings.Directory)) throw new SftpProfileFailure("SFTP_DIRECTORY_MISSING","Remote directory does not exist. Use Server setup instructions first.");
        if (replacing)
        {
            var entry=DirectoryEntries(client,Settings.Directory,cancellation).SingleOrDefault(item=>item.Name=="current.wvs");
            if(entry==null||!entry.IsRegularFile||entry.IsSymbolicLink)
                throw new SftpProfileFailure("SFTP_PROFILE_NOT_OWNED","The existing server copy is missing or is not a regular file.");
        }
        if(create&&client.Exists(Remote("current.wvs"))) throw new IOException("A remote profile already exists. It has not been overwritten. Open its original SFTP configuration or use an empty directory.");
        bool resumeOwnLease = false;
        string lockPath = Remote("session.lock");
        if (client.Exists(lockPath))
        {
            if (create || replacing) throw SessionInUse();
            var entry = DirectoryEntries(client, Settings.Directory, cancellation).SingleOrDefault(item=>item.Name=="session.lock");
            if (entry is not {IsRegularFile:true, IsSymbolicLink:false, Length:32}) throw SessionInUse();
            string previous = ReadLease();
            if (!leaseOwner.IsAbandoned(previous)) throw SessionInUse();
            token = previous;
            resumeOwnLease = true;
        }
        else
        {
            leaseOwner.Remember(token);
            try
            {
                using var lease=client.Open(lockPath,FileMode.CreateNew,FileAccess.Write);
                leased=true;
                lease.Write(Encoding.ASCII.GetBytes(token));
                lease.Flush();
            }
            catch (Renci.SshNet.Common.SshException error) when (error is not Renci.SshNet.Common.SftpPermissionDeniedException && client.Exists(lockPath))
            { throw SessionInUse(); }
        }
        if(!create) {
            byte[] encrypted=ReadBounded(Remote("current.wvs"),cancellation:cancellation); string hash=Hash(encrypted);
            byte[] plain=RemoteProfileCrypto.Open(profileKey,encrypted,"profile");
            try {
                var stored=JsonSerializer.Deserialize<StoredProfile>(plain)??throw new InvalidDataException("Invalid profile.");
                bool next = !replacing && stored.Revision==Settings.Revision+1 && stored.PreviousHash==Settings.HeadHash;
                if(!stored.Supported() || !next && (stored.Revision!=Settings.Revision || hash!=Settings.HeadHash))
                    throw new InvalidDataException("Remote profile differs from the last saved revision. Automatic rollback or adoption is blocked; use independent recovery.");
                if(stored.Machine!=Settings.Machine || Settings.Machine!=LocalSftpBackup.CurrentMachine)
                    throw new InvalidDataException("This active profile is bound to another Windows device/account. Restore an independent full backup on a new device.");
                if (resumeOwnLease)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (ReadLease()!=token) throw SessionInUse();
                    leaseOwner.Remember(token);
                    leased=true;
                }
                if(next){Settings.Revision=stored.Revision;Settings.HeadHash=hash;ClearRuntimeAnchor();PersistBootstrap();}
                ReadRuntime(stored.Profile, cancellation, allowAdoption: !replacing, reconnecting:reconnecting);
                ReadCache(stored.Profile);
                profile.Replace(stored.Profile);
                LastVerifiedSync=DateTimeOffset.UtcNow;
                if(Settings.LocalBackupEnabled)LastLocalBackup=LocalSftpBackup.LastWritten(Settings);
                if (!replacing || reconnecting) PruneStaleLocks(cancellation);
                if (!replacing) PruneRevisions();
            } finally { CryptographicOperations.ZeroMemory(plain); }
        }
    }
    private static SftpProfileFailure SessionInUse()=>new("SFTP_SESSION_IN_USE",
        "Another session owns this SFTP profile, or its previous session ended unexpectedly. Close the other session; see Server setup instructions for safe stale-lock recovery.");

    private void PruneStaleLocks(CancellationToken cancellation)
    {
        try
        {
            foreach(var file in DirectoryEntries(client,Settings.Directory,cancellation))
                if(file.IsRegularFile&&!file.IsSymbolicLink&&file.Length==32&&
                    file.Name.StartsWith("session.lock.stale-",StringComparison.Ordinal)&&file.Name.Length==51&&
                    Guid.TryParseExact(file.Name[19..],"N",out _))
                    client.DeleteFile(file.FullName);
        }
        catch(Exception error)when(error is IOException or Renci.SshNet.Common.SshException or OperationCanceledException) { }
    }

    internal JsonObject Snapshot() { EnsureConnected(); return profile.Read(); }
    internal Task CommitAsync(JsonObject snapshot,CancellationToken cancellation=default,IProgress<int>? stages=null,
        string cause="profile_change",bool runtimeCheckpoint=false,Guid? operationId=null) =>
        CommitSnapshotAsync(snapshot,cancellation,stages,cause,runtimeCheckpoint,operationId,false);

    private async Task CommitSnapshotAsync(JsonObject snapshot,CancellationToken cancellation,IProgress<int>? stages,
        string cause,bool runtimeCheckpoint,Guid? operationId,bool monitorWrite)
    {
        await gate.WaitAsync(cancellation);
        try { EnsureConnected(); await Task.Run(()=>Commit(snapshot,cancellation,stages,cause,runtimeCheckpoint,operationId,monitorWrite),cancellation); }
        catch(OperationCanceledException) when(cancellation.IsCancellationRequested) { throw; }
        catch { faulted=true; throw; }
        finally { gate.Release(); }
    }

    private void Commit(JsonObject snapshot,CancellationToken cancellation,IProgress<int>? stages,string cause,bool runtimeCheckpoint,Guid? operationId,bool monitorWrite)
    {
        cancellation.ThrowIfCancellationRequested();
        var previous=profile.Read()["files"]!.AsObject();
        var next=snapshot["files"]!.AsObject();
        int format=StoredProfile.Format(previous,next,monitorWrite);
        var changed=previous.Select(p=>p.Key).Concat(next.Select(p=>p.Key)).Distinct(StringComparer.Ordinal)
            .Where(name=>!JsonNode.DeepEquals(previous[name],next[name])).ToArray();
        if(Settings.Revision>0&&changed.Length==0)return;
        if(Settings.Revision>0&&cause!="profile_move"&&changed.All(name=>ProfileSaveReceipt.IsRuntimeFile(name)||
                runtimeCheckpoint&&IsProtectedCheckpoint(name)))
        {
            var durable=changed.Where(name=>!ProfileSaveReceipt.IsCacheFile(name)).ToArray();
            if(durable.Length>0)WriteRuntime(durable,next,cause,cancellation);
            var caches=changed.Where(ProfileSaveReceipt.IsCacheFile).ToArray();
            if(caches.Length>0)WriteCache(caches,next);
            profile.Replace(snapshot);
            return;
        }

        long revision=checked(Settings.Revision+1);
        long? bytes=null;
        int? removed=null;
        string? failure=null;
        using var saving=ProfileSaveState.Begin();
        try
        {
            CheckWriteHead(cancellation);
            byte[] plain=JsonSerializer.SerializeToUtf8Bytes(new StoredProfile(format,revision,Settings.HeadHash,Settings.Machine,snapshot));
            bool useNext=nextBootstrapKey!=null&&(rekeyCommitted||next["vault.credential"]?.GetValue<string>()!=credentialBeforeRekey);
            byte[] encrypted;
            try { encrypted=RemoteProfileCrypto.Seal(useNext?nextProfileKey!:profileKey,useNext?nextSalt!:salt,plain,"profile"); }
            finally { CryptographicOperations.ZeroMemory(plain); }
            bytes=encrypted.Length;
            string hash=Publish(Remote("current.wvs"),encrypted,Settings.Revision>0,cancellation,stages,
                () => { if(useNext)rekeyCommitted=true; });
            Settings.Revision=revision; Settings.HeadHash=hash; ClearRuntimeAnchor(); PersistBootstrap();
            ClearCache();
            profile.Replace(snapshot);
            LastVerifiedSync=DateTimeOffset.UtcNow;
            stages?.Report(3);
            removed=PruneRevisions();
            SaveLocalBackup(encrypted);
            saving.Complete();
        }
        catch(Exception error) when(error is not OutOfMemoryException)
        {
            failure=ProfileSaveAudit.FailureCode(error);
            throw;
        }
        finally
        {
            ProfileSaveAudit.Record(new(DateTimeOffset.UtcNow,cause,Settings.Host,Settings.Directory,revision,bytes,
                failure,removed,RevisionHistoryNeedsAttention,LocalBackupError!=null,operationId));
        }
    }

    // Atomic mkdir is also the registry's server-side write barrier. Keep the
    // critical section short. Never remove a lock acquired by another process.
    private sealed class ProfileHeadLock : IDisposable
    {
        private readonly SftpClient connection;
        private readonly string path;
        internal ProfileHeadLock(SftpProfileSession session)
        {
            connection=session.client;
            path=session.Remote(".walletvault-head.lock");
            connection.CreateDirectory(path);
        }
        public void Dispose()=>connection.DeleteDirectory(path);
    }

    private void CheckWriteHead(CancellationToken cancellation)
    {
        if(ReadLease()!=token)throw new IOException("SFTP session lock changed. Profile is locked.");
        if(Settings.Revision>0&&Hash(ReadBounded(Remote("current.wvs"),cancellation:cancellation))!=Settings.HeadHash)
            throw new IOException("Remote profile changed. Refusing to overwrite it.");
    }

    private string Publish(string destination,byte[] encrypted,bool replace,CancellationToken cancellation,
        IProgress<int>? stages=null,Action? publishing=null)
    {
        string hash=Hash(encrypted),stage=Remote("upload-"+Guid.NewGuid().ToString("N")+".tmp");
        WriteStaged(stage,encrypted);
        try
        {
            stages?.Report(2);
            if(Hash(ReadBounded(stage,cancellation:cancellation))!=hash)
                throw new IOException("Remote upload verification failed.");
            cancellation.ThrowIfCancellationRequested();
            using var barrier=destination==Remote("current.wvs") ? new ProfileHeadLock(this) : null;
            if(barrier!=null)CheckWriteHead(cancellation);
            if(ReadLease()!=token)throw new IOException("SFTP session lock changed before publish. Profile is locked.");
            publishing?.Invoke();
            client.RenameFile(stage,destination,replace);
        }
        finally { CleanStaged(stage); }
        if(Hash(ReadBounded(destination))!=hash)throw new IOException("Remote commit verification failed.");
        return hash;
    }

    private void ClearRuntimeAnchor()
    {
        Settings.RuntimeRevision=0;
        Settings.RuntimeHash="";
        runtimeChanges=new();
    }

    private void ReadCache(JsonObject snapshot)
    {
        try
        {
            if(!File.Exists(CachePath)||new FileInfo(CachePath).Length>CacheLimit*2L)return;
            byte[] plain=RemoteProfileCrypto.Open(profileKey,File.ReadAllBytes(CachePath),"cache");
            try
            {
                var cached=JsonSerializer.Deserialize<StoredRuntime>(plain);
                if(cached is not {Version:1,Changes:not null}||cached.ProfileHash!=Settings.HeadHash||
                    cached.Changes.Any(p=>!ProfileSaveReceipt.IsCacheFile(p.Key)||p.Value!=null&&(p.Value is not JsonValue value||!value.TryGetValue<string>(out _))))return;
                var files=snapshot["files"]!.AsObject();
                foreach(var (name,value) in cached.Changes)
                    if(value==null) files.Remove(name); else files[name]=value.DeepClone();
                cacheChanges=cached.Changes;
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        catch(Exception error) when(error is IOException or UnauthorizedAccessException or CryptographicException or JsonException or FormatException or ArgumentException) { }
    }

    private void WriteCache(string[] changed,JsonObject files)
    {
        var updates=cacheChanges.DeepClone().AsObject();
        foreach(string name in changed)updates[name]=files[name]?.DeepClone();
        byte[] plain=JsonSerializer.SerializeToUtf8Bytes(new StoredRuntime(1,0,"",Settings.HeadHash,updates));
        try
        {
            if(plain.Length>CacheLimit){ClearCache();return;}
            RemoteProfileCrypto.AtomicLocal(CachePath,RemoteProfileCrypto.Seal(profileKey,salt,plain,"cache"),trackSave:false);
            cacheChanges=updates;
        }
        catch(Exception error) when(error is IOException or UnauthorizedAccessException or CryptographicException)
        {
            // Optional cache loss must not lock a healthy profile or break approval.
            // Retain the newest values in RAM while the profile remains unlocked.
            cacheChanges=updates;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private void ClearCache()
    {
        cacheChanges=new();
        try { File.Delete(CachePath); }
        catch(Exception error) when(error is IOException or UnauthorizedAccessException) { }
    }

    private void ReadRuntime(JsonObject snapshot,CancellationToken cancellation,bool allowAdoption=true,bool reconnecting=false)
    {
        if(!client.Exists(RuntimePath))
        {
            if(Settings.RuntimeRevision>0)throw new IOException("The verified SFTP activity state is missing.");
            return;
        }
        byte[] encrypted=ReadBounded(RuntimePath,cancellation:cancellation);
        string hash=Hash(encrypted);
        byte[] plain=RemoteProfileCrypto.Open(profileKey,encrypted,"runtime");
        try
        {
            var stored=JsonSerializer.Deserialize<StoredRuntime>(plain);
            if(stored is not {Version:1,Changes:not null}||stored.ProfileHash!=Settings.HeadHash||
                stored.Changes.Any(p=>!(ProfileSaveReceipt.IsRuntimeFile(p.Key)||IsProtectedCheckpoint(p.Key))||
                    p.Value!=null&&(p.Value is not JsonValue value||!value.TryGetValue<string>(out _))))
                throw new InvalidDataException("Invalid SFTP activity state.");
            if((allowAdoption && stored.Revision==Settings.RuntimeRevision+1&&stored.PreviousHash==Settings.RuntimeHash)||
                (reconnecting&&stored.Revision>0))
            {
                Settings.RuntimeRevision=stored.Revision;
                Settings.RuntimeHash=hash;
                PersistBootstrap();
            }
            if(stored.Revision!=Settings.RuntimeRevision||hash!=Settings.RuntimeHash)
                throw new InvalidDataException("SFTP activity state changed. Automatic rollback is blocked.");
            var files=snapshot["files"]!.AsObject();
            foreach(var (name,value) in stored.Changes)
                if(value==null) files.Remove(name); else files[name]=value.DeepClone();
            runtimeChanges=stored.Changes;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private static bool IsProtectedCheckpoint(string name) => name is "pc-protection.json" or "pc-mode-switch.json";

    private void WriteRuntime(string[] changed,JsonObject files,string cause,CancellationToken cancellation)
    {
        long revision=checked(Settings.RuntimeRevision+1);
        long? bytes=null;
        string? failure=null;
        try
        {
            WriteVerifiedRuntime();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            failure=ProfileSaveAudit.FailureCode(error);
            throw;
        }
        finally
        {
            ProfileSaveAudit.Record(new(DateTimeOffset.UtcNow,cause,Settings.Host,Settings.Directory,revision,bytes,
                failure,Runtime:true));
        }

        void WriteVerifiedRuntime()
        {
        if(ReadLease()!=token)throw new IOException("SFTP session lock changed. Profile is locked.");
        // Acknowledge protocol counters and payment journals only after durable,
        // authenticated readback. This file does not create a profile revision.
        bool exists=client.Exists(RuntimePath);
        if(exists!=(Settings.RuntimeRevision>0)||exists&&
            Hash(ReadBounded(RuntimePath,cancellation:cancellation))!=Settings.RuntimeHash)
            throw new IOException("SFTP activity state changed. Refusing to overwrite it.");
        // Upgrade the local configuration before the first separate state
        // write, including the crash window before its anchor is acknowledged.
        if(!exists)PersistBootstrap();
        var updates=runtimeChanges.DeepClone().AsObject();
        foreach(string name in changed)updates[name]=files[name]?.DeepClone();
        byte[] plain=JsonSerializer.SerializeToUtf8Bytes(new StoredRuntime(1,revision,Settings.RuntimeHash,Settings.HeadHash,updates));
        try
        {
            byte[] encrypted=RemoteProfileCrypto.Seal(profileKey,salt,plain,"runtime");
            bytes=encrypted.Length;
            string hash=Publish(RuntimePath,encrypted,exists,cancellation);
            Settings.RuntimeRevision=revision;
            Settings.RuntimeHash=hash;
            PersistBootstrap();
            runtimeChanges=updates;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
        }
    }

    private int PruneRevisions()
    {
        int removed=0;
        RevisionHistoryNeedsAttention=false;
        try
        {
            if(ReadLease()!=token)throw new IOException("SFTP session ownership changed.");
            foreach(var file in client.ListDirectory(Settings.Directory))
            {
                if(file.IsSymbolicLink||!file.IsRegularFile)continue;
                var history=RevisionName.Match(file.Name);
                var runtime=RuntimeNamePattern.Match(file.Name);
                if(history.Success&&long.TryParse(history.Groups[1].Value,out long historyRevision)&&historyRevision<=Settings.Revision)
                {
                    client.DeleteFile(Remote(file.Name));
                    removed++;
                }
                else if(runtime.Success&&long.TryParse(runtime.Groups[1].Value,out long runtimeRevision)&&runtimeRevision<Settings.Revision)
                    client.DeleteFile(Remote(file.Name));
            }
        }
        catch(Exception e)when(e is IOException or Renci.SshNet.Common.SshException or System.Net.Sockets.SocketException)
        {RevisionHistoryNeedsAttention=true;}
        return removed;
    }

    private void WriteStaged(string stage,byte[] encrypted)
    {
        try
        {
            using var stream=client.Open(stage,FileMode.CreateNew,FileAccess.Write);
            temporaryUploads.Add(stage);
            stream.Write(encrypted);
            stream.Flush();
        }
        catch { CleanStaged(stage); throw; }
    }
    private void CleanStaged(string stage)
    {
        if(!temporaryUploads.Contains(stage))return;
        try
        {
            if(client.Exists(stage))client.DeleteFile(stage);
            temporaryUploads.Remove(stage);
        }
        catch(Exception e)when(e is IOException or Renci.SshNet.Common.SshException or System.Net.Sockets.SocketException or ObjectDisposedException) { }
    }
    private void SaveLocalBackup(byte[] encrypted)
    {
        if(!Settings.LocalBackupEnabled){LocalBackupError=null;return;}
        try {
            byte[] configuration=File.ReadAllBytes(rekeyCommitted?PendingPasswordPath:bootstrapDestination);
            LocalSftpBackup.Write(Settings,configuration,encrypted);LastLocalBackup=DateTimeOffset.UtcNow;LocalBackupError=null;
        } catch(Exception e)when(e is IOException or InvalidDataException or UnauthorizedAccessException or System.Security.SecurityException or JsonException or CryptographicException or ArgumentException or FormatException or NotSupportedException) {
            // The verified server commit remains authoritative. Never report the optional copy as saved.
            LocalBackupError="The SFTP profile is saved, but its local encrypted backup could not be updated. "+e.Message;
        }
    }
    internal async Task ConfigureLocalBackupAsync(bool enabled,string directory)
    {
        using var saving=ProfileSaveState.Begin();
        if(enabled)LocalSftpBackup.ValidateDirectory(directory);
        using var operation=await AcquireProfileAsync();await gate.WaitAsync();
        try {
            EnsureConnected();byte[] encrypted=await Task.Run(()=>ReadBounded(Remote("current.wvs")));
            if(Hash(encrypted)!=Settings.HeadHash)throw new IOException("Remote profile changed. Local backup settings were not changed.");
            bool oldEnabled=Settings.LocalBackupEnabled;string oldDirectory=Settings.LocalBackupDirectory;
            Settings.LocalBackupEnabled=enabled;Settings.LocalBackupDirectory=enabled?Path.GetFullPath(directory):Settings.LocalBackupDirectory;
            try{PersistBootstrap();}catch{Settings.LocalBackupEnabled=oldEnabled;Settings.LocalBackupDirectory=oldDirectory;throw;}
            SaveLocalBackup(encrypted);saving.Complete(LocalBackupError==null);
        }finally{gate.Release();}
    }
    internal static async Task<SftpProfileSession> RestoreLocalBackupAsync(string path,string password,Action<SftpConnectionSettings> edit)
    {
        var recovered=await LocalSftpBackup.OpenAsync(path,password);
        try {
            edit(recovered.Settings);recovered.Settings.Validate();recovered.Settings.Revision=0;recovered.Settings.HeadHash="";recovered.Settings.RuntimeRevision=0;recovered.Settings.RuntimeHash="";recovered.Settings.LocalCleanupPending=false;recovered.Settings.RecoveryExported=null;recovered.Settings.LocalBackupId=Guid.NewGuid();
            if(File.Exists(BootstrapPath))RemoteProfileCrypto.AtomicLocal(BootstrapPath+".before-local-restore-"+Guid.NewGuid().ToString("N"),File.ReadAllBytes(BootstrapPath));
            return await CreateAsync(recovered.Settings,password,recovered.Snapshot);
        }catch{recovered.Settings.Password=recovered.Settings.PrivateKey="";throw;}
        finally{CryptographicOperations.ZeroMemory(recovered.Snapshot);}
    }
    internal async Task CheckAsync()
    {
        await gate.WaitAsync();try {EnsureConnected();await Task.Run(()=>{if(ReadLease()!=token)throw new IOException("SFTP session ownership changed.");
            client.SetLastWriteTimeUtc(Remote("session.lock"),DateTime.UtcNow);});}catch{faulted=true;throw;}finally{gate.Release();}
    }
    // Keep profile changes and lease maintenance out of the issue/reopen
    // interval. If either read fails, the assigned slot is recovered through
    // inventory. Never display the address from an uncertain operation.
    internal async Task<JsonObject> QueryRegistryAsync(AddressRegistryClient registry, Guid? request,
        CancellationToken cancellation, AddressRegistryClient.Attempt? attempt=null, bool statusOnly=false,string? intent=null,string[]? previous=null)
    {
        using var operation=await AcquireProfileAsync(cancellation);
        await gate.WaitAsync(cancellation);
        try
        {
            void CheckBinding()
            {
                EnsureConnected();
                cancellation.ThrowIfCancellationRequested();
                if (!registry.Remote || registry.Revision != Settings.Revision || !leased || Settings.Revision < 1)
                    throw new InvalidDataException("The address reserve does not match the active SFTP revision.");
                CheckWriteHead(cancellation);
            }
            await Task.Run(CheckBinding,cancellation);
            var owner=Hash(Encoding.ASCII.GetBytes(token));
            var result=previous!=null
                ? await registry.ResumeAsync(request ?? throw new InvalidDataException(),previous,cancellation,Settings.HeadHash,owner)
                : statusOnly
                ? await registry.TransferStatus(request ?? throw new InvalidDataException(),cancellation,Settings.HeadHash,owner)
                : attempt==null ? await registry.Query(request,cancellation,Settings.HeadHash,owner,intent)
                : await registry.AttemptAsync(attempt,cancellation,Settings.HeadHash,owner);
            await Task.Run(CheckBinding,cancellation);
            return result;
        }
        finally {gate.Release();}
    }
    internal async Task<JsonObject> DownloadVerifiedSnapshotAsync(CancellationToken cancellation, IProgress<double>? progress=null)
    {
        using var operation=await AcquireProfileAsync(cancellation);
        await gate.WaitAsync(cancellation);
        try
        {
            return await Task.Run(()=>{
                if(ReadLease()!=token)throw new IOException("SFTP session ownership changed.");
                byte[] encrypted=ReadBounded(Remote("current.wvs"),cancellation:cancellation,progress:progress);
                if(Hash(encrypted)!=Settings.HeadHash)throw new IOException("Remote profile differs from the verified revision.");
                byte[] plain=RemoteProfileCrypto.Open(profileKey,encrypted,"profile");
                try
                {
                    var stored=JsonSerializer.Deserialize<StoredProfile>(plain)??throw new InvalidDataException("Invalid SFTP profile.");
                    if(!stored.Supported()||stored.Revision!=Settings.Revision||stored.Machine!=Settings.Machine)
                        throw new IOException("The server returned a different profile revision.");
                    return profile.Read();
                }
                finally {CryptographicOperations.ZeroMemory(plain);}
            },cancellation);
        }
        finally {gate.Release();}
    }
    internal void ActivateMigrationBootstrap()
    {
        File.Move(bootstrapDestination,BootstrapPath,true);
        bootstrapDestination=BootstrapPath;
    }
    internal async Task VerifyPasswordAsync(string password)
    {
        byte[] master=await RemoteProfileCrypto.DeriveAsync(password,salt), check=RemoteProfileCrypto.DomainKey(master,"bootstrap");
        try {if(!CryptographicOperations.FixedTimeEquals(check,bootstrapKey))throw new CryptographicException("PC password is incorrect.");}finally{CryptographicOperations.ZeroMemory(master);CryptographicOperations.ZeroMemory(check);}
    }
    internal void PersistBootstrap()
    {
        byte[] plain=JsonSerializer.SerializeToUtf8Bytes(Settings);
        try {if(rekeyCommitted)WriteNextBootstrap();else {RemoteProfileCrypto.AtomicLocal(bootstrapDestination,RemoteProfileCrypto.SealBootstrap(bootstrapKey,salt,plain));if(nextBootstrapKey!=null)WriteNextBootstrap();}}
        finally {CryptographicOperations.ZeroMemory(plain);}
    }
    internal byte[]? ReadDesktop(string name) { var files=Snapshot()["files"]!.AsObject(); return files[name] is JsonValue value ? Convert.FromBase64String(value.GetValue<string>()) : null; }
    internal async Task<string> WriteMonitorAsync(byte[] bytes,string? expected)
    {
        using var operation=await AcquireProfileAsync();
        var snapshot=Snapshot();
        var files=snapshot["files"]!.AsObject();
        var previous=files[StoredProfile.Monitor]?.GetValue<string>();
        var encrypted=previous==null ? null : Convert.FromBase64String(previous);
        if ((encrypted==null ? null : Hash(encrypted))!=expected)
            throw new InvalidDataException("Address history changed.");
        if (encrypted!=null)
        {
            var prior=ProtectedData.Unprotect(encrypted,null,DataProtectionScope.CurrentUser);
            try { if (prior.AsSpan().SequenceEqual(bytes)) return expected!; }
            finally { CryptographicOperations.ZeroMemory(prior); }
        }
        byte[] next=ProtectedData.Protect(bytes,null,DataProtectionScope.CurrentUser);
        files[StoredProfile.Monitor]=Convert.ToBase64String(next);
        await CommitSnapshotAsync(snapshot,default,null,ProfileSaveReceipt.SettingsCause(StoredProfile.Monitor),false,null,true);
        return Hash(next);
    }
    internal async Task WriteDesktopAsync(string name,byte[] bytes,bool protectForWindowsUser=false)
    {
        using var operation=await AcquireProfileAsync();
        var snapshot=Snapshot();
        var files=snapshot["files"]!.AsObject();
        if(name==StoredProfile.Monitor)throw new InvalidDataException("Use the versioned address history writer.");
        if((protectForWindowsUser || name=="desktop/providers.dpapi") && files[name] is JsonValue previous)
        {
            byte[]? plain=null;
            try
            {
                plain=ProtectedData.Unprotect(Convert.FromBase64String(previous.GetValue<string>()),null,DataProtectionScope.CurrentUser);
                if(protectForWindowsUser)
                {
                    if(plain.AsSpan().SequenceEqual(bytes))return;
                }
                else
                {
                    byte[] draft=ProtectedData.Unprotect(bytes,null,DataProtectionScope.CurrentUser);
                    try { if(JsonNode.DeepEquals(JsonNode.Parse(plain),JsonNode.Parse(draft)))return; }
                    finally { CryptographicOperations.ZeroMemory(draft); }
                }
            }
            catch(Exception e)when(e is FormatException or CryptographicException or JsonException) { }
            finally { if(plain!=null)CryptographicOperations.ZeroMemory(plain); }
        }
        files[name]=Convert.ToBase64String(protectForWindowsUser
            ?ProtectedData.Protect(bytes,null,DataProtectionScope.CurrentUser):bytes);
        await CommitAsync(snapshot,cause:ProfileSaveReceipt.SettingsCause(name));
    }
    internal async Task RemoveResetProfileAsync()
    {
        using var limit=new CancellationTokenSource(TimeSpan.FromMinutes(2));
        using var operation=await AcquireProfileAsync(limit.Token);
        await gate.WaitAsync(limit.Token);
        try
        {
            EnsureConnected();
            await Task.Run(()=>
            {
                using var barrier=new ProfileHeadLock(this);
                var files=DirectoryEntries(client,Settings.Directory,limit.Token);
                var current=files.SingleOrDefault(file=>file.Name=="current.wvs");
                var history=files.Where(file=>RevisionName.IsMatch(file.Name)||RuntimeNamePattern.IsMatch(file.Name)).ToArray();
                if(current is not { IsRegularFile:true, IsSymbolicLink:false }||history.Any(file=>file.IsSymbolicLink||!file.IsRegularFile)||
                    ReadLease()!=token||Hash(ReadBounded(Remote("current.wvs"),cancellation:limit.Token))!=Settings.HeadHash)
                    throw new SftpProfileFailure("SFTP_PROFILE_NOT_OWNED","The current profile or its history changed. No server files were deleted.");
                foreach(var file in history)
                {
                    limit.Token.ThrowIfCancellationRequested();
                    client.DeleteFile(Remote(file.Name));
                }
                if(ReadLease()!=token||Hash(ReadBounded(Remote("current.wvs"),cancellation:limit.Token))!=Settings.HeadHash)
                    throw new IOException("Server profile ownership changed during deletion. Inspect the remaining files before retrying.");
                client.DeleteFile(Remote("current.wvs"));
                if(client.Exists(Remote("current.wvs")))throw new IOException("Remote reset deletion was not confirmed.");
                ClearCache();
            },limit.Token);
        }
        finally{gate.Release();}
    }
    private string ReadLease()=>Encoding.ASCII.GetString(ReadBounded(Remote("session.lock"),128));
    private byte[] ReadBounded(string path,int maximum=RemoteProfileCrypto.Maximum*2,
        CancellationToken cancellation=default,IProgress<double>? progress=null)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            var size=client.GetAttributesAsync(path,deadline.Token).GetAwaiter().GetResult().Size;
            if(size<0||size>maximum)throw new InvalidDataException("Remote file exceeds the size limit.");
            if(maximum==128)
            {
                using var lease=client.OpenRead(path);
                var bytes=new byte[(int)size];
                lease.ReadExactly(bytes);
                if(lease.ReadByte()!=-1)throw new InvalidDataException("Remote session lock changed.");
                return bytes;
            }
            var buffer=new byte[(int)size];
            using var output=new MemoryStream(buffer,0,buffer.Length,writable:true,publiclyVisible:false);
            try
            {
                client.DownloadFileAsync(path,output,new Progress<DownloadFileProgressReport>(report=>
                {
                    if(size>0)progress?.Report(Math.Min(1,report.TotalBytesDownloaded/(double)size));
                }),deadline.Token).GetAwaiter().GetResult();
            }
            catch(NotSupportedException){throw new InvalidDataException("Remote file changed size during download.");}
            if(output.Position!=size)throw new IOException("Remote file changed size during download.");
            return buffer;
        }
        catch(OperationCanceledException)when(!cancellation.IsCancellationRequested)
        {throw new IOException("The SFTP download did not finish in time.");}
    }
    private static string Hash(byte[] bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));
    private void EnsureConnected() { if(!Connected||disposed||Volatile.Read(ref disposing)!=0) throw new IOException("SFTP is disconnected. Unlock and reconnect before using this profile."); }
    public void Dispose()
    {
        if(Interlocked.Exchange(ref disposing,1)!=0)return;
        profileGate.Wait();gate.Wait();disposed=true;
        try
        {
            if(leased)
            {
                if(!client.IsConnected)SftpSshPolicy.Connect(client, Settings);
                using var barrier=new ProfileHeadLock(this);
                if(ReadLease()==token)
                {
                    foreach(var stage in temporaryUploads.ToArray())CleanStaged(stage);
                    client.DeleteFile(Remote("session.lock"));
                    leased=false;
                }
            }
        }
        catch(Renci.SshNet.Common.SftpPathNotFoundException) { leased=false; }
        catch(Exception e) when(e is IOException or Renci.SshNet.Common.SshException or System.Net.Sockets.SocketException or ObjectDisposedException)
        { LeaseReleaseNeedsAttention=leased; }
        finally {leaseOwner.Release(token);try{client.Dispose();}finally{privateKeyFile?.Dispose();profile.Dispose();runtimeChanges=new();cacheChanges=new();CryptographicOperations.ZeroMemory(profileKey);ClearRekey();CryptographicOperations.ZeroMemory(bootstrapKey); Settings.Password=Settings.PrivateKey="";if(bootstrapDestination.StartsWith(BootstrapPath+".move-",StringComparison.Ordinal)){try{File.Delete(bootstrapDestination);}catch(IOException){}catch(UnauthorizedAccessException){}}gate.Release();profileGate.Release();}}
    }
    internal static (string Private, string Public) GenerateKey() => SftpSshPolicy.GenerateKey();
    internal static string PublicFromPrivate(string pem) => SftpSshPolicy.PublicFromPrivate(pem);
}
