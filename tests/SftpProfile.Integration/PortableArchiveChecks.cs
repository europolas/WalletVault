using System.Security.Cryptography;
using Renci.SshNet;
using WalletVault;
internal static class PortableArchiveChecks
{
    private sealed class InlineProgress(Action<long> report) : IProgress<long>
    {
        public void Report(long value)=>report(value);
    }

    internal static void Run(string[] args)
    {
        string root=Path.GetFullPath(args[1]);Directory.CreateDirectory(root);
        var s=new SftpConnectionSettings{Host="127.0.0.1",Port=int.Parse(args[2]),Fingerprint=args[3],User=Environment.UserName,PrivateKey=File.ReadAllText(args[4]),Directory=root+"/server"};Directory.CreateDirectory(s.Directory);
        int checks=0;void Check(bool ok,string text){if(!ok)throw new Exception(text);checks++;Console.WriteLine("PASS "+text);}
        var bytes=RandomNumberGenerator.GetBytes(131079);string source=root+"/synthetic.wvbackup";File.WriteAllBytes(source,bytes);
        using var store=new SftpArchiveStore(s);
        var noProgress=new InlineProgress(_=>{});
        string Upload(string path)=>store.Upload(path,CancellationToken.None,noProgress);
        string first=Upload(source),second=Upload(source);
        Check(first!=second&&store.List().Count==2,"repeat exports create independent immutable names");
        using(var stop=new CancellationTokenSource())
        {
            bool cancelled=false;
            try{store.Upload(source,stop.Token,new InlineProgress(_=>stop.Cancel()));}
            catch(OperationCanceledException){cancelled=true;}
            Check(cancelled&&store.List().Count==2&&
                !Directory.EnumerateFiles(s.Directory,".WalletVault-upload-*.tmp").Any()&&
                File.ReadAllBytes(source).SequenceEqual(bytes),"in-flight cancel removes only its remote stage and preserves the source");
        }
        if(Environment.GetEnvironmentVariable("WV_SFTP_TEST_DROP_MARKER") is {} marker)
        {
            string? code=null;
            bool notified=false;
            using var interrupted=new SftpArchiveStore(s);
            try
            {
                interrupted.Upload(source,CancellationToken.None,new InlineProgress(_=>{
                    if(notified)return;
                    notified=true;
                    File.WriteAllText(marker,"drop isolated upload");
                    if(!SpinWait.SpinUntil(()=>File.Exists(marker+".done"),TimeSpan.FromSeconds(5)))
                        throw new TimeoutException("Test connection was not interrupted");
                }));
            }
            catch(SftpArchiveStore.Failure error){code=error.Code;}
            using var observer=new SftpArchiveStore(s);
            Check(notified&&code is ("SFTP_SESSION_INTERRUPTED" or "SFTP_STAGE_CLEANUP_PENDING")&&
                observer.List().Count==2&&File.ReadAllBytes(source).SequenceEqual(bytes),
                "server connection loss never publishes the interrupted archive and returns a typed result");
            Check(code=="SFTP_STAGE_CLEANUP_PENDING"||
                !Directory.EnumerateFiles(s.Directory,".WalletVault-upload-*.tmp").Any(),
                "server stage is removed or reported as cleanup pending");
        }
        string copy=root+"/copy.wvbackup";store.Download(first,copy);Check(File.ReadAllBytes(copy).SequenceEqual(bytes),"verified upload and download preserve every byte");
        bool denied=false;try{store.Download(first,source);}catch(IOException){denied=true;}Check(denied&&File.ReadAllBytes(source).SequenceEqual(bytes),"existing local archive is never overwritten or deleted");
        foreach(var name in new[]{"../current.wvs","current.wvs","/etc/passwd",first+"/x"}){denied=false;try{store.Download(name,root+"/unsafe");}catch(InvalidDataException){denied=true;}Check(denied&&!File.Exists(root+"/unsafe"),"non-archive / path input rejected");}
        File.WriteAllBytes(s.Directory+"/"+first,[1,2,3]);denied=false;try{store.Download(first,root+"/damaged");}catch(InvalidDataException){denied=true;}Check(denied&&!File.Exists(root+"/damaged"),"tampered archive rejected and incomplete local file removed");
        File.WriteAllText(s.Directory+"/current.wvs","active profile untouched");Upload(source);Check(File.ReadAllText(s.Directory+"/current.wvs")=="active profile untouched","full archive storage never touches active profile or revision chain");
        string empty=root+"/empty";File.WriteAllBytes(empty,[]);denied=false;try{Upload(empty);}catch(InvalidDataException){denied=true;}Check(denied,"empty archive rejected");
        string link=root+"/linked";Directory.CreateSymbolicLink(link,s.Directory);s.Directory=link;denied=false;try{using var bad=new SftpArchiveStore(s);}catch(IOException){denied=true;}Check(denied,"linked remote destination rejected");
        string linkedName=$"WalletVault-{Guid.NewGuid():N}-{Convert.ToHexStringLower(SHA256.HashData(bytes))}.wvbackup";File.CreateSymbolicLink(root+"/server/"+linkedName,source);denied=false;try{store.Download(linkedName,root+"/linked-copy");}catch(InvalidDataException){denied=true;}Check(denied&&!File.Exists(root+"/linked-copy")&&File.ReadAllBytes(source).SequenceEqual(bytes),"linked remote archive rejected without reading or deleting its target");
        for(int i=0;i<10001;i++)File.WriteAllBytes(root+"/server/entry-"+i,[]);denied=false;try{store.List();}catch(InvalidDataException){denied=true;}Check(denied,"oversized directory listing is bounded before materializing an unlimited remote catalog");
        Console.WriteLine($"PORTABLE_ARCHIVE_PASS {checks}");
    }
}
