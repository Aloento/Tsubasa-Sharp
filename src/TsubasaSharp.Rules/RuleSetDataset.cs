using System.Globalization;

namespace TsubasaSharp.Rules;

/// <summary>
/// One entry of a local RULE-SET dataset. Only concrete conditions are allowed (no MATCH, GEOIP, GEOSITE or
/// RULE-SET entries), so a dataset cannot recurse into another dataset.
/// </summary>
public sealed class RuleSetEntry
{
    public RuleSetEntry(RuleType type, string value)
    {
        if (type is not (RuleType.Domain or RuleType.DomainSuffix or RuleType.DomainKeyword or
            RuleType.IpCidr or RuleType.IpCidr6 or RuleType.DstPort or RuleType.ProcessName))
        {
            throw new RuleDatasetException("RULE-SET entries support DOMAIN, DOMAIN-SUFFIX, DOMAIN-KEYWORD, IP-CIDR, IP-CIDR6, DST-PORT and PROCESS-NAME only.");
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            throw new RuleDatasetException("RULE-SET entry value is empty.");
        }

        if (!RuleText.TryNormalizeRuleValue(type, value, out string normalized, out string error))
        {
            throw new RuleDatasetException("Invalid RULE-SET " + RuleNames.ToKeyword(type) + " entry: " + error + ".");
        }

        Type = type;
        Value = normalized;
        if (type is RuleType.IpCidr or RuleType.IpCidr6)
        {
            Cidr = IpCidr.Parse(normalized);
        }
        else if (type == RuleType.DstPort)
        {
            Port = int.Parse(normalized, CultureInfo.InvariantCulture);
        }
    }

    public RuleType Type { get; }

    /// <summary>Normalized value (lower-case domains/process names, canonical CIDR, decimal port).</summary>
    public string Value { get; }

    internal IpCidr? Cidr { get; }

    internal int? Port { get; }

    internal string CanonicalLine => "RULESET:" + RuleNames.ToKeyword(Type) + ":" + Value;
}

/// <summary>Immutable RULE-SET dataset. Metadata.Sha256 must match the canonical hash of its entries.</summary>
public sealed class RuleSetDataset
{
    public RuleSetDataset(DatasetMetadata metadata, IEnumerable<RuleSetEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(entries);
        var list = entries.ToList();
        foreach (RuleSetEntry entry in list)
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
    }

    public DatasetMetadata Metadata { get; }

    public IReadOnlyList<RuleSetEntry> Entries { get; }

    public static string ComputeContentHash(IEnumerable<RuleSetEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var lines = new List<string>();
        foreach (RuleSetEntry entry in entries)
        {
            if (entry is null)
            {
                throw new RuleDatasetException("RULE-SET dataset entries must not be null.");
            }

            lines.Add(entry.CanonicalLine);
        }

        lines.Sort(StringComparer.Ordinal);
        return DatasetMetadata.ComputeSha256Hex(lines);
    }

    public static RuleSetDataset Create(string name, string version, string source, string license, IEnumerable<RuleSetEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var list = entries.ToList();
        string hash = ComputeContentHash(list);
        var metadata = new DatasetMetadata(name, version, source, hash, license);
        return new RuleSetDataset(metadata, list);
    }
}
