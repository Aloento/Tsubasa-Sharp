using System.Collections.ObjectModel;

namespace TsubasaSharp.Update;

/// <summary>A schema-valid asset from a feed whose signature has been verified.</summary>
public sealed class VerifiedUpdateAsset
{
    internal VerifiedUpdateAsset(
        UpdatePlatform platform,
        UpdateAssetKind kind,
        string file,
        Uri downloadUri,
        string sha256,
        long sizeBytes,
        string? rid,
        IReadOnlyList<string>? abis)
    {
        Platform = platform;
        Kind = kind;
        File = file;
        DownloadUri = downloadUri;
        Sha256 = sha256;
        SizeBytes = sizeBytes;
        Rid = rid;
        Abis = abis is null ? null : new ReadOnlyCollection<string>(abis.ToArray());
    }

    public UpdatePlatform Platform { get; }
    public UpdateAssetKind Kind { get; }
    public string File { get; }
    public Uri DownloadUri { get; }
    public string Sha256 { get; }
    public long SizeBytes { get; }
    /// <summary>Non-Android runtime identifier; null for Android assets.</summary>
    public string? Rid { get; }
    /// <summary>Android ABI list in feed order; null for non-Android assets.</summary>
    public IReadOnlyList<string>? Abis { get; }
}

/// <summary>An update feed that has passed signature verification and full v1 schema validation.</summary>
public sealed class VerifiedUpdateFeed
{
    private readonly byte[] _canonicalPayload;

    internal VerifiedUpdateFeed(
        string channel,
        UpdateSemanticVersion version,
        string commit,
        DateTimeOffset publishedAt,
        DateTimeOffset generatedAt,
        UpdateSemanticVersion? minVersion,
        string? releaseNotes,
        VerifiedUpdateAsset[] assets,
        string keyId,
        Uri feedUri,
        byte[] canonicalPayload)
    {
        Channel = channel;
        Version = version;
        Commit = commit;
        PublishedAt = publishedAt;
        GeneratedAt = generatedAt;
        MinVersion = minVersion;
        ReleaseNotes = releaseNotes;
        Assets = Array.AsReadOnly(assets);
        KeyId = keyId;
        FeedUri = feedUri;
        _canonicalPayload = canonicalPayload;
    }

    public string Channel { get; }
    public UpdateSemanticVersion Version { get; }
    public string Commit { get; }
    public DateTimeOffset PublishedAt { get; }
    public DateTimeOffset GeneratedAt { get; }
    public UpdateSemanticVersion? MinVersion { get; }
    public string? ReleaseNotes { get; }
    public IReadOnlyList<VerifiedUpdateAsset> Assets { get; }
    public string KeyId { get; }
    /// <summary>The configured logical feed URI used to verify the document and resolve relative asset files; unchanged by feed redirects.</summary>
    public Uri FeedUri { get; }

    /// <summary>The exact canonical UTF-8 bytes (without signature) that were verified.</summary>
    public ReadOnlyMemory<byte> CanonicalPayload => _canonicalPayload;
}
