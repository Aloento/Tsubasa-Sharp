# Installation (source build only)

> Last updated: 2026-12-25 · Status: development preview; no formal installer or release package

[简体中文](../zh-CN/installation.md) · **English**

## What cannot be installed today

There is currently **no** released Windows/macOS/Linux installer, `.deb`, `.dmg`, `.pkg`, signed APK, offline release zip, Linux service script, or system helper installer. CI build logs and temporary artifacts are verification records, not supported download channels. Do not treat the target UX in [PLAN](../PLAN.md) chapter 8 (packages, `setup`, system services, upgrade/rollback, uninstallers, and complete install diagnostics) as installation steps available today. The CLI now has limited offline `doctor` and read-only `status` baselines, but `doctor` installs or repairs nothing, `status` has no service producer, and neither is an installation flow or a `setup` command.

The supported preview route is to build from this repository with the .NET SDK and run the outputs directly. These commands install no system service or driver and register no login/startup item.

## Prerequisites

- **.NET SDK**: use the version selected by [global.json](../../global.json), currently **11.0.101** (`rollForward` allows the latest feature band). Building the preview needs the SDK; it is not bundled by an installer.
- **Source**: obtain this repository and run commands from its root.
- **PowerShell 7 / bash**: to enter commands; both are not required at once.
- **Python 3**: only needed for the docs checker, which uses only the standard library.
- **Platform validation status**: the Release solution build and slice tests have local Windows validation. CLI NativeAOT smoke runs have Windows/Linux CI records, but the complete desktop has only partial Windows smoke coverage. Linux, macOS desktop, and Android must not be described as accepted platforms. The 1906 M6/M7 passes are a `315c431` snapshot and omit later commits such as mixed-listener, CLI diagnostics, Share/QR libraries, FakeTcp/Carrier, VpnService host, lifecycle coordination, and TUN adapters; see [Verification status](verification.md).

Go, Node.js, Visual Studio, Xcode, the Android SDK, and WSL are normally not needed for `dotnet build`. They are additional toolchains for historical interop scripts, NativeAOT publishing, or the Android target, not part of this installation page.

## Build from source

From the repository root:

```bash
dotnet build TsubasaSharp.slnx -c Release
dotnet test TsubasaSharp.slnx -c Release --no-build
dotnet run --project src/TsubasaSharp.Cli -c Release -- --help
```

If `dotnet` is not on `PATH`, use the path where you installed the SDK (for example `%USERPROFILE%\.dotnet\dotnet.exe` on Windows or `~/.dotnet/dotnet.exe` on Unix-like systems). After a successful build, the main outputs are:

| Artifact | Path (relative to repository root) | Purpose |
|---|---|---|
| CLI assembly | `src/TsubasaSharp.Cli/bin/Release/net11.0/TsubasaSharp.Cli.dll` | Run with `dotnet <dll>` on any platform; a Windows `.exe` is beside it |
| Desktop preview | `src/TsubasaSharp.App.Avalonia/bin/Release/net11.0/TsubasaSharp.App.Avalonia.dll` | Launch the Avalonia shell with `dotnet <dll>` |
| Android target | Built separately with the Android toolchain | Not a supported user installation in this page |

The name in CLI help is `tsubasa-sharp`, but the current build artifact is `TsubasaSharp.Cli` and is **not installed as a command on PATH**. Use `dotnet run --project src/TsubasaSharp.Cli -c Release -- …` or invoke the DLL above.

## Start the preview

### Command line

```bash
dotnet run --project src/TsubasaSharp.Cli -c Release -- --help
# or, after building:
dotnet src/TsubasaSharp.Cli/bin/Release/net11.0/TsubasaSharp.Cli.dll --help
```

This only checks help. Read the [CLI command reference](cli.md) before starting a network command; today there are the experimental `client`, `server`, `relay`, and `socks5` commands plus read-only diagnostic baselines `version`, `doctor`, and `status`, with no `setup`, `upgrade`, `rollback`, or `bench`. The `socks5` local listener provides a mixed SOCKS5+HTTP proxy, but no accepted global TUN or system service.

### Desktop shell

```bash
dotnet src/TsubasaSharp.App.Avalonia/bin/Release/net11.0/TsubasaSharp.App.Avalonia.dll
```

This is a preview shell, not an installed client. It defaults to Simplified Chinese and the Light theme, has five pages, and can start a local `socks5` CLI session (the CLI listener is a mixed SOCKS5+HTTP listener). Committed lifecycle/system-proxy coordination is covered by unit/ViewModel tests, but real-OS proxy behavior is untested and unaccepted. If the UI cannot find the CLI, build the CLI as above, set `TSUBASA_CLI_PATH` to the actual file, and restart the app. It has no TUN toggle and installs no system proxy, driver, or service. See [Client UI](client-ui.md).

## Platform and mobile notes

- **Linux server/desktop**: the CLI and desktop projects can be built from source, but there is no `install.sh`, systemd unit, or release package. LAN/WAN deployment and live OS system-proxy acceptance remain incomplete.
- **macOS desktop**: no signed `.app`/`.pkg`/`.dmg`; the desktop shell's source path has not been accepted on a Mac, and no UDP-only build is released.
- **Android**: source has an `net11.0-android37.0` shell target and CI emulator smoke records. `5fa8d0a` commits a VpnService host, but no data-plane engine is registered: by source design it reports `Blocked`/`EngineUnavailable` and never `Running`. There is no accepted phone VPN, real-device acceptance, signed release, or user-installable package. Do not give users "sideload the APK and browse" instructions yet.
- **iOS**: conditional v1.1 delivery in PLAN, outside v1.0; nothing is installable today.

## Updating and removal

There is no auto-updater or `upgrade`/`rollback` command; refreshing a source preview means obtaining the newer source and rebuilding. For removal, see [Uninstall, cleanup, and recovery](uninstall-recovery.md): there is no uninstaller; stop processes, check the system proxy and local data, then handle them manually.

## When the build fails

Check the SDK version against [global.json](../../global.json), then inspect the complete error output. For slice build evidence and test status, see [Verification status](verification.md). Common failures, a missing CLI, profile errors, and proxy issues are covered in [Troubleshooting](troubleshooting.md).

---

[简体中文](../zh-CN/index.md) · [English](index.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 slice evidence (Chinese)](../dev/evidence/m6-m7-slices-zh.md)
