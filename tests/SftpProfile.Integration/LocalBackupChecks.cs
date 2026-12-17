using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using WalletVault;
using Renci.SshNet;

internal static class LocalBackupChecks
{
    internal static async Task Run(string[] args)
    {
        string root=Path.GetFullPath(args[1]);Directory.CreateDirectory(root);
        string server=Path.Combine(root,"server");Directory.CreateDirectory(server);
        SftpProfileSession.BootstrapPath=Path.Combine(root,"configuration","sftp.json");
        string backups=Path.Combine(root,"backups");const string password="Synthetic local backup password 0324!",changed="Synthetic changed backup password 0324!";
        var settings=new SftpConnectionSettings{Host="127.0.0.1",Port=48324,User=Environment.UserName,Directory=server,Fingerprint=args[2],PrivateKey=File.ReadAllText(args[3])};
        int passed=0;
        void Check(bool ok,string text){if(!ok)throw new Exception(text);passed++;Console.WriteLine("PASS "+text);}
        async Task<bool> Reject(Func<Task> action){try{await action();return false;}catch(Exception e)when(e is IOException or InvalidDataException or CryptographicException or JsonException or ArgumentException or FormatException){return true;}}
        var snapshot=new JsonObject{["files"]=new JsonObject{["vault.credential"]=Convert.ToBase64String(Encoding.UTF8.GetBytes("synthetic credential before rotation"))}};
        string file=Path.Combine(backups,LocalSftpBackup.FileName(settings.LocalBackupId));
        using(var session=await SftpProfileSession.CreateAsync(settings,password,JsonSerializer.SerializeToUtf8Bytes(snapshot))) {
            Check(!Directory.Exists(backups),"default-off creates no local profile backup");
            await session.ConfigureLocalBackupAsync(true,backups);
            Check(File.Exists(file)&&session.LocalBackupError==null,"enabling creates a verified encrypted copy immediately");
            await session.WriteDesktopAsync("desktop/example.txt",Encoding.UTF8.GetBytes("SYNTHETIC-PUBLIC-RECORD-MARKER"));
            var opened=await LocalSftpBackup.OpenAsync(file,password);
            Check(Encoding.UTF8.GetString(Convert.FromBase64String(opened.Snapshot.Length>0?JsonNode.Parse(opened.Snapshot)!["files"]!["desktop/example.txt"]!.GetValue<string>():""))=="SYNTHETIC-PUBLIC-RECORD-MARKER","every committed change reaches the decryptable local copy");
            CryptographicOperations.ZeroMemory(opened.Snapshot);opened.Settings.PrivateKey=opened.Settings.Password="";
            string raw=File.ReadAllText(file);Check(!raw.Contains("SYNTHETIC-PUBLIC-RECORD-MARKER")&&!raw.Contains("PRIVATE KEY")&&!raw.Contains(settings.Host),"copy contains no plaintext profile, SSH key or hostname");
            Check(Directory.EnumerateFiles(backups,"*.wvsbackup").Count()==2,"only latest and previous backup revisions are retained");
            byte[] prior=File.ReadAllBytes(file);await session.ConfigureLocalBackupAsync(false,backups);await session.WriteDesktopAsync("desktop/disabled.txt",[1]);
            Check(prior.SequenceEqual(File.ReadAllBytes(file)),"disabling stops automatic writes and keeps existing copies");
            await session.ConfigureLocalBackupAsync(true,backups);
            string blocked=Path.Combine(root,"not-a-folder");File.WriteAllText(blocked,"synthetic existing file");await session.ConfigureLocalBackupAsync(true,blocked);
            await session.WriteDesktopAsync("desktop/server-saved.txt",[2]);
            Check(session.Connected&&session.LocalBackupError!=null&&session.ReadDesktop("desktop/server-saved.txt")![0]==2,"local disk failure is visible and does not undo a verified server commit");
            await session.ConfigureLocalBackupAsync(true,backups);Check(session.LocalBackupError==null,"fixing the folder clears the backup failure");
            Check(await Reject(()=>session.ConfigureLocalBackupAsync(true,Path.GetDirectoryName(SftpProfileSession.BootstrapPath)!)),"application configuration folder cannot become a profile backup folder");
            if(!OperatingSystem.IsWindows()){string link=Path.Combine(root,"backup-link");Directory.CreateSymbolicLink(link,backups);Check(await Reject(()=>session.ConfigureLocalBackupAsync(true,link)),"linked backup folders are rejected");}
            await session.PreparePasswordChangeAsync(password,changed);var updated=session.Snapshot();updated["files"]!["vault.credential"]=Convert.ToBase64String(Encoding.UTF8.GetBytes("synthetic credential after rotation"));await session.CommitAsync(updated);
            var rotated=await LocalSftpBackup.OpenAsync(file,changed);CryptographicOperations.ZeroMemory(rotated.Snapshot);rotated.Settings.PrivateKey=rotated.Settings.Password="";
            Check(await Reject(async()=>{var old=await LocalSftpBackup.OpenAsync(file,password);CryptographicOperations.ZeroMemory(old.Snapshot);}),"rotated backup uses the new password before pending-bootstrap promotion");
            var previous=await LocalSftpBackup.OpenAsync(Path.Combine(backups,$"WalletVault-SFTP-{settings.LocalBackupId:N}.previous.wvsbackup"),password);Check(previous.Snapshot.Length>0,"previous backup retains its archive-time password");CryptographicOperations.ZeroMemory(previous.Snapshot);previous.Settings.Password=previous.Settings.PrivateKey="";
            session.FinishPasswordChange();
            string corrupt=Path.Combine(root,"corrupt.wvsbackup");var damaged=JsonNode.Parse(File.ReadAllBytes(file))!;byte[] encrypted=Convert.FromBase64String(damaged["Profile"]!.GetValue<string>());encrypted[encrypted.Length/2]^=1;damaged["Profile"]=Convert.ToBase64String(encrypted);File.WriteAllText(corrupt,damaged.ToJsonString());
            Check(await Reject(async()=>{var bad=await LocalSftpBackup.OpenAsync(corrupt,changed);CryptographicOperations.ZeroMemory(bad.Snapshot);}),"tampered encrypted profile is rejected");
            var incomplete=JsonNode.Parse(File.ReadAllBytes(file))!;var profileEnvelope=JsonNode.Parse(Convert.FromBase64String(incomplete["Profile"]!.GetValue<string>()))!;profileEnvelope["Ciphertext"]=null;incomplete["Profile"]=Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(profileEnvelope));File.WriteAllText(corrupt,incomplete.ToJsonString());Check(await Reject(async()=>{var bad=await LocalSftpBackup.OpenAsync(corrupt,changed);CryptographicOperations.ZeroMemory(bad.Snapshot);}),"incomplete encrypted envelopes are rejected as damaged backups");
        }
        using(var reopened=await SftpProfileSession.OpenAsync(changed))Check(reopened.Settings.LocalBackupEnabled&&reopened.LastLocalBackup!=null,"backup choice survives locking and reopening");
        var foreign=JsonNode.Parse(File.ReadAllBytes(file))!;byte[] config=Convert.FromBase64String(foreign["Configuration"]!.GetValue<string>());byte[] salt=Convert.FromBase64String(RemoteProfileCrypto.ReadEnvelope(config).Salt),master=await RemoteProfileCrypto.DeriveAsync(changed,salt),key=RemoteProfileCrypto.DomainKey(master,"bootstrap");
        byte[] plain=RemoteProfileCrypto.OpenBootstrap(key,config);try {var data=JsonNode.Parse(plain)!;data["Machine"]="synthetic-other-pc";foreign["Configuration"]=Convert.ToBase64String(RemoteProfileCrypto.Seal(key,salt,JsonSerializer.SerializeToUtf8Bytes(data),"bootstrap"));}finally{CryptographicOperations.ZeroMemory(plain);CryptographicOperations.ZeroMemory(key);CryptographicOperations.ZeroMemory(master);}
        string foreignFile=Path.Combine(root,"another-pc.wvsbackup");File.WriteAllText(foreignFile,foreign.ToJsonString());Check(await Reject(async()=>{var denied=await LocalSftpBackup.OpenAsync(foreignFile,changed);CryptographicOperations.ZeroMemory(denied.Snapshot);}),"authenticated backup from another PC/account is rejected");
        Check(await Reject(async()=>{using var blocked=await SftpProfileSession.RestoreLocalBackupAsync(file,changed,_=>{});}),"restoration never overwrites an existing SFTP profile");
        string destination=Path.Combine(root,"recovered-server");Directory.CreateDirectory(destination);
        using(var recovered=await SftpProfileSession.RestoreLocalBackupAsync(file,changed,s=>s.Directory=destination)) {
            Check(recovered.ReadDesktop("desktop/example.txt")!=null&&recovered.ReadDesktop("desktop/server-saved.txt")![0]==2,"same-PC copy restores into a new empty SFTP destination");
            string recoveredFile=Path.Combine(backups,LocalSftpBackup.FileName(recovered.Settings.LocalBackupId));Check(recoveredFile!=file&&File.Exists(file)&&File.Exists(recoveredFile),"restored destination has its own backup identity and preserves the source copy");byte[] before=File.ReadAllBytes(recoveredFile);
            using var outside=new SftpClient(new ConnectionInfo("127.0.0.1",48324,Environment.UserName,new PrivateKeyAuthenticationMethod(Environment.UserName,new PrivateKeyFile(args[3]))));outside.HostKeyReceived+=(_,e)=>e.CanTrust="SHA256:"+Convert.ToBase64String(SHA256.HashData(e.HostKey)).TrimEnd('=')==args[2];outside.Connect();outside.WriteAllText(destination+"/session.lock","synthetic changed lease");
            Check(await Reject(()=>recovered.WriteDesktopAsync("desktop/not-committed.txt",[3]))&&before.SequenceEqual(File.ReadAllBytes(recoveredFile)),"failed server commits never replace the last verified local backup");
        }
        Console.WriteLine(JsonSerializer.Serialize(new{checks=passed,failed=0,real_funds=false,physical_tpm=false}));
    }
}
