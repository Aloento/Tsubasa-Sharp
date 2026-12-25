# TUN, DNS, and rules: CLI entry point and limits

> Last updated: 2026-12-25 · Baseline `ae7c4c0` · Status: one live privileged TUN normal-lifecycle run in an isolated Linux netns; full G12/G13 still not passed, CLI rules remain narrow, DoH/DoT and the broader rule bridge are not wired into TUN, and the desktop has no TUN UI

[简体中文](../zh-CN/tun-dns-rules.md) · **English**

## What it is and what the run proved

`tun --profile PATH` is the committed foreground privileged IPv4 TUN command, backed by `TunnelHost`/`Tun.Runtime`, TUN device adapters, TcpStack terminator adapters, Routing, the DNS policy bridge and VpnHood/IP pipelines. It owns OS routes, interface DNS and a recovery journal; it is not a desktop UI feature or one-click VPN.

**The one live run performed** ([full evidence](../dev/evidence/live-tun-relay-2026-12-25-zh.md)): the `34ae414` binary ran for 75 seconds as root in an Ubuntu 24.04.5, kernel 7.0.0-1013-oracle environment with a veth network namespace and isolated `/etc`.

- Before TUN, TCP to the target timed out (curl exit 28). After start, half-default routes `0.0.0.0/1` and `128.0.0.0/1` plus `10.111.222.0/30` were effective, and `/etc/resolv.conf` pointed to the TUN peer `10.111.222.2`.
- A literal IPv4 HTTP marker succeeded; `example.org` and `example.net` returned HTTP 200 through fake-IP and relay; `DOMAIN-SUFFIX,example.com,REJECT` made DNS fail (curl exit 6); authenticated proxy UDP echo through the real TUN returned the correct payload.
- After 75 seconds it exited 0; interface and journal were removed and `/etc/resolv.conf` restored to `127.0.0.53`.

This is one Linux normal lifecycle and partial data-path evidence, **not** full G12/G13: there is no packet-capture leak acceptance, repeated crash/network-loss recovery, concurrency/soak, live Windows Wintun/macOS/Android run, IPv6/ICMP, TUN performance/CPU/RSS or Android UDP baseline. Do not claim system DNS is comprehensively leak-protected or TUN is ready for daily use.

## Command and platform prerequisites

```text
tun --profile PATH [--password PW] [--rules PATH] [--dns IP[,IP]] [--relay-ip IP]
    [--interface NAME] [--mtu N] [--journal PATH] [--wintun-dll PATH] [--create-adapter]
    [--linux-dns-backend resolvectl|resolvconf] [--system-dns IP[,IP]] [--run-seconds N]
```

- `--profile PATH` uses the strict client profile v1's server host/port, password environment-variable name and obfs prefix; `--password`/`--obfs`/`--obfs-prefix` override. FEC/HARQ/reorder are ignored with a warning on this streaming TUN path.
- `--relay-ip` is used for both the relay connection and bypass route; omitted means resolving the profile host IPv4 once before routes change. `--interface` defaults to `tsubasa0`; `--mtu` defaults to `1400` (`576..65535`).
- `--journal PATH` overrides `LocalApplicationData/TsubasaSharp/tunnel-host.journal.json`. Windows needs an existing Wintun adapter or `--create-adapter`; `wintun.dll` lives in the application directory or at `--wintun-dll`, and the repository does not distribute it.
- `--run-seconds N` takes `1..86400` and wires timeout cancellation to clean stop for automated validation; without it, the command runs until Ctrl+C.
- Linux requires root (or corresponding capabilities), `/dev/net/tun`, `CAP_NET_ADMIN`, iproute2 and the tooling for the chosen DNS backend; direct protection via `SO_BINDTODEVICE` also needs `CAP_NET_RAW`.
- Exit codes: 0 clean stop, 1 failure/pending restore, 2 usage. Help-listed errors include `E_TUN_RULES_UNREADABLE`, `E_TUN_RULES_INVALID`, `E_TUN_RULES_UNSUPPORTED`, `E_TUN_RELAY_ADDRESS`, `E_TUN_RUN_FAILED`, `E_TUN_STOP_FAILED`, `E_TUN_RESTORE_PENDING`; pre-start rejection happens before routes change.

## Accepted rule subset

`--rules PATH` reads at most 1 MiB. Defaults are `GROUP g type=manual nodes=relay selected=relay` plus `RULE MATCH,PROXY(g)`. The CLI accepts only `GROUP`, `DOMAIN`/`DOMAIN-SUFFIX` with PROXY/REJECT, and final `MATCH,PROXY(group)`/`MATCH,REJECT`/`MATCH,DIRECT`; other rule types or unrepresentable policy are rejected before start.

```text
GROUP g type=manual nodes=relay selected=relay
RULE DOMAIN-SUFFIX,example.com,REJECT
RULE MATCH,PROXY(g)
```

- **PROXY/REJECT:** domain PROXY is forwarded through relay; domain REJECT is refused at the DNS policy point. The default fake-IP range `198.18.0.0/16` is designed so proxied names resolve via relay and must not be treated as real target IPs.
- **Final `MATCH,DIRECT`:** accepted only when the platform can construct direct-socket protection for the captured upstream: Linux `SO_BINDTODEVICE`; Windows `IP_UNICAST_IF`/`IPV6_UNICAST_IF` plus binding the upstream local address. Otherwise it is refused before start. With `MATCH,DIRECT`, the resolver default for unmatched names is direct real-IP DNS (no fake-IP), and direct TCP/UDP must use protected sockets.
- **Domain-dependent DIRECT remains refused:** every non-MATCH `DIRECT` rule is refused so an incompletely represented domain-dependent direct path cannot bypass or loop back into TUN. Seeing DIRECT in help does not make arbitrary DIRECT usable.
- **Library versus CLI gap:** the `Rules`/`Routing` DNS policy bridge extends to DOMAIN keyword/regex, GeoSite and RuleSet domain entries; IP/CIDR/port/GeoIP/process conditions stop at the first gap with an explicit report. CLI TUN does not wire these full rules and never pretends an untranslated rule is supported.

## DNS takeover and restoration

- `--dns IP[,IP]` takes 1–4 IPv4 upstreams, defaulting to `1.1.1.1,9.9.9.9`; these direct upstreams receive bypass routes so resolution does not loop into TUN.
- The OS DNS sink defaults to tunnel peer `TunnelAddress + 1`, so ordinary app DNS queries are routed into TUN and handled by `DnsResolver`/the policy bridge for fake-IP and domain rules. `--system-dns IP[,IP]` can override the OS sink, but it must be a usable host in the tunnel subnet and must differ from the tunnel address, upstream resolvers and relay bypass; otherwise startup is refused.
- `--linux-dns-backend resolvectl` is the default and uses per-link systemd-resolved. `resolvconf` is Linux-only: it atomically writes the tunnel sink into `/etc/resolv.conf`, journals the previous target/file contents, and restores it exactly on exit. The isolated netns run used this `resolvconf` backend (its systemd-resolved is not netns-aware); this is not validation on a normal Linux desktop or Windows/macOS.
- The DNS data plane remains IPv4/UDP plus a proxy resolver interface, without IPv6 or full DNS leak protection. Apps may ignore system DNS, use their own DoH/DoT or take other paths. There is no standalone system-wide port-53 proxy/daemon.

## Current proxy UDP and DoH/DoT boundaries

- **Proxy UDP is live:** authenticated relay/socks5 handshake capability is `0x108` (streams `0x8` + UDP extension `0x100`). TUN `UdpNat` hands associated UDP flows to `RelayProxyUdpTransport`, forwarded through the relay datagram protocol. Each flow's target is fixed and validated by relay; service is best effort with no retransmission/ordering, a bounded queue records drops, a single relay has no automatic reconnect, and a flow fails closed if relay does not negotiate or rejects it, never falling back to direct. Idle NAT eviction does not close self-created TCP relay flows.
- The run returned the correct payload for authenticated proxy UDP echo; library tests and this one Linux TUN run passed. It is not validated on the public Internet or Windows/macOS/Android. ICMP and other non-TCP/UDP protocols are not forwarded.
- **DoH/DoT are library-level only:** `DnsTls`, `DnsTransportFactory` and related code implement DoT/DoH transport and factory with loopback/unit tests, but **are not wired into TUN upstream selection, `--dns`, desktop UI or an online TUN validation**. Library existence does not mean system DNS is encrypted or CLI TUN uses DoH/DoT.
- **Bundled rule data:** `data/rule-data` (about 4.1 MB) contains v2fly GeoSite 115745 entries (MIT), MetaCubeX GeoIP-lite 15642 entries, ads/private-domain/CN-IP/private-IP RuleSets, with sources/licenses and a SHA-256 manifest; derivatives are GPL-3.0-only. `RuleDataLoader.LoadBundle("data/rule-data/manifest.json")` validates paths/hashes/counts and can merge into built-ins at library level; there is no runtime download. This is repository data for libraries/future rule products, not evidence CLI TUN loads all these rules.

## Still unfinished

- UI TUN capture, rule/DNS editor, DNS backend selection and upstream configuration; Android production engine factory and device acceptance.
- Full non-domain rules, process routing, GeoIP productization, DoH/DoT wiring into TUN, IPv6, ICMP and system port-53 takeover.
- Leak packet capture, crash/network-loss recovery matrix, cross-platform TUN live runs, soak and performance (G12/G13/G14 not passed).
- Before a safe experiment read [Security and privacy](security-privacy.md), [Uninstall and recovery](uninstall-recovery.md) and the [CLI reference](cli.md); run only in an authorized, disposable, clean-interface environment.

---

[简体中文](../zh-CN/tun-dns-rules.md) · [English](tun-dns-rules.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [progress evidence (Chinese)](../dev/evidence/plan-progress-2026-12-25-zh.md) · [live TUN run evidence (Chinese)](../dev/evidence/live-tun-relay-2026-12-25-zh.md)
