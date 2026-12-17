using System.Text;
using System.Text.Json;
using Renci.SshNet;

namespace WalletVault;

public partial class MainWindow
{
    private async Task CheckSftpOwnedLease(string fixture)
    {
        if(!testing||fixtureRoot==null||!Path.GetFullPath(SftpProfileSession.BootstrapPath).StartsWith(Path.GetFullPath(fixtureRoot)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("SFTP lease QA requires an isolated bootstrap.");
        var settings=JsonSerializer.Deserialize<SftpConnectionSettings>(File.ReadAllBytes(fixture))!;
        if(settings.Host!="127.0.0.1")throw new InvalidOperationException("SFTP QA requires a loopback fixture.");
        const string password="Isolated QA storage credential";
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(110));
        using var key=SftpSshPolicy.ReadPrivate(settings.PrivateKey);
        using var observer=new SftpClient(SftpSshPolicy.Connection(settings,SftpSshPolicy.AuthenticateKey(settings.User,key)));
        observer.HostKeyReceived+=(_,e)=>e.CanTrust="SHA256:"+Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(e.HostKey)).TrimEnd('=')==settings.Fingerprint;
        await Task.Run(()=>observer.Connect(),limit.Token);
        string remoteLock=settings.Directory.TrimEnd('/')+"/session.lock";
        string original;
        using(var open=await SftpProfileSession.CreateAsync(settings,password,Encoding.UTF8.GetBytes("{\"files\":{}}"),limit.Token))
        {
            original=observer.ReadAllText(remoteLock);
            await MustDeny();
        }
        if(observer.Exists(remoteLock))throw new InvalidOperationException("A normal close did not release its own SFTP lock.");
        // Recreate the server state of an interrupted release using the original receipt.
        observer.WriteAllText(remoteLock,original);
        using(var reopened=await SftpProfileSession.OpenAsync(password,limit.Token))
        {
            if(!reopened.Connected||observer.ReadAllText(remoteLock)!=original)
                throw new InvalidOperationException("WalletVault did not resume its own abandoned SFTP lease.");
        }
        if(observer.Exists(remoteLock))throw new InvalidOperationException("The resumed lock was not released.");
        string foreign=Guid.NewGuid().ToString("N");
        observer.WriteAllText(remoteLock,foreign);
        try
        {
            await MustDeny();
            if(observer.ReadAllText(remoteLock)!=foreign)throw new InvalidOperationException("A foreign SFTP lock was changed.");
        }
        finally { observer.DeleteFile(remoteLock); }
        File.WriteAllText(Path.Combine(AppContext.BaseDirectory,"sftp-owned-lease.json"),
            JsonSerializer.Serialize(new{active_lock_retained=true,own_lock_resumed=true,normal_close_released=true,foreign_lock_retained=true}));

        async Task MustDeny()
        {
            try{using var rejected=await SftpProfileSession.OpenAsync(password,limit.Token);}
            catch(SftpProfileFailure failure)when(failure.Code=="SFTP_SESSION_IN_USE"){return;}
            throw new InvalidOperationException("A held or foreign SFTP lock was accepted.");
        }
    }
}
