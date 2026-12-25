# Quick start and preview scope

> Last updated: 2026-12-25 · Status: development preview (not a release; no formal installer; some features are still in development)

[简体中文](../zh-CN/quick-start.md) · **English**

## Where this quick start can take you

You can build the solution from source, run local tests, read CLI help, use `version`/`doctor`/`status` for limited read-only checks, and try launching a partially smoke-tested desktop shell or local mixed proxy. You cannot get from this page to “install the finished client and take over all traffic”: there is no release package, no accepted TUN product or phone VPN, and no usable `upgrade` or rollback flow. The committed surface has only limited offline/read-only diagnostics; uncommitted CLI previews in the working tree are not usable commands described here. `doctor` is offline preflight only and `status` only reads a state file; neither repairs anything. For why, see [Status at a glance](index.md#status-at-a-glance) and [Known limitations](limitations-roadmap.md).

## 1. Prepare the environment

- Install .NET SDK **11.0.101** as selected by [global.json](../../global.json) (rolling forward to the latest feature band is allowed); the commands below use the .NET 11 SDK. If `dotnet` is not on `PATH`, use the actual SDK path instead.
- Obtain this repository and start at its root. You do not need Go, Node.js, Visual Studio, or the Android SDK for this page. Those are only needed for specific experiments or later platform targets (see [Installation](installation.md)).
- The docs checker requires Python 3 and uses only the standard library.

## 2. Build and check first

From the repository root (PowerShell or bash):

```bash
dotnet build TsubasaSharp.slnx -c Release
dotnet test TsubasaSharp.slnx -c Release --no-build
dotnet run --project src/TsubasaSharp.Cli -c Release -- --help
dotnet run --project src/TsubasaSharp.Cli -c Release -- version
dotnet run --project src/TsubasaSharp.Cli -c Release -- doctor
dotnet run --project src/TsubasaSharp.Cli -c Release -- status
```

The first two commands are the solution-level build and tests; the others are help and read-only baselines that start no long-running network service. Committed help lists `client`, `server`, `relay`, `socks5`, `version`, `doctor`, and `status`. If your working tree contains uncommitted changes, help may show additional commands under development; their appearance does not mean acceptance. If the SDK version does not match, fix it according to [global.json](../../global.json); do not substitute results from an older SDK.

- `version`: prints build version, commit, runtime, and RID; accepts `--json`.
- `doctor`: offline preflight only (runtime, executable readability, embedded crypto self-tests). Optional `--profile PATH` only validates a profile; `--listen HOST:PORT` only tries a bind at check time. Exit 0 means executed checks passed, 1 means an executed check failed, and 2 is a usage error. Even when `ok: true`, `complete` remains `false`; unexecuted service, clock, handshake, listener-health, TUN, route/DNS/proxy-residue, and install-permission checks are listed under `notRun` and are not passes. See [CLI doctor](cli.md#doctor-offline-preflight) and [Troubleshooting](troubleshooting.md) for what this means.
- `status`: reads a service state file only. No service in the committed baseline writes that file, so the usual result is `stopped` (`state_file_missing`), not a real runtime status. It does not query systemd or probe ports; see [CLI status](cli.md#status-read-only-state-file). The uncommitted `serve` preview in the working tree says it writes this file, but it is unaccepted and not a delivered service.

Evidence reference: the M6/M7 slice record (baseline `315c431`) reports **1906 passed, 1 skipped, 0 failed** in the local Release suite (16 test projects); see the [evidence](../dev/evidence/m6-m7-slices-zh.md). Later commits added the HTTP bridge/mixed listener (`caf2e57`, CLI `2956168`), `version`/`doctor`/`status` (`a1e69ed`), the share library (`6aa92d5`), the FakeTcp reliable-channel refactor (`fa9739a`), the Carrier coordinator (`0b76dc1`), the Android VpnService host and engine seam (`5fa8d0a`), session lifecycle/system-proxy coordination (`6c93eb5`, `48d7033`), the QR rendering library (`068704c`), and Linux/Windows TUN device adapter libraries (`c2801e4`). These commits have their own library/unit tests but are **not counted** in 1906 and have not completed real-network, real-OS, or device acceptance; see [Verification status](verification.md). Uncommitted CLI changes in the working tree are even less a delivered surface. Counts may change as the shared tree advances; trust your actual output. Tests still do not equal end-to-end product validation.

## 3. Optional: start the desktop preview

After building the CLI and Avalonia app, run:

```bash
dotnet src/TsubasaSharp.App.Avalonia/bin/Release/net11.0/TsubasaSharp.App.Avalonia.dll
```

This is the Avalonia 12 preview shell, defaulting to Simplified Chinese and the Light theme. It has partial launch/page smoke coverage on Windows; macOS/Linux desktop is not accepted. It has no TUN takeover and no complete engine or per-connection data. A UI session depends on the local `socks5` CLI. Create or choose a profile on Nodes & profiles, then enter the in-memory password on the Dashboard or set the profile's environment variable ahead of time. The committed coordinator applies system-proxy capture after local engine readiness and marks a session `Running` only when capture covers HTTP/HTTPS and fresh health evidence exists; the real OS proxy is untested and this state is not proof of end-to-end protection. See [Client UI](client-ui.md) and [Configuration](configuration.md).

## 4. Preview scope today

| Area | Available now | Not available now |
|---|---|---|
| Solution build and tests | Reproducible Release build and slice tests; the recorded numbers are a snapshot older than some new commits | No claim that full M6/M7, G12/G13/G14, or v1.0 passed |
| CLI commands | Committed: `client`/`server`/`relay`/`socks5` and read-only `version`/`doctor`/`status` | No installer, system service, delivered `setup`, upgrade, or rollback; `doctor` is limited to offline preflight and baseline `status` has no service producer; uncommitted setup/serve/share previews are unaccepted and not usable commands; not a global proxy |
| Shared client core | Strict version-1 local profiles, in-memory password, bounded logs; the `6c93eb5` coordinated lifecycle separates engine readiness from protected capture, and `48d7033` corrects proxy-role reporting | No real TUN, DNS, or rule wiring; no complete per-connection view; the coordinator is tested only with fake backends/ViewModels, and real-OS capture/restore is unverified |
| Local proxy preview | `socks5` to `relay` over provisional TSMS/1 multiplexed streams, exposing one no-auth mixed port: SOCKS5 CONNECT plus HTTP CONNECT/absolute-form plain HTTP | The HTTP bridge lacks real-browser or system-proxy end-to-end acceptance; not wire-compatible with upstream streams; no BIND/UDP ASSOCIATE or plain HTTP keep-alive/upgrades; not a system-wide secure proxy |
| Share and QR libraries | `TsubasaSharp.Share` has versioned share URIs, password generation, and redacted import/export library code and tests; `TsubasaSharp.Qr` (`068704c`) renders terminal and PNG QR codes | No UI/CLI wiring, scanning, or automatic saving in the committed baseline; the URI contains a plaintext password, and redacted export is not an encrypted backup; the uncommitted `share` CLI is only a working-tree preview |
| System proxy | Settings and session-coordinator wiring with restore ledger; `48d7033` reports all roles served by the mixed engine, and `6c93eb5` applies capture after engine readiness and restores on stop/failure | Real OS behavior is unverified, with fake-backend and ViewModel tests only; it does not cover all apps or DNS |
| Mobile | The source Android head has a CI emulator smoke record; `5fa8d0a` commits a VpnService host with consent, foreground notification, and an engine seam | No data-plane engine is registered: by source design it reports `Blocked`/`EngineUnavailable` and never `Running`. No accepted phone VPN, physical device, signed release, or installable APK |

## 5. Next steps

- Want to know what can be installed: read [Installation (source build only)](installation.md).
- Running commands or diagnosing failures: read the [CLI command reference](cli.md) and [Troubleshooting](troubleshooting.md).
- Concerned about privacy or whether traffic is really taken over: read [Security and privacy](security-privacy.md) and [TUN, DNS, and rules](tun-dns-rules.md).
- Checking test or performance numbers or docs-check results: read [Verification status](verification.md).

---

[简体中文](../zh-CN/index.md) · [English](index.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 slice evidence (Chinese)](../dev/evidence/m6-m7-slices-zh.md)
