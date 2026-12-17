using WalletVault;
using System.Text.Json;

static void Check(bool condition,string message){if(!condition)throw new InvalidOperationException(message);}
string folder=Path.Combine(Path.GetTempPath(),"WalletVault-activity-test-"+Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(folder);
int passed=0;object? startupTailProof=null;
try{
    string[] secrets=["Synthetic-PC-password-only-739!","Synthetic-SFTP-password-only-618!","73194628","SYNTHETICSEEDVALUE-NOT-A-REAL-PHRASE","WVQ4:SYNTHETIC-PAYLOAD-EXCLUDED","ABCD2345EFGH","-----BEGIN OPENSSH PRIVATE KEY-----synthetic-----END OPENSSH PRIVATE KEY-----","synthetic-decrypted-backup-contents"];
    string redaction=Path.Combine(folder,"redaction");
    using(var hub=new ActivityHub(redaction)){
        foreach(string secret in secrets){
            Check(!new SensitiveString(secret).ToString().Contains(secret),"SensitiveString exposed contents");
            Check(!new Secret<string>(secret).ToString().Contains(secret),"Secret exposed contents");
            foreach(object value in new object[]{new SensitiveString(secret),new Secret<string>(secret),secret}){
                bool refused=false;try{hub.LogValue(value);}catch(ArgumentException){refused=true;}Check(refused,"Free/sensitive log argument accepted");
            }
            var id=hub.Start(secret);hub.Progress(id,1,2,secret);hub.Finish(id,ActivityOutcome.Failed,ActivityError.FromFailure("check_backup","Invalid document "+secret));
            hub.LogCode(secret,secret,id);
        }
        var rejected=hub.Start("unlock");hub.Finish(rejected,ActivityOutcome.Failed,ActivityError.FromCode("PASSWORD_NOT_ACCEPTED"),attempt:2);
        Check(hub.Logs.Count(l=>l.OperationId==rejected&&l.Code=="PASSWORD_NOT_ACCEPTED")==1&&hub.Logs.Any(l=>l.Code=="PASSWORD_NOT_ACCEPTED"&&l.Attempt==2),"Rejected unlock attempt is missing or duplicated");
        hub.LogCode("OPERATION_STARTED","app",attempt:123);Check(hub.Logs.Last().Attempt==null,"Attempt counter was attached to unrelated event");
        await hub.FlushAsync();
        string text=hub.ExportRedacted()+hub.ExportText()+string.Join("",Directory.GetFiles(redaction).Select(File.ReadAllText));
        foreach(string secret in secrets)Check(!text.Contains(secret),"Secret leaked through API/journal/export");
    }passed++;

    using(var hub=new ActivityHub(redaction)){
        int callback=0;hub.PersonalReferencePersistence=(_,_)=>callback++;
        var id=hub.Start("check_backup");string path=Path.Combine(folder,"personal-customer-backup.wvbackup");hub.SetFileReference(id,path);
        Check(hub.Items.First(i=>i.Id==id).Subject==path,"RAM file reference missing");Check(callback==1,"Encrypted-reference adapter not notified");
        Check(ActivityReference.Rehydrate("file",path).Value==path,"Encrypted file reference could not be restored");
        Check(ActivityReference.Rehydrate("host","example.test").Value=="example.test","Encrypted host reference could not be restored");
        var wallet=ActivityReference.FromPublicWallet("Synthetic wallet","12345678901234567890123456789012");Check(ActivityReference.Rehydrate(wallet.Kind,wallet.Value).Value==wallet.Value,"Encrypted wallet reference could not be restored");
        foreach(var invalid in new[]{("unknown","free text"),("host","user:password@example.test"),("wallet","secret free text")}){bool refused=false;try{ActivityReference.Rehydrate(invalid.Item1,invalid.Item2);}catch(ArgumentException){refused=true;}Check(refused,"Invalid encrypted reference bypassed factory validation");}
        hub.RecordStage(id,ActivityStage.OpenFile,ActivityOutcome.Completed,TimeSpan.FromMilliseconds(75));hub.Finish(id,ActivityOutcome.Completed);await hub.FlushAsync();
        string output=hub.SafeDetails(hub.Items.First(i=>i.Id==id))+hub.ExportRedacted()+string.Join("",Directory.GetFiles(redaction).Select(File.ReadAllText));
        Check(!output.Contains(path)&&!output.Contains("personal-customer-backup"),"Personal reference entered plain metadata/export");
    }
    using(var hub=new ActivityHub(redaction)){
        var stage=hub.Items.First(i=>i.Action=="check_backup"&&i.State==ActivityOutcome.Completed).Steps.Single();
        Check(stage.Stage==ActivityStage.OpenFile&&stage.Name=="Open file"&&stage.State==ActivityOutcome.Completed&&stage.Duration==TimeSpan.FromMilliseconds(75),"Measured typed stage did not survive restart");
    }
    string invalidStages=Path.Combine(folder,"invalid-stages");
    var stageJournal=new ActivityJournal(invalidStages,4096,()=>DateTimeOffset.UtcNow);
    stageJournal.SaveActivities([new(Guid.NewGuid(),"check_backup",DateTimeOffset.UtcNow,DateTimeOffset.UtcNow,ActivityOutcome.Completed,null,null,false,[new(ActivityStage.OpenFile,ActivityOutcome.Completed,TimeSpan.FromMilliseconds(75)),new((ActivityStage)999,ActivityOutcome.Completed,TimeSpan.Zero),new(ActivityStage.InspectBackup,(ActivityOutcome)999,TimeSpan.Zero),new(ActivityStage.CreateArchive,ActivityOutcome.Completed,TimeSpan.FromTicks(-1)),new(ActivityStage.PhoneApproval,ActivityOutcome.Completed,TimeSpan.FromDays(31))])]);
    using(var hub=new ActivityHub(invalidStages)){Check(hub.Items.Single().Steps.Count==1&&hub.Items.Single().Steps.Single().Duration==TimeSpan.FromMilliseconds(75),"Untrusted persisted stage enum or duration bypassed validation");}passed++;

    string nullRows=Path.Combine(folder,"null-metadata-rows");Directory.CreateDirectory(nullRows);
    string nullPath=Path.Combine(nullRows,"activity-metadata.json");
    foreach(string document in new[]{"null","[null]"}){
        File.WriteAllText(nullPath,document);using var hub=new ActivityHub(nullRows);
        Check(hub.Items.Count==0,"Null metadata document or row became an activity");await hub.FlushAsync();
    }
    var nullAction=new ActivityJournal.Entry(Guid.NewGuid(),null!,DateTimeOffset.UtcNow,DateTimeOffset.UtcNow,ActivityOutcome.Completed,null,null,false,[null!,new(ActivityStage.OpenFile,ActivityOutcome.Completed,TimeSpan.FromMilliseconds(25))]);
    File.WriteAllText(nullPath,JsonSerializer.Serialize(new object?[]{null,nullAction}));
    using(var hub=new ActivityHub(nullRows)){
        var item=hub.Items.Single();Check(item.Id==nullAction.Id&&item.Action=="operation"&&item.Name=="Action","Null journal action bypassed controlled fallback");
        Check(item.Steps.Count==1&&item.Steps.Single().Stage==ActivityStage.OpenFile,"Null stage prevented restoring a valid measured stage");await hub.FlushAsync();
    }passed++;

    using(var hub=new ActivityHub()){
        var id=hub.Start("check_backup");hub.Finish(id,ActivityOutcome.Cancelled);Check(hub.Items[0].State==ActivityOutcome.Cancelled,"Cancellation state lost");Check(hub.Logs.Last().Level=="INFO"&&hub.Logs.Last().Code=="USER_CANCELLED","Cancellation logged as error");
        id=hub.Start("monero_node_sync");hub.Progress(id,976,1000,"Syncing node");Check(hub.Items[0].Progress==97.6,"Sync percentage incorrect");hub.Finish(id,ActivityOutcome.Info,ActivityError.FromCode("MONERO_NODE_SYNCING"));Check(hub.Logs.Last().Level=="INFO","Sync information became error");
        id=hub.Start("app_start");hub.Finish(id,ActivityOutcome.Info);Check(hub.Logs.Last().Code=="OPERATION_INFO"&&hub.Logs.Last().Level=="INFO","Info outcome became unknown error");
        Check(ActivityHub.OperationName("storage_password_check")=="Check PC password"&&ActivityHub.OperationName("unlock")=="Unlock WalletVault","Password check was confused with unlocking");
        foreach(string action in new[]{"set_pc_password","backup_readiness","prepare_recovery","rotate_pc","migrate_pc","recover_pending"})Check(ActivityHub.OperationName(action)!="Action","Known maintenance action lost its controlled name");
        Check(hub.Items.All(i=>i.Steps.Count==0),"Invented stages or stage durations were recorded");
        hub.RecordStage(id,ActivityStage.OpenFile,ActivityOutcome.Completed,TimeSpan.FromMilliseconds(75));
        var step=hub.Items.First(i=>i.Id==id).Steps.Single();Check(step.Name=="Open file"&&step.State==ActivityOutcome.Completed&&step.Duration==TimeSpan.FromMilliseconds(75),"Measured typed stage was changed or omitted");
        foreach(var invalid in new[]{((ActivityStage)999,TimeSpan.Zero),(ActivityStage.InspectBackup,TimeSpan.FromTicks(-1)),(ActivityStage.PhoneApproval,TimeSpan.FromDays(31))}){bool refused=false;try{hub.RecordStage(id,invalid.Item1,ActivityOutcome.Completed,invalid.Item2);}catch(ArgumentOutOfRangeException){refused=true;}Check(refused,"Invalid stage or fabricated duration bound was accepted");}
    }passed++;

    DateTimeOffset now=DateTimeOffset.UtcNow;
    using(var hub=new ActivityHub(clock:()=>now)){
        for(int i=0;i<550;i++){var id=hub.Start("check_backup");hub.Finish(id,ActivityOutcome.Completed);}
        Check(hub.Items.Count==500,"Activity capacity is not bounded");now=now.AddDays(31);hub.Prune();Check(hub.Items.Count==0&&hub.Logs.Count==0,"Activity/log time retention failed");
    }passed++;

    string clearHistory = Path.Combine(folder, "clear-history");
    Guid completed, active, resolved, failed, warning, unseen;
    int clearLogCount;
    using (var hub = new ActivityHub(clearHistory))
    {
        completed = hub.Start("backup_full");
        hub.Finish(completed, ActivityOutcome.Completed);
        active = hub.Start("monero_node_sync");
        resolved = hub.RecordProviderFailure("ethereum", null);
        failed = hub.RecordProviderFailure("solana", null);
        unseen = hub.RecordProviderFailure("bitcoin", null);
        warning = hub.Start("operation");
        hub.Finish(warning, ActivityOutcome.Warning);
        hub.MarkSeen(failed);
        hub.ResolveProviderFailure(resolved);
        clearLogCount = hub.Logs.Count;
        hub.ClearNonRunning();
        Check(hub.Items.Where(i => !i.Cleared).Single().Id == active, "Clear all left finished entries or hid the running operation");
        Check(hub.FailureCount == 0 && hub.UnseenFailureCount == 0, "Clear all left failure counters");
        await hub.FlushAsync();
    }
    using (var hub = new ActivityHub(clearHistory))
    {
        Check(new[] {completed, resolved, failed, unseen, warning}.All(id => hub.Items.Single(i => i.Id == id).Cleared),
            "Cleared rows returned after restart");
        Check(hub.FailureCount == 0 && hub.UnseenFailureCount == 0 && hub.Logs.Count == clearLogCount,
            "Clear all did not persist counters or changed the diagnostic log");
        Guid newFailure = hub.RecordProviderFailure("solana", failed);
        Check(newFailure != failed && hub.FailureCount == 1 && hub.UnseenFailureCount == 1,
            "A new RPC failure was merged into a cleared entry");
    }
    passed++;

    using (var hub = new ActivityHub(clock: () => now))
    {
        var id = hub.RecordProviderFailure("ethereum", null);
        var row = hub.Items.Single();
        Check(hub.BeginProviderRetry(id) && row.State == ActivityOutcome.Running &&
            row.Id == id && row.Error == null && row.Name == "Ethereum RPC retry",
            "Provider retry did not start in the original row");
        Check(!hub.BeginProviderRetry(id) && hub.FailureCount == 0,
            "A retry started twice or remained counted as failed");
        hub.Finish(id, ActivityOutcome.Failed, ActivityError.FromCode("RPC_UNAVAILABLE", "rpc"));
        Check(row.State == ActivityOutcome.Failed && hub.Items.Count == 1 && hub.FailureCount == 1,
            "Failed retry duplicated or lost the provider row");
        Check(hub.BeginProviderRetry(id), "A failed provider retry could not be repeated");
        hub.Finish(id, ActivityOutcome.Completed);
        Check(row.Name == "Ethereum RPC available" && row.State == ActivityOutcome.Completed &&
            hub.FailureCount == 0 && hub.UnseenFailureCount == 0,
            "Successful retry kept the provider failure visible as failed");
    }
    passed++;

    string restarted = Path.Combine(folder, "session-failures");
    Guid sftpFailure, phoneFailure;
    using (var hub = new ActivityHub(restarted))
    {
        sftpFailure = hub.Start("sftp_connect");
        hub.Finish(sftpFailure, ActivityOutcome.Failed, ActivityError.FromCode("SFTP_SESSION_IN_USE"));
        phoneFailure = hub.Start("verify_batch");
        hub.Finish(phoneFailure, ActivityOutcome.Failed, ActivityError.FromCode("PHONE_PROFILE_MISMATCH"));
        Check(hub.UnseenFailureCount == 2, "Unseen failures did not count in the current session");
        await hub.FlushAsync();
    }
    using (var hub = new ActivityHub(restarted))
    {
        Check(hub.UnseenFailureCount == 0 && hub.FailureCount == 2 &&
            hub.Items.All(item => !item.Seen && item.RestoredFromJournal) &&
            hub.Logs.Any(line => line.OperationId == sftpFailure && line.Code == "SFTP_SESSION_IN_USE"),
            "Restart hid failure history or raised historical failures as new");
        var repeated = hub.Start("verify_batch");
        hub.Finish(repeated, ActivityOutcome.Failed, ActivityError.FromCode("PHONE_PROFILE_MISMATCH"));
        Check(hub.UnseenFailureCount == 1 && hub.Items.Single(item => item.IsNewSessionFailure).Id == phoneFailure,
            "A new occurrence merged into an old row did not count in this session");
        hub.MarkSeen(phoneFailure);
        Check(hub.UnseenFailureCount == 0 && hub.FailureCount == 2, "Reading the alert dropped its diagnosis");
        await hub.FlushAsync();
    }
    using (var hub = new ActivityHub(restarted))
        Check(hub.UnseenFailureCount == 0 && hub.FailureCount == 2 && hub.Items.Count == 2,
            "Repeated restart did not preserve the old failure rows without a badge");
    passed++;

    string rotation=Path.Combine(folder,"rotation");
    using(var hub=new ActivityHub(rotation,maxLogBytes:512)){
        for(int i=0;i<40;i++){hub.LogCode("PASSWORD_NOT_ACCEPTED","app",attempt:i+1);await hub.FlushAsync();}
        var files=Directory.GetFiles(rotation,"activity-log*.jsonl");Check(files.Length==5,"Logs did not rotate into 5 bounded files");Check(files.All(p=>new FileInfo(p).Length<=512),"Rotation exceeded configured bound");
        foreach(string path in files)File.SetLastWriteTimeUtc(path,DateTime.UtcNow.AddDays(-15));
    }
    using(var hub=new ActivityHub(rotation)){await hub.FlushAsync();Check(Directory.GetFiles(rotation,"activity-log*.jsonl").Length==0,"Expired log files survived startup cleanup");}passed++;

    // Appends within a minute must not scan log files again. Advancing the
    // injected clock makes the next append perform the deferred retention sweep.
    string sweep=Path.Combine(folder,"sweep");DateTimeOffset sweepNow=DateTimeOffset.UtcNow;
    var journal=new ActivityJournal(sweep,4096,()=>sweepNow);
    string oldLog=Path.Combine(sweep,"activity-log.4.jsonl");File.WriteAllText(oldLog,"expired");File.SetLastWriteTimeUtc(oldLog,sweepNow.AddDays(-15).UtcDateTime);
    var safeLine=new SafeLogLine(sweepNow,"INFO","app","Action started",null,"OPERATION_STARTED",null);
    journal.Append(safeLine);Check(File.Exists(oldLog),"Each append unexpectedly triggered a retention sweep");
    sweepNow=sweepNow.AddMinutes(1);journal.Append(safeLine with{Time=sweepNow});Check(!File.Exists(oldLog),"Deferred retention sweep did not run after its interval");

    string mixed=Path.Combine(folder,"mixed-age");Directory.CreateDirectory(mixed);
    string mixedPath=Path.Combine(mixed,"activity-log.jsonl");
    var stale=new SafeLogLine(DateTimeOffset.UtcNow.AddDays(-15),"INFO","app","Action started",null,"OPERATION_STARTED",null);
    var current=stale with{Time=DateTimeOffset.UtcNow,Code="OPERATION_COMPLETED",Message="Action completed"};
    File.WriteAllLines(mixedPath,[JsonSerializer.Serialize(stale),JsonSerializer.Serialize(current)]);
    using(var hub=new ActivityHub(mixed)){await hub.FlushAsync();Check(hub.Logs.Count==1,"Mixed-age log retained expired entry");Check(!File.ReadAllText(mixedPath).Contains(stale.Time.ToString("O")),"Expired prefix remained in recently-written log");}passed++;

    string tampered=Path.Combine(folder,"tampered");Directory.CreateDirectory(tampered);
    string payload=secrets[0];
    File.WriteAllText(Path.Combine(tampered,"activity-log.jsonl"),JsonSerializer.Serialize(new SafeLogLine(DateTimeOffset.UtcNow,"ERROR",payload,payload,Guid.NewGuid(),"FILE_NOT_FOUND",null))+"\n");
    using(var hub=new ActivityHub(tampered)){Check(!hub.ExportRedacted().Contains(payload),"Stored legacy text escaped catalog validation");Check(hub.Logs.Single().Message=="File not found","Safe error catalog was not reapplied");}passed++;

    string largeJournal=Path.Combine(folder,"large-startup-tail");Directory.CreateDirectory(largeJournal);
    const int journalRows=20037;var journalClock=DateTimeOffset.UtcNow;
    Guid SyntheticOperation(int index)=>new(index,0,0,new byte[8]);
    string largeLog=Path.Combine(largeJournal,"activity-log.jsonl");
    using(var writer=new StreamWriter(largeLog))for(int i=0;i<journalRows;i++)writer.WriteLine(JsonSerializer.Serialize(new SafeLogLine(journalClock.AddMilliseconds(i),"INFO","app","Synthetic raw text must be canonicalized",SyntheticOperation(i),"OPERATION_STARTED",null)));
    Check(new FileInfo(largeLog).Length<10*1024*1024,"Oversized-tail regression exceeded a real journal file bound");
    var restoreClock=System.Diagnostics.Stopwatch.StartNew();
    using(var hub=new ActivityHub(largeJournal,()=>journalClock)){
        restoreClock.Stop();Check(hub.Logs.Count==10000,"Startup did not retain exactly the bounded journal tail");
        Check(hub.Logs.First().OperationId==SyntheticOperation(journalRows-10000)&&hub.Logs.Last().OperationId==SyntheticOperation(journalRows-1),"Startup tail has the wrong first or last operation");
        Check(hub.Logs.Select(l=>l.Time).SequenceEqual(Enumerable.Range(journalRows-10000,10000).Select(i=>journalClock.AddMilliseconds(i))),"Startup tail order changed");
        Check(hub.Logs.All(l=>l.Message=="Action started"&&l.Source=="app"),"Startup tail bypassed canonicalization");await hub.FlushAsync();
    }
    var allRows=new ActivityJournal(largeJournal,10*1024*1024,()=>journalClock).ReadLogs().ToArray();
    IEnumerable<SafeLogLine> StreamRows(){foreach(var line in allRows)yield return line;}
    var legacy=new CountedLogCollection();var oldClock=System.Diagnostics.Stopwatch.StartNew();foreach(var line in allRows){legacy.Add(line);if(legacy.Count>10000)legacy.RemoveAt(0);}oldClock.Stop();
    var bounded=new CountedLogCollection();var boundedClock=System.Diagnostics.Stopwatch.StartNew();foreach(var line in StreamRows().TakeLast(10000))bounded.Add(line);boundedClock.Stop();
    Check(legacy.SequenceEqual(bounded)&&bounded.Additions==10000&&bounded.Removals==0,"Bounded-tail algorithm changed contents or mutated the collection excessively");
    Check(legacy.Removals==journalRows-10000&&legacy.ShiftedReferences==(long)(journalRows-10000)*10000,"Legacy operation proof did not model its actual RemoveAt shifts");
    startupTailProof=new{rows=journalRows,restore_ms=restoreClock.Elapsed.TotalMilliseconds,legacy_ms=oldClock.Elapsed.TotalMilliseconds,bounded_ms=boundedClock.Elapsed.TotalMilliseconds,legacy_additions=legacy.Additions,legacy_removals=legacy.Removals,legacy_reference_shifts=legacy.ShiftedReferences,bounded_additions=bounded.Additions,bounded_removals=bounded.Removals,scope="Synthetic collection algorithm timings; actual startup journal semantics verified separately"};passed++;

    var backupCodes=new[]{"BACKUP_INCOMPLETE_JSON","BACKUP_INVALID_JSON","BACKUP_NOT_WALLETVAULT","BACKUP_MAGIC_MISMATCH","BACKUP_UNSUPPORTED_VERSION","BACKUP_INVALID_STRUCTURE","FILE_NOT_FOUND"};
    Check(backupCodes.Select(c=>ActivityError.FromCode(c).Title).Distinct().Count()==backupCodes.Length,"Provable backup classes do not have distinct titles");
    Check(backupCodes.All(c=>!ActivityError.FromCode(c).Fix.Contains("transaction",StringComparison.OrdinalIgnoreCase)),"Payment guidance entered backup errors");passed++;
    var timeout=ActivityError.FromCode("REQUEST_TIMED_OUT");Check(timeout.Title=="Action timed out"&&timeout.Retryable&&timeout.Step=="Wait for result","Backend deadline was confused with a user cancellation");

    Check(!ActivityRedaction.MaskPersonal("https://person:password@example.test/path SHA256:abcdefghijklmnopqrstuvwxyz1234567890 192.0.2.1").Contains("password"),"Personal detail mask leaked endpoint credentials");passed++;
    var privatePaths=new (string Name,string Value)[]{
        ("normalized-home",@"%USERPROFILE%\Desktop\Private Team\private-wallet.backup"),
        ("normalized-local",@"%LOCALAPPDATA%\WalletVault\Private Team\records.json"),
        ("normalized-roaming",@"%APPDATA%\WalletVault\Private Team\signed payment.wvsigned"),
        ("normalized-case-forward-slash",@"%localappdata%/WalletVault/Private Team/archive.wvbackup"),
        ("normalized-adjacent-home-prefix",@"%USERPROFILE%2\Private Team\archive.wvbackup"),
        ("unc",@"\\private-server\private-share\Private Team\archive.wvbackup"),
        ("unc-spaces",@"\\private-server\private share\Private Team\signed payment.wvsigned"),
        ("actual-home-prefix",Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),"Desktop","Private Team","private-wallet.backup"))
    };
    foreach(var sample in privatePaths){
        string output=ActivityRedaction.MaskPersonal("Location: "+sample.Value+"\r\nHealth: ready");
        Check(!output.Contains("Private Team")&&!output.Contains("private-wallet")&&!output.Contains("private-server")&&!output.Contains("private-share"),"Personal path marker survived masking: "+sample.Name);
        Check(output.Contains("Health: ready"),"Path masking consumed another line: "+sample.Name);
        Check(output=="Location: [path masked]\r\nHealth: ready","A personal path tail remained visible: "+sample.Name);
    }
    Check(ActivityRedaction.MaskPersonal("Action completed")=="Action completed","Non-personal status text changed during masking");passed++;
    var previousContext=SynchronizationContext.Current;
    var ownerContext=new QueuedTestContext();
    try{
        SynchronizationContext.SetSynchronizationContext(ownerContext);
        using var hub=new ActivityHub();
        // WPF may replace its DispatcherSynchronizationContext instance while
        // staying on the owning UI thread. Mutations must remain synchronous.
        SynchronizationContext.SetSynchronizationContext(new QueuedTestContext());
        var immediate=hub.Start("check_backup");hub.Finish(immediate,ActivityOutcome.Failed,ActivityError.FromCode("FILE_NOT_FOUND"));
        Check(hub.Items.Single().Id==immediate&&hub.Items.Single().Error?.Code=="FILE_NOT_FOUND"&&ownerContext.Pending==0,"Same owner thread queued an immediate failure because its context instance changed");
        Guid other=Guid.Empty;
        Exception? dispatchError=null;var dispatchThread=new Thread(()=>{try{other=hub.Start("activity_copy");hub.Finish(other,ActivityOutcome.Failed,ActivityError.FromCode("CLIPBOARD_UNAVAILABLE"));}catch(Exception error){dispatchError=error;}});dispatchThread.Start();
        Check(dispatchThread.Join(TimeSpan.FromSeconds(5))&&dispatchError==null,"Cross-thread dispatch did not return cleanly");
        Check(hub.Items.Count==1&&ownerContext.Pending==2,"Cross-thread mutation bypassed the captured dispatcher");
        ownerContext.Drain();
        Check(hub.Items.First().Id==other&&hub.Items.First().Error?.Code=="CLIPBOARD_UNAVAILABLE"&&ownerContext.Pending==0,"Cross-thread Start/Finish dispatch order was lost");
        Check(ActivityHub.OperationName("activity_copy")=="Copy redacted activity"&&ActivityHub.OperationName("activity_export")=="Export redacted activity","Activity copy/export lost controlled names");
        Check(ActivityError.FromCode("FILE_WRITE_FAILED").Title=="Export file could not be written","Export write failure was confused with reading a file");
    }finally{SynchronizationContext.SetSynchronizationContext(previousContext);}passed++;
    string? oldPreferencePath=ActivityPanelPreferences.PathOverride;
    string preferencePath=Path.Combine(folder,"panel-ui.json");
    try{
        ActivityPanelPreferences.PathOverride=preferencePath;
        var preferences=new ActivityPanelPreferences{Mode=secrets[0],Width=double.NaN,Height=double.NegativeInfinity,Left=double.PositiveInfinity,Top=100001,Tab=secrets[0],ActivityFilter=secrets[0],LogSource=secrets[0],MinimumLogLevel=secrets[0]};
        preferences.Save();var restored=ActivityPanelPreferences.Load();
        Check(restored.Mode=="floating"&&restored.Width==640&&restored.Height==800&&restored.Left==null&&restored.Top==null&&restored.Tab=="activity"&&restored.ActivityFilter=="all"&&restored.LogSource=="all"&&restored.MinimumLogLevel=="INFO","Unsafe panel preference values survived normalization");
        Check(!File.ReadAllText(preferencePath).Contains(secrets[0]),"Arbitrary preference text was persisted");
        File.WriteAllText(preferencePath,"{\"LogLevel\":\"ERROR\"}");
        Check(ActivityPanelPreferences.Load().MinimumLogLevel=="INFO","The old filter still hides profile save results after an upgrade");
        preferences.Width=9000;preferences.Height=-1;preferences.Mode="popout";preferences.Tab="log";preferences.ActivityFilter="failed";preferences.LogSource="phone";preferences.MinimumLogLevel="ERROR";preferences.MaskAddresses=false;preferences.Save();restored=ActivityPanelPreferences.Load();
        Check(restored.Width==1000&&restored.Height==320&&restored.Mode=="popout"&&restored.Tab=="log"&&restored.ActivityFilter=="failed"&&restored.LogSource=="phone"&&restored.MinimumLogLevel=="ERROR"&&!restored.MaskAddresses,"Allowed panel preferences failed atomic roundtrip");
        preferences.Width=-10;preferences.Mode="pinned";preferences.Save();Check(ActivityPanelPreferences.Load().Width==420,"Panel width lower bound was not enforced");
        File.WriteAllText(preferencePath,JsonSerializer.Serialize(new{Mode="floating",Search=secrets[0],Context=secrets[0],User=secrets[0],PathOverride=secrets[0]}));restored=ActivityPanelPreferences.Load();restored.Save();
        string saved=File.ReadAllText(preferencePath);Check(!saved.Contains(secrets[0])&&!saved.Contains("Search")&&!saved.Contains("Context")&&!saved.Contains("PathOverride"),"Personal search/context escaped into preference persistence");
        Check(Directory.GetFiles(folder,"panel-ui.json.*.pending").Length==0,"Atomic preference replacement left a pending file");
        File.WriteAllText(preferencePath,new string('x',8193));Check(ActivityPanelPreferences.Load().Width==640,"Oversized preference document bypassed read bound");
    }finally{ActivityPanelPreferences.PathOverride=oldPreferencePath;}passed++;
    string profileLog=Path.Combine(folder,"profile-save");
    using(var profileAudit=new ActivityHub(profileLog))
    {
        profileAudit.RecordProfileSave(new(DateTimeOffset.UtcNow,"update_record","192.0.2.14","/wallets/private",
            8,5242880,Removed:5));
        profileAudit.RecordProfileSave(new(DateTimeOffset.UtcNow,"delete_record",null,Path.Combine(folder,"private"),
            null,0,"PROFILE_SAVE_PERMISSION"));
        Check(profileAudit.Items.Count==2&&profileAudit.Logs.Count==2,"A profile save should emit exactly one Activity item and one log row");
        Check(profileAudit.Logs[0].Message.Contains("5 old revisions removed")&&profileAudit.Logs[0].Message.Contains("Upload verified"),
            "Verified SFTP cleanup result is missing");
        Check(profileAudit.Items[0].State==ActivityOutcome.Failed&&profileAudit.Items[0].Error?.Code=="PROFILE_SAVE_PERMISSION",
            "Local storage failure did not retain the specific reason");
        var edit=Guid.NewGuid();
        profileAudit.RecordProfileSave(new(DateTimeOffset.UtcNow,"update_record",null,folder,null,0,
            "PROFILE_SAVE_PERMISSION",OperationId:edit));
        profileAudit.RecordRecordFailure(edit,"update_record",ActivityError.FromCode("PROFILE_SAVE_UNCONFIRMED"));
        Check(profileAudit.Items.Count(i=>i.Id==edit)==1&&profileAudit.Logs.Count(line=>line.OperationId==edit)==1,
            "Record edit emitted an extra Activity entry for a reported save failure");
        for(int revision=1;revision<=16;revision++)
            profileAudit.RecordProfileSave(new(DateTimeOffset.UtcNow,"verify_batch","192.0.2.14","/wallets/private",
                revision,1024,Runtime:true));
        Check(profileAudit.Items.Count==3&&profileAudit.Logs.Count(line=>line.Level=="DEBUG")==16,
            "Internal SFTP checkpoints flooded Activity or lost DEBUG evidence");
        var unrelated=Guid.NewGuid();
        var move=Guid.NewGuid();
        var destination=ActivityError.FromCode("LOCAL_PROFILE_DESTINATION_IN_USE","local");
        profileAudit.RecordRecordFailure(unrelated,"sftp_connect",ActivityError.FromCode("SFTP_DIRECTORY_MISSING","sftp"));
        profileAudit.RecordRecordFailure(move,"move_profile_local",destination);
        profileAudit.ResolveStorageMoveFailures("move_profile_local");
        Check(profileAudit.Items.Single(row=>row.Id==move).Resolved&&!profileAudit.Items.Single(row=>row.Id==unrelated).Resolved,
            "A successful move did not clear just its own failures");
        await profileAudit.FlushAsync();
    }
    using(var profileAudit=new ActivityHub(profileLog))
    {
        Check(profileAudit.Logs.Count==21&&profileAudit.Logs[0].ProfileSave?.Revision==8&&
            profileAudit.Items.Any(row=>row.ProfileSave?.Cause=="delete_record"),"Profile save evidence did not persist across reopen");
        string redacted=profileAudit.ExportRedacted()+profileAudit.ExportText()+profileAudit.SafeDetails(profileAudit.Items[1]);
        Check(!redacted.Contains("192.0.2.14")&&!redacted.Contains("/wallets/private")&&!redacted.Contains(folder),
            "Private storage location escaped redaction");
    }
    passed++;
    Console.WriteLine(JsonSerializer.Serialize(new{passed,failed=0,scope="WPF-independent synthetic activity, redaction, retention and preference regressions",startup_tail=startupTailProof}));
}finally{Directory.Delete(folder,true);}

sealed class QueuedTestContext : SynchronizationContext
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<(SendOrPostCallback Callback,object? State)> pending=new();
    public int Pending=>pending.Count;
    public override void Post(SendOrPostCallback callback,object? state)=>pending.Enqueue((callback,state));
    public void Drain(){while(pending.TryDequeue(out var work))work.Callback(work.State);}
}

sealed class CountedLogCollection : System.Collections.ObjectModel.ObservableCollection<SafeLogLine>
{
    public int Additions {get;private set;}
    public int Removals {get;private set;}
    public long ShiftedReferences {get;private set;}
    protected override void InsertItem(int index,SafeLogLine item){Additions++;base.InsertItem(index,item);}
    protected override void RemoveItem(int index){Removals++;ShiftedReferences+=Count-index-1;base.RemoveItem(index);}
}
