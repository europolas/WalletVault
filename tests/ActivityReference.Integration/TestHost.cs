global using System.IO;
namespace WalletVault;

// The real ActivityReferences partial is linked unchanged. These host fields
// substitute only the private WPF/storage shell; no real profile is opened.
internal sealed class ReferenceTestSession
{
    internal byte[]? Bytes;
    internal int Reads,Writes;
    internal byte[]? ReadDesktop(string name){if(name!="desktop/activity-references.dpapi")throw new InvalidOperationException();Reads++;return Bytes?.ToArray();}
    internal Task WriteDesktopAsync(string name,byte[] bytes){if(name!="desktop/activity-references.dpapi")throw new InvalidOperationException();Writes++;Bytes=bytes.ToArray();return Task.CompletedTask;}
}
internal sealed class CoreClient
{
    internal static string DataRoot="";
    internal ReferenceTestSession? Remote;
    internal bool RemoteRequired;
}
public partial class MainWindow
{
    private ActivityHub? activityHub;
    private readonly CoreClient core=new();
    private bool ActivityLocked;
    private long storageEpoch;
    private DateTimeOffset? lastArchiveAt,lastArchiveCheckAt;
    private bool lastArchiveFailed,lastArchiveCheckFailed;
    private readonly Dictionary<string,int> publicReadStatus=[];
    private readonly Dictionary<string,int> providerReadsInProgress=[];
    private readonly Dictionary<string,int> providerOutages=[];
    private readonly Dictionary<string,int> awaitingPaymentFinality=[];
    internal MainWindow(ActivityHub hub){activityHub=hub;}
    internal void AttachForTest()=>AttachActivityReferences();
    internal void LoadForTest()=>LoadActivityReferences();
    internal Task SaveForTest()=>SaveActivityReferences();
    internal void LockForTest(){ActivityLocked=true;storageEpoch++;ClearActivityReferences();}
    internal void UnlockForTest(){ActivityLocked=false;LoadActivityReferences();}
    internal bool HasArchiveForTest=>lastArchiveAt!=null||lastArchiveCheckAt!=null||lastArchiveFailed||lastArchiveCheckFailed;
    internal DateTimeOffset? ConfirmedArchiveForTest {get=>lastArchiveAt;set=>lastArchiveAt=value;}
    internal bool LoadingForTest=>loadingActivityReferences;
    internal void NewEpochForTest()=>storageEpoch++;
    internal Task HoldSaveGateForTest()=>activityReferenceGate.WaitAsync();
    internal void ReleaseSaveGateForTest()=>activityReferenceGate.Release();
    internal void RemoteForTest(ReferenceTestSession? session,bool required=true){core.Remote=session;core.RemoteRequired=required;}
}
