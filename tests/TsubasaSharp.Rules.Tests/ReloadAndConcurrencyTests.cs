using System.Net;

namespace TsubasaSharp.Rules.Tests;

public sealed class ReloadAndConcurrencyTests
{
    private const string SourceA = "RULE DOMAIN,a.test,DIRECT\nRULE MATCH,REJECT\n";
    private const string SourceB = "RULE DOMAIN,a.test,REJECT\nRULE MATCH,DIRECT\n";
    private const string InvalidReloadSource = "RULE MATCH,DIRECT\nRULE MATCH,REJECT\n";

    private static RuleRuntimeState HealthyRuntime(string globalGroup = "") =>
        string.IsNullOrEmpty(globalGroup)
            ? RuleRuntimeState.Empty.WithNode("n1", true, TimeSpan.FromMilliseconds(5)).WithNode("n2", true, TimeSpan.FromMilliseconds(50))
            : RuleRuntimeState.Empty.WithGlobalGroup(globalGroup).WithNode("n1", true, TimeSpan.FromMilliseconds(5)).WithNode("n2", true, TimeSpan.FromMilliseconds(50));

    // ----- ReloadableRuleEngine -----

    [Fact]
    public void Reloadable_Constructor_RequiresEngine_AndCurrentReturnsIt()
    {
        Assert.Throws<ArgumentNullException>(() => new ReloadableRuleEngine(null!));

        RuleEngine engine = TestEngines.Compile(SourceA);
        var holder = new ReloadableRuleEngine(engine);

        Assert.Same(engine, holder.Current);
    }

    [Fact]
    public void Reload_ValidSource_ReturnsNewEngineAndSwapsCurrent()
    {
        RuleEngine first = TestEngines.Compile(SourceA);
        var holder = new ReloadableRuleEngine(first);

        RuleCompileResult reload = holder.Reload(SourceB);

        Assert.True(reload.Success);
        Assert.NotNull(reload.Engine);
        Assert.Empty(reload.Diagnostics);
        Assert.NotSame(first, reload.Engine);
        Assert.Same(reload.Engine, holder.Current);

        // The old engine instance is untouched and still answers by its own rules.
        Assert.Equal(MatchOutcome.Direct, first.Match(RuleMatchContext.FromDomain("a.test")).Outcome);
        Assert.Equal(MatchOutcome.Reject, first.Match(RuleMatchContext.FromDomain("other.test")).Outcome);
        Assert.Equal(2, first.Rules.Count);
        Assert.Equal(0, first.Rules[0].Index);

        Assert.Equal(MatchOutcome.Reject, reload.Engine!.Match(RuleMatchContext.FromDomain("a.test")).Outcome);
        Assert.Equal(MatchOutcome.Direct, reload.Engine.Match(RuleMatchContext.FromDomain("other.test")).Outcome);
        Assert.Equal(2, reload.Engine.Rules.Count);
    }

    [Fact]
    public void Reload_FailedCompile_LeavesOldEngineUntouched()
    {
        RuleEngine first = TestEngines.Compile(SourceA);
        var holder = new ReloadableRuleEngine(first);

        RuleCompileResult reload = holder.Reload(InvalidReloadSource);

        Assert.False(reload.Success);
        Assert.Null(reload.Engine);
        Assert.NotEmpty(reload.Diagnostics);
        Assert.Contains(reload.Diagnostics, d => d.Code == RuleErrorCodes.MatchDuplicate);
        Assert.Contains(reload.Diagnostics, d => d.Code == RuleErrorCodes.MatchNotLast);
        Assert.Same(first, holder.Current);
        Assert.Equal(MatchOutcome.Direct, holder.Current.Match(RuleMatchContext.FromDomain("a.test")).Outcome);
        Assert.Equal(MatchOutcome.Reject, holder.Current.Match(RuleMatchContext.FromDomain("other.test")).Outcome);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \n\n# only comments\n")]
    [InlineData("GROUP g type=manual nodes=n1 selected=missing\nRULE MATCH,PROXY(g)\n")]
    [InlineData("GROUP g type=manual nodes=n1 selected=n1\nRULE MATCH,PROXY(unknown)\n")]
    [InlineData("RULE GEOIP,QQ,DIRECT\nRULE MATCH,DIRECT\n")]
    public void Reload_AnyMalformedSource_IsRejectedWithoutChangingCurrent(string? source)
    {
        RuleEngine first = TestEngines.Compile(SourceA);
        var holder = new ReloadableRuleEngine(first);

        RuleCompileResult reload = holder.Reload(source);

        Assert.False(reload.Success);
        Assert.Null(reload.Engine);
        Assert.NotEmpty(reload.Diagnostics);
        Assert.Same(first, holder.Current);
        Assert.Equal(MatchOutcome.Direct, holder.Current.Match(RuleMatchContext.FromDomain("a.test")).Outcome);
    }

    [Fact]
    public void Reload_FailureAfterSuccess_KeepsTheLatestGoodEngine()
    {
        var holder = new ReloadableRuleEngine(TestEngines.Compile(SourceA));

        RuleCompileResult ok = holder.Reload(SourceB);
        Assert.True(ok.Success);
        RuleEngine latestGood = ok.Engine!;

        RuleCompileResult failed = holder.Reload(InvalidReloadSource);
        Assert.False(failed.Success);
        Assert.Same(latestGood, holder.Current);

        RuleCompileResult okAgain = holder.Reload("RULE MATCH,REJECT\n");
        Assert.True(okAgain.Success);
        Assert.NotSame(latestGood, okAgain.Engine);
        Assert.Same(okAgain.Engine, holder.Current);
        Assert.Equal(MatchOutcome.Reject, holder.Current.Match(RuleMatchContext.FromDomain("anything.test")).Outcome);

        // The previously active engine is now old but still intact and usable by holders of the snapshot.
        Assert.Equal(MatchOutcome.Reject, latestGood.Match(RuleMatchContext.FromDomain("a.test")).Outcome);
        Assert.Equal(MatchOutcome.Direct, latestGood.Match(RuleMatchContext.FromDomain("other.test")).Outcome);
    }

    [Fact]
    public void Reload_RepeatedFailures_ProduceIdenticalDiagnostics()
    {
        RuleEngine first = TestEngines.Compile(SourceA);
        var holder = new ReloadableRuleEngine(first);
        const string broken =
            "GROUP g type=manual nodes=n1 selected=missing\n" +
            "RULE GEOIP,QQ,DIRECT\n" +
            "RULE DOMAIN,example.test,ALLOW\n" +
            "RULE IP-CIDR,203.0.113.0/99,DIRECT\n" +
            "RULE MATCH,PROXY(unknown)\n";

        RuleCompileResult firstRun = holder.Reload(broken);
        RuleCompileResult secondRun = holder.Reload(broken);

        Assert.False(firstRun.Success);
        Assert.False(secondRun.Success);
        Assert.NotEmpty(firstRun.Diagnostics);
        Assert.Equal(firstRun.Diagnostics, secondRun.Diagnostics);
        Assert.Equal(
            firstRun.Diagnostics.OrderBy(d => d.Line).ThenBy(d => d.Column).ThenBy(d => d.Code, StringComparer.Ordinal).Select(d => d.ToString()),
            firstRun.Diagnostics.Select(d => d.ToString()));
        Assert.Same(first, holder.Current);
    }

    [Fact]
    public void Reload_UsesTheOptionsOfTheIndividualCall_AndKeepsOldOptionsWhenRejected()
    {
        const string source = "RULE GEOIP,QQ,DIRECT\nRULE MATCH,REJECT\n";
        RuleEngine initial = TestEngines.Compile(SourceA);
        var holder = new ReloadableRuleEngine(initial);
        var noDatasets = new RuleEngineOptions { GeoIpDatasets = [], GeoSiteDatasets = [], RuleSets = [] };

        RuleCompileResult withoutDatasets = holder.Reload(source);
        Assert.False(withoutDatasets.Success);
        Assert.Contains(withoutDatasets.Diagnostics, d => d.Code == RuleErrorCodes.UnknownDataset);
        Assert.Same(initial, holder.Current);
        Assert.Equal(MatchOutcome.Direct, holder.Current.Match(RuleMatchContext.FromDomain("a.test")).Outcome);

        RuleCompileResult emptyOptions = holder.Reload(source, noDatasets);
        Assert.False(emptyOptions.Success);
        Assert.Same(initial, holder.Current);

        GeoIpDataset custom = GeoIpDataset.Create("custom-geoip", "1", "unit test", "MIT", [new GeoIpEntry("203.0.113.0/24", "qq")]);
        var options = new RuleEngineOptions { GeoIpDatasets = [custom], GeoSiteDatasets = [], RuleSets = [] };
        RuleCompileResult withCustom = holder.Reload(source, options);
        Assert.True(withCustom.Success);
        Assert.NotNull(withCustom.Engine);
        Assert.Same(withCustom.Engine, holder.Current);
        Assert.Equal(MatchOutcome.Direct, holder.Current.Match(RuleMatchContext.FromIp(IPAddress.Parse("203.0.113.5"))).Outcome);

        // A later reload without the custom options is rejected; the engine compiled with them stays active.
        RuleCompileResult forgottenOptions = holder.Reload(source);
        Assert.False(forgottenOptions.Success);
        Assert.Same(withCustom.Engine, holder.Current);
        Assert.Equal(MatchOutcome.Direct, holder.Current.Match(RuleMatchContext.FromIp(IPAddress.Parse("203.0.113.5"))).Outcome);

        // The initial engine never saw the custom options.
        Assert.Equal(MatchOutcome.Direct, initial.Match(RuleMatchContext.FromDomain("a.test")).Outcome);
    }

    // ----- Immutable compiled engine surface -----

    [Fact]
    public void Engine_ExposesReadOnlyRuleAndGroupLists()
    {
        RuleEngine engine = TestEngines.Compile(
            "GROUP g type=manual nodes=n1,n2 selected=n1\n" +
            "RULE DOMAIN,a.test,DIRECT\n" +
            "RULE MATCH,REJECT\n");

        Assert.Equal(2, engine.Rules.Count);
        Assert.Single(engine.Groups);
        Assert.True(((IList<CompiledRule>)engine.Rules).IsReadOnly);
        Assert.True(((IList<ProxyGroup>)engine.Groups).IsReadOnly);
        Assert.Throws<NotSupportedException>(() => ((IList<CompiledRule>)engine.Rules).Add(engine.Rules[0]));
        Assert.Throws<NotSupportedException>(() => ((IList<ProxyGroup>)engine.Groups).Clear());
        Assert.Throws<NotSupportedException>(() => ((IList<CompiledRule>)engine.Rules)[0] = engine.Rules[1]);

        Assert.Equal(0, engine.Rules[0].Index);
        Assert.Equal(1, engine.Rules[1].Index);
        Assert.Equal("a.test", engine.Rules[0].Value);
        Assert.Equal(RuleType.Match, engine.Rules[1].Type);
        Assert.Equal(string.Empty, engine.Rules[1].Value);
    }

    [Fact]
    public void Engine_TryGetGroup_IsCaseSensitiveAndExposesDefinition()
    {
        RuleEngine engine = TestEngines.Compile(
            "GROUP g type=manual nodes=n1,n2 selected=n1\n" +
            "GROUP f type=fallback nodes=n1,n2\n" +
            "RULE MATCH,REJECT\n");

        Assert.True(engine.TryGetGroup("g", out ProxyGroup? group));
        Assert.NotNull(group);
        Assert.Equal("g", group.Name);
        Assert.Equal(ProxyGroupType.Manual, group.Type);
        Assert.Equal(["n1", "n2"], group.Nodes);
        Assert.Equal("n1", group.SelectedNode);

        Assert.True(engine.TryGetGroup("f", out ProxyGroup? fallback));
        Assert.NotNull(fallback);
        Assert.Equal(ProxyGroupType.Fallback, fallback.Type);
        Assert.Equal(["n1", "n2"], fallback.Nodes);
        Assert.Null(fallback.SelectedNode);

        Assert.False(engine.TryGetGroup("G", out ProxyGroup? missing));
        Assert.Null(missing);
        Assert.False(engine.TryGetGroup("unknown", out ProxyGroup? missing2));
        Assert.Null(missing2);
        Assert.Throws<ArgumentNullException>(() => engine.TryGetGroup(null!, out _));
    }

    [Fact]
    public void Engine_CompiledRules_ExposeNormalizedValueSourcePositionAndParsedForm()
    {
        const string source =
            "GROUP g type=manual nodes=n1 selected=n1\n" +
            "# a comment\n" +
            "RULE DOMAIN,Example.Test.,PROXY(g)\n" +
            "  RULE IP-CIDR6,2001:DB8:1::/48,DIRECT,no-resolve\n" +
            "RULE DST-PORT,443,REJECT\n" +
            "\n" +
            "RULE MATCH,REJECT\n";

        RuleEngine engine = TestEngines.Compile(source);

        Assert.Equal(4, engine.Rules.Count);

        CompiledRule domain = engine.Rules[0];
        Assert.Equal(0, domain.Index);
        Assert.Equal(RuleType.Domain, domain.Type);
        Assert.Equal("example.test", domain.Value);
        Assert.Equal(RuleAction.Proxy("g"), domain.Action);
        Assert.False(domain.NoResolve);
        Assert.Equal("RULE DOMAIN,Example.Test.,PROXY(g)", domain.RawRule);
        Assert.Equal(3, domain.Line);
        Assert.Equal(1, domain.Column);
        Assert.Null(domain.Cidr);
        Assert.Null(domain.Port);

        CompiledRule ipv6 = engine.Rules[1];
        Assert.Equal(1, ipv6.Index);
        Assert.Equal(RuleType.IpCidr6, ipv6.Type);
        Assert.Equal("2001:db8:1::/48", ipv6.Value);
        Assert.Equal(RuleAction.Direct, ipv6.Action);
        Assert.True(ipv6.NoResolve);
        Assert.Equal("RULE IP-CIDR6,2001:DB8:1::/48,DIRECT,no-resolve", ipv6.RawRule);
        Assert.Equal(4, ipv6.Line);
        Assert.Equal(3, ipv6.Column);
        Assert.NotNull(ipv6.Cidr);
        Assert.Equal("2001:db8:1::/48", ipv6.Cidr.ToString());
        Assert.True(ipv6.Cidr!.IsIPv6);
        Assert.Null(ipv6.Port);

        CompiledRule port = engine.Rules[2];
        Assert.Equal(2, port.Index);
        Assert.Equal(RuleType.DstPort, port.Type);
        Assert.Equal("443", port.Value);
        Assert.Equal(RuleAction.Reject, port.Action);
        Assert.False(port.NoResolve);
        Assert.Equal("RULE DST-PORT,443,REJECT", port.RawRule);
        Assert.Equal(5, port.Line);
        Assert.Equal(1, port.Column);
        Assert.Null(port.Cidr);
        Assert.Equal(443, port.Port);

        CompiledRule match = engine.Rules[3];
        Assert.Equal(3, match.Index);
        Assert.Equal(RuleType.Match, match.Type);
        Assert.Equal(string.Empty, match.Value);
        Assert.Equal(RuleAction.Reject, match.Action);
        Assert.False(match.NoResolve);
        Assert.Equal("RULE MATCH,REJECT", match.RawRule);
        Assert.Equal(7, match.Line);
        Assert.Equal(1, match.Column);
        Assert.Null(match.Cidr);
        Assert.Null(match.Port);
    }

    [Fact]
    public void Engine_Compile_ReturnsNoEngineOnFailure_AndResultCollectionsAreReadOnly()
    {
        RuleCompileResult failed = RuleEngine.Compile("RULE DOMAIN,a.test,MISSING\nRULE MATCH,DIRECT\n");
        Assert.False(failed.Success);
        Assert.Null(failed.Engine);
        Assert.NotEmpty(failed.Diagnostics);
        Assert.True(((ICollection<RuleDiagnostic>)failed.Diagnostics).IsReadOnly);

        RuleCompileResult ok = RuleEngine.Compile("RULE MATCH,DIRECT\n");
        Assert.True(ok.Success);
        Assert.Empty(ok.Diagnostics);
        Assert.NotNull(ok.Engine);
        Assert.Single(ok.Engine.Rules);
    }

    [Fact]
    public void Engine_RecompileOfSameSource_ProducesIndependentButEqualEngines()
    {
        RuleEngine first = TestEngines.Compile(SourceA);
        RuleEngine second = TestEngines.Compile(SourceA);

        Assert.NotSame(first, second);
        Assert.Equal(first.Rules.Count, second.Rules.Count);
        for (int i = 0; i < first.Rules.Count; i++)
        {
            Assert.Equal(first.Rules[i].Index, second.Rules[i].Index);
            Assert.Equal(first.Rules[i].Type, second.Rules[i].Type);
            Assert.Equal(first.Rules[i].Value, second.Rules[i].Value);
            Assert.Equal(first.Rules[i].Action, second.Rules[i].Action);
            Assert.Equal(first.Rules[i].NoResolve, second.Rules[i].NoResolve);
            Assert.Equal(first.Rules[i].RawRule, second.Rules[i].RawRule);
            Assert.Equal(first.Rules[i].Line, second.Rules[i].Line);
            Assert.Equal(first.Rules[i].Column, second.Rules[i].Column);
        }
    }

    // ----- Concurrency -----

    [Fact]
    public void ConcurrentMatching_OnASharedEngine_IsDeterministic()
    {
        RuleEngine engine = TestEngines.Compile(
            "GROUP g type=manual nodes=n1,n2 selected=n1\n" +
            "RULE DOMAIN,bad.test,REJECT\n" +
            "RULE DOMAIN-SUFFIX,example.test,PROXY(g)\n" +
            "RULE DST-PORT,22,DIRECT\n" +
            "RULE MATCH,REJECT\n");
        RuleRuntimeState runtime = RuleRuntimeState.Empty
            .WithNode("n1", true, TimeSpan.FromMilliseconds(5))
            .WithManualSelection("g", "n2");

        Parallel.For(0, 6000, i =>
        {
            switch (i % 6)
            {
                case 0:
                {
                    RuleMatchResult result = engine.Match(RuleMatchContext.FromDomain("BAD.test."), RoutingMode.Rule, runtime);
                    Assert.Equal(MatchOutcome.Reject, result.Outcome);
                    Assert.Equal(MatchKind.Rule, result.Kind);
                    Assert.Equal(0, result.RuleIndex);
                    Assert.Equal("bad.test", result.MatchedValue);
                    Assert.Empty(result.Skipped);
                    break;
                }

                case 1:
                {
                    RuleMatchResult result = engine.Match(RuleMatchContext.FromDomain("A.Example.TEST."), RoutingMode.Rule, runtime);
                    Assert.Equal(MatchOutcome.Proxy, result.Outcome);
                    Assert.Equal(1, result.RuleIndex);
                    Assert.Equal("example.test", result.RuleValue);
                    Assert.Equal("g", result.Group);
                    Assert.Equal("n2", result.ChosenNode);
                    Assert.Equal(MatchField.Domain, result.MatchedField);
                    Assert.Equal("a.example.test", result.MatchedValue);
                    Assert.Empty(result.Skipped);
                    break;
                }

                case 2:
                {
                    RuleMatchResult result = engine.Match(RuleMatchContext.FromIp(IPAddress.Parse("203.0.113.5"), port: 22), RoutingMode.Rule, runtime);
                    Assert.Equal(MatchOutcome.Direct, result.Outcome);
                    Assert.Equal(2, result.RuleIndex);
                    Assert.Equal(RuleAction.Direct, result.Action);
                    Assert.Equal(RuleAction.Direct, result.RuleAction);
                    Assert.Equal(MatchField.Port, result.MatchedField);
                    Assert.Equal("22", result.MatchedValue);
                    Assert.Equal([0, 1], result.Skipped.Select(s => s.RuleIndex));
                    break;
                }

                case 3:
                {
                    RuleMatchResult result = engine.Match(RuleMatchContext.FromIp(IPAddress.Parse("203.0.113.5"), port: 80), RoutingMode.Rule, runtime);
                    Assert.Equal(MatchOutcome.Reject, result.Outcome);
                    Assert.Equal(3, result.RuleIndex);
                    Assert.Equal(RuleType.Match, result.RuleType);
                    Assert.Null(result.MatchedField);
                    Assert.Equal([0, 1], result.Skipped.Select(s => s.RuleIndex));
                    break;
                }

                case 4:
                {
                    RuleMatchResult result = engine.Match(RuleMatchContext.FromIp(IPAddress.Parse("127.0.0.1")), RoutingMode.Rule, runtime);
                    Assert.Equal(MatchKind.ProtectedOverride, result.Kind);
                    Assert.Equal(MatchOutcome.Direct, result.Outcome);
                    Assert.True(result.ProtectedOverride);
                    Assert.Null(result.RuleIndex);
                    Assert.Empty(result.Skipped);
                    break;
                }

                default:
                {
                    RuleMatchResult result = engine.Match(RuleMatchContext.FromDomain("a.example.test"), RoutingMode.Global, runtime);
                    Assert.Equal(MatchKind.ModeGlobal, result.Kind);
                    Assert.Equal(MatchOutcome.Unavailable, result.Outcome);
                    Assert.False(result.Available);
                    Assert.Contains("no global proxy group", result.Reason);
                    break;
                }
            }
        });
    }

    [Fact]
    public async Task ConcurrentReadsDuringReloads_ObserveOnlyCompleteEngines()
    {
        RuleEngine engineA = TestEngines.Compile(SourceA);
        RuleEngine engineB = TestEngines.Compile(SourceB);
        var holder = new ReloadableRuleEngine(engineA);
        RuleMatchContext aContext = RuleMatchContext.FromDomain("a.test");
        RuleMatchContext otherContext = RuleMatchContext.FromDomain("other.test");
        int successfulReloads = 0;
        string lastGoodSource = SourceA;

        Task readerA = Task.Run(() =>
        {
            for (int i = 0; i < 4000; i++)
            {
                RuleEngine snapshot = holder.Current;
                RuleMatchResult result = snapshot.Match(aContext);
                Assert.Equal(2, snapshot.Rules.Count);
                bool snapshotIsSourceA = snapshot.Rules[0].Action == RuleAction.Direct;
                Assert.Equal(snapshotIsSourceA ? "RULE DOMAIN,a.test,DIRECT" : "RULE DOMAIN,a.test,REJECT", snapshot.Rules[0].RawRule);
                Assert.Equal(snapshotIsSourceA ? MatchOutcome.Direct : MatchOutcome.Reject, result.Outcome);
                Assert.Equal(0, result.RuleIndex);
                Assert.Equal(snapshotIsSourceA ? RuleAction.Direct : RuleAction.Reject, result.Action);
                Assert.NotNull(result.RawRule);
            }
        });

        Task readerB = Task.Run(() =>
        {
            for (int i = 0; i < 4000; i++)
            {
                RuleEngine snapshot = holder.Current;
                RuleMatchResult result = snapshot.Match(otherContext);
                Assert.Equal(2, snapshot.Rules.Count);
                bool snapshotIsSourceA = snapshot.Rules[0].Action == RuleAction.Direct;
                Assert.Equal(snapshotIsSourceA ? "RULE DOMAIN,a.test,DIRECT" : "RULE DOMAIN,a.test,REJECT", snapshot.Rules[0].RawRule);
                Assert.Equal(snapshotIsSourceA ? MatchOutcome.Reject : MatchOutcome.Direct, result.Outcome);
                Assert.Equal(1, result.RuleIndex);
                Assert.Equal(snapshotIsSourceA ? RuleAction.Reject : RuleAction.Direct, result.Action);
            }
        });

        Task writer = Task.Run(() =>
        {
            for (int i = 0; i < 240; i++)
            {
                if (i % 4 == 0)
                {
                    RuleEngine beforeFailedReload = holder.Current;
                    RuleCompileResult rejected = holder.Reload(InvalidReloadSource);
                    Assert.False(rejected.Success);
                    Assert.Null(rejected.Engine);
                    Assert.NotEmpty(rejected.Diagnostics);
                    Assert.Same(beforeFailedReload, holder.Current);
                }
                else
                {
                    string source = i % 2 == 0 ? SourceA : SourceB;
                    RuleCompileResult accepted = holder.Reload(source);
                    Assert.True(accepted.Success);
                    Assert.NotNull(accepted.Engine);
                    Assert.Empty(accepted.Diagnostics);
                    Assert.Same(accepted.Engine, holder.Current);
                    lastGoodSource = source;
                    successfulReloads++;
                }
            }
        });

        await Task.WhenAll(readerA, readerB, writer);

        Assert.True(successfulReloads > 0);
        RuleEngine finalEngine = holder.Current;
        RuleMatchResult finalA = finalEngine.Match(aContext);
        RuleMatchResult finalOther = finalEngine.Match(otherContext);
        if (lastGoodSource == SourceA)
        {
            Assert.Equal(MatchOutcome.Direct, finalA.Outcome);
            Assert.Equal(MatchOutcome.Reject, finalOther.Outcome);
        }
        else
        {
            Assert.Equal(MatchOutcome.Reject, finalA.Outcome);
            Assert.Equal(MatchOutcome.Direct, finalOther.Outcome);
        }

        // Both original snapshots are still intact after all reloads.
        Assert.Equal(MatchOutcome.Direct, engineA.Match(aContext).Outcome);
        Assert.Equal(MatchOutcome.Reject, engineA.Match(otherContext).Outcome);
        Assert.Equal(MatchOutcome.Reject, engineB.Match(aContext).Outcome);
        Assert.Equal(MatchOutcome.Direct, engineB.Match(otherContext).Outcome);
    }

    [Fact]
    public async Task ConcurrentReloads_AlwaysEndOnOneOfTheCompiledEngines()
    {
        var holder = new ReloadableRuleEngine(TestEngines.Compile(SourceA));
        var sources = new[] { SourceA, SourceB, "RULE MATCH,DIRECT\n", "RULE MATCH,REJECT\n" };

        Task[] writers = Enumerable.Range(0, 6).Select(w => Task.Run(() =>
        {
            for (int i = 0; i < 60; i++)
            {
                string source = sources[(w + i) % sources.Length];
                RuleCompileResult result = holder.Reload(source);
                Assert.True(result.Success);
                RuleEngine observed = holder.Current;
                Assert.InRange(observed.Rules.Count, 1, 2);
            }
        })).ToArray();

        await Task.WhenAll(writers);

        RuleEngine final = holder.Current;
        RuleMatchResult result = final.Match(RuleMatchContext.FromDomain("a.test"));
        Assert.True(result.Available);
        Assert.Contains(result.Outcome, new[] { MatchOutcome.Direct, MatchOutcome.Reject });
        Assert.Equal(0, result.RuleIndex);
        Assert.NotNull(result.RawRule);
        Assert.NotEmpty(result.RawRule!);
    }
}
