# Tsubasa-Sharp release and packaging

This directory holds installer scripts, service units and static checks for the release assets built by `.github/workflows/release.yml`. The workflow builds every deliverable on hosted runners, assembles one bundle and publishes a single GitHub Release for the version tag.

## Workflows

`.github/workflows/ci.yml` runs on pushes to `main`, pull requests, manual `workflow_dispatch` and a weekly schedule. Every event reaches a lightweight `changes` job: pushes and pull requests compute affected components from the solution/project graph and shared inputs with `scripts/ci/affected.py`; manual and scheduled runs request full coverage. Event-level path filters are not used, so skipped jobs are reported as skipped and the aggregate `CI result` job can be the required branch-protection check.

- `checks`: privacy scan, `scripts/ci/check-package.py`, `scripts/ci/check-release.py`, `scripts/release/selftest.py`, the change-detection self-test, workflow YAML parsing and shell/PowerShell syntax checks. Runs on every event.
- `docs`: `scripts/ci/check-docs.py`, for documentation, packaging/data inputs and the documentation checker itself.
- `build-test`: Windows and Ubuntu matrix; restores, builds and tests `TsubasaSharp.Core.slnf` in Release with `TSUBASA_AEAD_REQUIRE_NATIVE=1` on x64. Runs when core code, shared inputs or gVisor helper inputs affect it, so server-only changes do not compile the desktop app.
- `desktop-sanity`: builds the Avalonia desktop head for the default TFM when desktop or shared inputs change.
- `android-sanity`, `ios-sanity`: validate Android metadata/manifest and iOS project switches/plist without publishing mobile apps; each runs only for its platform or shared inputs.
- `gvisor`: vets and builds `native/gvisor-helper` for the six helper RIDs, verifies outputs and smoke-tests Linux x64 helper when the Go module, helper binaries or build script change.

Changes are mapped through project references in `TsubasaSharp.slnx`: shared projects and common app files select dependents, Android-only or iOS-only paths select that target, and unknown/global build inputs fall back to full coverage. The final `CI result` job succeeds only when every dependency succeeded or was skipped as unaffected; require it in branch protection.

`.github/workflows/release.yml` runs on a `v*` tag push or `workflow_dispatch` with optional version and draft inputs. `permissions.contents: write` lets the final job create the GitHub Release with the preinstalled `gh` CLI. A manual run without a version uses `0.0.0-dev.<run_number>`. Prerelease tags select the beta channel; otherwise stable.

| Job | Runner | Output |
| --- | --- | --- |
| `meta` | ubuntu-latest | version, channel, commit, timestamp outputs |
| `gvisor` | ubuntu-latest | `gvisor-helper-<rid>` binaries for win-x64, win-arm64, linux-x64, linux-arm64, osx-x64, osx-arm64 |
| `cli` | windows-latest, windows-11-arm, ubuntu-latest, ubuntu-24.04-arm, macos-latest | `release-cli-<rid>` NativeAOT server archive for five RIDs |
| `desktop` | the same five runners | `release-desktop-<rid>` self-contained Avalonia client archive |
| `android` | ubuntu-latest | `release-android` universal APK, certificate and signing evidence |
| `ios` | xcode-27 | `release-ios` ad-hoc IPA and, when configured, `release-ios-applesigned` IPA with metadata |
| `assemble` | ubuntu-latest | signed manifests/feed, checksums, notes and the GitHub Release |

The `cli` and `desktop` RID matrices are `win-x64`, `win-arm64`, `linux-x64`, `linux-arm64` and `osx-arm64`. `gvisor` supplies the matching helper that those jobs download into `native/<rid>` before publishing; the extra `osx-x64` helper is built but has no matching CLI/desktop RID matrix row. Windows, Linux and macOS desktop bundles contain that CLI under `cli/` and also ship the matching helper next to the desktop executable. All inter-job handoff artifacts are kept for three days.

`assemble` downloads all `release-*` artifacts, runs `scripts/release/build_release.py`, independently verifies `SHA256SUMS`, the update feed and the Rollout manifest, creates the release if needed and uploads every asset with `gh release upload --clobber`. Release assets live only on the GitHub Release, not as long-lived Actions artifacts. A manual run creates a missing tag. For a new release, the workflow passes `--draft` when the draft input is true and `--prerelease` for a non-stable channel. For an existing release, it updates notes and assets while preserving existing draft/prerelease state unless explicitly setting it: it adds `--draft=true` only when the draft input is true and `--prerelease=true` only for a non-stable channel, never `--draft=false` or `--prerelease=false`. A rerun does not publish an existing draft or promote a prerelease to stable merely because the draft input is empty. Release identity validation accepts the checked-out commit when the local tag resolves to it, even if `gh` reports `targetCommitish` as a branch name.

## Server archives (NativeAOT, self-contained)

For version `<V>` the release attaches server archives plus one bundle-level `SHA256SUMS` and metadata. Per-archive `SHA256SUMS` is also included.

- `tsubasa-sharp-<V>-win-x64.zip` / `...-win-arm64.zip`: `tsubasa-sharp.exe`, `gvisor-helper.exe` (for local TUN clients), `wintun.dll`, `wintun/LICENSE.txt`, `wintun/PROVENANCE.txt`, `install-server.ps1`, `uninstall-server.ps1`, `README.txt`, `VERSION`, `BUILD-INFO.txt`, `SHA256SUMS`. The win-x64 archive additionally contains `WinDivert.dll`, `WinDivert64.sys`, `LICENSE.WinDivert` and `NOTICE.WinDivert` next to the executable. WinDivert is not present on win-arm64.
- `tsubasa-sharp-<V>-linux-x64.tar.gz` / `...-linux-arm64.tar.gz`: flat payload `tsubasa-sharp`, `gvisor-helper`, `install.sh`, `uninstall.sh`, `INSTALL.txt`, `tsubasa-sharp.service`, `VERSION`, `BUILD-INFO.txt`, `SHA256SUMS`.
- `tsubasa-sharp-<V>-osx-arm64.tar.gz`: `tsubasa-sharp`, `gvisor-helper`, `VERSION`, `BUILD-INFO.txt`, `SHA256SUMS`.

Each archive is built with `dotnet publish -p:PublishAot=true -p:SelfContained=true` and packaged by `scripts/release/package_cli.py`, which renames the executable, verifies/attaches Wintun and WinDivert requirements, adds metadata/checksums and smoke-tests the native binary on the build runner. The CLI is dual-use: a server archive also contains the client commands. Its bundled helper is needed only by local TUN clients; Wintun enables Windows TUN when invoked by the client, but merely carrying the DLL does not install a service or driver. The Linux `install.sh` requires and checksum-verifies `gvisor-helper`, installs it with mode `0755` beside `tsubasa-sharp` under the versioned release directory and removes the installer-owned helper on uninstall. `--skip-verify` also skips helper verification for local development builds.

## Desktop client archives (self-contained CoreCLR)

- `tsubasa-sharp-client-<V>-linux-x64.tar.gz` / `...-linux-arm64.tar.gz`: publish output at the root (including `gvisor-helper`), `cli/` (matching CLI with its helper), `install.sh`, `uninstall.sh`, `README.txt` (from `packaging/linux/CLIENT-README.txt`), `VERSION`, `BUILD-INFO.txt`, `SHA256SUMS`.
- `tsubasa-sharp-client-<V>-win-x64.zip` / `...-win-arm64.zip`: `app/` and `cli/`, each including `gvisor-helper.exe`, `wintun.dll` and `wintun/LICENSE.txt`/`PROVENANCE.txt`; win-x64 also includes `WinDivert.dll`, `WinDivert64.sys`, `LICENSE.WinDivert` and `NOTICE.WinDivert` in both `app/` and `cli/`. Top-level `install.ps1`, `uninstall.ps1`, `README.txt`, `VERSION`, `BUILD-INFO.txt`, `SHA256SUMS`.
- `tsubasa-sharp-client-<V>-osx-arm64.tar.gz`: `TsubasaSharp.app/` (ad-hoc signed, including `gvisor-helper`), `cli/` (including `gvisor-helper`), `install.zsh`, `uninstall.zsh`, `README.txt`, `VERSION`, `BUILD-INFO.txt`, `SHA256SUMS`.

Desktop jobs publish with `--self-contained true -p:PublishReadyToRun=true` and package with `scripts/release/package_desktop.py`. `BUILD-INFO.txt` records `runtime=CoreCLR self-contained`; framework-dependent output is rejected. The packaged helper, Wintun and WinDivert files are required for the corresponding client features; affected platform capabilities are limited as documented in [Client](../docs/en/client.md) and [Protocol](../docs/en/protocol.md). The macOS installer defaults to prefix `~/.local`, with the user command `~/.local/bin/tsubasa-sharp` linked to `~/.local/share/tsubasa-sharp/tsubasa-sharp`. It verifies `SHA256SUMS` and installs the app bundle and CLI with their bundled `gvisor-helper` files; `--skip-verify` skips checksum verification. The installed app discovers the default CLI outside its bundle; with a custom `--prefix`, launch the app with `TSUBASA_CLI_PATH` pointing to the installed CLI executable. The Windows desktop uninstaller removes only known installer-owned paths (it refuses without an install marker unless `-Force` is passed); it preserves unrelated files even when a marker exists and removes an install directory only when empty.

## Android and iOS

- `tsubasa-sharp-android-<V>-universal.apk` (plus `.sha256`, `tsubasa-sharp-android-<V>-universal.cert.pem`/`.cert.der`, `apksigner-verify.txt`, `android-signing.json`, `signing-info.txt`). The APK is universal arm64-v8a + x86_64. With the optional `ANDROID_KEYSTORE_*` secrets it is signed with that keystore; otherwise the workflow generates an ephemeral demo keystore, records `Android signing mode: ephemeral-demo` and discards the keystore after the job. The VpnService uses the managed data-plane engine with dual-stack IPv4/IPv6 TUN defaults and forwards profile transport options; it is not distributed through a store and its VPN path is not validated on physical hardware here.
- `tsubasa-sharp-ios-<V>-selfsigned.ipa` (plus `.sha256`): device build of `net11.0-ios` (`ios-arm64`) with `Payload/TsubasaSharp.App.app/` containing the packet-tunnel app extension under `PlugIns/`. Without signing secrets it is ad-hoc signed (`codesign --force --deep --sign -`, `EnableCodeSigning=false`) on the `xcode-27` runner, with no Apple Developer account, certificate or provisioning profile. Ad-hoc signing cannot activate Network Extensions on a stock device. Tunnel use requires re-signing both the app and `PlugIns/*.appex` with a paid Apple Developer team, App IDs `io.github.aloento.tsubasharp` and `.PacketTunnel`, provisioning profiles and matching Network Extensions/App Groups entitlements. Free teams cannot use Network Extensions.
- Optional Apple-signed output: when the complete set of six repository secrets — `IOS_SIGNING_P12_BASE64`, `IOS_SIGNING_P12_PASSWORD`, `IOS_SIGNING_KEYCHAIN_PASSWORD`, `IOS_TEAM_ID`, `IOS_APP_PROVISIONING_PROFILE_BASE64`, `IOS_EXTENSION_PROVISIONING_PROFILE_BASE64` — is configured, the iOS job signs and verifies the outer app and extension and attaches `tsubasa-sharp-ios-<V>-applesigned.ipa` plus `.sha256` and `ios-signing.json`. A partial set fails the job; no identity is silently mixed. The release workflow consumes those secrets, never the documentation. The Apple-signed artifact is not part of the update feed and still needs normal distribution/signing for a device; its runtime is not device-validated by this repository.

Neither mobile app is distributed on an app store and neither has an in-app updater. The extension/static checks are coverage, not device runtime execution.

## Verification and metadata files

- `install.ps1`, `install.sh`, `install.zsh`: one-click desktop installers for Windows, Linux and macOS (see below).
- `install-server.zsh`: one-click macOS arm64 server CLI installer (per-user, no service).
- `install-server-en.ps1`, `install-server-zh-CN.ps1`, `install-server-en.sh`, `install-server-zh-CN.sh`: one-click server installers (see below).
- At release time the bundle has 48 assets: platform archives, the four desktop/server bootstrap entry scripts above, the four localized server wrappers, mobile artifacts, verifier tools and signed metadata.
- `SHA256SUMS`: SHA-256 of every other release asset.
- `RELEASE-NOTES.md`, `README.txt`, `SIGNING.txt`: notes, bundle guide and exact signing scope.
- `release-manifest.json`: unsigned bundle summary (11 platform artifacts in the default feed: five server, five desktop, one Android).
- `update-feed.json` and `rollout-manifest-linux-x64.json`: ECDSA-signed update feed and Linux x64 Rollout manifest. iOS artifacts are not included in the update feed.
- `release-signing-public.pem` (+ `.sha256`): verification key for signed files, including optional Apple-signed iOS evidence.
- `release-tools-<V>.zip`: offline verifier modules from `scripts/release/`.

## Signing

Release signing uses `RELEASE_SIGNING_KEY_PEM` and `RELEASE_SIGNING_KEY_ID` when configured; otherwise the assemble job generates an ephemeral demo key and marks the bundle `Release signing mode: ephemeral-demo`. The private key never enters the bundle. Windows desktop executables are not Authenticode-signed. The macOS app is ad-hoc signed and not notarized. Both may trigger SmartScreen or Gatekeeper. No private keys or passwords are stored in this repository.

The update library's default trust anchor pins only `tsubasa-demo-2026`; desktop Settings uses that built-in anchor and accepts no custom key. A feed produced with an ephemeral demo key does not verify against that anchor. CLI update commands can pin a matching ECDSA P-256 public-key PEM and key ID via paired options/environment variables. Never derive trust from a feed-supplied key or key ID. The byte-level format and verification order are in [UPDATE-CONTRACT.md](UPDATE-CONTRACT.md).

## One-click installers

The release root carries copy-paste bootstrap scripts. Each resolves the latest non-prerelease release through GitHub's `releases/latest` redirect (or uses `TSUBASA_VERSION` without a leading `v`), downloads the matching platform archive and release `SHA256SUMS`, verifies SHA-256, and then runs the installer bundled in the verified archive. A bootstrap can also be run against a downloaded archive.

| Target | Command | Result |
| --- | --- | --- |
| Windows desktop | `irm https://github.com/Aloento/Tsubasa-Sharp/releases/latest/download/install.ps1 \| iex` | Per-user desktop app, CLI and helper; no administrator rights. |
| Linux desktop | `curl -fsSL https://github.com/Aloento/Tsubasa-Sharp/releases/latest/download/install.sh \| bash` | Per-user desktop app, CLI and helper. |
| macOS desktop | `curl -fsSL https://github.com/Aloento/Tsubasa-Sharp/releases/latest/download/install.zsh \| zsh` | Per-user app bundle, CLI and helper. |
| Windows server | `irm https://github.com/Aloento/Tsubasa-Sharp/releases/latest/download/install-server-en.ps1 \| iex` | Service install from an already-elevated PowerShell prompt. |
| Linux server | `curl -fsSL https://github.com/Aloento/Tsubasa-Sharp/releases/latest/download/install-server-en.sh \| sudo bash` | Seeds the versioned payload, creates config if missing, enables and starts the hardened systemd unit through rollout bootstrap. |
| macOS server CLI | `curl -fsSL https://github.com/Aloento/Tsubasa-Sharp/releases/latest/download/install-server.zsh \| zsh` | Apple-silicon CLI and starter config under the user's directories; prints the foreground `serve` command. No launchd daemon and no `sudo`. |

To pin a version, set `TSUBASA_VERSION` in the shell that runs the script. For Linux/macOS calls that is `export TSUBASA_VERSION=0.4.0` before the one-liner; the Linux server form must pass it through `sudo`, for example `curl -fsSL .../install-server-en.sh | sudo TSUBASA_VERSION=0.4.0 bash`. In PowerShell set `$env:TSUBASA_VERSION = '0.4.0'` before `irm ... | iex`. When a bootstrap is run as a file, `--version`/`-Version` are also accepted. Do not include a leading `v`.

The Windows zh-CN server wrapper files carry a UTF-8 BOM. Run them as downloaded files; for a bare `irm ... | iex` invocation use `install-server-en.ps1`. The bootstrappers verify the archive against release `SHA256SUMS` before invoking the bundled verified installer; that installer performs the per-file checks again. `install.ps1`, `install-server-zh-CN.ps1` and `install-server-en.ps1` require PowerShell 5.1+; the shell wrappers require bash or zsh as named.

Validation limits: `zsh` is not installed on every local CI runner, so the zsh scripts are skipped by syntax checking when it is absent. The one-click Linux and macOS install paths are not executed on those operating systems in this repository; CI exercises bootstrap logic through local fixture servers and syntax checks. Manual archive installers remain available for inspection and offline use (see per-platform files below).

## One-click server installers

`install-server-en.ps1` and `install-server-zh-CN.ps1` (Windows, PowerShell 5.1+): download the latest (or `-Version`) release archive from `https://github.com/Aloento/Tsubasa-Sharp/releases`, verify it against release `SHA256SUMS`, extract it and run its bundled `install-server.ps1`. An offline archive can be supplied with `-ArchivePath`; `-Rid`, `-InstallDir`, `-Port`, `-Listen`, `-HostName`, `-NoService`, `-NoStart` and `-SkipVerify` are available. By default the server installs under `%ProgramData%\Tsubasa-Sharp\server` with a `current` directory, generated `server.json` (if missing) and auto-start Windows service `TsubasaSharpServer` (display `Tsubasa-Sharp Server`) running as LocalSystem. The service install requires an elevated prompt. Pass `-NoService` or compatibility alias `-NoTask` to stage per-user files under `%LOCALAPPDATA%\Programs\Tsubasa-Sharp\server` without registering a service. Scheduled tasks from earlier installers are retired during migration.

`install-server-en.sh` and `install-server-zh-CN.sh` (Linux, run with `sudo bash`): download the matching archive from GitHub Releases (or use `--archive` next to `SHA256SUMS`), verify the checksum, run the bundled `install.sh`, create `/etc/tsubasa-sharp/server.json` if missing, bootstrap the release and enable the hardened `tsubasa-sharp.service` systemd unit. Options include `--version`, `--rid`, `--port`, `--listen`, `--host`, `--no-service` and `--skip-verify`. After installation, use the signed rollout workflow rather than rerunning the bootstrap installer.

Per-platform details: [Linux INSTALL.txt](linux/INSTALL.txt), [Windows server README](windows/server/README.txt), [Windows desktop + CLI bundle](windows/README.txt), [Linux desktop bundle](linux/CLIENT-README.txt) and [macOS desktop + CLI bundle](macos/README.txt). The unit includes CAP_NET_BIND_SERVICE, CAP_NET_RAW and CAP_NET_ADMIN for low ports and fake-TCP plus AF_NETLINK for its kernel rule interface. Installers do not modify host firewall rules.

## Local checks

```sh
python scripts/ci/check-package.py
python scripts/ci/check-release.py
python scripts/release/selftest.py --require-complete
```

`check-release.py` requires PyYAML to parse workflows. `check-package.py` validates the Linux package text/scripts, unit hardening and installer references without executing systemd. The selftest covers archive round-trips, asset naming, IPA layout/signing metadata, Android signing parsing, assembled bundle installers, checksum verification and release schemas using temporary test keys. Workflows run on GitHub-hosted runners; none is executed locally by these checks.