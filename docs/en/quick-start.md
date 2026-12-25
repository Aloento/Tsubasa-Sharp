# Quick start and preview scope

> Last updated: 2026-12-25 · Status: development preview at product baseline `fac46c2` (current HEAD `2e0d50a` adds CI static-check steps only); not a release, no published installer, no accepted TUN/VPN product

[简体中文](../zh-CN/quick-start.md) · **English**

## Where this quick start can take you

You can build from source, run local tests, use `version`/`doctor`/`status`, generate a server config and share URI/QR with `setup server`, run a foreground UDP relay with `serve`, try the mixed local proxy, inspect/export share text, and launch the desktop preview with its share-import/export UI. You cannot yet install a signed release, enable an accepted system TUN, or run a working Android VPN. `setup server` creates configuration only; it does not install a service, start it, or probe whether clients can reach it. Linux package scripts exist in `packaging/linux/` but have not been executed on a real OS in this repository's acceptance. See [Status at a glance](index.md#status-at-a-glance) and [Known limitations](limitations-roadmap.md).

## 1. Prepare

- Use .NET SDK **11.0.101** selected by [global.json](../../global.json) (roll-forward to the latest feature band). If `dotnet` is not on `PATH`, substitute your SDK path.
- Obtain this repository and start at its root. Python 3 (standard library only) runs the docs checker; the Linux package checker also uses Python 3. Go, Node.js, Android SDK, clang, and zlib headers are only needed for specific experiments, Android, or NativeAOT packaging.

## 2. Build and run read-only checks

From the repository root (bash or PowerShell):

```bash
dotnet build TsubasaSharp.slnx -c Release
dotnet test TsubasaSharp.slnx -c Release --no-build
dotnet run --project src/TsubasaSharp.Cli -c Release -- --help
dotnet run --project src/TsubasaSharp.Cli -c Release -- version
dotnet run --project src/TsubasaSharp.Cli -c Release -- doctor
dotnet run --project src/TsubasaSharp.Cli -c Release -- status --json
```

These commands do not start a long-running service. The committed help lists `client`, `server`, `relay`, `socks5`, `version`, `doctor`, `status`, `setup server`, `serve`, `share inspect`, `share export`, and `share qr`. `--version [--json]` aliases `version [--json]`.

- `version [--json]`: build version, commit, runtime form/version, RID; no network or update check.
- `doctor`: offline preflight only (runtime/platform, executable readability, embedded crypto self-tests; optional `--profile` validation and `--listen` time-of-check bind). Exit 0 means executed checks passed, 1 an executed check failed, 2 usage. `complete` stays false; service, look-site, handshake, listener-health, TUN, route/DNS/proxy residue, install permissions are in `notRun`. See [CLI doctor](cli.md#doctor-offline-preflight).
- `status [--json]`: reads a service state file (default Linux `/run/tsubasa-sharp/status.json`). A running foreground `serve` writes and heartbeats it; otherwise a missing file normally yields `stopped`/`state_file_missing`. It does not query systemd or probe sockets. See [CLI status](cli.md#status-read-only-state-file).

Evidence: the M6/M7 record (snapshot `315c431`) reports **1906 passed, 1 skipped, 0 failed** across 16 projects ([evidence](../dev/evidence/m6-m7-slices-zh.md)). Later commits added mixed HTTP, diagnostics, Share/QR, FakeTcp/Carrier, Android VpnService host, lifecycle/system-proxy coordination, TUN adapters, CLI setup/serve/share, UI share import/export, TcpStack/Routing/Client.Relay libraries, and Linux packaging; their tests are not part of 1906, and none closes a gate. See [Verification status](verification.md).

## 3. Generate a local server config (no install, no start)

Use a scratch directory for this example (paths are illustrative). `--host example.com` is a reserved documentation name; `--listen 127.0.0.1:8443` is local-only and produces a warning:

```bash
dotnet run --project src/TsubasaSharp.Cli -c Release -- setup server --port 8443 --host example.com --listen 127.0.0.1:8443 --config ./server.json --uri-file ./share.uri
dotnet run --project src/TsubasaSharp.Cli -c Release -- share inspect --file ./share.uri --json
```

`setup server` generates a 32-byte random share password, writes a strict `tsubasa-sharp.server.config` v1 config and an owner-only URI file, and reports `started=false`, `serviceManaged=false`, `lookSiteChecked=false`. Without `--uri-file`, text mode prints the secret share URI and a terminal QR; `--qr-png PATH` writes an owner-only secret PNG; `--json` never includes the URI/password/payload and requires `--uri-file` for automation to obtain the secret. Existing files are refused unless `--force`. The URI file contains the password: do not log or commit it. `share qr` intentionally emits a secret QR and is documented below in the CLI reference; `share inspect`/`export` are secret-free.

To run that config as a foreground relay (Ctrl+C to stop; writes state consumed by `status`):

```bash
dotnet run --project src/TsubasaSharp.Cli -c Release -- serve --config ./server.json --state-file ./service-state.json
# in another terminal:
dotnet run --project src/TsubasaSharp.Cli -c Release -- status --state-file ./service-state.json --json
```

`serve` does not install a daemon, require admin, probe look-site, or manage TUN; `status` reports the file plus process-liveness checks, not end-to-end connectivity. `setup server` defaults to listening on `0.0.0.0:PORT` and advertising the first usable non-loopback IPv4 host, falling back to `127.0.0.1` with a local-only warning when none is available.

## 4. Optional: desktop preview and share import

```bash
dotnet src/TsubasaSharp.App.Avalonia/bin/Release/net11.0/TsubasaSharp.App.Avalonia.dll
```

Avalonia 12 shell, Simplified Chinese + Light by default, five pages, partial Windows smoke only. On first run without an active profile it offers a share-import CTA. **Share** opens a modal to paste a share URI or choose a UTF-8 file; a decoded profile is validated and saved, with overwrite confirmation for an existing ID; its password is kept only in this process's memory. Nodes & profiles and the Dashboard also expose share actions. On the Dashboard, export copies the active profile's share URI to the clipboard only when that profile's password is currently in memory; there is no UI QR display or file save. A UI session launches the local `socks5` CLI mixed listener. `EngineReady` only means the local engine is ready; `Running` requires explicit system-proxy capture covering HTTP/HTTPS plus recent stats. Real-OS system proxy is not live-tested, and there is no TUN. See [Client UI](client-ui.md) and [Configuration](configuration.md).

## 5. Preview scope today

| Area | Available at `fac46c2` | Not available / not accepted |
|---|---|---|
| CLI | `client`, `server`, `relay`, `socks5`, `version`, `doctor`, `status`, `setup server`, `serve`, `share inspect`, `share export`, `share qr` | No `upgrade`, `rollback`, `bench`, formal install command, product `tun`, look-site probe, or automatic firewall changes |
| Server | Strict v1 server config, generated password/share URI, owner-only files, foreground `serve` with state heartbeat | No service install/start by `setup`; no systemctl orchestration inside CLI; Linux package scripts only static-checked; no signing |
| Local proxy | One no-auth mixed port: SOCKS5 CONNECT + HTTP CONNECT + one absolute-form plain HTTP request; provisional TSMS/1 relay | No BIND/UDP ASSOCIATE/keep-alive/upgrades; no real browser/OS E2E; not upstream streams compatibility |
| UI and Share | Share URI/file import, overwrite confirm, first-run CTA, export-to-clipboard when password in memory; redacted CLI export; `share qr` terminal/PNG | No UI QR render/scan, no share-file save, no encrypted backup; URIs/QR contain plaintext password; real-OS proxy and real-device UI untested |
| TUN/DNS/rules | Libraries + adapters only: TUN devices, packet pipeline, Dns, Rules, Routing bridge, TcpStack terminator, FakeTcp/Carrier | No product TUN wiring or `tun` command, no routes/DNS takeover, no end-to-end TCP session; G12/G13/G14 not passed |
| Android | VpnService host/engine seam in source | No engine factory registered; `Blocked`/`EngineUnavailable`, never `Running`; no UI integration/device acceptance/signed APK |

## Next steps

- Installation and Linux package preview: [Installation (source build only)](installation.md).
- Commands and formats: [CLI command reference](cli.md), [Configuration and local data](configuration.md).
- Safety and failures: [Troubleshooting](troubleshooting.md), [Security and privacy](security-privacy.md), [Uninstall, cleanup, and recovery](uninstall-recovery.md).
- Evidence: [Verification status](verification.md).

---

[简体中文](../zh-CN/quick-start.md) · [English](quick-start.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 slice evidence (Chinese)](../dev/evidence/m6-m7-slices-zh.md)
