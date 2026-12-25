using System.Net;

namespace TsubasaSharp.Rules.Tests;

public sealed class DatasetTests
{
    private const string ValidHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private static GeoIpDataset BuiltinGeoIp => BuiltInDatasets.GeoIpDatasets[0];
    private static GeoSiteDataset BuiltinGeoSite => BuiltInDatasets.GeoSiteDatasets[0];
    private static RuleSetDataset BuiltinRuleSet => BuiltInDatasets.RuleSets[0];

    // ----- DatasetMetadata -----

    [Fact]
    public void Metadata_ValidArguments_AreTrimmedAndNormalized()
    {
        var metadata = new DatasetMetadata("my-data.v1", " 2.0 ", " local file: fixture ", ValidHash.ToUpperInvariant(), " MIT ");

        Assert.Equal("my-data.v1", metadata.Name);
        Assert.Equal("2.0", metadata.Version);
        Assert.Equal("local file: fixture", metadata.Source);
        Assert.Equal(ValidHash, metadata.Sha256);
        Assert.Equal("MIT", metadata.License);
    }

    [Theory]
    [InlineData("-bad", "1", "src", "MIT")]
    [InlineData("has space", "1", "src", "MIT")]
    [InlineData("", "1", "src", "MIT")]
    [InlineData("ok", "", "src", "MIT")]
    [InlineData("ok", "1\nline", "src", "MIT")]
    [InlineData("ok", "1", "", "MIT")]
    [InlineData("ok", "1", "src", "")]
    [InlineData("ok", "1", "src", "MIT\nmore")]
    public void Metadata_InvalidTextFields_Throw(string name, string version, string source, string? license)
    {
        Assert.Throws<RuleDatasetException>(() => new DatasetMetadata(name, version, source, ValidHash, license!));
    }

    [Fact]
    public void Metadata_LengthLimitsAndNulls_AreEnforced()
    {
        Assert.Equal(64, new string('n', 64).Length);
        Assert.Throws<RuleDatasetException>(() => new DatasetMetadata(new string('n', 65), "1", "src", ValidHash, "MIT"));
        Assert.Throws<RuleDatasetException>(() => new DatasetMetadata("ok", new string('v', 65), "src", ValidHash, "MIT"));
        Assert.Throws<RuleDatasetException>(() => new DatasetMetadata("ok", "1", new string('s', 513), ValidHash, "MIT"));
        Assert.Throws<RuleDatasetException>(() => new DatasetMetadata("ok", "1", "src", ValidHash, new string('l', 257)));

        // Upper bounds are inclusive.
        Assert.Equal(256, new DatasetMetadata("ok", "1", "src", ValidHash, new string('l', 256)).License.Length);
        Assert.Equal(512, new DatasetMetadata("ok", "1", new string('s', 512), ValidHash, "MIT").Source.Length);
        Assert.Equal(64, new DatasetMetadata("ok", new string('v', 64), "src", ValidHash, "MIT").Version.Length);
        Assert.Equal(64, new DatasetMetadata(new string('n', 64), "1", "src", ValidHash, "MIT").Name.Length);

        Assert.Throws<RuleDatasetException>(() => new DatasetMetadata(null!, "1", "src", ValidHash, "MIT"));
        Assert.Throws<RuleDatasetException>(() => new DatasetMetadata("ok", null!, "src", ValidHash, "MIT"));
        Assert.Throws<RuleDatasetException>(() => new DatasetMetadata("ok", "1", null!, ValidHash, "MIT"));
        Assert.Throws<RuleDatasetException>(() => new DatasetMetadata("ok", "1", "src", null!, "MIT"));
        Assert.Throws<RuleDatasetException>(() => new DatasetMetadata("ok", "1", "src", ValidHash, null!));
        Assert.Throws<RuleDatasetException>(() => new DatasetMetadata("ok", "1\tcontrol", "src", ValidHash, "MIT"));
        Assert.Throws<RuleDatasetException>(() => new DatasetMetadata("ok", "1", "src\u0001", ValidHash, "MIT"));
    }

    [Fact]
    public void Metadata_Sha256_IsValidatedAndNormalizedToLowercase()
    {
        Assert.Throws<RuleDatasetException>(() => new DatasetMetadata("ok", "1", "src", "", "MIT"));
        Assert.Throws<RuleDatasetException>(() => new DatasetMetadata("ok", "1", "src", new string('a', 63), "MIT"));
        Assert.Throws<RuleDatasetException>(() => new DatasetMetadata("ok", "1", "src", new string('a', 65), "MIT"));
        Assert.Throws<RuleDatasetException>(() => new DatasetMetadata("ok", "1", "src", new string('g', 64), "MIT"));
        Assert.Throws<RuleDatasetException>(() => new DatasetMetadata("ok", "1", "src", new string('A', 64).Replace('A', 'G'), "MIT"));

        Assert.Equal(ValidHash, new DatasetMetadata("ok", "1", "src", " " + ValidHash.ToUpperInvariant() + " ", "MIT").Sha256);
        Assert.True(DatasetMetadata.IsSha256Hex(ValidHash));
        Assert.False(DatasetMetadata.IsSha256Hex(null));
        Assert.False(DatasetMetadata.IsSha256Hex(""));
        Assert.False(DatasetMetadata.IsSha256Hex(ValidHash.ToUpperInvariant()));
        Assert.False(DatasetMetadata.IsSha256Hex(new string('a', 63)));
        Assert.False(DatasetMetadata.IsSha256Hex(new string('a', 65)));
    }

    [Fact]
    public void ComputeSha256Hex_UsesUtf8WithSingleNewlineJoins()
    {
        Assert.Equal("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", DatasetMetadata.ComputeSha256Hex([]));
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", DatasetMetadata.ComputeSha256Hex(["abc"]));
        Assert.Equal(DatasetMetadata.ComputeSha256Hex(["a\nb"]), DatasetMetadata.ComputeSha256Hex(["a", "b"]));
        Assert.NotEqual(DatasetMetadata.ComputeSha256Hex(["ab"]), DatasetMetadata.ComputeSha256Hex(["a", "b"]));
        Assert.Equal(64, DatasetMetadata.ComputeSha256Hex(["a", "b"]).Length);

        Assert.Throws<ArgumentNullException>(() => DatasetMetadata.ComputeSha256Hex(null!));
        Assert.Throws<RuleDatasetException>(() => DatasetMetadata.ComputeSha256Hex([null!]));
    }

    // ----- GEOIP dataset -----

    [Fact]
    public void GeoIp_Create_ComputesMetadataAndExposesNormalizedEntries()
    {
        GeoIpEntry[] entries =
        [
            new GeoIpEntry("203.0.113.0/24", "cn"),
            new GeoIpEntry("198.51.100.7/24", "us"),
            new GeoIpEntry("2001:db8::/32", "jp"),
        ];

        GeoIpDataset dataset = GeoIpDataset.Create("custom-geoip", "v3", "unit test", "MIT", entries);

        Assert.Equal("custom-geoip", dataset.Metadata.Name);
        Assert.Equal("v3", dataset.Metadata.Version);
        Assert.Equal("unit test", dataset.Metadata.Source);
        Assert.Equal("MIT", dataset.Metadata.License);
        Assert.Equal(GeoIpDataset.ComputeContentHash(entries), dataset.Metadata.Sha256);
        Assert.True(DatasetMetadata.IsSha256Hex(dataset.Metadata.Sha256));
        Assert.Equal(3, dataset.Entries.Count);
        Assert.Equal("CN", dataset.Entries[0].CountryCode);
        Assert.Equal("203.0.113.0/24", dataset.Entries[0].Cidr.ToString());
        Assert.Equal("US", dataset.Entries[1].CountryCode);
        Assert.Equal("198.51.100.0/24", dataset.Entries[1].Cidr.ToString());
        Assert.Equal("JP", dataset.Entries[2].CountryCode);
        Assert.Equal("2001:db8::/32", dataset.Entries[2].Cidr.ToString());

        Assert.True(dataset.ContainsCountry("cn"));
        Assert.True(dataset.ContainsCountry("JP"));
        Assert.False(dataset.ContainsCountry("FR"));
        Assert.True(dataset.Matches("CN", IPAddress.Parse("203.0.113.5")));
        Assert.False(dataset.Matches("CN", IPAddress.Parse("203.0.114.0")));
        Assert.False(dataset.Matches("CN", IPAddress.Parse("2001:db8::1")));
        Assert.False(dataset.Matches("CN", null));
        Assert.False(dataset.Matches("US", IPAddress.Parse("203.0.113.5")));
        Assert.True(dataset.Matches("JP", IPAddress.Parse("2001:db8::1")));

        IList<GeoIpEntry> view = dataset.Entries as IList<GeoIpEntry> ?? dataset.Entries.ToList();
        Assert.True(view.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => view.Add(entries[0]));
    }

    [Fact]
    public void GeoIp_CanonicalHash_IsOrderIndependentSortedLines()
    {
        GeoIpEntry[] entries =
        [
            new GeoIpEntry("203.0.113.0/24", "cn"),
            new GeoIpEntry("198.51.100.7/24", "us"),
        ];
        string expected = DatasetMetadata.ComputeSha256Hex(
            new[] { "GEOIP:CN:203.0.113.0/24", "GEOIP:US:198.51.100.0/24" }.OrderBy(l => l, StringComparer.Ordinal));

        Assert.Equal(expected, GeoIpDataset.ComputeContentHash(entries));
        Assert.Equal(expected, GeoIpDataset.ComputeContentHash(entries.Reverse()));
        Assert.Equal("US", GeoIpDataset.Create("order-test", "1", "unit test", "MIT", entries.Reverse()).Entries[0].CountryCode);
    }

    [Fact]
    public void GeoIp_TamperedMetadataOrEntries_FailIntegrityOnLoad()
    {
        DatasetMetadata tampered = new(BuiltinGeoIp.Metadata.Name, BuiltinGeoIp.Metadata.Version, BuiltinGeoIp.Metadata.Source, new string('0', 64), BuiltinGeoIp.Metadata.License);

        RuleDatasetException metadataException = Assert.Throws<RuleDatasetException>(() => new GeoIpDataset(tampered, BuiltinGeoIp.Entries));
        Assert.Contains("integrity", metadataException.Message);
        Assert.Contains("builtin-geoip", metadataException.Message);

        Assert.Throws<RuleDatasetException>(() => new GeoIpDataset(BuiltinGeoIp.Metadata, BuiltinGeoIp.Entries.Append(new GeoIpEntry("192.0.2.0/24", "FR"))));
        Assert.Throws<RuleDatasetException>(() => new GeoIpDataset(BuiltinGeoIp.Metadata, BuiltinGeoIp.Entries.Skip(1)));
        Assert.Throws<RuleDatasetException>(() => new GeoIpDataset(BuiltinGeoIp.Metadata, []));
        Assert.Throws<RuleDatasetException>(() => new GeoIpDataset(BuiltinGeoIp.Metadata, BuiltinGeoIp.Entries.Where(_ => false).Concat([null!])));

        // Structural guards.
        Assert.Throws<ArgumentNullException>(() => new GeoIpDataset(null!, BuiltinGeoIp.Entries));
        Assert.Throws<ArgumentNullException>(() => new GeoIpDataset(BuiltinGeoIp.Metadata, null!));
        Assert.Throws<ArgumentNullException>(() => GeoIpDataset.Create("x", "1", "s", "MIT", null!));
        Assert.Throws<RuleDatasetException>(() => GeoIpDataset.Create("x", "1", "s", "MIT", [null!]));
        Assert.Throws<RuleDatasetException>(() => GeoIpDataset.Create("bad name", "1", "s", "MIT", []));
        Assert.Throws<ArgumentNullException>(() => GeoIpDataset.ComputeContentHash(null!));
        Assert.Throws<RuleDatasetException>(() => GeoIpDataset.ComputeContentHash([null!]));
    }

    [Fact]
    public void GeoIpEntry_ValidInput_NormalizesCountryCode()
    {
        Assert.Equal("CN", new GeoIpEntry("203.0.113.0/24", " cn ").CountryCode);
        Assert.Equal("US-1_A", new GeoIpEntry("198.51.100.0/24", "us-1_a").CountryCode);
        Assert.Equal("A", new GeoIpEntry("203.0.113.0/25", "A").CountryCode);
        Assert.Equal(16, new GeoIpEntry("203.0.113.0/26", new string('b', 16)).CountryCode.Length);
    }

    [Theory]
    [InlineData("203.0.113.0")]
    [InlineData("203.0.113.0/33")]
    [InlineData("2001:db8::/129")]
    [InlineData("not-a-cidr")]
    [InlineData("")]
    [InlineData("203.0.113.0/24/24")]
    public void GeoIpEntry_InvalidCidr_Throws(string cidr)
    {
        Assert.Throws<RuleDatasetException>(() => new GeoIpEntry(cidr, "CN"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("U S")]
    [InlineData("CN;drop")]
    [InlineData("country-code-too-long")]
    public void GeoIpEntry_InvalidCountry_Throws(string country)
    {
        Assert.Throws<RuleDatasetException>(() => new GeoIpEntry("203.0.113.0/24", country));
    }

    [Fact]
    public void GeoIpEntry_NullCidrOrCountry_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new GeoIpEntry((IpCidr)null!, "CN"));
        Assert.Throws<RuleDatasetException>(() => new GeoIpEntry((string)null!, "CN"));
        Assert.Throws<RuleDatasetException>(() => new GeoIpEntry("203.0.113.0/24", null!));
    }

    // ----- GEOSITE dataset -----

    [Fact]
    public void GeoSite_Create_ComputesMetadataAndMatchesScopedEntries()
    {
        GeoSiteEntry[] entries =
        [
            new GeoSiteEntry("Example", GeoSiteMatchKind.Domain, "Example.Test."),
            new GeoSiteEntry("example", GeoSiteMatchKind.DomainSuffix, ".Example.ORG."),
            new GeoSiteEntry("example", GeoSiteMatchKind.DomainKeyword, "Docs"),
            new GeoSiteEntry("ads", GeoSiteMatchKind.DomainSuffix, "ads.example.test"),
        ];

        GeoSiteDataset dataset = GeoSiteDataset.Create("custom-geosite", "1", "unit test", "MIT", entries);

        Assert.Equal("custom-geosite", dataset.Metadata.Name);
        Assert.Equal("1", dataset.Metadata.Version);
        Assert.Equal("unit test", dataset.Metadata.Source);
        Assert.Equal("MIT", dataset.Metadata.License);
        Assert.Equal(GeoSiteDataset.ComputeContentHash(entries), dataset.Metadata.Sha256);
        Assert.Equal("example", dataset.Entries[0].Site);
        Assert.Equal("example.test", dataset.Entries[0].Value);
        Assert.Equal(GeoSiteMatchKind.Domain, dataset.Entries[0].MatchKind);
        Assert.Equal("example.org", dataset.Entries[1].Value);
        Assert.Equal(GeoSiteMatchKind.DomainSuffix, dataset.Entries[1].MatchKind);
        Assert.Equal("docs", dataset.Entries[2].Value);
        Assert.Equal(GeoSiteMatchKind.DomainKeyword, dataset.Entries[2].MatchKind);

        Assert.True(dataset.ContainsSite("EXAMPLE"));
        Assert.True(dataset.ContainsSite("Ads"));
        Assert.False(dataset.ContainsSite("other"));

        Assert.True(dataset.Matches("example", "example.test"));
        Assert.True(dataset.Matches("example", "EXAMPLE.TEST."));
        Assert.True(dataset.Matches("example", "sub.example.org"));
        Assert.True(dataset.Matches("example", "example.org"));
        Assert.True(dataset.Matches("example", "my-docs-host.test"));
        Assert.False(dataset.Matches("example", "badexample.org"));
        Assert.False(dataset.Matches("example", "example.org.example.test"));
        Assert.False(dataset.Matches("ads", "example.test"));
        Assert.False(dataset.Matches("example", "ads.example.test"));
        Assert.True(dataset.Matches("ads", "x.ads.example.test"));
        Assert.False(dataset.Matches("example", null));
        Assert.False(dataset.Matches("example", "   "));

        IList<GeoSiteEntry> view = dataset.Entries as IList<GeoSiteEntry> ?? dataset.Entries.ToList();
        Assert.True(view.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => view.Add(entries[0]));
    }

    [Fact]
    public void GeoSite_CanonicalHash_IsOrderIndependentSortedLines()
    {
        GeoSiteEntry[] entries =
        [
            new GeoSiteEntry("example", GeoSiteMatchKind.Domain, "example.test"),
            new GeoSiteEntry("example", GeoSiteMatchKind.DomainSuffix, "example.org"),
            new GeoSiteEntry("example", GeoSiteMatchKind.DomainKeyword, "docs"),
        ];
        string expected = DatasetMetadata.ComputeSha256Hex(
            new[]
            {
                "GEOSITE:example:Domain:example.test",
                "GEOSITE:example:DomainSuffix:example.org",
                "GEOSITE:example:DomainKeyword:docs",
            }.OrderBy(l => l, StringComparer.Ordinal));

        Assert.Equal(expected, GeoSiteDataset.ComputeContentHash(entries));
        Assert.Equal(expected, GeoSiteDataset.ComputeContentHash(entries.Reverse()));
        Assert.Equal("docs", GeoSiteDataset.Create("order-test", "1", "unit test", "MIT", entries.Reverse()).Entries[0].Value);

        Assert.Throws<ArgumentNullException>(() => GeoSiteDataset.ComputeContentHash(null!));
        Assert.Throws<RuleDatasetException>(() => GeoSiteDataset.ComputeContentHash([null!]));
        Assert.Throws<ArgumentNullException>(() => GeoSiteDataset.Create("x", "1", "s", "MIT", null!));
    }

    [Fact]
    public void GeoSite_TamperedMetadataOrEntries_FailIntegrityOnLoad()
    {
        DatasetMetadata tampered = new(BuiltinGeoSite.Metadata.Name, BuiltinGeoSite.Metadata.Version, BuiltinGeoSite.Metadata.Source, new string('0', 64), BuiltinGeoSite.Metadata.License);

        RuleDatasetException metadataException = Assert.Throws<RuleDatasetException>(() => new GeoSiteDataset(tampered, BuiltinGeoSite.Entries));
        Assert.Contains("integrity", metadataException.Message);
        Assert.Contains("builtin-geosite", metadataException.Message);

        Assert.Throws<RuleDatasetException>(() => new GeoSiteDataset(BuiltinGeoSite.Metadata, BuiltinGeoSite.Entries.Append(new GeoSiteEntry("extra", GeoSiteMatchKind.Domain, "extra.test"))));
        Assert.Throws<RuleDatasetException>(() => new GeoSiteDataset(BuiltinGeoSite.Metadata, BuiltinGeoSite.Entries.Skip(1)));
        Assert.Throws<RuleDatasetException>(() => new GeoSiteDataset(BuiltinGeoSite.Metadata, BuiltinGeoSite.Entries.Concat([null!])));

        Assert.Throws<ArgumentNullException>(() => new GeoSiteDataset(null!, BuiltinGeoSite.Entries));
        Assert.Throws<ArgumentNullException>(() => new GeoSiteDataset(BuiltinGeoSite.Metadata, null!));
        Assert.Throws<RuleDatasetException>(() => GeoSiteDataset.Create("x", "1", "s", "MIT", [null!]));
    }

    [Fact]
    public void GeoSiteEntry_ValidInput_TrimsAndNormalizes()
    {
        GeoSiteEntry exact = new(" Example ", GeoSiteMatchKind.Domain, "  Example.Test.  ");
        Assert.Equal("example", exact.Site);
        Assert.Equal("example.test", exact.Value);
        Assert.Equal(GeoSiteMatchKind.Domain, exact.MatchKind);

        GeoSiteEntry suffix = new("example", GeoSiteMatchKind.DomainSuffix, ".Example.ORG.");
        Assert.Equal("example.org", suffix.Value);

        GeoSiteEntry keyword = new("example", GeoSiteMatchKind.DomainKeyword, "  Docs ");
        Assert.Equal("docs", keyword.Value);
    }

    [Theory]
    [InlineData("", GeoSiteMatchKind.Domain, "example.test")]
    [InlineData("bad site", GeoSiteMatchKind.Domain, "example.test")]
    [InlineData("-lead", GeoSiteMatchKind.Domain, "example.test")]
    [InlineData("example", GeoSiteMatchKind.Domain, ".example.test")]
    [InlineData("example", GeoSiteMatchKind.Domain, "bad domain")]
    [InlineData("example", GeoSiteMatchKind.Domain, "example..test")]
    [InlineData("example", GeoSiteMatchKind.DomainKeyword, "bad keyword")]
    [InlineData("example", GeoSiteMatchKind.DomainKeyword, "")]
    [InlineData("example", (GeoSiteMatchKind)42, "example.test")]
    public void GeoSiteEntry_InvalidInput_Throws(string site, GeoSiteMatchKind kind, string value)
    {
        Assert.Throws<RuleDatasetException>(() => new GeoSiteEntry(site, kind, value));
    }

    [Fact]
    public void GeoSiteEntry_LongSiteAndNullValue_Throw()
    {
        Assert.Throws<RuleDatasetException>(() => new GeoSiteEntry(new string('s', 65), GeoSiteMatchKind.Domain, "example.test"));
        Assert.Throws<RuleDatasetException>(() => new GeoSiteEntry("example", GeoSiteMatchKind.Domain, null!));
        Assert.Throws<RuleDatasetException>(() => new GeoSiteEntry("example", GeoSiteMatchKind.DomainSuffix, null!));
        Assert.Throws<RuleDatasetException>(() => new GeoSiteEntry("example", GeoSiteMatchKind.DomainKeyword, null!));
    }

    // ----- RULE-SET dataset -----

    [Fact]
    public void RuleSet_Create_ComputesMetadataAndNormalizesEverySupportedEntryType()
    {
        RuleSetEntry[] entries =
        [
            new RuleSetEntry(RuleType.DomainSuffix, "Ads.Example.Test."),
            new RuleSetEntry(RuleType.IpCidr, "203.0.113.9/24"),
            new RuleSetEntry(RuleType.IpCidr6, "2001:db8:1::/48"),
            new RuleSetEntry(RuleType.DstPort, "443"),
            new RuleSetEntry(RuleType.ProcessName, "Browser.EXE"),
            new RuleSetEntry(RuleType.DomainKeyword, "tracker"),
            new RuleSetEntry(RuleType.Domain, "Exact.Test"),
        ];

        RuleSetDataset dataset = RuleSetDataset.Create("custom-set", "1", "unit test", "MIT", entries);

        Assert.Equal("custom-set", dataset.Metadata.Name);
        Assert.Equal(RuleSetDataset.ComputeContentHash(entries), dataset.Metadata.Sha256);
        Assert.Equal(7, dataset.Entries.Count);
        Assert.Equal(RuleType.DomainSuffix, dataset.Entries[0].Type);
        Assert.Equal("ads.example.test", dataset.Entries[0].Value);
        Assert.Equal("203.0.113.0/24", dataset.Entries[1].Value);
        Assert.Equal("2001:db8:1::/48", dataset.Entries[2].Value);
        Assert.Equal("443", dataset.Entries[3].Value);
        Assert.Equal("browser.exe", dataset.Entries[4].Value);
        Assert.Equal("tracker", dataset.Entries[5].Value);
        Assert.Equal("exact.test", dataset.Entries[6].Value);

        IList<RuleSetEntry> view = dataset.Entries as IList<RuleSetEntry> ?? dataset.Entries.ToList();
        Assert.True(view.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => view.Add(entries[0]));
    }

    [Fact]
    public void RuleSet_CanonicalHash_IsOrderIndependentSortedLines()
    {
        RuleSetEntry[] entries =
        [
            new RuleSetEntry(RuleType.DomainSuffix, "ads.example.test"),
            new RuleSetEntry(RuleType.IpCidr, "203.0.113.0/24"),
        ];
        string expected = DatasetMetadata.ComputeSha256Hex(
            new[] { "RULESET:DOMAIN-SUFFIX:ads.example.test", "RULESET:IP-CIDR:203.0.113.0/24" }.OrderBy(l => l, StringComparer.Ordinal));

        Assert.Equal(expected, RuleSetDataset.ComputeContentHash(entries));
        Assert.Equal(expected, RuleSetDataset.ComputeContentHash(entries.Reverse()));
        Assert.Equal(RuleType.IpCidr, RuleSetDataset.Create("order-test", "1", "unit test", "MIT", entries.Reverse()).Entries[0].Type);

        Assert.Throws<ArgumentNullException>(() => RuleSetDataset.ComputeContentHash(null!));
        Assert.Throws<RuleDatasetException>(() => RuleSetDataset.ComputeContentHash([null!]));
        Assert.Throws<ArgumentNullException>(() => RuleSetDataset.Create("x", "1", "s", "MIT", null!));
        Assert.Throws<RuleDatasetException>(() => RuleSetDataset.Create("x", "1", "s", "MIT", [null!]));
    }

    [Fact]
    public void RuleSet_TamperedMetadataOrEntries_FailIntegrityOnLoad()
    {
        DatasetMetadata tampered = new(BuiltinRuleSet.Metadata.Name, BuiltinRuleSet.Metadata.Version, BuiltinRuleSet.Metadata.Source, new string('0', 64), BuiltinRuleSet.Metadata.License);

        RuleDatasetException metadataException = Assert.Throws<RuleDatasetException>(() => new RuleSetDataset(tampered, BuiltinRuleSet.Entries));
        Assert.Contains("integrity", metadataException.Message);
        Assert.Contains("builtin-example", metadataException.Message);

        Assert.Throws<RuleDatasetException>(() => new RuleSetDataset(BuiltinRuleSet.Metadata, BuiltinRuleSet.Entries.Append(new RuleSetEntry(RuleType.DstPort, "53"))));
        Assert.Throws<RuleDatasetException>(() => new RuleSetDataset(BuiltinRuleSet.Metadata, BuiltinRuleSet.Entries.Take(1)));
        Assert.Throws<RuleDatasetException>(() => new RuleSetDataset(BuiltinRuleSet.Metadata, BuiltinRuleSet.Entries.Concat([null!])));

        Assert.Throws<ArgumentNullException>(() => new RuleSetDataset(null!, BuiltinRuleSet.Entries));
        Assert.Throws<ArgumentNullException>(() => new RuleSetDataset(BuiltinRuleSet.Metadata, null!));
    }

    [Theory]
    [InlineData(RuleType.Match, "x")]
    [InlineData(RuleType.GeoIp, "CN")]
    [InlineData(RuleType.GeoSite, "example")]
    [InlineData(RuleType.RuleSet, "builtin-example")]
    [InlineData((RuleType)999, "x")]
    public void RuleSetEntry_UnsupportedTypes_Throw(RuleType type, string value)
    {
        Assert.Throws<RuleDatasetException>(() => new RuleSetEntry(type, value));
    }

    [Theory]
    [InlineData(RuleType.Domain, ".example.test")]
    [InlineData(RuleType.Domain, "bad domain")]
    [InlineData(RuleType.DomainSuffix, "bad domain")]
    [InlineData(RuleType.DomainKeyword, "bad keyword")]
    [InlineData(RuleType.IpCidr, "2001:db8::/32")]
    [InlineData(RuleType.IpCidr, "203.0.113.0/33")]
    [InlineData(RuleType.IpCidr6, "203.0.113.0/24")]
    [InlineData(RuleType.IpCidr6, "2001:db8::/129")]
    [InlineData(RuleType.DstPort, "0")]
    [InlineData(RuleType.DstPort, "65536")]
    [InlineData(RuleType.DstPort, "abc")]
    [InlineData(RuleType.DstPort, "443/udp")]
    [InlineData(RuleType.ProcessName, "bad\nname")]
    [InlineData(RuleType.Domain, "")]
    [InlineData(RuleType.ProcessName, "   ")]
    public void RuleSetEntry_InvalidValue_Throws(RuleType type, string value)
    {
        Assert.Throws<RuleDatasetException>(() => new RuleSetEntry(type, value));
    }

    [Fact]
    public void RuleSetEntry_NullValue_AndOverlongProcess_Throw()
    {
        Assert.Throws<RuleDatasetException>(() => new RuleSetEntry(RuleType.Domain, null!));
        Assert.Throws<RuleDatasetException>(() => new RuleSetEntry(RuleType.ProcessName, null!));
        Assert.Throws<RuleDatasetException>(() => new RuleSetEntry(RuleType.ProcessName, new string('p', 261)));
        Assert.Equal(260, new RuleSetEntry(RuleType.ProcessName, new string('p', 260)).Value.Length);
    }

    // ----- Built-in datasets -----

    [Fact]
    public void BuiltIn_Datasets_HaveCompleteMetadataAndValidIntegrityHashes()
    {
        GeoIpDataset geoIp = Assert.Single(BuiltInDatasets.GeoIpDatasets);
        Assert.Equal("builtin-geoip", geoIp.Metadata.Name);
        Assert.Equal("1", geoIp.Metadata.Version);
        Assert.Equal("builtin:tsubasa-sharp/rules", geoIp.Metadata.Source);
        Assert.Equal("AGPL-3.0-only", geoIp.Metadata.License);
        Assert.True(DatasetMetadata.IsSha256Hex(geoIp.Metadata.Sha256));
        Assert.Equal(GeoIpDataset.ComputeContentHash(geoIp.Entries), geoIp.Metadata.Sha256);
        Assert.Equal(4, geoIp.Entries.Count);

        GeoSiteDataset geoSite = Assert.Single(BuiltInDatasets.GeoSiteDatasets);
        Assert.Equal("builtin-geosite", geoSite.Metadata.Name);
        Assert.Equal(BuiltInDatasets.Version, geoSite.Metadata.Version);
        Assert.Equal(BuiltInDatasets.Source, geoSite.Metadata.Source);
        Assert.Equal(BuiltInDatasets.License, geoSite.Metadata.License);
        Assert.Equal(GeoSiteDataset.ComputeContentHash(geoSite.Entries), geoSite.Metadata.Sha256);
        Assert.Equal(4, geoSite.Entries.Count);

        RuleSetDataset ruleSet = Assert.Single(BuiltInDatasets.RuleSets);
        Assert.Equal("builtin-example", ruleSet.Metadata.Name);
        Assert.Equal(BuiltInDatasets.Version, ruleSet.Metadata.Version);
        Assert.Equal(BuiltInDatasets.Source, ruleSet.Metadata.Source);
        Assert.Equal(BuiltInDatasets.License, ruleSet.Metadata.License);
        Assert.Equal(RuleSetDataset.ComputeContentHash(ruleSet.Entries), ruleSet.Metadata.Sha256);
        Assert.Equal(2, ruleSet.Entries.Count);
        Assert.Equal(RuleType.DomainSuffix, ruleSet.Entries[0].Type);
        Assert.Equal("ads.example.test", ruleSet.Entries[0].Value);
        Assert.Equal(RuleType.IpCidr, ruleSet.Entries[1].Type);
        Assert.Equal("203.0.113.0/24", ruleSet.Entries[1].Value);
    }

    [Fact]
    public void BuiltIn_Content_UsesDocumentationRangesAndReservedDomains()
    {
        GeoIpDataset geoIp = BuiltinGeoIp;
        Assert.True(geoIp.ContainsCountry("CN"));
        Assert.True(geoIp.ContainsCountry("US"));
        Assert.True(geoIp.ContainsCountry("DE"));
        Assert.True(geoIp.ContainsCountry("JP"));
        Assert.False(geoIp.ContainsCountry("FR"));
        Assert.True(geoIp.Matches("CN", IPAddress.Parse("203.0.113.5")));
        Assert.True(geoIp.Matches("US", IPAddress.Parse("198.51.100.7")));
        Assert.True(geoIp.Matches("DE", IPAddress.Parse("192.0.2.5")));
        Assert.True(geoIp.Matches("JP", IPAddress.Parse("2001:db8:1::1")));
        Assert.False(geoIp.Matches("US", IPAddress.Parse("203.0.113.5")));
        Assert.False(geoIp.Matches("CN", IPAddress.Parse("8.8.8.8")));
        Assert.All(geoIp.Entries, e => Assert.True(
            e.Cidr.Contains(IPAddress.Parse("203.0.113.5")) ||
            e.Cidr.Contains(IPAddress.Parse("198.51.100.7")) ||
            e.Cidr.Contains(IPAddress.Parse("192.0.2.5")) ||
            e.Cidr.Contains(IPAddress.Parse("2001:db8:1::1"))));

        GeoSiteDataset geoSite = BuiltinGeoSite;
        Assert.True(geoSite.ContainsSite("example"));
        Assert.True(geoSite.ContainsSite("ads"));
        Assert.True(geoSite.Matches("example", "example.test"));
        Assert.True(geoSite.Matches("example", "sub.example.org"));
        Assert.True(geoSite.Matches("example", "www.example-docs.test"));
        Assert.True(geoSite.Matches("ads", "banner.ads.example.test"));
        Assert.False(geoSite.Matches("ads", "badexample.test"));
        Assert.False(geoSite.Matches("example", "example.com"));
    }

    [Fact]
    public void BuiltIn_ListsAndEntries_AreReadOnly()
    {
        Assert.True(((ICollection<GeoIpDataset>)BuiltInDatasets.GeoIpDatasets).IsReadOnly);
        Assert.True(((ICollection<GeoSiteDataset>)BuiltInDatasets.GeoSiteDatasets).IsReadOnly);
        Assert.True(((ICollection<RuleSetDataset>)BuiltInDatasets.RuleSets).IsReadOnly);
        Assert.Throws<NotSupportedException>(() => ((IList<GeoIpDataset>)BuiltInDatasets.GeoIpDatasets).Add(BuiltinGeoIp));
        Assert.Throws<NotSupportedException>(() => ((IList<RuleSetDataset>)BuiltInDatasets.RuleSets).Clear());
        Assert.True(((ICollection<GeoIpEntry>)BuiltinGeoIp.Entries).IsReadOnly);
        Assert.True(((ICollection<GeoSiteEntry>)BuiltinGeoSite.Entries).IsReadOnly);
        Assert.True(((ICollection<RuleSetEntry>)BuiltinRuleSet.Entries).IsReadOnly);

        Assert.Equal("AGPL-3.0-only", BuiltInDatasets.License);
        Assert.Equal("builtin:tsubasa-sharp/rules", BuiltInDatasets.Source);
        Assert.Equal("1", BuiltInDatasets.Version);
    }

    // ----- Dataset validation at compile time -----

    [Fact]
    public void Compile_CustomDatasets_AreUsedAndMustHaveValidMetadata()
    {
        GeoIpDataset customGeoIp = GeoIpDataset.Create("custom-geoip", "7", "unit test", "MIT", [new GeoIpEntry("203.0.113.0/25", "zz")]);
        GeoSiteDataset customGeoSite = GeoSiteDataset.Create("custom-geosite", "7", "unit test", "MIT", [new GeoSiteEntry("shop", GeoSiteMatchKind.DomainSuffix, "shop.test")]);
        RuleSetDataset customRuleSet = RuleSetDataset.Create("custom-set", "7", "unit test", "MIT", [new RuleSetEntry(RuleType.DstPort, "8443")]);
        var options = new RuleEngineOptions
        {
            GeoIpDatasets = [customGeoIp],
            GeoSiteDatasets = [customGeoSite],
            RuleSets = [customRuleSet],
        };

        RuleEngine engine = TestEngines.Compile(
            "RULE GEOIP,ZZ,DIRECT\n" +
            "RULE GEOSITE,shop,DIRECT\n" +
            "RULE RULE-SET,custom-set,DIRECT\n" +
            "RULE MATCH,REJECT\n",
            options);

        RuleMatchResult geoIpHit = engine.Match(RuleMatchContext.FromIp(IPAddress.Parse("203.0.113.5")));
        Assert.Equal(MatchOutcome.Direct, geoIpHit.Outcome);
        Assert.Equal(0, geoIpHit.RuleIndex);

        RuleMatchResult geoIpMiss = engine.Match(RuleMatchContext.FromIp(IPAddress.Parse("203.0.113.200")));
        Assert.Equal(MatchOutcome.Reject, geoIpMiss.Outcome);
        Assert.Equal(3, geoIpMiss.RuleIndex);

        RuleMatchResult geoSetHit = engine.Match(RuleMatchContext.FromDomain("www.shop.test"));
        Assert.Equal(MatchOutcome.Direct, geoSetHit.Outcome);
        Assert.Equal(1, geoSetHit.RuleIndex);

        RuleMatchResult geoSetMiss = engine.Match(RuleMatchContext.FromDomain("www.example.test"));
        Assert.Equal(MatchOutcome.Reject, geoSetMiss.Outcome);
        Assert.Equal(3, geoSetMiss.RuleIndex);

        RuleMatchResult ruleSetHit = engine.Match(RuleMatchContext.FromDomain("x.test", port: 8443));
        Assert.Equal(MatchOutcome.Direct, ruleSetHit.Outcome);
        Assert.Equal(2, ruleSetHit.RuleIndex);
        Assert.Equal(MatchField.Port, ruleSetHit.MatchedField);
        Assert.Equal("8443", ruleSetHit.MatchedValue);

        // Default dataset names are not built in; referencing one reports a compile-time diagnostic.
        IReadOnlyList<RuleDiagnostic> unknown = TestEngines.Fail(
            "RULE GEOIP,CN,DIRECT\nRULE GEOSITE,example,DIRECT\nRULE RULE-SET,builtin-example,DIRECT\nRULE MATCH,REJECT\n",
            RuleErrorCodes.UnknownDataset,
            options);
        Assert.Equal([1, 2, 3], unknown.Select(d => d.Line));
        Assert.All(unknown, d => Assert.Equal(RuleErrorCodes.UnknownDataset, d.Code));
        Assert.Equal(12, unknown[0].Column);
        Assert.Equal(14, unknown[1].Column);
        Assert.Equal(15, unknown[2].Column);
    }

    [Fact]
    public void Compile_DuplicateDatasetNamesAcrossProviders_ReportsOptionsLevelDiagnostic()
    {
        RuleSetDataset clash = RuleSetDataset.Create("BUILTIN-GEOIP", "1", "unit test", "MIT", []);
        var options = new RuleEngineOptions { RuleSets = [clash] };

        IReadOnlyList<RuleDiagnostic> diagnostics = TestEngines.Fail("RULE MATCH,DIRECT\n", RuleErrorCodes.DuplicateDataset, options);

        RuleDiagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal((0, 0), (diagnostic.Line, diagnostic.Column));
        Assert.Equal(RuleErrorCodes.DuplicateDataset, diagnostic.Code);
        Assert.Contains("BUILTIN-GEOIP", diagnostic.Message);
    }

    [Fact]
    public void Compile_DuplicateDatasetNameWithinOneList_ReportsOptionsLevelDiagnostic()
    {
        GeoIpDataset first = BuiltinGeoIp;
        var options = new RuleEngineOptions { GeoIpDatasets = [first, first] };

        IReadOnlyList<RuleDiagnostic> diagnostics = TestEngines.Fail("RULE MATCH,DIRECT\n", RuleErrorCodes.DuplicateDataset, options);

        RuleDiagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal((0, 0), (diagnostic.Line, diagnostic.Column));
        Assert.Equal(RuleErrorCodes.DuplicateDataset, diagnostic.Code);
    }

    [Fact]
    public void Compile_NullDatasetListOrNullDatasetEntry_ReportsOptionsLevelInvalidDataset()
    {
        IReadOnlyList<RuleDiagnostic> nullList = TestEngines.Fail("RULE MATCH,DIRECT\n", RuleErrorCodes.InvalidDataset, new RuleEngineOptions { GeoIpDatasets = null! });
        RuleDiagnostic diagnostic = Assert.Single(nullList);
        Assert.Equal((0, 0), (diagnostic.Line, diagnostic.Column));
        Assert.Equal(RuleErrorCodes.InvalidDataset, diagnostic.Code);
        Assert.Contains("GeoIpDatasets", diagnostic.Message);

        IReadOnlyList<RuleDiagnostic> nullEntry = TestEngines.Fail("RULE MATCH,DIRECT\n", RuleErrorCodes.InvalidDataset, new RuleEngineOptions { RuleSets = [null!, BuiltinRuleSet] });
        RuleDiagnostic entryDiagnostic = Assert.Single(nullEntry);
        Assert.Equal((0, 0), (entryDiagnostic.Line, entryDiagnostic.Column));
        Assert.Equal(RuleErrorCodes.InvalidDataset, entryDiagnostic.Code);
        Assert.Contains("RuleSets[0]", entryDiagnostic.Message);

        // The valid remaining dataset in the list is still usable for validation of other rules.
        IReadOnlyList<RuleDiagnostic> mixed = TestEngines.Fail("RULE RULE-SET,builtin-example,DIRECT\nRULE MATCH,DIRECT\n", RuleErrorCodes.InvalidDataset, new RuleEngineOptions { RuleSets = [null!, BuiltinRuleSet] });
        Assert.Single(mixed);
    }

    [Fact]
    public void Compile_WithoutOptions_UsesBuiltInDatasets()
    {
        RuleEngine engine = TestEngines.Compile("RULE GEOIP,CN,DIRECT\nRULE GEOSITE,example,DIRECT\nRULE RULE-SET,builtin-example,DIRECT\nRULE MATCH,REJECT\n");

        Assert.Equal(MatchOutcome.Direct, engine.Match(RuleMatchContext.FromIp(IPAddress.Parse("203.0.113.5"))).Outcome);
        Assert.Equal(MatchOutcome.Direct, engine.Match(RuleMatchContext.FromDomain("example.test")).Outcome);
        Assert.Equal(MatchOutcome.Direct, engine.Match(RuleMatchContext.FromDomain("x.ads.example.test")).Outcome);
        Assert.Equal(MatchOutcome.Reject, engine.Match(RuleMatchContext.FromDomain("other.test")).Outcome);
    }
}
