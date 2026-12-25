namespace TsubasaSharp.Rules.Tests;

public sealed class ParserTests
{
    [Fact]
    public void Parse_NullSource_ReportsInvalidSourceAtOneOne()
    {
        RuleParseResult result = RuleParser.Parse(null);

        RuleDiagnostic diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(1, diagnostic.Line);
        Assert.Equal(1, diagnostic.Column);
        Assert.Equal(RuleErrorCodes.InvalidSource, diagnostic.Code);
        Assert.True(result.HasErrors);
        Assert.Empty(result.Rules);
        Assert.Empty(result.Groups);
    }

    [Fact]
    public void Parse_EmptyOrCommentOnlySource_IsValidAndEmpty()
    {
        foreach (string source in new[] { string.Empty, "\n\n", "  # only a comment\n\t# another\n" })
        {
            RuleParseResult result = RuleParser.Parse(source);
            Assert.False(result.HasErrors);
            Assert.Empty(result.Rules);
            Assert.Empty(result.Groups);
        }
    }

    [Fact]
    public void Parse_ValidDocument_RecordsRulesGroupsTextAndPositions()
    {
        const string source =
            "# profile\n" +
            "\n" +
            "GROUP Auto type=latency nodes=JP,US\n" +
            "RULE DOMAIN-SUFFIX,Example.COM,DIRECT # inline comment\n" +
            "RULE MATCH,PROXY( Auto )\n";

        RuleParseResult result = RuleParser.Parse(source);

        Assert.False(result.HasErrors);
        Assert.Empty(result.Diagnostics);

        ParsedGroup group = Assert.Single(result.Groups);
        Assert.Equal("Auto", group.Name);
        Assert.Equal(ProxyGroupType.Latency, group.Type);
        Assert.Equal(["JP", "US"], group.Nodes);
        Assert.Null(group.SelectedNode);
        Assert.Equal(3, group.Line);
        Assert.Equal(1, group.Column);
        Assert.Equal("GROUP Auto type=latency nodes=JP,US", group.RawText);

        Assert.Equal(2, result.Rules.Count);
        ParsedRule suffix = result.Rules[0];
        Assert.Equal(4, suffix.Line);
        Assert.Equal(1, suffix.Column);
        Assert.Equal(RuleType.DomainSuffix, suffix.Type);
        Assert.Equal("Example.COM", suffix.Value);
        Assert.Equal("example.com", suffix.NormalizedValue);
        Assert.Equal(RuleAction.Direct, suffix.Action);
        Assert.False(suffix.NoResolve);
        Assert.Equal("RULE DOMAIN-SUFFIX,Example.COM,DIRECT", suffix.RawText);

        ParsedRule match = result.Rules[1];
        Assert.Equal(5, match.Line);
        Assert.Equal(RuleType.Match, match.Type);
        Assert.Equal(string.Empty, match.Value);
        Assert.Equal(RuleAction.Proxy("Auto"), match.Action);
        Assert.Equal("RULE MATCH,PROXY( Auto )", match.RawText);
    }

    [Fact]
    public void Parse_CrLfAndBom_AreHandledWithoutTrimmingRawRuleContent()
    {
        const string source = "\uFEFFRULE DOMAIN,example.test,DIRECT\r\nRULE MATCH,DIRECT\r\n";

        RuleParseResult result = RuleParser.Parse(source);

        Assert.False(result.HasErrors);
        Assert.Equal(2, result.Rules.Count);
        Assert.Equal("RULE DOMAIN,example.test,DIRECT", result.Rules[0].RawText);
        Assert.Equal("RULE MATCH,DIRECT", result.Rules[1].RawText);
        Assert.Equal(2, result.Rules[1].Line);
    }

    [Fact]
    public void Parse_UnknownStatement_ReportsLineAndColumn()
    {
        RuleParseResult result = RuleParser.Parse("  FOO bar\n");

        RuleDiagnostic diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(1, diagnostic.Line);
        Assert.Equal(3, diagnostic.Column);
        Assert.Equal(RuleErrorCodes.UnknownStatement, diagnostic.Code);
    }

    [Fact]
    public void Parse_UnknownRuleType_ReportsTypeColumnAndDropsRule()
    {
        RuleParseResult result = RuleParser.Parse("RULE BOGUS,x,DIRECT\n");

        RuleDiagnostic diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(1, diagnostic.Line);
        Assert.Equal(6, diagnostic.Column);
        Assert.Equal(RuleErrorCodes.UnknownRuleType, diagnostic.Code);
        Assert.Empty(result.Rules);
    }

    [Fact]
    public void Parse_UnknownAction_ReportsActionColumn()
    {
        const string source = "RULE DOMAIN,example.test,ALLOW\n";

        RuleParseResult result = RuleParser.Parse(source);

        RuleDiagnostic diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(1, diagnostic.Line);
        Assert.Equal(26, diagnostic.Column);
        Assert.Equal(TestEngines.ColumnOf(source, 1, "ALLOW"), diagnostic.Column);
        Assert.Equal(RuleErrorCodes.UnknownAction, diagnostic.Code);
        Assert.Empty(result.Rules);
    }

    [Fact]
    public void Parse_InvalidCidr_ReportsValueColumn()
    {
        const string source = "RULE IP-CIDR,999.1.1.0/24,DIRECT\n";

        RuleParseResult result = RuleParser.Parse(source);

        RuleDiagnostic diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(1, diagnostic.Line);
        Assert.Equal(14, diagnostic.Column);
        Assert.Equal(TestEngines.ColumnOf(source, 1, "999.1.1.0/24"), diagnostic.Column);
        Assert.Equal(RuleErrorCodes.InvalidCidr, diagnostic.Code);
        Assert.Empty(result.Rules);
    }

    [Fact]
    public void Parse_TabCountsAsOneColumn()
    {
        const string source = "RULE MATCH,DIRECT\n\tRULE BOGUS,x,DIRECT\n";

        RuleParseResult result = RuleParser.Parse(source);

        RuleDiagnostic diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(2, diagnostic.Line);
        Assert.Equal(7, diagnostic.Column);
        Assert.Equal(RuleErrorCodes.UnknownRuleType, diagnostic.Code);
    }

    [Fact]
    public void Parse_HashIsACommentOnlyAtLineStartOrAfterWhitespace()
    {
        RuleParseResult withComment = RuleParser.Parse("RULE DOMAIN,a.test,DIRECT # trailing\n");
        Assert.Empty(withComment.Diagnostics);
        Assert.Single(withComment.Rules);

        RuleParseResult insideToken = RuleParser.Parse("RULE DOMAIN,a#b.test,DIRECT\n");
        RuleDiagnostic diagnostic = Assert.Single(insideToken.Diagnostics);
        Assert.Equal(RuleErrorCodes.InvalidDomain, diagnostic.Code);
        Assert.Equal(13, diagnostic.Column);
    }

    [Fact]
    public void Parse_NoResolve_IsAcceptedOnlyOnIpLikeRules()
    {
        const string valid =
            "RULE IP-CIDR,203.0.113.0/24,DIRECT,no-resolve\n" +
            "RULE IP-CIDR6,2001:db8::/32,DIRECT,NO-RESOLVE\n" +
            "RULE GEOIP,CN,DIRECT,no-resolve\n" +
            "RULE RULE-SET,builtin-example,DIRECT,no-resolve\n" +
            "RULE MATCH,DIRECT\n";
        RuleParseResult ok = RuleParser.Parse(valid);
        Assert.Empty(ok.Diagnostics);
        Assert.True(ok.Rules[0].NoResolve);
        Assert.True(ok.Rules[1].NoResolve);
        Assert.True(ok.Rules[2].NoResolve);
        Assert.True(ok.Rules[3].NoResolve);
        Assert.False(ok.Rules[4].NoResolve);

        const string onPort = "RULE DST-PORT,443,DIRECT,no-resolve\n";
        RuleParseResult bad = RuleParser.Parse(onPort);
        RuleDiagnostic diagnostic = Assert.Single(bad.Diagnostics);
        Assert.Equal(RuleErrorCodes.OptionNotAllowed, diagnostic.Code);
        Assert.Equal(TestEngines.ColumnOf(onPort, 1, "no-resolve"), diagnostic.Column);
        Assert.Empty(bad.Rules);

        RuleParseResult unknown = RuleParser.Parse("RULE IP-CIDR,203.0.113.0/24,DIRECT,fast\n");
        RuleDiagnostic unknownDiagnostic = Assert.Single(unknown.Diagnostics);
        Assert.Equal(RuleErrorCodes.InvalidOption, unknownDiagnostic.Code);

        RuleParseResult onMatch = RuleParser.Parse("RULE MATCH,DIRECT,no-resolve\n");
        Assert.Equal(RuleErrorCodes.UnexpectedField, Assert.Single(onMatch.Diagnostics).Code);
    }

    [Theory]
    [InlineData("RULE\n")]
    [InlineData("RULE DOMAIN\n")]
    [InlineData("RULE DOMAIN,example.test\n")]
    [InlineData("RULE DOMAIN,example.test,DIRECT,no-resolve,extra\n")]
    [InlineData("RULE MATCH\n")]
    [InlineData("RULE MATCH,\n")]
    [InlineData("RULE ,example.test,DIRECT\n")]
    public void Parse_MalformedRuleLines_ProduceDiagnosticsNotExceptions(string source)
    {
        RuleParseResult result = RuleParser.Parse(source);

        Assert.NotEmpty(result.Diagnostics);
        Assert.Empty(result.Rules);
        Assert.All(result.Diagnostics, d =>
        {
            Assert.True(d.Line >= 1);
            Assert.True(d.Column >= 1);
            Assert.False(string.IsNullOrWhiteSpace(d.Code));
            Assert.False(string.IsNullOrWhiteSpace(d.Message));
        });
    }

    [Theory]
    [InlineData("RULE MATCH,PROXY\n", RuleErrorCodes.InvalidAction)]
    [InlineData("RULE MATCH,PROXY( )\n", RuleErrorCodes.InvalidAction)]
    [InlineData("RULE MATCH,PROXY(g\n", RuleErrorCodes.InvalidAction)]
    [InlineData("RULE MATCH,PROXY(g)tail\n", RuleErrorCodes.InvalidAction)]
    [InlineData("RULE MATCH,PROXY(a(b))\n", RuleErrorCodes.InvalidAction)]
    [InlineData("RULE MATCH,PROXY(DIRECT)\n", RuleErrorCodes.ReservedName)]
    [InlineData("RULE MATCH,PROXY(reject)\n", RuleErrorCodes.ReservedName)]
    [InlineData("RULE MATCH,PROXY(bad!name)\n", RuleErrorCodes.InvalidGroupName)]
    public void Parse_MalformedProxyActions_ReportStructuredDiagnostics(string source, string expectedCode)
    {
        RuleParseResult result = RuleParser.Parse(source);

        Assert.Equal(expectedCode, Assert.Single(result.Diagnostics).Code);
        Assert.Empty(result.Rules);
    }

    [Fact]
    public void Parse_ProxyReservedNameError_IsAtGroupNameColumn()
    {
        const string source = "RULE MATCH,PROXY(DIRECT)\n";

        RuleDiagnostic diagnostic = Assert.Single(RuleParser.Parse(source).Diagnostics);

        Assert.Equal(RuleErrorCodes.ReservedName, diagnostic.Code);
        Assert.Equal(TestEngines.ColumnOf(source, 1, "DIRECT"), diagnostic.Column);
    }

    [Fact]
    public void Parse_Group_ReportsAttributesAndNodeColumns()
    {
        const string source = "GROUP g type=manual nodes=a,b selected=a\n";

        ParsedGroup group = Assert.Single(RuleParser.Parse(source).Groups);

        Assert.Equal("g", group.Name);
        Assert.Equal(ProxyGroupType.Manual, group.Type);
        Assert.Equal(["a", "b"], group.Nodes);
        Assert.Equal("a", group.SelectedNode);
        Assert.Equal(1, group.Line);
        Assert.Equal(1, group.Column);
        Assert.Equal(TestEngines.ColumnOf(source, 1, "g type"), group.NameColumn);
        Assert.Equal(TestEngines.ColumnOf(source, 1, "manual"), group.TypeColumn);
        Assert.Equal(TestEngines.ColumnOf(source, 1, "a,b"), group.NodesColumn);
        Assert.Equal(TestEngines.ColumnOf(source, 1, "selected=a") + "selected=".Length, group.SelectedColumn);
        Assert.Equal([TestEngines.ColumnOf(source, 1, "a,b"), TestEngines.ColumnOf(source, 1, "a,b") + 2], group.NodeColumns);
        Assert.Equal("GROUP g type=manual nodes=a,b selected=a", group.RawText);
    }

    [Fact]
    public void Parse_GroupKeywordAndAttributes_AreCaseInsensitive_ButIdentifiersAreNotLowered()
    {
        RuleParseResult result = RuleParser.Parse("group My.Group TYPE=FALLBACK Nodes=Node-A,Node_B\n");

        Assert.Empty(result.Diagnostics);
        ParsedGroup group = Assert.Single(result.Groups);
        Assert.Equal("My.Group", group.Name);
        Assert.Equal(ProxyGroupType.Fallback, group.Type);
        Assert.Equal(["Node-A", "Node_B"], group.Nodes);
    }

    [Fact]
    public void Parse_MissingGroupAttributes_ReportMissingGroupAttribute()
    {
        RuleParseResult missingType = RuleParser.Parse("GROUP g nodes=a\n");
        RuleDiagnostic typeDiagnostic = Assert.Single(missingType.Diagnostics);
        Assert.Equal(RuleErrorCodes.MissingGroupAttribute, typeDiagnostic.Code);
        Assert.Equal(1, typeDiagnostic.Line);
        Assert.Equal(1, typeDiagnostic.Column);
        Assert.Empty(missingType.Groups);

        RuleParseResult missingNodes = RuleParser.Parse("GROUP g type=manual\n");
        RuleDiagnostic nodesDiagnostic = Assert.Single(missingNodes.Diagnostics);
        Assert.Equal(RuleErrorCodes.MissingGroupAttribute, nodesDiagnostic.Code);
        Assert.Empty(missingNodes.Groups);
    }

    [Fact]
    public void Parse_Group_InvalidType_ReportsValueColumn()
    {
        const string source = "GROUP g type=select nodes=a\n";

        RuleDiagnostic diagnostic = Assert.Single(RuleParser.Parse(source).Diagnostics);

        Assert.Equal(RuleErrorCodes.InvalidGroupType, diagnostic.Code);
        Assert.Equal(TestEngines.ColumnOf(source, 1, "select"), diagnostic.Column);
        Assert.Empty(RuleParser.Parse(source).Groups);
    }

    [Theory]
    [InlineData("GROUP g type=manual\n", RuleErrorCodes.MissingGroupAttribute)]
    [InlineData("GROUP g nodes=a,b\n", RuleErrorCodes.MissingGroupAttribute)]
    [InlineData("GROUP g type=manual nodes=\n", RuleErrorCodes.MissingField)]
    [InlineData("GROUP g type=manual nodes\n", RuleErrorCodes.UnknownGroupAttribute)]
    [InlineData("GROUP g type=manual nodes=a extra=1\n", RuleErrorCodes.UnknownGroupAttribute)]
    [InlineData("GROUP g type=manual type=latency nodes=a\n", RuleErrorCodes.DuplicateGroupAttribute)]
    [InlineData("GROUP g type=latency nodes=a selected=a\n", RuleErrorCodes.SelectedNotAllowed)]
    [InlineData("GROUP g type=fallback nodes=a selected=a\n", RuleErrorCodes.SelectedNotAllowed)]
    [InlineData("GROUP g type=manual nodes=a,b selected=c\n", RuleErrorCodes.SelectedNotMember)]
    [InlineData("GROUP g type=manual nodes=a,a\n", RuleErrorCodes.DuplicateNode)]
    [InlineData("GROUP g type=manual nodes=a,\n", RuleErrorCodes.InvalidNodeName)]
    [InlineData("GROUP g type=manual nodes=,a\n", RuleErrorCodes.InvalidNodeName)]
    [InlineData("GROUP g type=manual nodes=a,DIRECT\n", RuleErrorCodes.ReservedName)]
    [InlineData("GROUP g type=manual nodes=a,reject\n", RuleErrorCodes.ReservedName)]
    [InlineData("GROUP g type=manual nodes=a selected=DIRECT\n", RuleErrorCodes.ReservedName)]
    [InlineData("GROUP DIRECT type=manual nodes=a\n", RuleErrorCodes.ReservedName)]
    [InlineData("GROUP reject type=manual nodes=a\n", RuleErrorCodes.ReservedName)]
    [InlineData("GROUP bad!name type=manual nodes=a\n", RuleErrorCodes.InvalidGroupName)]
    [InlineData("GROUP g type=manual nodes=a,bad!node\n", RuleErrorCodes.InvalidNodeName)]
    public void Parse_GroupValidation_ReportsExpectedCodesAndNoGroup(string source, string expectedCode)
    {
        RuleParseResult result = RuleParser.Parse(source);

        Assert.Contains(result.Diagnostics, d => d.Code == expectedCode);
        Assert.Empty(result.Groups);
        Assert.All(result.Diagnostics, d =>
        {
            Assert.Equal(1, d.Line);
            Assert.True(d.Column >= 1);
        });
    }

    [Fact]
    public void Parse_SelectedOnNonManual_AndNotMember_ReportValueColumns()
    {
        const string selectedOnLatency = "GROUP g type=latency nodes=a selected=a\n";
        RuleDiagnostic notAllowed = Assert.Single(RuleParser.Parse(selectedOnLatency).Diagnostics);
        Assert.Equal(RuleErrorCodes.SelectedNotAllowed, notAllowed.Code);
        Assert.Equal(TestEngines.ColumnOf(selectedOnLatency, 1, "selected=a") + "selected=".Length, notAllowed.Column);

        const string notMember = "GROUP g type=manual nodes=a,b selected=c\n";
        RuleDiagnostic notMemberDiagnostic = Assert.Single(RuleParser.Parse(notMember).Diagnostics);
        Assert.Equal(RuleErrorCodes.SelectedNotMember, notMemberDiagnostic.Code);
        Assert.Equal(TestEngines.ColumnOf(notMember, 1, "selected=c") + "selected=".Length, notMemberDiagnostic.Column);
    }

    [Fact]
    public void Parse_DuplicateNode_ReportsSecondNodeColumn()
    {
        const string source = "GROUP g type=manual nodes=a,a\n";

        RuleDiagnostic diagnostic = Assert.Single(RuleParser.Parse(source).Diagnostics);

        Assert.Equal(RuleErrorCodes.DuplicateNode, diagnostic.Code);
        Assert.Equal(TestEngines.ColumnOf(source, 1, "a,a") + 2, diagnostic.Column);
    }

    [Fact]
    public void Parse_DuplicateGroupName_IsLeftToCompileValidation()
    {
        const string source = "GROUP g type=manual nodes=a\nGROUP g type=latency nodes=b\nRULE MATCH,DIRECT\n";

        RuleParseResult parsed = RuleParser.Parse(source);

        Assert.Empty(parsed.Diagnostics);
        Assert.Equal(2, parsed.Groups.Count);
    }

    [Fact]
    public void Parse_MultipleErrors_AreSortedByLineThenColumnThenCode()
    {
        const string source =
            "RULE DOMAIN,x.test,NOPE\n" +
            "RULE BOGUS,a,DIRECT\n" +
            "RUN\n" +
            "RULE IP-CIDR,300.1.1.0/24,DIRECT\n";

        RuleParseResult first = RuleParser.Parse(source);
        RuleParseResult second = RuleParser.Parse(source);

        Assert.Equal(4, first.Diagnostics.Count);
        Assert.Equal(first.Diagnostics, second.Diagnostics);
        Assert.Equal([1, 2, 3, 4], first.Diagnostics.Select(d => d.Line));
        for (int i = 1; i < first.Diagnostics.Count; i++)
        {
            RuleDiagnostic previous = first.Diagnostics[i - 1];
            RuleDiagnostic current = first.Diagnostics[i];
            int order = previous.Line != current.Line
                ? previous.Line.CompareTo(current.Line)
                : previous.Column != current.Column
                    ? previous.Column.CompareTo(current.Column)
                    : string.CompareOrdinal(previous.Code, current.Code);
            Assert.True(order < 0);
        }
    }

    [Fact]
    public void Parse_GarbageInput_NeverThrows()
    {
        string[] inputs =
        [
            "RULE ,,,\nGROUP\nRULE\nRULE MATCH\nRULE MATCH,DIRECT,extra\n",
            "GROUP = = = type= nodes=,,\n",
            "RULE PROXY(()))\n",
            "RULE\tDOMAIN\texample.test\tDIRECT\n",
            "\0\u0001\u0002",
            "RULE DOMAIN," + new string('a', 400) + ",DIRECT\n",
            "GROUP " + new string('g', 400) + " type=manual nodes=a\n",
        ];

        foreach (string input in inputs)
        {
            RuleParseResult result = RuleParser.Parse(input);
            Assert.NotEmpty(result.Diagnostics);
            Assert.All(result.Diagnostics, d =>
            {
                Assert.True(d.Line >= 1);
                Assert.True(d.Column >= 1);
                Assert.False(string.IsNullOrWhiteSpace(d.Message));
            });
        }
    }
}
