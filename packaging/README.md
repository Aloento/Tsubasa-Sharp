# Tsubasa-Sharp release and packaging

This directory holds the installer scripts, service unit and static packaging
checks for the release assets built by `.github/workflows/release.yml`. The
workflow builds every deliverable on hosted runners, assembles one bundle and
publishes a single GitHub Release for the version tag.

## Workflows

`.github/workflows/ci.yml` runs on pushes to `main`, pull requests, manual
`workflow_dispatch` and a weekly schedule. Every event reaches the lightweight
`changes` job: for pushes and pull requests it computes affected components from
the solution/project graph and shared inputs using `scripts/ci/affected.py`;
manual and scheduled runs request full coverage. Event-level `paths` filters are
not used, so skipped jobs are reported as skipped and the aggregate `CI result`
job can be the required branch-protection check.

- `checks`: privacy scan, `scripts/ci/check-package.py`,
  `scripts/ci/check-release.py`, `scripts/release/selftest.py`, the change-detection
  self-test, workflow YAML parsing and shell/PowerShell syntax checks. Runs on
  every event.
- `docs`: `scripts/ci/check-docs.py`, only for documentation, packaging/data
  inputs and the documentation checker itself.
- `build-test`: Windows and Ubuntu matrix; restores, builds and tests
  `TsubasaSharp.Core.slnf` (every solution project except the Avalonia desktop
  head) in Release with `TSUBASA_AEAD_REQUIRE_NATIVE=1`. Runs when core code,
  shared inputs or gVisor helper inputs affect it, so server-only changes never
  compile the desktop app.
- `desktop-sanity`: builds the Avalonia desktop head for the default TFM when
  desktop or shared inputs change.
- `android-sanity`, `ios-sanity`: validate the Android manifest and the iOS
  project switches/plist without building mobile apps; each runs only for its
  platform inputs or shared inputs.
- `gvisor`: vets and builds `native/gvisor-helper` for the six helper RIDs,
  verifies the outputs and smoke-tests the Linux x64 helper when the Go module,
  helper binaries or build script change.

Changes are mapped through project references in `TsubasaSharp.slnx`: shared
projects and common app files select all dependents, Android-only or iOS-only
paths select only that mobile target, and unknown or global build inputs fall
back to full coverage. The final `CI result` job succeeds only when every job
succeeded or was skipped as unaffected; require it in branch protection.

`.github/workflows/release.yml` runs on a `v*` tag push or `workflow_dispatch`
(optional `version` and `draft` inputs). `permissions.contents: write` allows the
final job to create the GitHub Release with the preinstalled `gh` CLI.

| Job | Runner | Output artifact |
| --- | --- | --- |
| `meta` | ubuntu-latest | version, channel, commit, timestamp outputs |
| `gvisor` | ubuntu-latest | `gvisor-helper-<rid>` Go helper binaries for the six helper RIDs |
| `cli` | windows-latest, windows-11-arm, ubuntu-latest, ubuntu-24.04-arm, macos-latest | `release-cli-<rid>` NativeAOT server archive for each of the five RIDs |
| `desktop` | same five runners | `release-desktop-<rid>` self-contained Avalonia client archive |
| `android` | ubuntu-latest | `release-android` universal APK, certificate and signing evidence |
| `ios` | xcode-27 (Xcode 27.3) | `release-ios` ad-hoc signed IPA |
| `assemble` | ubuntu-latest | signed manifests/feed, checksums, notes and the GitHub Release |

`gvisor` provides the per-RID helper that the `cli` and `desktop` jobs download
into `native/<rid>` before publishing. The runtime publish output carries the
helper into each CLI archive; the Windows, Linux, and macOS desktop bundles
include that CLI archive under `cli/` and also ship the matching helper next to
the desktop executable (under `app/` on Windows). All inter-job handoff artifacts
are kept for three days.

The assemble job downloads all `release-*` artifacts, calls
`scripts/release/build_release.py`, independently verifies checksums, the update
feed and the Rollout manifest, then creates the release if it does not exist and
uploads every asset with `gh release upload --clobber`. Release assets are
published only on the GitHub Release; the assemble job does not upload a bundle
to Actions artifacts. Re-running the workflow
for the same version is therefore idempotent. A manual run creates the tag if it
is missing; a manual run without a version uses `0.0.0-dev.<run_number>`.

## Server archives (NativeAOT, self-contained)

For version `<V>` the release attaches:

- `tsubasa-sharp-<V>-win-x64.zip` and `tsubasa-sharp-<V>-win-arm64.zip`:
  `tsubasa-sharp.exe`, `gvisor-helper.exe`, `install-server.ps1`,
  `uninstall-server.ps1`, `README.txt`, `VERSION`, `BUILD-INFO.txt`, `SHA256SUMS`.
- `tsubasa-sharp-<V>-linux-x64.tar.gz` and `tsubasa-sharp-<V>-linux-arm64.tar.gz`:
  flat payload `tsubasa-sharp`, `gvisor-helper`, `install.sh`, `uninstall.sh`,
  `INSTALL.txt`, `tsubasa-sharp.service`, `VERSION`, `BUILD-INFO.txt`, `SHA256SUMS`.
- `tsubasa-sharp-<V>-osx-arm64.tar.gz`: `tsubasa-sharp`, `gvisor-helper`, `VERSION`,
  `BUILD-INFO.txt`, `SHA256SUMS`.

Each archive is built with `dotnet publish -p:PublishAot=true
-p:SelfContained=true` and packaged by `scripts/release/package_cli.py`, which
renames the executable, adds metadata and checksums, and smoke-tests the native
binary (`--help`, `--version --json`) on the build runner.

## Desktop client archives (self-contained CoreCLR)

- `tsubasa-sharp-client-<V>-linux-x64.tar.gz`,
  `tsubasa-sharp-client-<V>-linux-arm64.tar.gz`: publish output at the root
  (including `gvisor-helper`) plus `cli/` (matching CLI archive with its helper),
  `install.sh`, `uninstall.sh`, `README.txt` (from `packaging/linux/CLIENT-README.txt`),
  `VERSION`, `BUILD-INFO.txt`, `SHA256SUMS`.
- `tsubasa-sharp-client-<V>-win-x64.zip`, `tsubasa-sharp-client-<V>-win-arm64.zip`:
  `app/` (including `gvisor-helper.exe`), `cli/` (including `gvisor-helper.exe`),
  `install.ps1`, `uninstall.ps1`, `README.txt`, `VERSION`, `BUILD-INFO.txt`,
  `SHA256SUMS`.
- `tsubasa-sharp-client-<V>-osx-arm64.tar.gz`: `TsubasaSharp.app/` (ad-hoc signed,
  including `gvisor-helper`), `cli/` (including `gvisor-helper`), `install.zsh`,
  `uninstall.zsh`, `README.txt`, `VERSION`, `BUILD-INFO.txt`, `SHA256SUMS`.

The desktop job publishes with `--self-contained true -p:PublishReadyToRun=true`
and packages with `scripts/release/package_desktop.py`. `BUILD-INFO.txt` records
`runtime=CoreCLR self-contained`; framework-dependent output is rejected.

## Android and iOS

- `tsubasa-sharp-android-<V>-universal.apk` (plus `.sha256`,
  `tsubasa-sharp-android-<V>-universal.cert.pem` / `.cert.der`,
  `apksigner-verify.txt`, `android-signing.json`, `signing-info.txt`).
  The APK is a universal arm64-v8a + x86_64 build. When the optional
  `ANDROID_KEYSTORE_*` secrets are supplied it is signed with that keystore;
  otherwise the workflow generates an ephemeral demo keystore, records
  `Android signing mode: ephemeral-demo` and discards the keystore after the job.
  The VpnService data-plane engine is IPv4 fail-closed and is not validated on
  physical hardware in this repository. It is not distributed through a store.
- `tsubasa-sharp-ios-<V>-selfsigned.ipa` (plus `.sha256`): a device build of
  `net11.0-ios` (`ios-arm64`) with `Payload/TsubasaSharp.App.app/` including the
  packet-tunnel app extension under `PlugIns/`. It is ad-hoc signed
  (`codesign --force --deep --sign -`, with `EnableCodeSigning=false`) on the
  `xcode-27`/Xcode 27.3 runner, with no Apple Developer account, certificate or
  provisioning profile. Ad-hoc signing cannot activate Network Extensions on a
  stock device. Tunnel use requires re-signing both the app and
  `PlugIns/*.appex` with a paid Apple Developer team, App IDs
  `io.github.aloento.tsubasharp` and `.PacketTunnel` carrying Network Extensions
  and App Groups, provisioning profiles, and matching entitlements. Free teams
  cannot use Network Extensions. Without that signing the IPA supports only
  profile management and inspection and is for manual sideload/re-sign, not the
  App Store. The extension has not been runtime-validated on a device or by a
  full Xcode publish; the static/tests coverage is not device execution.

## Verification and metadata files

- `install-server-en.ps1`, `install-server-zh-CN.ps1`, `install-server-en.sh`,
  `install-server-zh-CN.sh`: one-click server installers (see below).
- `SHA256SUMS`: SHA-256 of every other release asset.
- `RELEASE-NOTES.md`: generated notes for this version.
- `README.txt` and `SIGNING.txt`: bundle guide and exact signing scope.
- `release-manifest.json`: unsigned bundle summary (11 platform artifacts).
- `update-feed.json` and `rollout-manifest-linux-x64.json`: ECDSA-signed update
  feed (five server + five desktop + Android; iOS is not part of the update feed)
  and Linux x64 Rollout manifest.
- `release-signing-public.pem` (+ `.sha256`): verification key for signed files.
- `release-tools-<V>.zip`: offline verifier modules from `scripts/release/`.

## Signing

- Release signing uses `RELEASE_SIGNING_KEY_PEM` and `RELEASE_SIGNING_KEY_ID`
  when configured; otherwise the assemble job generates an ephemeral demo key
  and marks the bundle `Release signing mode: ephemeral-demo`. The private key is
  never written to the bundle.
- The Windows desktop executables are not Authenticode-signed. The macOS app is
  ad-hoc signed and not notarized. Both may trigger SmartScreen or Gatekeeper.
- No private keys or passwords are stored in this repository.

## One-click server installers

`install-server-en.ps1` and `install-server-zh-CN.ps1` (Windows, PowerShell 5.1+):
download the latest (or `-Version`) release archive from
`https://github.com/Aloento/Tsubasa-Sharp/releases`, verify it against the
release `SHA256SUMS`, extract it and run its bundled `install-server.ps1`. An
offline archive can be supplied with `-ArchivePath`; `-Rid`, `-InstallDir`,
`-Port`, `-Listen`, `-HostName`, `-NoService`, `-NoStart` and `-SkipVerify` are
available. By default the server is installed under
`%ProgramData%\Tsubasa-Sharp\server` with a `current` directory, a generated
`server.json` (if missing) and the auto-start Windows service
`TsubasaSharpServer` (display name `Tsubasa-Sharp Server`) running as
LocalSystem. The install requires an elevated Administrator prompt. Pass
`-NoService` (or the compatibility alias `-NoTask`) to install per user under
`%LOCALAPPDATA%\Programs\Tsubasa-Sharp\server` without registering a service.
Legacy per-user Scheduled Tasks are retired during migration.

`install-server-en.sh` and `install-server-zh-CN.sh` (Linux, run with `sudo bash`):
download the matching archive from GitHub Releases (or use `--archive` next to
`SHA256SUMS`), verify the checksum, run the bundled `install.sh`, create
`/etc/tsubasa-sharp/server.json` if missing, bootstrap the release and enable the
hardened `tsubasa-sharp.service` systemd unit. Options include `--version`, `--rid`,
`--port`, `--listen`, `--host`, `--no-service` and `--skip-verify`.

Per-platform details: `packaging/linux/INSTALL.txt` (Linux server archive),
`packaging/windows/README.txt` (Windows desktop + CLI bundle),
`packaging/windows/server/README.txt` (Windows server archive),
`packaging/linux/CLIENT-README.txt` (Linux desktop archive) and
`packaging/macos/README.txt` (macOS desktop + CLI bundle).

## Local checks

```
python scripts/ci/check-package.py
python scripts/ci/check-release.py
python scripts/release/selftest.py
```

`check-release.py` requires PyYAML to parse the workflows. The selftest covers
archive round-trips, asset naming, IPA layout, Android signing parsing, the
assembled bundle with all installer scripts, checksum verification and release
schema validation. The workflows run on GitHub-hosted runners; no workflow can be
executed locally.
