using System.Security.Cryptography;
using System.Text;

namespace TsubasaSharp.Rollout;

/// <summary>Small file-system helpers used for payload copies, backups and integrity checks.</summary>
internal static class FileSystemOps
{
    private const int BufferSize = 81_920;
    private const UnixFileMode PermissionBits =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
        UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    /// <summary>Only the nine regular permission bits may be copied; never setuid, setgid or sticky.</summary>
    internal static UnixFileMode RestrictUnixFileMode(UnixFileMode mode) => mode & PermissionBits;

    /// <summary>Applies a restricted Unix mode on Unix hosts; Windows has no execute-bit equivalent.</summary>
    internal static void ApplyUnixFileMode(string path, UnixFileMode mode)
    {
        UnixFileMode restricted = RestrictUnixFileMode(mode);
        if (OperatingSystem.IsWindows() || restricted == UnixFileMode.None)
            return;
        File.SetUnixFileMode(path, restricted);
    }

    public static void CopyDirectory(string sourceDirectory, string destinationDirectory, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);
        var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceDirectory));
        var destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destinationDirectory));
        Directory.CreateDirectory(destination);
        var directoryModes = new List<(string Path, UnixFileMode Mode)>();
        if (!OperatingSystem.IsWindows())
            directoryModes.Add((destination, File.GetUnixFileMode(source)));
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string targetDirectory = Path.Combine(destination, Path.GetRelativePath(source, directory));
            Directory.CreateDirectory(targetDirectory);
            if (!OperatingSystem.IsWindows())
                directoryModes.Add((targetDirectory, File.GetUnixFileMode(directory)));
        }

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            var parent = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            CopyFile(file, target, cancellationToken);
        }

        // Apply directory permissions only after all children exist: a read-only or
        // non-searchable source directory must not make its own copy fail halfway.
        foreach ((string path, UnixFileMode mode) in directoryModes)
            ApplyUnixFileMode(path, mode);
    }

    public static void CopyFile(string sourcePath, string destinationPath, CancellationToken cancellationToken)
    {
        using var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.SequentialScan);
        using var output = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, FileOptions.SequentialScan);
        var buffer = new byte[BufferSize];
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = input.Read(buffer, 0, buffer.Length);
            if (read == 0)
            {
                break;
            }

            output.Write(buffer, 0, read);
        }

        // FileStream creates with the process umask (usually 0644). Preserve the
        // payload's executable and access bits so a copied binary can still run
        // after bootstrap, upgrade extraction, backup or rollback.
        if (!OperatingSystem.IsWindows())
            ApplyUnixFileMode(destinationPath, File.GetUnixFileMode(sourcePath));
    }

    /// <summary>
    /// Computes a deterministic digest over a payload directory: files in ordinal order of their relative
    /// forward-slash path, each contributing its UTF-8 path, a zero byte and its SHA-256 digest.
    /// </summary>
    public static string ComputePayloadDigest(string directory, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (!Directory.Exists(root))
        {
            throw new DirectoryNotFoundException("The payload directory does not exist.");
        }

        var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(path => (FullPath: path, RelativePath: Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/').Replace(Path.AltDirectorySeparatorChar, '/'))) 
            .OrderBy(item => item.RelativePath, StringComparer.Ordinal)
            .ToArray();

        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            digest.AppendData(Encoding.UTF8.GetBytes(file.RelativePath));
            digest.AppendData([0]);
            using var stream = new FileStream(file.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.SequentialScan);
            digest.AppendData(SHA256.HashData(stream));
        }

        return Convert.ToHexStringLower(digest.GetHashAndReset());
    }

    public static List<string> FindMissingRequiredFiles(string payloadDirectory, IReadOnlyList<string> requiredFiles)
    {
        var missing = new List<string>();
        foreach (var relativePath in requiredFiles)
        {
            string fullPath;
            try
            {
                fullPath = PathRules.CombineUnderRoot(payloadDirectory, relativePath);
            }
            catch (ArgumentException)
            {
                missing.Add(relativePath);
                continue;
            }

            if (!File.Exists(fullPath))
            {
                missing.Add(relativePath);
            }
        }

        return missing;
    }

    public static bool TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }

            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}
