using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WalletVault;

internal static class ProfileStorageTransfer
{
    private const int SnapshotLimit = 32 * 1024 * 1024;

    internal static byte[] Capture(string root, byte[] appearance, bool lockEnabled, int lockMinutes, CancellationToken cancellation)
    {
        LocalProfileLocationStore.RejectLinks(root);
        var files = new JsonObject();
        long bytes = appearance.Length;
        const string appLock = "desktop/app-lock.json";
        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            cancellation.ThrowIfCancellationRequested();
            string name = Path.GetRelativePath(root,path).Replace('\\','/');
            if (name is appLock or "desktop/appearance.json" || name.EndsWith(".lock",StringComparison.OrdinalIgnoreCase)
                || !LocalProfileLocationStore.Managed(name)) continue;
            using var input = new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
            bytes += input.Length;
            if(bytes>SnapshotLimit-4096)throw new IOException("The profile exceeds the 32 MiB SFTP working-profile limit. It remains on this PC.");
            byte[] data = new byte[checked((int)input.Length)];
            try { input.ReadExactly(data); files[name] = Convert.ToBase64String(data); }
            finally { CryptographicOperations.ZeroMemory(data); }
        }
        files["desktop/appearance.json"] = Convert.ToBase64String(appearance);
        files[appLock] = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new { enabled=lockEnabled,minutes=lockMinutes }));
        return JsonSerializer.SerializeToUtf8Bytes(new JsonObject { ["files"]=files });
    }

    private static bool SafeComponent(string value) =>
        value.Length>0&&value[^1] is not (' ' or '.')&&value.IndexOfAny(Path.GetInvalidFileNameChars())<0
        && !string.Equals(value,".git",StringComparison.OrdinalIgnoreCase)
        && !System.Text.RegularExpressions.Regex.IsMatch(value,@"^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])(?:\.|$)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase|System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    internal static string? RecognizeRetainedCopy(JsonObject snapshot,string destination)
    {
        LocalProfileLocationStore.RejectLinkedAncestors(destination);
        if(!Directory.Exists(destination)||!Directory.EnumerateFileSystemEntries(destination).Any())return null;
        LocalProfileLocationStore.RejectLinks(destination);
        VerifySameProfile(snapshot,destination);
        string previous=destination+"-before-sftp";
        LocalProfileLocationStore.RejectLinkedAncestors(previous);
        if(File.Exists(previous))throw new IOException($"The previous-copy path is already in use: {previous}");
        if(Directory.Exists(previous))VerifyOwnedPrevious(snapshot,previous);
        return previous;
    }

    private const string PreviousCopyMarker=".walletvault-previous-copy";

    private static void VerifySameProfile(JsonObject snapshot,string folder)
    {
        var files=snapshot["files"]!.AsObject();
        string marker=LocalProfileLocationStore.Marker;
        string name=files[marker]!=null||File.Exists(Path.Combine(folder,marker))?marker:"vault.credential";
        string path=Path.Combine(folder,name);
        if(files[name]?.GetValue<string>() is not {} encoded||!File.Exists(path))
            throw new IOException($"The folder belongs to a different profile: {folder}. Choose an empty folder.");
        using var file=File.OpenRead(path);
        if(file.Length>65536||!SHA256.HashData(file).SequenceEqual(SHA256.HashData(Convert.FromBase64String(encoded))))
            throw new IOException($"The folder belongs to a different profile: {folder}. Choose an empty folder.");
    }

    private static void VerifyOwnedPrevious(JsonObject snapshot,string previous)
    {
        LocalProfileLocationStore.RejectLinks(previous);
        string marker=Path.Combine(previous,PreviousCopyMarker);
        if(!File.Exists(marker)||new FileInfo(marker).Length!=1||File.ReadAllText(marker)!="1")
            throw new IOException($"The previous-copy folder is already in use: {previous}. Choose an empty destination folder.");
        VerifySameProfile(snapshot,previous);
    }

    internal sealed record PreviousCopy(string Path,DateTime Modified,long Bytes);

    private static bool IsRetainedCopy(string path)
    {
        string marker=Path.Combine(path,PreviousCopyMarker);
        return new FileInfo(marker) is {Exists:true,Length:1} && File.ReadAllText(marker)=="1";
    }

    internal static PreviousCopy[] PreviousCopies(string root)
    {
        root=LocalProfileLocationStore.Canonical(root);
        string previous=root+"-before-sftp";
        string parent=Path.GetDirectoryName(previous)!;
        LocalProfileLocationStore.RejectLinkedAncestors(parent);
        if(!Directory.Exists(parent))return [];
        return Directory.EnumerateDirectories(parent,Path.GetFileName(previous)+"*").Take(100).Where(path=>
        {
            if(path!=previous&&!System.Text.RegularExpressions.Regex.IsMatch(path,
                "^"+System.Text.RegularExpressions.Regex.Escape(previous)+@"-retained-[0-9a-f]{12}$"))return false;
            if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)return false;
            return IsRetainedCopy(path);
        }).Select(MeasurePreviousCopy).OrderByDescending(copy=>copy.Modified).ToArray();
    }

    private static PreviousCopy MeasurePreviousCopy(string path)
    {
        LocalProfileLocationStore.RejectLinks(path);
        return new(path,Directory.GetLastWriteTimeUtc(path),
            Directory.EnumerateFiles(path,"*",SearchOption.AllDirectories).Sum(name=>new FileInfo(name).Length));
    }

    internal static void DeletePreviousCopy(string root,PreviousCopy expected)
    {
        if(!PreviousCopies(root).Contains(expected))
            throw new IOException("The previous copy changed. Refresh the list before deleting it.");
        if(PreviousHasOtherFiles(expected.Path))
            throw new IOException("This copy contains additional files. Review them using the folder path before deleting it.");
        Directory.Delete(expected.Path,true);
    }

    internal static bool PreviousHasOtherFiles(string previous) =>
        Directory.Exists(previous)&&Directory.EnumerateFiles(previous,"*",SearchOption.AllDirectories)
            .Any(path =>
            {
                string relative=Path.GetRelativePath(previous,path);
                return relative is not (PreviousCopyMarker or "profile.lock")&&!LocalProfileLocationStore.Managed(relative);
            });

    internal static string PrepareLocalSnapshot(JsonObject snapshot, string destination, CancellationToken cancellation,bool keepPrevious=false)
    {
        destination = LocalProfileLocationStore.Canonical(destination);
        LocalProfileLocationStore.RejectLinkedAncestors(destination);
        if(!keepPrevious)RequireEmpty(destination);
        string parent = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(parent);
        string stage = Path.Combine(parent,".walletvault-move-"+Guid.NewGuid().ToString("N"));
        var files = snapshot["files"]?.AsObject() ?? throw new InvalidDataException("Invalid SFTP profile.");
        Directory.CreateDirectory(stage);
        long total=0;
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach(var entry in files)
            {
                cancellation.ThrowIfCancellationRequested();
                if(entry.Key.Length>1024||entry.Key.Split('/').Any(part=>!SafeComponent(part))||!seen.Add(entry.Key))
                    throw new InvalidDataException("The profile contains an invalid Windows file path.");
                if(entry.Key.EndsWith(".lock",StringComparison.OrdinalIgnoreCase))continue;
                string encoded=entry.Value?.GetValue<string>() ?? throw new InvalidDataException("Invalid profile file data.");
                if(encoded.Length>(SnapshotLimit-total)*4/3+8)throw new IOException("The profile exceeds the 32 MiB working-profile limit.");
                byte[] bytes=Convert.FromBase64String(encoded);
                try
                {
                    total+=bytes.Length;
                    if(total>SnapshotLimit)throw new IOException("The profile exceeds the 32 MiB working-profile limit.");
                    string target=Path.Combine(stage,entry.Key.Replace('/',Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    using(var output=PrivateFile.CreateNew(target)){output.Write(bytes);output.Flush(true);}
                    using var read=File.OpenRead(target);
                    if(!CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes),SHA256.HashData(read)))
                        throw new IOException("The copied profile could not be verified.");
                }
                finally{CryptographicOperations.ZeroMemory(bytes);}
            }
            if(!File.Exists(Path.Combine(stage,"vault.credential")))throw new IOException("The PC password record is missing from this profile.");
            string preference=Path.Combine(stage,"desktop","app-lock.json");
            if(File.Exists(preference))
            {
                using var settings=JsonDocument.Parse(File.ReadAllBytes(preference));
                ApplicationLockStore.SaveAt(stage,settings.RootElement.GetProperty("enabled").GetBoolean(),
                    settings.RootElement.GetProperty("minutes").GetInt32());
            }
            else ApplicationLockStore.SaveAt(stage,true,3);
            return stage;
        }
        catch { RemoveStage(stage);throw; }
    }

    internal static string? PublishLocalSnapshot(string stage,string target,string? previous=null,
        JsonObject? snapshot=null,Action? activate=null)
    {
        LocalProfileLocationStore.RejectLinkedAncestors(target);
        string? retired=null;
        if(previous==null)
        {
            RequireEmpty(target);
            if(Directory.Exists(target))Directory.Delete(target);
        }
        else
        {
            if(snapshot==null||RecognizeRetainedCopy(snapshot,target)!=previous)
                throw new IOException("The pending local profile move no longer matches the destination.");
            if(Directory.Exists(previous))
            {
                retired=previous+"-retained-"+Guid.NewGuid().ToString("N")[..12];
                Directory.Move(previous,retired);
            }
            try { Directory.Move(target,previous); }
            catch { if(retired!=null)Directory.Move(retired,previous);throw; }
        }

        bool published=false, marked=false;
        try
        {
            Directory.Move(stage,target);
            published=true;
            if(previous!=null)
            {
                using var marker=PrivateFile.CreateNew(Path.Combine(previous,PreviousCopyMarker));
                marked=true;
                marker.WriteByte((byte)'1');
                marker.Flush(true);
            }
            activate?.Invoke();
        }
        catch
        {
            if(published)Directory.Move(target,stage);
            if(previous!=null)
            {
                if(marked)File.Delete(Path.Combine(previous,PreviousCopyMarker));
                Directory.Move(previous,target);
                if(retired!=null)Directory.Move(retired,previous);
            }
            throw;
        }

        // Only a previously authenticated app-owned copy may be retired.
        // Leave it available if a filesystem error prevents safe cleanup.
        if(retired==null)return null;
        try
        {
            VerifyOwnedPrevious(snapshot!,retired);
            if(PreviousHasOtherFiles(retired))return retired;
            Directory.Delete(retired,true);return null;
        }
        catch(Exception error)when(error is IOException or UnauthorizedAccessException){return retired;}
    }

    internal sealed class OccupiedLocalFolder(string path)
        : IOException($"Choose a new or empty local folder. The files in {path} were kept.");

    internal static string? SuggestLocalDestination(string preferred, string? retained)
    {
        if(string.Equals(preferred,retained,StringComparison.OrdinalIgnoreCase))return preferred;
        for(int number=1;number<=100;number++)
        {
            string candidate=number==1?preferred:$"{preferred}-{number}";
            try
            {
                LocalProfileLocationStore.RejectLinkedAncestors(candidate);
                RequireEmpty(candidate);
                return candidate;
            }
            catch(Exception error)when(error is IOException or UnauthorizedAccessException){}
        }
        return null;
    }

    internal static void ValidateEmptyLocalDestination(string target)
    {
        LocalProfileLocationStore.RejectLinkedAncestors(target);
        RequireEmpty(target);
    }

    private static void RequireEmpty(string target)
    {
        if(File.Exists(target)||Directory.Exists(target)&&Directory.EnumerateFileSystemEntries(target).Any())
            throw new OccupiedLocalFolder(target);
    }
    internal static void RemoveStage(string? stage)
    {
        if(stage==null)return;
        try { LocalProfileLocationStore.RejectLinks(stage); Directory.Delete(stage,true); }
        catch(IOException) { }
        catch(UnauthorizedAccessException) { }
    }
}
