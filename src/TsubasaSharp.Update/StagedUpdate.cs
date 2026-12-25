using System.Collections.ObjectModel;

namespace TsubasaSharp.Update;

/// <summary>Lifecycle state persisted in a staging state file. Only fully downloaded, hash-verified assets are listed.</summary>
public enum UpdateStageState
{
    Staged,
}

/// <summary>Internal representation of the non-secret state.json payload.</summary>
internal sealed record StagedUpdateRecord(
    UpdatePlatform Platform,
    UpdateAssetKind Kind,
    UpdateSemanticVersion Version,
    string? Rid,
    IReadOnlyList<string>? Abis,
    Uri DownloadUri,
    string Sha256,
    long SizeBytes,
    DateTimeOffset StagedAt,
    UpdateStageState State,
    string AssetFile);

/// <summary>
/// A completed, hash-verified update asset in the staging directory. Creating/reading this object does not execute
/// or install anything.
/// </summary>
public sealed class StagedUpdate
{
    private readonly string[]? _abis;

    internal StagedUpdate(StagedUpdateRecord record, string assetPath, string statePath)
    {
        Platform = record.Platform;
        Kind = record.Kind;
        Version = record.Version;
        Rid = record.Rid;
        _abis = record.Abis?.ToArray();
        Abis = _abis is null ? null : new ReadOnlyCollection<string>(_abis);
        DownloadUri = record.DownloadUri;
        Sha256 = record.Sha256;
        SizeBytes = record.SizeBytes;
        StagedAt = record.StagedAt;
        State = record.State;
        AssetPath = assetPath;
        StatePath = statePath;
    }

    public UpdatePlatform Platform { get; }
    public UpdateAssetKind Kind { get; }
    public UpdateSemanticVersion Version { get; }
    public string? Rid { get; }
    public IReadOnlyList<string>? Abis { get; }
    public Uri DownloadUri { get; }
    public string Sha256 { get; }
    public long SizeBytes { get; }
    public DateTimeOffset StagedAt { get; }
    public UpdateStageState State { get; }
    /// <summary>Absolute path to the verified asset file under the private staging directory.</summary>
    public string AssetPath { get; }
    /// <summary>Absolute path to the non-secret state.json that describes the asset.</summary>
    public string StatePath { get; }

    /// <summary>Returns an immutable, safe descriptor for handing this staged asset to an installer implementation.</summary>
    public UpdateInstallDescriptor CreateInstallDescriptor() => new(this);
}

/// <summary>A safe, inert description of a staged update. It is data only and never launches anything.</summary>
public sealed class UpdateInstallDescriptor
{
    private readonly string[]? _abis;

    internal UpdateInstallDescriptor(StagedUpdate update)
    {
        Platform = update.Platform;
        Kind = update.Kind;
        Version = update.Version;
        Rid = update.Rid;
        _abis = update.Abis?.ToArray();
        Abis = _abis is null ? null : new ReadOnlyCollection<string>(_abis);
        DownloadUri = update.DownloadUri;
        Sha256 = update.Sha256;
        SizeBytes = update.SizeBytes;
        StagedAt = update.StagedAt;
        AssetPath = update.AssetPath;
    }

    public UpdatePlatform Platform { get; }
    public UpdateAssetKind Kind { get; }
    public UpdateSemanticVersion Version { get; }
    public string? Rid { get; }
    public IReadOnlyList<string>? Abis { get; }
    public Uri DownloadUri { get; }
    public string Sha256 { get; }
    public long SizeBytes { get; }
    public DateTimeOffset StagedAt { get; }
    /// <summary>Absolute path to the already-verified staged asset. Callers must re-check it is under their trusted updates root.</summary>
    public string AssetPath { get; }
}
