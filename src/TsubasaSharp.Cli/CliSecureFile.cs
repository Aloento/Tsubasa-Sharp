using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace TsubasaSharp.Cli;

/// <summary>Windows ACL policy for files written by <see cref="CliSecureFile"/>.</summary>
internal enum CliFileAclPolicy
{
    OwnerOnly,
    ServerConfig,
    ServiceState,
}

/// <summary>
/// Atomic secret/state file writer. Files are created owner-only (0600 on Unix) in the target directory,
/// flushed, then renamed over the destination. On Windows, server configs also grant LocalSystem and
/// Administrators access so the SCM service can read them, and service state is readable by local users
/// for status inspection. Failure messages contain no file contents.
/// </summary>
internal static class CliSecureFile
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static void WriteAtomic(string path, string content, bool overwrite, string? displayPath = null,
        CliFileAclPolicy aclPolicy = CliFileAclPolicy.OwnerOnly)
    {
        string shown = displayPath ?? path;
        byte[] bytes;
        try
        {
            bytes = StrictUtf8.GetBytes(content);
        }
        catch (EncoderFallbackException)
        {
            throw new CliOperationException("E_FILE_WRITE_FAILED", $"could not encode '{shown}' as UTF-8");
        }

        WriteBytesAtomic(path, bytes, overwrite, shown, aclPolicy);
    }

    /// <summary>Same atomic owner-only write as <see cref="WriteAtomic"/>, for binary content such as QR PNG bytes.</summary>
    public static void WriteAtomicBytes(string path, ReadOnlySpan<byte> content, bool overwrite, string? displayPath = null)
    {
        WriteBytesAtomic(path, content, overwrite, displayPath ?? path, CliFileAclPolicy.OwnerOnly);
    }

    private static void WriteBytesAtomic(string path, ReadOnlySpan<byte> bytes, bool overwrite, string shown,
        CliFileAclPolicy aclPolicy)
    {
        string? directory = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(directory))
            throw new CliOperationException("E_FILE_WRITE_FAILED", $"could not write '{shown}': path has no parent directory");

        try
        {
            Directory.CreateDirectory(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            throw new CliOperationException("E_FILE_WRITE_FAILED", $"could not create directory for '{shown}': {ex.GetType().Name}");
        }

        if (!overwrite && (File.Exists(path) || Directory.Exists(path)))
            throw new CliOperationException("E_FILE_EXISTS", $"file already exists: '{shown}'");
        if (Directory.Exists(path))
            throw new CliOperationException("E_FILE_WRITE_FAILED", $"target is a directory: '{shown}'");

        string temp = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.WriteThrough,
            };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

            using (var stream = new FileStream(temp, options))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            else
                TryApplyWindowsAcl(temp, aclPolicy);

            File.Move(temp, path, overwrite);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or System.Security.SecurityException)
        {
            TryDelete(temp);
            if (!overwrite && File.Exists(path))
                throw new CliOperationException("E_FILE_EXISTS", $"file already exists: '{shown}'");
            throw new CliOperationException("E_FILE_WRITE_FAILED", $"could not write '{shown}': {ex.GetType().Name}");
        }
    }

    private static void TryApplyWindowsAcl(string path, CliFileAclPolicy policy)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            SecurityIdentifier? user = identity.User;
            if (user is null) return;

            var security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            var fullControl = new HashSet<SecurityIdentifier> { user };
            if (policy != CliFileAclPolicy.OwnerOnly)
            {
                fullControl.Add(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null));
                fullControl.Add(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
            }
            foreach (SecurityIdentifier sid in fullControl)
                security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
            if (policy == CliFileAclPolicy.ServiceState)
            {
                var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
                security.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.Read, AccessControlType.Allow));
            }
            security.SetOwner(user);
            new FileInfo(path).SetAccessControl(security);
        }
        catch (Exception)
        {
            // Best effort on Windows: filesystems/ACL providers may not support these ACLs.
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception)
        {
            // The original, secret-free write error is more useful than a cleanup failure.
        }
    }
}
