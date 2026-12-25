using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TsubasaSharp.Rules;

/// <summary>
/// Immutable set of verified datasets loaded from a rule-data bundle manifest. Dataset order is the manifest
/// order; all lists are read-only and the underlying datasets validate their own canonical content hash.
/// </summary>
public sealed class RuleDataBundle
{
    private readonly IReadOnlyList<GeoIpDataset> _geoIpDatasets;
    private readonly IReadOnlyList<GeoSiteDataset> _geoSiteDatasets;
    private readonly IReadOnlyList<RuleSetDataset> _ruleSets;

    internal RuleDataBundle(
        GeoIpDataset[] geoIpDatasets,
        GeoSiteDataset[] geoSiteDatasets,
        RuleSetDataset[] ruleSets,
        string manifestPath,
        string manifestSha256)
    {
        _geoIpDatasets = Array.AsReadOnly(geoIpDatasets);
        _geoSiteDatasets = Array.AsReadOnly(geoSiteDatasets);
        _ruleSets = Array.AsReadOnly(ruleSets);
        ManifestPath = manifestPath;
        ManifestSha256 = manifestSha256;
    }

    /// <summary>Full path of the manifest the bundle was loaded from.</summary>
    public string ManifestPath { get; }

    /// <summary>Lower-case hex SHA-256 of the exact manifest bytes that were parsed.</summary>
    public string ManifestSha256 { get; }

    public IReadOnlyList<GeoIpDataset> GeoIpDatasets => _geoIpDatasets;

    public IReadOnlyList<GeoSiteDataset> GeoSiteDatasets => _geoSiteDatasets;

    public IReadOnlyList<RuleSetDataset> RuleSets => _ruleSets;

    /// <summary>Builds engine options containing only this bundle's datasets (the synthetic built-ins are not added).</summary>
    public RuleEngineOptions ToRuleEngineOptions() => new()
    {
        GeoIpDatasets = _geoIpDatasets,
        GeoSiteDatasets = _geoSiteDatasets,
        RuleSets = _ruleSets,
    };

    /// <summary>
    /// Builds engine options that append this bundle's datasets after the datasets of <paramref name="baseline"/>.
    /// Pass <see cref="RuleEngineOptions.Default"/> to keep the synthetic built-ins. Dataset names must stay unique.
    /// </summary>
    public RuleEngineOptions ToRuleEngineOptions(RuleEngineOptions baseline)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        return baseline with
        {
            GeoIpDatasets = Merge(baseline.GeoIpDatasets, _geoIpDatasets),
            GeoSiteDatasets = Merge(baseline.GeoSiteDatasets, _geoSiteDatasets),
            RuleSets = Merge(baseline.RuleSets, _ruleSets),
        };
    }

    private static IReadOnlyList<T> Merge<T>(IReadOnlyList<T> baseline, IReadOnlyList<T> bundled)
    {
        var merged = new List<T>(baseline.Count + bundled.Count);
        for (int i = 0; i < baseline.Count; i++)
        {
            merged.Add(baseline[i]);
        }

        for (int i = 0; i < bundled.Count; i++)
        {
            merged.Add(bundled[i]);
        }

        return merged.AsReadOnly();
    }
}

/// <summary>
/// Loads a local rule-data bundle produced by scripts/data/fetch_rule_data.py. Loading verifies, in order,
/// every reference stays inside the bundle directory, every license and data file matches its recorded
/// SHA-256, every row parses as a valid Rules entry, the row count matches entryCount, and each constructed
/// dataset's canonical content hash matches datasetSha256. Nothing is downloaded and no URL is fetched.
/// All failures are reported as <see cref="RuleDatasetException"/>.
/// </summary>
public static class RuleDataLoader
{
    public const int SupportedManifestFormatVersion = 1;

    private const int MaxManifestBytes = 1024 * 1024;
    private const long MaxDataFileBytes = 32L * 1024 * 1024;
    private const int MaxEntriesPerDataset = 2_000_000;
    private const int MaxPathLength = 256;

    /// <summary>Loads and verifies the bundle described by <paramref name="manifestPath"/>.</summary>
    public static RuleDataBundle LoadBundle(string manifestPath)
    {
        if (string.IsNullOrWhiteSpace(manifestPath))
        {
            throw new RuleDatasetException("Manifest path is empty.");
        }

        string fullManifestPath;
        byte[] manifestBytes;
        try
        {
            fullManifestPath = Path.GetFullPath(manifestPath);
            var info = new FileInfo(fullManifestPath);
            if (!info.Exists)
            {
                throw new RuleDatasetException("Rule-data manifest was not found: " + fullManifestPath);
            }

            if (info.Length > MaxManifestBytes)
            {
                throw new RuleDatasetException("Rule-data manifest is larger than " + MaxManifestBytes + " bytes.");
            }

            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new RuleDatasetException("Rule-data manifest must be a regular file, not a symbolic link.");
            }

            manifestBytes = File.ReadAllBytes(fullManifestPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new RuleDatasetException("Failed to read rule-data manifest '" + manifestPath + "'.", ex);
        }

        string manifestSha256 = Convert.ToHexStringLower(SHA256.HashData(manifestBytes));
        string? bundleRoot = Path.GetDirectoryName(fullManifestPath);
        if (string.IsNullOrEmpty(bundleRoot))
        {
            throw new RuleDatasetException("Rule-data manifest has no containing directory.");
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(manifestBytes, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 16,
            });
            return LoadDocument(document.RootElement, bundleRoot, fullManifestPath, manifestSha256);
        }
        catch (JsonException ex)
        {
            throw new RuleDatasetException("Rule-data manifest is not valid JSON: " + ex.Message, ex);
        }
    }

    private static RuleDataBundle LoadDocument(JsonElement root, string bundleRoot, string manifestPath, string manifestSha256)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new RuleDatasetException("Rule-data manifest root must be a JSON object.");
        }

        if (!root.TryGetProperty("formatVersion", out JsonElement versionElement) ||
            versionElement.ValueKind != JsonValueKind.Number ||
            !versionElement.TryGetInt32(out int formatVersion) ||
            formatVersion != SupportedManifestFormatVersion)
        {
            throw new RuleDatasetException("Unsupported rule-data manifest formatVersion (expected " + SupportedManifestFormatVersion + ").");
        }

        if (!root.TryGetProperty("datasets", out JsonElement datasetsElement) || datasetsElement.ValueKind != JsonValueKind.Array)
        {
            throw new RuleDatasetException("Rule-data manifest must contain a 'datasets' array.");
        }

        var geoIp = new List<GeoIpDataset>();
        var geoSite = new List<GeoSiteDataset>();
        var ruleSets = new List<RuleSetDataset>();
        var geoIpNames = new HashSet<string>(StringComparer.Ordinal);
        var geoSiteNames = new HashSet<string>(StringComparer.Ordinal);
        var ruleSetNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int index = 0;
        foreach (JsonElement dataset in datasetsElement.EnumerateArray())
        {
            if (dataset.ValueKind != JsonValueKind.Object)
            {
                throw new RuleDatasetException("Rule-data manifest dataset #" + index + " must be an object.");
            }

            string kind = GetString(dataset, "kind", 32, index);
            string name = GetString(dataset, "name", 64, index);
            string version = GetString(dataset, "version", 64, index);
            string license = GetString(dataset, "license", 64, index);
            string manifestSource = GetString(dataset, "source", 512, index);
            _ = manifestSource; // validated for manifest completeness; DatasetMetadata uses the pinned artifact URL below
            string sourceUrl = GetString(dataset, "sourceUrl", 512, index);
            _ = GetString(dataset, "sourceRef", 128, index);
            _ = GetString(dataset, "sourceDate", 64, index);
            _ = GetString(dataset, "sourceFile", 256, index);
            _ = GetHash(dataset, "sourceSha256", index);
            string fileFormat = GetString(dataset, "fileFormat", 32, index);
            string file = GetString(dataset, "file", MaxPathLength, index);
            string expectedFileSha256 = GetHash(dataset, "fileSha256", index);
            string datasetSha256 = GetHash(dataset, "datasetSha256", index);
            string licenseFile = GetString(dataset, "licenseFile", MaxPathLength, index);
            string expectedLicenseSha256 = GetHash(dataset, "licenseFileSha256", index);
            int entryCount = GetCount(dataset, "entryCount", index);

            byte[] licenseBytes = ReadContainedFile(bundleRoot, licenseFile, MaxDataFileBytes, "license file");
            string actualLicenseSha256 = Convert.ToHexStringLower(SHA256.HashData(licenseBytes));
            if (!string.Equals(actualLicenseSha256, expectedLicenseSha256, StringComparison.Ordinal))
            {
                throw new RuleDatasetException("License file '" + licenseFile + "' failed SHA-256 verification.");
            }

            byte[] fileBytes = ReadContainedFile(bundleRoot, file, MaxDataFileBytes, "data file");
            string actualFileSha256 = Convert.ToHexStringLower(SHA256.HashData(fileBytes));
            if (!string.Equals(actualFileSha256, expectedFileSha256, StringComparison.Ordinal))
            {
                throw new RuleDatasetException("Data file '" + file + "' failed SHA-256 verification.");
            }

            string text = DecodeUtf8(fileBytes, file);
            var metadata = new DatasetMetadata(name, version, sourceUrl, datasetSha256, license);
            switch (kind)
            {
                case "geosite":
                {
                    RequireFormat(fileFormat, "geosite-v1", file, index);
                    if (!geoSiteNames.Add(name))
                    {
                        throw new RuleDatasetException("Duplicate GEOSITE dataset name '" + name + "'.");
                    }

                    List<GeoSiteEntry> entries = ParseGeoSite(text, name, file, entryCount);
                    var parsed = new GeoSiteDataset(metadata, entries);
                    VerifyOptionalSiteCount(dataset, parsed, index);
                    geoSite.Add(parsed);
                    break;
                }
                case "geoip":
                {
                    RequireFormat(fileFormat, "geoip-v1", file, index);
                    if (!geoIpNames.Add(name))
                    {
                        throw new RuleDatasetException("Duplicate GEOIP dataset name '" + name + "'.");
                    }

                    List<GeoIpEntry> entries = ParseGeoIp(text, name, file, entryCount);
                    geoIp.Add(new GeoIpDataset(metadata, entries));
                    break;
                }
                case "ruleset":
                {
                    RequireFormat(fileFormat, "ruleset-v1", file, index);
                    if (!ruleSetNames.Add(name))
                    {
                        throw new RuleDatasetException("Duplicate RULE-SET dataset name '" + name + "'.");
                    }

                    List<RuleSetEntry> entries = ParseRuleSet(text, name, file, entryCount);
                    ruleSets.Add(new RuleSetDataset(metadata, entries));
                    break;
                }
                default:
                    throw new RuleDatasetException("Dataset '" + name + "' has unsupported kind '" + kind + "'.");
            }

            index++;
        }

        if (index == 0)
        {
            throw new RuleDatasetException("Rule-data manifest contains no datasets.");
        }

        return new RuleDataBundle([.. geoIp], [.. geoSite], [.. ruleSets], manifestPath, manifestSha256);
    }

    private static void RequireFormat(string actual, string expected, string file, int index)
    {
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
        {
            throw new RuleDatasetException("Dataset #" + index + " file '" + file + "' declares format '" + actual + "' but kind requires '" + expected + "'.");
        }
    }

    private static void VerifyOptionalSiteCount(JsonElement dataset, GeoSiteDataset parsed, int index)
    {
        if (!dataset.TryGetProperty("siteCount", out JsonElement siteCountElement))
        {
            return;
        }

        if (siteCountElement.ValueKind != JsonValueKind.Number || !siteCountElement.TryGetInt32(out int siteCount) || siteCount < 0)
        {
            throw new RuleDatasetException("Dataset #" + index + " has an invalid siteCount.");
        }

        var sites = new HashSet<string>(StringComparer.Ordinal);
        foreach (GeoSiteEntry entry in parsed.Entries)
        {
            sites.Add(entry.Site);
        }

        if (sites.Count != siteCount)
        {
            throw new RuleDatasetException("GEOSITE dataset '" + parsed.Metadata.Name + "' siteCount does not match its entries (expected " + siteCount + ", found " + sites.Count + ").");
        }
    }

    private static List<GeoSiteEntry> ParseGeoSite(string text, string name, string file, int expectedCount)
    {
        var entries = new List<GeoSiteEntry>(Math.Min(expectedCount, 65536));
        int lineNumber = 0;
        foreach (string line in EnumerateDataLines(text))
        {
            lineNumber++;
            string[] parts = line.Split('\t');
            if (parts.Length != 3)
            {
                throw new RuleDatasetException("GEOSITE data file '" + file + "' line " + lineNumber + " must have exactly three tab-separated fields.");
            }

            GeoSiteMatchKind matchKind = parts[0] switch
            {
                "D" => GeoSiteMatchKind.Domain,
                "S" => GeoSiteMatchKind.DomainSuffix,
                "K" => GeoSiteMatchKind.DomainKeyword,
                "R" => GeoSiteMatchKind.DomainRegex,
                _ => throw new RuleDatasetException("GEOSITE data file '" + file + "' line " + lineNumber + " has an unknown match kind '" + parts[0] + "'."),
            };
            if (entries.Count >= expectedCount)
            {
                throw new RuleDatasetException("GEOSITE dataset '" + name + "' contains more than entryCount=" + expectedCount + " entries.");
            }

            try
            {
                entries.Add(new GeoSiteEntry(parts[1], matchKind, parts[2]));
            }
            catch (RuleDatasetException ex)
            {
                throw new RuleDatasetException("GEOSITE dataset '" + name + "' line " + lineNumber + ": " + ex.Message, ex);
            }
        }

        if (entries.Count != expectedCount)
        {
            throw new RuleDatasetException("GEOSITE dataset '" + name + "' entry count mismatch: expected " + expectedCount + ", found " + entries.Count + ".");
        }

        return entries;
    }

    private static List<GeoIpEntry> ParseGeoIp(string text, string name, string file, int expectedCount)
    {
        var entries = new List<GeoIpEntry>(Math.Min(expectedCount, 65536));
        int lineNumber = 0;
        foreach (string line in EnumerateDataLines(text))
        {
            lineNumber++;
            string[] parts = line.Split('\t');
            if (parts.Length != 2)
            {
                throw new RuleDatasetException("GEOIP data file '" + file + "' line " + lineNumber + " must have exactly two tab-separated fields.");
            }

            if (entries.Count >= expectedCount)
            {
                throw new RuleDatasetException("GEOIP dataset '" + name + "' contains more than entryCount=" + expectedCount + " entries.");
            }

            try
            {
                entries.Add(new GeoIpEntry(parts[1], parts[0]));
            }
            catch (RuleDatasetException ex)
            {
                throw new RuleDatasetException("GEOIP dataset '" + name + "' line " + lineNumber + ": " + ex.Message, ex);
            }
        }

        if (entries.Count != expectedCount)
        {
            throw new RuleDatasetException("GEOIP dataset '" + name + "' entry count mismatch: expected " + expectedCount + ", found " + entries.Count + ".");
        }

        return entries;
    }

    private static List<RuleSetEntry> ParseRuleSet(string text, string name, string file, int expectedCount)
    {
        var entries = new List<RuleSetEntry>(Math.Min(expectedCount, 65536));
        int lineNumber = 0;
        foreach (string line in EnumerateDataLines(text))
        {
            lineNumber++;
            string[] parts = line.Split('\t');
            if (parts.Length != 2)
            {
                throw new RuleDatasetException("RULE-SET data file '" + file + "' line " + lineNumber + " must have exactly two tab-separated fields.");
            }

            RuleType type = parts[0] switch
            {
                "DOMAIN" => RuleType.Domain,
                "DOMAIN-SUFFIX" => RuleType.DomainSuffix,
                "DOMAIN-KEYWORD" => RuleType.DomainKeyword,
                "IP-CIDR" => RuleType.IpCidr,
                "IP-CIDR6" => RuleType.IpCidr6,
                "DST-PORT" => RuleType.DstPort,
                "PROCESS-NAME" => RuleType.ProcessName,
                _ => throw new RuleDatasetException("RULE-SET data file '" + file + "' line " + lineNumber + " has an unsupported entry type '" + parts[0] + "'."),
            };
            if (entries.Count >= expectedCount)
            {
                throw new RuleDatasetException("RULE-SET dataset '" + name + "' contains more than entryCount=" + expectedCount + " entries.");
            }

            try
            {
                entries.Add(new RuleSetEntry(type, parts[1]));
            }
            catch (RuleDatasetException ex)
            {
                throw new RuleDatasetException("RULE-SET dataset '" + name + "' line " + lineNumber + ": " + ex.Message, ex);
            }
        }

        if (entries.Count != expectedCount)
        {
            throw new RuleDatasetException("RULE-SET dataset '" + name + "' entry count mismatch: expected " + expectedCount + ", found " + entries.Count + ".");
        }

        return entries;
    }

    private static IEnumerable<string> EnumerateDataLines(string text)
    {
        string[] rawLines = text.Split('\n');
        for (int i = 0; i < rawLines.Length; i++)
        {
            string line = rawLines[i];
            if (line.Length > 0 && line[^1] == '\r')
            {
                line = line[..^1];
            }

            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            yield return line;
        }
    }

    private static string DecodeUtf8(byte[] bytes, string file)
    {
        try
        {
            string text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
            if (text.Length > 0 && text[0] == '\uFEFF')
            {
                text = text[1..];
            }

            foreach (char c in text)
            {
                if (c == '\0')
                {
                    throw new RuleDatasetException("Data file '" + file + "' contains a NUL character.");
                }
            }

            return text;
        }
        catch (DecoderFallbackException ex)
        {
            throw new RuleDatasetException("Data file '" + file + "' is not valid UTF-8.", ex);
        }
    }

    private static byte[] ReadContainedFile(string bundleRoot, string relativePath, long maxBytes, string description)
    {
        string fullPath = ResolveContainedPath(bundleRoot, relativePath, description);
        try
        {
            var info = new FileInfo(fullPath);
            if (!info.Exists)
            {
                throw new RuleDatasetException("Rule-data " + description + " was not found: " + relativePath);
            }

            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new RuleDatasetException("Rule-data " + description + " must be a regular file, not a symbolic link: " + relativePath);
            }

            if (info.Length > maxBytes)
            {
                throw new RuleDatasetException("Rule-data " + description + " exceeds the " + maxBytes + " byte limit: " + relativePath);
            }

            return File.ReadAllBytes(fullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new RuleDatasetException("Failed to read rule-data " + description + " '" + relativePath + "'.", ex);
        }
    }

    private static string ResolveContainedPath(string bundleRoot, string relativePath, string description)
    {
        if (relativePath.Length == 0 || relativePath.Length > MaxPathLength || relativePath.Contains('\0') || Path.IsPathRooted(relativePath))
        {
            throw new RuleDatasetException("Rule-data " + description + " path must be a non-empty relative path: '" + relativePath + "'.");
        }

        string normalized = relativePath.Replace('\\', '/');
        string[] segments = normalized.Split('/');
        foreach (string segment in segments)
        {
            if (segment.Length == 0 || segment == "." || segment == ".." || segment.Contains(':'))
            {
                throw new RuleDatasetException("Rule-data " + description + " path contains an unsafe segment: '" + relativePath + "'.");
            }
        }

        string root = Path.GetFullPath(bundleRoot);
        string rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(Path.Combine(root, Path.Combine(segments)));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new RuleDatasetException("Rule-data " + description + " path is invalid: '" + relativePath + "'.", ex);
        }

        if (!fullPath.StartsWith(rootWithSeparator, StringComparison.Ordinal))
        {
            throw new RuleDatasetException("Rule-data " + description + " path escapes the bundle directory: '" + relativePath + "'.");
        }

        return fullPath;
    }

    private static string GetString(JsonElement dataset, string property, int maxLength, int index)
    {
        if (!dataset.TryGetProperty(property, out JsonElement element) || element.ValueKind != JsonValueKind.String)
        {
            throw new RuleDatasetException("Dataset #" + index + " is missing required string property '" + property + "'.");
        }

        string value = element.GetString() ?? string.Empty;
        if (value.Length == 0 || value.Length > maxLength)
        {
            throw new RuleDatasetException("Dataset #" + index + " property '" + property + "' must be 1.." + maxLength + " characters.");
        }

        foreach (char c in value)
        {
            if (char.IsControl(c))
            {
                throw new RuleDatasetException("Dataset #" + index + " property '" + property + "' contains a control character.");
            }
        }

        return value;
    }

    private static string GetHash(JsonElement dataset, string property, int index)
    {
        string value = GetString(dataset, property, 64, index);
        if (!DatasetMetadata.IsSha256Hex(value))
        {
            throw new RuleDatasetException("Dataset #" + index + " property '" + property + "' must be 64 lower-case hex characters.");
        }

        return value;
    }

    private static int GetCount(JsonElement dataset, string property, int index)
    {
        if (!dataset.TryGetProperty(property, out JsonElement element) ||
            element.ValueKind != JsonValueKind.Number ||
            !element.TryGetInt32(out int value) ||
            value < 0 || value > MaxEntriesPerDataset)
        {
            throw new RuleDatasetException("Dataset #" + index + " property '" + property + "' must be an integer in 0.." + MaxEntriesPerDataset + ".");
        }

        return value;
    }
}
