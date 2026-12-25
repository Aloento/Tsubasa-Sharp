# TUN, DNS, and rules: CLI entry point and limits

> Last updated: 2026-12-25 · Baseline `c2a23b1` · Status: privileged foreground `tun` CLI exists, composing real host/data-plane libraries; **no real TUN has been executed in this checkout**, no desktop TUN UI, and IPv4/rules/DNS limits remain

[简体中文](../zh-CN/tun-dns-rules.md) · **English**

## Bottom line

The CLI now has a committed `tun --profile PATH` command (`2f41ed0`) backed by `TunnelHost`, `Tun.Runtime`, the TUN device adapters, TcpStack terminator adapter, Routing and DNS-policy bridges. It is a **foreground, elevated IPv4 TUN session**, not a background VPN service and not wired into the desktop UI (the UI capture mode has no usable TUN path). Its actual OS route/DNS mutation and recovery have only been tested with fake/injected platform and process seams. This checkout has **not started a real privileged TUN** on Windows Wintun or Linux `/dev/net/tun`. Do not expect a finished product or attempt it on a primary network.

The committed tests for the front end cover help, argument validation, composition and error guards without starting a TUN. `TunnelHost` tests use fake devices/platforms/process runners; live Windows/Linux network and privilege behavior remains unvalidated. G12 (real TUN/DNS/rules/system-proxy integration) and G13 (TUN performance) are not passed.

## The `tun` command

```text
tsubasa-sharp tun --profile PATH [--password PW] [--rules PATH] [--dns IP[,IP]] [--relay-ip IP]
    [--interface NAME] [--mtu N] [--journal PATH] [--wintun-dll PATH] [--create-adapter]
```

Run it only in a foreground terminal with administrator/root rights on an authorized, disposable host. It requires a version-1 client profile; `--password` overrides the profile password environment variable and is never printed, but its value is visible in process argv/process listings; prefer the environment variable. It ignores the profile FEC/HARQ/reorder settings because it uses TCP relay streams, not the UDP FEC data plane; the profile supplies server host/port, the password env name, and obfuscation prefix. See the [CLI reference](cli.md) for option syntax and exit codes.

Defaults: interface `tsubasa0`, MTU `1400` (576–65535), DNS servers `1.1.1.1,9.9.9.9` (the help calls these direct-rule DNS servers; current CLI rejects DIRECT rules), and default rules `GROUP g type=manual nodes=relay selected=relay` plus `RULE MATCH,PROXY(g)`. `--relay-ip` is an IPv4 address used for the relay connection and its bypass route; when omitted it is resolved once from the profile server before routes change. `--dns` accepts 1–4 comma/space-separated IPv4 addresses. The journal defaults to `LocalApplicationData/TsubasaSharp/tunnel-host.journal.json`; `--journal PATH` overrides it.

Exit codes: **0** stopped cleanly, **1** operation failed (or restoration remains pending), **2** usage error. Help-listed stable error codes include `E_TUN_RULES_UNREADABLE`, `E_TUN_RULES_INVALID`, `E_TUN_RULES_UNSUPPORTED`, `E_TUN_RELAY_ADDRESS`, `E_TUN_RUN_FAILED`, `E_TUN_STOP_FAILED`, `E_TUN_RESTORE_PENDING` (invalid combined host options can surface as `E_TUN_OPTIONS_INVALID`). A nonzero error does not mean OS state is clean: inspect pending-restore/journal state.

## Accepted rules and what is fail-closed

`--rules PATH` loads at most 1 MiB of rule text. The DNS-policy bridge is deliberately narrow: the current command accepts:

- `GROUP` lines (for example the default manual group selecting the relay);
- `DOMAIN` and `DOMAIN-SUFFIX` rules with PROXY or REJECT actions;
- a final `MATCH,PROXY(group)` or `MATCH,REJECT` catch-all.

Every DIRECT rule (including DOMAIN/DOMAIN-SUFFIX with DIRECT), other rule types, missing/failed final catch-all, invalid syntax, or an unreadable/oversized file is rejected before a tunnel starts (`E_TUN_RULES_*`; DIRECT and unsupported rule shapes use `E_TUN_RULES_UNSUPPORTED`). No accepted rule can route direct: there is no socket protector or interface-bound direct bypass that could loop back into the TUN. This guard exists so every DNS answer stays fail-closed through fake-IP and proxy policy: proxied names receive fake-IP addresses and the final catch-all cannot silently send unmatched traffic direct. It is not the full Rules library surface: no IP/process/port/GeoIP/GeoSite/RuleSet routing, remote dataset download, rule-set UI, or rule-hit diagnostics. See [PLAN](../PLAN.md) for the target design, which is not implemented.

## DNS behavior and boundaries

- `--dns` names upstream DNS servers configured for the TUN host. The current CLI rejects every DIRECT rule, so accepted CLI rules never exercise a direct decision: DOMAIN/DOMAIN-SUFFIX PROXY entries get fake-IP addresses (allocator `198.18.0.0/16`), the relay resolves the real name for its stream connection, and REJECT or the final catch-all handles the rest.
- The TUN host programs the OS interface DNS and captures DNS packets inside the TUN data plane using `DnsResolver`/policy adapters. There is no standalone system-wide DNS proxy or system port-53 daemon. DoH/DoT transports exist only as offline library interfaces and are **not** wired into this TUN path; there is no real TLS DNS test or claim that system DNS is encrypted.
- This architecture is not a complete DNS leak-prevention product. IPv6 is not managed; apps can have their own DNS, bypass rules, or use DoH/DoT directly; proxy UDP is absent. No leak test or real OS residue test has been executed. Do not deploy it as the only leak barrier.

## OS ownership and prerequisites

The desktop host layer (`TunnelHost`) composes `TunDataPlane` with platform adapters that capture, apply and restore OS state. Both adapters require a **clean** target interface with no pre-existing IPv4 addresses/routes/DNS, and an explicit upstream IPv4 default route with a gateway. They fail closed rather than adopting an existing interface configuration.

| Platform | Requirements and behavior | Not yet verified here |
|---|---|---|
| Linux | root or `CAP_NET_ADMIN`; `/dev/net/tun`; iproute2 (`ip -j`); `resolvectl` backed by systemd-resolved; interface visible under `/sys/class/net`. Captures interface/route/DNS state, applies MTU/address, bypass `/32` routes and two half-default routes, DNS/routing domain via resolvectl; restores only its own changes | Real Linux network namespace/OS run, crash-recovery, drivers/permissions, leak/fail-closed behavior |
| Windows | elevated process; Wintun adapter supplied by existing adapter or `--create-adapter`; `wintun.dll` available in the application directory or `--wintun-dll PATH` (not bundled); PowerShell 5.1 NetTCPIP/NetAdapter/DnsClient. Captures DHCP/MTU/routes/DNS, disables DHCP, applies address/MTU/DNS/bypass/`/1` routes; restores captured state | Real elevated PowerShell, real Wintun driver/network, live routes/DNS, performance/failure recovery |

Only IPv4 interface address/route/DNS is managed. Firewall/NAT rules, IPv6, more-specific pre-existing routes that can override `/1`, and modes where there is no explicit default route/gateway are outside this host. The host requires a clean interface and rejects multipath/missing-default cases. Traffic can still bypass the interface if routes are changed externally or an app binds elsewhere.

## Data path and limits

- **TCP:** TUN packets go through `Tun.Runtime`/`TcpStack` (VpnHood TcpStack adapter) and are carried to `relay` over authenticated TSMS/1 streams. `relay` resolves domains and opens target TCP connections. This is an in-house provisional stream multiplexer, not upstream-streams wire compatibility.
- **UDP/ICMP:** the TUN command forwards only TCP. Every DIRECT rule is rejected to avoid a direct bypass looping into the TUN; relay proxy UDP is not implemented. UDP and ICMP are not usable through this CLI preview and fail closed rather than silently becoming direct.
- **ICMP/other protocols, IPv6, full non-domain rules, DoH/DoT product paths, multiple carriers, automatic carrier selection, congestion/performance validation:** absent or not wired.
- There is no true slow TCP/TLS fallback; if the relay path is blocked or unavailable, this preview is not a general-purpose workaround.

## Lifecycle, journal, and recovery

`tun` starts `TunnelHost`, waits for the running data plane, and stops on Ctrl+C. Before opening/mutating the device, `TunnelHost` acquires an exclusive journal lock and automatically recovers a stale journal. It captures read-only OS state, writes an atomic, fsynced journal **before** the first OS mutation, applies state, and only then starts the data plane. On normal stop it stops the data plane, restores routes/DNS, removes the journal only after confirmed restore, and disposes the device.

- If capture fails, no OS state is touched. Any failure/cancellation after capture attempts rollback; if restore cannot be confirmed, the host remains `Blocked`/pending-restore and keeps the journal for a later `StartAsync`/`RecoverAsync` retry. The CLI reports `E_TUN_RESTORE_PENDING` or `E_TUN_STOP_FAILED`.
- If the process crashes or is killed, OS state can remain applied until a later host starts with the same journal or a library caller invokes `TunnelHost.RecoverAsync`. There is no background watchdog/daemon and no automatic crash cleanup by `tun` if it is never rerun.
- The journal (`tsubasa.tunnel-host.journal` v1) has a 1 MiB cap and stores request/platform-owned interface/route metadata. It does not intentionally store rule text, passwords, packet payloads, or relay keys. Corruption or an active lock fails closed and is not silently discarded. **Do not delete a pending journal**; do not manually rewrite routes/DNS unless you know how to restore the original state. See [Uninstall and recovery](uninstall-recovery.md).
- The Journal is single-session; do not run parallel hosts on the same path. `--password` can appear in process arguments/process listings; prefer the profile environment variable. `TunnelHost` logs fixed metadata, not raw rule text/packets/child output.

## What you can and cannot do now

You can inspect `tun --help`, study the library/CLI sources and run non-privileged unit tests. On an authorized test host, an experienced operator could start the foreground command—but **this checkout provides no successful live TUN evidence**, and it is unsuitable for protection of a primary machine or sensitive traffic. The desktop Settings page still has no TUN/DNS/rule controls, Android has no registered production engine, and no DNS/rules leak-free or G12/G13 acceptance exists.

For an explicitly configured app, use the [local mixed proxy](proxy-modes.md) instead. Do not mimic the product by scripting routes/DNS by hand: the repository has no accepted recovery procedure for arbitrary OS changes. Full device/DNS/rule wiring and validation remain roadmap work in [Known limitations](limitations-roadmap.md).

---

[简体中文](../zh-CN/tun-dns-rules.md) · [English](tun-dns-rules.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [2026-12-25 progress evidence (Chinese)](../dev/evidence/plan-progress-2026-12-25-zh.md)
