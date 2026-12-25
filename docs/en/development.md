# Development

**English** | [简体中文](../zh-CN/development.md) · [Project README](../../README.md)

This page is for contributors and packagers: how to build, test, package, and release Tsubasa-Sharp. The repository requires C# 15 and .NET 11. The checked-in `global.json` pins SDK 11.0.101 with `latestFeature` roll-forward; C# settings, nullable reference types, warnings-as-errors, and deterministic builds live in `Directory.Build.props`.

## Repository map

| Area | Projects |
| --- | --- |
| Shipping front ends | `src/TsubasaSharp.Cli`, `src/TsubasaSharp.App.Avalonia`, `src/TsubasaSharp.Presentation` |
| Client session and profiles | `TsubasaSharp.Client.Core`, `TsubasaSharp.Share`, `TsubasaSharp.Qr` |
| TUN and networking | `TsubasaSharp.Client.Net`, `TsubasaSharp.Client.Relay`, `TsubasaSharp.Tun`, `TsubasaSharp.Tun.Runtime`, `TsubasaSharp.TunnelHost`, `TsubasaSharp.Routing`, `TsubasaSharp.Dns`, `TsubasaSharp.TcpStack` |
| Core protocol and policy | `TsubasaSharp.Protocol`, `TsubasaSharp.Crypto`, `TsubasaSharp.Streams`, `TsubasaSharp.Socks5`, `TsubasaSharp.Obfs`, `TsubasaSharp.Rules`, `TsubasaSharp.SystemProxy` |
| Operations | `TsubasaSharp.Rollout`, `TsubasaSharp.Update` |
| Libraries with no wired data path | `TsubasaSharp.FakeTcp`, `TsubasaSharp.Carrier`, `TsubasaSharp.Look`, `TsubasaSharp.UpstreamStreams` (plus their test suites) |

`tests/` mirrors the source projects with xUnit tests. `TsubasaSharp.Benchmarks`, `TsubasaSharp.NetemBench`, and `TsubasaSharp.UdpIoBench` are measurement tools rather than shipping components. Release tooling lives in `packaging/` and `scripts/release/`; CI and documentation checks live in `scripts/ci/` and `scripts/data/`.

## Prerequisites

- **.NET SDK 11.0.101 or a compatible later feature band.** Check with `dotnet --version`. Desktop builds also need the native prerequisites of the platform's GUI stack.
- **NativeAOT tools.** Linux requires a C toolchain and zlib development headers (`clang`, `zlib1g-dev` on Ubuntu); Windows requires the MSVC build tools. Publish on the target operating system and architecture rather than assuming cross-compilation works.
- **Python 3.12+** for release packaging, smoke checks, and static repository checks. Some helper scripts use only the standard library; packaging tests require the Python packages the scripts import directly.
- **Optional platform toolchains.** Android builds need the .NET Android workload, an Android SDK, and a JDK supported by that workload. The release pipeline uses the `net11.0-android37.0` target framework (also selected with `-p:TargetFramework=…` where no target framework is declared). iOS builds need macOS, Xcode, and the iOS workload. Normal desktop builds and the main test suite do not require mobile workloads.

## Build and run

```sh
git clone https://github.com/Aloento/Tsubasa-Sharp.git
cd Tsubasa-Sharp
dotnet restore TsubasaSharp.slnx
dotnet build TsubasaSharp.slnx -c Release

# Run the CLI from a project build
dotnet run --project src/TsubasaSharp.Cli -c Release -- --help

# Run the desktop GUI from source
dotnet run --project src/TsubasaSharp.App.Avalonia -c Release
```

Warnings are errors. Generated output belongs under `bin`/`obj` or `artifacts` and must not be committed. The solution includes GUI and mobile-related source projects; on Linux CI, the desktop project builds against the installed Linux desktop dependencies.

A self-contained NativeAOT CLI for the current platform looks like:

```sh
dotnet publish src/TsubasaSharp.Cli/TsubasaSharp.Cli.csproj \
  -c Release -r linux-x64 -p:PublishAot=true -p:SelfContained=true \
  -o artifacts/cli-linux-x64
```

Use the RID that matches the host (`linux-x64`, `linux-arm64`, `win-x64`, `win-arm64`, or `osx-arm64`). NativeAOT activation requires a C toolchain; the release scripts normalize names and wrap the binaries in archives. A plain self-contained publish without `PublishAot` is useful while debugging. The desktop app is normally published self-contained per RID; macOS additionally needs the `.app` bundle step performed by `scripts/release/package_desktop.py`.

## Tests

```sh
dotnet build TsubasaSharp.slnx -c Release
dotnet test TsubasaSharp.slnx -c Release --no-build --no-restore

# One project, one test class filter example
dotnet test tests/TsubasaSharp.Protocol.Tests/TsubasaSharp.Protocol.Tests.csproj \
  -c Release --filter FullyQualifiedName~OuterFec
```

The suite is broad: deterministic known-answer vectors for Argon2id, X25519, HKDF, AES-GCM, FEC, obfuscation, streams, FakeTcp, and ML-KEM; parser and validator tests; loopback protocol, stream, SOCKS, DNS, TUN data-plane, relay, rollout, update, and presentation tests; and platform-specific tests for Windows, Linux, and macOS behaviors. Some tests start loopback servers or use raw sockets, Windows registry/system proxy support, a TUN device, Wintun, Linux network namespaces, or `tc/netem`. Those tests are conditional, require privileges, or are exercised by separate harness scripts; they do not all run in every environment. Read the guard in a test before assuming a skip means a failure.

Cryptography selection is testable. Linux x64 and Windows x64 CI set `TSUBASA_AEAD_REQUIRE_NATIVE=1` so the checked-in AWS-LC backend must be used, and fail if it cannot load. Other CPUs/RIDs — and normal local runs without that environment variable — can fall back to the built-in .NET AES-GCM implementation. `TSUBASA_AEAD_BACKEND=bcl` forces the managed backend; FEC uses managed SIMD/scalar fallbacks when hardware features are missing.

Python checks that mirror release CI:

```sh
python scripts/ci/check-docs.py
python scripts/ci/check-package.py
python scripts/ci/check-release.py
python scripts/release/selftest.py --require-complete
```

Platform-specific release tests print `SKIP` when the required host tooling is unavailable; they are not counted as passes. `--require-complete` turns any skip into a failing exit and is used by the Linux CI repository-checks job. The Windows build/test job runs the same self-test without that flag because two POSIX-only installer cases are expected to skip there, and it exercises the Windows PowerShell 5.1 installer and uninstaller paths.

The documentation check validates the two mirrored documentation trees, headings, language links, relative links and anchors, required images, and the README closing line. Keep both languages in sync when changing a heading or adding a page.

## Continuous integration

`ci.yml` runs on pushes to `main`, pull requests, manual `workflow_dispatch` and a weekly schedule. It uses read-only repository permissions and a per-ref concurrency group. A lightweight `changes` job computes affected components from `TsubasaSharp.slnx` project references and shared inputs: push and pull-request runs compare the relevant commit range, while manual and scheduled runs request full coverage. Event-level path filters are not used, so required checks always get a result.

Component jobs consume the change outputs. `build-test` (Windows and Ubuntu matrix) restores, builds and tests `TsubasaSharp.Core.slnf` in Release when core code or shared inputs are affected, so server-only changes never compile the Avalonia desktop head; `desktop-sanity` builds the desktop head for the default TFM when desktop or shared inputs change. `android-sanity` and `ios-sanity` validate the corresponding mobile project metadata, and `gvisor` vets and builds the Go helper for its six RIDs when its module, binaries or build script change. Shared projects and common app files select all dependents, while platform-only paths select only that platform. Documentation, packaging and data inputs trigger the `docs` link check. The `checks` job always runs the privacy scan, packaging and release static checks, release and change-detection self-tests, workflow YAML parsing, and shell/PowerShell syntax checks. Failures are independent per OS (`fail-fast: false`), NuGet packages are cached, and the final `CI result` job succeeds only when every dependency succeeded or was skipped as unaffected; branch protection should require `CI result`. Longer privileged TUN/FakeTcp harnesses, benchmarks, mobile builds, desktop archives, and signed releases belong to separate workflows or manual runs, not the normal CI job.

## Release process

The release workflow is driven by a `v*` tag or manual dispatch. A tag version is the tag without the leading `v`; prerelease versions use the beta channel. Manual dispatch can supply an explicit SemVer 2 version (or a default development version) and a channel. The workflow builds and packages, in platform-specific jobs:

- NativeAOT server/CLI archives for Windows and Linux on x64 and arm64, plus a macOS arm64 CLI-only archive (no launchd setup or server installer). Windows server archives contain the executable plus the scheduled-task installer helpers; the Windows helper registers a per-user Scheduled Task at sign-in, not a Windows Service. Linux server archives contain the executable, systemd unit, and install/uninstall helpers. One-click server wrappers in English and Simplified Chinese configure Linux systemd (installing, enabling, and starting the unit) or the Windows per-user background Scheduled Task.
- Self-contained Avalonia desktop archives for Windows and Linux x64/arm64 and macOS arm64, with the desktop install scripts (`install.ps1`, `install.zsh`, or `install.sh`).
- An Android universal APK signed for release, and an iOS ad-hoc/self-signed IPA built on a macOS runner. The iOS app is a manually sideloaded/re-signed UI-only build without a tunnel engine; the Android APK contains the VpnService data-plane client.
- Checksums, a release manifest with signatures for Linux Rollout, and installers assembled by the release tooling.

For a tag push, the workflow publishes a GitHub Release with the resulting assets and checksums. The product has no built-in update feed or automatic installer handoff, so artifacts are checked and installed by the operator. The CLI `update check`/`update download` commands verify and stage only; an operator can pin the release public key and key id explicitly, while the default is an embedded demo key. Never store signing keys in the repository; feed signing and artifact signing use private keys held by the operator, while public keys or trust anchors must be provided by the user. See [Operations & Troubleshooting](operations.md) for the operator-facing side of updates and Rollout.

Release tooling is Python under `scripts/release/` plus PowerShell/shell packaging under `packaging/`. `scripts/release/selftest.py` exercises archive layout, signing/verification helpers, feeds, manifest logic, and the platform installers without private keys. Platform tests that cannot run on the current host are listed explicitly as `SKIP`; use `--require-complete` in CI or other environments that must run all cases. When changing packaging, update those tests and run `scripts/ci/check-package.py` and `scripts/ci/check-release.py`. Rule datasets under `data/rule-data/` are generated artifacts with manifests, checksums, and attribution recorded in [THIRD-PARTY-NOTICES.md](../../THIRD-PARTY-NOTICES.md); regenerate them with `scripts/data/fetch_rule_data.py` and review the license terms before redistribution. Runtime downloads of rule data are not performed.

## Contributing

Open focused changes with matching tests and bilingual documentation updates. Follow the repository's C# conventions (nullable enabled, warnings as errors, deterministic builds). Do not commit build artifacts, local profiles, server configs, share URIs, QR images, passwords, or signing keys. Call out behavior that exists only in a library or harness instead of describing it as part of the shipping data path. Update third-party notices whenever dependencies or datasets change, and keep the [security policy](security.md) in mind when reporting vulnerabilities. The project is licensed under AGPL-3.0-only; see [LICENSE](../../LICENSE) and [THIRD-PARTY-NOTICES.md](../../THIRD-PARTY-NOTICES.md).
