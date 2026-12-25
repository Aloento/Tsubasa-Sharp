namespace TsubasaSharp.Rollout;

/// <summary>Policy and retention settings for <see cref="RolloutOrchestrator"/>.</summary>
public sealed record RolloutOptions
{
    /// <summary>The runtime identifier this installation expects, for example <c>linux-x64</c>.</summary>
    public required string RuntimeIdentifier { get; init; }

    /// <summary>Relative files that must exist in every release payload, for example the launcher executable.</summary>
    public required IReadOnlyList<string> RequiredPayloadFiles { get; init; }

    /// <summary>Maximum number of payload directories kept under releases/ (including active and previous). Default 3, minimum 2.</summary>
    public int MaxRetainedReleases { get; init; } = 3;

    /// <summary>Maximum number of backup directories kept under backups/ (the rollback backup is always retained). Default 2, minimum 1.</summary>
    public int MaxRetainedBackups { get; init; } = 2;

    /// <summary>Maximum accepted manifest size in bytes. Default 64 KiB.</summary>
    public int MaxManifestBytes { get; init; } = ReleaseManifestVerifier.DefaultMaxManifestBytes;

    /// <summary>Limits applied while extracting the release archive.</summary>
    public ReleaseArchiveLimits ArchiveLimits { get; init; } = new();
}

internal static class RolloutOptionsValidator
{
    public static void Validate(RolloutOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!PathRules.IsValidRuntimeIdentifier(options.RuntimeIdentifier))
        {
            throw new ArgumentException("RuntimeIdentifier must be a lowercase runtime identifier such as linux-x64.", nameof(options));
        }

        if (options.RequiredPayloadFiles is null || options.RequiredPayloadFiles.Count == 0 || options.RequiredPayloadFiles.Count > 64)
        {
            throw new ArgumentException("RequiredPayloadFiles must contain between 1 and 64 relative file paths.", nameof(options));
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in options.RequiredPayloadFiles)
        {
            if (!PathRules.TryValidateRelativeFilePath(file, out var normalized, out var error) ||
                !string.Equals(normalized, file, StringComparison.Ordinal))
            {
                throw new ArgumentException($"RequiredPayloadFiles contains an invalid relative path: {error}.", nameof(options));
            }

            if (!seen.Add(file))
            {
                throw new ArgumentException($"RequiredPayloadFiles contains '{file}' more than once.", nameof(options));
            }
        }

        if (options.MaxRetainedReleases is < 2 or > 128)
        {
            throw new ArgumentException("MaxRetainedReleases must be between 2 and 128.", nameof(options));
        }

        if (options.MaxRetainedBackups is < 1 or > 128)
        {
            throw new ArgumentException("MaxRetainedBackups must be between 1 and 128.", nameof(options));
        }

        if (options.MaxManifestBytes is < 1024 or > 1_048_576)
        {
            throw new ArgumentException("MaxManifestBytes must be between 1024 and 1,048,576.", nameof(options));
        }

        ArgumentNullException.ThrowIfNull(options.ArchiveLimits, nameof(options));
        options.ArchiveLimits.Validate();
    }
}
