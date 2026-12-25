namespace TsubasaSharp.Rules;

/// <summary>Runtime routing mode. Modes are not part of a profile: callers pass the current mode to every match.</summary>
public enum RoutingMode
{
    Rule,
    Global,
    Direct,
}

/// <summary>Supported rule types of the Tsubasa-Sharp text rule language.</summary>
public enum RuleType
{
    Domain,
    DomainSuffix,
    DomainKeyword,
    IpCidr,
    IpCidr6,
    DstPort,
    GeoIp,
    GeoSite,
    RuleSet,
    ProcessName,
    Match,
}

public enum RuleActionKind
{
    Direct,
    Reject,
    Proxy,
}

/// <summary>An immutable action: DIRECT, REJECT, or PROXY(group). DIRECT and REJECT are never nodes.</summary>
public sealed record RuleAction
{
    private RuleAction(RuleActionKind kind, string? group)
    {
        Kind = kind;
        Group = group;
    }

    public RuleActionKind Kind { get; }

    /// <summary>The proxy group name for <see cref="RuleActionKind.Proxy"/>; otherwise null.</summary>
    public string? Group { get; }

    public static RuleAction Direct { get; } = new(RuleActionKind.Direct, null);

    public static RuleAction Reject { get; } = new(RuleActionKind.Reject, null);

    public static RuleAction Proxy(string group)
    {
        if (string.IsNullOrWhiteSpace(group))
        {
            throw new ArgumentException("PROXY requires a non-empty group name.", nameof(group));
        }

        return new RuleAction(RuleActionKind.Proxy, group);
    }

    public override string ToString() => Kind switch
    {
        RuleActionKind.Direct => "DIRECT",
        RuleActionKind.Reject => "REJECT",
        _ => "PROXY(" + Group + ")",
    };
}

/// <summary>The context field whose material satisfied a rule.</summary>
public enum MatchField
{
    Domain,
    IpAddress,
    Port,
    ProcessName,
}

/// <summary>Why the engine produced its decision.</summary>
public enum MatchKind
{
    /// <summary>A RULE line matched (including a normal MATCH hit).</summary>
    Rule,

    /// <summary>Direct mode bypassed rules.</summary>
    ModeDirect,

    /// <summary>Global mode selected the configured global group.</summary>
    ModeGlobal,

    /// <summary>A protected destination range forced DIRECT regardless of mode or rules.</summary>
    ProtectedOverride,

    /// <summary>A private destination went DIRECT by default (no explicit rule, or Global mode).</summary>
    PrivateDefault,

    /// <summary>No rule matched; defensive only, validated engines always end in MATCH.</summary>
    Unmatched,
}

/// <summary>The executable outcome of a match. Unavailable means fail closed: do not fall back to DIRECT.</summary>
public enum MatchOutcome
{
    Direct,
    Reject,
    Proxy,
    Unavailable,
    Unmatched,
}

/// <summary>Classification of the destination IP used by the engine's protection/private defaults.</summary>
public enum DestinationScope
{
    /// <summary>No IP material is known (for example a domain-only flow).</summary>
    Unknown,
    Public,
    Private,
    Protected,
}

public enum ProxyGroupType
{
    Manual,
    Latency,
    Fallback,
}

public enum GroupSelectionStatus
{
    Selected,
    Unavailable,
}

public enum GeoSiteMatchKind
{
    Domain,
    DomainSuffix,
    DomainKeyword,
    /// <summary>A regular expression matched against the normalized domain without its trailing dot.</summary>
    DomainRegex,
}

/// <summary>Which context materials are available, plus whether the address came from resolution.</summary>
[Flags]
public enum MatchContextFlags
{
    None = 0,
    Domain = 1 << 0,
    IpAddress = 1 << 1,
    Port = 1 << 2,
    ProcessName = 1 << 3,
    IpResolved = 1 << 4,
}

/// <summary>ASCII case-insensitive keyword helpers for the rule language.</summary>
internal static class RuleNames
{
    public static bool TryParseRuleType(string? text, out RuleType type)
    {
        switch (text?.ToUpperInvariant())
        {
            case "DOMAIN": type = RuleType.Domain; return true;
            case "DOMAIN-SUFFIX": type = RuleType.DomainSuffix; return true;
            case "DOMAIN-KEYWORD": type = RuleType.DomainKeyword; return true;
            case "IP-CIDR": type = RuleType.IpCidr; return true;
            case "IP-CIDR6": type = RuleType.IpCidr6; return true;
            case "DST-PORT": type = RuleType.DstPort; return true;
            case "GEOIP": type = RuleType.GeoIp; return true;
            case "GEOSITE": type = RuleType.GeoSite; return true;
            case "RULE-SET": type = RuleType.RuleSet; return true;
            case "PROCESS-NAME": type = RuleType.ProcessName; return true;
            case "MATCH": type = RuleType.Match; return true;
            default: type = default; return false;
        }
    }

    public static string ToKeyword(RuleType type) => type switch
    {
        RuleType.Domain => "DOMAIN",
        RuleType.DomainSuffix => "DOMAIN-SUFFIX",
        RuleType.DomainKeyword => "DOMAIN-KEYWORD",
        RuleType.IpCidr => "IP-CIDR",
        RuleType.IpCidr6 => "IP-CIDR6",
        RuleType.DstPort => "DST-PORT",
        RuleType.GeoIp => "GEOIP",
        RuleType.GeoSite => "GEOSITE",
        RuleType.RuleSet => "RULE-SET",
        RuleType.ProcessName => "PROCESS-NAME",
        RuleType.Match => "MATCH",
        _ => type.ToString().ToUpperInvariant(),
    };

    public static bool TryParseGroupType(string? text, out ProxyGroupType type)
    {
        switch (text?.ToUpperInvariant())
        {
            case "MANUAL": type = ProxyGroupType.Manual; return true;
            case "LATENCY": type = ProxyGroupType.Latency; return true;
            case "FALLBACK": type = ProxyGroupType.Fallback; return true;
            default: type = default; return false;
        }
    }
}
