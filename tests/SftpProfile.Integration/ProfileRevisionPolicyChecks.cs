using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using WalletVault;

internal static class ProfileRevisionPolicyChecks
{
    internal static async Task Run(string root,int port,string fingerprint,string clientKey)
    {
        SftpProfileSession.BootstrapPath=Path.Combine(root,"revision-policy-bootstrap.json");
        var directory=Path.Combine(root,"revision-policy");
        const string password="Synthetic revision policy integration fixture";
        var settings=new SftpConnectionSettings
        {
            Host="127.0.0.1",Port=port,User=Environment.UserName,Directory=directory,
            Fingerprint=fingerprint,PrivateKey=File.ReadAllText(clientKey)
        };
        string identity = Convert.ToBase64String(Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(new { id = Guid.NewGuid() })));
        string credential = Convert.ToBase64String(Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(new { id = Guid.NewGuid() })));
        var snapshot=new JsonObject {["files"]=new JsonObject {["desktop/test.json"]="MQ==",
            [SftpProfileSession.ProfileIdentityPath]=identity, ["vault.credential"]=credential}};
        using var limit=new CancellationTokenSource(TimeSpan.FromMinutes(13));
        var receipts=new List<ProfileSaveReceipt>();
        ProfileSaveAudit.Saved+=receipts.Add;
        try
        {
            using(var session=await SftpProfileSession.CreateAsync(settings,password,
                Encoding.UTF8.GetBytes(snapshot.ToJsonString()),limit.Token,migrating:true,createDirectory:true))
            {
                session.ActivateMigrationBootstrap();
                var current=Path.Combine(directory,"current.wvs");
                File.WriteAllText(Path.Combine(directory,"revision-000000000001-0123456789abcdef.wvs"),"legacy fixture");
                snapshot["files"]!["desktop/test.json"]="Mg==";
                await session.CommitAsync(snapshot,limit.Token,cause:"update_record");
                Check(settings.Revision==2&&receipts.Count==2&&receipts[^1].Removed==1&&
                    receipts[^1].Bytes==new FileInfo(current).Length,"one edit creates one revision and one save receipt");
                snapshot["files"]!["manual/sequence.json"]="MTA=";
                await session.CommitAsync(snapshot,limit.Token,cause:"verify");
                Check(receipts.Count==3 && receipts[^1].Runtime && receipts[^1].Revision==1 &&
                    receipts[^1].Bytes==Directory.GetFiles(directory,"*.wvr").Select(path=>new FileInfo(path).Length).Single(),
                    "durable runtime writes have one size-accurate receipt");
                var started=Stopwatch.StartNew();
                byte[] headBefore=File.ReadAllBytes(current);
                int iterations=0;
                while(started.Elapsed<TimeSpan.FromMinutes(10))
                {
                    if(Environment.GetEnvironmentVariable("WV_SFTP_POLICY_QUICK")=="1"&&iterations==3)break;
                    await session.CheckAsync();
                    snapshot["files"]!["desktop/activity-references.dpapi"]=Convert.ToBase64String(BitConverter.GetBytes(++iterations));
                    snapshot["files"]!["monero/watch/synthetic.dpapi"]="MTA=";
                    await session.CommitAsync(snapshot,limit.Token,cause:"balance");
                    if(Environment.GetEnvironmentVariable("WV_SFTP_POLICY_QUICK")!="1")await Task.Delay(15000,limit.Token);
                }
                Check(settings.Revision==2&&receipts.Count==3&&
                    File.ReadAllBytes(current).SequenceEqual(headBefore)&&
                    Directory.GetFiles(directory,"revision-*.wvs").Length==0,
                    "idle checks and cache writes do not replace the current revision or add save receipts");
                Console.WriteLine($"{iterations} checks in {started.Elapsed.TotalSeconds:F2}s");
            }
            string leasePath=Path.Combine(directory,"session.lock");
            Check(!File.Exists(leasePath),"graceful exit disposes the SFTP lease");
            using(var session=await SftpProfileSession.OpenAsync(password,limit.Token))
            {
                Check(JsonNode.DeepEquals(snapshot,session.Snapshot()),"reconnect restores authenticated state and the encrypted cache");
                session.RememberMigrationAnchor(limit.Token);
                var fresh=await SftpProfileSession.StaleLeaseAsync(password,cancellation:limit.Token)
                    ??throw new InvalidOperationException("The fresh lease was not found.");
                try
                {
                    await SftpProfileSession.StaleLeaseAsync(password,fresh,limit.Token);
                    throw new InvalidOperationException("The live lease was accepted for recovery.");
                }
                catch(SftpProfileFailure e)when(e.Code=="SFTP_SESSION_IN_USE"){}
            }
            byte[] headBeforeRecovery=File.ReadAllBytes(Path.Combine(directory,"current.wvs"));
            File.WriteAllText(leasePath,Guid.NewGuid().ToString("N"));
            File.SetLastWriteTimeUtc(leasePath,DateTime.UtcNow.AddMinutes(-11));
            var stale=await SftpProfileSession.StaleLeaseAsync(password,cancellation:limit.Token)
                ??throw new InvalidOperationException("A verified stale lease was not found.");
            Check(File.Exists(leasePath),"stale lock inspection leaves the lease in place");
            try
            {
                await SftpProfileSession.StaleLeaseAsync(password,stale with {Token=Guid.NewGuid().ToString("N")},limit.Token);
                throw new InvalidOperationException("A changed lease was removed.");
            }
            catch(SftpProfileFailure e)when(e.Code=="SFTP_SESSION_IN_USE"){}
            await SftpProfileSession.StaleLeaseAsync(password,stale,limit.Token);
            Check(!File.Exists(leasePath)&&headBeforeRecovery.SequenceEqual(File.ReadAllBytes(Path.Combine(directory,"current.wvs"))),
                "confirmed recovery moves only the stale lease");
            using(var reconnected=await SftpProfileSession.OpenAsync(password,limit.Token))
                Check(JsonNode.DeepEquals(snapshot,reconnected.Snapshot()),"same profile opens after stale lease recovery");
            Check(Directory.GetFiles(directory,"session.lock.stale-*").Length==0,
                "a verified reconnect cleans stale lock markers");
            var connection=new SftpConnectionSettings
            {
                Host=settings.Host,Port=port,User=settings.User,Directory=directory,
                Fingerprint=fingerprint,PrivateKey=File.ReadAllText(clientKey)
            };
            var previousBootstrap=File.ReadAllBytes(SftpProfileSession.BootstrapPath);
            File.Delete(SftpProfileSession.BootstrapPath);
            var (readOnly,info)=await SftpProfileSession.ConnectExistingAsync(connection,password,null,limit.Token);
            using(readOnly)
                Check(info.Revision==2&&info.Bytes==headBeforeRecovery.LongLength&&!File.Exists(leasePath)&&
                    !File.Exists(SftpProfileSession.BootstrapPath),"previewing current.wvs needs neither a lease nor an existing bootstrap");
            connection.PrivateKey=File.ReadAllText(clientKey);
            var (existing,_)=await SftpProfileSession.ConnectExistingAsync(connection,password,info,limit.Token);
            using(existing)
            {
                var durable=snapshot.DeepClone();
                durable["files"]!.AsObject().Remove("desktop/activity-references.dpapi");
                durable["files"]!.AsObject().Remove("monero/watch/synthetic.dpapi");
                Check(JsonNode.DeepEquals(durable,existing.Snapshot())&&headBeforeRecovery.SequenceEqual(File.ReadAllBytes(Path.Combine(directory,"current.wvs"))),
                    "reconnect layers authenticated runtime data onto the verified current.wvs without replacing it");
            }
            File.WriteAllBytes(SftpProfileSession.BootstrapPath,previousBootstrap);
            var second=new SftpConnectionSettings
            {
                Host=settings.Host,Port=settings.Port,User=settings.User,Directory=directory+"-second",
                Fingerprint=fingerprint,PrivateKey=File.ReadAllText(clientKey)
            };
            using(var session=await SftpProfileSession.CreateAsync(second,password,
                Encoding.UTF8.GetBytes(snapshot.ToJsonString()),limit.Token,migrating:true,createDirectory:true))
            {
                session.ActivateMigrationBootstrap();
                session.RememberMigrationAnchor(limit.Token);
            }
            settings.PrivateKey = File.ReadAllText(clientKey);
            snapshot["files"]!["desktop/test.json"]="Mw==";
            byte[] updated=Encoding.UTF8.GetBytes(snapshot.ToJsonString());
            using (var replaced=await SftpProfileSession.ReplaceOwnedAsync(settings,password,updated,limit.Token,null))
            {
                replaced.ActivateMigrationBootstrap();
                Check(replaced.Settings.Revision==3 && JsonNode.DeepEquals(snapshot,replaced.Snapshot()),
                    "returning to an earlier SFTP folder after using another preserves and updates its authenticated head");
            }
            settings.PrivateKey = File.ReadAllText(clientKey);
            var prior=File.ReadAllBytes(Path.Combine(directory,"current.wvs"));
            snapshot["files"]![SftpProfileSession.ProfileIdentityPath]=credential;
            try
            {
                using var foreign=await SftpProfileSession.ReplaceOwnedAsync(settings,password,Encoding.UTF8.GetBytes(snapshot.ToJsonString()),limit.Token,null);
                throw new InvalidOperationException("A profile from another slot could replace this server copy.");
            }
            catch (SftpProfileFailure e) when (e.Code=="SFTP_PROFILE_NOT_OWNED") {}
            Check(File.ReadAllBytes(Path.Combine(directory,"current.wvs")).SequenceEqual(prior),
                "a mismatched profile leaves the server copy byte-for-byte unchanged");
            var independent=Path.Combine(directory,"independent-backup.wvbackup");
            File.WriteAllText(independent,"independent synthetic backup");
            using(var opened=await SftpProfileSession.OpenAsync(password,limit.Token))
            {
                var unchanged=opened.Snapshot();
                unchanged["files"]!["manual/sequence.json"]="MTE=";
                await opened.CommitAsync(unchanged,limit.Token,cause:"verify");
            }
            string runtime=Directory.GetFiles(directory,"*.wvr").Single();
            byte[] runtimeBefore=File.ReadAllBytes(runtime);
            using(var opened=await SftpProfileSession.OpenAsync(password,limit.Token)){}
            Check(prior.SequenceEqual(File.ReadAllBytes(Path.Combine(directory,"current.wvs")))&&runtimeBefore.SequenceEqual(File.ReadAllBytes(runtime)),
                "disconnecting to reset only the PC leaves the server profile and runtime state byte-for-byte unchanged");
            long ready=DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeSeconds();
            var schedule=new JsonObject
            {
                ["ready"]=ready, ["request"]="synthetic-only", ["proof"]="", ["method"]="totp",
                ["policy"]=new JsonObject { ["limits"]=new JsonObject(), ["trusted_only"]=false, ["wait_seconds"]=0 }
            };
            string frozen=Convert.ToBase64String(Encoding.UTF8.GetBytes(schedule.ToJsonString()));
            using(var opened=await SftpProfileSession.OpenAsync(password,limit.Token))
            {
                var saved=opened.Snapshot();
                saved["files"]!["pc-mode-switch.json"]=frozen;
                await opened.CommitAsync(saved,limit.Token,cause:"standard_switch_requested");
            }
            string listing=Path.Combine(root,"listing");
            Directory.CreateDirectory(listing);
            Directory.CreateDirectory(Path.Combine(listing,"unrelated"));
            Directory.CreateDirectory(Path.Combine(listing,"profile-fixture"));
            File.Copy(Path.Combine(directory,"current.wvs"),Path.Combine(listing,"profile-fixture","current.wvs"));
            var browse=new SftpConnectionSettings
            {
                Host=settings.Host,Port=port,User=settings.User,Directory=listing,
                Fingerprint=fingerprint,PrivateKey=File.ReadAllText(clientKey)
            };
            var folders=await SftpProfileSession.InspectDestinationAsync(browse,true,false,limit.Token,markProfiles:true);
            Check(folders.Folders.Length==2&&folders.ProfileFolders!.SetEquals([listing+"/profile-fixture"]),
                "existing SFTP browser distinguishes the marked profile from an ordinary folder");
            byte[] headWithSchedule=File.ReadAllBytes(Path.Combine(directory,"current.wvs"));
            byte[] priorBootstrap=File.ReadAllBytes(SftpProfileSession.BootstrapPath);
            for(int reopen=0;reopen<3;reopen++)
            {
                SftpProfileSession session;
                if(reopen<2)session=await SftpProfileSession.OpenAsync(password,limit.Token);
                else
                {
                    File.Delete(SftpProfileSession.BootstrapPath);
                    SftpConnectionSettings FreshSettings()=>new()
                    {
                        Host=settings.Host,Port=port,User=settings.User,Directory=directory,
                        Fingerprint=fingerprint,PrivateKey=File.ReadAllText(clientKey)
                    };
                    var preview=await SftpProfileSession.ConnectExistingAsync(FreshSettings(),password,null,limit.Token);
                    preview.Session.Dispose();
                    var opened=await SftpProfileSession.ConnectExistingAsync(FreshSettings(),password,preview.Info,limit.Token);
                    session=opened.Session;
                }

                using(session)
                {
                    var model=await session.DownloadVerifiedSnapshotAsync(limit.Token);
                    string? saved=model["files"]?["pc-mode-switch.json"]?.GetValue<string>();
                    if(saved!=frozen)throw new InvalidOperationException("Reopening or reconnecting changed the saved schedule.");
                    await CheckDeadlineThroughCli(model,ready,limit.Token);
                }
            }
            File.WriteAllBytes(SftpProfileSession.BootstrapPath,priorBootstrap);
            Check(headWithSchedule.SequenceEqual(File.ReadAllBytes(Path.Combine(directory,"current.wvs"))),
                "SFTP reopening and fresh attachment preserve a fixed UTC deadline and report it ready from new CLI processes");
            using(var opened=await SftpProfileSession.OpenAsync(password,limit.Token))await opened.RemoveResetProfileAsync();
            Check(!File.Exists(Path.Combine(directory,"current.wvs"))&&!File.Exists(runtime)&&File.Exists(independent),
                "explicit server deletion removes only the working profile and its runtime file");
        }
        finally { ProfileSaveAudit.Saved-=receipts.Add; }
    }

    private static async Task CheckDeadlineThroughCli(JsonObject memory, long ready, CancellationToken token)
    {
        var request=new JsonObject
        {
            ["request"]=new JsonObject { ["action"]="status", ["root"]=Path.Combine(Path.GetTempPath(),"wv-synthetic-memory") },
            ["memory_profile"]=memory.DeepClone()
        };
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        using var cli=Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,"walletvault-cli.exe"),"--memory-manual")
        {
            UseShellExecute=false,RedirectStandardInput=true,RedirectStandardOutput=true
        })??throw new InvalidOperationException("The synthetic status process could not start.");
        using var terminate=limit.Token.Register(()=>{try{if(!cli.HasExited)cli.Kill(true);}catch(InvalidOperationException){}});
        await cli.StandardInput.WriteLineAsync(request.ToJsonString().AsMemory(),limit.Token);
        cli.StandardInput.Close();
        string? handshake=await cli.StandardOutput.ReadLineAsync(limit.Token);
        string? result=await cli.StandardOutput.ReadLineAsync(limit.Token);
        await cli.WaitForExitAsync(limit.Token);
        if(cli.ExitCode!=0||handshake==null||result==null||
            JsonNode.Parse(result)?["data"] is not JsonObject status||
            status["standard_switch_ready"]?.GetValue<long>()!=ready||
            status["standard_switch_remaining"]?.GetValue<long>()!=0)
            throw new InvalidOperationException("An expired UTC deadline restarted counting down after SFTP reconnect.");
    }

    private static void Check(bool condition,string name)
    {
        if(!condition)throw new InvalidOperationException(name);
        Console.WriteLine("PASS "+name);
    }
}
