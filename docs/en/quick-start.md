# Quick start and preview scope

> Last updated: 2026-12-25 · Baseline `ae7c4c0` · Status: development preview; source run, a limited Linux package slice, and GitHub Actions artifacts produced by a successful Release workflow; one normal lifecycle run on an isolated Linux TUN exists, but no public installer or usable Android VPN

[简体中文](../zh-CN/quick-start.md) · **English**

## Where this quick start can take you

Build from source, run diagnostics and tests, generate a local server config, run a foreground UDP relay, try the limited local mixed proxy and desktop preview, and inspect share/QR helpers. Windows and Linux both have a foreground `tun` command; Linux has one normal lifecycle run in an isolated netns (see [TUN/DNS/rules](tun-dns-rules.md)), which is not a dependable VPN and includes no UI TUN, Android engine, leak or crash-recovery acceptance. **Do not risk testing TUN on a primary network.** The Release workflow succeeded at `ae7c4c0` and produced GitHub Actions artifacts (see [Installation](installation.md)), but Windows/macOS install scripts were not run live, and there is no GitHub Release, public download, or formal installer; see the [feature status](index.md) and [known limitations](limitations-roadmap.md).

## 1. Prepare

- Use the .NET SDK selected by [global.json](../../global.json): **11.0.101**, roll-forward within the feature band. If `dotnet` is not on `PATH`, substitute the installed path (for example `~/.dotnet/dotnet.exe` or `%USERPROFILE%\.dotnet\dotnet.exe`).
- Start at the repository root. Python 3 (standard library only) runs the docs and packaging checkers. Go, Node.js, Android SDK, clang, and zlib headers are needed only for specific harnesses, Android, or Linux NativeAOT packaging.

## 2. Build and run read-only checks

From the repository root in bash or PowerShell:

```bash
dotnet build TsubasaSharp.slnx -c Release
dotnet test TsubasaSharp.slnx -c Release --no-build
python scripts/ci/check-docs.py
dotnet run --project src/TsubasaSharp.Cli -c Release -- --help
dotnet run --project src/TsubasaSharp.Cli -c Release -- version --json
dotnet run --project src/TsubasaSharp.Cli -c Release -- doctor
dotnet run --project src/TsubasaSharp.Cli -c Release -- status --json
```

The current help lists UDP forwarders `client`/`server`, authenticated `relay` and local mixed `socks5`, foreground privileged `tun`, diagnostics `version`/`--version`, `doctor`, `status`, server helpers `setup server`, `serve`, share commands `share inspect|export|qr`, and rollout commands `upgrade`, `rollback`, `rollout status|recover|bootstrap`. Some require operator-provided signed manifests, a trusted key, or OS privileges; existence in help is not acceptance.

- `version [--json]`: build version, commit, runtime form/version and RID; no update check.
- `doctor`: offline preflight only (runtime/platform, executable readability, embedded crypto self-tests; optional profile validation and temporary local bind). `complete` is always false; service, look-site, handshake, listener health, TUN, route/DNS/proxy residue and install permissions are listed in `notRun`. It is not automatic repair.
- `status`: reads a `tsubasa-sharp.service-state` v1 file written by `serve`. The default Linux path is `/run/tsubasa-sharp/status.json`; a missing file yields `stopped`/`state_file_missing`. Confirming `running` requires a recent heartbeat (under 30 s) plus a live PID with matching start time. It does not query systemd, probe the listener, or establish reachability. Use `--state-file PATH` for a foreground source run.

The current record (local Release, `5f1f659` test snapshot) is **26 test projects, 3124 passed, 4 skipped (all opt-in live/E2E), 0 failed**; see [2026-12-25 progress evidence](../dev/evidence/plan-progress-2026-12-25-zh.md) and [Verification status](verification.md). None of these results closes a v1.0 gate; this documentation sync did not rerun the .NET tests.

## 3. Generate a local server config (no install, no start)

Use a scratch directory. `example.com` and `198.51.100.0/24` are reserved documentation values; listening on `127.0.0.1` is local-only and produces a warning:

```bash
dotnet run --project src/TsubasaSharp.Cli -c Release -- setup server --port 8443 --host example.com --listen 127.0.0.1:8443 --config ./server.json --uri-file ./share.uri
dotnet run --project src/TsubasaSharp.Cli -c Release -- share inspect --file ./share.uri --json
```

`setup server` generates a 32-byte random share password, writes a strict `tsubasa-sharp.server.config` v1 file and an owner-only URI file, and reports `started=false`, `serviceManaged=false`, `lookSiteChecked=false`. Without `--uri-file`, text mode prints the secret URI and a terminal QR; `--qr-png PATH` writes an owner-only secret PNG; `--json` never includes the URI/password/payload. Existing files are refused unless `--force`. Treat URI/PNG/config files as credentials and keep them out of logs and commits.

Run that config as a foreground UDP relay (Ctrl+C to stop):

```bash
dotnet run --project src/TsubasaSharp.Cli -c Release -- serve --config ./server.json --state-file ./service-state.json
# in another terminal:
dotnet run --project src/TsubasaSharp.Cli -c Release -- status --state-file ./service-state.json --json
```

`serve` writes running state only after the UDP listener binds, heartbeats every 5 seconds, and writes stopped on clean Ctrl+C. It does not install a system service, probe look-site or manage TUN. It accepts only relay-baseline `fecGeneration=16`, `fecRepairs=0`, `harq=false`, `reorder=false`; other tuning is rejected with `E_SERVE_PROFILE_UNSUPPORTED`. For the packaged Linux layout, `packaging/linux/INSTALL.txt` describes the separate install then manual `rollout bootstrap` sequence; those scripts are not live-validated on Linux/systemd.

## 4. Optional: desktop preview and local proxy

```bash
dotnet src/TsubasaSharp.App.Avalonia/bin/Release/net11.0/TsubasaSharp.App.Avalonia.dll
```

The Avalonia 12 shell defaults to Simplified Chinese and Light and has five pages. With no active profile it offers a share-import CTA. **Share** opens a modal for a pasted URI or a UTF-8 file; a decoded profile is strictly validated and saved, with overwrite confirmation for an existing ID. Its password stays only in process memory. With a password still in memory, Dashboard can copy a full share URI to the clipboard; there is no UI QR render, scan, or share-file save.

Starting a session launches local `socks5 --profile ... --control`, which serves SOCKS5 CONNECT and limited HTTP on one loopback port. `EngineReady` only means that local engine is ready. `Running` requires explicit system-proxy capture, HTTP and HTTPS roles covered, and fresh health evidence. The Windows backend programs only HTTP/HTTPS; opt-in Windows loopback HTTP tests passed, but there is no browser/HTTPS end-to-end, Linux/macOS live validation, or leak-free guarantee. The desktop UI has no TUN capture and cannot configure TUN/DNS/rules or update itself; see [Client UI](client-ui.md).

To try a local CLI proxy without the UI, use the two-process example with the reserved test password in [CLI examples](cli.md). Bind loopback only: the listener has no client authentication.

## 5. Preview scope at a glance

| Area | Available at `ae7c4c0` | Not available or not accepted |
|---|---|---|
| CLI | Commands in the [CLI reference](cli.md): UDP forwarders, authenticated relay/mixed proxy, `tun`, diagnostics, setup/serve/share, signed `upgrade`/`rollback`/`rollout` | No top-level install/setup flow, `bench`, look-site probe, automatic firewall change, or automatic updates |
| Server | Strict server config, foreground UDP relay with heartbeat, Linux archive/install/systemd/uninstall scripts, signed manifest rollout CLI | No live Linux/systemd install/upgrade/rollback evidence, no published signed archive, no daemon managed by `setup` |
| Desktop/local proxy | Five-page UI, share import/conditional copy, mixed SOCKS5 + limited HTTP, explicit system-proxy capture | No UI TUN/DNS/rules, QR scanning, browser/HTTPS/live Linux/macOS proxy acceptance, auth, SOCKS5 UDP ASSOCIATE, or full HTTP proxying |
| TUN/DNS/rules | Privileged `tun --profile`; IPv4 TUN + OS route/DNS ownership + recovery journal; one normal lifecycle run in an isolated Linux netns; proxy UDP (capability `0x108`) and final `MATCH,DIRECT` (platform socket protector required) | No leak capture, crash recovery, long soak, live Windows Wintun/macOS/Android run, performance acceptance, IPv6, ICMP or UI integration; CLI rules stay narrow and DoH/DoT plus the broader rule bridge are unwired |
| Android | VpnService host and engine seam; Release workflow has produced a demo/self-signed APK artifact | No registered production engine, UI integration, device acceptance, or formal-signed/store package; never reports Running by source design, and the APK is not a working phone VPN |
| Release/update | Release workflow succeeded at `ae7c4c0`, producing GitHub Actions artifacts including three-platform CLI/desktop builds and a signed Android demo APK; the workflow also defines Windows/macOS scripts and a signed manifest/update feed; update library verifies signed feeds and stages over HTTPS | No GitHub Release or public download; this Android build used an ephemeral self-signed demo key; no production signing/notarization/store; update is not wired into CLI/UI/Android and does not execute/unpack/replace |

## Next steps

- [Installation](installation.md): source run, platform scripts/Release workflow limits, Linux package preview.
- [CLI command reference](cli.md): syntax, JSON, exit/error codes, TUN, rollout.
- [TUN, DNS, and rules](tun-dns-rules.md): live evidence, rule subset, proxy UDP and DNS limits.
- [Troubleshooting](troubleshooting.md), [Security and privacy](security-privacy.md), [Uninstall and recovery](uninstall-recovery.md).
- [Verification status](verification.md): counts, opt-in tests, gates and reproduction.

---

[简体中文](../zh-CN/quick-start.md) · [English](quick-start.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [2026-12-25 progress evidence (Chinese)](../dev/evidence/plan-progress-2026-12-25-zh.md) · [live TUN run evidence (Chinese)](../dev/evidence/live-tun-relay-2026-12-25-zh.md)
