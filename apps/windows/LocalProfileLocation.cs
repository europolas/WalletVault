using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
namespace WalletVault;
internal sealed record LocalProfileLocation(bool DefaultLocation,string Directory,string? ProfileId,string? CredentialId,string[] ExpectedFiles);
internal static class LocalProfileLocationStore
{
    internal static readonly string DefaultDirectory=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"WalletVault","data");
    internal static string ConfigurationPath=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"WalletVault","local-profile-location.json");
    internal const string Marker=SftpProfileSession.ProfileIdentityPath;
    internal static LocalProfileLocation Current=new(true,DefaultDirectory,null,null,[]);
    internal static string Canonical(string directory){string value=Path.GetFullPath(directory.Trim()).TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar);if(!Path.IsPathFullyQualified(directory)||value==Path.GetPathRoot(value)?.TrimEnd('\\','/')||value.Length<4)throw new IOException("Choose a dedicated WalletVault folder, not the drive root.");return value;}
    internal static LocalProfileLocation Load()
    {
        if(!File.Exists(ConfigurationPath))return Current=new(true,DefaultDirectory,null,null,[]);
        if(new FileInfo(ConfigurationPath).Length>131072)throw new IOException("The saved profile location is invalid.");using var doc=JsonDocument.Parse(File.ReadAllBytes(ConfigurationPath));var value=doc.RootElement;
        bool standard=value.GetProperty("DefaultLocation").GetBoolean();string directory=standard?DefaultDirectory:Canonical(value.GetProperty("Directory").GetString()??"");
        var expected=value.GetProperty("ExpectedFiles").Deserialize<string[]>()??[];if(expected.Length>1024||expected.Any(f=>!SafeRelative(f)))throw new IOException("The saved profile file list is invalid.");return Current=new(standard,directory,value.GetProperty("ProfileId").GetString(),value.GetProperty("CredentialId").GetString(),expected);
    }
    internal static void Save(LocalProfileLocation value){RemoteProfileCrypto.AtomicLocal(ConfigurationPath,JsonSerializer.SerializeToUtf8Bytes(value));Current=value;}
    internal static string? Identity(string root,string file,string field){string path=Path.Combine(root,file);if(!File.Exists(path))return null;using var doc=JsonDocument.Parse(File.ReadAllBytes(path));return doc.RootElement.GetProperty(field).GetString();}
    internal static string? Missing(LocalProfileLocation location)
    {
        if(location.ProfileId==null&&location.CredentialId==null&&location.ExpectedFiles.Length==0)return null;
        if(!System.IO.Directory.Exists(location.Directory))return "The configured profile folder is unavailable. Connect the drive or locate the same profile in another folder.";
        if(location.ProfileId!=null&&Identity(location.Directory,Marker,"id")!=location.ProfileId)return "The configured profile marker is missing or belongs to a different profile.";
        if(location.CredentialId!=null&&Identity(location.Directory,"vault.credential","id")!=location.CredentialId)return "The expected PC credential file is missing or belongs to another profile.";
        foreach(string relative in location.ExpectedFiles){if(!SafeRelative(relative)||!File.Exists(Path.Combine(location.Directory,relative)))return "Expected profile files are missing. Select the folder containing the complete profile.";}
        return null;
    }
    private static bool SafeRelative(string path)=>!Path.IsPathRooted(path)&&!path.Split('\\','/').Any(p=>p is ".." or "." or "");
    internal static LocalProfileLocation At(LocalProfileLocation original,string directory)=>original with{DefaultLocation=string.Equals(Canonical(directory),Canonical(DefaultDirectory),StringComparison.OrdinalIgnoreCase),Directory=Canonical(directory)};
    internal static void Remember(string root,IEnumerable<string> ids)
    {
        if(!string.Equals(Path.GetFullPath(root),Path.GetFullPath(Current.Directory),StringComparison.OrdinalIgnoreCase))return;
        string? profile=Identity(root,Marker,"id");if(profile==null){profile=Guid.NewGuid().ToString();RemoteProfileCrypto.AtomicLocal(Path.Combine(root,Marker),JsonSerializer.SerializeToUtf8Bytes(new{id=profile}));}
        var files=ids.Select(id=>"vaults/"+Guid.Parse(id)+".wvlt").ToList();foreach(string f in new[]{"vault.credential","phone.pairing"})if(File.Exists(Path.Combine(root,f)))files.Add(f);
        Save(Current with{ProfileId=profile,CredentialId=Identity(root,"vault.credential","id"),ExpectedFiles=files.ToArray()});
    }
    internal static void VerifyRelocation(string directory)
    {
        var candidate=At(Current,directory);var error=Missing(candidate);if(error!=null)throw new IOException(error);
    }
    internal static bool Managed(string relative) {
        relative=relative.Replace('\\','/');if(relative.EndsWith(".wvbackup",StringComparison.OrdinalIgnoreCase)||relative.EndsWith(".wvsbackup",StringComparison.OrdinalIgnoreCase))return false;
        if(relative.StartsWith("rotations/",StringComparison.Ordinal)||relative.StartsWith("airgap/",StringComparison.Ordinal)||relative.StartsWith("pending-delivery/",StringComparison.Ordinal)||relative.StartsWith("vaults/",StringComparison.Ordinal)||relative.StartsWith("monero/",StringComparison.Ordinal)||relative.StartsWith("pending/",StringComparison.Ordinal)||relative.StartsWith("tpm/",StringComparison.Ordinal)||relative.StartsWith("manual/",StringComparison.Ordinal)||relative.StartsWith("pairing-history/",StringComparison.Ordinal))return true;
        return new[]{"manual.identity","desktop.identity","full-restore.pending","tpm-rebind.pending","phone.pairing","pair.pending","manual.counter","manual.sequence","manual.counter.lock","vault.credential","organization.dpapi","address-book.dpapi","desktop/appearance.json","desktop/providers.dpapi","desktop/address-protection.dpapi","desktop/app-lock.json","desktop/starter-guide.json",Marker,"desktop/reset-recovery.json","reset.authorized","tpm.profile","tpm-short.json","app-lock.dpapi","pc-protection.json","pc-mode-switch.json","maximum-delay.dpapi","maximum-delay-change.dpapi","pc-migration.pending","desktop/transaction-notifications.json","desktop/activity-references.dpapi"}.Contains(relative)||relative.StartsWith("transactions/",StringComparison.Ordinal)||relative.StartsWith("desktop/logs/",StringComparison.Ordinal);
    }
    internal static int Move(string source,string destination)
    {
        source=Canonical(source);destination=Canonical(destination);if(source.Equals(destination,StringComparison.OrdinalIgnoreCase))return 0;
        if(destination.StartsWith(source+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)||source.StartsWith(destination+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new IOException("Profile folders must not be inside one another.");
        if(!System.IO.Directory.Exists(source))throw new IOException("The source profile is unavailable. Locate it before moving it.");
        if(System.IO.Directory.Exists(destination)&&System.IO.Directory.EnumerateFileSystemEntries(destination).Any())throw new IOException("Choose an empty destination. Existing files will never be overwritten.");
        RejectLinks(source);System.IO.Directory.CreateDirectory(destination);RejectLinks(destination);
        var files=System.IO.Directory.EnumerateFiles(source,"*",SearchOption.AllDirectories).Where(f=>Managed(Path.GetRelativePath(source,f))&&!f.EndsWith(".lock",StringComparison.OrdinalIgnoreCase)).ToArray();
        var copied=new List<string>();bool switched=false;
        try{
            foreach(string file in files){string target=Path.Combine(destination,Path.GetRelativePath(source,file));System.IO.Directory.CreateDirectory(Path.GetDirectoryName(target)!);File.Copy(file,target,false);copied.Add(target);using var a=File.OpenRead(file);using var b=File.OpenRead(target);if(!CryptographicOperations.FixedTimeEquals(SHA256.HashData(a),SHA256.HashData(b)))throw new IOException("The copied profile did not verify. The original is unchanged.");}
            var next=At(Current,destination);string? missing=Missing(next);if(missing!=null)throw new IOException(missing);Save(next);switched=true;if(Missing(next)!=null)throw new IOException("The destination became unavailable. The originals were retained; reconnect the drive or locate the original profile.");
            int remaining=0;foreach(string file in files)try{File.Delete(file);}catch(IOException){remaining++;}catch(UnauthorizedAccessException){remaining++;}return remaining;
        }catch{if(!switched)foreach(string file in copied)if(File.Exists(file))File.Delete(file);throw;}
    }
    internal static void RejectLinkedAncestors(string root)
    {
        for(var path=new DirectoryInfo(root);path!=null;path=path.Parent)if(path.Exists&&(path.Attributes&FileAttributes.ReparsePoint)!=0)throw new IOException("Linked profile locations are not supported.");
    }
    internal static void RejectLinks(string root)
    {
        RejectLinkedAncestors(root);
        var pending=new Stack<string>();pending.Push(root);int count=0;
        while(pending.Count>0)foreach(string entry in System.IO.Directory.EnumerateFileSystemEntries(pending.Pop())){if(++count>8192)throw new IOException("The profile contains too many files.");var attributes=File.GetAttributes(entry);if((attributes&FileAttributes.ReparsePoint)!=0||Path.GetFileName(entry)==".git")throw new IOException("A profile cannot contain links or source-control directories.");if((attributes&FileAttributes.Directory)!=0)pending.Push(entry);}
    }
}
