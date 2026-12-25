using System.Net;
using System.Text;

namespace TsubasaSharp.Rules.Tests;

public sealed class FuzzTests
{
    private static readonly string[] Tokens =
    [
        "RULE", "GROUP", " ", "  ", "\t", "\n", "\r\n", ",", ", ",
        "MATCH", "DOMAIN", "DOMAIN-SUFFIX", "DOMAIN-KEYWORD", "IP-CIDR", "IP-CIDR6", "DST-PORT", "GEOIP", "GEOSITE",
        "RULE-SET", "PROCESS-NAME", "UNKNOWN", "no-resolve", "NO-RESOLVE", "false",
        "PROXY(", "PROXY(g)", "PROXY( )", "PROXY(DIRECT)", "DIRECT", "REJECT", "ALLOW",
        "g", "h", "n1", "n2", "n3", "type=manual", "type=latency", "type=fallback", "type=invalid",
        "nodes=n1,n2", "nodes=n1", "nodes=n1,", "nodes=", "selected=n1", "selected=missing",
        "example.test", "Example.Test.", ".example.test", "ads", "a b", "10.0.0.0/8", "203.0.113.0/24", "::1/128",
        "2001:db8::/32", "203.0.113.0/33", "443", "0", "65536", "port", "CN", "QQ", "BuiltIn-Example", "curl.exe",
        "#", "# comment", "a#b.test", "\uFEFF", "\u0000", "\u00E9", "\uD83D\uDE00", "(", ")", "=", ":", ";",
    ];

    private static readonly string[] ValidRuleLines =
    [
        "RULE DOMAIN,example.test,DIRECT",
        "RULE DOMAIN,Example.Test.,REJECT",
        "RULE DOMAIN-SUFFIX,example.test,PROXY(g)",
        "RULE DOMAIN-SUFFIX,.example.org,PROXY(latency)",
        "RULE DOMAIN-KEYWORD,ads,REJECT",
        "RULE IP-CIDR,203.0.113.0/24,PROXY(g),no-resolve",
        "RULE IP-CIDR,203.0.113.0/25,DIRECT",
        "RULE IP-CIDR6,2001:db8::/32,DIRECT,no-resolve",
        "RULE DST-PORT,443,PROXY(g)",
        "RULE DST-PORT,22,REJECT",
        "RULE GEOIP,CN,DIRECT,no-resolve",
        "RULE GEOIP,US,PROXY(fallback)",
        "RULE GEOSITE,example,REJECT",
        "RULE RULE-SET,builtin-example,PROXY(g)",
        "RULE RULE-SET,builtin-example,DIRECT,no-resolve",
        "RULE PROCESS-NAME,curl.exe,PROXY(g)",
        "RULE PROCESS-NAME,chromium,REJECT",
    ];

    private static readonly RuleMatchContext[] Contexts =
    [
        RuleMatchContext.FromDomain("example.test"),
        RuleMatchContext.FromDomain("www.example.org", port: 443, processName: "curl.exe"),
        RuleMatchContext.FromDomain("badads.test", port: 22, processName: "chromium"),
        RuleMatchContext.FromIp(IPAddress.Parse("203.0.113.5"), port: 443, processName: "curl.exe"),
        RuleMatchContext.FromIp(IPAddress.Parse("203.0.113.200"), port: 22),
        RuleMatchContext.FromIp(IPAddress.Parse("2001:db8::1"), port: 443, domain: "www.example.org"),
        RuleMatchContext.FromIp(IPAddress.Parse("198.51.100.7"), port: 443, processName: "other.exe"),
        new RuleMatchContext(),
    ];

    private static string RandomTokenSoup(Random random)
    {
        int length = random.Next(0, 60);
        var builder = new StringBuilder();
        for (int i = 0; i < length; i++)
        {
            builder.Append(Tokens[random.Next(Tokens.Length)]);
        }

        return builder.ToString();
    }

    private static string RandomCharSoup(Random random)
    {
        const string Alphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789 ,.#()/-_:;=\t\n\r\u00E9\uD83D\uDE00";
        int length = random.Next(0, 180);
        var builder = new StringBuilder(length);
        for (int i = 0; i < length; i++)
        {
            builder.Append(Alphabet[random.Next(Alphabet.Length)]);
        }

        return builder.ToString();
    }

    private static string RandomValidDocument(Random random)
    {
        var builder = new StringBuilder();
        builder.Append("GROUP g type=manual nodes=n1,n2 selected=n2\n");
        builder.Append("GROUP latency type=latency nodes=n1,n2,n3\n");
        builder.Append("GROUP fallback type=fallback nodes=n2,n1,n3\n");

        int ruleCount = random.Next(0, 12);
        for (int i = 0; i < ruleCount; i++)
        {
            builder.Append(ValidRuleLines[random.Next(ValidRuleLines.Length)]).Append('\n');
        }

        builder.Append(random.Next(3) switch
        {
            0 => "RULE MATCH,PROXY(g)",
            1 => "RULE MATCH,DIRECT",
            _ => "RULE MATCH,REJECT",
        }).Append('\n');
        return builder.ToString();
    }

    [Fact]
    public void RandomMalformedSources_CompileNeverThrows_AndFailureResultsAreStructured()
    {
        var random = new Random(20261225);
        int successes = 0;
        int failures = 0;

        for (int iteration = 0; iteration < 1500; iteration++)
        {
            string source = iteration % 10 == 0
                ? RandomValidDocument(random)
                : random.Next(2) == 0 ? RandomTokenSoup(random) : RandomCharSoup(random);

            RuleParseResult parsed = RuleParser.Parse(source);
            RuleCompileResult compiled = RuleEngine.Compile(source);

            Assert.Equal(parsed.HasErrors, parsed.Diagnostics.Count > 0);
            foreach (RuleDiagnostic diagnostic in parsed.Diagnostics)
            {
                Assert.True(diagnostic.Line >= 1, "parser diagnostic line: " + diagnostic);
                Assert.True(diagnostic.Column >= 1, "parser diagnostic column: " + diagnostic);
                Assert.False(string.IsNullOrWhiteSpace(diagnostic.Code));
                Assert.False(string.IsNullOrWhiteSpace(diagnostic.Message));
            }

            if (compiled.Success)
            {
                successes++;
                Assert.Empty(compiled.Diagnostics);
                RuleEngine engine = compiled.Engine!;
                Assert.NotEmpty(engine.Rules);
                Assert.Equal(RuleType.Match, engine.Rules[^1].Type);
                Assert.Single(engine.Rules, r => r.Type == RuleType.Match);
                for (int i = 0; i < engine.Rules.Count; i++)
                {
                    Assert.Equal(i, engine.Rules[i].Index);
                    Assert.False(string.IsNullOrWhiteSpace(engine.Rules[i].RawRule));
                    Assert.True(engine.Rules[i].Line >= 1 && engine.Rules[i].Column >= 1);
                    if (engine.Rules[i].Action.Kind == RuleActionKind.Proxy)
                    {
                        Assert.True(engine.TryGetGroup(engine.Rules[i].Action.Group!, out _));
                    }
                }

                foreach (RuleMatchContext context in Contexts)
                {
                    foreach (RoutingMode mode in new[] { RoutingMode.Rule, RoutingMode.Global, RoutingMode.Direct })
                    {
                        RuleMatchResult result = engine.Match(context, mode, RuleRuntimeState.Empty);
                        Assert.Equal(mode, result.Mode);
                        Assert.True(result.Available || result.Outcome == MatchOutcome.Unavailable, "unexpected outcome: " + result);
                        Assert.NotEqual(MatchOutcome.Unmatched, result.Outcome);
                        Assert.NotEqual(MatchKind.Unmatched, result.Kind);
                        Assert.NotNull(result.Reason);
                        Assert.False(string.IsNullOrWhiteSpace(result.Reason));
                        if (result.RuleIndex is int index)
                        {
                            Assert.InRange(index, 0, engine.Rules.Count - 1);
                            Assert.All(result.Skipped, s => Assert.True(s.RuleIndex < index));
                        }
                        else
                        {
                            Assert.Null(result.RawRule);
                        }
                    }
                }
            }
            else
            {
                failures++;
                Assert.Null(compiled.Engine);
                Assert.NotEmpty(compiled.Diagnostics);
                foreach (RuleDiagnostic diagnostic in compiled.Diagnostics)
                {
                    Assert.True(diagnostic.Line >= 1, "compile diagnostic line: " + diagnostic);
                    Assert.True(diagnostic.Column >= 1, "compile diagnostic column: " + diagnostic);
                    Assert.False(string.IsNullOrWhiteSpace(diagnostic.Code));
                    Assert.False(string.IsNullOrWhiteSpace(diagnostic.Message));
                }

                // Same input, same diagnostics.
                Assert.Equal(compiled.Diagnostics, RuleEngine.Compile(source).Diagnostics);
            }
        }

        Assert.True(successes > 0, "fuzz corpus produced no valid engine");
        Assert.True(failures > 0, "fuzz corpus produced no invalid source");
    }

    [Fact]
    public void RandomValidDocuments_AlwaysCompileAndProduceConsistentExplanations()
    {
        var random = new Random(424242);

        for (int iteration = 0; iteration < 300; iteration++)
        {
            string source = RandomValidDocument(random);

            RuleEngine engine = TestEngines.Compile(source);
            Assert.True(engine.Rules.Count >= 1);
            Assert.Equal(RuleType.Match, engine.Rules[^1].Type);

            RuleRuntimeState runtime = RuleRuntimeState.Empty;
            foreach (string node in new[] { "n1", "n2", "n3" })
            {
                int state = random.Next(4);
                runtime = state switch
                {
                    0 => runtime,
                    1 => runtime.WithNode(node, false, TimeSpan.FromMilliseconds(random.Next(0, 500))),
                    2 => runtime.WithNode(node, true),
                    _ => runtime.WithNode(node, true, TimeSpan.FromMilliseconds(random.Next(0, 500))),
                };
            }

            if (random.Next(2) == 0)
            {
                runtime = runtime.WithGlobalGroup(random.Next(3) switch { 0 => "g", 1 => "latency", _ => "missing" });
            }

            RuleMatchContext context = Contexts[random.Next(Contexts.Length)];
            RoutingMode mode = (RoutingMode)random.Next(0, 3);

            RuleMatchResult result = engine.Match(context, mode, runtime);

            Assert.Equal(mode, result.Mode);
            Assert.True(result.Available || result.Outcome == MatchOutcome.Unavailable, "unexpected outcome: " + result);
            Assert.NotEqual(MatchOutcome.Unmatched, result.Outcome);
            Assert.NotEqual(MatchKind.Unmatched, result.Kind);
            Assert.False(string.IsNullOrWhiteSpace(result.Reason));
            Assert.NotNull(result.Skipped);

            if (result.RuleIndex is int index)
            {
                Assert.Equal(engine.Rules[index].RawRule, result.RawRule);
                Assert.Equal(engine.Rules[index].Type, result.RuleType);
                Assert.Equal(engine.Rules[index].Value, result.RuleValue);
                Assert.Equal(engine.Rules[index].Action, result.RuleAction);
                Assert.Equal(RoutingMode.Rule, mode);
                Assert.All(result.Skipped, s => Assert.True(s.RuleIndex < index));
            }
            else
            {
                Assert.Null(result.RawRule);
                Assert.Null(result.RuleType);
                Assert.Null(result.RuleValue);
                Assert.Null(result.RuleAction);
            }

            if (result.Outcome == MatchOutcome.Proxy)
            {
                Assert.True(result.Available);
                Assert.NotNull(result.Group);
                Assert.NotNull(result.ChosenNode);
                Assert.NotNull(result.Selection);
                Assert.Equal(GroupSelectionStatus.Selected, result.Selection.Status);
                Assert.Equal(result.ChosenNode, result.Selection.ChosenNode);
            }
            else if (result.Outcome == MatchOutcome.Direct && result.ProtectedOverride)
            {
                Assert.Equal(MatchKind.ProtectedOverride, result.Kind);
                Assert.Equal(RuleAction.Direct, result.Action);
                Assert.Null(result.Group);
                Assert.Null(result.Selection);
                Assert.Empty(result.Skipped);
            }
            else if (result.PrivateDefault)
            {
                Assert.Equal(MatchOutcome.Direct, result.Outcome);
                Assert.Equal(RuleAction.Direct, result.Action);
                Assert.Null(result.Group);
                Assert.Null(result.ChosenNode);
                Assert.Null(result.Selection);
                Assert.Equal(DestinationScope.Private, result.Scope);
                if (result.RuleIndex is null)
                {
                    Assert.Equal(MatchField.IpAddress, result.MatchedField);
                }
            }

            if (!result.Available)
            {
                Assert.Equal(MatchOutcome.Unavailable, result.Outcome);
                if (result.RuleIndex is null)
                {
                    Assert.Equal(MatchKind.ModeGlobal, result.Kind);
                    Assert.Null(result.RuleAction);
                    if (result.Selection is not null)
                    {
                        Assert.Equal(GroupSelectionStatus.Unavailable, result.Selection.Status);
                        Assert.Equal(result.Group, result.Selection.GroupName);
                    }
                }
            }

            // Repeating the match on the same immutable engine and runtime yields an equal explanation.
            RuleMatchResult repeated = engine.Match(context, mode, runtime);
            Assert.Equal(result.Outcome, repeated.Outcome);
            Assert.Equal(result.Kind, repeated.Kind);
            Assert.Equal(result.RuleIndex, repeated.RuleIndex);
            Assert.Equal(result.Action, repeated.Action);
            Assert.Equal(result.Group, repeated.Group);
            Assert.Equal(result.ChosenNode, repeated.ChosenNode);
            Assert.Equal(result.MatchedField, repeated.MatchedField);
            Assert.Equal(result.MatchedValue, repeated.MatchedValue);
            Assert.Equal(result.Skipped.Select(s => (s.RuleIndex, s.Reason)), repeated.Skipped.Select(s => (s.RuleIndex, s.Reason)));
        }
    }
}
