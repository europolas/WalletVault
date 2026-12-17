using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace WalletVault;

// Explicit exports only. The file is owner-restricted at creation, before any
// plaintext bytes are written; existing files and links are never overwritten.
internal static class PrivateFile
{
    internal static void WriteUtf8New(string path, ReadOnlySpan<char> contents)
    {
        byte[] bytes = new byte[Encoding.UTF8.GetByteCount(contents)];
        bool created = false;
        try
        {
            Encoding.UTF8.GetBytes(contents, bytes);
            using var stream = CreateNew(path);
            created = true;
            stream.Write(bytes);
            stream.Flush(true);
        }
        catch
        {
            if (created) try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static FileStream CreateNew(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var owner = WindowsIdentity.GetCurrent().User ?? throw new UnauthorizedAccessException("The Windows account identity could not be verified.");
            var security = new FileSecurity();
            security.SetOwner(owner);
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
            return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None, 4096, FileOptions.WriteThrough, security);
        }
        return new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        });
    }
}
