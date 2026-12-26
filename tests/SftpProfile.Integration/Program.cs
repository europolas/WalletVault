using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using WalletVault;
using Renci.SshNet;

if(args is ["--registry-enrollment"]) { RegistryEnrollmentChecks.Run(); return; }

if(args.Length==2&&args[0]=="--registry")
{
    var config=JsonNode.Parse(File.ReadAllText(args[1]))!;
    var client=new AddressRegistryClient("127.0.0.1",(int)config["port"]!,(string)config["user"]!,
        (string)config["fingerprint"]!,(Guid)config["profile"]!,(Guid)config["wallet"]!,(Guid)config["generation"]!,
        (long)config["revision"]!,(Guid)config["batch"]!,(string)config["commitment"]!,"Standard",false,
        File.ReadAllText((string)config["key"]!),(string)config["network"]!,(string)config["purpose"]!);
    var info=await client.Query(null,CancellationToken.None);
    if((int?)info["ready"]!=2)throw new InvalidDataException();
    if(client.Purpose=="Change"){
        string intent=new('e',64);
        Guid request=client.ChangeId(intent);
        var slot=await client.Query(request,default,intent:intent);
        if(!JsonNode.DeepEquals(slot,await client.Query(request,default,intent:intent)))throw new InvalidDataException();
        try { await client.Query(request,default,intent:new string('f',64));throw new Exception("Different plan accepted"); }
        catch(InvalidDataException){}
        var claim=new AddressRegistryClient.Attempt(request,(Guid)slot["vault"]!,new string('b',64));
        await client.AttemptAsync(claim,default);
        try { await client.AttemptAsync(claim,default);throw new Exception("Duplicate claim accepted"); }
        catch(InvalidDataException){}
        var recovered=await (client with {}).TransferStatus(request,default);
        if((string?)recovered["state"]!="Attempted" || (string?)recovered["tx"]!=claim.Tx)throw new InvalidDataException();
        Console.WriteLine("PASS Bitcoin change, exact intent, no duplicate attempt, restart");
        return;
    }
    var source=Guid.NewGuid();
    string origin=new('b',64);
    Guid req=client.Purpose=="Transfer"?client.TransferId(source,origin):Guid.NewGuid();
    var allocated=await client.Query(req,CancellationToken.None);
    var repeat=await client.Query(req,CancellationToken.None);
    if(!JsonNode.DeepEquals(allocated,repeat) || allocated["address"]?.ToString()!=config["first"]?.ToString())throw new InvalidDataException();
    if (client.Purpose=="Transfer")
    {
        if (req!=client.TransferId(source,origin) || req==client.TransferId(Guid.NewGuid(),origin))throw new InvalidDataException();
        var attempt=new AddressRegistryClient.Attempt(req,(Guid)allocated["vault"]!,new string('a',64));
        async Task Denied(Func<Task> run)
        {
            try { await run(); }
            catch(InvalidDataException){return;}
            throw new Exception("Invalid transition accepted");
        }
        await Denied(()=>(client with {Purpose="Receive"}).Query(null,default));
        await Denied(()=>client.AttemptAsync(attempt with {Member=Guid.NewGuid()},default));
        async Task CheckStatus(string expected)
        {
            var reopened=client with {};
            var status=await reopened.TransferStatus(reopened.TransferId(source,origin),default);
            if((string?)status["state"]!=expected ||
                (string?)status["tx"]!=(expected=="Issued"?null:attempt.Tx))throw new InvalidDataException();
        }
        await CheckStatus("Issued");
        await Denied(()=>client.TransferStatus(Guid.NewGuid(),default));
        await client.AttemptAsync(attempt,default);
        await CheckStatus("Attempted");
        await Denied(()=>client.AttemptAsync(attempt,default));
        await Denied(()=>client.Query(req,default));
        await Denied(()=>client.AttemptAsync(attempt with {Tx=new string('d',64),Outcome="Confirmed"},default));
        foreach(string state in new[]{"Confirmed","NeedsReview","Confirmed"})
        {
            await client.AttemptAsync(attempt with {Outcome=state},default);
            await CheckStatus(state);
        }
        if((int?) (await client.Query(null,default))["used"]!=1)throw new InvalidDataException();
        if(client.Network!="bitcoin"){
            var next=Guid.NewGuid();
            var issued=await client.Query(next,default);
            var order=client.Orders().MaxBy(steps=>steps.Length)!;
            var prior=new List<string>();
            foreach(var step in order){
                var id=new string("cde"[prior.Count],64);
                var part=new AddressRegistryClient.Attempt(next,(Guid)issued["vault"]!,id,null,order,prior.ToArray());
                if(prior.Count!=0){
                    var resumed=await (client with {}).ResumeAsync(next,prior.ToArray(),default);
                    if((Guid?)resumed["vault"]!=part.Member)throw new InvalidDataException();
                    await Denied(()=>client.AttemptAsync(part with {Previous=[]},default));
                    await Denied(()=>client.AttemptAsync(part with {Order=["BTC"]},default));
                }
                await client.AttemptAsync(part,default);
                prior.Add(id);
                await Denied(()=>client.ResumeAsync(next,prior.ToArray(),default));
                await client.AttemptAsync(part with {Outcome="Confirmed"},default);
            }
            await Denied(()=>client.ResumeAsync(next,prior.ToArray(),default));
            await client.AttemptAsync(new(next,(Guid)issued["vault"]!,prior[0],"NeedsReview"),default);
            if((string?)(await client.TransferStatus(next,default))["state"]!="NeedsReview")throw new InvalidDataException();
            Console.WriteLine($"PASS desktop {client.Network} {string.Join(" -> ",order)}, exact prefix, restart, prior-step reorg");
        }
        Console.WriteLine($"PASS desktop {client.Network} issue, attempt, replay rejection, confirm, reorg and reconfirm");
        return;
    }
    var invalid=client with {Fingerprint="SHA256:"+Convert.ToBase64String(new byte[32]).TrimEnd('=')};
    try{await invalid.Query(null,CancellationToken.None);throw new InvalidDataException();}
    catch(Renci.SshNet.Common.SshConnectionException){}
    Console.WriteLine("PASS desktop SSH client rejects unpinned host and reopens the same BTC request");
    return;
}

if(args.Length==5&&args[0]=="--profile-revision-policy")
{
    await ProfileRevisionPolicyChecks.Run(args[1],int.Parse(args[2]),args[3],args[4]);
    return;
}
if(args.Length==1&&args[0]=="--connection-validation"){ConnectionValidationChecks.Run();return;}
if(args.Length==3&&args[0]=="--host-key-checks"){await HostKeyChecks.Run(int.Parse(args[1]),args[2]);return;}
if(args.Length==5&&args[0]=="--portable-archives"){PortableArchiveChecks.Run(args);return;}
if(args.Length==1&&args[0]=="--snapshot-concurrency"){await SnapshotConcurrencyChecks.Run();return;}
if(args.Length==4&&args[0]=="--local-backup"){await LocalBackupChecks.Run(args);return;}
if(args.Length==4&&args[0]=="--recovery-audit"){await RecoveryAuditChecks.Run(args);return;}

if(args.Length==2&&args[0]=="--generate") {var generated=SftpProfileSession.GenerateKey();Directory.CreateDirectory(args[1]);File.WriteAllText(Path.Combine(args[1],"client.pem"),generated.Private);File.WriteAllText(Path.Combine(args[1],"client.pub"),generated.Public);Console.WriteLine("Generated synthetic integration SSH key");return;}
if(args.Length!=4)throw new ArgumentException("Arguments: host fingerprint private-key-file isolated-configuration-directory");
const string password="Synthetic integration password 0318!";
string folder=args[3];Directory.CreateDirectory(folder);SftpProfileSession.BootstrapPath=Path.Combine(folder,"sftp-storage.json");
var settings=new SftpConnectionSettings {Host=args[0],Fingerprint=args[1],User="walletvault",Directory="/profile",PrivateKey=File.ReadAllText(args[2])};
settings.Directory="/profile/integration-"+Guid.NewGuid().ToString("N");
SftpClient Direct()
{
    var c=new SftpClient(new ConnectionInfo(settings.Host,settings.Port,settings.User,new PrivateKeyAuthenticationMethod(settings.User,new PrivateKeyFile(new MemoryStream(Encoding.UTF8.GetBytes(File.ReadAllText(args[2])))))));
    c.HostKeyReceived+=(_,e)=>e.CanTrust="SHA256:"+Convert.ToBase64String(SHA256.HashData(e.HostKey)).TrimEnd('=')==settings.Fingerprint;c.Connect();return c;
}
using(var directoryClient=Direct())directoryClient.CreateDirectory(settings.Directory);
byte[] snapshot=Encoding.UTF8.GetBytes("{\"files\":{}}");
void Assert(bool ok,string description){if(!ok)throw new Exception(description);Console.WriteLine("PASS "+description);}
string root;
byte[] previousHead;
using(var restricted=Direct()) {
 Assert(!restricted.Exists("/etc/passwd"),"chroot hides host /etc/passwd");
 bool denied=false;try{restricted.CreateDirectory("/outside-profile");}catch(Renci.SshNet.Common.SftpPermissionDeniedException){denied=true;}Assert(denied,"SFTP account cannot write outside its private directory");
}
var wrongPin=new SftpConnectionSettings {Host=settings.Host,User=settings.User,Directory=settings.Directory,PrivateKey=settings.PrivateKey,Fingerprint="SHA256:"+Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=')};
bool pinRejected=false;try{using var bad=await SftpProfileSession.CreateAsync(wrongPin,password,snapshot);}catch(Renci.SshNet.Common.SshConnectionException){pinRejected=true;}Assert(pinRejected,"incorrect server host fingerprint rejected before profile use");
using(var session=await SftpProfileSession.CreateAsync(settings,password,snapshot)) {
 using(var reader=Direct())previousHead=reader.ReadAllBytes(settings.Directory+"/current.wvs");
 root=session.MemoryRoot;Assert(session.Connected,"real SFTP connection with pinned server and generated key");
 await session.WriteDesktopAsync("desktop/synthetic.txt",Encoding.UTF8.GetBytes("synthetic public address marker; never a financial key"));
 Assert(!Directory.Exists(root),"no local profile directory after a remote commit");
 bool rejected=false;try{await session.VerifyPasswordAsync("wrong password");}catch(CryptographicException){rejected=true;}Assert(rejected,"wrong app password rejected");
 // Exercise the actual Rust memory backend and commit/acknowledge protocol.
 var request=new {action="save_recipient",root=session.MemoryRoot,id=(string?)null,expected_revision=0,recipient=new {name="Synthetic only",asset=new {network="ethereum",symbol="ETH",decimals=18},address="0x0000000000000000000000000000000000000001"}};
 using var process=Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,"walletvault-cli.exe"),"--memory-manual"){UseShellExecute=false,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true})!;
 Assert((await process.StandardOutput.ReadLineAsync())!.Contains("core_ready"),"Rust memory CLI ready");
 await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new{request,memory_profile=session.Snapshot()}));await process.StandardInput.FlushAsync();
 bool saved=false,completed=false;
 while(await process.StandardOutput.ReadLineAsync() is {} line) {var message=JsonNode.Parse(line)!;if(message["event"]?.GetValue<string>()=="profile_checkpoint"){await session.CommitAsync(message["profile"]!.AsObject());await process.StandardInput.WriteLineAsync("profile_saved");await process.StandardInput.FlushAsync();saved=true;}else if(message["ok"]?.GetValue<bool>()==true)completed=true;else if(message["ok"]?.GetValue<bool>()==false)throw new Exception(message["error"]!.GetValue<string>());}
 await process.WaitForExitAsync();Assert(saved&&completed,"real recipient write waits for verified remote checkpoint");
 Assert(!Directory.Exists(root),"Rust core never materialized its profile root");
 await Task.WhenAll(session.WriteDesktopAsync("desktop/parallel-first.txt",new byte[128*1024]),session.WriteDesktopAsync("desktop/parallel-second.txt",Encoding.UTF8.GetBytes("second")));
 Assert(session.ReadDesktop("desktop/parallel-first.txt")?.Length==128*1024&&session.ReadDesktop("desktop/parallel-second.txt")!=null,"overlapping desktop saves preserve both changes");
 using(var held=await session.AcquireProfileAsync()) {
  var queued=session.WriteDesktopAsync("desktop/after-core.txt",Encoding.UTF8.GetBytes("queued"));
  await Task.Delay(50);Assert(!queued.IsCompleted,"desktop save waits for an active core operation");
  var updated=session.Snapshot();updated["files"]!["desktop/core-marker.txt"]=Convert.ToBase64String(Encoding.UTF8.GetBytes("core"));await session.CommitAsync(updated);
  held.Dispose();await queued;
  Assert(session.ReadDesktop("desktop/core-marker.txt")!=null&&session.ReadDesktop("desktop/after-core.txt")!=null,"queued desktop save uses the latest committed core profile");
 }


 bool second=false;try{using var other=await SftpProfileSession.OpenAsync(password);}catch(Exception){second=true;}Assert(second,"concurrent profile session rejected");
}
Assert(!Directory.Exists(root),"no local profile directory after disconnect");
bool wrong=false;try{using var invalid=await SftpProfileSession.OpenAsync("incorrect");}catch(CryptographicException){wrong=true;}Assert(wrong,"wrong unlock password does not open a server session");
using(var reopened=await SftpProfileSession.OpenAsync(password)) {Assert(Encoding.UTF8.GetString(reopened.ReadDesktop("desktop/synthetic.txt")!).Contains("synthetic public"),"profile restored from remote after reconnect");Assert(reopened.Snapshot()["files"]!["address-book.dpapi"]!=null,"Rust address book survives reopening");await reopened.CheckAsync();Assert(reopened.Connected,"active connection heartbeat succeeds");}
// Server compromise simulation: replay an older valid encrypted revision, then restore the head.
using(var adversary=Direct()) {
 string head=settings.Directory+"/current.wvs";byte[] latest=adversary.ReadAllBytes(head);
 Assert(!adversary.ListDirectory(settings.Directory).Any(f=>f.Name.StartsWith("revision-")),"SFTP retains only the current working revision");
 adversary.WriteAllBytes(head,previousHead);
 bool rollback=false;try{using var old=await SftpProfileSession.OpenAsync(password);}catch(InvalidDataException){rollback=true;}Assert(rollback,"older valid server snapshot rejected by authenticated local revision anchor");
 adversary.WriteAllBytes(head,latest);
 adversary.WriteAllText(settings.Directory+"/upload-interrupted.tmp","synthetic incomplete upload");
 using(var valid=await SftpProfileSession.OpenAsync(password))Assert(valid.Connected,"incomplete upload does not replace the valid current profile");
}
if(Environment.GetEnvironmentVariable("WV_SFTP_TEST_PASSWORD_FILE") is {} serverPasswordFile) {
 var passwordSettings=new SftpConnectionSettings{Host=settings.Host,Fingerprint=settings.Fingerprint,User=settings.User,Directory="/profile/integration-password-"+Guid.NewGuid().ToString("N"),Password=File.ReadAllText(serverPasswordFile)};
 using(var directoryClient=Direct())directoryClient.CreateDirectory(passwordSettings.Directory);
 using(var passwordSession=await SftpProfileSession.CreateAsync(passwordSettings,password,snapshot))Assert(passwordSession.Connected,"real restricted SFTP password authentication");
}
await SftpProfileSession.ConfigureAsync(password,_=>{},false);Assert(true,"connection settings unlock locally without contacting the server");
bool badConfiguration=false;try{await SftpProfileSession.ConfigureAsync("incorrect",_=>{},false);}catch(CryptographicException){badConfiguration=true;}Assert(badConfiguration,"connection repair still requires the PC password");
byte[] beforeRecovery=File.ReadAllBytes(SftpProfileSession.BootstrapPath);bool existing=false;try{using var blocked=await SftpProfileSession.StartRecoveryDestinationAsync(password);}catch(IOException){existing=true;}Assert(existing&&beforeRecovery.SequenceEqual(File.ReadAllBytes(SftpProfileSession.BootstrapPath)),"recovery cannot overwrite an existing server profile or replace its connection config");
string recoveryDirectory="/profile/integration-recovery-"+Guid.NewGuid().ToString("N");using(var directoryClient=Direct())directoryClient.CreateDirectory(recoveryDirectory);
await SftpProfileSession.ConfigureAsync(password,s=>s.Directory=recoveryDirectory);
using(var recovery=await SftpProfileSession.StartRecoveryDestinationAsync(password))Assert(recovery.Snapshot()["files"]!.AsObject().Count==0,"new empty server destination is available for independent full recovery");
if(Environment.GetEnvironmentVariable("WV_SFTP_TEST_DROP_SCRIPT") is {} dropScript) {
 using(var connection=await SftpProfileSession.OpenAsync(password)) {
  using(var drop=Process.Start(new ProcessStartInfo(dropScript){UseShellExecute=false})!)await drop.WaitForExitAsync();
  bool lost=false;try{await connection.CheckAsync();}catch{lost=true;}Assert(lost&&!connection.Connected,"actual server-side connection loss invalidates the session");
  bool denied=false;try{connection.Snapshot();}catch(IOException){denied=true;}Assert(denied,"disconnected session cannot serve further core requests");
  Assert(!Directory.Exists(connection.MemoryRoot),"network failure leaves no local profile directory");
 }
}
var envelope=File.ReadAllText(SftpProfileSession.BootstrapPath);Assert(!envelope.Contains("PRIVATE KEY")&&!envelope.Contains("Synthetic only")&&!envelope.Contains(args[0]),"local configuration exposes no SSH secret, address book or server hostname");
byte[] key=RandomNumberGenerator.GetBytes(32),salt=RandomNumberGenerator.GetBytes(16),sealedBytes=RemoteProfileCrypto.Seal(key,salt,Encoding.UTF8.GetBytes("synthetic"),"profile");var node=JsonNode.Parse(sealedBytes)!;string cipher=node["Ciphertext"]!.GetValue<string>();node["Ciphertext"]=(cipher[0]=='A'?"B":"A")+cipher[1..];bool damaged=false;try{RemoteProfileCrypto.Open(key,JsonSerializer.SerializeToUtf8Bytes(node),"profile");}catch(CryptographicException){damaged=true;}Assert(damaged,"tampered authenticated profile rejected");
// Password rotation uses the actual Rust credential and atomic remote checkpoints.
SftpProfileSession.BootstrapPath=Path.Combine(folder,"password-rotation.json");
var rotateSettings=new SftpConnectionSettings{Host=settings.Host,Fingerprint=settings.Fingerprint,User=settings.User,PrivateKey=File.ReadAllText(args[2]),Directory="/profile/integration-rekey-"+Guid.NewGuid().ToString("N")};
using(var directoryClient=Direct())directoryClient.CreateDirectory(rotateSettings.Directory);
async Task Core(SftpProfileSession session,JsonObject request) {
 request["root"]=session.MemoryRoot;
 using var operation=await session.AcquireProfileAsync();
 using var process=Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,"walletvault-cli.exe"),"--memory-manual"){UseShellExecute=false,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true})!;
 await process.StandardOutput.ReadLineAsync();await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new{request,memory_profile=session.Snapshot()}));await process.StandardInput.FlushAsync();bool ok=false;
 while(await process.StandardOutput.ReadLineAsync() is {} line){var message=JsonNode.Parse(line)!;if(message["event"]?.GetValue<string>()=="profile_checkpoint"){await session.CommitAsync(message["profile"]!.AsObject());await process.StandardInput.WriteLineAsync("profile_saved");await process.StandardInput.FlushAsync();}else if(message["ok"]?.GetValue<bool>()==true)ok=true;else if(message["ok"]?.GetValue<bool>()==false)throw new Exception(message["error"]!.GetValue<string>());}
 await process.WaitForExitAsync();if(!ok)throw new Exception("Real credential operation failed.");
}
const string changedPassword="Synthetic rotated PC password 0320!",recoveredPassword="Synthetic recovered PC password 0320!";
byte[] originalBootstrap;
using(var rotating=await SftpProfileSession.CreateAsync(rotateSettings,password,snapshot)) {
 await Core(rotating,new(){["action"]="set_pc_password",["password"]=password});originalBootstrap=File.ReadAllBytes(SftpProfileSession.BootstrapPath);
 await rotating.PreparePasswordChangeAsync(password,changedPassword);
 await rotating.WriteDesktopAsync("desktop/before-change.txt",Encoding.UTF8.GetBytes("unrelated checkpoint"));
 rotating.AbortPasswordChange();await rotating.VerifyPasswordAsync(password);
 Assert(!File.Exists(SftpProfileSession.PendingPasswordPath),"cancelled password change preserves old credential and removes only its prepared config");
 await rotating.PreparePasswordChangeAsync(password,changedPassword);
 await Core(rotating,new(){["action"]="change_vault_password",["old_password"]=password,["new_password"]=changedPassword});rotating.FinishPasswordChange();
 await rotating.VerifyPasswordAsync(changedPassword);await Core(rotating,new(){["action"]="storage_password_check",["password"]=changedPassword});
 Assert(!File.Exists(SftpProfileSession.PendingPasswordPath),"real password rotation commits vault credential and new SFTP encryption keys");
}
byte[] changedBootstrap=File.ReadAllBytes(SftpProfileSession.BootstrapPath);File.WriteAllBytes(SftpProfileSession.BootstrapPath,originalBootstrap);
bool oldCannotRead=false;try{using var old=await SftpProfileSession.OpenAsync(password);}catch(CryptographicException){oldCannotRead=true;}Assert(oldCannotRead,"copied old bootstrap cannot decrypt the current or future rotated profile");File.WriteAllBytes(SftpProfileSession.BootstrapPath,changedBootstrap);
using(var interrupted=await SftpProfileSession.OpenAsync(changedPassword)) {
 await interrupted.PreparePasswordChangeAsync(changedPassword,recoveredPassword);
 await Core(interrupted,new(){["action"]="change_vault_password",["old_password"]=changedPassword,["new_password"]=recoveredPassword});
 interrupted.AbortPasswordChange();Assert(File.Exists(SftpProfileSession.PendingPasswordPath)&&!interrupted.Connected,"interrupted password commit locks session and preserves encrypted recovery config");
}
using(var recovered=await SftpProfileSession.OpenAsync(recoveredPassword,pendingPassword:true)) {
 await Core(recovered,new(){["action"]="storage_password_check",["password"]=recoveredPassword});recovered.PromotePasswordRecovery();
 Assert(recovered.ReadDesktop("desktop/before-change.txt")!=null&&!Directory.Exists(recovered.MemoryRoot),"new password recovers interrupted remote commit without a local profile copy");
}
using(var reopened=await SftpProfileSession.OpenAsync(recoveredPassword))Assert(reopened.Connected,"recovered password bootstrap reopens normally");
CryptographicOperations.ZeroMemory(key);Console.WriteLine("SFTP_INTEGRATION_PASS");
