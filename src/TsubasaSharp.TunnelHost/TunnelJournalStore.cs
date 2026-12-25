using System.Net;
using System.Security;
using System.Text.Json;

namespace TsubasaSharp.TunnelHost;

/// <summary>The durable pre-mutation recovery record for one TUN session.</summary>
public sealed record TunnelJournal
{
    public const string SchemaName = "tsubasa.tunnel-host.journal";
    public const int CurrentVersion = 2;
    /// <summary>Version 1 journals remain readable and migrate in memory to IPv6-disabled requests.</summary>
    public const int MinimumSupportedVersion = 1;

    public required DateTimeOffset CreatedAtUtc { get; init; }
    public required TunnelPlatformSnapshot PlatformSnapshot { get; init; }
    public required TunnelPlatformRequest Request { get; init; }
}

/// <summary>Exclusive lock held while a host owns (or recovers) a journal path.</summary>
public sealed class TunnelJournalLock : IDisposable
{
    private FileStream? _stream;

    internal TunnelJournalLock(FileStream stream) => _stream = stream;

    public void Dispose() => Interlocked.Exchange(ref _stream, null)?.Dispose();
}

/// <summary>
/// Atomic single-session journal store. Writes go to a unique temp file, are flushed to disk and
/// moved over the journal; reads validate schema, duplicate JSON properties, platform ids and all
/// request invariants before returning data. It never contains relay keys, rule text or packets.
/// </summary>
public sealed class TunnelJournalStore
{
    private const int MaxJournalBytes = 1024 * 1024;
    /// <summary>Set by an elevated desktop launch to the invoking user's TsubasaSharp data directory.</summary>
    public const string DataDirectoryEnvironmentVariable = "TSUBASA_ELEVATION_DATA_DIR";

    public TunnelJournalStore(string? journalPath = null)
    {
        FilePath = TunnelHostValidation.ResolveJournalPath(journalPath);
        DirectoryPath = Path.GetDirectoryName(FilePath) ?? throw new ArgumentException("JournalPath must include a directory.", nameof(journalPath));
        LockPath = FilePath + ".lock";
    }

    public string FilePath { get; }
    public string DirectoryPath { get; }
    public string LockPath { get; }
    public bool Exists => File.Exists(FilePath);

    public static string GetDefaultPath()
    {
        // The desktop app forwards its user-scoped data directory to an elevated child (and that child
        // re-exports the same variable for the tunnel CLI). Keep the recovery journal with the other
        // user data instead of in root's or a separate administrator profile's local application data.
        string? elevatedDataDirectory = Environment.GetEnvironmentVariable(DataDirectoryEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(elevatedDataDirectory) &&
            Path.IsPathFullyQualified(elevatedDataDirectory))
        {
            try { return Path.Combine(Path.GetFullPath(elevatedDataDirectory), "tunnel-host.journal.json"); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
        }

        string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(root))
            root = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(root))
            root = Path.GetTempPath();
        return Path.Combine(root, "TsubasaSharp", "tunnel-host.journal.json");
    }

    /// <summary>Acquires an exclusive non-blocking lock for this journal path.</summary>
    /// <exception cref="TunnelHostException">Another live owner holds the lock.</exception>
    public TunnelJournalLock AcquireLock()
    {
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            var stream = new FileStream(
                LockPath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 1,
                FileOptions.None);
            return new TunnelJournalLock(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            throw new TunnelHostException(
                TunnelHostErrorCode.JournalLocked,
                "The tunnel recovery journal is locked by another live host or cannot be locked: " + FilePath,
                ex);
        }
    }

    /// <summary>Reads and validates the journal. Returns null when no journal exists.</summary>
    /// <exception cref="TunnelHostException">The journal is corrupt or unreadable.</exception>
    public TunnelJournal? Read()
    {
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(FilePath);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            throw Unavailable("The tunnel recovery journal could not be read: " + FilePath, ex);
        }

        if (bytes.Length > MaxJournalBytes)
            throw Corrupt("the journal exceeds the maximum supported size.");
        ReadOnlyMemory<byte> memory = bytes;
        if (memory.Length >= 3 && memory.Span[0] == 0xEF && memory.Span[1] == 0xBB && memory.Span[2] == 0xBF)
            memory = memory[3..];
        if (memory.Length == 0)
            throw Corrupt("the journal is empty.");

        try
        {
            using JsonDocument document = JsonDocument.Parse(memory, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 64,
            });
            RejectDuplicateProperties(document.RootElement);
            TunnelJournalDocument? raw = document.RootElement.Deserialize(TunnelHostJsonContext.Default.TunnelJournalDocument);
            if (raw is null)
                throw Corrupt("the journal document is empty.");
            return Materialize(raw);
        }
        catch (JsonException ex)
        {
            throw Corrupt("the journal JSON is invalid.", ex);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException or NotSupportedException)
        {
            throw Corrupt("the journal is invalid: " + ex.Message, ex);
        }
    }

    /// <summary>Atomically writes and flushes the journal to disk.</summary>
    /// <exception cref="TunnelHostException">The journal could not be written.</exception>
    public void Write(TunnelJournal journal)
    {
        ArgumentNullException.ThrowIfNull(journal);
        TunnelJournalDocument document = ToDocument(journal);
        ValidateDocument(document);

        string? temporaryPath = null;
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            temporaryPath = Path.Combine(DirectoryPath, "." + Path.GetFileName(FilePath) + "." + Guid.NewGuid().ToString("N") + ".tmp");
            using (var stream = new FileStream(
                       temporaryPath,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       bufferSize: 4096,
                       FileOptions.WriteThrough))
            {
                JsonSerializer.Serialize(stream, document, TunnelHostJsonContext.Default.TunnelJournalDocument);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporaryPath, FilePath, overwrite: true);
            temporaryPath = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or JsonException or NotSupportedException)
        {
            throw Unavailable("The tunnel recovery journal could not be written: " + FilePath, ex);
        }
        finally
        {
            if (temporaryPath is not null)
                TryDeleteFile(temporaryPath);
        }
    }

    /// <summary>Deletes the journal if present.</summary>
    public void Delete()
    {
        try
        {
            File.Delete(FilePath);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            throw Unavailable("The tunnel recovery journal could not be removed: " + FilePath, ex);
        }
    }

    internal static TunnelPlatformRequest ParseRequest(TunnelPlatformRequestDocument document)
    {
        if (document is null)
            throw new ArgumentException("The journal request is missing.", nameof(document));
        IPAddress[] dns = ParseAddressArray(document.DnsServers, "dnsServers");
        IPAddress[] bypass = ParseAddressArray(document.BypassAddresses, "bypassAddresses");
        if (!IPAddress.TryParse(document.TunnelAddress, out IPAddress? tunnel) || tunnel.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            throw new ArgumentException("The journal tunnel address is invalid.", nameof(document));
        IPAddress? ipv6Tunnel = null;
        if (document.EnableIpv6)
        {
            if (string.IsNullOrEmpty(document.Ipv6TunnelAddress)
                || !IPAddress.TryParse(document.Ipv6TunnelAddress, out ipv6Tunnel)
                || ipv6Tunnel.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
                throw new ArgumentException("The journal IPv6 tunnel address is invalid.", nameof(document));
        }
        else if (document.Ipv6TunnelAddress is not null || document.Ipv6PrefixLength != 0)
        {
            throw new ArgumentException("The journal contains IPv6 tunnel fields while enableIpv6 is false.", nameof(document));
        }
        var request = new TunnelPlatformRequest
        {
            InterfaceName = document.InterfaceName,
            TunnelAddress = tunnel,
            PrefixLength = document.PrefixLength,
            EnableIpv6 = document.EnableIpv6,
            Ipv6TunnelAddress = ipv6Tunnel,
            Ipv6PrefixLength = document.Ipv6PrefixLength,
            Mtu = document.Mtu,
            DnsServers = dns,
            BypassAddresses = bypass,
            LinuxDnsBackend = document.LinuxDnsBackend,
        };
        TunnelHostValidation.ValidatePlatformRequest(request);
        return request;
    }

    private static TunnelJournal Materialize(TunnelJournalDocument raw)
    {
        if (!string.Equals(raw.Schema, TunnelJournal.SchemaName, StringComparison.Ordinal))
            throw Corrupt("unsupported schema.");
        if (raw.Version is < TunnelJournal.MinimumSupportedVersion or > TunnelJournal.CurrentVersion)
            throw Corrupt($"unsupported journal version {raw.Version}; expected {TunnelJournal.MinimumSupportedVersion}..{TunnelJournal.CurrentVersion}.");
        if (raw.PlatformSnapshot is null || raw.Request is null)
            throw Corrupt("platformSnapshot or request is missing.");
        if (raw.Version == 1 && (raw.Request.EnableIpv6 || raw.Request.Ipv6TunnelAddress is not null || raw.Request.Ipv6PrefixLength != 0))
            throw Corrupt("journal version 1 must not contain IPv6 tunnel fields.");
        TunnelPlatformSnapshotDocument snapshotDoc = raw.PlatformSnapshot;
        if (string.IsNullOrWhiteSpace(snapshotDoc.PlatformId) || snapshotDoc.PlatformId.Length > 128 || snapshotDoc.PlatformId.Any(char.IsControl))
            throw Corrupt("platformSnapshot.platformId is invalid.");
        if (string.IsNullOrWhiteSpace(snapshotDoc.InterfaceName))
            throw Corrupt("platformSnapshot.interfaceName is missing.");
        if (snapshotDoc.OriginalState.ValueKind != JsonValueKind.Object)
            throw Corrupt("platformSnapshot.originalState must be a JSON object.");
        TunnelPlatformRequest request = ParseRequest(raw.Request);
        if (!string.Equals(snapshotDoc.InterfaceName, request.InterfaceName, StringComparison.Ordinal))
            throw Corrupt("platformSnapshot.interfaceName does not match request.interfaceName.");
        return new TunnelJournal
        {
            CreatedAtUtc = raw.CreatedAtUtc,
            Request = request,
            PlatformSnapshot = new TunnelPlatformSnapshot
            {
                PlatformId = snapshotDoc.PlatformId,
                InterfaceName = snapshotDoc.InterfaceName,
                OriginalState = snapshotDoc.OriginalState.Clone(),
            },
        };
    }

    private static TunnelJournalDocument ToDocument(TunnelJournal journal)
    {
        TunnelPlatformRequest request = journal.Request ?? throw new ArgumentException("The journal request is required.", nameof(journal));
        TunnelPlatformSnapshot snapshot = journal.PlatformSnapshot ?? throw new ArgumentException("The journal snapshot is required.", nameof(journal));
        ArgumentNullException.ThrowIfNull(request.DnsServers);
        ArgumentNullException.ThrowIfNull(request.BypassAddresses);
        return new TunnelJournalDocument
        {
            Schema = TunnelJournal.SchemaName,
            Version = TunnelJournal.CurrentVersion,
            CreatedAtUtc = journal.CreatedAtUtc,
            PlatformSnapshot = new TunnelPlatformSnapshotDocument
            {
                PlatformId = snapshot.PlatformId,
                InterfaceName = snapshot.InterfaceName,
                OriginalState = snapshot.OriginalState,
            },
            Request = new TunnelPlatformRequestDocument
            {
                InterfaceName = request.InterfaceName,
                TunnelAddress = request.TunnelAddress.ToString(),
                PrefixLength = request.PrefixLength,
                EnableIpv6 = request.EnableIpv6,
                Ipv6TunnelAddress = request.EnableIpv6 ? request.Ipv6TunnelAddress?.ToString() : null,
                Ipv6PrefixLength = request.EnableIpv6 ? request.Ipv6PrefixLength : 0,
                Mtu = request.Mtu,
                DnsServers = request.DnsServers.Select(static a => a.ToString()).ToArray(),
                BypassAddresses = request.BypassAddresses.Select(static a => a.ToString()).ToArray(),
                LinuxDnsBackend = request.LinuxDnsBackend,
            },
        };
    }

    private static void ValidateDocument(TunnelJournalDocument document)
    {
        TunnelPlatformRequest request = ParseRequest(document.Request);
        if (document.PlatformSnapshot is null || string.IsNullOrWhiteSpace(document.PlatformSnapshot.PlatformId) || document.PlatformSnapshot.OriginalState.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("The journal platform snapshot is invalid.", nameof(document));
        if (!string.Equals(document.PlatformSnapshot.InterfaceName, request.InterfaceName, StringComparison.Ordinal))
            throw new ArgumentException("The journal platform interface does not match the request interface.", nameof(document));
    }

    private static IPAddress[] ParseAddressArray(string[]? values, string name)
    {
        if (values is null)
            throw new ArgumentException($"{name} is missing.", nameof(values));
        var result = new IPAddress[values.Length];
        for (int i = 0; i < values.Length; i++)
        {
            if (!IPAddress.TryParse(values[i], out IPAddress? address))
                throw new ArgumentException($"{name} contains an invalid IP address.", nameof(values));
            result[i] = address;
        }
        return result;
    }

    private static void RejectDuplicateProperties(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    if (!names.Add(property.Name))
                        throw Corrupt("a JSON property is defined more than once in the same object.");
                    RejectDuplicateProperties(property.Value);
                }
                break;
            case JsonValueKind.Array:
                foreach (JsonElement item in element.EnumerateArray())
                    RejectDuplicateProperties(item);
                break;
        }
    }

    private static TunnelHostException Unavailable(string message, Exception inner) =>
        new(TunnelHostErrorCode.JournalUnavailable, message, inner);

    private static TunnelHostException Corrupt(string detail, Exception? inner = null) =>
        new(TunnelHostErrorCode.JournalCorrupt, "The tunnel recovery journal is corrupt: " + detail, inner);

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
        }
    }
}
