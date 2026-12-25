# Installation (source run, Linux installer, and limits)

> Last updated: 2026-12-25 · Baseline `c2a23b1` · Status: no published installer or signed archive; source run plus a Linux server packaging/rollout slice that is not live-validated on Linux/systemd

[简体中文](../zh-CN/installation.md) · **English**

## Current status

There is **no published** Windows/macOS installer, `.deb`, `.dmg`, `.pkg`, signed APK, release zip, or supported download channel. CI/local build logs are evidence, not downloads. The target UX in [PLAN](../PLAN.md) is not a claim of availability.

What is committed at `c2a23b1`:

- Source builds and the committed CLI/desktop preview described below.
- A Linux **server** packaging slice in `packaging/linux/`: NativeAOT archive build script, `install.sh`, hardened `tsubasa-sharp.service`, `uninstall.sh`, and `INSTALL.txt`. `scripts/ci/check-package.py` performs static and helper-level checks. These scripts have **not been executed on a real Linux/systemd host** in this checkout, and no NativeAOT archive has been produced here. Checksums detect changed bytes; they are not signatures.
- CLI `setup server`, `serve`, `share inspect|export|qr`, `version`, offline `doctor`, file-based `status`, and signed rollout commands `upgrade`, `rollback`, `rollout bootstrap|recover|status`. These do not create a published installer, probe reachability, or change firewall rules.

## Source prerequisites

- **.NET SDK**: the version in [global.json](../../global.json), currently **11.0.101** (`rollForward` allows the latest feature band).
- **Source**: this repository; run commands from its root.
- **PowerShell 7 or bash** to enter commands; **Python 3** for documentation/package checkers.
- Go, Node.js, Android SDK, clang, and zlib development headers are only needed for specific experiments, the Android target, or Linux NativeAOT packaging.
- **Platform validation**: the recorded 25-project local Release run is on Windows (2951 passed, 4 opt-in skips); see [Verification status](verification.md) and the [progress evidence](../dev/evidence/plan-progress-2026-12-25-zh.md). It does not accept privileged TUN, real Linux/systemd install/upgrade, macOS, browser/HTTPS system-proxy behavior, or Android devices.

## Build and run from source

```bash
dotnet build TsubasaSharp.slnx -c Release
dotnet test TsubasaSharp.slnx -c Release --no-build
dotnet run --project src/TsubasaSharp.Cli -c Release -- --help
dotnet src/TsubasaSharp.Cli/bin/Release/net11.0/TsubasaSharp.Cli.dll --help
```

If `dotnet` is not on `PATH`, use the installed SDK path (for example `%USERPROFILE%\.dotnet\dotnet.exe` on Windows or `~/.dotnet/dotnet.exe`). Built artifacts:

| Artifact | Path relative to repository root | Purpose |
|---|---|---|
| CLI | `src/TsubasaSharp.Cli/bin/Release/net11.0/TsubasaSharp.Cli.dll` | `dotnet <dll>`; a Windows `.exe` sits beside it |
| Desktop preview | `src/TsubasaSharp.App.Avalonia/bin/Release/net11.0/TsubasaSharp.App.Avalonia.dll` | Avalonia UI with `dotnet <dll>` |
| Android | Android toolchain build | VpnService host exists; no production engine factory, UI integration, or usable signed phone VPN |

Help and docs call the tool `tsubasa-sharp`, but a source build is named `TsubasaSharp.Cli` and is **not installed on PATH**. Invoke it with `dotnet run --project src/TsubasaSharp.Cli -c Release -- ...` or the built DLL. Read the [CLI reference](cli.md) before running network, privileged, or rollout commands.

### Start a preview

```bash
dotnet src/TsubasaSharp.App.Avalonia/bin/Release/net11.0/TsubasaSharp.App.Avalonia.dll
dotnet run --project src/TsubasaSharp.Cli -c Release -- version --json
dotnet run --project src/TsubasaSharp.Cli -c Release -- doctor
```

The desktop preview defaults to Simplified Chinese/Light, has five pages, can import a share URI/file, and launches a local mixed SOCKS5/HTTP `socks5 --profile ... --control` child. It requires a discoverable CLI (set `TSUBASA_CLI_PATH` to the built CLI file if needed and restart). System-proxy capture is an explicit choice, not automatic; see [Client UI](client-ui.md). The local setup/serve example is in [Quick start](quick-start.md).

### Privileged TUN CLI (unverified live)

`tun --profile PATH` is now a real committed CLI entry point, not just a library. It creates an IPv4 TUN interface and owns OS routes/DNS through `TunnelHost`; it needs administrator/root and platform prerequisites (Linux iproute2 + resolvectl/systemd-resolved and `/dev/net/tun`; Windows elevated PowerShell networking modules plus an external `wintun.dll` and existing adapter or `--create-adapter`). It is **not wired into the desktop UI** and has not been run against a real TUN in this checkout. Do not use it as a turnkey VPN. Read [TUN, DNS, and rules](tun-dns-rules.md) and the [CLI TUN section](cli.md) before considering it; test only on a disposable authorized host.

## Linux server packaging and rollout slice

`packaging/linux/INSTALL.txt` is the detailed operator contract. The summary below is not a live-validation claim.

### Build the archive (Linux host only)

`build-release.sh` publishes a self-contained NativeAOT **server CLI** for `linux-x64` or `linux-arm64`. It requires a Linux build host with the selected .NET SDK, clang, and zlib development headers. It leaves signing to an optional external operator hook and embeds no key or manifest generator. Failed builds produce no archive. This checkout has not produced or live-tested a NativeAOT archive.

### Install (root)

1. Verify the archive `.sha256` and the flat archive contents with `sha256sum -c`; checksums prove byte integrity, not publisher identity. Unpack into an empty directory.
2. Run `sudo ./install.sh` (test prefixes can use `--root DIR`; `--skip-verify` is only for local development builds). It verifies `SHA256SUMS` by default and installs a versioned payload under `/usr/local/lib/tsubasa-sharp/releases/<VERSION>/tsubasa-sharp`, a relative `current` symlink, `/usr/local/bin/tsubasa-sharp`, an uninstaller copy, and `/etc/systemd/system/tsubasa-sharp.service`; it creates root-owned `/etc/tsubasa-sharp` (0700) and runs `systemctl daemon-reload` when available.
3. `install.sh` **does not enable or start the service**, invoke rollout bootstrap, change firewall rules, or overwrite `/etc/tsubasa-sharp/server.json`. Re-running is intended to be idempotent; it refuses to replace real files/directories at link paths.

### Configure and first start (manual)

```bash
sudo tsubasa-sharp setup server --port 443
sudo tsubasa-sharp rollout bootstrap --version <VERSION> --release-dir /usr/local/lib/tsubasa-sharp/releases/<VERSION>
sudo tsubasa-sharp doctor
sudo tsubasa-sharp rollout status
# optional for boot-time start, after bootstrap:
sudo systemctl enable tsubasa-sharp.service
```

`setup server` only writes the root-owned config (0600) and prints/emits a share URI with a plaintext password; do not log it. Add explicit `--listen`/`--host` if clients connect from other hosts. `rollout bootstrap` is a **local trust-root** operation: it copies the installed payload into `/var/lib/tsubasa-sharp/rollout`, writes the ledger, repoints `current`, starts the unit, and health-checks systemd plus a recent running state file (default `/run/tsubasa-sharp/status.json`). It does not verify a signed manifest and needs no release public key. The unit runs `serve --config /etc/tsubasa-sharp/server.json --state-file /run/tsubasa-sharp/status.json` with `RuntimeDirectory`, root UID, restricted capabilities, `NoNewPrivileges`, `ProtectSystem=strict`, and settings targeting NativeAOT. The operator must allow the chosen UDP port; nothing edits firewall rules.

If bootstrap start/health fails, it exits 1 (structured as `E_ROLLOUT_BOOTSTRAP_START_FAILED` or `E_ROLLOUT_BOOTSTRAP_UNHEALTHY` with `--json`) while the ledger records the release as active. Fix the service and rerun `rollout bootstrap`; do **not** use `rollout recover` for this because no transaction journal exists after bootstrap and recover is a no-op. Output is secret-free. See [CLI rollout](cli.md) and `INSTALL.txt`.

### Signed upgrade, rollback, and recovery

The Linux layout is designed for signed-manifest rollout operations. Keys and manifests are **operator-supplied**; the repository supplies no signing key, certificate, or manifest generator:

- Trusted public key: ECDSA P-256, SubjectPublicKeyInfo PEM, default `/etc/tsubasa-sharp/release-public.pem`, override `--public-key FILE`. Default key id is `release` (`--key-id ID`).
- Signed manifest: schema `tsubasa.release-manifest` v1, strict SemVer 2.0.0 version, per-RID artifact name and SHA-256 of the `.tar.gz` (not the binary), UTC publish time, ECDSA P-256/SHA-256 signature and key id. Optional fields include minimum version and release notes. Supply the artifact directory locally; nothing downloads a feed.
- `upgrade --manifest PATH --artifact-dir DIR`: verifies signature and artifact SHA-256 before extraction, requires a newer version (same version and digest is already active), backs up the active payload/ledger, stops the unit, switches the ledger and `current` link, starts and health-checks; on failure it attempts automatic rollback. Only one previous release is retained.
- `rollback`: uses the retained previous release with the same checks, still loads the trusted public key, and consumes the previous target when successful; a second rollback has nothing to return to. A newly bootstrapped install has no previous release.
- `rollout recover`: retries an interrupted/failed transaction from the journal; safe to repeat. `rollout status`: reads the ledger and reports active/previous/pending without contacting systemd. Do not hand-delete `state.json`, `transaction.json`, or backups unless you accept losing the ledger.
- Configuration, service state and other data are **not** backed up or migrated by rollout; only the payload and ledger are. No key rotation, revocation, expiry, or feed freshness checks exist. A local attacker who can write the rollout root or swap trust keys is outside this protection.

Upgrade/rollback/rollout exit **0** for success or already active, **1** for failed/rolled back/rollback failed/unhealthy bootstrap/cancelled, **2** for usage. Exit 1 with `status=rolledBack` means the old release was restored and healthy; inspect JSON. The full option/JSON/error table is in [CLI rollout](cli.md). None of this was executed against real systemd here.

### Uninstall

`sudo /usr/local/lib/tsubasa-sharp/uninstall.sh` (or the archive copy) stops/disables the unit when systemctl is available, removes the unit and installer-created links/files, and keeps `/etc/tsubasa-sharp` by default. `--purge` removes the default config directory but **never** removes rollout state/backups. `--root DIR` is a test prefix. See [Uninstall and recovery](uninstall-recovery.md).

## macOS, Android, and iOS

- **macOS desktop**: source-build Avalonia shell only here; no signed app bundle, Mac acceptance, or published build.
- **Android**: source has a VpnService host with consent/notification/TUN lifecycle and an engine seam, but no production engine factory is registered. By source it reports `Blocked`/`EngineUnavailable` and never `Running`; there is no UI integration, device acceptance, new APK, or signed release. Do not treat it as a phone VPN.
- **iOS**: conditional v1.1 scope; nothing is implemented or installable.

## Updating a source preview and build failures

For a source checkout, obtain newer source and rebuild; the signed rollout commands do not update a source tree. Only the Linux packaged layout has scripted upgrade/rollback and uninstall.

If the build fails, compare the SDK with [global.json](../../global.json), read the first full error, and use the exact project path. Linux NativeAOT archive builds cannot run on a Windows host or without clang/zlib. If parallel work holds `bin`/`obj` locks, retry or use an independent output directory; do not kill other processes. See [Troubleshooting](troubleshooting.md).

---

[简体中文](../zh-CN/installation.md) · [English](installation.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [2026-12-25 progress evidence (Chinese)](../dev/evidence/plan-progress-2026-12-25-zh.md)
