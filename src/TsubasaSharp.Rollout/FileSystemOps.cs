using System.Security.Cryptography;
using System.Text;

namespace TsubasaSharp.Rollout;

/// <summary>Small file-system helpers used for payload copies, backups and integrity checks.</summary>
internal static class FileSystemOps
{
    private const int BufferSize = 81_920;

    public static void CopyDirectory(string sourceDirectory, string destinationDirectory, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);
        var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceDirectory));
        var destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destinationDirectory));
        Directory.CreateDirectory(destination);
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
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
