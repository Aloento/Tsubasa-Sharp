using System.Text;

namespace TsubasaSharp.Update;

/// <summary>Deterministic staging layout and filename sanitization. All caller-supplied URL text is reduced to a safe basename.</summary>
internal static class UpdateStagingPaths
{
    public const string StagedDirectoryName = "staged";
    public const string StateFileName = "state.json";
    public const string StateTempFileName = "state.json.tmp";
    public const string PartialSuffix = ".partial";
    private const int MaxSafeNameLength = 96;

    public static string NormalizeRoot(string updatesRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(updatesRoot);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(updatesRoot));
    }

    public static string GetStagedRoot(string updatesRoot) =>
        Path.Combine(NormalizeRoot(updatesRoot), StagedDirectoryName);

    /// <summary>
    /// Directory token for an asset: its runtime identifier for non-Android assets, or abis-&lt;abi&gt;+... in feed
    /// order for Android. Only contract-validated tokens are accepted.
    /// </summary>
    public static string GetArchitectureToken(UpdatePlatform platform, string? rid, IReadOnlyList<string>? abis)
    {
        if (platform == UpdatePlatform.Android)
        {
            if (abis is null || abis.Count == 0 || abis.Count > 8)
                throw new ArgumentException("Android assets require between 1 and 8 ABIs.", nameof(abis));
            foreach (string abi in abis)
            {
                if (!UpdateFeedValidation.IsValidAbi(abi))
                    throw new ArgumentException("The Android ABI token is invalid.", nameof(abis));
            }
            return "abis-" + string.Join('+', abis);
        }
        if (rid is null || !UpdateFeedValidation.IsValidRuntimeIdentifier(rid))
            throw new ArgumentException("A valid runtime identifier is required for this platform.", nameof(rid));
        return rid;
    }

    /// <summary>Returns the staged-relative directory chain: platform, version, kind, architecture token.</summary>
    public static string[] GetRelativeSegments(UpdatePlatform platform, UpdateSemanticVersion version, UpdateAssetKind kind, string? rid, IReadOnlyList<string>? abis) =>
    [
        UpdatePlatforms.ToFeedValue(platform),
        version.ToString(),
        UpdatePlatforms.ToFeedValue(kind),
        GetArchitectureToken(platform, rid, abis),
    ];

    /// <summary>Returns the unique directory that contains the asset file and state.json for a feed asset.</summary>
    public static string GetEntryDirectory(string updatesRoot, UpdatePlatform platform, UpdateSemanticVersion version, UpdateAssetKind kind, string? rid, IReadOnlyList<string>? abis)
    {
        string root = GetStagedRoot(updatesRoot);
        string path = root;
        foreach (string segment in GetRelativeSegments(platform, version, kind, rid, abis))
            path = Path.Combine(path, segment);
        if (!IsPathUnderRoot(root, path))
            throw new InvalidOperationException("The staged update path escapes the updates root.");
        return path;
    }

    /// <summary>
    /// Derives a safe basename from the download URL path. The result is ASCII letters, digits, '.', '-' and '_',
    /// has no leading/trailing dot or space, is not a Windows device name, and cannot collide with state files or
    /// partial/temp suffixes. It never contains a directory separator, so URL path text cannot cause traversal.
    /// </summary>
    public static string GetSafeAssetFileName(Uri downloadUri)
    {
        ArgumentNullException.ThrowIfNull(downloadUri);
        string path = downloadUri.IsAbsoluteUri ? downloadUri.AbsolutePath : downloadUri.OriginalString;
        int slash = path.LastIndexOf('/');
        string segment = slash >= 0 ? path[(slash + 1)..] : path;
        string decoded;
        try
        {
            decoded = Uri.UnescapeDataString(segment);
        }
        catch (UriFormatException)
        {
            decoded = segment;
        }

        var builder = new StringBuilder(decoded.Length);
        foreach (char c in decoded)
        {
            bool safe = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c is '.' or '-' or '_';
            builder.Append(safe ? c : '_');
        }
        string name = builder.ToString().Trim('.', ' ');
        if (name.Length == 0) name = "asset.bin";

        if (name.Length > MaxSafeNameLength)
        {
            string extension = Path.GetExtension(name);
            name = extension.Length is > 1 and < 16
                ? name[..(MaxSafeNameLength - extension.Length)] + extension
                : name[..MaxSafeNameLength];
            name = name.TrimEnd('.', ' ');
            if (name.Length == 0) name = "asset.bin";
        }

        string baseName = name.Split('.', 2)[0];
        if (baseName.Length == 0 || UpdateFeedValidation.IsReservedWindowsDeviceName(baseName)) name = "asset-" + name;
        if (name.Equals(StateFileName, StringComparison.OrdinalIgnoreCase) ||
            name.Equals(StateTempFileName, StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".partial", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
        {
            name = "asset-" + name;
        }
        return IsSafePlainFileName(name) ? name : "asset.bin";
    }

    /// <summary>True when the value is a single safe filename generated/validated by this library (no path separators or device names).</summary>
    public static bool IsSafePlainFileName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 128 || name is "." or "..") return false;
        if (name[0] == '.' || name[^1] == '.' || name[^1] == ' ') return false;
        foreach (char c in name)
        {
            bool safe = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c is '.' or '-' or '_';
            if (!safe) return false;
        }
        string baseName = name.Split('.', 2)[0];
        return baseName.Length != 0 && !UpdateFeedValidation.IsReservedWindowsDeviceName(baseName);
    }

    public static bool IsPathUnderRoot(string root, string path)
    {
        string relative = Path.GetRelativePath(root, path);
        if (relative == ".." || Path.IsPathRooted(relative)) return false;
        return !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
               !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }

    public static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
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
