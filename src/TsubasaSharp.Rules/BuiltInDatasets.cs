namespace TsubasaSharp.Rules;

/// <summary>
/// Small, self-contained example datasets shipped with the library. Their content is intentionally built
/// entirely from domain names reserved by RFC 2606 and documentation IP ranges, so no real-world data or
/// network source is implied. All built-ins are local, content-hashed and AGPL-3.0-only.
/// </summary>
public static class BuiltInDatasets
{
    public const string License = "AGPL-3.0-only";
    public const string Source = "builtin:tsubasa-sharp/rules";
    public const string Version = "1";

    private static readonly GeoIpDataset[] GeoIpValues =
    [
        GeoIpDataset.Create("builtin-geoip", Version, Source, License, [
            new GeoIpEntry("203.0.113.0/24", "CN"),
            new GeoIpEntry("198.51.100.0/24", "US"),
            new GeoIpEntry("192.0.2.0/24", "DE"),
            new GeoIpEntry("2001:db8:1::/48", "JP"),
        ]),
    ];

    private static readonly GeoSiteDataset[] GeoSiteValues =
    [
        GeoSiteDataset.Create("builtin-geosite", Version, Source, License, [
            new GeoSiteEntry("example", GeoSiteMatchKind.Domain, "example.test"),
            new GeoSiteEntry("example", GeoSiteMatchKind.DomainSuffix, "example.org"),
            new GeoSiteEntry("example", GeoSiteMatchKind.DomainKeyword, "example-docs"),
            new GeoSiteEntry("ads", GeoSiteMatchKind.DomainSuffix, "ads.example.test"),
        ]),
    ];

    private static readonly RuleSetDataset[] RuleSetValues =
    [
        RuleSetDataset.Create("builtin-example", Version, Source, License, [
            new RuleSetEntry(RuleType.DomainSuffix, "ads.example.test"),
            new RuleSetEntry(RuleType.IpCidr, "203.0.113.0/24"),
        ]),
    ];

    private static readonly IReadOnlyList<GeoIpDataset> GeoIpView = Array.AsReadOnly(GeoIpValues);
    private static readonly IReadOnlyList<GeoSiteDataset> GeoSiteView = Array.AsReadOnly(GeoSiteValues);
    private static readonly IReadOnlyList<RuleSetDataset> RuleSetView = Array.AsReadOnly(RuleSetValues);

    public static IReadOnlyList<GeoIpDataset> GeoIpDatasets => GeoIpView;

    public static IReadOnlyList<GeoSiteDataset> GeoSiteDatasets => GeoSiteView;

    public static IReadOnlyList<RuleSetDataset> RuleSets => RuleSetView;
}

/// <summary>Local datasets consulted by GEOIP, GEOSITE and RULE-SET rules. Defaults to <see cref="BuiltInDatasets"/>.</summary>
public sealed record RuleEngineOptions
{
    public IReadOnlyList<GeoIpDataset> GeoIpDatasets { get; init; } = BuiltInDatasets.GeoIpDatasets;

    public IReadOnlyList<GeoSiteDataset> GeoSiteDatasets { get; init; } = BuiltInDatasets.GeoSiteDatasets;

    public IReadOnlyList<RuleSetDataset> RuleSets { get; init; } = BuiltInDatasets.RuleSets;

    public static RuleEngineOptions Default { get; } = new();
}
