using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;

namespace TsubasaSharp.Rollout;

public enum ReleaseArchiveFormat
{
    TarGzip,
    Zip,
}

/// <summary>Configurable bounds applied while extracting a release archive.</summary>
public sealed record ReleaseArchiveLimits
{
    /// <summary>Maximum number of entries (files and directories) in the archive. Default 10,000.</summary>
    public int MaxEntries { get; init; } = 10_000;

    /// <summary>Maximum uncompressed size of a single file entry. Default 256 MiB.</summary>
    public long MaxEntryBytes { get; init; } = 256L * 1024 * 1024;

    /// <summary>Maximum uncompressed size of all files together. Default 1 GiB.</summary>
    public long MaxTotalBytes { get; init; } = 1024L * 1024 * 1024;

    /// <summary>Maximum length of an entry's relative path. Default 512 characters.</summary>
    public int MaxPathLength { get; init; } = 512;

    internal void Validate()
    {
        if (MaxEntries is < 1 or > 1_000_000)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxEntries), "MaxEntries must be between 1 and 1,000,000.");
        }

        if (MaxEntryBytes < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxEntryBytes), "MaxEntryBytes must be positive.");
        }

        if (MaxTotalBytes < MaxEntryBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxTotalBytes), "MaxTotalBytes must be at least MaxEntryBytes.");
        }

        if (MaxPathLength is < 16 or > 4096)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxPathLength), "MaxPathLength must be between 16 and 4096.");
        }
    }
}

public sealed record ReleaseArchiveResult
{
    public required ReleaseArchiveFormat Format { get; init; }

    public required int EntryCount { get; init; }

    public required int FileCount { get; init; }

    public required long TotalBytes { get; init; }
}

public enum ReleaseArtifactError
{
    ArtifactNotFound,
    ArtifactUnreadable,
    HashMismatch,
    UnsupportedFormat,
    FormatMismatch,
    InvalidDestination,
    InvalidEntryPath,
    DisallowedEntryType,
    DuplicateEntry,
    TooManyEntries,
    EntryTooLarge,
    ArchiveTooLarge,
    CorruptArchive,
}

/// <summary>Raised when an artifact fails integrity checks or is rejected by safe extraction.</summary>
public sealed class ReleaseArtifactException : Exception
{
    public ReleaseArtifactException(ReleaseArtifactError error, string message, string? entryName = null)
        : base(message)
    {
        Error = error;
        EntryName = entryName;
    }

    public ReleaseArtifactException(ReleaseArtifactError error, string message, Exception innerException, string? entryName = null)
        : base(message, innerException)
    {
        Error = error;
        EntryName = entryName;
    }

    public ReleaseArtifactError Error { get; }

    public string? EntryName { get; }
}

/// <summary>
/// Offline artifact handling: verifies the exact SHA-256 of a local .tar.gz or .zip archive and extracts it into
/// a fresh directory. Only relative regular files and directories are accepted; links, devices, traversal paths,
/// duplicate entries and archives exceeding the configured limits are rejected before anything is written.
/// </summary>
public static class ReleaseArchiveExtractor
{
    private const int BufferSize = 81_920;

    public static ReleaseArchiveResult Extract(
        string artifactPath,
        string expectedSha256,
        string destinationDirectory,
        ReleaseArchiveLimits? limits = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(artifactPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedSha256);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);
        limits ??= new ReleaseArchiveLimits();
        limits.Validate();
        if (!IsHexSha256(expectedSha256))
        {
            throw new ArgumentException("expectedSha256 must contain exactly 64 hexadecimal characters.", nameof(expectedSha256));
        }

        cancellationToken.ThrowIfCancellationRequested();
        var artifactFull = Path.GetFullPath(artifactPath);
        var destinationFull = Path.GetFullPath(destinationDirectory);
        if (File.Exists(destinationFull) || Directory.Exists(destinationFull))
        {
            throw new ReleaseArtifactException(ReleaseArtifactError.InvalidDestination, "The extraction destination must not exist.");
        }

        FileStream stream;
        try
        {
            stream = new FileStream(artifactFull, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.SequentialScan);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new ReleaseArtifactException(ReleaseArtifactError.ArtifactNotFound, "The artifact file does not exist.", ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ReleaseArtifactException(ReleaseArtifactError.ArtifactUnreadable, "The artifact file could not be opened: " + ex.Message, ex);
        }

        using (stream)
        {
            var completed = false;
            var destinationCreated = false;
            try
            {
                byte[] actualHash;
                try
                {
                    actualHash = SHA256.HashData(stream);
                }
                catch (IOException ex)
                {
                    throw new ReleaseArtifactException(ReleaseArtifactError.ArtifactUnreadable, "The artifact file could not be read: " + ex.Message, ex);
                }

                var expectedHash = Convert.FromHexString(expectedSha256.ToLowerInvariant());
                if (!CryptographicOperations.FixedTimeEquals(actualHash, expectedHash))
                {
                    throw new ReleaseArtifactException(ReleaseArtifactError.HashMismatch, "The artifact SHA-256 does not match the expected digest.");
                }

                stream.Position = 0;
                Span<byte> header = stackalloc byte[4];
                var headerLength = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
                var format = DetectFormat(header[..headerLength]);
                if (format is null)
                {
                    throw new ReleaseArtifactException(ReleaseArtifactError.UnsupportedFormat, "The artifact is not a supported gzip-compressed tar or zip archive.");
                }

                var expectedFromExtension = FormatFromExtension(artifactFull);
                if (expectedFromExtension != format)
                {
                    throw new ReleaseArtifactException(ReleaseArtifactError.FormatMismatch, "The artifact file name extension does not match the detected archive format.");
                }

                stream.Position = 0;
                cancellationToken.ThrowIfCancellationRequested();
                Directory.CreateDirectory(destinationFull);
                destinationCreated = true;

                ReleaseArchiveResult result;
                try
                {
                    result = format == ReleaseArchiveFormat.Zip
                        ? ExtractZip(stream, destinationFull, limits, cancellationToken)
                        : ExtractTarGzip(stream, destinationFull, limits, cancellationToken);
                }
                catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or FormatException)
                {
                    throw new ReleaseArtifactException(ReleaseArtifactError.CorruptArchive, "The archive is corrupt or truncated: " + ex.Message, ex);
                }

                completed = true;
                return result;
            }
            finally
            {
                if (destinationCreated && !completed)
                {
                    TryDeleteDirectory(destinationFull);
                }
            }
        }
    }

    /// <summary>Detects the archive format from the leading magic bytes, or returns <see langword="null"/>.</summary>
    public static ReleaseArchiveFormat? DetectFormat(ReadOnlySpan<byte> header)
    {
        if (header.Length >= 2 && header[0] == 0x1F && header[1] == 0x8B)
        {
            return ReleaseArchiveFormat.TarGzip;
        }

        if (header.Length >= 4 && header[0] == (byte)'P' && header[1] == (byte)'K')
        {
            var validLocal = header[2] == 0x03 && header[3] == 0x04;
            var validEmpty = header[2] == 0x05 && header[3] == 0x06;
            var validSpanned = header[2] == 0x07 && header[3] == 0x08;
            if (validLocal || validEmpty || validSpanned)
            {
                return ReleaseArchiveFormat.Zip;
            }
        }

        return null;
    }

    private static ReleaseArchiveFormat? FormatFromExtension(string path)
    {
        if (path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            return ReleaseArchiveFormat.Zip;
        }

        if (path.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase))
        {
            return ReleaseArchiveFormat.TarGzip;
        }

        return null;
    }

    private static ReleaseArchiveResult ExtractZip(Stream stream, string destinationRoot, ReleaseArchiveLimits limits, CancellationToken cancellationToken)
    {
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        var state = new ExtractionState(destinationRoot, limits);
        var pendingDirectoryModes = new List<(string Path, UnixFileMode Mode)>();
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = entry.FullName;
            var unixType = ((uint)entry.ExternalAttributes >> 16) & 0xF000;
            var isDirectoryByType = unixType == 0x4000;
            var isDirectoryByDosAttribute = unixType == 0 && (entry.ExternalAttributes & 0x10) != 0;
            var endsWithSlash = name.EndsWith('/');
            if (unixType != 0 && unixType != 0x8000 && unixType != 0x4000)
            {
                throw new ReleaseArtifactException(
                    ReleaseArtifactError.DisallowedEntryType,
                    $"The zip entry '{Sanitize(name)}' is a link or special file, which is not allowed.",
                    name);
            }

            if (endsWithSlash && unixType == 0x8000)
            {
                throw new ReleaseArtifactException(ReleaseArtifactError.InvalidEntryPath, $"The zip entry '{Sanitize(name)}' is marked as a file but ends with a slash.", name);
            }

            var isDirectory = endsWithSlash || isDirectoryByType || isDirectoryByDosAttribute;
            if (isDirectory && entry.Length != 0)
            {
                throw new ReleaseArtifactException(ReleaseArtifactError.CorruptArchive, $"The zip directory entry '{Sanitize(name)}' declares file data.", name);
            }

            var normalized = state.Register(name, isDirectory);
            if (isDirectory)
            {
                Directory.CreateDirectory(state.Resolve(normalized));
                if (!OperatingSystem.IsWindows() && unixType == 0x4000)
                    pendingDirectoryModes.Add((state.Resolve(normalized), (UnixFileMode)((uint)entry.ExternalAttributes >> 16 & 0x1FF)));
                continue;
            }

            if (entry.Length < 0)
            {
                throw new ReleaseArtifactException(ReleaseArtifactError.CorruptArchive, $"The zip entry '{Sanitize(name)}' has a negative length.", name);
            }

            state.CheckDeclaredFileSize(normalized, entry.Length);
            using var input = entry.Open();
            UnixFileMode? mode = !OperatingSystem.IsWindows() && unixType == 0x8000
                ? (UnixFileMode)((uint)entry.ExternalAttributes >> 16 & 0x1FF)
                : null;
            state.ExtractFile(normalized, input, entry.Length, cancellationToken, mode);
        }

        foreach ((string directoryPath, UnixFileMode directoryMode) in pendingDirectoryModes)
            FileSystemOps.ApplyUnixFileMode(directoryPath, directoryMode);

        return state.ToResult(ReleaseArchiveFormat.Zip);
    }

    private static ReleaseArchiveResult ExtractTarGzip(Stream stream, string destinationRoot, ReleaseArchiveLimits limits, CancellationToken cancellationToken)
    {
        using var gzip = new GZipStream(stream, CompressionMode.Decompress, leaveOpen: true);
        using var reader = new TarReader(gzip, leaveOpen: false);
        var state = new ExtractionState(destinationRoot, limits);
        var pendingDirectoryModes = new List<(string Path, UnixFileMode Mode)>();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TarEntry? entry;
            try
            {
                entry = reader.GetNextEntry(copyData: false);
            }
            catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or FormatException)
            {
                throw new ReleaseArtifactException(ReleaseArtifactError.CorruptArchive, "The gzip-compressed tar archive is corrupt: " + ex.Message, ex);
            }

            if (entry is null)
            {
                break;
            }

            var type = entry.EntryType;
            var isDirectory = type == TarEntryType.Directory;
            var isFile = type is TarEntryType.RegularFile or TarEntryType.V7RegularFile;
            if (!isDirectory && !isFile)
            {
                throw new ReleaseArtifactException(
                    ReleaseArtifactError.DisallowedEntryType,
                    $"The tar entry '{Sanitize(entry.Name)}' has unsupported type {type}; only regular files and directories are allowed.",
                    entry.Name);
            }

            var normalized = state.Register(entry.Name, isDirectory);
            if (isDirectory)
            {
                if (entry.Length != 0)
                {
                    throw new ReleaseArtifactException(ReleaseArtifactError.CorruptArchive, $"The tar directory entry '{Sanitize(entry.Name)}' declares file data.", entry.Name);
                }

                Directory.CreateDirectory(state.Resolve(normalized));
                if (!OperatingSystem.IsWindows())
                    pendingDirectoryModes.Add((state.Resolve(normalized), entry.Mode));
                continue;
            }

            if (entry.Length < 0)
            {
                throw new ReleaseArtifactException(ReleaseArtifactError.CorruptArchive, $"The tar entry '{Sanitize(entry.Name)}' has a negative length.", entry.Name);
            }

            state.CheckDeclaredFileSize(normalized, entry.Length);
            UnixFileMode? mode = OperatingSystem.IsWindows() ? null : entry.Mode;
            if (entry.Length == 0)
            {
                state.ExtractFile(normalized, Stream.Null, 0, cancellationToken, mode);
            }
            else
            {
                var data = entry.DataStream ?? throw new ReleaseArtifactException(ReleaseArtifactError.CorruptArchive, $"The tar entry '{Sanitize(entry.Name)}' has no data stream.", entry.Name);
                state.ExtractFile(normalized, data, entry.Length, cancellationToken, mode);
            }
        }

        // Directory modes are applied after extraction because an archive may list
        // a directory before the files inside it; removing write/search too early
        // would make those files impossible to create.
        foreach ((string directoryPath, UnixFileMode directoryMode) in pendingDirectoryModes)
            FileSystemOps.ApplyUnixFileMode(directoryPath, directoryMode);

        return state.ToResult(ReleaseArchiveFormat.TarGzip);
    }

    private static bool IsHexSha256(string value)
    {
        if (value.Length != 64)
        {
            return false;
        }

        foreach (var c in value)
        {
            if (!char.IsAsciiHexDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    private static string Sanitize(string name)
    {
        const int maxLength = 120;
        var builder = new System.Text.StringBuilder(Math.Min(name.Length, maxLength));
        foreach (var c in name)
        {
            if (builder.Length >= maxLength)
            {
                break;
            }

            builder.Append(c < 0x20 || c == 0x7F ? '?' : c);
        }

        return builder.ToString();
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed class ExtractionState(string destinationRoot, ReleaseArchiveLimits limits)
    {
        private readonly Dictionary<string, bool> _nodes = new(StringComparer.Ordinal);
        private int _entryCount;
        private int _fileCount;
        private long _totalBytes;

        public string Register(string rawName, bool isDirectory)
        {
            var candidate = rawName;
            if (candidate.EndsWith('/'))
            {
                if (!isDirectory || candidate.EndsWith("//", StringComparison.Ordinal))
                {
                    throw new ReleaseArtifactException(ReleaseArtifactError.InvalidEntryPath, $"The archive entry path '{Sanitize(rawName)}' is not a valid relative file path.", rawName);
                }

                candidate = candidate[..^1];
            }
            else if (isDirectory)
            {
                throw new ReleaseArtifactException(ReleaseArtifactError.InvalidEntryPath, $"The directory entry '{Sanitize(rawName)}' must end with a slash.", rawName);
            }

            if (candidate.Length > limits.MaxPathLength)
            {
                throw new ReleaseArtifactException(
                    ReleaseArtifactError.InvalidEntryPath,
                    $"The archive entry path '{Sanitize(rawName)}' is unsafe: the path is too long.",
                    rawName);
            }

            if (!PathRules.TryValidateRelativeFilePath(candidate, out var normalized, out var error) ||
                !string.Equals(normalized, candidate, StringComparison.Ordinal))
            {
                throw new ReleaseArtifactException(
                    ReleaseArtifactError.InvalidEntryPath,
                    $"The archive entry path '{Sanitize(rawName)}' is unsafe: {error}.",
                    rawName);
            }

            _entryCount++;
            if (_entryCount > limits.MaxEntries)
            {
                throw new ReleaseArtifactException(ReleaseArtifactError.TooManyEntries, $"The archive contains more than the configured limit of {limits.MaxEntries} entries.");
            }

            var slash = -1;
            while ((slash = candidate.IndexOf('/', slash + 1)) >= 0)
            {
                var ancestor = candidate[..slash];
                if (_nodes.TryGetValue(ancestor, out var ancestorIsFile) && ancestorIsFile)
                {
                    throw new ReleaseArtifactException(ReleaseArtifactError.DuplicateEntry, $"The archive entry '{Sanitize(rawName)}' uses the file '{Sanitize(ancestor)}' as a directory.", rawName);
                }

                if (!_nodes.ContainsKey(ancestor))
                {
                    _nodes[ancestor] = false;
                }
            }

            if (_nodes.TryGetValue(candidate, out var existingIsFile))
            {
                if (!isDirectory || existingIsFile)
                {
                    throw new ReleaseArtifactException(ReleaseArtifactError.DuplicateEntry, $"The archive contains the entry '{Sanitize(candidate)}' more than once or with conflicting types.", rawName);
                }

                return candidate;
            }

            _nodes.Add(candidate, !isDirectory);
            if (!isDirectory)
            {
                _fileCount++;
            }

            return candidate;
        }

        public string Resolve(string normalizedRelativePath)
        {
            var separator = Path.DirectorySeparatorChar;
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destinationRoot));
            var full = Path.GetFullPath(Path.Combine(root, normalizedRelativePath.Replace('/', separator)));
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!full.StartsWith(root + separator, comparison))
            {
                throw new ReleaseArtifactException(ReleaseArtifactError.InvalidEntryPath, $"The archive entry '{Sanitize(normalizedRelativePath)}' escapes the extraction root.");
            }

            return full;
        }

        public void CheckDeclaredFileSize(string normalizedRelativePath, long declaredLength)
        {
            if (declaredLength > limits.MaxEntryBytes)
            {
                throw new ReleaseArtifactException(ReleaseArtifactError.EntryTooLarge, $"The archive entry '{Sanitize(normalizedRelativePath)}' exceeds the per-entry size limit of {limits.MaxEntryBytes} bytes.");
            }

            if (_totalBytes + declaredLength > limits.MaxTotalBytes)
            {
                throw new ReleaseArtifactException(ReleaseArtifactError.ArchiveTooLarge, $"The archive exceeds the total uncompressed size limit of {limits.MaxTotalBytes} bytes.");
            }
        }

        public void ExtractFile(string normalizedRelativePath, Stream input, long? declaredLength, CancellationToken cancellationToken, UnixFileMode? unixMode = null)
        {
            var fullPath = Resolve(normalizedRelativePath);
            var parent = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            long written = 0;
            using (var output = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize, FileOptions.SequentialScan))
            {
                var buffer = new byte[BufferSize];
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var read = input.Read(buffer, 0, buffer.Length);
                    if (read == 0)
                    {
                        break;
                    }

                    written += read;
                    if (written > limits.MaxEntryBytes)
                    {
                        throw new ReleaseArtifactException(ReleaseArtifactError.EntryTooLarge, $"The archive entry '{Sanitize(normalizedRelativePath)}' exceeds the per-entry size limit of {limits.MaxEntryBytes} bytes.");
                    }

                    if (_totalBytes + written > limits.MaxTotalBytes)
                    {
                        throw new ReleaseArtifactException(ReleaseArtifactError.ArchiveTooLarge, $"The archive exceeds the total uncompressed size limit of {limits.MaxTotalBytes} bytes.");
                    }

                    output.Write(buffer, 0, read);
                }
            }
            if (unixMode is { } mode)
                FileSystemOps.ApplyUnixFileMode(fullPath, mode);

            if (declaredLength is { } declared && written != declared)
            {
                throw new ReleaseArtifactException(ReleaseArtifactError.CorruptArchive, $"The archive entry '{Sanitize(normalizedRelativePath)}' declared {declared} bytes but contained {written} bytes.");
            }

            _totalBytes += written;
        }

        public ReleaseArchiveResult ToResult(ReleaseArchiveFormat format) => new()
        {
            Format = format,
            EntryCount = _entryCount,
            FileCount = _fileCount,
            TotalBytes = _totalBytes,
        };
    }
}
