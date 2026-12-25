namespace TsubasaSharp.Rollout;

public enum ReleaseManifestError
{
    Malformed,
    TooLarge,
    MissingProperty,
    UnknownProperty,
    DuplicateProperty,
    UnsupportedSchema,
    UnsupportedAlgorithm,
    UnknownKey,
    InvalidSignature,
    InvalidField,
}

/// <summary>Raised when a release manifest is malformed, not correctly signed or contains invalid fields.</summary>
public sealed class ReleaseManifestException : Exception
{
    public ReleaseManifestException(ReleaseManifestError error, string message)
        : base(message)
    {
        Error = error;
    }

    public ReleaseManifestException(ReleaseManifestError error, string message, Exception innerException)
        : base(message, innerException)
    {
        Error = error;
    }

    public ReleaseManifestError Error { get; }
}

/// <summary>The signed content of a release manifest, without the signature envelope.</summary>
public sealed record ReleaseManifest
{
    public required SemanticVersion Version { get; init; }

    /// <summary>The .NET runtime identifier this release is built for, for example <c>linux-x64</c>.</summary>
    public required string RuntimeIdentifier { get; init; }

    /// <summary>Relative, forward-slash path of the archive below the offline artifact directory.</summary>
    public required string ArtifactPath { get; init; }

    /// <summary>Lowercase hexadecimal SHA-256 of the artifact archive.</summary>
    public required string Sha256 { get; init; }

    /// <summary>Optional minimum installed version from which this release may be applied.</summary>
    public SemanticVersion? MinVersion { get; init; }

    /// <summary>Optional operator-facing, non-secret release notes.</summary>
    public string? ReleaseNotes { get; init; }

    /// <summary>Publication time. Must be in UTC.</summary>
    public required DateTimeOffset PublishedAt { get; init; }
}

/// <summary>A manifest whose signature was verified against a trusted key. Instances are produced by <see cref="ReleaseManifestVerifier"/>.</summary>
public sealed record VerifiedReleaseManifest
{
    public required ReleaseManifest Manifest { get; init; }

    public required string KeyId { get; init; }

    public string Algorithm => ReleaseManifestVerifier.SignatureAlgorithm;

    /// <summary>The canonical UTF-8 bytes (signature field excluded) that the signature covers.</summary>
    public required ReadOnlyMemory<byte> CanonicalPayload { get; init; }
}

internal static class ReleaseManifestValidator
{
    public const int MaxReleaseNotesLength = 16_384;
    public const int MaxVersionTextLength = 64;
    public const int MaxArtifactPathLength = 256;

    private static readonly string[] SupportedArchiveSuffixes = [".tar.gz", ".tgz", ".zip"];

    public static void Validate(ReleaseManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (manifest.Version.ToString().Length > MaxVersionTextLength)
        {
            throw Invalid("version", "the version text exceeds 64 characters");
        }

        if (!PathRules.IsValidRuntimeIdentifier(manifest.RuntimeIdentifier))
        {
            throw Invalid("runtimeIdentifier", "expected lowercase letters and digits separated by single '-' or '.' characters (at most 64 characters)");
        }

        if (!PathRules.TryValidateRelativeFilePath(manifest.ArtifactPath, out var normalized, out var pathError) ||
            !string.Equals(normalized, manifest.ArtifactPath, StringComparison.Ordinal))
        {
            throw Invalid("artifact", string.IsNullOrEmpty(pathError) ? "the path is not canonical" : pathError);
        }

        if (manifest.ArtifactPath.Length > MaxArtifactPathLength)
        {
            throw Invalid("artifact", "the artifact path exceeds 256 characters");
        }

        if (!SupportedArchiveSuffixes.Any(suffix => manifest.ArtifactPath.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)))
        {
            throw Invalid("artifact", "the artifact must be a .tar.gz, .tgz or .zip archive");
        }

        if (!PathRules.IsLowerHexSha256(manifest.Sha256))
        {
            throw Invalid("sha256", "expected exactly 64 lowercase hexadecimal characters");
        }

        if (manifest.MinVersion is { } minVersion)
        {
            if (minVersion.ToString().Length > MaxVersionTextLength)
            {
                throw Invalid("minVersion", "the version text exceeds 64 characters");
            }

            if (minVersion.CompareTo(manifest.Version) > 0)
            {
                throw Invalid("minVersion", "minVersion must not be greater than version");
            }
        }

        if (manifest.ReleaseNotes is not null)
        {
            ValidateReleaseNotes(manifest.ReleaseNotes);
        }

        if (manifest.PublishedAt == default || manifest.PublishedAt.Offset != TimeSpan.Zero)
        {
            throw Invalid("publishedAt", "expected a non-default UTC timestamp");
        }
    }

    public static bool TryValidateReleaseNotes(string notes, out string error)
    {
        error = string.Empty;
        if (notes.Length > MaxReleaseNotesLength)
        {
            error = "release notes exceed 16384 characters";
            return false;
        }

        foreach (var c in notes)
        {
            if ((c < 0x20 && c is not ('\n' or '\r' or '\t')) || c == 0x7F)
            {
                error = "release notes contain a control character";
                return false;
            }
        }

        return true;
    }

    private static void ValidateReleaseNotes(string notes)
    {
        if (!TryValidateReleaseNotes(notes, out var error))
        {
            throw Invalid("releaseNotes", error);
        }
    }

    private static ReleaseManifestException Invalid(string field, string message) =>
        new(ReleaseManifestError.InvalidField, $"The manifest field '{field}' is invalid: {message}.");
}
