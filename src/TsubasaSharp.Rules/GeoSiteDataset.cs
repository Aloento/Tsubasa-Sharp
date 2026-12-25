namespace TsubasaSharp.Rules;

/// <summary>One GEOSITE entry: a domain, suffix or keyword belonging to a named site.</summary>
public sealed class GeoSiteEntry
{
    public GeoSiteEntry(string site, GeoSiteMatchKind matchKind, string value)
    {
        if (!RuleText.TryNormalizeSiteName(site, out string normalizedSite, out string siteError))
        {
            throw new RuleDatasetException("Invalid GEOSITE site name: " + siteError + ".");
        }

        string normalizedValue = string.Empty;
        string error = string.Empty;
        bool ok = matchKind switch
        {
            GeoSiteMatchKind.Domain => RuleText.TryNormalizeDomain(value, allowLeadingDot: false, out normalizedValue, out error),
            GeoSiteMatchKind.DomainSuffix => RuleText.TryNormalizeDomain(value, allowLeadingDot: true, out normalizedValue, out error),
            GeoSiteMatchKind.DomainKeyword => RuleText.TryNormalizeKeyword(value, out normalizedValue, out error),
            _ => throw new RuleDatasetException("Unknown GEOSITE match kind."),
        };

        if (!ok)
        {
            throw new RuleDatasetException("Invalid GEOSITE value: " + error + ".");
        }

        Site = normalizedSite;
        MatchKind = matchKind;
        Value = normalizedValue;
    }

    public string Site { get; }

    public GeoSiteMatchKind MatchKind { get; }

    /// <summary>Normalized domain, suffix or keyword (lower-case, no trailing dot).</summary>
    public string Value { get; }

    internal string CanonicalLine => "GEOSITE:" + Site + ":" + MatchKind + ":" + Value;

    /// <summary>Matches an already normalized, lower-case domain without trailing dot.</summary>
    internal bool Matches(string normalizedDomain) => MatchKind switch
    {
        GeoSiteMatchKind.Domain => normalizedDomain.Equals(Value, StringComparison.Ordinal),
        GeoSiteMatchKind.DomainSuffix => normalizedDomain.Equals(Value, StringComparison.Ordinal) || normalizedDomain.EndsWith("." + Value, StringComparison.Ordinal),
        GeoSiteMatchKind.DomainKeyword => normalizedDomain.Contains(Value, StringComparison.Ordinal),
        _ => false,
    };
}

/// <summary>Immutable GEOSITE dataset. Metadata.Sha256 must match the canonical hash of its entries.</summary>
public sealed class GeoSiteDataset
{
    private readonly HashSet<string> _sites;

    public GeoSiteDataset(DatasetMetadata metadata, IEnumerable<GeoSiteEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(entries);
        var list = entries.ToList();
        foreach (GeoSiteEntry entry in list)
        {
            if (entry is null)
            {
                throw new RuleDatasetException("Dataset '" + metadata.Name + "' contains a null entry.");
            }
        }

        string expected = ComputeContentHash(list);
        if (!string.Equals(metadata.Sha256, expected, StringComparison.Ordinal))
        {
            throw new RuleDatasetException(
                "Dataset '" + metadata.Name + "' failed integrity validation: metadata sha256 does not match its content hash " + expected + ".");
        }

        Metadata = metadata;
        Entries = list.AsReadOnly();
        _sites = new HashSet<string>(list.Select(e => e.Site), StringComparer.Ordinal);
    }

    public DatasetMetadata Metadata { get; }

    public IReadOnlyList<GeoSiteEntry> Entries { get; }

    public bool ContainsSite(string site) => _sites.Contains(site.ToLowerInvariant());

    /// <summary>True when any entry for the requested site matches the domain.</summary>
    public bool Matches(string site, string? domain)
    {
        string? normalized = RuleText.NormalizeContextDomain(domain);
        if (normalized is null)
        {
            return false;
        }

        foreach (GeoSiteEntry entry in Entries)
        {
            if (entry.Site == site && entry.Matches(normalized))
            {
                return true;
            }
        }

        return false;
    }

    public static string ComputeContentHash(IEnumerable<GeoSiteEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var lines = new List<string>();
        foreach (GeoSiteEntry entry in entries)
        {
            if (entry is null)
            {
                throw new RuleDatasetException("GEOSITE dataset entries must not be null.");
            }

            lines.Add(entry.CanonicalLine);
        }

        lines.Sort(StringComparer.Ordinal);
        return DatasetMetadata.ComputeSha256Hex(lines);
    }

    public static GeoSiteDataset Create(string name, string version, string source, string license, IEnumerable<GeoSiteEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var list = entries.ToList();
        string hash = ComputeContentHash(list);
        var metadata = new DatasetMetadata(name, version, source, hash, license);
        return new GeoSiteDataset(metadata, list);
    }
}
