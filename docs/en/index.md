# Tsubasa-Sharp user documentation (English)

> Last updated: 2026-12-25 · Snapshot baseline `c2a23b1` · Status: development preview; not a v1.0 release and no G0–G14 gate is fully passed

[简体中文](../zh-CN/index.md) · **English**

## Read this first

Tsubasa-Sharp is an in-progress C# 15 / .NET 11 tunnel server and native client. It targets upstream tsubasa wire protocol v2 and two carriers, UDP and fake-TCP. This snapshot has product-shaped CLI, desktop and Linux server slices, but it is **not an installable, generally supported VPN product**. The [2026-12-25 progress evidence](../dev/evidence/plan-progress-2026-12-25-zh.md) records a local Release build with 0 warnings/errors and **2951 passed, 4 skipped (all explicitly opt-in live/E2E), 0 failed across 25 test projects**. Those are local slice results; they do not close a gate (see [Verification status](verification.md)).

The root [README](../../README.md) and [PLAN](../PLAN.md) are authoritative for goals and acceptance; this page and its translations describe only the committed snapshot at `c2a23b1`. No public installer, signed release archive, accepted privileged TUN run, real Linux/systemd install-upgrade-rollback run, or Android data-plane release exists yet. Uncommitted or later work is not assumed here.

## Status at a glance

| Area | Committed at `c2a23b1` | Honest boundary |
|---|---|---|
| Diagnostics | `version`/`--version`, offline `doctor`, read-only `status` plus `--json` | `doctor` is offline preflight and `status` reads a service-state file; neither probes or repairs the network or service manager |
| Server setup and serve | `setup server` writes a strict v1 server config, random 32-byte password and share URI (text or files; terminal/PNG QR). `serve --config` runs a foreground UDP relay and heartbeats state | `setup` never installs/starts a service, changes firewall rules, or probes reachability. `serve` is not a daemon installer. `serve` accepts only relay-baseline FEC/HARQ/reorder values |
| Signed rollout and Linux package | Linux package slice builds a NativeAOT archive, installs a versioned payload/stable `current` link and hardened systemd unit, and has an uninstaller. CLI `upgrade`, `rollback`, `rollout bootstrap\|recover\|status` handle signed manifests, backup/switch/health/auto-recovery | Scripts are statically/helper checked, **not executed on real Linux/systemd**, and no NativeAOT archive or signed manifest is produced here. SHA256SUMS is not a signature. Only Linux server rollout is covered; no desktop/macOS installer or published package |
| Local proxy | `socks5` is one no-auth mixed TCP port: SOCKS5 CONNECT, HTTP CONNECT, and one absolute-form plain HTTP/1.x request; provisional TSMS/1 relay | No SOCKS5 BIND/UDP ASSOCIATE, HTTP keep-alive/upgrades, or request authentication; not upstream-streams wire compatible. No full-browser acceptance |
| Desktop UI | Five pages, zh-Hans/en-US, Light/Dark/System; share URI/file import; conditional export-to-clipboard; lifecycle and explicit system-proxy capture | No TUN/DNS/rule UI or QR scan. System-proxy backend for Windows is HTTP/HTTPS only; opt-in Windows loopback HTTP tests passed, but no browser/HTTPS E2E, no Linux/macOS live validation, and no leak-free claim. G14 not passed |
| TUN / DNS / rules | Foreground privileged CLI `tun --profile` composes real device adapters, `TunnelHost` OS route/DNS ownership and recovery journal, `Tun.Runtime`, VpnHood TCP terminator adapter, Routing and DNS policy bridge for a limited rule subset | IPv4 only; accepted rules are GROUP plus DOMAIN/DOMAIN-SUFFIX with PROXY/REJECT actions and a final MATCH,PROXY/REJECT; every DIRECT rule is rejected and only TCP is forwarded; relay proxy UDP is not implemented; DoH/DoT not wired; desktop UI has no TUN control. **No real privileged TUN run has been executed**; real OS mutation/recovery and G12/G13 are unverified |
| Android | `VpnService` host/consent/notification/TUN lifecycle and engine seam | No production engine factory; source reports `Blocked`/`EngineUnavailable` and never `Running`; no UI integration, device acceptance, new APK, or signed release |
| Share and QR | Versioned share URI, random password generation, strict import, redacted export; terminal/PNG QR; UI import and conditional copy | URIs/QR contain the plaintext password; no encryption, signing, QR scanner, or encrypted backup. Redacted checksum is not a signature |
| Protocol and carriers | v2 UDP baseline with FEC/HARQ/reorder/obfs; local mixed-proxy stream path; FakeTcp reliable endpoint in library; Carrier coordinator library | FakeTcp/Carrier are not wired into a real product data plane, no automatic carrier switching, no PQ, no real TCP/TLS slow fallback. All gates G0–G14 remain unpassed |

## Page index

| Page | Contents |
|---|---|
| [Quick start and preview scope](quick-start.md) | Build, run diagnostics, make a local server config, try the local proxy/UI, inspect current scope |
| [Installation](installation.md) | Source build, Linux package/rollout slice, install prerequisites, update and limits |
| [Client UI and current actions](client-ui.md) | Five pages, lifecycle/capture states, share UI, system proxy, Windows-only smoke evidence |
| [Configuration and local data](configuration.md) | Profile v1, server config v1, paths, presets, share/QR formats, CLI discovery |
| [Proxy modes and limits](proxy-modes.md) | Mixed local proxy, UDP forwarder, explicit system-proxy capture, TUN CLI, non-guarantees |
| [TUN, DNS, and rules](tun-dns-rules.md) | CLI entry point, OS requirements, accepted rules, fake-IP/DNS policy, journal, limits |
| [CLI command reference](cli.md) | All commands/options, `tun`, setup/serve/share, signed rollout, JSON, exit and error codes |
| [Troubleshooting](troubleshooting.md) | Diagnostics, config/share, TUN recovery, rollout failures, proxy/UI problems, logs |
| [Uninstall, cleanup, and recovery](uninstall-recovery.md) | Linux uninstaller, rollout/TUN/system-proxy recovery, local data, what to keep |
| [Security and privacy](security-privacy.md) | Threat boundaries, privileged TUN, signed rollouts, secrets, logs, no leak-free claim |
| [Protocol overview](protocol-preview.md) | Wired paths, libraries, TUN/TunnelHost, proxy lifecycle, Share/QR, rollout |
| [Verification status and reading the evidence](verification.md) | 25-project counts, opt-in live tests, static checks, gaps, gates and reproduction |
| [Frequently asked questions](faq.md) | Source/install, TUN, upgrade/rollback, proxy, Android, diagnostics, cleanup |
| [Known limitations and roadmap](limitations-roadmap.md) | Current delivery gaps, protocol/UI/OS limits, gate status and next priorities |

## Documentation conventions

- Examples use reserved documentation addresses (`example.com`, `198.51.100.0/24`), loopback `127.0.0.1`, or wildcard `0.0.0.0` as a listen address, with test password `doc-test-password`. None is a real deployment.
- Each page states its date and baseline, links to its mirror, and ends with root [README](../../README.md), [PLAN](../PLAN.md), and evidence links. Use [scripts/ci/check-docs.py](../../scripts/ci/check-docs.py) to check the 15-page-per-language mirror and relative links.
- Wording such as preview, library-only, not wired, not live-tested, or not accepted is a usage boundary. Passing tests or static checks does not mean G0–G14, a production release, or security review passed.
- These pages do not claim undetectable operation, universal bypass, or leak-free DNS. See [Security and privacy](security-privacy.md) and [Known limitations](limitations-roadmap.md).

---

[简体中文](../zh-CN/index.md) · [English](index.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [2026-12-25 progress evidence (Chinese)](../dev/evidence/plan-progress-2026-12-25-zh.md)
