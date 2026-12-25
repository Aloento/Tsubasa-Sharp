# Tsubasa-Sharp user documentation (English)

> Last updated: 2026-12-25 · Snapshot baseline `ae7c4c0` · Status: development preview; not a v1.0 release, and no G0–G14 gate is fully passed

[简体中文](../zh-CN/index.md) · **English**

## What this is and where it stands

Tsubasa-Sharp is an in-progress C# 15 / .NET 11 tunnel server and native client. It targets upstream tsubasa wire protocol v2 and two carriers, UDP and fake-TCP. This snapshot has a buildable CLI, desktop preview, Linux server packaging slice, one live Linux TUN run, bounded proxy UDP, rule/DNS libraries and signed-update foundations. It is still not a fully accepted product that can replace a daily VPN.

The root [README](../../README.md) and [PLAN](../PLAN.md) are authoritative for goals and acceptance; this page and its translations describe the committed snapshot at `ae7c4c0`. There is no published public binary download channel or formal installer. The [Release workflow](../../.github/workflows/release.yml) succeeded at `ae7c4c0` in run `51813733907` and produced the GitHub Actions artifact `tsubasa-sharp-release-0.1.0-preview.1` (388227234 bytes); it is not a GitHub Release, public release, supported download channel, or installation acceptance.

## Current scope at a glance

| Area | Present at `ae7c4c0` | Honest boundary |
|---|---|---|
| CLI and diagnostics | `version`, offline `doctor`, file-based `status`, `setup server`, `serve`, `share inspect/export/qr`, `relay`, mixed `socks5`, `tun` | Help listing is not acceptance; `doctor` does not inspect services, TUN or installation; `status` reads one file; no `setup` installer flow or automatic repair |
| Local proxy | `socks5` serves no-auth SOCKS5 CONNECT and limited HTTP proxy on a loopback port over an authenticated relay stream tunnel carrying TLS/TCP; `relay`/`socks5` negotiate capability `0x108` (streams `0x8` + UDP datagram extension `0x100`) | The local proxy listener still accepts only TCP and has no UDP ASSOCIATE; the UDP extension is used only by the TUN/relay path. No BIND, HTTP keep-alive, full-browser acceptance or authenticated local proxy |
| TUN / DNS / rules | Privileged foreground `tun --profile`; one normal lifecycle run in an isolated Linux netns; proxy UDP through the authenticated relay extension; final `MATCH,DIRECT` only with platform socket protection | No leak packet capture, crash recovery, long soak or live Windows Wintun/macOS/Android run; CLI still supports narrow rules; DoH/DoT and the broader rule bridge are not wired into TUN; no UI TUN |
| System proxy / desktop UI | Five-page shared Avalonia preview; can start a mixed-proxy session; explicit system-proxy capture covers HTTP/HTTPS with limited Windows WinINet live loopback evidence | Only partial Windows smoke/proxy live checks; no browser/HTTPS E2E, live Linux/macOS UI or accessibility acceptance; UI has no TUN/DNS/rules page |
| Server and packaging | `setup server` generates strict config/share URI/QR; `serve` runs a foreground UDP relay; Linux packaging, install/uninstall scripts and signed `upgrade`/`rollback`/`rollout` commands | Linux server install/upgrade/rollback still lacks a live systemd run; no published formal archive or production signing key |
| Release and update foundations | The Release workflow succeeded at `ae7c4c0` and produced GitHub Actions artifacts; it defines three-platform CLI/desktop builds, an Android demo APK, Windows/macOS scripts, a Linux manifest, and a signed update feed. `TsubasaSharp.Update` verifies a signed feed and downloads over HTTPS into staging | Artifacts are not a GitHub Release or public download; install scripts were not run live; macOS is ad-hoc and this Android build used an ephemeral self-signed demo key, with no store or notarization; Update is not wired into CLI/UI/Android and does not execute/unpack/replace |
| DNS/rule data and transport libraries | Bundled `data/rule-data` GeoIP/GeoSite/RuleSet subsets with a manifest; DoH/DoT transport/factory libraries; broader domain policy bridge (keyword/regex, GeoSite, RuleSet domains) | Library-level only; CLI TUN still rejects unwired rule types, and IP/CIDR/port/GeoIP/process conditions are never pretended to work; no online TUN DoH/DoT validation |
| Protocol and carriers | v2 UDP baseline with FEC/HARQ/reorder/obfs; Happy Eyeballs domain dialing (IPv4 first, 250 ms stagger); FakeTcp reliable endpoint in libraries; Carrier coordinator in libraries | FakeTcp/Carrier are not wired into the real product data plane; no automatic carrier switching, PQ or accepted upstream-streams compatibility; proxy UDP is best effort with no retransmission/reordering |
| Android | VpnService host, consent/notification, TUN lifecycle and engine seam; Release workflow defines and has produced a demo/self-signed APK artifact | No production engine factory; by source it only reports `Blocked`/`EngineUnavailable`, never `Running`; no UI wiring, device acceptance or store release, and not a working phone VPN |

## Read by task

| Goal | Start here |
|---|---|
| Run from source and understand the boundary | [Quick start and preview scope](quick-start.md) · [Installation](installation.md) |
| Install/uninstall and recover existing changes | [Installation](installation.md) · [Uninstall, cleanup, and recovery](uninstall-recovery.md) |
| Use the desktop UI or system proxy | [Client UI and current actions](client-ui.md) · [Configuration and local data](configuration.md) |
| Use a local SOCKS5/HTTP proxy or TUN | [Proxy modes and limits](proxy-modes.md) · [TUN, DNS, and rules](tun-dns-rules.md) |
| Look up CLI commands/options/JSON | [CLI command reference](cli.md) |
| Troubleshoot | [Troubleshooting](troubleshooting.md) · [FAQ](faq.md) |
| Understand safety boundaries and unfinished work | [Security and privacy](security-privacy.md) · [Known limitations and roadmap](limitations-roadmap.md) |
| Read implementation slices, tests and gates | [Protocol overview](protocol-preview.md) · [Verification status](verification.md) |

## Evidence entry points

- [2026-12-25 full-plan progress evidence (section 0 is current)](../dev/evidence/plan-progress-2026-12-25-zh.md)
- [Live TUN/relay run in an isolated Linux network namespace](../dev/evidence/live-tun-relay-2026-12-25-zh.md)
- [M6/M7 slice evidence (Chinese)](../dev/evidence/m6-m7-slices-zh.md)
- [PLAN](../PLAN.md) · [root README](../../README.md)

Current local test baseline (recorded at `5f1f659`): 26 projects, 3124 passed / 4 skipped / 0 failed. Final baseline `ae7c4c0` CI run `51813734612` and Release run `51813733907` both succeeded; see [Verification status](verification.md) for scope. These numbers are not G0–G14 acceptance.

---

[简体中文](../zh-CN/index.md) · [English](index.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [progress evidence (Chinese)](../dev/evidence/plan-progress-2026-12-25-zh.md)
