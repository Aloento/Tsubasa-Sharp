using System.Net;

namespace TsubasaSharp.Rules;

/// <summary>One GEOIP mapping: an IP prefix belongs to a country code.</summary>
public sealed class GeoIpEntry
{
    public GeoIpEntry(IpCidr cidr, string countryCode)
    {
        ArgumentNullException.ThrowIfNull(cidr);
        if (!RuleText.TryNormalizeCountryCode(countryCode, out string normalized, out string error))
        {
            throw new RuleDatasetException("Invalid GEOIP country code: " + error + ".");
        }

        Cidr = cidr;
        CountryCode = normalized;
    }

    public GeoIpEntry(string cidr, string countryCode)
        : this(TryParseCidr(cidr), countryCode)
    {
    }

    public IpCidr Cidr { get; }

    /// <summary>Upper-case country code as stored in the dataset.</summary>
    public string CountryCode { get; }

    internal string CanonicalLine => "GEOIP:" + CountryCode + ":" + Cidr;

    private static IpCidr TryParseCidr(string? cidr)
    {
        if (!IpCidr.TryParse(cidr?.Trim(), out IpCidr? parsed))
        {
            throw new RuleDatasetException("Invalid GEOIP CIDR '" + cidr + "'.");
        }

        return parsed;
    }
}

/// <summary>Immutable GEOIP dataset. Metadata.Sha256 must match the canonical hash of its entries.</summary>
public sealed class GeoIpDataset
{
    private readonly HashSet<string> _countries;

    public GeoIpDataset(DatasetMetadata metadata, IEnumerable<GeoIpEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(entries);
        var list = entries.ToList();
        foreach (GeoIpEntry entry in list)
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
        _countries = new HashSet<string>(list.Select(e => e.CountryCode), StringComparer.Ordinal);
    }

    public DatasetMetadata Metadata { get; }

    public IReadOnlyList<GeoIpEntry> Entries { get; }

    public bool ContainsCountry(string countryCode) => _countries.Contains(countryCode.ToUpperInvariant());

    /// <summary>True when any entry of this dataset maps the address to the requested (already upper-case) country.</summary>
    public bool Matches(string countryCode, IPAddress? address)
    {
        if (address is null)
        {
            return false;
        }

        foreach (GeoIpEntry entry in Entries)
        {
            if (entry.CountryCode == countryCode && entry.Cidr.Contains(address))
            {
                return true;
            }
        }

        return false;
    }

    public static string ComputeContentHash(IEnumerable<GeoIpEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var lines = new List<string>();
        foreach (GeoIpEntry entry in entries)
        {
            if (entry is null)
            {
                throw new RuleDatasetException("GEOIP dataset entries must not be null.");
            }

            lines.Add(entry.CanonicalLine);
        }

        lines.Sort(StringComparer.Ordinal);
        return DatasetMetadata.ComputeSha256Hex(lines);
    }

    public static GeoIpDataset Create(string name, string version, string source, string license, IEnumerable<GeoIpEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var list = entries.ToList();
        string hash = ComputeContentHash(list);
        var metadata = new DatasetMetadata(name, version, source, hash, license);
        return new GeoIpDataset(metadata, list);
    }
}
