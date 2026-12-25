namespace TsubasaSharp.Update;

/// <summary>Contract and client safety bounds for update feeds and staged assets.</summary>
public static class UpdateLimits
{
    public const string FeedSchema = "tsubasa.update-feed";
    public const int FeedSchemaVersion = 1;
    public const string SignatureAlgorithm = "ecdsa-p256-sha256";
    public const string StateSchema = "tsubasa.update-state";
    public const int StateSchemaVersion = 1;

    /// <summary>Maximum encoded size of a signed feed document (256 KiB, matching scripts/release/update_feed.py).</summary>
    public const int MaxFeedBytes = 256 * 1024;

    public const int MaxFeedAssets = 128;
    public const int MaxReleaseNotes = 16_384;
    public const int MaxRelativePathLength = 256;
    public const int MaxVersionLength = 64;

    /// <summary>Contract ceiling for an asset size (2^53 - 1), matching the Python release schema.</summary>
    public const long MaxContractAssetSize = 9_007_199_254_740_991;

    /// <summary>
    /// Client-side absolute ceiling for a single downloaded asset (512 MiB). The Python schema allows larger
    /// values; the client verifier refuses them before a download or staging attempt can begin.
    /// </summary>
    public const long MaxAssetBytes = 512L * 1024 * 1024;

    /// <summary>Maximum local state file bytes read while listing staged updates.</summary>
    internal const int MaxStateBytes = 32 * 1024;
}
