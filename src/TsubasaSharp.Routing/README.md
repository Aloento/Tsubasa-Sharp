# TsubasaSharp.Routing

Product adapters that connect the existing Rules, Dns and Client.Net foundations. This is a new library slice with its own project and test project; it does not add work to any existing project.

## Public API

### Flow routing

`RuleFlowRouter : IFlowRouter` (namespace `TsubasaSharp.Routing`) has two constructors:

```csharp
RuleFlowRouter(RuleEngine engine, IFakeIpDomainLookup? fakeIpLookup = null, Func<FlowRoutingSnapshot>? stateProvider = null)
RuleFlowRouter(RuleEngine engine, RoutingMode mode, RuleRuntimeState? runtime = null, IFakeIpDomainLookup? fakeIpLookup = null)
FlowDecision Decide(FlowKey flow, string? domain)
```

The first form uses Rule mode with an empty runtime state unless a provider supplies snapshots. The provider is invoked once per decision. The second form fixes the mode and runtime state at construction.

- `FlowRoutingSnapshot(RoutingMode mode, RuleRuntimeState? runtime = null)`: immutable `Mode` and `Runtime` plus static `Default` (Rule mode, empty runtime).
- `IFakeIpDomainLookup.TryGetDomain(TsubasaSharp.Client.Net.IpAddress address, out string domain)`.
- `FakeIpDomainLookup`: constructed from a `FakeIpAllocator` or a `DnsResolver`; exposes `Allocator` and implements the lookup by converting the client address's raw bytes to `System.Net.IPAddress`. It calls only `FakeIpAllocator.TryGetDomain`: no `TryAcquire`, no lease, no TTL refresh or release.
- `ResolverDnsInterceptor : IDnsInterceptor`: constructed from a `DnsResolver`, exposes `Resolver`, and implements `InterceptAsync(DnsInterceptRequest, CancellationToken)`.
- `DnsPolicyRoutingBridge.Build(RuleEngine)` returns `DnsPolicyBridgeResult`; `CreatePolicy(RuleEngine)` returns just its `DnsPolicy`. The result exposes `Policy`, `Rules`, `DefaultAction`, `TranslatedRuleIndexes`, `StopGap` and `TranslationStoppedAtRuleIndex`. `DnsPolicyBridgeGap` records the stopping rule's index, type and reason.

#### Routing semantics

- A non-blank caller-supplied domain wins. Otherwise the router calls the injected reverse lookup once; a hit is the original domain. No hit means the engine is called without a domain, so destination IP/port rules still apply. The destination IP is always the packet's actual (possibly fake) IP, so IP rules see the fake address.
- `RuleFlowRouter` passes only domain, destination IP and destination port to `RuleMatchContext`; `IpWasResolved` remains false and process name is absent. The client IP is converted from raw bytes without parsing text. There is no DNS lookup, probing or process discovery in this adapter.
- Outcomes are mapped directly: `Direct -> Direct`, `Reject -> Reject`, `Proxy -> Proxy`. `Unavailable`, `Unmatched`, unknown outcomes, destination port 0, a null/exception-throwing state provider, a reverse-lookup exception and an engine exception become **Proxy** (fail closed). An explicit `Reject` comes only from the engine; the adapter's failure path is always Proxy.
- Rules semantics are preserved rather than second-guessed: Direct mode, protected destinations, Global-mode group selection, private defaults and an explicitly authored catch-all `MATCH,DIRECT` keep the outcome the engine returned. Unknown names become Proxy when the catch-all asks for a proxy group. `MATCH,PROXY` on a private destination keeps the engine's PrivateDefault Direct downgrade.
- `FlowDecision.Reason` contains only fixed stage/outcome text, rule index/type and safe enum names. Engine reason text, domains, addresses, raw rules, group/node names and exception messages are not copied.
- The existing Rules library has no DNS-only direct-IP hint mechanism; this adapter adds none. Its `IpWasResolved` input is not used for matching.

### DNS interception

`ResolverDnsInterceptor.InterceptAsync` parses the request payload with `DnsCodec.TryParse` (malformed input returns null and drops), calls `DnsResolver.ResolveAsync(DnsMessage, CancellationToken)`, and serializes the response with `DnsCodec.Serialize`. It restores the request ID, marks the response bit, copies the original question list and preserves the resolver's opcode/answers/RCODE/EDNS. Caller cancellation propagates. Any other resolver or serialization failure is returned as SERVFAIL with the original ID/question when encodable, otherwise null; it never escapes the adapter and never triggers a direct query. DNS policy, transport selection, cache and fake-IP behavior remain entirely in `DnsResolver`; the adapter has no fake-IP branch. A/AAAA handling is therefore exactly the resolver policy's (including empty proxy AAAA answers when IPv6 is disabled or fake-IP mode is active).

### DNS policy bridge

`DnsPolicyRoutingBridge` is a conservative, one-way projection of the routing engine's rules into a DNS-only policy. It never reads runtime state or performs DNS.

| Routing rule | DNS result |
| --- | --- |
| `DOMAIN` | ordered Exact rule with the same Direct/Proxy/Reject intent (Reject becomes Block) |
| `DOMAIN-SUFFIX` | ordered Suffix rule with the same intent |
| `IP-CIDR`, `IP-CIDR6`, `DST-PORT`, `GEOIP`, `PROCESS-NAME` | ignored; they cannot change DNS policy |
| `DOMAIN-KEYWORD`, `GEOSITE`, `RULE-SET` | not expressible; translation stops at this rule |
| `MATCH` | never translated; translation stops and the default remains Proxy |

The default is always `DnsPolicyAction.Proxy`, even if the routing catch-all is Direct or Reject. Stopping at an unrepresentable domain matcher means later direct rules cannot bypass an earlier keyword/geosite/ruleset matcher: those names use proxy DNS instead. `StopGap` and `TranslatedRuleIndexes` make this limitation visible. Rules are not given a QTYPE constraint. This is an approximation, not a total rule equivalence; unsupported cases err toward Proxy DNS, not Direct DNS.

## Thread safety and dependency boundaries

- The project references only `TsubasaSharp.Rules`, `TsubasaSharp.Dns` and `TsubasaSharp.Client.Net` by relative path; there are no new NuGet dependencies or analyzer suppressions.
- `RuleFlowRouter` instances are immutable after construction. A supplied state provider and custom lookup must be thread-safe; the provider is called once per decision, and the returned snapshot is used for that entire decision. `FlowRoutingSnapshot`, `RuleRuntimeState`, compiled rules and the DNS policy are immutable by design. `RuleEngine` and the resolver/allocator are the thread-safe building blocks they already document.
- `ResolverDnsInterceptor` has no mutable state. `FakeIpDomainLookup` only forwards to the allocator's lock-protected read-only reverse lookup. `DnsPolicyRoutingBridge` is stateless and returns a fresh immutable result.
- If the state provider and lookup are updated independently, a single decision may observe the state provider's snapshot before the lookup runs. Use one coordinator if those facts must change atomically.

## Runtime integration and remaining limits

- `TsubasaSharp.Tun.Runtime` now composes `RuleFlowRouter`, `ResolverDnsInterceptor` and `FakeIpDomainLookup` into `TunDataPlane` (registered in `TsubasaSharp.slnx`). Routing tests also run as part of the full solution.
- `TsubasaSharp.TunnelHost` composes that data plane with OS interface/route/DNS ownership and the CLI `tun` command exposes it. A privileged Linux network-namespace run is recorded in [live TUN evidence](../../docs/dev/evidence/live-tun-relay-2026-12-25-zh.md); Windows/macOS/Android product wiring is incomplete and this is not a G12/G13 acceptance claim.
- The policy bridge is opt-in: callers pass `bridge.Rules` and `bridge.DefaultAction` to `DnsResolverOptions`. It now translates domain rules, GeoSite and RuleSet domain entries; IP/CIDR/port/GeoIP/process rules remain IP-flow decisions and stop the DNS translation at the first unsupported rule, which is reported as a visible gap rather than silently skipped. Reloads and new runtime snapshots are not observed; publish a new snapshot or rebuild the resolver/policy explicitly.
- Real-IP direct resolutions are not mapped back to domains. Domain-aware routing after direct DNS requires a caller-supplied domain; only fake-IP mappings have an automatic reverse lookup.
- The runtime supplies no upstream health probes. `NodeState` values must be supplied; latency/fallback groups treat missing nodes as unhealthy and the adapter returns Proxy on an unavailable outcome.
- `PROCESS-NAME` routing rules cannot match through this adapter because `FlowKey` carries no process fact. The DNS bridge ignores process rules as documented.

## Verification

```powershell
dotnet build src/TsubasaSharp.Routing/TsubasaSharp.Routing.csproj -c Release
dotnet test tests/TsubasaSharp.Routing.Tests/TsubasaSharp.Routing.Tests.csproj -c Release
```

The test project uses only in-memory `IDnsTransport` fakes and never opens a socket. The 56 Fact/Theory cases cover routing rules and failure paths, fake-IP restoration, DNS parsing/serialization, policy mapping, offline transports and cancellation; see the test files for the exact cases.
