# Installation (source run, Linux installer, and limits)

> Last updated: 2026-12-25 · Baseline `ae7c4c0` · Status: no published installer or signed archive; source run is available; a successful Release workflow produced GitHub Actions artifacts, but install scripts and Linux/systemd rollout are still not live-validated

[简体中文](../zh-CN/installation.md) · **English**

## Current status

There is **no published** Windows/macOS installer, `.deb`, `.dmg`, `.pkg`, formally signed APK, release zip, or supported download channel. CI/local logs and Actions artifacts are verification evidence, not a user download channel. The target UX in [PLAN](../PLAN.md) is not a claim of availability.

What is committed, defined, and backed by a successful workflow run at `ae7c4c0`:

- Source builds and the CLI/desktop preview below; this is the path available now without relying on a public download.
- A Linux **server** packaging slice in `packaging/linux/`: NativeAOT archive build script, `install.sh`, hardened `tsubasa-sharp.service`, `uninstall.sh`, and `INSTALL.txt`. `scripts/ci/check-package.py` performs static and helper-level checks. These scripts have **not completed a live Linux/systemd install/upgrade acceptance**, and signed rollout commands still have no real systemd run evidence. Checksums detect changed bytes; they are not signatures.
- The `.github/workflows/release.yml` Release workflow definition and Windows/macOS install/uninstall scripts (`packaging/windows`, `packaging/macos`): manual/tag-triggered three-platform CLI/desktop builds, Android APK, Linux rollout manifest/update feed and verifier tools. See the next section for the successful run and artifact limits.
- CLI `setup server`, `serve`, `share inspect|export|qr`, `version`, offline `doctor`, file-based `status`, and signed rollout commands `upgrade`, `rollback`, `rollout bootstrap|recover|status`. `setup` only creates files; it installs no system service, probes no reachability and changes no firewall.
- The `TsubasaSharp.Update` signed-feed verification and HTTPS staging library (not wired into CLI/UI/Android, and it does not execute/unpack/replace), plus bundled `data/rule-data` and DoH/DoT transport libraries; none of these is an installer.

## Release workflow and platform scripts (current limits)

- **GitHub Actions status:** recorded Actions runs show CI run `51813734612` and Release run `51813733907` both succeeded at final baseline `ae7c4c0`. All Release jobs passed, including the signed Android release APK and the signed `assemble` release bundle. Artifact `tsubasa-sharp-release-0.1.0-preview.1` (388227234 bytes) was uploaded as a GitHub Actions workflow artifact. The assemble log reports `signing=provided-key` (the configured repository demo signing key; its key id is masked in public logs) and `android=ephemeral-demo`. This Android build used an ephemeral self-signed demo key because no persistent Android signing secrets were configured; it is not production trust. The workflow created no GitHub Release, push, or deployment, so **this is not a public download or formal installer**. Linux/systemd installation, Windows/macOS scripts, and Windows/macOS TUN remain unvalidated on their live systems.
- **Workflow outputs and limits:** NativeAOT CLI and self-contained desktop packages for Windows x64, Linux x64 and macOS arm64; Android APK (persistent configured key when supplied, otherwise a temporary self-signed demo key per run); Windows/macOS install/uninstall scripts; Linux rollout manifest, ECDSA P-256-signed update feed, public key, `SHA256SUMS` and verifier tools. Artifacts upload as GitHub Actions artifacts (produced at `ae7c4c0` in run `51813733907`); the workflow neither creates a GitHub Release nor pushes/deploys.
- **Signing and trust:** without `RELEASE_SIGNING_KEY_PEM`, each run generates a temporary demo signing key; there is no pinned production release trust root. `UpdateTrustStore.Default` trusts only the public demo key and cannot directly verify every CI artifact. Windows has no Authenticode; macOS is ad-hoc signed only (Gatekeeper may block), with no Developer ID/notarization; Android uses a self-signed/demo key. Nothing is published to official stores. `SHA256SUMS` and an unsigned summary are not publisher identity signatures.
- **Scripts not run live:** Windows/macOS install/uninstall scripts have not been run for acceptance on those systems this round and must not be treated as supported installers; Linux install/service scripts also have no live systemd run. No production install/update handoff exists: the Update library does not execute, unpack or replace files, and CLI/UI/Android have no update entry point.

## Source prerequisites

- **.NET SDK**: the version in [global.json](../../global.json), currently **11.0.101** (`rollForward` allows the latest feature band).
- **Source**: this repository; run commands from its root.
- **PowerShell 7 or bash** to enter commands; **Python 3** for documentation/package checkers.
- Go, Node.js, Android SDK, clang, and zlib development headers are only needed for specific experiments, the Android target, or Linux NativeAOT packaging.
- **Platform validation**: the current record (local Windows Release at the `5f1f659` test snapshot) is 26 projects, 3124 passed, 4 opt-in skips, 0 failed; see [Verification status](verification.md) and the [progress evidence](../dev/evidence/plan-progress-2026-12-25-zh.md). An isolated Linux netns also has one live TUN normal-lifecycle record. These do not accept full G12/G13, real Linux/systemd install/upgrade, macOS, browser/HTTPS system-proxy behavior or Android devices.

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
| Android | Android toolchain / Release workflow (demo/self-signed artifacts) | VpnService host and a workflow APK artifact exist; no production engine factory, UI integration, device acceptance or usable phone VPN |

Help and docs call the tool `tsubasa-sharp`, but a source build is named `TsubasaSharp.Cli` and is **not installed on PATH**. Invoke it with `dotnet run --project src/TsubasaSharp.Cli -c Release -- ...` or the built DLL. Read the [CLI reference](cli.md) before running network, privileged, or rollout commands.

### Start a preview

```bash
dotnet src/TsubasaSharp.App.Avalonia/bin/Release/net11.0/TsubasaSharp.App.Avalonia.dll
dotnet run --project src/TsubasaSharp.Cli -c Release -- version --json
dotnet run --project src/TsubasaSharp.Cli -c Release -- doctor
```

The desktop preview defaults to Simplified Chinese/Light, has five pages, can import a share URI/file, and launches a local mixed SOCKS5/HTTP `socks5 --profile ... --control` child. It requires a discoverable CLI (set `TSUBASA_CLI_PATH` to the built CLI file if needed and restart). System-proxy capture is an explicit choice, not automatic; see [Client UI](client-ui.md). The local setup/serve example is in [Quick start](quick-start.md).

### Privileged TUN CLI (one live Linux run, not a general install experience)

`tun --profile PATH` is the committed foreground privileged CLI: it creates an IPv4 TUN interface and owns OS routes/DNS through `TunnelHost`. It needs administrator/root and platform prerequisites (Linux iproute2 + resolvectl or resolv.conf backend, `CAP_NET_ADMIN`, `/dev/net/tun`; Windows elevated networking configuration, an external `wintun.dll` and an existing adapter or `--create-adapter`). Linux has one 75-second normal-lifecycle run in an isolated netns, verifying route/DNS takeover, fake-IP+relay TCP, domain REJECT, proxy UDP echo and exit restoration; it is one run and not complete G12/G13. **Windows Wintun, macOS and Android have not been run live, and TUN is not wired into the desktop UI.** Do not use it as a turnkey VPN; read [TUN, DNS, and rules](tun-dns-rules.md) and the [CLI TUN section](cli.md) before considering it, only on a disposable authorized host.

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

- **macOS desktop/install scripts**: source-build Avalonia shell; all three desktop jobs succeeded in the Release workflow, which includes `.app` packaging and defines `packaging/macos/install.zsh`/`uninstall.zsh`; signing is ad-hoc with no Developer ID/notarization, the scripts were not run live this round, and there is no formal release or Mac device acceptance.
- **Android**: source has a VpnService host with consent/notification/TUN lifecycle and an engine seam, but no production engine factory is registered. By source it reports `Blocked`/`EngineUnavailable` and never `Running`; there is no UI integration or device acceptance. At `ae7c4c0` the Release workflow produced a signed Android release APK GitHub Actions artifact (with an ephemeral self-signed demo key because no persistent secrets were configured, not production trust), but it has no working production engine; there is no official store release. Do not treat it as a phone VPN.
- **iOS**: conditional v1.1 scope; nothing is implemented or installable.

## Updating a source preview and build failures

For a source checkout, obtain newer source and rebuild; the signed rollout commands do not update a source tree, and `TsubasaSharp.Update` does not install updates. Only the Linux packaged layout has scripted upgrade/rollback and uninstall; platform install scripts and an update entry point remain unrun/unwired.

If the build fails, compare the SDK with [global.json](../../global.json), read the first full error, and use the exact project path. Linux NativeAOT archive builds cannot run on a Windows host or without clang/zlib. If parallel work holds `bin`/`obj` locks, retry or use an independent output directory; do not kill other processes. See [Troubleshooting](troubleshooting.md).

---

[简体中文](../zh-CN/installation.md) · [English](installation.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [2026-12-25 progress evidence (Chinese)](../dev/evidence/plan-progress-2026-12-25-zh.md)
