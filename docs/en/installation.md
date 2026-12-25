# Installation (source build only)

> Last updated: 2026-12-25 · Status: development preview; no formal installer or release package has been published

[简体中文](../zh-CN/installation.md) · **English**

## Current status

There is **no published** Windows/macOS installer, `.deb`, `.dmg`, `.pkg`, signed APK, release zip, or supported download channel. CI build logs are verification records, not downloads. The target installation UX in [PLAN](../PLAN.md) chapter 8 is not a claim of availability.

Two packaging improvements are committed at `fac46c2`:

- `packaging/linux/` contains a Linux **server** packaging slice: `build-release.sh` (NativeAOT publish to a tar archive), `install.sh`, a hardened `tsubasa-sharp.service`, `uninstall.sh`, and `INSTALL.txt`. `scripts/ci/check-package.py` statically checks the package. This environment has not executed the packaging scripts or a NativeAOT publish on Linux; no archive is published, and checksums are not signatures. The service install has not been run on a real systemd host.
- The CLI has `setup server`, `serve`, `share inspect/export/qr`, `version`, offline `doctor`, and file-based `status`; the UI can import a share URI and copy one when the password is still in memory. These do not constitute an installer, look-site probe, firewall setup, or service manager integration. See the [CLI reference](cli.md) and [Client UI](client-ui.md).

## Source prerequisites

- **.NET SDK**: the version in [global.json](../../global.json), currently **11.0.101** (`rollForward` allows the latest feature band).
- **Source**: this repository; run commands from its root.
- **PowerShell 7 or bash** to enter commands; **Python 3** for the documentation checker.
- Go, Node.js, Android SDK, clang, and zlib headers are only needed for specific experiments, the Android target, or Linux NativeAOT packaging. The packaging archive build requires .NET SDK, clang, and zlib development headers.
- **Platform validation**: local Release build/tests are on Windows; CI has Windows/Linux CLI NativeAOT smoke records and Android emulator smoke records. Those do not accept Android device behavior, real TUN, or real-OS system proxy. The 1906 M6/M7 slice passes are a `315c431` snapshot and do not include later commits; see [Verification status](verification.md).

## Build from source

```bash
dotnet build TsubasaSharp.slnx -c Release
dotnet test TsubasaSharp.slnx -c Release --no-build
dotnet run --project src/TsubasaSharp.Cli -c Release -- --help
```

If `dotnet` is not on `PATH`, use the installed SDK path (for example `%USERPROFILE%\.dotnet\dotnet.exe` on Windows or `~/.dotnet/dotnet.exe`). Outputs:

| Artifact | Path relative to repository root | Purpose |
|---|---|---|
| CLI | `src/TsubasaSharp.Cli/bin/Release/net11.0/TsubasaSharp.Cli.dll` | `dotnet <dll>`; a Windows `.exe` sits beside it |
| Desktop preview | `src/TsubasaSharp.App.Avalonia/bin/Release/net11.0/TsubasaSharp.App.Avalonia.dll` | Launch the Avalonia UI with `dotnet <dll>` |
| Android | Android toolchain build | Host VpnService code exists but no engine factory is registered; not a usable phone VPN or installable supported package |

Help uses the name `tsubasa-sharp`, but a source build is `TsubasaSharp.Cli` and is **not installed on PATH**. Invoke it with `dotnet run --project src/TsubasaSharp.Cli -c Release -- …` or the DLL above.

## Start a preview

### Command line

```bash
dotnet run --project src/TsubasaSharp.Cli -c Release -- --help
# or with the built assembly:
dotnet src/TsubasaSharp.Cli/bin/Release/net11.0/TsubasaSharp.Cli.dll --help
```

Help lists `client`, `server`, `relay`, `socks5`, `version`, `doctor`, `status`, `setup server`, `serve`, `share inspect`, `share export`, and `share qr`. Read the [CLI reference](cli.md) before running a network command. The committed CLI has no `upgrade`, `rollback`, `bench`, or `tun` command, and no top-level installation command. A `setup server` example is in the [Quick start](quick-start.md); it creates configuration and secrets, not a running service.

### Desktop shell

```bash
dotnet src/TsubasaSharp.App.Avalonia/bin/Release/net11.0/TsubasaSharp.App.Avalonia.dll
```

The Avalonia preview defaults to Simplified Chinese and Light, has five pages, can import a share URI/file, and can start a local mixed SOCKS5+HTTP `socks5 --profile … --control` session. It requires a CLI it can discover; set `TSUBASA_CLI_PATH` to the built CLI file if needed and restart. System proxy is an explicit capture choice, not automatic; real-OS enable/restore and Android device behavior are not accepted. See [Client UI](client-ui.md).

## Linux server packaging slice (not OS-validated here)

`packaging/linux/INSTALL.txt` describes the intended archive workflow. Summarized from the committed scripts and installer notes, **not verified by running them**:

- `build-release.sh` builds a self-contained NativeAOT server CLI archive for a Linux RID. It needs a Linux build host with .NET SDK, clang, and zlib development headers. `install.sh` verifies `SHA256SUMS` by default, installs `/usr/local/lib/tsubasa-sharp/tsubasa-sharp` with a `/usr/local/bin/tsubasa-sharp` symlink, copies `uninstall.sh`, installs `/etc/systemd/system/tsubasa-sharp.service`, creates root-owned `/etc/tsubasa-sharp` (0700), and runs `systemctl daemon-reload`. It does not enable/start the service, change firewall rules, or overwrite an existing config.
- The unit runs `serve --config /etc/tsubasa-sharp/server.json --state-file /run/tsubasa-sharp/status.json` as root with a restricted capability set (`CAP_NET_BIND_SERVICE`), `NoNewPrivileges`, `ProtectSystem=strict`, and `MemoryDenyWriteExecute` (so it targets NativeAOT, not a CoreCLR/JIT development build). It restarts on failure every 5 seconds. After installing, an operator would run `setup server` to create the config and then enable/start the unit manually; see `INSTALL.txt`.
- The installed `uninstall.sh` stops/disables the unit and removes installed files but keeps `/etc/tsubasa-sharp` by default; `--purge` removes the default config directory when the service is not active. `--root DIR` is a test prefix. No OS execution, install permissions acceptance, look-site probe, live health, upgrade, or rollback is included. No signed or published archive exists.

## Mobile and macOS

- **macOS desktop**: source-build shell only here; no signed app bundle, no Mac acceptance, no published build.
- **Android**: source has a VpnService host with consent/notification/TUN lifecycle and an engine seam (`5fa8d0a`), guarded foreground operations (`b0dcf22`), but no data-plane engine factory is registered. By source it reports `Blocked`/`EngineUnavailable` and never `Running`. There is no installable accepted VPN, real-device TUN acceptance, or signed release. Do not instruct users to sideload an APK and browse.
- **iOS**: conditional v1.1 scope; nothing is installable.

## Updating and removal

There is no auto-updater or `upgrade`/`rollback` command. To refresh a source preview, obtain newer source and rebuild. The Linux unit install has its scripted uninstaller described above; source checkouts and desktop data are cleaned manually. See [Uninstall, cleanup, and recovery](uninstall-recovery.md).

## Build failures

Compare the SDK with [global.json](../../global.json) and read the full error. Packaging failures on non-Linux hosts or without clang/zlib are expected. See [Verification status](verification.md) and [Troubleshooting](troubleshooting.md).

---

[简体中文](../zh-CN/installation.md) · [English](index.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 slice evidence (Chinese)](../dev/evidence/m6-m7-slices-zh.md)
