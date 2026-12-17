using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WalletVault;

// Explicit isolated directory, two OS processes and real CurrentUser DPAPI.
// Outputs contain only synthetic assertion names and booleans, never references.
if(!OperatingSystem.IsWindows())throw new PlatformNotSupportedException("These regressions require native Windows DPAPI.");
if(args.Length!=2||args[0] is not ("--write" or "--read"))throw new ArgumentException("Use --write or --read with a new isolated synthetic directory.");
string root=Path.GetFullPath(args[1]);
if(Path.GetFileName(root).StartsWith("qa0343-activity-",StringComparison.Ordinal)!=true)throw new ArgumentException("Use a dedicated qa0343-activity- directory.");
string marker=Path.Combine(root,"SYNTHETIC-REFERENCES-ONLY");
const string markerText="WalletVault ActivityReference native regression sandbox v1";
if(args[0]=="--write")
{
    if(Directory.Exists(root))throw new IOException("Synthetic destination must not exist.");
    Directory.CreateDirectory(root);File.WriteAllText(marker,markerText);
}
else if(!File.Exists(marker)||File.ReadAllText(marker)!=markerText)throw new IOException("Synthetic marker required.");

string profileA=Path.Combine(root,"profile-a"),profileB=Path.Combine(root,"profile-b"),journal=Path.Combine(root,"safe-journal");
string serverOnlyProfile=Path.Combine(root,"server-only-confirmation");
var serverConfirmedAt=new DateTimeOffset(2026,12,2,12,0,0,TimeSpan.Zero);
string AFile=Path.Combine(profileA,"desktop","activity-references.dpapi"),BFile=Path.Combine(profileB,"desktop","activity-references.dpapi");
string fileA=Path.Combine(root,"synthetic-reference-a.wvbackup"),fileB=Path.Combine(root,"synthetic-reference-b.wvbackup");
const string hostA="synthetic-reference-a.example",walletLabel="Synthetic reference wallet",walletAddress="12345678901234567890123456789012";
var results=new List<object>();int passed=0,failed=0;
void Check(bool ok){if(!ok)throw new InvalidOperationException("Synthetic assertion failed.");}
async Task Case(string name,Func<Task> work)
{
    try{await work();passed++;results.Add(new{name,passed=true});}
    catch(Exception e){failed++;results.Add(new{name,passed=false,exception=e.GetType().Name});}
}
string[] markers=[fileA,fileB,hostA,walletLabel,walletAddress];
bool HasAnyMarker(byte[] bytes)=>markers.Any(m=>bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(m))>=0||bytes.AsSpan().IndexOf(Encoding.Unicode.GetBytes(m))>=0);
void CheckSafeJournal(ActivityHub hub)
{
    string exported=hub.ExportRedacted()+hub.ExportText()+string.Concat(hub.Items.Select(hub.SafeDetails));
    Check(!markers.Any(exported.Contains));
    foreach(string path in Directory.GetFiles(journal))Check(!HasAnyMarker(File.ReadAllBytes(path)));
}
void WriteProtected(string path,string json)
{
    byte[] plain=Encoding.UTF8.GetBytes(json),encrypted=ProtectedData.Protect(plain,null,DataProtectionScope.CurrentUser);
    try{RemoteProfileCrypto.AtomicLocal(path,encrypted);}finally{CryptographicOperations.ZeroMemory(plain);CryptographicOperations.ZeroMemory(encrypted);}
}

if(args[0]=="--write")
{
    await Case("sftp_confirmation_persisted_without_a_local_reference",async()=>
    {
        CoreClient.DataRoot=serverOnlyProfile;
        using var hub=new ActivityHub();var shell=new MainWindow(hub);shell.AttachForTest();
        Check(hub.Items.Count==0&&!shell.HasArchiveForTest);
        shell.ConfirmedArchiveForTest=serverConfirmedAt;
        await shell.SaveForTest();
        Check(File.Exists(Path.Combine(serverOnlyProfile,"desktop","activity-references.dpapi")));
    });
    await Case("native_dpapi_write_profiles_and_safe_journal",async()=>
    {
        CoreClient.DataRoot=profileA;
        Guid a,b,c,d;
        using(var hub=new ActivityHub(journal))
        {
            var shell=new MainWindow(hub);shell.AttachForTest();
            a=hub.Start("backup_full");hub.SetFileReference(a,fileA);hub.Finish(a,ActivityOutcome.Completed);
            b=hub.Start("sftp_connect");hub.SetReference(b,ActivityReference.FromHost(hostA));hub.Finish(b,ActivityOutcome.Completed);
            c=hub.Start("balance");hub.SetReference(c,ActivityReference.FromPublicWallet(walletLabel,walletAddress));hub.Finish(c,ActivityOutcome.Completed);
            await shell.SaveForTest();await hub.FlushAsync();
            Check(File.Exists(AFile)&&!HasAnyMarker(File.ReadAllBytes(AFile)));CheckSafeJournal(hub);
        }
        CoreClient.DataRoot=profileB;
        using(var hub=new ActivityHub(journal))
        {
            var shell=new MainWindow(hub);shell.AttachForTest();
            Check(hub.Items.All(i=>i.Subject=="")&&!shell.HasArchiveForTest);
            d=hub.Start("check_backup");hub.SetFileReference(d,fileB);hub.Finish(d,ActivityOutcome.Completed);
            await shell.SaveForTest();await hub.FlushAsync();
            Check(File.Exists(BFile)&&!HasAnyMarker(File.ReadAllBytes(BFile)));CheckSafeJournal(hub);
        }
        File.WriteAllText(Path.Combine(root,"ids.json"),JsonSerializer.Serialize(new[]{a,b,c,d}));
        Check(Directory.GetFiles(profileA,"*.tmp",SearchOption.AllDirectories).Length==0&&Directory.GetFiles(profileB,"*.tmp",SearchOption.AllDirectories).Length==0);
    });
}
else
{
    var ids=JsonSerializer.Deserialize<Guid[]>(File.ReadAllText(Path.Combine(root,"ids.json")))!;
    byte[] originalA=File.ReadAllBytes(AFile),originalB=File.ReadAllBytes(BFile);
    await Case("separate_process_restores_sftp_only_date_without_activity_history",()=>
    {
        CoreClient.DataRoot=serverOnlyProfile;
        using var hub=new ActivityHub();var shell=new MainWindow(hub);shell.AttachForTest();
        Check(hub.Items.Count==0&&shell.ConfirmedArchiveForTest==serverConfirmedAt);
        shell.LockForTest();Check(!shell.HasArchiveForTest);shell.UnlockForTest();
        Check(shell.ConfirmedArchiveForTest==serverConfirmedAt);
        return Task.CompletedTask;
    });
    await Case("separate_process_restart_a_exact_references_and_profile_status",async()=>
    {
        CoreClient.DataRoot=profileA;using var hub=new ActivityHub(journal);var shell=new MainWindow(hub);shell.AttachForTest();
        Check(hub.Items.Single(i=>i.Id==ids[0]).Subject==fileA);
        Check(hub.Items.Single(i=>i.Id==ids[1]).Subject==hostA);
        Check(hub.Items.Single(i=>i.Id==ids[2]).Subject==walletLabel+" · "+walletAddress);
        Check(hub.Items.Single(i=>i.Id==ids[3]).Subject==""&&hub.Items.Count(i=>i.Reference!=null)==3&&shell.HasArchiveForTest);
        await hub.FlushAsync();CheckSafeJournal(hub);
    });
    await Case("separate_process_restart_b_does_not_associate_a_global_operations",async()=>
    {
        CoreClient.DataRoot=profileB;using var hub=new ActivityHub(journal);var shell=new MainWindow(hub);shell.AttachForTest();
        Check(hub.Items.Single(i=>i.Id==ids[3]).Subject==fileB&&hub.Items.Where(i=>ids.Take(3).Contains(i.Id)).All(i=>i.Subject==""));
        Check(hub.Items.Count(i=>i.Reference!=null)==1&&shell.HasArchiveForTest);
        await hub.FlushAsync();CheckSafeJournal(hub);
    });
    await Case("lock_clears_ram_load_and_save_blocked_unlock_rehydrates",async()=>
    {
        CoreClient.DataRoot=profileA;using var hub=new ActivityHub(journal);var shell=new MainWindow(hub);shell.AttachForTest();
        shell.LockForTest();Check(hub.Items.All(i=>i.Subject=="")&&!shell.HasArchiveForTest);
        shell.LoadForTest();await shell.SaveForTest();Check(hub.Items.All(i=>i.Subject=="")&&File.ReadAllBytes(AFile).AsSpan().SequenceEqual(originalA));
        shell.UnlockForTest();Check(hub.Items.Count(i=>i.Reference!=null)==3&&shell.HasArchiveForTest);
        await hub.FlushAsync();CheckSafeJournal(hub);
    });
    await Case("queued_save_epoch_change_does_not_write_another_profile",async()=>
    {
        CoreClient.DataRoot=profileA;using var hub=new ActivityHub(journal);var shell=new MainWindow(hub);shell.AttachForTest();
        await shell.HoldSaveGateForTest();var pending=shell.SaveForTest();Check(!pending.IsCompleted);
        shell.NewEpochForTest();CoreClient.DataRoot=profileB;shell.ReleaseSaveGateForTest();await pending;
        Check(File.ReadAllBytes(AFile).AsSpan().SequenceEqual(originalA)&&File.ReadAllBytes(BFile).AsSpan().SequenceEqual(originalB));
    });
    await Case("remote_adapter_dpapi_payload_and_changed_session_guard",async()=>
    {
        CoreClient.DataRoot=profileA;using var hub=new ActivityHub(journal);var shell=new MainWindow(hub);shell.AttachForTest();
        var first=new ReferenceTestSession();shell.RemoteForTest(first);await shell.SaveForTest();Check(first.Writes==1&&first.Bytes!=null&&!HasAnyMarker(first.Bytes));
        shell.LockForTest();shell.UnlockForTest();Check(first.Reads==1&&hub.Items.Count(i=>i.Reference!=null)==3);
        await shell.HoldSaveGateForTest();var pending=shell.SaveForTest();var second=new ReferenceTestSession();shell.RemoteForTest(second);shell.ReleaseSaveGateForTest();await pending;
        Check(first.Writes==1&&second.Writes==0);
    });
    await Case("remote_required_disconnected_does_not_fall_back_to_local_write",async()=>
    {
        CoreClient.DataRoot=profileA;using var hub=new ActivityHub(journal);var shell=new MainWindow(hub);shell.AttachForTest();
        shell.RemoteForTest(null);await shell.SaveForTest();Check(File.ReadAllBytes(AFile).AsSpan().SequenceEqual(originalA));
    });

    string malformedRoot=Path.Combine(root,"malformed");string malformed=Path.Combine(malformedRoot,"desktop","activity-references.dpapi");
    async Task LoadCase(string name,Action prepare,bool allowStorageError=true)
    {
        await Case(name,async()=>
        {
            CoreClient.DataRoot=malformedRoot;prepare();using var hub=new ActivityHub(journal);var shell=new MainWindow(hub);
            shell.LoadForTest();Check(!shell.LoadingForTest&&hub.Items.All(i=>i.Reference==null));
            if(!allowStorageError)Check(!hub.Logs.Any(i=>i.Code=="STORAGE_UNAVAILABLE"));
            await hub.FlushAsync();CheckSafeJournal(hub);
        });
    }
    await LoadCase("missing_encrypted_file_safe",()=>{if(File.Exists(malformed))File.Delete(malformed);});
    await LoadCase("invalid_dpapi_blob_safe",()=>RemoteProfileCrypto.AtomicLocal(malformed,new byte[128]));
    await LoadCase("malformed_decrypted_json_safe",()=>WriteProtected(malformed,"{\"not an array\":"));
    await LoadCase("null_decrypted_array_safe",()=>WriteProtected(malformed,"null"));
    await LoadCase("null_decrypted_entry_safe",()=>WriteProtected(malformed,"[null]"));
    await Case("null_entries_do_not_prevent_valid_reference_restore",async()=>
    {
        CoreClient.DataRoot=malformedRoot;
        WriteProtected(malformed,JsonSerializer.Serialize(new object?[]{null,new{Id=ids[1],Kind="host",Value=hostA},null}));
        using var hub=new ActivityHub(journal);var shell=new MainWindow(hub);shell.LoadForTest();
        Check(!shell.LoadingForTest&&hub.Items.Count(i=>i.Reference!=null)==1&&hub.Items.Single(i=>i.Id==ids[1]).Subject==hostA);
        await hub.FlushAsync();CheckSafeJournal(hub);
    });
    await LoadCase("null_fields_and_oversize_values_safe",()=>WriteProtected(malformed,JsonSerializer.Serialize(new object[]{new{Id=ids[0],Kind=(string?)null,Value="x"},new{Id=ids[0],Kind="file",Value=(string?)null},new{Id=ids[0],Kind="file",Value=new string('x',4097)}})));
    await LoadCase("invalid_entry_guid_safe",()=>WriteProtected(malformed,"[{\"Id\":\"not-a-guid\",\"Kind\":\"file\",\"Value\":\"x\"}]"));
    await LoadCase("unknown_kind_matching_operation_safe",()=>WriteProtected(malformed,JsonSerializer.Serialize(new[]{new{Id=ids[0],Kind="untrusted",Value="x"}})));
    await LoadCase("credential_host_rejected_by_factory",()=>WriteProtected(malformed,JsonSerializer.Serialize(new[]{new{Id=ids[0],Kind="host",Value="user:password@synthetic.example"}})));
    await LoadCase("nonexistent_operation_reference_ignored",()=>WriteProtected(malformed,JsonSerializer.Serialize(new[]{new{Id=Guid.NewGuid(),Kind="host",Value=hostA}})));
    await LoadCase("over_500_entries_rejected",()=>WriteProtected(malformed,JsonSerializer.Serialize(Enumerable.Repeat(new{Id=ids[0],Kind="host",Value=hostA},501).ToArray())));
    await Case("exactly_500_entries_accepted",async()=>
    {
        CoreClient.DataRoot=malformedRoot;
        WriteProtected(malformed,JsonSerializer.Serialize(Enumerable.Repeat(new{Id=ids[0],Kind="host",Value=hostA},500).ToArray()));
        using var hub=new ActivityHub(journal);var shell=new MainWindow(hub);shell.LoadForTest();
        Check(!shell.LoadingForTest&&hub.Items.Count(i=>i.Reference!=null)==1&&hub.Items.Single(i=>i.Id==ids[0]).Subject==hostA);
        await hub.FlushAsync();CheckSafeJournal(hub);
    });
    await LoadCase("over_1mib_encrypted_file_rejected",()=>RemoteProfileCrypto.AtomicLocal(malformed,new byte[1024*1024+1]));
    await Case("over_900kib_serialized_save_preserves_existing_blob",async()=>
    {
        CoreClient.DataRoot=malformedRoot;RemoteProfileCrypto.AtomicLocal(malformed,originalA);
        using var hub=new ActivityHub();var shell=new MainWindow(hub);
        for(int i=0;i<260;i++){var id=hub.Start("check_backup");hub.SetFileReference(id,"C:\\"+new string('a',3980)+i.ToString("D3")+".wvbackup");}
        await shell.SaveForTest();Check(File.ReadAllBytes(malformed).AsSpan().SequenceEqual(originalA));
        Check(Directory.GetFiles(malformedRoot,"*.tmp",SearchOption.AllDirectories).Length==0);
    });
    await Case("final_plain_journal_and_exports_remain_reference_free",async()=>
    {
        using var hub=new ActivityHub(journal);await hub.FlushAsync();Check(hub.Items.All(i=>i.Reference==null));CheckSafeJournal(hub);
    });
}
string report=JsonSerializer.Serialize(new{phase=args[0],passed,failed,scope="Actual ActivityReferences / ActivityHub / AtomicLocal with real native CurrentUser DPAPI; synthetic private-shell and remote-store doubles",results},new JsonSerializerOptions{WriteIndented=true});
File.WriteAllText(Path.Combine(root,args[0]=="--write"?"write-result.json":"read-result.json"),report);Console.WriteLine(report);
Environment.ExitCode=failed==0?0:1;
