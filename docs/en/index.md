# Tsubasa-Sharp user documentation (English)

> Last updated: 2026-12-25 · Status: development preview (pre-product; not a release)

[简体中文](../zh-CN/index.md) · **English**

## Read this first

Tsubasa-Sharp is a planned cross-platform tunnel server and native client written in C# 15 / .NET 11. It targets interoperability with upstream tsubasa wire protocol v2 and two carriers, UDP and fake-TCP. These pages take the **committed state as of 2026-12-25, at `c2801e4` and earlier**, as their baseline, while marking **previews outside that snapshot** separately wherever they are relevant. (The later commit `fe7104a`, which commits `setup server`/`serve`/`share inspect/export` CLI commands, is outside this documentation round and is not validated here.) Committed slices include CLI diagnostics and the mixed listener, share-URI and QR-renderer libraries, the VpnService host and engine seam, the FakeTcp reliable-channel and Carrier-coordinator libraries, Linux/Windows TUN device adapter libraries, and client lifecycle/system-proxy role coordination. Most have library or unit tests only, not product acceptance, and remain distinct from the **not-yet-implemented full targets** in the [PLAN](../PLAN.md). The 1906 M6/M7 tests belong to the `315c431` snapshot and exclude newer commits. There is still no formal installer, release package, or accepted phone VPN; the root [README](../../README.md), [plan gap audit](../dev/evidence/plan-gap-audit-zh.md), and [M6/M7 slice evidence](../dev/evidence/m6-m7-slices-zh.md) use the same "partial, pre-product" status.

Jump to the [page index](#page-index).

## Status at a glance

| Area | What you can do today | What it does not prove |
|---|---|---|
| Source build and unit tests | Build the solution with the pinned .NET SDK and run local tests; the M6/M7 evidence records **1906 passed, 1 skipped, 0 failed** across 16 test projects | Unit, fake-backend, and temporary-file tests are not real-network, TUN, OS system-proxy, or mobile acceptance |
| Experimental CLI commands | Four experimental commands (`client`, `server`, `relay`, `socks5`) plus read-only `version`, `doctor`, and `status`; help, UDP forwarding, provisional stream multiplexing, a mixed SOCKS5/HTTP listener, FEC/HARQ/reorder, obfuscation, and JSON control events | No committed `setup`, `upgrade`, `rollback`, or `bench`; `doctor` is offline preflight only and baseline `status` reads a state file with no service producer; no packaged command on PATH or system-wide proxy. Uncommitted CLI previews in the working tree are not shipped commands |
| Avalonia desktop shell | A five-page preview can be started from source: Dashboard, Nodes & profiles, Connections, Logs, and Settings. It has partial Windows smoke coverage and can launch a local proxy session through the CLI. The `6c93eb5` coordinator distinguishes `EngineReady`/`Running`/`Degraded`/`Blocked`; `48d7033` corrects mixed-listener proxy role reporting | No real TUN, routes, DNS takeover, or complete per-connection data; `Running` requires engine readiness, system-proxy capture covering HTTP/HTTPS, and recent health evidence, not end-to-end acceptance. Real system-proxy apply/restore is untested; macOS/Linux, accessibility, and Android UI are not accepted |
| System proxy | Manager, durable restore ledger, and Settings wiring exist for Windows registry/WinINet, Linux gsettings, and macOS networksetup. `6c93eb5` applies after engine readiness and coordinates restore on stop/failure; `48d7033` reports all proxy roles actually served by the mixed listener | Real-OS enable/disable/restore is **not live-tested**; desktop coordination has fake-backend and ViewModel tests only. The source-level role mismatch is fixed, but that does not accept real system-proxy behavior; it affects only apps honoring proxy settings, not all traffic or DNS |
| TUN, DNS, rules | Libraries, seams, and offline tests only: IPv4 packet pipeline, UDP NAT, DNS cache/fake-IP, rule compiler, reloadable engine, and more | Not wired into the product and not taking over routes or port 53. G12/G13/G14 have not passed; Linux/Windows TUN device adapter libraries are committed (`c2801e4`) with unit tests only, not wired into a session or product; see the [dedicated page](tun-dns-rules.md) |
| Android | An Android head exists in source; CI has smoke-tested a debug-signed APK and emulator cold start. `5fa8d0a` commits a VpnService host with user consent, foreground notification, TUN lifecycle, and an engine seam | No data-plane engine is registered: by source design, without one the host reports `Blocked`/`EngineUnavailable` and never `Running`. No accepted phone VPN, real-device validation, signed release, or sideloadable build |
| Share and QR libraries | `TsubasaSharp.Share` provides versioned share URIs, password generation, strict import, and redacted export; `TsubasaSharp.Qr` (`068704c`) provides terminal and PNG renderers | Not wired into UI/CLI in the committed baseline; no scanning, automatic profile saving, or encrypted backup; URIs contain a plaintext password. The uncommitted `share inspect/export` CLI is a working-tree preview only |
| Install, upgrade, uninstall | Source builds only; local state can be cleaned up manually after checking what it is | Formal installers, services/helpers, automatic upgrades, rollback commands, and uninstallers are **not released** |
| Release gates | These docs record unmet items honestly, without lowering the gates; see the [plan gap audit](../dev/evidence/plan-gap-audit-zh.md) | No v1.0 release gate is claimed complete; performance and security goals remain goals |

## Page index

| Page | Contents |
|---|---|
| [Quick start and preview scope](quick-start.md) | Build first, run read-only checks such as `version`/`doctor`, and see what is actually available |
| [Installation (source build only)](installation.md) | SDK/platform prerequisites, build outputs, and what the missing installer means |
| [Client UI and current actions](client-ui.md) | The five pages, password entry, states, and known UI boundaries |
| [Configuration and local data](configuration.md) | Version-1 profile JSON, storage paths, strict validation, and missing configuration features |
| [Proxy modes and limits](proxy-modes.md) | Status and gaps for local mixed SOCKS5/HTTP, UDP forwarding, system proxy, and TUN |
| [TUN, DNS, and rules: libraries only, not wired](tun-dns-rules.md) | Library slices, offline tests, and target behavior in PLAN that is not implemented |
| [CLI command reference](cli.md) | Seven committed commands, existing options, scopes/defaults, `version`/`doctor`/`status` JSON, `--control`, and examples; uncommitted previews are marked as out of scope |
| [Troubleshooting](troubleshooting.md) | Help, exit codes, offline `doctor`, read-only `status`, logs, profiles, and system-proxy issues |
| [Uninstall, cleanup, and recovery](uninstall-recovery.md) | Stopping processes, system-proxy restore ledger, local data cleanup, and rollback limits |
| [Security and privacy](security-privacy.md) | Threat model, non-claims, password/log handling, and local data |
| [Protocol overview: implemented slices and boundaries](protocol-preview.md) | v2 baseline, own TSMS/1, obfuscation, FEC/HARQ/reorder, and unwired experimental libraries |
| [Verification status and reading the evidence](verification.md) | Test counts, what evidence does and does not prove, baseline performance, and the docs checker |
| [Frequently asked questions](faq.md) | Installer, TUN, `doctor`/`status`, the share library, mobile, and performance questions |
| [Known limitations and roadmap](limitations-roadmap.md) | Unimplemented and in-progress items, roadmap stages, and why there is no slow fallback |

## Documentation conventions

- Examples use only reserved documentation addresses (`example.com`, `198.51.100.0/24`), loopback `127.0.0.1`, and the explicit test password `doc-test-password`. None of them is a real deployment.
- Each page starts with a last-updated date and status, and ends with links to the root [README](../../README.md), [PLAN](../PLAN.md), and evidence. The Simplified Chinese pages live in [`docs/zh-CN`](../zh-CN/index.md) and mirror this directory file by file.
- Words such as "unimplemented", "unverified", "library only", "in progress", and "target" describe real usage boundaries, not cautious wording. Do not treat upstream tsubasa, PLAN targets, M0–M5 experiments, newer committed libraries not yet accepted end to end, or uncommitted working-tree previews as shipped product features. Test and CI numbers apply only to the referenced commit and scenario; check the snapshot date in [Verification status](verification.md).
- These docs do not claim "undetectable" or "works on any network". See [Security and privacy](security-privacy.md) and [Known limitations](limitations-roadmap.md).

---

[简体中文](../zh-CN/index.md) · [English](index.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 slice evidence (Chinese)](../dev/evidence/m6-m7-slices-zh.md)
