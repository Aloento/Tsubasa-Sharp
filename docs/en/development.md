# Development

**English** | [简体中文](../zh-CN/development.md) · [Project README](../../README.md)

This page is for contributors, packagers, and release maintainers. Tsubasa-Sharp targets C# 15 and .NET 11. The checked-in `global.json` pins SDK 11.0.101 with `latestFeature` roll-forward; compiler, nullable, warnings-as-errors, and deterministic-build settings are in `Directory.Build.props`.

## Repository map

| Area | Projects and paths |
| --- | --- |
| Shipping front ends | `src/TsubasaSharp.Cli` (NativeAOT CLI), `src/TsubasaSharp.App.Avalonia` (desktop and mobile UI, platform services, `Platforms/iOS/Extension`), `src/TsubasaSharp.Presentation` |
| Client core, profiles, sharing | `src/TsubasaSharp.Client.Core`, `src/TsubasaSharp.Share`, `src/TsubasaSharp.Qr`, `src/TsubasaSharp.Config` |
| Protocol and transport libraries | `src/TsubasaSharp.Protocol`, `src/TsubasaSharp.Crypto`, `src/TsubasaSharp.Streams`, `src/TsubasaSharp.Obfs`, `src/TsubasaSharp.Carrier`, `src/TsubasaSharp.FakeTcp`, `src/TsubasaSharp.Socks5` |
| Relay, proxy, TUN, DNS, routing | `src/TsubasaSharp.Client.Net`, `src/TsubasaSharp.Client.Relay`, `src/TsubasaSharp.Tun`, `src/TsubasaSharp.Tun.Runtime`, `src/TsubasaSharp.TunnelHost`, `src/TsubasaSharp.TcpStack`, `src/TsubasaSharp.Dns`, `src/TsubasaSharp.Routing`, `src/TsubasaSharp.Rules`, `src/TsubasaSharp.SystemProxy` |
| Operations | `src/TsubasaSharp.Rollout`, `src/TsubasaSharp.Update` |
| Native helper | `native/gvisor-helper` (Go module) and checked-in `native/<rid>/gvisor-helper[.exe]` binaries; licenses under `native/gvisor-helper/licenses` |
| Research and test libraries | `src/TsubasaSharp.UpstreamStreams`, `src/TsubasaSharp.Look`, `src/TsubasaSharp.Benchmarks`, `TsubasaSharp.NetemBench`, `TsubasaSharp.UdpIoBench` |
| Tests and policy | `tests/` mirrors the source projects with xUnit suites; `scripts/ci/` holds repository checks; `scripts/release/` holds packaging/rollout tooling; `scripts/native/build-gvisor-helper.sh` builds the helper |
| Data and UI assets | `data/rule-data/` (manifest, hashes, licenses, provenance), `assets/` (screenshots, diagram, branding), `docs/en/` and `docs/zh-CN/` |

`TsubasaSharp.Core.slnf` is the core solution filter used by CI; `TsubasaSharp.slnx` includes the wider project set. Fake-TCP is a shipping relay carrier on Linux and `Carrier` is wired into carrier selection; `Look` and `UpstreamStreams` remain unwired research/test libraries. See [Protocol](protocol.md).

## Prerequisites

- **.NET SDK 11.0.101 or compatible later feature band.** Verify with `dotnet --version`. Desktop builds also need the native prerequisites of the platform GUI stack.
- **NativeAOT toolchain.** A C toolchain and zlib development headers on Linux (`clang`, `zlib1g-dev` on Ubuntu), or MSVC build tools on Windows. Publish on the target OS and architecture.
- **Go 1.27.5** to rebuild the gVisor helper. The module pins `gvisor.dev/gvisor v0.0.0-20261010064756-cd110d9dec04`; `scripts/native/build-gvisor-helper.sh` builds with `CGO_ENABLED=0`, `-trimpath`, and stripped symbols. Checked-in helper binaries cover win-x64, win-arm64, linux-x64, linux-arm64, osx-x64, and osx-arm64. The script rebuilds them in place; do not commit local rebuilds unless you intend a helper update.
- **Python 3.12+** for repository checks, packaging, and release self-tests.
- **Optional mobile toolchains.** Android needs the .NET Android workload, Android SDK, and a compatible JDK. iOS needs macOS, Xcode, the iOS workload, and the extension/app entitlements; release CI selects Xcode 27.3 on an `xcode-27` runner. Normal desktop builds and core tests do not require mobile workloads.

## Build and run

```sh
git clone https://github.com/Aloento/Tsubasa-Sharp.git
cd Tsubasa-Sharp
dotnet restore TsubasaSharp.slnx
dotnet build TsubasaSharp.slnx -c Release

# CLI from source
dotnet run --project src/TsubasaSharp.Cli -c Release -- --help

# Desktop GUI from source
dotnet run --project src/TsubasaSharp.App.Avalonia -c Release
```

Warnings are errors. Build output belongs under `bin`/`obj` or `artifacts` and is not committed. A self-contained NativeAOT CLI for the current host:

```sh
dotnet publish src/TsubasaSharp.Cli/TsubasaSharp.Cli.csproj \
  -c Release -r linux-x64 -p:PublishAot=true -p:SelfContained=true \
  -o artifacts/cli-linux-x64
```

Use a RID that matches the host (`win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-arm64`). The release scripts normalize executable names, add the gVisor helper and platform files, and archive the result. The desktop app is published self-contained CoreCLR ReadyToRun per RID and wrapped by the platform packaging scripts. A plain publish without `PublishAot` is useful for debugging.

## Tests and checks

```sh
dotnet build TsubasaSharp.slnx -c Release
dotnet test TsubasaSharp.slnx -c Release --no-build --no-restore

# One project and filter
dotnet test tests/TsubasaSharp.Protocol.Tests/TsubasaSharp.Protocol.Tests.csproj \
  -c Release --filter FullyQualifiedName~OuterFec
```

The suite includes deterministic known-answer tests for Argon2id, X25519, HKDF, AES-GCM, FEC, obfuscation, streams, FakeTcp, and ML-KEM; parser/validator tests; loopback protocol, stream, SOCKS, DNS, TUN data-plane, relay, rollout, update, and presentation tests; and platform-specific tests for Windows, Linux, and macOS behaviors. Some tests use loopback servers, raw sockets, Windows registry/system proxy, a TUN device, Wintun, Linux network namespaces, or `tc/netem`; they are conditional, require privileges, or run in separate harnesses and may be skipped on an ordinary host. Read the guard before treating a skip as a failure or pass. The iOS test project (`tests/TsubasaSharp.App.iOS.Tests`, 83 tests) and `scripts/ci/validate_ios_tunnel.py` (149 static checks) cover extension metadata/adoption; these are not device execution tests.

Linux x64 and Windows x64 CI set `TSUBASA_AEAD_REQUIRE_NATIVE=1`, requiring the checked-in AWS-LC backend and failing if it cannot load. Other CPUs/RIDs and ordinary local runs may fall back to the built-in .NET AES-GCM implementation; `TSUBASA_AEAD_BACKEND=bcl` forces the managed backend. FEC has managed SIMD/scalar fallbacks when hardware features are missing.

Repository checks that mirror CI:

```sh
python scripts/ci/check-docs.py
python scripts/ci/check-privacy.py
python scripts/ci/check-package.py
python scripts/ci/check-release.py
python scripts/release/selftest.py --require-complete
python3 scripts/ci/validate_ios_tunnel.py
```

Platform-specific release tests print `SKIP` when required host tooling is unavailable; `--require-complete` turns any skip into a failure. The Windows build job runs the self-test without that flag because two POSIX-only installer cases are expected to skip. The documentation check validates both language trees, required H1 titles, language links, relative links and anchors, required images, and the README closing line. Keep both languages in sync when changing headings or navigation.

## Continuous integration

`ci.yml` runs on pushes, pull requests, manual dispatch, and a weekly schedule with read-only repository permissions and per-ref concurrency cancellation. A lightweight `changes` job computes affected components from the project reference graph and shared inputs via `scripts/ci/affected.py`: push and pull-request runs diff the relevant commit range, while manual and scheduled runs request full coverage. Event-level path filters are not used, so required checks still report results.

Consumers of the change outputs: `build-test` runs core restore/build/test on Windows and Ubuntu only for affected core/shared inputs; `desktop-sanity` builds the Avalonia desktop head; `android-sanity` validates Android project metadata; `ios-sanity` validates iOS metadata and the packet-tunnel extension/entitlements; `gvisor` vets and builds the helper for its six RIDs; `docs` runs the documentation link/title check when docs are affected. `checks` always runs the privacy scan, packaging/release static checks, release and affected-graph self-tests, workflow YAML parsing, and shell/PowerShell syntax checks. Failures are independent per OS (`fail-fast: false`). The aggregate job `CI result` succeeds only when every dependency succeeded or was skipped as unaffected; require it in branch protection. Privileged TUN/FakeTcp harnesses, benchmarks, mobile builds, archives, and signed releases stay out of the normal CI job.

## Release process

`.github/workflows/release.yml` runs on pushed `v*` tags or `workflow_dispatch` with `version` and `draft` inputs. Jobs prepare metadata, build the gVisor helper for six RIDs, build NativeAOT server CLI archives and self-contained CoreCLR ReadyToRun desktop archives for five RIDs (win-x64, win-arm64, linux-x64, linux-arm64, osx-arm64), build the Android universal APK, build the iOS self-signed IPA on the `xcode-27` runner (Xcode 27.3), and assemble the release. Workflow handoff artifacts have 3-day retention; there are no long-lived Actions artifacts. Published releases host their own assets, notes, and manifests.

Release asset families:

- Server CLI: `tsubasa-sharp-<ver>-<rid>.zip` on Windows and `.tar.gz` on Unix. Windows archives contain the executable and scheduled-task installer helpers; Linux archives contain the executable, systemd unit, install/uninstall helpers, and bundled gVisor helper. macOS has a CLI-only archive, with no launchd service or server installer.
- Desktop: `tsubasa-sharp-client-<ver>-<rid>.zip` / `.tar.gz` with the self-contained app, bundled CLI under `cli/`, matching gVisor helper, and platform install scripts. Windows and Linux are supported for capture; macOS is the desktop app without a TUN host.
- Android: `tsubasa-sharp-android-<ver>-universal.apk`. The build uses optional `ANDROID_KEYSTORE_*` secrets for a release keystore; otherwise it signs with an ephemeral demo keystore. An APK signed by a different key cannot update an installed build.
- iOS: `tsubasa-sharp-ios-<ver>-selfsigned.ipa`. The IPA is **ad-hoc signed** with `EnableCodeSigning=false` and `codesign --force --deep --sign -`; no Apple Developer account or provisioning profile is used. Ad-hoc signing cannot activate Network Extensions on a stock device. Tunnel use requires re-signing both the app and `PlugIns/*.appex` with a paid Apple Developer team, App IDs `io.github.aloento.tsubasharp` and `.PacketTunnel`, Network Extensions and App Groups capabilities, and matching provisioning profiles/entitlements. Free teams cannot use Network Extensions. Without that signing the IPA supports profile management and inspection only; it is for manual sideload/re-sign, not the App Store. The extension is not runtime-validated on a device or by a full Xcode publish yet.
- Installers and wrappers: `install-server-en.ps1`, `install-server-zh-CN.ps1`, `install-server-en.sh`, `install-server-zh-CN.sh`. Windows server wrappers register a per-user Scheduled Task at logon (not a Windows SCM service); Linux installs a systemd unit. They configure and start the service; they do not configure firewalls.
- Verification and metadata: `SHA256SUMS`, `RELEASE-NOTES.md`, `SIGNING.txt`, `README.txt`, `release-manifest.json`, `update-feed.json`, `rollout-manifest-linux-x64.json`, the release public key, a release-tools archive, and signing evidence. Verify checksums before installing.

Release signing defaults to an ephemeral demo key unless the workflow receives `RELEASE_SIGNING_KEY_PEM` and `RELEASE_SIGNING_KEY_ID`; `SIGNING.txt` and signing evidence record what was used. The embedded update trust store contains only the demo key `tsubasa-demo-2026`. The CLI `update check`/`update download` commands verify and stage only and require an explicit feed; an ephemeral or operator-signed feed needs explicit public-key/key-id verification with a key obtained out of band. Desktop Settings can check the latest official signed feed (overridable with `TSUBASA_UPDATE_FEED`/`TSUBASA_UPDATE_CHANNEL`) using only the built-in demo trust store and can stage a verified desktop archive; it has no custom trust-key field. A non-stable desktop channel requires an explicit `TSUBASA_UPDATE_FEED`; after staging, the card shows the archive path and can open its folder. Asset file links come from the configured logical feed URL, never from a redirect target. Neither path has an automatic installer handoff or a startup check. See [packaging/UPDATE-CONTRACT.md](../../packaging/UPDATE-CONTRACT.md).

Release tooling is Python under `scripts/release/` plus PowerShell/shell packaging. `scripts/release/selftest.py` exercises archive layout, signing/verification helpers, feeds, manifest logic, and platform installers without private keys; skipped platform cases must be explicit (`--require-complete`). When changing packaging, update those tests and run `check-package.py` and `check-release.py`. Rule datasets under `data/rule-data/` are generated artifacts with manifests, hashes, and attribution in [THIRD-PARTY-NOTICES.md](../../THIRD-PARTY-NOTICES.md); regenerate with `scripts/data/fetch_rule_data.py` and review licenses before redistribution. Runtime downloads of rule data do not occur. The gVisor helper is rebuilt with `scripts/native/build-gvisor-helper.sh` and its upstream license notes live under `native/gvisor-helper/licenses`.

## Packaging and contributing

Packaging-specific layouts and commands are in [packaging/README.md](../../packaging/README.md). Upstream tsubasa/yamabiko are PolyForm Noncommercial reference projects: do not copy their code into this AGPL repository, and keep independent implementations plus attribution in [THIRD-PARTY-NOTICES.md](../../THIRD-PARTY-NOTICES.md). Do not add generated output, secrets, share URIs, or local signing keys. Contributions are proposed through GitHub issues and pull requests; discuss larger changes first and keep tests, both languages of documentation, and compatibility claims accurate. This documentation describes delivered behavior and honest limits, not a roadmap.
