# Tsubasa-Sharp user documentation (English)

> Last updated: 2026-12-25 · Status: development preview (pre-product; not a release)

[简体中文](../zh-CN/index.md) · **English**

## Read this first

Tsubasa-Sharp is a planned cross-platform tunnel server and native client written in C# 15 / .NET 11. It targets upstream tsubasa wire protocol v2 and two carriers, UDP and fake-TCP. These pages describe the **committed preview at product baseline `fac46c2` (2026-12-25)**. Current HEAD `2e0d50a` only adds CI steps for the docs and packaging static checks; it does not change the capabilities below. Later uncommitted work is not silently assumed.

The committed preview now has a real local-server setup path, a foreground `serve` relay, share URI/QR output and import, a desktop share-import/export UI, and an initial Linux packaging slice. None of this is a v1.0 release: there is no published package, signing, upgrade/rollback, automatic look-site probe, or accepted system TUN/phone VPN. The M6/M7 count of 1906 passed / 1 skipped belongs to the older `315c431` snapshot, and later slices have their own tests; see [Verification status](verification.md). Full targets remain in [PLAN](../PLAN.md), and the root [README](../../README.md), [plan gap audit](../dev/evidence/plan-gap-audit-zh.md), and [M6/M7 evidence](../dev/evidence/m6-m7-slices-zh.md) keep the same pre-product status.

Jump to the [page index](#page-index).

## Status at a glance

| Area | What is committed at `fac46c2` | Boundary |
|---|---|---|
| CLI diagnostics | `version`, offline `doctor`, `status` + `--json`, plus `setup server`, `serve`, `share inspect/export/qr` | `doctor`/`status` are not network or service probes; no `upgrade`, `rollback`, `bench`, or product `tun` command |
| Server setup and serve | `setup server` generates a strict server config, a generated 32-byte password, and a share URI; text prints URI + terminal QR, or `--uri-file`/`--qr-png`; `serve --config` runs a real UDP relay and heartbeats a state file | `setup` never installs/starts a service or probes look-site; `serve` is foreground only, not a systemd manager. No firewall change. The Linux package scripts install a unit/CLI, but are statically checked only, not live-OS tested |
| Local proxy | `socks5` is a mixed no-auth listener: SOCKS5 CONNECT, HTTP CONNECT, and one absolute-form plain HTTP request on one port; relay uses provisional TSMS/1 | No BIND/UDP ASSOCIATE/keep-alive/upgrades; not upstream-streams wire compatible; no real-browser or OS E2E acceptance |
| Desktop UI | Five pages, zh-Hans/en-US, Light/Dark/System; share URI/file import modal, first-run import CTA, export active profile share URI to clipboard only when its password is in memory; lifecycle/system-proxy coordination | No TUN, routes, DNS takeover, QR scan, or share file save; real-OS system-proxy apply/restore untested; Windows smoke only, G14 not passed |
| Share and QR | Share URI codec, generated passwords, redacted `inspect`/`export`, explicit-secret `share qr` terminal/PNG; UI import with overwrite confirmation; `setup server` terminal/PNG QR | URIs and QR contain the plaintext password; no encryption, signing, scanner, encrypted backup, or automatic scan; `share qr --json` omits the secret |
| TUN, DNS, rules | Client.Net packet pipeline/UDP NAT, TUN device adapters (Linux TUN, Windows Wintun), Dns/Rules libraries, TcpStack adapter, Routing/DNS-policy adapters, FakeTcp/Carrier libraries; unit tests only | **No real TUN product wiring**, no `tun` CLI command, routes, DNS takeover, or peer TCP stack session; G12/G13 not passed |
| Android | VpnService host with consent, foreground notification, TUN lifecycle and engine seam; emulator smoke history | **No registered engine factory**: reports `Blocked`/`EngineUnavailable` and never `Running`; no UI integration, device acceptance, or installable signed release |
| Linux packaging preview | `packaging/linux/` has NativeAOT build script, archive installer, hardened systemd unit, uninstaller, checksums and static checker | Not OS-executed; NativeAOT publish is not verified by this docs round; checksums are not signatures; archive not published |
| Release gates | M6/M7 slice evidence and later targeted tests are recorded honestly | No G0–G14 gate is claimed passed. No performance, security, or release acceptance follows from build/tests |

## Page index

| Page | Contents |
|---|---|
| [Quick start and preview scope](quick-start.md) | Build, run diagnostics, generate a local server config, try the UI, and see what works now |
| [Installation (source build only)](installation.md) | SDK prerequisites, source build, Linux package preview, and what is not installable |
| [Client UI and current actions](client-ui.md) | Five pages, password handling, share import/export, lifecycle states, system proxy limits |
| [Configuration and local data](configuration.md) | Client profile JSON, local paths, server config v1, share URI/QR, UI import rules |
| [Proxy modes and limits](proxy-modes.md) | Local mixed SOCKS5/HTTP, UDP forwarding, explicit system proxy, TUN gaps |
| [TUN, DNS, and rules: libraries only, not wired](tun-dns-rules.md) | Device adapters, packet pipeline, DNS/rule/routing/TcpStack libraries and missing product wiring |
| [CLI command reference](cli.md) | All commands and options, JSON schemas, exit codes, `setup`, `serve`, `share`, examples |
| [Troubleshooting](troubleshooting.md) | Help, config/share validation, status, logs, proxy and packaging diagnostics |
| [Uninstall, cleanup, and recovery](uninstall-recovery.md) | Linux uninstaller preview, manual cleanup, system-proxy ledger, data backup |
| [Security and privacy](security-privacy.md) | Threat model, secret handling for setup/share/QR, threat boundaries |
| [Protocol overview: implemented slices and boundaries](protocol-preview.md) | UDP/TCP/TSMS/1, obfuscation, adaptive loss, carriers, relay/routing libraries |
| [Verification status and reading the evidence](verification.md) | Test evidence, snapshot caveats, gates, local checks and reproduction |
| [Frequently asked questions](faq.md) | Installer, setup/serve, share/QR, Android, TUN, performance questions |
| [Known limitations and roadmap](limitations-roadmap.md) | Remaining gaps, why local proxy is not VPN, roadmap stages |

## Documentation conventions

- Examples use only reserved documentation addresses (`example.com`, `198.51.100.0/24`), loopback `127.0.0.1`, or wildcard `0.0.0.0` as a listen address, with test password `doc-test-password`. None is a real deployment.
- Each page states its date/status, links to its mirror, and ends with root [README](../../README.md), [PLAN](../PLAN.md), and evidence links. Use the [docs checker](../../scripts/ci/check-docs.py) to validate mirror pages and relative links.
- Words such as target, library-only, untested, preview, and not wired are usage boundaries, not hedging. Upgrade/rollback, look-site probing, automatic firewall changes, signing, product TUN, Android data plane, and G0–G14 acceptance are not claimed.
- These docs do not claim undetectable operation or universal bypass. See [Security and privacy](security-privacy.md) and [Known limitations](limitations-roadmap.md).

---

[简体中文](../zh-CN/index.md) · [English](index.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 slice evidence (Chinese)](../dev/evidence/m6-m7-slices-zh.md)
