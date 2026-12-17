using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
namespace WalletVault;

// Owns only WalletVault's public-chain daemon, never a user's external node.
internal sealed class MoneroNode : IDisposable
{
    private const string Owner="{\"owner\":\"WalletVault official monerod\",\"version\":1}",DeletingOwner="{\"owner\":\"WalletVault deleting public blocks\",\"version\":1}";
    internal const string Endpoint="http://127.0.0.1:18089";
    internal const string OfficialBinaryHash="08a63d368e6443ac4359434d3d816f2b9663fa457c7e2bc158684e4d34e8f2a5";
    internal static string BinaryHash {
        get {
            var pins=typeof(MoneroNode).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute),false).Cast<System.Reflection.AssemblyMetadataAttribute>().Where(a=>a.Key=="WalletVault.MoneroDaemonSha256").ToArray();
            if(pins.Length==0)return OfficialBinaryHash;
            if(pins.Length!=1||pins[0].Value is not {Length:64} pin||pin.Any(c=>!Uri.IsHexDigit(c)))throw new InvalidDataException("The bundled Monero build fingerprint is invalid.");
            return pin.ToLowerInvariant();
        }
    }
    internal static string DefaultDirectory=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"WalletVault","monero","blocks");
    private readonly string directory,endpoint;
    private readonly bool offlineTest;
    private readonly SemaphoreSlim startGate=new(1,1);
    private readonly HttpClient http=new(new HttpClientHandler{AllowAutoRedirect=false,UseProxy=false}){Timeout=TimeSpan.FromSeconds(4)};
    private Process? process;
    private OwnedProcessJob? processJob;
    private FileStream? ownership;
    private bool disposed;
    internal MoneroNode(string? testDirectory=null,int testPort=18089)
    {
        offlineTest=testDirectory!=null;
        if(offlineTest&&!Environment.GetCommandLineArgs().Contains("--ui-smoke-test"))throw new InvalidOperationException("Isolated node checks require UI test mode.");
        directory=testDirectory??DefaultDirectory;endpoint="http://127.0.0.1:"+testPort;
    }
    internal string DirectoryPath=>directory;
    internal bool Running=>process is {HasExited:false};
    internal long LastHeight {get;private set;}
    internal long LastTarget {get;private set;}
    internal bool IsSynchronized {get;private set;}
    internal bool RestrictedRpc {get;private set;}
    internal DateTimeOffset? LastInfoAt {get;private set;}
    internal string[] LaunchArguments=>process?.StartInfo.ArgumentList.ToArray()??[];
    internal async Task<JsonObject> Info(CancellationToken token)
    {
        using var response=await http.PostAsync(endpoint+"/json_rpc",new StringContent("{\"jsonrpc\":\"2.0\",\"id\":\"1\",\"method\":\"get_info\"}",System.Text.Encoding.UTF8,"application/json"),token);
        response.EnsureSuccessStatusCode();
        if(response.Content.Headers.ContentLength>65536)throw new IOException("Local Monero node response exceeds bounds.");
        await using var stream=await response.Content.ReadAsStreamAsync(token);using var buffer=new MemoryStream();byte[] block=new byte[8192];int count;
        while((count=await stream.ReadAsync(block,token))>0){if(buffer.Length+count>65536)throw new IOException("Local Monero node response exceeds bounds.");buffer.Write(block,0,count);}
        string body=System.Text.Encoding.UTF8.GetString(buffer.GetBuffer(),0,checked((int)buffer.Length));
        var info=JsonNode.Parse(body)?["result"] as JsonObject??throw new IOException("Local Monero node returned an invalid response.");
        if(info["mainnet"]?.GetValue<bool>()!=true||info["untrusted"]?.GetValue<bool>()==true)throw new IOException("The local Monero node is not a direct mainnet node.");
        LastHeight=info["height"]?.GetValue<long>()??0;LastTarget=info["target_height"]?.GetValue<long>()??0;
        IsSynchronized=info["synchronized"]?.GetValue<bool>()==true&&info["busy_syncing"]?.GetValue<bool>()!=true;
        RestrictedRpc=info["restricted"]?.GetValue<bool>()==true;LastInfoAt=DateTimeOffset.UtcNow;
        return info;
    }
    private static void RejectLinkedAncestors(string directory)
    {
        for(var path=new DirectoryInfo(directory);path!=null;path=path.Parent)
            if(path.Exists&&(path.Attributes&FileAttributes.ReparsePoint)!=0)throw new IOException("Managed Monero paths cannot contain linked directories.");
    }
    internal static async Task<string> VerifiedExecutable(string bundleDirectory, string runtimeDirectory, CancellationToken token)
    {
        string pin = BinaryHash;
        string source = Path.Combine(bundleDirectory, "monerod.exe");
        async Task<bool> MatchesPin(string path)
        {
            if (!File.Exists(path)) return false;
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new CoreOperationException("MONERO_BINARY_INVALID", "Linked Monero executables are not supported.");
            await using var file = File.OpenRead(path);
            return Convert.ToHexString(await SHA256.HashDataAsync(file, token).ConfigureAwait(false))
                .Equals(pin, StringComparison.OrdinalIgnoreCase);
        }
        if (!await MatchesPin(source).ConfigureAwait(false))
            throw new CoreOperationException("MONERO_BINARY_INVALID", "The bundled official monerod is missing or does not match the verified release. Extract the complete WalletVault package.");

        // Windows identifies firewall program rules by executable path. Reuse
        // the same location when this verified binary ships in another ZIP.
        string installDirectory = Path.Combine(runtimeDirectory, pin);
        RejectLinkedAncestors(installDirectory);
        Directory.CreateDirectory(installDirectory);
        string executable = Path.Combine(installDirectory, "monerod.exe");
        if (await MatchesPin(executable).ConfigureAwait(false)) return executable;

        string pending = Path.Combine(installDirectory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.Copy(source, pending);
            if (!await MatchesPin(pending).ConfigureAwait(false))
                throw new CoreOperationException("MONERO_BINARY_INVALID", "The staged Monero executable does not match the verified release.");
            File.Move(pending, executable, overwrite: true);
        }
        finally { File.Delete(pending); }
        return executable;
    }

    internal const string StartNeededStatus = "Start needed";
    internal const string StartRequiresAttention = "MONERO_START_REQUIRES_ATTENTION";

    private string RuntimeDirectory => offlineTest
        ? directory + "-runtime"
        : Path.Combine(Path.GetDirectoryName(DefaultDirectory)!, "runtime");

    internal static async Task CheckFirewallBeforeStart(string runtimeDirectory, int port, bool explicitStart,
        Func<string, int, int, bool> mayNotify, CancellationToken token)
    {
        string executable = Path.Combine(runtimeDirectory, BinaryHash, "monerod.exe");
        if (!explicitStart && await Task.Run(() => mayNotify(executable, port, port + 1), token).ConfigureAwait(false))
            throw new CoreOperationException(StartRequiresAttention, "Windows may ask about the local Monero node. Open its status and select Start node while the screen is active.");
    }

    internal async Task Start(CancellationToken token,bool explicitStart=false)
    {
        await startGate.WaitAsync(token).ConfigureAwait(false);
        try{
            ObjectDisposedException.ThrowIf(disposed,this);if(Running)return;RejectLinkedAncestors(directory);
            int port = new Uri(endpoint).Port;
            if (!offlineTest)
                await CheckFirewallBeforeStart(RuntimeDirectory, port, explicitStart, MoneroFirewallPolicy.MayNotify, token).ConfigureAwait(false);
            if(Directory.Exists(directory)&&(File.GetAttributes(directory)&FileAttributes.ReparsePoint)!=0)throw new IOException("The managed Monero directory cannot be a link.");
            string interrupted=Path.Combine(directory,"walletvault-node.json");if(File.Exists(interrupted)&&(File.GetAttributes(interrupted)&FileAttributes.ReparsePoint)!=0)throw new IOException("Linked Monero settings were retained.");if(File.Exists(interrupted)&&File.ReadAllText(interrupted)==DeletingOwner)await DeleteDownloadedBlocksCore().ConfigureAwait(false);
            Directory.CreateDirectory(directory);
            foreach(string name in new[]{"walletvault-node.json","walletvault-node.lock","walletvault-node.conf"}){
                string owned=Path.Combine(directory,name);if(File.Exists(owned)&&(File.GetAttributes(owned)&FileAttributes.ReparsePoint)!=0)throw new IOException("Linked Monero node settings were retained.");
            }
            string marker=Path.Combine(directory,"walletvault-node.json");
            if(!File.Exists(marker)&&Directory.EnumerateFileSystemEntries(directory).Any())throw new IOException("The Monero block folder contains unrecognized data. Existing files were retained.");
            if(File.Exists(marker)&&File.ReadAllText(marker)!=Owner)throw new IOException("The Monero node ownership marker is invalid.");
            ownership?.Dispose();ownership=new FileStream(Path.Combine(directory,"walletvault-node.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
            foreach (int reservedPort in new[] { port, port + 1 })
            {
                using var reservation = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork,
                    System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
                reservation.ExclusiveAddressUse = true;
                try { reservation.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, reservedPort)); }
                catch (System.Net.Sockets.SocketException)
                {
                    throw new CoreOperationException("MONERO_PORT_IN_USE", $"A managed Monero loopback port is already in use. Check ports {port} and {port + 1}.");
                }
            }
            File.WriteAllText(marker,Owner);
            // An explicitly empty owned config prevents ambient/default settings
            // from injecting a bootstrap daemon or an external RPC service.
            string configuration=Path.Combine(directory,"walletvault-node.conf");
            File.WriteAllText(configuration,
                "# WalletVault-managed direct P2P node\n" +
                "p2p-bind-ip=127.0.0.1\np2p-bind-ipv6-address=::1\np2p-use-ipv6=0\n" +
                "rpc-bind-ip=127.0.0.1\nrpc-bind-ipv6-address=::1\nrpc-use-ipv6=0\n");
            string executable = await VerifiedExecutable(AppContext.BaseDirectory, RuntimeDirectory, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(executable)!
            };
            // WalletVault owns the update and release pin. Upstream's daemon
            // update lookup uses its own DNS resolver and opens transient UDP
            // sockets before the local RPC service is ready.
            foreach (string arg in new[]
            {
                "--config-file", configuration, "--data-dir", directory,
                "--rpc-bind-ip", "127.0.0.1", "--rpc-bind-port", port.ToString(),
                "--p2p-bind-ip", "127.0.0.1", "--p2p-bind-port", (port + 1).ToString(),
                "--in-peers", "0", "--out-peers", "8", "--restricted-rpc", "--no-zmq", "--no-igd",
                "--hide-my-port", "--disable-dns-checkpoints", "--check-updates", "disabled",
                "--prune-blockchain", "--sync-pruned-blocks", "--max-concurrency",
                Math.Max(1, Math.Min(4, Environment.ProcessorCount / 2)).ToString(),
                "--log-file", Path.Combine(directory, "monerod.log"), "--max-log-file-size", "1048576",
                "--max-log-files", "2"
            }) start.ArgumentList.Add(arg);
            if(offlineTest)start.ArgumentList.Add("--offline");
            process=Process.Start(start)??throw new IOException("Cannot start the bundled Monero node.");
            try{processJob=new OwnedProcessJob(process);}catch{process.Kill(true);await process.WaitForExitAsync(token).ConfigureAwait(false);throw;}
            process.OutputDataReceived+=(_,_)=>{};process.ErrorDataReceived+=(_,_)=>{};process.BeginOutputReadLine();process.BeginErrorReadLine();
            try{process.PriorityClass=ProcessPriorityClass.BelowNormal;}catch(Exception e)when(e is InvalidOperationException or System.ComponentModel.Win32Exception){}
        }catch{if(!Running){ownership?.Dispose();ownership=null;}throw;}
        finally{startGate.Release();}
    }
    internal async Task<JsonObject> Probe(CancellationToken token,bool explicitStart=false)
    {
        await Start(token,explicitStart);var deadline=Stopwatch.StartNew();
        while(true){
            token.ThrowIfCancellationRequested();if(!Running)throw new IOException("The local Monero node stopped before opening RPC. Check disk space or an occupied port.");
            try{return await Info(token);}catch(Exception e)when(e is HttpRequestException or TaskCanceledException){token.ThrowIfCancellationRequested();if(deadline.Elapsed>TimeSpan.FromMinutes(2))throw new IOException("The local Monero node did not open its loopback RPC port.");await Task.Delay(500,token);}
        }
    }
    internal async Task<string> Synchronized(CancellationToken token,Action<JsonObject>? progress)
    {
        await Start(token);var started=Stopwatch.StartNew();bool connected=false;Stopwatch? rpcFailure=null;long lastHeight=0,lastTarget=0;
        while(true){
            token.ThrowIfCancellationRequested();if(!Running)throw new IOException("The local Monero node stopped. Check available disk space and select Refresh to retry; downloaded blocks are preserved.");
            try{
                var info=await Info(token);connected=true;rpcFailure=null;long height=info["height"]?.GetValue<long>()??0,target=info["target_height"]?.GetValue<long>()??0;lastHeight=height;lastTarget=target;
                if(info["synchronized"]?.GetValue<bool>()==true&&info["busy_syncing"]?.GetValue<bool>()!=true&&height>1&&target<=height)return endpoint;
                progress?.Invoke(new(){["event"]="monero_node_sync",["height"]=height,["target_height"]=target,["peers"]=(info["outgoing_connections_count"]?.GetValue<long>()??0)});
            }catch(Exception error)when(error is HttpRequestException or System.Text.Json.JsonException or TaskCanceledException){
                token.ThrowIfCancellationRequested();if(!connected&&started.Elapsed>TimeSpan.FromMinutes(2))throw new IOException("The local Monero node did not open its loopback RPC port. Check for a port conflict; downloaded blocks are preserved.");
                rpcFailure??=Stopwatch.StartNew();if(connected&&rpcFailure.Elapsed>TimeSpan.FromSeconds(30))throw new IOException("The local Monero node RPC is not responding. Downloaded blocks are preserved; check the node and retry.");
                progress?.Invoke(new(){["event"]="monero_node_sync",["height"]=lastHeight,["target_height"]=lastTarget,["peers"]=0L});
            }
            if(!offlineTest&&new DriveInfo(Path.GetPathRoot(directory)!).AvailableFreeSpace<10L*1024*1024*1024){await Stop();throw new IOException("Local Monero synchronization paused because less than 10 GiB of free space remains. Downloaded blocks were preserved; free space and select Refresh.");}
            await Task.Delay(TimeSpan.FromSeconds(2),token);
        }
    }
    internal async Task Stop()
    {
        await startGate.WaitAsync().ConfigureAwait(false);try{await StopCore().ConfigureAwait(false);}finally{startGate.Release();}
    }
    private async Task StopCore()
    {
        if(process is {} child){
            if(!child.HasExited){try{await child.StandardInput.WriteLineAsync("exit").ConfigureAwait(false);await child.StandardInput.FlushAsync().ConfigureAwait(false);await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8)).ConfigureAwait(false);}catch(Exception e)when(e is IOException or InvalidOperationException or TimeoutException){if(!child.HasExited){child.Kill(true);await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);}}}
            child.Dispose();process=null;processJob?.Dispose();processJob=null;
        }
        ownership?.Dispose();ownership=null;
    }
    internal async Task DeleteDownloadedBlocks()
    {
        await startGate.WaitAsync().ConfigureAwait(false);try{await DeleteDownloadedBlocksCore().ConfigureAwait(false);}finally{startGate.Release();}
    }
    private async Task DeleteDownloadedBlocksCore()
    {
        RejectLinkedAncestors(directory);await StopCore().ConfigureAwait(false);if(!Directory.Exists(directory))return;
        if((File.GetAttributes(directory)&FileAttributes.ReparsePoint)!=0)throw new IOException("Linked Monero block data was retained.");
        string marker=Path.Combine(directory,"walletvault-node.json");foreach(string path in new[]{marker,Path.Combine(directory,"walletvault-node.lock")})if(File.Exists(path)&&(File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)throw new IOException("Linked Monero settings were retained.");
        string? markerText=File.Exists(marker)?File.ReadAllText(marker):null;if(markerText!=Owner&&markerText!=DeletingOwner)throw new IOException("Unrecognized Monero block directory was retained.");
        string retired=directory+".reset-"+Guid.NewGuid().ToString("N");
        using(var held=new FileStream(Path.Combine(directory,"walletvault-node.lock"),FileMode.Open,FileAccess.ReadWrite,FileShare.Delete)){
            var todo=new Stack<string>();todo.Push(directory);while(todo.Count>0){string current=todo.Pop();if((File.GetAttributes(current)&FileAttributes.ReparsePoint)!=0)throw new IOException("Linked Monero block data was retained.");foreach(string path in Directory.EnumerateFileSystemEntries(current)){if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)throw new IOException("Linked Monero block data was retained.");if(Directory.Exists(path)){if(current!=directory||Path.GetFileName(path)!="lmdb")throw new IOException("Unrecognized files in the Monero folder were retained.");todo.Push(path);}else{
                    string name=Path.GetFileName(path);bool known=current==directory?name is "walletvault-node.json" or "walletvault-node.conf" or "walletvault-node.lock" or "p2pstate.bin" or "p2pstate.bin.tmp"||System.Text.RegularExpressions.Regex.IsMatch(name,@"^monerod\.log([0-9._-]+)?$"):name is "data.mdb" or "lock.mdb";
                    if(!known)throw new IOException("Unrecognized files in the Monero folder were retained.");
                }}}
            // Block a second WalletVault instance before releasing the Windows
            // file lease: Windows cannot rename a directory with a held child.
            File.WriteAllText(marker,DeletingOwner);
        }
        try{Directory.Move(directory,retired);}catch{File.WriteAllText(marker,Owner);throw;}
        Directory.Delete(retired,true);
    }
    public void Dispose(){if(disposed)return;disposed=true;try{Stop().GetAwaiter().GetResult();}finally{http.Dispose();}}
}
public partial class MainWindow
{
    private MoneroNode? moneroNode;
    private ActivityError? managedMoneroFailure;
    private bool retryingManagedMonero;
    private async Task RetryManagedMoneroNode()
    {
        if(testing||ActivityLocked||busy||retryingManagedMonero||managedMoneroFailure is null||
            providers.GetValueOrDefault("monero")?.ProviderId!=ProviderCatalog.MoneroOfficial.Id)return;
        retryingManagedMonero=true;
        long epoch=storageEpoch;
        Guid? activity=null;
        bool startRequested=managedMoneroFailure.Code==MoneroNode.StartRequiresAttention;
        try
        {
            if (startRequested)
            {
                if (!await ShowConfirmationPrompt("Start the local Monero node?",
                    "Windows may ask about network access. The node only listens on this PC. Choose Cancel on the Windows firewall dialog to leave access from other computers blocked.", "Start node") ||
                    epoch!=storageEpoch || ActivityLocked || offlineSigning ||
                    providers.GetValueOrDefault("monero")?.ProviderId!=ProviderCatalog.MoneroOfficial.Id)
                    return;
                activity=activityHub?.Start("monero_node_sync");
                using var startLimit=new CancellationTokenSource(TimeSpan.FromSeconds(45));
                moneroNode??=new MoneroNode();
                await moneroNode.Probe(startLimit.Token,explicitStart:true);
                managedMoneroFailure=null;
            }
            else
            {
                activity=activityHub?.Start("monero_node_sync");
                await ReadCore(new(){["action"]="probe_provider",["network"]="monero",["endpoint"]=MoneroNode.Endpoint},
                    CancellationToken.None);
            }
            if(activity is {} done)activityHub?.Finish(done,ActivityOutcome.Completed);
            if(storageEpoch==epoch&&!ActivityLocked)await Task.WhenAll(records.Where(pair=>Network(pair.Value)=="monero").Select(pair=>RefreshKey(pair.Key)));
        }
        catch(OperationCanceledException)
        {
            if(activity is {} cancelled)activityHub?.Finish(cancelled,ActivityOutcome.Cancelled,ActivityError.FromCode("USER_CANCELLED"));
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            if(activity is {} failed)activityHub?.Finish(failed,ActivityOutcome.Failed,SafeActivityFailure("monero_node_sync",error));
        }
        finally{retryingManagedMonero=false;QueueActivityRefresh();}
    }
    private void ObserveManagedMoneroFailure(CoreOperationException error)
    {
        if(managedMoneroFailure?.Code==error.Code)return;
        managedMoneroFailure=ActivityError.FromCode(error.Code);
        RecordActivity("monero_node_sync",error.Code,
            error.Code==MoneroNode.StartRequiresAttention?ActivityOutcome.Warning:ActivityOutcome.Failed);
        QueueActivityRefresh();
    }
    private bool IsManagedMoneroRequest(Dictionary<string,object?> request)
    {
        bool monero=request.GetValueOrDefault("network")?.ToString()=="monero"||records.TryGetValue(request.GetValueOrDefault("vault_id")?.ToString()??"",out var file)&&Network(file)=="monero";
        bool owned=request.TryGetValue("_managed_monero",out var hint)?hint is true:providers.GetValueOrDefault("monero")?.ProviderId==ProviderCatalog.MoneroOfficial.Id;
        return monero&&owned&&(request.GetValueOrDefault("endpoint")?.ToString()??(request.GetValueOrDefault("action")?.ToString()=="monero_cross_pc"&&request.GetValueOrDefault("command") is JsonObject command?Text(command["endpoint"]):null))==MoneroNode.Endpoint;
    }
    private static bool IsManagedNodeStartIssue(string code) =>
        code is "MONERO_PORT_IN_USE" or "MONERO_BINARY_INVALID" or MoneroNode.StartRequiresAttention;

    private async Task EnsureManagedMonero(Dictionary<string,object?> request,CancellationToken token,Action<JsonObject>? progress=null)
    {
        if(!IsManagedMoneroRequest(request))return;
        // UI smoke tests cannot start a production data directory or mainnet sync.
        if(testing)throw new InvalidOperationException("A production node request requires an isolated node test.");
        moneroNode??=new MoneroNode();
        try
        {
            if(request.GetValueOrDefault("action")?.ToString()=="monero_cross_pc")
            {
                // A manual exchange must not wait for a full blockchain sync.
                var status=await moneroNode.Probe(token);
                managedMoneroFailure=null;
                if(status["synchronized"]?.GetValue<bool>()!=true)
                    throw new InvalidOperationException("The local Monero node is still synchronizing. Follow its background progress in Wallets and retry this exchange when it is synchronized.");
                return;
            }
            request["endpoint"]=await moneroNode.Synchronized(token,p=>{managedMoneroFailure=null;progress?.Invoke(p);});
            managedMoneroFailure=null;
        }
        catch(CoreOperationException error) when(IsManagedNodeStartIssue(error.Code))
        {
            ObserveManagedMoneroFailure(error);
            throw;
        }
    }
}
