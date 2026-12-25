namespace TsubasaSharp.Rules.Tests;

public sealed class ValidationTests
{
    [Fact]
    public void Compile_ValidDocument_ProducesNormalizedRulesAndGroups()
    {
        const string source =
            "GROUP g type=manual nodes=n1,n2 selected=n1\n" +
            "RULE DOMAIN,EXAMPLE.TEST.,PROXY(g)\n" +
            "RULE IP-CIDR,203.0.113.7/24,DIRECT,no-resolve\n" +
            "RULE DST-PORT,0443,REJECT\n" +
            "RULE GEOIP,us,DIRECT\n" +
            "RULE GEOSITE,Example,DIRECT\n" +
            "RULE RULE-SET,BuiltIn-Example,DIRECT\n" +
            "RULE MATCH,PROXY(g)\n";

        RuleCompileResult result = RuleEngine.Compile(source);

        Assert.True(result.Success);
        Assert.Empty(result.Diagnostics);
        RuleEngine engine = Assert.IsType<RuleEngine>(result.Engine);
        Assert.Equal(7, engine.Rules.Count);
        Assert.Equal(Enumerable.Range(0, 7), engine.Rules.Select(r => r.Index));

        Assert.Equal("example.test", engine.Rules[0].Value);
        Assert.Equal(RuleType.Domain, engine.Rules[0].Type);
        Assert.Equal(RuleAction.Proxy("g"), engine.Rules[0].Action);
        Assert.Equal(2, engine.Rules[0].Line);
        Assert.Equal("RULE DOMAIN,EXAMPLE.TEST.,PROXY(g)", engine.Rules[0].RawRule);

        Assert.Equal("203.0.113.0/24", engine.Rules[1].Value);
        Assert.NotNull(engine.Rules[1].Cidr);
        Assert.True(engine.Rules[1].Cidr!.IsIPv4);
        Assert.Equal(24, engine.Rules[1].Cidr!.PrefixLength);
        Assert.True(engine.Rules[1].NoResolve);

        Assert.Equal("443", engine.Rules[2].Value);
        Assert.Equal(443, engine.Rules[2].Port);
        Assert.Equal(RuleAction.Reject, engine.Rules[2].Action);

        Assert.Equal("US", engine.Rules[3].Value);
        Assert.Equal("example", engine.Rules[4].Value);
        Assert.Equal("BuiltIn-Example", engine.Rules[5].Value);
        Assert.Null(engine.Rules[5].Cidr);
        Assert.Null(engine.Rules[5].Port);
        Assert.Equal(RuleType.Match, engine.Rules[6].Type);
        Assert.Equal(string.Empty, engine.Rules[6].Value);

        ProxyGroup group = Assert.Single(engine.Groups);
        Assert.Equal("g", group.Name);
        Assert.Equal(ProxyGroupType.Manual, group.Type);
        Assert.Equal(["n1", "n2"], group.Nodes);
        Assert.Equal("n1", group.SelectedNode);
        Assert.True(engine.TryGetGroup("g", out ProxyGroup? found));
        Assert.Same(group, found);
        Assert.False(engine.TryGetGroup("G", out ProxyGroup? missing));
        Assert.Null(missing);
    }

    [Fact]
    public void Compile_GroupDefinitionsMayAppearAfterRules()
    {
        const string source = "RULE MATCH,PROXY(late)\nGROUP late type=manual nodes=n1 selected=n1\n";

        RuleEngine engine = TestEngines.Compile(source);

        Assert.Single(engine.Rules);
        Assert.Single(engine.Groups);
        Assert.Equal("late", engine.Groups[0].Name);
    }

    [Fact]
    public void Compile_MissingMatch_ReportsEndOfFilePosition()
    {
        const string source = "RULE DOMAIN,example.test,DIRECT";

        IReadOnlyList<RuleDiagnostic> diagnostics = TestEngines.Fail(source, RuleErrorCodes.MatchMissing);

        RuleDiagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal(1, diagnostic.Line);
        Assert.Equal(source.Length + 1, diagnostic.Column);
        Assert.Equal(32, diagnostic.Column);
    }

    [Fact]
    public void Compile_EmptySource_ReportsMatchMissingAtOneOne()
    {
        IReadOnlyList<RuleDiagnostic> diagnostics = TestEngines.Fail(string.Empty, RuleErrorCodes.MatchMissing);

        RuleDiagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal(1, diagnostic.Line);
        Assert.Equal(1, diagnostic.Column);
    }

    [Fact]
    public void Compile_NullSource_FailsWithDiagnosticsInsteadOfThrowing()
    {
        RuleCompileResult result = RuleEngine.Compile(null);

        Assert.False(result.Success);
        Assert.Null(result.Engine);
        Assert.Contains(result.Diagnostics, d => d.Code == RuleErrorCodes.InvalidSource && d.Line == 1 && d.Column == 1);
        Assert.Contains(result.Diagnostics, d => d.Code == RuleErrorCodes.MatchMissing && d.Line == 1 && d.Column == 1);
    }

    [Fact]
    public void Compile_MatchMustBeLast()
    {
        const string source = "RULE MATCH,DIRECT\nRULE DOMAIN,example.test,DIRECT\n";

        IReadOnlyList<RuleDiagnostic> diagnostics = TestEngines.Fail(source, RuleErrorCodes.MatchNotLast);

        RuleDiagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal(RuleErrorCodes.MatchNotLast, diagnostic.Code);
        Assert.Equal(1, diagnostic.Line);
        Assert.Equal(1, diagnostic.Column);
    }

    [Fact]
    public void Compile_DuplicateMatch_ReportsMatchDuplicateAndNotLast()
    {
        const string source = "RULE MATCH,DIRECT\nRULE DOMAIN,example.test,DIRECT\nRULE MATCH,REJECT\n";

        RuleCompileResult result = RuleEngine.Compile(source);

        Assert.False(result.Success);
        Assert.Null(result.Engine);
        Assert.Equal(2, result.Diagnostics.Count);
        Assert.Equal(new RuleDiagnostic(1, 1, RuleErrorCodes.MatchNotLast, result.Diagnostics[0].Message), result.Diagnostics[0]);
        Assert.Equal(new RuleDiagnostic(3, 1, RuleErrorCodes.MatchDuplicate, result.Diagnostics[1].Message), result.Diagnostics[1]);
        Assert.Contains("line 1", result.Diagnostics[1].Message);
    }

    [Fact]
    public void Compile_ThreeMatches_ReportsEveryExtraMatch()
    {
        const string source = "RULE MATCH,DIRECT\nRULE MATCH,DIRECT\nRULE MATCH,REJECT\n";

        IReadOnlyList<RuleDiagnostic> diagnostics = TestEngines.Fail(source, RuleErrorCodes.MatchDuplicate);

        Assert.Equal(2, diagnostics.Count(d => d.Code == RuleErrorCodes.MatchDuplicate));
        Assert.Contains(diagnostics, d => d.Code == RuleErrorCodes.MatchNotLast && d.Line == 1);
        Assert.Contains(diagnostics, d => d.Code == RuleErrorCodes.MatchNotLast && d.Line == 2);
        Assert.DoesNotContain(diagnostics, d => d.Code == RuleErrorCodes.MatchMissing);
    }

    [Fact]
    public void Compile_UnknownProxyGroup_ReportsGroupNameColumn()
    {
        const string source = "RULE DOMAIN,example.test,PROXY(missing)\nRULE MATCH,DIRECT\n";

        IReadOnlyList<RuleDiagnostic> diagnostics = TestEngines.Fail(source, RuleErrorCodes.UnknownGroup);

        RuleDiagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal(1, diagnostic.Line);
        Assert.Equal(TestEngines.ColumnOf(source, 1, "missing"), diagnostic.Column);
        Assert.Contains("missing", diagnostic.Message);
    }

    [Fact]
    public void Compile_UnknownProxyGroup_IsNotRepeatedWhenItsGroupLineAlreadyFailed()
    {
        const string source = "GROUP g type=manual nodes=a,a\nRULE MATCH,PROXY(g)\n";

        IReadOnlyList<RuleDiagnostic> diagnostics = TestEngines.Fail(source, RuleErrorCodes.DuplicateNode);

        RuleDiagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal(RuleErrorCodes.DuplicateNode, diagnostic.Code);
        Assert.DoesNotContain(diagnostics, d => d.Code == RuleErrorCodes.UnknownGroup);
    }

    [Fact]
    public void Compile_GroupNamesAreCaseSensitiveInProxyActions()
    {
        const string source = "GROUP MyGroup type=manual nodes=n1\nRULE MATCH,PROXY(mygroup)\n";

        IReadOnlyList<RuleDiagnostic> diagnostics = TestEngines.Fail(source, RuleErrorCodes.UnknownGroup);

        RuleDiagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal(TestEngines.ColumnOf(source, 2, "mygroup"), diagnostic.Column);
    }

    [Fact]
    public void Compile_DuplicateGroupName_ReportsSecondGroupNameColumn()
    {
        const string source =
            "GROUP g type=manual nodes=a\n" +
            "GROUP g type=latency nodes=b\n" +
            "RULE MATCH,PROXY(g)\n";

        IReadOnlyList<RuleDiagnostic> diagnostics = TestEngines.Fail(source, RuleErrorCodes.DuplicateGroup);

        RuleDiagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal(2, diagnostic.Line);
        Assert.Equal(7, diagnostic.Column);
    }

    [Fact]
    public void Compile_NodeNamedLikeAGroup_ReportsGroupNesting()
    {
        const string source =
            "GROUP GrpA type=manual nodes=n1\n" +
            "GROUP GrpB type=manual nodes=GRPA\n" +
            "RULE MATCH,PROXY(GrpA)\n";

        IReadOnlyList<RuleDiagnostic> diagnostics = TestEngines.Fail(source, RuleErrorCodes.GroupNesting);

        RuleDiagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal(2, diagnostic.Line);
        Assert.Equal(TestEngines.ColumnOf(source, 2, "nodes=GRPA") + "nodes=".Length, diagnostic.Column);
        Assert.Contains("GRPA", diagnostic.Message);
    }

    [Fact]
    public void Compile_SameNodeMayAppearInDifferentGroups()
    {
        const string source =
            "GROUP a type=manual nodes=n1,n2 selected=n1\n" +
            "GROUP b type=fallback nodes=n1,n2\n" +
            "RULE MATCH,PROXY(a)\n";

        RuleEngine engine = TestEngines.Compile(source);

        Assert.Equal(2, engine.Groups.Count);
        Assert.Equal("n1", engine.Groups[0].SelectedNode);
        Assert.Null(engine.Groups[1].SelectedNode);
    }

    [Theory]
    [InlineData("RULE GEOIP,XX,DIRECT\nRULE MATCH,DIRECT\n", 1, "XX")]
    [InlineData("RULE GEOSITE,unknown-site,DIRECT\nRULE MATCH,DIRECT\n", 1, "unknown-site")]
    [InlineData("RULE RULE-SET,unknown-set,DIRECT\nRULE MATCH,DIRECT\n", 1, "unknown-set")]
    public void Compile_UnknownDatasetReference_ReportsValueColumn(string source, int line, string token)
    {
        IReadOnlyList<RuleDiagnostic> diagnostics = TestEngines.Fail(source, RuleErrorCodes.UnknownDataset);

        RuleDiagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal(line, diagnostic.Line);
        Assert.Equal(TestEngines.ColumnOf(source, line, token), diagnostic.Column);
        Assert.Contains(token, diagnostic.Message);
    }

    [Fact]
    public void Compile_EmptyDatasetLists_RejectEveryDatasetRule()
    {
        var options = new RuleEngineOptions
        {
            GeoIpDatasets = [],
            GeoSiteDatasets = [],
            RuleSets = [],
        };
        const string source =
            "RULE GEOIP,CN,DIRECT\n" +
            "RULE GEOSITE,example,DIRECT\n" +
            "RULE RULE-SET,builtin-example,DIRECT\n" +
            "RULE MATCH,DIRECT\n";

        IReadOnlyList<RuleDiagnostic> diagnostics = TestEngines.Fail(source, RuleErrorCodes.UnknownDataset, options);

        Assert.Equal(3, diagnostics.Count);
        Assert.All(diagnostics, d => Assert.Equal(RuleErrorCodes.UnknownDataset, d.Code));
        Assert.Equal([1, 2, 3], diagnostics.Select(d => d.Line));
    }

    [Fact]
    public void Compile_CustomGeoIpDataset_ReplacesDefaultCountryLookup()
    {
        GeoIpDataset custom = GeoIpDataset.Create("custom-geoip", "7", "test fixture", "MIT", [
            new GeoIpEntry("203.0.113.0/25", "zz"),
        ]);
        var options = new RuleEngineOptions { GeoIpDatasets = [custom] };
        const string source = "RULE GEOIP,ZZ,DIRECT\nRULE GEOIP,CN,DIRECT\nRULE MATCH,DIRECT\n";

        IReadOnlyList<RuleDiagnostic> diagnostics = TestEngines.Fail(source, RuleErrorCodes.UnknownDataset, options);

        RuleDiagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal(2, diagnostic.Line);
        Assert.Equal(TestEngines.ColumnOf(source, 2, "CN"), diagnostic.Column);
    }

    [Fact]
    public void Compile_UnknownRuleType_ProducesDiagnosticAndNoEngine()
    {
        const string source = "RULE NOPE,x,DIRECT\nRULE MATCH,DIRECT\n";

        IReadOnlyList<RuleDiagnostic> diagnostics = TestEngines.Fail(source, RuleErrorCodes.UnknownRuleType);

        RuleDiagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal(1, diagnostic.Line);
        Assert.Equal(6, diagnostic.Column);
    }

    [Fact]
    public void Compile_UnknownAction_ProducesDiagnosticAndNoEngine()
    {
        const string source = "RULE DOMAIN,example.test,ALLOW\nRULE MATCH,DIRECT\n";

        IReadOnlyList<RuleDiagnostic> diagnostics = TestEngines.Fail(source, RuleErrorCodes.UnknownAction);

        RuleDiagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal(1, diagnostic.Line);
        Assert.Equal(26, diagnostic.Column);
    }

    [Fact]
    public void Compile_OneBadRule_MakesTheWholeCompileFail()
    {
        const string source =
            "RULE DOMAIN,example.test,DIRECT\n" +
            "RULE DOMAIN,bad domain,DIRECT\n" +
            "RULE MATCH,DIRECT\n";

        RuleCompileResult result = RuleEngine.Compile(source);

        Assert.False(result.Success);
        Assert.Null(result.Engine);
        Assert.Contains(result.Diagnostics, d => d.Code == RuleErrorCodes.InvalidDomain && d.Line == 2);
    }

    [Fact]
    public void Compile_IsDeterministic()
    {
        const string source =
            "GROUP g type=manual nodes=a,a\n" +
            "RULE DOMAIN,example.test,PROXY(nope)\n" +
            "RULE GEOIP,XX,DIRECT\n" +
            "RULE MATCH,DIRECT\n" +
            "RULE MATCH,REJECT\n";

        RuleCompileResult first = RuleEngine.Compile(source);
        RuleCompileResult second = RuleEngine.Compile(source);

        Assert.False(first.Success);
        Assert.NotEmpty(first.Diagnostics);
        Assert.Equal(first.Diagnostics, second.Diagnostics);
        for (int i = 1; i < first.Diagnostics.Count; i++)
        {
            RuleDiagnostic previous = first.Diagnostics[i - 1];
            RuleDiagnostic current = first.Diagnostics[i];
            Assert.True(
                previous.Line < current.Line ||
                (previous.Line == current.Line && previous.Column < current.Column) ||
                (previous.Line == current.Line && previous.Column == current.Column && string.CompareOrdinal(previous.Code, current.Code) <= 0),
                "Diagnostics are not sorted: " + previous + " then " + current);
        }
    }

    [Fact]
    public void Compile_NoProxyAction_DoesNotRequireGroups()
    {
        RuleEngine engine = TestEngines.Compile("RULE DOMAIN-SUFFIX,example.test,DIRECT\nRULE MATCH,REJECT\n");

        Assert.Empty(engine.Groups);
        Assert.Equal(2, engine.Rules.Count);
    }

    [Fact]
    public void Compile_AllDirectAndRejectActions_WorkWithoutAnyGroup()
    {
        RuleEngine engine = TestEngines.Compile("RULE DST-PORT,25,REJECT\nRULE MATCH,DIRECT\n");

        Assert.Equal(RuleAction.Reject, engine.Rules[0].Action);
        Assert.Equal(RuleAction.Direct, engine.Rules[1].Action);
    }

    [Fact]
    public void Compile_NoResolveOnNonIpRule_IsRejected()
    {
        const string source = "RULE DOMAIN-SUFFIX,example.test,DIRECT,no-resolve\nRULE MATCH,DIRECT\n";

        IReadOnlyList<RuleDiagnostic> diagnostics = TestEngines.Fail(source, RuleErrorCodes.OptionNotAllowed);

        RuleDiagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal(1, diagnostic.Line);
        Assert.Equal(TestEngines.ColumnOf(source, 1, "no-resolve"), diagnostic.Column);
    }
}
