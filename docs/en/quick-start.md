# Quick start and preview scope

> Last updated: 2026-12-25 · Baseline `b9db154` · Status: development preview; source run and limited Linux package/rollout slice; no published installer, accepted privileged TUN, or working Android VPN

[简体中文](../zh-CN/quick-start.md) · **English**

## Where this quick start can take you

Build from source, run diagnostics and tests, generate a local server config, run a foreground UDP relay, try the limited local mixed proxy and desktop preview, and inspect share/QR helpers. On Linux, a committed packaging slice adds a server installer/systemd unit and signed rollout commands, but it has only static/helper checks—not a live install or upgrade. A committed foreground `tun` command exists on Windows/Linux and requires administrator/root privileges, but it has not been run against a real TUN in this checkout; do not test it on a primary network or rely on it as a VPN. See the [feature status](index.md) and [known limitations](limitations-roadmap.md).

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

The committed help lists the network/UDP commands `client`, `server`, `relay`, `socks5`, the foreground `tun`, diagnostics `version`/`--version`, `doctor`, `status`, server helpers `setup server`, `serve`, share commands `share inspect|export|qr`, and rollout commands `upgrade`, `rollback`, `rollout status|recover|bootstrap`. Some of these require operator-provided signed manifests, a trusted key, or OS privileges; existence in help is not acceptance.

- `version [--json]`: build version, commit, runtime form/version and RID; no update check.
- `doctor`: offline preflight only (runtime/platform, executable readability, embedded crypto self-tests; optional profile validation and temporary local bind). Exit 0 means all executed checks passed, 1 an executed check failed, 2 usage. `complete` is always false; service, look-site, handshake, listener health, TUN, route/DNS/proxy residue and install permissions are listed in `notRun`.
- `status`: reads a `tsubasa-sharp.service-state` v1 file written by `serve`. The default Linux path is `/run/tsubasa-sharp/status.json`; a missing file yields `stopped`/`state_file_missing`. Confirming `running` requires a recent heartbeat (under 30 s) plus a live PID with matching start time. It does not query systemd, probe the listener, or establish reachability. Use `--state-file PATH` for a foreground source run.

The current evidence records **2951 passed, 4 skipped (all opt-in live/E2E), 0 failed across 25 test projects** in local Release; see [2026-12-25 progress evidence](../dev/evidence/plan-progress-2026-12-25-zh.md) and [Verification status](verification.md). None of these results closes a v1.0 gate.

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

`serve` writes running state only after the UDP listener binds, heartbeats every 5 seconds, and writes stopped on clean Ctrl+C. It does not install a system service, probe look-site or manage TUN. It accepts only relay-baseline `fecGeneration=16`, `fecRepairs=0`, `harq=false`, `reorder=false`; other tuning is rejected with `E_SERVE_PROFILE_UNSUPPORTED` rather than silently ignored. For the packaged Linux layout, `packaging/linux/INSTALL.txt` describes the separate install then manual `rollout bootstrap` sequence; those scripts are not live-validated here.

## 4. Optional: desktop preview and local proxy

```bash
dotnet src/TsubasaSharp.App.Avalonia/bin/Release/net11.0/TsubasaSharp.App.Avalonia.dll
```

The Avalonia 12 shell defaults to Simplified Chinese and Light and has five pages. On first run without an active profile it offers a share-import CTA. **Share** opens a modal for a pasted URI or a UTF-8 file; a decoded profile is strictly validated and saved, with overwrite confirmation for an existing ID. Its password stays only in process memory. With a password still in memory, Dashboard can copy a full share URI to the clipboard; there is no UI QR render, scan, or share-file save.

Starting a session launches local `socks5 --profile ... --control`, which serves SOCKS5 and limited HTTP on one loopback port. `EngineReady` only means that local engine is ready. `Running` requires explicit system-proxy capture, HTTP and HTTPS roles covered, and fresh engine health evidence (relay liveness when reported, otherwise a fresh stats fallback). The Windows backend programs only HTTP/HTTPS; opt-in Windows loopback HTTP tests passed, but there is no browser/HTTPS end-to-end, Linux/macOS live validation, or leak-free guarantee. The desktop UI has no TUN capture. See [Client UI](client-ui.md).

To try a local CLI proxy without the UI, use the two-process example with the reserved test password in [CLI examples](cli.md). Bind loopback only: the listener has no client authentication.

## 5. Preview scope at a glance

| Area | Available in committed `b9db154` | Not available or not accepted |
|---|---|---|
| CLI | All commands in the [CLI reference](cli.md): UDP forwarders, mixed relay/proxy, `tun`, diagnostics, setup/serve/share, signed `upgrade`/`rollback`/`rollout` | No top-level install/setup flow, `bench`, look-site probe, automatic firewall change, or automatic updates |
| Server | Strict server config, foreground UDP relay with heartbeat, Linux archive/install/systemd/uninstall scripts, signed manifest rollout CLI | No live Linux/systemd install/upgrade/rollback evidence, no published signed archive, no daemon managed by `setup` |
| Desktop/local proxy | Five-page UI, share import/conditional copy, mixed SOCKS5 + limited HTTP, explicit system-proxy capture | No UI TUN/DNS/rules, QR scanning, browser/HTTPS/live Linux/macOS proxy acceptance, auth, SOCKS5 UDP, or full HTTP proxying |
| TUN/DNS/rules | Privileged frontend `tun --profile`; IPv4 TUN + OS route/DNS ownership + recovery journal; only TCP forwarded via relay; restricted PROXY/REJECT rule subset and fake-IP policy | No real privileged TUN run here; no proxy UDP, DoH/DoT, full rule types/datasets, IPv6, crash-recovery daemon, UI integration, or leak test |
| Android | VpnService host and engine seam | No registered production engine, UI integration, device acceptance, or signed APK; never reports Running by source design |

## Next steps

- [Installation](installation.md): source run, Linux package preview, signed rollout limits.
- [CLI command reference](cli.md): syntax, JSON, exit/error codes, TUN, rollout.
- [Troubleshooting](troubleshooting.md), [Security and privacy](security-privacy.md), [Uninstall and recovery](uninstall-recovery.md).
- [Verification status](verification.md): counts, opt-in tests, gates and reproduction.

---

[简体中文](../zh-CN/quick-start.md) · [English](quick-start.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [2026-12-25 progress evidence (Chinese)](../dev/evidence/plan-progress-2026-12-25-zh.md)
