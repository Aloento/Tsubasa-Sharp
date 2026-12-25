# TUN, DNS, and rules: libraries only, not wired

> Last updated: 2026-12-25 · Status: libraries, adapters, seams, and offline tests only; **not a usable product capability**

[简体中文](../zh-CN/tun-dns-rules.md) · **English**

## Bottom line

The committed CLI has no `tun` command or TUN mode, and desktop Settings has no TUN/DNS/rule editor or enable control. Desktop apps do not create TUN interfaces, change OS routes, or take over port 53. `Client.Net`, `Dns`, `Rules`, `Routing`, and `TcpStack` are committed **library slices with unit tests**, not wired into a real session or platform host; there is no evidence that G12, G13, or G14 passed. The Android VpnService host is committed (`5fa8d0a`) with a consent/notification/TUN lifecycle and an engine seam, but no engine factory is registered; it reports `Blocked`/`EngineUnavailable` and never `Running`. That is not a working phone VPN.

The table separates library contents from target behavior in [PLAN](../PLAN.md), so architecture is not a claim of available features.

## What the library slices actually contain

| Component | Implemented and covered by slice tests | Clearly not done/verified |
|---|---|---|
| `TsubasaSharp.Client.Net` | IPv4 header/checksum, UDP/TCP codecs, abstract TUN packet pipeline, UDP NAT (capacity 1024, idle 60 s, ports 40000–49999), TCP terminator boundary; 139 tests | No wired real TUN or product VpnHood terminator; no complete IPv6 product policy; no OS routes, loopback protection, privileged helper, reinstall, or performance measurement |
| `TsubasaSharp.Tun` | `c2801e4` commits Linux TUN and Windows Wintun device adapter libraries, options/validation, and backpressure helpers with unit tests | Not wired into the CLI/UI or a session; Windows requires an externally supplied `wintun.dll` and the repository bundles no driver. No real interface/route/DNS, privileged helper, recovery, or performance acceptance; not a product TUN |
| `TsubasaSharp.TcpStack` | `9b6dff8` adapts VpnHood.Net.TcpStack 9.1.908: `VpnHoodTcpTerminator` implements the `Client.Net` TCP terminator boundary, accepts handler streams, and adds bounded queues/flow limits with tests | No default routing or dialer, and not wired into the product/CLI/session; no product TCP termination acceptance |
| `TsubasaSharp.Dns` | DNS wire format, TTL cache, fake-IP allocator (`198.18.0.0/16`), policy resolver, and UDP/TCP/DoH/DoT transport interfaces; 132 tests | DoH/DoT has offline fake transports only, no real TLS or network validation; no physical-interface binding; not wired to TUN or system port 53; no complete leak test |
| `TsubasaSharp.Rules` | Rule parser/compiler/reloadable engine, Direct/Global/Rule modes, manual/latency/fallback groups, GeoIP/GeoSite/RuleSet metadata; 342 tests | No remote dataset download; not wired into real session routing or CLI/UI selection; no usable runtime rule-hit diagnostics |
| `TsubasaSharp.Routing` | `294c6c0` adds product adapters `RuleFlowRouter`, `DnsPolicyRoutingBridge`, `ResolverDnsInterceptor`, and `FakeIpDomainLookup` bridging Rules/Dns/Client.Net; proxy failures fail closed; 56 offline tests | No TUN, DNS server, proxy, dialer, or runtime session wiring; no default policy, system route/DNS changes, or G12/G13 acceptance |
| `TsubasaSharp.FakeTcp`, `Carrier` | `fa9739a` routes production connections through a reliable endpoint (library/tests); `0b76dc1` adds a stateful UDP/fake-TCP coordinator with fail-closed blocked state and deterministic fake tests | Not wired into the CLI/UI or a real data plane; no real performance, real adapter integration, cross-host switch, or G2/G8 pass |

Boundaries of the earlier slices are recorded in the [M6/M7 slice evidence](../dev/evidence/m6-m7-slices-zh.md) and the [Client.Net spec](../dev/specs/m7-client-net-zh.md), [DNS spec](../dev/specs/m7-dns-zh.md), and [rules spec](../dev/specs/m7-rules-zh.md), all in Chinese. Later library READMEs are under `src/TsubasaSharp.Routing`, `src/TsubasaSharp.TcpStack`, and `src/TsubasaSharp.Client.Relay`.

## Behavior designed in PLAN (not implemented)

The following comes from the system architecture in [PLAN](../PLAN.md). It is a future implementation/acceptance target and **cannot be enabled today**:

- **Global TUN capture:** create a platform TUN and handle connection tracking, DNS decisions, user-space TCP termination/streams, UDP NAT, or protected direct sockets through a packet pipeline. Carrier, control channel, bootstrap DNS, and direct paths need self-protection, plus platform route/DNS recovery and loopback protection. None is wired now.
- **fake-IP and split DNS:** TUN would default proxied domains to fake-IP and direct domains to real resolution; domestic/direct DNS and encrypted DNS over the tunnel would be separated, with no fallback to direct DNS if proxy DNS fails; plaintext port-53 queries would enter an internal resolver. Today there is only a fake-IP allocator and DNS library interfaces: no TUN, port-53 binding, or network leak acceptance.
- **No guarantee that all DNS is leak-free:** even at target, TUN would cover plaintext 53, not decrypt or MITM DoH/DoT; encrypted queries can only be routed by connection rules. Today there is no system-level DNS protection at all.
- **Rule routing:** Rule would match ordered domain/IP/etc. rules, with Global/Direct as runtime modes. The target default China policy sends non-domestic traffic through a proxy, does not default unknown traffic to direct, and blocks when the proxy is unavailable rather than silently going direct. Today there is no CLI/UI mode switch, product rule data, or default routing.
- **IPv6 off by default:** the target allocates no v6 address/route/DNS and drops/logs v6 packets. The current Client.Net slice is an IPv4 pipeline with no complete IPv6 product policy.
- **G12/G13/G14:** these require real route/DNS/proxy residue, loopback protection, permission-denied, crash-recovery, TUN performance/CPU/RSS, and UI/mobile lifecycle acceptance. None has passed.

## Do not confuse this with the China profile candidate

`china-lossy-v1` is only a candidate preset for the preview profile form (FEC generation 16, repairs 8, HARQ/reorder/obfuscation off). It comes from the v19 public CN–NL goodput result and is not a global optimum; it contains no TUN, DNS, or rule policy. The China profile's "TUN default, Rule mode, domestic direct and encrypted DNS" design in PLAN chapter 7 is not implemented. See [Configuration and local data](configuration.md) and the [v19 report](../dev/benchmarks/public-links-v19-zh.md).

## What you can and cannot do now

You can use the libraries for development, unit tests, or studying their specs, and you can use the local mixed SOCKS5/HTTP preview only for explicitly configured apps as described in [Proxy modes and limits](proxy-modes.md). Share import/QR belongs to the configuration tooling, not traffic routing. Do not try to enable routing through a nonexistent `--tun`/UI switch, and do not hand-edit system routes or DNS to mimic the product: this repository has no verified recovery procedure for that. Systems needing global capture or DNS leak protection should not deploy this preview in place of a mature proxy product.

---

[简体中文](../zh-CN/tun-dns-rules.md) · [English](tun-dns-rules.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 slice evidence (Chinese)](../dev/evidence/m6-m7-slices-zh.md)
