using WalletVault;
internal static class HostKeyChecks
{
    internal static async Task Run(int port,string expected)
    {
        using var temp=new OwnedFolder();SftpProfileSession.BootstrapPath=Path.Combine(temp.Path,"bootstrap.json");
        var s=new SftpConnectionSettings{Host="127.0.0.1",Port=port,User="walletvault",Directory="/profile",Password="synthetic-not-an-account-secret"};
        s.Validate(allowUnpinned:true);
        bool rejected=false;try{s.Validate();}catch(SftpProfileFailure){rejected=true;}if(!rejected)throw new Exception("Unconfirmed key was allowed to authenticate.");
        string observed=await SftpProfileSession.ProbeFingerprintAsync(s);if(observed!=expected)throw new Exception("Probed host key differs from server key.");
        s.Fingerprint="SHA256:"+Convert.ToBase64String(new byte[32]).TrimEnd('=');
        rejected=false;try{using var session=await SftpProfileSession.CreateAsync(s,"Synthetic test password 0326!",System.Text.Encoding.UTF8.GetBytes("{\"files\":{}}"));}catch(SftpProfileFailure error)when(error.Code=="SFTP_HOSTKEY_MISMATCH"){rejected=true;}
        if(!rejected||File.Exists(SftpProfileSession.BootstrapPath))throw new Exception("Mismatched host key was accepted or persisted.");
        s.Fingerprint="SHA256:invalid";rejected=false;try{s.Validate();}catch(SftpProfileFailure){rejected=true;}if(!rejected)throw new Exception("Malformed key accepted.");
        Console.WriteLine("PASS optional input; no unconfirmed authentication; exact probe fingerprint; changed key rejected; no persisted bootstrap; malformed key rejected");
    }
    private sealed class OwnedFolder:IDisposable{internal string Path=System.IO.Path.Combine(System.IO.Path.GetTempPath(),"WalletVault-host-key-"+Guid.NewGuid().ToString("N"));public OwnedFolder()=>Directory.CreateDirectory(Path);public void Dispose()=>Directory.Delete(Path,true);}
}
