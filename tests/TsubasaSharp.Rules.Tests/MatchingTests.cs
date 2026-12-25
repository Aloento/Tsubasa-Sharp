namespace TsubasaSharp.Rules.Tests;

public sealed class MatchingTests
{
    private const string GroupLine = "GROUP g type=manual nodes=n1,n2 selected=n1\n";

    private static RuleMatchResult Run(string source, RuleMatchContext context, RuleRuntimeState? runtime = null, RuleEngineOptions? options = null)
    {
        RuleEngine engine = TestEngines.Compile(source, options);
        RuleMatchResult result = engine.Match(context, RoutingMode.Rule, runtime);
        Assert.Equal(RoutingMode.Rule, result.Mode);
        return result;
    }

    [Fact]
    public void Domain_ExactMatch_IsCaseInsensitiveAndIgnoresTrailingDots()
    {
        const string source = "RULE DOMAIN,Example.Test.,DIRECT\nRULE MATCH,REJECT\n";

        RuleMatchResult hit = Run(source, RuleMatchContext.FromDomain("EXAMPLE.TEST.."));
        Assert.Equal(MatchOutcome.Direct, hit.Outcome);
        Assert.True(hit.Available);
        Assert.Equal(MatchKind.Rule, hit.Kind);
        Assert.Equal(0, hit.RuleIndex);
        Assert.Equal(RuleType.Domain, hit.RuleType);
        Assert.Equal("example.test", hit.RuleValue);
        Assert.Equal("RULE DOMAIN,Example.Test.,DIRECT", hit.RawRule);
        Assert.Equal(RuleAction.Direct, hit.RuleAction);
        Assert.Equal(RuleAction.Direct, hit.Action);
        Assert.Null(hit.Group);
        Assert.Null(hit.ChosenNode);
        Assert.Null(hit.Selection);
        Assert.Equal(MatchField.Domain, hit.MatchedField);
        Assert.Equal("example.test", hit.MatchedValue);
        Assert.Empty(hit.Skipped);
        Assert.Equal(DestinationScope.Unknown, hit.Scope);
        Assert.False(hit.ProtectedOverride);
        Assert.False(hit.PrivateDefault);
        Assert.False(string.IsNullOrWhiteSpace(hit.Reason));

        foreach (string negative in new[] { "www.example.test", "example.test.evil", "badexample.test", "example.testing" })
        {
            RuleMatchResult miss = Run(source, RuleMatchContext.FromDomain(negative));
            Assert.Equal(MatchOutcome.Reject, miss.Outcome);
            Assert.Equal(1, miss.RuleIndex);
            Assert.Equal(RuleType.Match, miss.RuleType);
            Assert.Null(miss.MatchedField);
            Assert.Null(miss.MatchedValue);
            Assert.Equal("RULE MATCH,REJECT", miss.RawRule);
        }
    }

    [Theory]
    [InlineData("example.com", true)]
    [InlineData("www.example.com", true)]
    [InlineData("a.b.EXAMPLE.COM.", true)]
    [InlineData("badexample.com", false)]
    [InlineData("example.com.evil.test", false)]
    [InlineData("notexample.com", false)]
    [InlineData("example.co", false)]
    [InlineData("EXAMPLE.COM", true)]
    public void DomainSuffix_MatchesSelfAndDotBoundarySubdomainsOnly(string domain, bool shouldMatch)
    {
        const string source = "RULE DOMAIN-SUFFIX,example.com,DIRECT\nRULE MATCH,REJECT\n";

        RuleMatchResult result = Run(source, RuleMatchContext.FromDomain(domain));

        if (shouldMatch)
        {
            Assert.Equal(MatchOutcome.Direct, result.Outcome);
            Assert.Equal(0, result.RuleIndex);
            Assert.Equal(MatchField.Domain, result.MatchedField);
            Assert.Equal(domain.TrimEnd('.').ToLowerInvariant(), result.MatchedValue);
        }
        else
        {
            Assert.Equal(MatchOutcome.Reject, result.Outcome);
            Assert.Equal(1, result.RuleIndex);
        }
    }

    [Fact]
    public void DomainSuffix_AcceptsLeadingDotInSourceAndNormalizesIt()
    {
        const string source = "RULE DOMAIN-SUFFIX,.Example.COM,DIRECT\nRULE MATCH,REJECT\n";

        RuleEngine engine = TestEngines.Compile(source);

        Assert.Equal("example.com", engine.Rules[0].Value);
        Assert.Equal(MatchOutcome.Direct, engine.Match(RuleMatchContext.FromDomain("sub.example.com")).Outcome);
        Assert.Equal(MatchOutcome.Reject, engine.Match(RuleMatchContext.FromDomain("badexample.com")).Outcome);
    }

    [Theory]
    [InlineData("my-docs.example", true)]
    [InlineData("DOCS.EXAMPLE.TEST", true)]
    [InlineData("example.test", false)]
    [InlineData("doc.example", false)]
    public void DomainKeyword_MatchesCaseInsensitiveSubstring(string domain, bool shouldMatch)
    {
        const string source = "RULE DOMAIN-KEYWORD,docs,DIRECT\nRULE MATCH,REJECT\n";

        RuleMatchResult result = Run(source, RuleMatchContext.FromDomain(domain));

        Assert.Equal(shouldMatch ? MatchOutcome.Direct : MatchOutcome.Reject, result.Outcome);
        if (shouldMatch)
        {
            Assert.Equal(MatchField.Domain, result.MatchedField);
            Assert.Equal("docs", result.RuleValue);
        }
    }

    [Theory]
    [InlineData("203.0.113.128", true)]
    [InlineData("203.0.113.129", true)]
    [InlineData("203.0.113.255", true)]
    [InlineData("203.0.113.127", false)]
    [InlineData("203.0.112.255", false)]
    [InlineData("203.0.114.0", false)]
    [InlineData("192.0.2.1", false)]
    public void IpCidr_RespectsIPv4PrefixBoundaries(string address, bool shouldMatch)
    {
        const string source = "RULE IP-CIDR,203.0.113.128/25,DIRECT\nRULE MATCH,REJECT\n";

        RuleMatchResult result = Run(source, RuleMatchContext.FromIp(IPAddress.Parse(address)));

        Assert.Equal(shouldMatch ? MatchOutcome.Direct : MatchOutcome.Reject, result.Outcome);
        if (shouldMatch)
        {
            Assert.Equal(0, result.RuleIndex);
            Assert.Equal(MatchField.IpAddress, result.MatchedField);
            Assert.Equal(address, result.MatchedValue);
        }
    }

    [Fact]
    public void IpCidr_HostBitsInSourceAreCleared_AndSlash32MatchesExactly()
    {
        RuleEngine hostBits = TestEngines.Compile("RULE IP-CIDR,203.0.113.7/24,DIRECT\nRULE MATCH,REJECT\n");
        Assert.Equal("203.0.113.0/24", hostBits.Rules[0].Value);
        Assert.Equal("203.0.113.0/24", hostBits.Rules[0].Cidr!.ToString());
        Assert.Equal(MatchOutcome.Direct, hostBits.Match(RuleMatchContext.FromIp(IPAddress.Parse("203.0.113.7"))).Outcome);

        RuleEngine single = TestEngines.Compile("RULE IP-CIDR,203.0.113.7/32,DIRECT\nRULE MATCH,REJECT\n");
        Assert.Equal(MatchOutcome.Direct, single.Match(RuleMatchContext.FromIp(IPAddress.Parse("203.0.113.7"))).Outcome);
        Assert.Equal(MatchOutcome.Reject, single.Match(RuleMatchContext.FromIp(IPAddress.Parse("203.0.113.6"))).Outcome);
    }

    [Fact]
    public void IpCidr_UnwrapsIPv4MappedIPv6_AndDoesNotMatchOtherAddressFamily()
    {
        const string source = "RULE IP-CIDR,203.0.113.0/24,DIRECT\nRULE MATCH,REJECT\n";

        RuleMatchResult mapped = Run(source, RuleMatchContext.FromIp(IPAddress.Parse("::ffff:203.0.113.200")));
        Assert.Equal(MatchOutcome.Direct, mapped.Outcome);
        Assert.Equal("203.0.113.200", mapped.MatchedValue);

        RuleMatchResult ipv6 = Run(source, RuleMatchContext.FromIp(IPAddress.Parse("2001:db8::1")));
        Assert.Equal(MatchOutcome.Reject, ipv6.Outcome);
        Assert.Equal(1, ipv6.RuleIndex);
    }

    [Theory]
    [InlineData("2001:db8:1::1", true)]
    [InlineData("2001:db8:1:ffff:ffff:ffff:ffff:ffff", true)]
    [InlineData("2001:db8:2::1", false)]
    [InlineData("2001:db8:0:ffff::1", false)]
    [InlineData("2001:db7:1::1", false)]
    public void IpCidr6_RespectsIPv6PrefixBoundaries(string address, bool shouldMatch)
    {
        const string source = "RULE IP-CIDR6,2001:db8:1::/48,DIRECT\nRULE MATCH,REJECT\n";

        RuleMatchResult result = Run(source, RuleMatchContext.FromIp(IPAddress.Parse(address)));

        Assert.Equal(shouldMatch ? MatchOutcome.Direct : MatchOutcome.Reject, result.Outcome);
        if (shouldMatch)
        {
            Assert.Equal(RuleType.IpCidr6, result.RuleType);
            Assert.Equal(MatchField.IpAddress, result.MatchedField);
        }
    }

    [Fact]
    public void IpCidr6_DoesNotMatchIPv4_AndScopeIdIsStripped()
    {
        const string source = "RULE IP-CIDR6,2001:db8:1::/48,DIRECT\nRULE MATCH,REJECT\n";

        RuleMatchResult ipv4 = Run(source, RuleMatchContext.FromIp(IPAddress.Parse("203.0.113.5")));
        Assert.Equal(MatchOutcome.Reject, ipv4.Outcome);

        RuleMatchResult scoped = Run(source, RuleMatchContext.FromIp(IPAddress.Parse("2001:db8:1::1%5")));
        Assert.Equal(MatchOutcome.Direct, scoped.Outcome);
        Assert.Equal("2001:db8:1::1", scoped.MatchedValue);
    }

    [Fact]
    public void DstPort_MatchesExactPort_AndSkipsWhenPortUnknown()
    {
        const string source = "RULE DST-PORT,443,REJECT\nRULE MATCH,DIRECT\n";

        RuleMatchResult hit = Run(source, RuleMatchContext.FromDomain("example.test", port: 443));
        Assert.Equal(MatchOutcome.Reject, hit.Outcome);
        Assert.Equal(0, hit.RuleIndex);
        Assert.Equal(MatchField.Port, hit.MatchedField);
        Assert.Equal("443", hit.MatchedValue);
        Assert.Equal(RuleAction.Reject, hit.Action);

        RuleMatchResult otherPort = Run(source, RuleMatchContext.FromDomain("example.test", port: 80));
        Assert.Equal(MatchOutcome.Direct, otherPort.Outcome);
        Assert.Equal(1, otherPort.RuleIndex);
        Assert.Empty(otherPort.Skipped);

        RuleMatchResult unknownPort = Run(source, RuleMatchContext.FromDomain("example.test"));
        Assert.Equal(MatchOutcome.Direct, unknownPort.Outcome);
        Assert.Equal(1, unknownPort.RuleIndex);
        SkippedRule skipped = Assert.Single(unknownPort.Skipped);
        Assert.Equal(0, skipped.RuleIndex);
        Assert.Equal(RuleType.DstPort, skipped.RuleType);
        Assert.Equal("443", skipped.Value);
        Assert.Equal("RULE DST-PORT,443,REJECT", skipped.RawRule);
        Assert.Contains("port", skipped.Reason);
    }

    [Fact]
    public void DstPort_AcceptsBoundaryPorts1And65535()
    {
        RuleEngine engine = TestEngines.Compile("RULE DST-PORT,1,DIRECT\nRULE DST-PORT,65535,DIRECT\nRULE MATCH,REJECT\n");

        Assert.Equal(0, engine.Match(RuleMatchContext.FromDomain("example.test", port: 1)).RuleIndex);
        Assert.Equal(1, engine.Match(RuleMatchContext.FromDomain("example.test", port: 65535)).RuleIndex);
        Assert.Equal(2, engine.Match(RuleMatchContext.FromDomain("example.test", port: 65534)).RuleIndex);
    }

    [Theory]
    [InlineData("CURL.EXE", true)]
    [InlineData("curl.exe", true)]
    [InlineData(" curl.exe ", true)]
    [InlineData("curl", false)]
    [InlineData("my-curl.exe", false)]
    [InlineData("curl.exe.pid", false)]
    public void ProcessName_IsExactAndCaseInsensitive(string processName, bool shouldMatch)
    {
        const string source = "RULE PROCESS-NAME,curl.exe,REJECT\nRULE MATCH,DIRECT\n";

        RuleMatchResult result = Run(source, RuleMatchContext.FromDomain("example.test", processName: processName));

        Assert.Equal(shouldMatch ? MatchOutcome.Reject : MatchOutcome.Direct, result.Outcome);
        if (shouldMatch)
        {
            Assert.Equal(0, result.RuleIndex);
            Assert.Equal(MatchField.ProcessName, result.MatchedField);
            Assert.Equal("curl.exe", result.MatchedValue);
        }
        else
        {
            Assert.Equal(1, result.RuleIndex);
        }
    }

    [Fact]
    public void ProcessName_UnknownProcess_NeverMatchesAsDirect()
    {
        const string source = "RULE PROCESS-NAME,svchost.exe,DIRECT\nRULE MATCH,REJECT\n";

        foreach (RuleMatchContext context in new[]
        {
            RuleMatchContext.FromIp(IPAddress.Parse("203.0.113.5")),
            RuleMatchContext.FromDomain("example.test", processName: "   "),
        })
        {
            RuleMatchResult result = Run(source, context);

            Assert.Equal(MatchOutcome.Reject, result.Outcome);
            Assert.Equal(1, result.RuleIndex);
            Assert.Equal(RuleAction.Reject, result.Action);
            SkippedRule skipped = Assert.Single(result.Skipped);
            Assert.Equal(0, skipped.RuleIndex);
            Assert.Equal(RuleType.ProcessName, skipped.RuleType);
            Assert.Contains("process", skipped.Reason);
        }
    }

    [Fact]
    public void FirstMatchWins_AndLaterMoreSpecificRulesAreNotConsulted()
    {
        const string source =
            GroupLine +
            "RULE DOMAIN-SUFFIX,example.com,REJECT\n" +
            "RULE DOMAIN,api.example.com,DIRECT\n" +
            "RULE MATCH,PROXY(g)\n";

        RuleMatchResult result = Run(source, RuleMatchContext.FromDomain("api.example.com"));

        Assert.Equal(MatchOutcome.Reject, result.Outcome);
        Assert.Equal(0, result.RuleIndex);
        Assert.Equal(RuleType.DomainSuffix, result.RuleType);
        Assert.Equal("RULE DOMAIN-SUFFIX,example.com,REJECT", result.RawRule);
        Assert.Equal("api.example.com", result.MatchedValue);
        Assert.Empty(result.Skipped);
        Assert.Null(result.Group);
        Assert.Null(result.ChosenNode);
    }

    [Fact]
    public void NoResolve_DomainOnlyFlowSkipsIpRule_RecordsReason_AndContinues()
    {
        const string source =
            GroupLine +
            "RULE IP-CIDR,203.0.113.0/24,DIRECT,no-resolve\n" +
            "RULE DOMAIN,example.test,REJECT\n" +
            "RULE MATCH,PROXY(g)\n";

        RuleMatchResult rejected = Run(source, RuleMatchContext.FromDomain("example.test"));
        Assert.Equal(MatchOutcome.Reject, rejected.Outcome);
        Assert.Equal(1, rejected.RuleIndex);
        Assert.Equal("example.test", rejected.MatchedValue);
        SkippedRule skipped = Assert.Single(rejected.Skipped);
        Assert.Equal(0, skipped.RuleIndex);
        Assert.Equal("RULE IP-CIDR,203.0.113.0/24,DIRECT,no-resolve", skipped.RawRule);
        Assert.Equal(RuleType.IpCidr, skipped.RuleType);
        Assert.Equal("203.0.113.0/24", skipped.Value);
        Assert.StartsWith("no-resolve:", skipped.Reason, StringComparison.Ordinal);
        Assert.Contains("unknown", skipped.Reason);
        Assert.Equal(MatchOutcome.Reject, rejected.Outcome);

        RuleMatchResult proxied = Run(source, RuleMatchContext.FromDomain("other.test"));
        Assert.Equal(MatchOutcome.Proxy, proxied.Outcome);
        Assert.Equal(2, proxied.RuleIndex);
        Assert.Equal("g", proxied.Group);
        Assert.Equal("n1", proxied.ChosenNode);
        Assert.Null(proxied.MatchedField);
        Assert.Null(proxied.MatchedValue);
        Assert.Equal(0, Assert.Single(proxied.Skipped).RuleIndex);

        RuleMatchResult resolved = Run(source, RuleMatchContext.FromDomain("example.test").WithResolvedIp(IPAddress.Parse("203.0.113.9")));
        Assert.Equal(MatchOutcome.Direct, resolved.Outcome);
        Assert.Equal(0, resolved.RuleIndex);
        Assert.Equal(MatchField.IpAddress, resolved.MatchedField);
        Assert.Equal("203.0.113.9", resolved.MatchedValue);
        Assert.Empty(resolved.Skipped);
    }

    [Fact]
    public void IpRuleWithoutNoResolve_IsAlsoSkippedWhenIpUnknown_NeverTriggersResolution()
    {
        const string source = "RULE IP-CIDR,203.0.113.0/24,DIRECT\nRULE MATCH,REJECT\n";

        RuleMatchResult result = Run(source, RuleMatchContext.FromDomain("example.test"));

        Assert.Equal(MatchOutcome.Reject, result.Outcome);
        Assert.Equal(1, result.RuleIndex);
        SkippedRule skipped = Assert.Single(result.Skipped);
        Assert.False(skipped.Reason.StartsWith("no-resolve:", StringComparison.Ordinal));
        Assert.Contains("never resolves DNS", skipped.Reason);
        Assert.Equal(DestinationScope.Unknown, result.Scope);
        Assert.False(result.ProtectedOverride);
    }

    [Fact]
    public void IpRuleWithNoResolve_StillEvaluatesWhenIpIsActuallyKnown()
    {
        const string source = "RULE IP-CIDR,203.0.113.0/24,DIRECT,no-resolve\nRULE MATCH,REJECT\n";

        RuleMatchResult result = Run(source, RuleMatchContext.FromIp(IPAddress.Parse("203.0.113.9")));

        Assert.Equal(MatchOutcome.Direct, result.Outcome);
        Assert.Equal(0, result.RuleIndex);
        Assert.Empty(result.Skipped);
    }

    [Fact]
    public void AllMissingMaterials_SkipOnlyTheirOwnRules_AndMatchedFieldIsNormalizedValue()
    {
        const string source =
            "RULE DOMAIN,example.test,DIRECT\n" +
            "RULE IP-CIDR,203.0.113.0/24,DIRECT\n" +
            "RULE DST-PORT,443,DIRECT\n" +
            "RULE PROCESS-NAME,curl.exe,DIRECT\n" +
            "RULE MATCH,DIRECT\n";

        RuleMatchResult result = Run(source, new RuleMatchContext());

        Assert.Equal(MatchOutcome.Direct, result.Outcome);
        Assert.Equal(4, result.RuleIndex);
        Assert.Equal(4, result.Skipped.Count);
        Assert.Equal([0, 1, 2, 3], result.Skipped.Select(s => s.RuleIndex));
        Assert.Equal(["domain is unknown", "destination IP is unknown; the engine never resolves DNS", "destination port is unknown", "process name is unknown"], result.Skipped.Select(s => s.Reason));
    }

    [Fact]
    public void GeoIp_MatchesCountryViaBuiltInDataset()
    {
        const string source =
            GroupLine +
            "RULE GEOIP,CN,DIRECT\n" +
            "RULE GEOIP,JP,PROXY(g)\n" +
            "RULE MATCH,REJECT\n";

        RuleMatchResult regional = Run(source, RuleMatchContext.FromIp(IPAddress.Parse("203.0.113.5")));
        Assert.Equal(MatchOutcome.Direct, regional.Outcome);
        Assert.Equal(0, regional.RuleIndex);
        Assert.Equal(RuleType.GeoIp, regional.RuleType);
        Assert.Equal("CN", regional.RuleValue);
        Assert.Equal(MatchField.IpAddress, regional.MatchedField);
        Assert.Equal("203.0.113.5", regional.MatchedValue);

        RuleMatchResult japan = Run(source, RuleMatchContext.FromIp(IPAddress.Parse("2001:db8:1::1")));
        Assert.Equal(MatchOutcome.Proxy, japan.Outcome);
        Assert.Equal(1, japan.RuleIndex);
        Assert.Equal("JP", japan.RuleValue);
        Assert.Equal("n1", japan.ChosenNode);

        RuleMatchResult us = Run(source, RuleMatchContext.FromIp(IPAddress.Parse("198.51.100.7")));
        Assert.Equal(MatchOutcome.Reject, us.Outcome);
        Assert.Equal(2, us.RuleIndex);

        RuleMatchResult mapped = Run(source, RuleMatchContext.FromIp(IPAddress.Parse("::ffff:203.0.113.5")));
        Assert.Equal(MatchOutcome.Direct, mapped.Outcome);
        Assert.Equal("203.0.113.5", mapped.MatchedValue);

        RuleMatchResult domainOnly = Run(source, RuleMatchContext.FromDomain("example.test"));
        Assert.Equal(MatchOutcome.Reject, domainOnly.Outcome);
        Assert.Equal(2, domainOnly.RuleIndex);
        Assert.Equal(2, domainOnly.Skipped.Count);
        Assert.All(domainOnly.Skipped, s => Assert.Contains("destination IP is unknown", s.Reason));
    }

    [Fact]
    public void GeoIp_WithNoResolve_RecordsNoResolveSkipBeforeMatch()
    {
        const string source = "RULE GEOIP,CN,DIRECT,no-resolve\nRULE MATCH,REJECT\n";

        RuleMatchResult result = Run(source, RuleMatchContext.FromDomain("example.test"));

        Assert.Equal(1, result.RuleIndex);
        Assert.Equal(MatchOutcome.Reject, result.Outcome);
        SkippedRule skipped = Assert.Single(result.Skipped);
        Assert.Equal(RuleType.GeoIp, skipped.RuleType);
        Assert.StartsWith("no-resolve:", skipped.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void GeoIp_CustomDataset_IsUsedWithPrefixBoundaries()
    {
        GeoIpDataset custom = GeoIpDataset.Create("custom-geoip", "7", "test fixture", "MIT", [
            new GeoIpEntry("203.0.113.0/25", "zz"),
        ]);
        var options = new RuleEngineOptions { GeoIpDatasets = [custom] };
        const string source = "RULE GEOIP,ZZ,DIRECT\nRULE MATCH,REJECT\n";

        Assert.Equal(MatchOutcome.Direct, Run(source, RuleMatchContext.FromIp(IPAddress.Parse("203.0.113.10")), options: options).Outcome);
        Assert.Equal(MatchOutcome.Direct, Run(source, RuleMatchContext.FromIp(IPAddress.Parse("203.0.113.127")), options: options).Outcome);
        Assert.Equal(MatchOutcome.Reject, Run(source, RuleMatchContext.FromIp(IPAddress.Parse("203.0.113.128")), options: options).Outcome);
        Assert.Equal("ZZ", TestEngines.Compile(source, options).Rules[0].Value);
    }

    [Fact]
    public void GeoSite_MatchesDomainSuffixKeywordAndSiteBoundaries()
    {
        const string source =
            "RULE GEOSITE,example,DIRECT\n" +
            "RULE GEOSITE,ads,REJECT\n" +
            "RULE MATCH,REJECT\n";

        RuleMatchResult exact = Run(source, RuleMatchContext.FromDomain("EXAMPLE.TEST."));
        Assert.Equal(MatchOutcome.Direct, exact.Outcome);
        Assert.Equal(0, exact.RuleIndex);
        Assert.Equal(RuleType.GeoSite, exact.RuleType);
        Assert.Equal("example", exact.RuleValue);
        Assert.Equal(MatchField.Domain, exact.MatchedField);
        Assert.Equal("example.test", exact.MatchedValue);

        Assert.Equal(0, Run(source, RuleMatchContext.FromDomain("sub.EXAMPLE.org.")).RuleIndex);
        Assert.Equal(0, Run(source, RuleMatchContext.FromDomain("my-example-docs.test")).RuleIndex);

        RuleMatchResult ads = Run(source, RuleMatchContext.FromDomain("x.ads.example.test"));
        Assert.Equal(MatchOutcome.Reject, ads.Outcome);
        Assert.Equal(1, ads.RuleIndex);
        Assert.Equal("ads", ads.RuleValue);
        Assert.Equal("x.ads.example.test", ads.MatchedValue);

        Assert.Equal(1, Run(source, RuleMatchContext.FromDomain("ads.example.test")).RuleIndex);

        RuleMatchResult suffixBoundary = Run(source, RuleMatchContext.FromDomain("badexample.org"));
        Assert.Equal(2, suffixBoundary.RuleIndex);
        Assert.Empty(suffixBoundary.Skipped);

        RuleMatchResult ipOnly = Run(source, RuleMatchContext.FromIp(IPAddress.Parse("203.0.113.5")));
        Assert.Equal(2, ipOnly.RuleIndex);
        Assert.Equal(2, ipOnly.Skipped.Count);
        Assert.All(ipOnly.Skipped, s => Assert.Equal("domain is unknown", s.Reason));
    }

    [Fact]
    public void GeoSite_IsSiteScoped()
    {
        const string source = "RULE GEOSITE,example,DIRECT\nRULE MATCH,REJECT\n";

        RuleMatchResult result = Run(source, RuleMatchContext.FromDomain("x.ads.example.test"));

        Assert.Equal(MatchOutcome.Reject, result.Outcome);
        Assert.Equal(1, result.RuleIndex);
        Assert.Empty(result.Skipped);
    }

    [Fact]
    public void RuleSet_MatchesEntriesInDatasetOrder_AndReportsConcreteField()
    {
        const string source =
            GroupLine +
            "RULE RULE-SET,builtin-example,PROXY(g),no-resolve\n" +
            "RULE MATCH,REJECT\n";

        RuleMatchResult domain = Run(source, RuleMatchContext.FromDomain("x.ads.example.test"));
        Assert.Equal(MatchOutcome.Proxy, domain.Outcome);
        Assert.Equal(0, domain.RuleIndex);
        Assert.Equal(RuleType.RuleSet, domain.RuleType);
        Assert.Equal("builtin-example", domain.RuleValue);
        Assert.Equal(MatchField.Domain, domain.MatchedField);
        Assert.Equal("x.ads.example.test", domain.MatchedValue);
        Assert.Equal("g", domain.Group);
        Assert.Equal("n1", domain.ChosenNode);
        Assert.Empty(domain.Skipped);

        RuleMatchResult ip = Run(source, RuleMatchContext.FromIp(IPAddress.Parse("203.0.113.77")));
        Assert.Equal(MatchOutcome.Proxy, ip.Outcome);
        Assert.Equal(0, ip.RuleIndex);
        Assert.Equal(MatchField.IpAddress, ip.MatchedField);
        Assert.Equal("203.0.113.77", ip.MatchedValue);

        RuleMatchResult cache = Run(source, RuleMatchContext.FromDomain("other.test"));
        Assert.Equal(MatchOutcome.Reject, cache.Outcome);
        Assert.Equal(1, cache.RuleIndex);
        SkippedRule skipped = Assert.Single(cache.Skipped);
        Assert.Equal(0, skipped.RuleIndex);
        Assert.Equal(RuleType.RuleSet, skipped.RuleType);
        Assert.Equal("builtin-example", skipped.Value);
        Assert.StartsWith("RULE-SET 'builtin-example': no-resolve:", skipped.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void RuleSet_PartiallyEvaluatedWithoutMatch_IsSkippedWithDatasetQualifiedReason()
    {
        const string source =
            "RULE RULE-SET,builtin-example,DIRECT\n" +
            "RULE MATCH,REJECT\n";

        RuleMatchResult ipOnly = Run(source, RuleMatchContext.FromIp(IPAddress.Parse("198.51.100.77")));
        Assert.Equal(MatchOutcome.Reject, ipOnly.Outcome);
        Assert.Equal(1, ipOnly.RuleIndex);
        SkippedRule skipped = Assert.Single(ipOnly.Skipped);
        Assert.Equal("RULE-SET 'builtin-example': domain is unknown", skipped.Reason);

        RuleMatchResult domainOnly = Run(source, RuleMatchContext.FromDomain("other.test"));
        Assert.Equal(1, domainOnly.RuleIndex);
        string reason = Assert.Single(domainOnly.Skipped).Reason;
        Assert.StartsWith("RULE-SET 'builtin-example': destination IP is unknown", reason, StringComparison.Ordinal);
        Assert.DoesNotContain("no-resolve", reason);

        RuleMatchResult fullyEvaluated = Run(source, RuleMatchContext.FromDomain("other.test").WithResolvedIp(IPAddress.Parse("198.51.100.3")));
        Assert.Equal(MatchOutcome.Reject, fullyEvaluated.Outcome);
        Assert.Equal(1, fullyEvaluated.RuleIndex);
        Assert.Empty(fullyEvaluated.Skipped);
    }

    [Fact]
    public void RuleSet_DatasetNameLookupIsCaseInsensitive_AndRuleValueKeepsSourceCase()
    {
        const string source = "RULE RULE-SET,BUILTIN-EXAMPLE,REJECT\nRULE MATCH,DIRECT\n";

        RuleEngine engine = TestEngines.Compile(source);

        Assert.Equal("BUILTIN-EXAMPLE", engine.Rules[0].Value);
        RuleMatchResult hit = engine.Match(RuleMatchContext.FromIp(IPAddress.Parse("203.0.113.5")));
        Assert.Equal(MatchOutcome.Reject, hit.Outcome);
        Assert.Equal(0, hit.RuleIndex);
        Assert.Equal(MatchField.IpAddress, hit.MatchedField);
        Assert.Equal("BUILTIN-EXAMPLE", hit.RuleValue);
    }

    [Fact]
    public void RuleSet_NoResolveOnOuterRule_PropagatesToIpEntries()
    {
        const string source = "RULE RULE-SET,builtin-example,DIRECT,no-resolve\nRULE MATCH,REJECT\n";

        RuleMatchResult result = Run(source, RuleMatchContext.FromDomain("other.test"));

        SkippedRule skipped = Assert.Single(result.Skipped);
        Assert.Contains("RULE-SET 'builtin-example': no-resolve:", skipped.Reason, StringComparison.Ordinal);
        Assert.Contains("destination IP is unknown", skipped.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ProxyRuleHit_ExplainsRuleGroupSelectionAndChosenNode()
    {
        const string source =
            GroupLine +
            "RULE DOMAIN,example.test,PROXY(g)\n" +
            "RULE MATCH,REJECT\n";

        RuleMatchResult result = Run(source, RuleMatchContext.FromDomain("Example.Test.", port: 443));

        Assert.Equal(MatchKind.Rule, result.Kind);
        Assert.Equal(MatchOutcome.Proxy, result.Outcome);
        Assert.True(result.Available);
        Assert.Equal(0, result.RuleIndex);
        Assert.Equal("RULE DOMAIN,example.test,PROXY(g)", result.RawRule);
        Assert.Equal(RuleType.Domain, result.RuleType);
        Assert.Equal("example.test", result.RuleValue);
        Assert.Equal(RuleAction.Proxy("g"), result.RuleAction);
        Assert.Equal(RuleAction.Proxy("g"), result.Action);
        Assert.Equal("g", result.Group);
        Assert.Equal("n1", result.ChosenNode);
        Assert.NotNull(result.Selection);
        Assert.Equal(GroupSelectionStatus.Selected, result.Selection!.Status);
        Assert.Equal("n1", result.Selection.ChosenNode);
        Assert.Equal("g", result.Selection.GroupName);
        Assert.Equal(ProxyGroupType.Manual, result.Selection.GroupType);
        Assert.Equal(MatchField.Domain, result.MatchedField);
        Assert.Equal("example.test", result.MatchedValue);
        Assert.Empty(result.Skipped);
        Assert.Equal(DestinationScope.Unknown, result.Scope);
        Assert.False(result.ProtectedOverride);
        Assert.False(result.PrivateDefault);
        Assert.Contains("RULE DOMAIN,example.test,PROXY(g)", result.Reason);
        Assert.Contains("n1", result.Reason);
        Assert.Contains(result.Selection.Candidates, c => c.Node == "n1" && c.Eligible && c.Note.Length > 0);
    }

    [Fact]
    public void MissingDomain_SkipsDomainRulesBeforeIpRuleMatches()
    {
        const string source =
            "RULE DOMAIN,example.test,DIRECT\n" +
            "RULE IP-CIDR,203.0.113.0/24,REJECT\n" +
            "RULE MATCH,DIRECT\n";

        RuleMatchResult result = Run(source, RuleMatchContext.FromIp(IPAddress.Parse("203.0.113.5")));

        Assert.Equal(1, result.RuleIndex);
        Assert.Equal(MatchOutcome.Reject, result.Outcome);
        Assert.Equal(MatchField.IpAddress, result.MatchedField);
        Assert.Equal("203.0.113.5", result.MatchedValue);
        SkippedRule skipped = Assert.Single(result.Skipped);
        Assert.Equal(0, skipped.RuleIndex);
        Assert.Equal(RuleType.Domain, skipped.RuleType);
        Assert.Equal("example.test", skipped.Value);
        Assert.Equal("domain is unknown", skipped.Reason);
    }

    [Fact]
    public void GroupThatIsUnavailable_FailsClosedAndNeverBecomesDirect()
    {
        const string source = "GROUP g type=latency nodes=n1,n2\nRULE DOMAIN,example.test,PROXY(g)\nRULE MATCH,DIRECT\n";

        RuleMatchResult result = Run(source, RuleMatchContext.FromDomain("example.test"));

        Assert.Equal(MatchOutcome.Unavailable, result.Outcome);
        Assert.False(result.Available);
        Assert.Equal(MatchKind.Rule, result.Kind);
        Assert.Equal(0, result.RuleIndex);
        Assert.Equal(RuleAction.Proxy("g"), result.RuleAction);
        Assert.Equal(RuleAction.Proxy("g"), result.Action);
        Assert.Equal("g", result.Group);
        Assert.Null(result.ChosenNode);
        Assert.NotNull(result.Selection);
        Assert.Equal(GroupSelectionStatus.Unavailable, result.Selection!.Status);
        Assert.Equal("g", result.Selection.GroupName);
        Assert.Contains("unavailable", result.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(MatchOutcome.Direct, result.Outcome);

        RuleRuntimeState healthy = TestEngines.Healthy("n1", "n2");
        RuleMatchResult available = Run(source, RuleMatchContext.FromDomain("example.test"), healthy);
        Assert.Equal(MatchOutcome.Proxy, available.Outcome);
        Assert.Equal("n1", available.ChosenNode);
    }

    [Fact]
    public void Context_ExposesFactoriesFlagsAndImmutability()
    {
        var full = new RuleMatchContext(
            Domain: " Example.Test ",
            IpAddress: IPAddress.Parse("203.0.113.5"),
            Port: 443,
            ProcessName: " curl.exe ",
            IpWasResolved: true);
        Assert.Equal(
            MatchContextFlags.Domain | MatchContextFlags.IpAddress | MatchContextFlags.Port | MatchContextFlags.ProcessName | MatchContextFlags.IpResolved,
            full.KnownFields);

        RuleMatchContext domain = RuleMatchContext.FromDomain("example.test");
        Assert.Equal(MatchContextFlags.Domain, domain.KnownFields);
        Assert.Null(domain.IpAddress);
        Assert.False(domain.IpWasResolved);

        RuleMatchContext ip = RuleMatchContext.FromIp(IPAddress.Parse("203.0.113.5"), port: 80, processName: "curl.exe");
        Assert.Equal(MatchContextFlags.IpAddress | MatchContextFlags.Port | MatchContextFlags.ProcessName, ip.KnownFields);
        Assert.False(ip.IpWasResolved);

        RuleMatchContext resolved = domain.WithResolvedIp(IPAddress.Parse("203.0.113.5"));
        Assert.Equal(MatchContextFlags.Domain | MatchContextFlags.IpAddress | MatchContextFlags.IpResolved, resolved.KnownFields);
        Assert.Null(domain.IpAddress);
        Assert.False(domain.IpWasResolved);
        Assert.Equal("example.test", resolved.Domain);

        Assert.Equal(MatchContextFlags.None, new RuleMatchContext().KnownFields);
        Assert.Equal(MatchContextFlags.None, new RuleMatchContext(Domain: "   ", ProcessName: "  ").KnownFields);
        Assert.Equal(MatchContextFlags.None, new RuleMatchContext(IpWasResolved: true).KnownFields);
        Assert.Throws<ArgumentNullException>(() => domain.WithResolvedIp(null!));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65536)]
    public void Context_RejectsPortsOutsideOneTo65535(int port)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RuleMatchContext(Domain: "example.test", Port: port));
    }

    [Fact]
    public void Match_ValidatesArgumentsAndPortEvenWhenSetThroughWithExpression()
    {
        RuleEngine engine = TestEngines.Compile("RULE MATCH,DIRECT\n");

        Assert.Throws<ArgumentNullException>(() => engine.Match(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => engine.Match(RuleMatchContext.FromDomain("example.test") with { Port = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => engine.Match(RuleMatchContext.FromDomain("example.test"), (RoutingMode)42));

        RuleMatchContext context = RuleMatchContext.FromDomain("example.test") with { Port = 65535 };
        Assert.Equal(MatchOutcome.Direct, engine.Match(context).Outcome);
    }

    [Fact]
    public void Match_DoesNotMutateTheContext()
    {
        var domain = "Example.Test";
        var processName = "Curl.EXE";
        var context = new RuleMatchContext(Domain: domain, ProcessName: processName);
        RuleEngine engine = TestEngines.Compile("RULE DOMAIN,example.test,DIRECT\nRULE MATCH,REJECT\n");

        RuleMatchResult result = engine.Match(context);

        Assert.Equal(MatchOutcome.Direct, result.Outcome);
        Assert.Equal("Example.Test", context.Domain);
        Assert.Equal("Curl.EXE", context.ProcessName);
    }
}
