using System.Globalization;
using TsubasaSharp.Client.Net;
using TsubasaSharp.Rules;
using DnsIpAddress = System.Net.IPAddress;

namespace TsubasaSharp.Routing;

/// <summary>
/// Production adapter from the Client.Net flow-routing seam to an immutable Rules engine.
///
/// Routing facts are limited to the destination address, destination port and (when available)
/// the original domain. The engine's decisions are preserved: an explicit MATCH, Direct mode,
/// protected/private defaults and Global-mode selection all keep their Rules semantics.
///
/// Fail-closed policy: Unavailable, Unmatched, unknown outcomes, invalid ports and exceptions
/// from the state provider, reverse lookup or engine become PROXY. The adapter never turns an
/// unknown or failed evaluation into DIRECT. An explicit RuleEngine REJECT remains REJECT;
/// an explicit engine DIRECT (including a caller-authored MATCH,DIRECT rule) remains DIRECT.
///
/// Reasons are composed only from fixed stage text, rule index/type and safe enum names.
/// Engine reason text, domains, addresses, raw rules, group names, node names and exception
/// messages are never copied into <see cref="FlowDecision.Reason"/>.
///
/// Instances are immutable and safe for concurrent use. A state provider and a custom lookup
/// must be safe for concurrent calls; a provider is invoked exactly once per decision.
/// </summary>
public sealed class RuleFlowRouter : IFlowRouter
{
    private readonly RuleEngine _engine;
    private readonly IFakeIpDomainLookup? _fakeIpLookup;
    private readonly Func<FlowRoutingSnapshot>? _stateProvider;
    private readonly FlowRoutingSnapshot _fixedSnapshot;

    /// <summary>
    /// Creates a router with Rule mode and an empty runtime state unless <paramref name="stateProvider"/>
    /// supplies a snapshot. The provider is called once per decision and must be thread-safe.
    /// </summary>
    public RuleFlowRouter(
        RuleEngine engine,
        IFakeIpDomainLookup? fakeIpLookup = null,
        Func<FlowRoutingSnapshot>? stateProvider = null)
    {
        ArgumentNullException.ThrowIfNull(engine);
        _engine = engine;
        _fakeIpLookup = fakeIpLookup;
        _stateProvider = stateProvider;
        _fixedSnapshot = FlowRoutingSnapshot.Default;
    }

    /// <summary>Creates a router whose mode and runtime state are fixed at construction.</summary>
    public RuleFlowRouter(
        RuleEngine engine,
        RoutingMode mode,
        RuleRuntimeState? runtime = null,
        IFakeIpDomainLookup? fakeIpLookup = null)
    {
        ArgumentNullException.ThrowIfNull(engine);
        _engine = engine;
        _fakeIpLookup = fakeIpLookup;
        _fixedSnapshot = new FlowRoutingSnapshot(mode, runtime);
    }

    /// <summary>Decide one flow from the rules engine outcome, failing closed to PROXY on uncertainty.</summary>
    public FlowDecision Decide(FlowKey flow, string? domain)
    {
        if (flow.DestinationPort is < 1 or > 65535)
            return FlowDecision.Proxy("Destination port is invalid; fail closed=PROXY.");

        FlowRoutingSnapshot snapshot;
        Func<FlowRoutingSnapshot>? provider = _stateProvider;
        if (provider is null)
        {
            snapshot = _fixedSnapshot;
        }
        else
        {
            try
            {
                snapshot = provider();
            }
            catch (Exception)
            {
                return FlowDecision.Proxy("Routing state provider failed; fail closed=PROXY.");
            }

            if (snapshot is null)
                return FlowDecision.Proxy("Routing state provider returned no snapshot; fail closed=PROXY.");
        }

        DomainOrigin origin = DomainOrigin.Unavailable;
        if (!string.IsNullOrWhiteSpace(domain))
        {
            origin = DomainOrigin.Caller;
        }
        else
        {
            // A blank caller value is not a domain. Only then consult the reverse mapping,
            // so an explicitly supplied domain always wins, even when the IP is a fake IP.
            domain = null;
            IFakeIpDomainLookup? lookup = _fakeIpLookup;
            if (lookup is not null)
            {
                try
                {
                    if (lookup.TryGetDomain(flow.DestinationAddress, out string mappedDomain)
                        && !string.IsNullOrWhiteSpace(mappedDomain))
                    {
                        domain = mappedDomain;
                        origin = DomainOrigin.FakeIp;
                    }
                }
                catch (Exception)
                {
                    return FlowDecision.Proxy("Fake-IP reverse lookup failed; fail closed=PROXY.");
                }
            }
        }

        try
        {
            // Do not parse ToString(): raw bytes preserve address family and IPv4-mapped IPv6
            // representation. The engine normalizes mapped addresses itself.
            var destination = new DnsIpAddress(flow.DestinationAddress.GetAddressBytes());
            var context = new RuleMatchContext(domain, destination, flow.DestinationPort);
            RuleMatchResult result = _engine.Match(context, snapshot.Mode, snapshot.Runtime);
            return Map(result, origin);
        }
        catch (Exception)
        {
            return FlowDecision.Proxy("Rules engine failed; fail closed=PROXY.");
        }
    }

    private static FlowDecision Map(RuleMatchResult result, DomainOrigin origin)
    {
        string prefix = origin switch
        {
            DomainOrigin.Caller => "Domain from caller. ",
            DomainOrigin.FakeIp => "Domain restored from fake-IP mapping. ",
            _ => "No domain available. ",
        };

        if (result is null)
            return FlowDecision.Proxy(prefix + "Rules engine returned no result; fail closed=PROXY.");

        return result.Outcome switch
        {
            MatchOutcome.Direct => FlowDecision.Direct(prefix + "RuleEngine=DIRECT (" + DirectDetail(result) + ")."),
            MatchOutcome.Reject => FlowDecision.Reject(prefix + "RuleEngine=REJECT (" + RuleLabel(result) + ")."),
            MatchOutcome.Proxy => FlowDecision.Proxy(prefix + "RuleEngine=PROXY (" + ProxyDetail(result) + ")."),
            MatchOutcome.Unavailable => FlowDecision.Proxy(prefix + "RuleEngine=UNAVAILABLE; fail closed=PROXY."),
            MatchOutcome.Unmatched => FlowDecision.Proxy(prefix + "RuleEngine=UNMATCHED; fail closed=PROXY."),
            _ => FlowDecision.Proxy(prefix + "RuleEngine returned an unknown outcome; fail closed=PROXY."),
        };
    }

    private static string DirectDetail(RuleMatchResult result) => result.Kind switch
    {
        MatchKind.Rule => RuleLabel(result) + " matched",
        MatchKind.ModeDirect => "Direct mode bypassed rules and proxy groups",
        MatchKind.ProtectedOverride => "protected destination override",
        MatchKind.PrivateDefault => "private destination default",
        MatchKind.ModeGlobal => "Global mode",
        _ => "outcome supplied by Rules engine",
    };

    private static string ProxyDetail(RuleMatchResult result) => result.Kind switch
    {
        MatchKind.Rule => RuleLabel(result) + " matched and its proxy group is available",
        MatchKind.ModeGlobal => "Global mode selected an available proxy group",
        _ => "Rules engine supplied an available proxy outcome",
    };

    private static string RuleLabel(RuleMatchResult result)
    {
        if (result.RuleIndex is not int index)
            return "an unindexed rule";
        string type = result.RuleType is RuleType ruleType ? ruleType.ToString() : "unknown";
        return "rule #" + index.ToString(CultureInfo.InvariantCulture) + " (" + type + ")";
    }

    private enum DomainOrigin
    {
        Unavailable,
        Caller,
        FakeIp,
    }
}
