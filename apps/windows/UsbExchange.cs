using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
namespace WalletVault;

internal sealed record UsbTarget(string Name, string Path, bool Portable)
{
    public override string ToString() => Name;
}
internal sealed class PhoneSetupRequiredException() : IOException("This phone has no WalletVault setup. Use Security → Change phone for an existing profile, or pair it with a new profile.");
internal sealed class PhoneWaitChangedException() : IOException("The phone restarted its USB process before the approval completed.");
internal sealed class PhoneApprovalInterruptedException() : IOException("USB approval on the phone was interrupted before a response was accepted.");
internal sealed class PhoneDisconnectedException() : IOException("Phone disconnected. Reconnect in File transfer mode and press Retry.");
internal sealed class PhoneRecoveryException(string code) : IOException(ActivityError.FromCode(code, "phone").Message)
{
    internal string Code { get; } = code;
}
/// Native Windows Shell/MTP and removable-storage mailbox. No ADB, network or helper runtime.
internal enum UsbRequestProgress { WaitingForPhone, Sent, Received }

internal sealed class UsbExchange : IDisposable
{
    private readonly Thread thread;
    private readonly TaskCompletionSource<Dispatcher> dispatcher = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string cache = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "WalletVault-usb-" + Guid.NewGuid().ToString("N"));
    private bool disposed;
    private const int CopyFlags = 4 | 16 | 512 | 1024;
    internal UsbExchange()
    {
        Directory.CreateDirectory(cache);
        thread = new Thread(() => { dispatcher.SetResult(Dispatcher.CurrentDispatcher); Dispatcher.Run(); }) { IsBackground = true, Name = "WalletVault USB/MTP" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }
    private async Task<T> Sta<T>(Func<T> work, CancellationToken token)
    {
        var d = await dispatcher.Task.WaitAsync(token);
        return await d.InvokeAsync(work, DispatcherPriority.Background, token).Task.WaitAsync(token);
    }
    private static dynamic Shell() => Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application") ?? throw new IOException("Windows portable-device support is unavailable."))!;
    internal Task<UsbTarget[]> Targets(CancellationToken token) => Sta(() =>
    {
        var result = new List<UsbTarget>();
        foreach (var drive in DriveInfo.GetDrives())
            try
            {
                if (drive.DriveType == DriveType.Removable && drive.IsReady)
                    result.Add(new UsbTarget(drive.Name + " " + drive.VolumeLabel, drive.RootDirectory.FullName, false));
            }
            catch (IOException) { }
        dynamic shell = Shell();
        dynamic computer = shell.NameSpace(17);
        foreach (dynamic item in computer.Items())
            try
            {
                if ((bool)item.IsFolder && !(bool)item.IsFileSystem)
                    result.Add(new UsbTarget((string)item.Name + " (MTP)", (string)item.Path, true));
            }
            catch (COMException) { }
        return result.DistinctBy(x => x.Path).ToArray();
    }, token);
    internal async Task<bool> HasWaitingPhone(CancellationToken token)
    {
        var phones=(await Targets(token)).Where(target=>target.Portable).ToArray();
        if(phones.Length!=1)return false;
        async Task<(Guid Id,long Tick)?> ReadHeartbeat()
        {
            var bytes=await Read(phones[0],"WalletVault.ready",2048,token);
            if(bytes==null)return null;
            try
            {
                using var document=JsonDocument.Parse(bytes);
                var value=document.RootElement;
                if(value.GetProperty("protocol").GetString()=="WalletVault/USBReady/1"&&
                    value.GetProperty("state").GetString()=="waiting"&&
                    Guid.TryParse(value.GetProperty("wait_id").GetString(),out var id))
                    return (id,value.GetProperty("tick").GetInt64());
            }
            catch(Exception error)when(error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException) { }
            return null;
        }
        var initial=await ReadHeartbeat();
        if(initial==null)return false;
        for(int attempt=0;attempt<5;attempt++)
        {
            await Task.Delay(TimeSpan.FromSeconds(1),token);
            if(await ReadHeartbeat() is {} current && current.Id==initial.Value.Id && current.Tick!=initial.Value.Tick)return true;
        }
        return false;
    }

    private static string? FolderPath(UsbTarget target)
    {
        foreach (string path in new[] { System.IO.Path.Combine(target.Path, "Download", "WalletVault"), System.IO.Path.Combine(target.Path, "Downloads", "WalletVault"), System.IO.Path.Combine(target.Path, "WalletVault"), target.Path })
            if (Directory.Exists(path) && new DirectoryInfo(path).Name.Equals("WalletVault", StringComparison.OrdinalIgnoreCase))
                return path;
        return null;
    }
    private static dynamic? Child(dynamic folder, string name)
    {
        try
        {
            dynamic? item = folder.ParseName(name);
            return item is null || !(bool)item.IsFolder ? null : item.GetFolder;
        }
        catch (COMException) { return null; }
    }
    private static dynamic? PortableFolder(UsbTarget target)
    {
        dynamic shell = Shell();
        dynamic? root = shell.NameSpace(target.Path);
        if (root is null)
            return null;
        var roots = new List<object> { root };
        foreach (dynamic storage in root.Items())
        {
            try
            {
                if ((bool)storage.IsFolder)
                    roots.Add(storage.GetFolder);
            }
            catch (COMException) { }
            if (roots.Count > 12)
                break;
        }
        foreach (dynamic storage in roots)
        {
            foreach (string name in new[] { "Download", "Downloads" })
            {
                dynamic? downloads = Child(storage, name);
                if (downloads is not null)
                {
                    dynamic? folder = Child(downloads, "WalletVault");
                    if (folder is not null)
                        return folder;
                }
            }
            dynamic? direct = Child(storage, "WalletVault");
            if (direct is not null)
                return direct;
        }
        return null;
    }
    private static byte[]? ReadBounded(string path, int max)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length is < 1 || file.Length > max)
                return null;
            var bytes = new byte[(int)file.Length];
            file.ReadExactly(bytes);
            return file.ReadByte() == -1 ? bytes : null;
        }
        catch (IOException) { return null; }
    }
    internal async Task<byte[]?> Read(UsbTarget target, string name, int max, CancellationToken token)
    {
        if (System.IO.Path.GetFileName(name) != name)
            throw new InvalidDataException();
        if (!target.Portable)
        {
            var folder = FolderPath(target);
            return folder is null ? null : ReadBounded(System.IO.Path.Combine(folder, name), max);
        }
        string destination = System.IO.Path.Combine(cache, Guid.NewGuid().ToString("N"));
        try
        {
            bool started = await Sta(() =>
            {
                dynamic? folder = PortableFolder(target);
                if (folder is null) return false;
                dynamic? item = folder.ParseName(name);
                if (item is null || (bool)item.IsFolder) return false;
                Directory.CreateDirectory(destination);
                dynamic shell = Shell();
                shell.NameSpace(destination).CopyHere(item, CopyFlags);
                return true;
            }, token);
            if (!started) return null;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            byte[]? previous = null;
            while (watch.Elapsed < TimeSpan.FromSeconds(10))
            {
                token.ThrowIfCancellationRequested();
                var bytes = ReadBounded(System.IO.Path.Combine(destination, name), max);
                if (bytes != null && previous != null && bytes.SequenceEqual(previous))
                {
                    try
                    {
                        using var complete = JsonDocument.Parse(bytes);
                        return bytes;
                    }
                    catch (JsonException) { }
                }
                previous = bytes;
                await Task.Delay(200, token);
            }
            return null;
        }
        catch (Exception problem) when (problem is COMException or IOException) { return null; }
        finally
        {
            try { if (Directory.Exists(destination)) Directory.Delete(destination, true); }
            catch (IOException) { }
        }
    }
    private async Task Put(UsbTarget target, string name, byte[] bytes, CancellationToken token)
    {
        if (!target.Portable)
        {
            string folder = FolderPath(target) ?? throw new IOException("WalletVault exchange folder was not found.");
            string path = System.IO.Path.Combine(folder, name);
            string temp = path + ".partial";
            await File.WriteAllBytesAsync(temp, bytes, token);
            File.Move(temp, path, true);
            return;
        }
        string source = System.IO.Path.Combine(cache, name);
        await File.WriteAllBytesAsync(source, bytes, token);
        await Sta(() => { dynamic? folder = PortableFolder(target); if (folder is null) throw new IOException("WalletVault exchange folder was not found."); folder.CopyHere(source, CopyFlags); return true; }, token);
        // Shell CopyHere is asynchronous; a copied file is not treated as delivered yet.
        // Only the phone's authenticated response completes the operation.
    }
    internal async Task<byte[]> Exchange(UsbTarget target, string request, IProgress<string>? progress, CancellationToken token,
        bool utilityOnly = false, string? expectedResponseHash = null, IProgress<UsbRequestProgress>? requestProgress = null,
        IProgress<bool>? recoveryPhraseRetry = null, HashSet<string>? paymentSlots = null, bool waitForUtilityCompletion=false)
    {
        string? waitId = null;
        long priorTick = -1;
        bool resume = false;
        string requestHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(request)));
        async Task<byte[]?> ReadPriorPaymentResponse(string? exclude)
        {
            if(paymentSlots==null||expectedResponseHash==null)return null;
            foreach(string oldSlot in paymentSlots.ToArray())
            {
                if(oldSlot==exclude)continue;
                var reply=await Read(target,"WV-"+oldSlot+".wvresponse",2*1024*1024,token);
                if(reply!=null&&ReadMatchingResponse(reply,expectedResponseHash)!=null)
                {
                    requestProgress?.Report(UsbRequestProgress.Received);
                    return reply;
                }
            }
            return null;
        }
        requestProgress?.Report(UsbRequestProgress.WaitingForPhone);
        var presence = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (target.Portable && presence.ElapsedMilliseconds >= 2500)
            {
                if (!(await Targets(token)).Any(item => item.Path == target.Path && item.Portable))
                    throw new PhoneDisconnectedException();
                presence.Restart();
            }
            if(await ReadPriorPaymentResponse(null) is {} priorReply)return priorReply;
            progress?.Report("Waiting for WalletVault on the phone. Open it and press Start USB setup.");
            var ready = await Read(target, "WalletVault.ready", 2048, token);
            if (ready != null)
                try
                {
                    using var doc = JsonDocument.Parse(ready);
                    var root = doc.RootElement;
                    if (root.GetProperty("protocol").GetString() == "WalletVault/USBReady/1" && Guid.TryParse(root.GetProperty("wait_id").GetString(), out var id))
                    {
                        string? state = root.GetProperty("state").GetString();
                        if (state == "setup_required" && root.TryGetProperty("request_hash", out var failedHash) && failedHash.GetString() == requestHash && root.TryGetProperty("error_code", out var failedCode) && failedCode.GetString() == "PHONE_SETUP_REQUIRED") throw new PhoneSetupRequiredException();
                        if (state is "processing" or "response_ready"
                            && root.TryGetProperty("request_hash", out var h) && h.GetString() == requestHash)
                        {
                            string slot = id.ToString();
                            bool previouslySent = paymentSlots?.Contains(slot) == true;
                            long currentTick = root.GetProperty("tick").GetInt64();
                            if (!previouslySent || state == "response_ready" || (waitId == slot && priorTick != currentTick))
                            {
                                waitId = slot;
                                resume = true;
                                break;
                            }
                            // During Retry the old marker may still say processing even
                            // though Android stopped. Require a live heartbeat before resuming it.
                            waitId = slot;
                            priorTick = currentTick;
                            await Task.Delay(1000, token);
                            continue;
                        }
                        if (state != "waiting")
                        {
                            await Task.Delay(1000, token);
                            continue;
                        }
                        long tick = root.GetProperty("tick").GetInt64();
                        string current = id.ToString();
                        if (waitId == current && priorTick != tick)
                            break;
                        waitId = current;
                        priorTick = tick;
                    }
                }
                catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException) { }
            await Task.Delay(1000, token);
        }
        progress?.Report("Phone is waiting. Sending the session request…");
        string mailbox = JsonSerializer.Serialize(new
        {
            protocol = "WalletVault/USBMailbox/1",
            wait_id = waitId,
            request
        });
        if(paymentSlots!=null)
        {
            if(paymentSlots.Count>=8&&!paymentSlots.Contains(waitId!))
                throw new IOException("Too many USB connections for this request. Cancel and review the payment again.");
            paymentSlots.Add(waitId!);
        }
        if (!resume)
        {
            string name = "WV-" + waitId + ".wvrequest";
            var encoded = Encoding.UTF8.GetBytes(mailbox);
            var existing = await Read(target, name, 2 * 1024 * 1024, token);
            if (existing != null && !existing.SequenceEqual(encoded))
                throw new IOException("Phone waiting slot is already in use. Stop and start a new phone process.");
            if (existing == null)
                await Put(target, name, encoded, token);
        }
        bool requestReceived = false;
        void ReportReceived()
        {
            if (requestReceived) return;
            requestReceived = true;
            requestProgress?.Report(UsbRequestProgress.Received);
        }
        requestProgress?.Report(UsbRequestProgress.Sent);
        if (resume) ReportReceived();
        var processingHeartbeat = System.Diagnostics.Stopwatch.StartNew();
        presence.Restart();
        long? observedTick = null;
        bool phraseRetryReported = false;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (presence.ElapsedMilliseconds >= 2500)
            {
                if (target.Portable && !(await Targets(token)).Any(item => item.Path == target.Path && item.Portable))
                    throw new PhoneDisconnectedException();
                presence.Restart();
            }
            progress?.Report("Request sent. Approve on the phone; waiting for its encrypted response…");
            var response = await Read(target, "WV-" + waitId + ".wvresponse", 2 * 1024 * 1024, token);
            if (response != null && (expectedResponseHash == null || ReadMatchingResponse(response, expectedResponseHash) != null))
            {
                ReportReceived();
                return response;
            }
            if(await ReadPriorPaymentResponse(waitId) is {} earlierResponse)return earlierResponse;
            var stateBytes = await Read(target, "WalletVault.ready", 2048, token);
            if (stateBytes != null)
                try
                {
                    using var stateDoc = JsonDocument.Parse(stateBytes);
                    var state = stateDoc.RootElement;
                    if (state.GetProperty("protocol").GetString() == "WalletVault/USBReady/1" && Guid.TryParse(state.GetProperty("wait_id").GetString(), out var active))
                    {
                        if (active.ToString() != waitId && state.GetProperty("state").GetString() == "waiting") throw new PhoneWaitChangedException();
                        if (active.ToString() == waitId && state.GetProperty("state").GetString() == "setup_required" && state.TryGetProperty("request_hash", out var hash) && hash.GetString() == requestHash && state.TryGetProperty("error_code", out var error) && error.GetString() == "PHONE_SETUP_REQUIRED") throw new PhoneSetupRequiredException();
                        if(active.ToString()==waitId && state.TryGetProperty("request_hash",out var boundHash) && boundHash.GetString()==requestHash)
                        {
                            string? phase = state.GetProperty("state").GetString();
                            if (phase is "processing" or "response_ready") ReportReceived();
                            if (waitForUtilityCompletion && phase == "utility_complete") return "{}"u8.ToArray();
                            if (utilityOnly && phase == "processing") return "{}"u8.ToArray();
                            string? code = state.TryGetProperty("error_code", out var diagnostic) ? diagnostic.GetString() : null;
                            bool phraseRetry = phase == "processing" && code == "RECOVERY_PHRASE_INVALID";
                            if (phraseRetry != phraseRetryReported)
                            {
                                phraseRetryReported = phraseRetry;
                                recoveryPhraseRetry?.Report(phraseRetry);
                            }
                            if (phase == "recovery_failed" && code is ("RECOVERY_PHRASE_INVALID" or "RECOVERY_CREDENTIALS_MISMATCH") ||
                                phase == "approval_failed" && code is ("PHONE_PIN_NOT_ACCEPTED" or "PHONE_PROFILE_MISMATCH"))
                                throw new PhoneRecoveryException(code!);
                            if (phase == "interrupted") throw new PhoneApprovalInterruptedException();
                            if(phase=="processing" && state.TryGetProperty("processing_heartbeat",out var heartbeat) && heartbeat.ValueKind==JsonValueKind.True)
                            {
                                long tick=state.GetProperty("tick").GetInt64();
                                if(observedTick!=tick){observedTick=tick;processingHeartbeat.Restart();}
                            }
                        }
                    }
                }
                catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException) { }
            if(observedTick.HasValue && processingHeartbeat.Elapsed>TimeSpan.FromSeconds(45))throw new PhoneApprovalInterruptedException();
            await Task.Delay(1000, token);
        }
    }
    internal static string? ReadMatchingResponse(byte[] bytes, string hash)
    {
        if (bytes.Length is < 1 or > 2 * 1024 * 1024) return null;
        try
        {
            string text = new UTF8Encoding(false, true).GetString(bytes);
            using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 8 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var names = new HashSet<string>();
            foreach (var property in root.EnumerateObject())
                if (property.Value.ValueKind != JsonValueKind.String || !names.Add(property.Name)) return null;
            if (!names.SetEquals(new[] { "protocol", "request_hash", "kem_ciphertext", "nonce", "ciphertext" })) return null;
            return root.GetProperty("protocol").GetString() == "WalletVault/USBResponse/1"
                && root.GetProperty("request_hash").GetString() == hash ? text : null;
        }
        catch (Exception error) when (error is JsonException or DecoderFallbackException) { return null; }
    }
    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        _ = dispatcher.Task.ContinueWith(task => task.Result.BeginInvokeShutdown(DispatcherPriority.Background), TaskScheduler.Default);
        try
        {
            Directory.Delete(cache, true);
        }
        catch (IOException) { }
    }
}
