# Development

**English** | [简体中文](../zh-CN/development.md) · [Project README](../../README.md)

This repository is a C# 15/.NET 11 solution plus a pinned Go helper and Python tooling for CI and releases. [Configuration](configuration.md) documents product formats; [packaging/README.md](../../packaging/README.md) documents archive contents and scripts; the [update contract](../../packaging/UPDATE-CONTRACT.md) defines release-feed verification. This page covers building, testing and the checks that keep those contracts aligned.

## Toolchains and layout

- **.NET SDK 11.0.101**, pinned by [`global.json`](../../global.json) with `latestFeature` roll-forward and no prerelease. The solution enables C# 15, warnings as errors, deterministic builds and NativeAOT publishing for the CLI. Desktop publishes as self-contained CoreCLR with ReadyToRun; mobile heads need the .NET Android and iOS workloads. iOS publishing requires macOS and Xcode.
- **Go 1.27.5** for `native/gvisor-helper`. Its module pins `gvisor.dev/gvisor v0.0.0-20261010064756-cd110d9dec04`. The helper is a separate small binary; no cgo is used. Build all six RIDs or one explicit RID with `scripts/native/build-gvisor-helper.sh`. It uses `CGO_ENABLED=0`, `-trimpath -buildvcs=false`, `-ldflags="-s -w -buildid="` and writes `native/<rid>/gvisor-helper[.exe]` for win-x64, win-arm64, linux-x64, linux-arm64, osx-x64 and osx-arm64.
- **Python 3.12** in workflows for `scripts/ci` and `scripts/release`; PyYAML is required by the release checker. These scripts use the standard library otherwise. Use `python` or `python3` according to your host. Shell helper tests require Bash; installer checks may use PowerShell.
- **Native crypto payloads.** AWS-LC prebuilt libraries under `native/<rid>` are preferred for AES-256-GCM where available, with managed fallback. Wintun 0.14.1 is bundled for win-x64/arm64 under `native/<rid>/wintun`; WinDivert 2.2.2 exists only under `native/win-x64`. Do not replace these binaries without updating provenance, hashes, packaging checks and [THIRD-PARTY-NOTICES.md](../../THIRD-PARTY-NOTICES.md).

Project boundaries: `TsubasaSharp.Crypto`, `Protocol`, `Client.Core/Net/Relay`, `Carrier`, `FakeTcp`, `Obfs`, `Look`, `UpstreamStreams`, `Streams`, `L3Vpn`, `Routing`, `Rules`, `Dns`, `TunnelHost`, `Tun.Runtime`, `Config` and `Update` implement the core. `TsubasaSharp.Cli` is the NativeAOT command surface; `TsubasaSharp.App.Avalonia` hosts desktop/mobile UI; `TsubasaSharp.TcpStack` is the managed netstack; `TsubasaSharp.Rollout` implements Linux signed rollouts. Native assets and rule data live outside solution projects.

## Build and test

Restore without the `-c` switch (NuGet restore does not accept it), then build/test that restored configuration:

```sh
dotnet restore TsubasaSharp.Core.slnf
dotnet build TsubasaSharp.Core.slnf -c Release --no-restore
dotnet test TsubasaSharp.Core.slnf -c Release --no-build --no-restore
```

`TsubasaSharp.Core.slnf` covers every project except the Avalonia desktop head. CI sets `TSUBASA_AEAD_REQUIRE_NATIVE=1` on Linux and Windows x64 test jobs so a missing expected AWS-LC backend fails instead of silently using managed fallback. To build the full solution with mobile heads, install the workloads and run `dotnet restore TsubasaSharp.slnx` (again without `-c`), then `dotnet build TsubasaSharp.slnx -c Release --no-restore`. Desktop sanity builds `src/TsubasaSharp.App.Avalonia/TsubasaSharp.App.Avalonia.csproj` in Release. Run the GUI with `dotnet run --project src/TsubasaSharp.App.Avalonia -c Release`; run the CLI with `dotnet run --project src/TsubasaSharp.Cli -c Release -- --help`.

The solution includes focused test projects for crypto/protocol, carriers, fake-TCP on supported hosts, client core/net/relay, config, DNS, obfs, Look, UpstreamStreams, Layer 3, routing/rules, Streams, Socks5, SystemProxy, TcpStack, Tun, Tun.Runtime, TunnelHost, Update, Rollout, Share, QR and Avalonia presentation, plus Android rules and iOS app tests. Test the affected project first, then the solution filter for regressions. NativeAOT CLI smoke checks belong in packaging tests (`scripts/release/package_cli.py`) because the JIT `dotnet run` does not prove AOT compatibility.

Rebuild the Go helper after changing helper source or its pinned module:

```sh
scripts/native/build-gvisor-helper.sh
scripts/native/build-gvisor-helper.sh linux-x64
```

The build script enforces Go 1.27.5 and refuses unknown RIDs. It writes into the tracked `native/<rid>` locations; release CI rebuilds every helper fresh and packages matching binaries next to CLI and desktop executables. An explicit local build can replace checked-in binaries, so review the diff and do not mix architectures. gVisor licenses live under `native/gvisor-helper/licenses`; source pinning is recorded in its `go.mod`/`go.sum`.

## What tests cover

Unit and integration tests exercise cryptography known answers, base protocol and hybrid KEM exchange, FEC/HARQ/reorder state machines, CapStream codec/flow behavior in the repository and relay paths, carrier selection, fake-TCP logic, Look handshake/shaping, Layer 3 framing/gateway policy, profile/share parsing, CLI behavior, desktop view models, route/DNS mutation logic with injected platform runners, update verification/staging, rollout transactions, and release packaging. iOS static checks and Android metadata checks cover manifest/project/plist expectations. These are not proof of live deployment interoperability or OS prompt behavior.

**Measured upstream interoperability.** The opt-in, reproducible harness [`scripts/interop/upstream/run.py`](../../scripts/interop/upstream/README.md) pins upstream `tsubasa` at `808c8d6b231d4e1fc29f75843717d72ce63227ff` (reference `yamabiko` is pinned at `ea74a17` but is not built). On a clean Windows loopback with the Release CLI and no added loss it passes four real-binary scenarios:

1. Upstream client to our CLI server: base v2 over UDP with ML-KEM required by our `--pq require`, 2048-byte UDP echo via FRAG. Our side uses `--basic --pq require` without obfuscation; upstream uses UDP, one path, no obfuscation, no window, no calibration and FEC/HARQ/reorder all off.
2. Our client to an upstream server: the same base v2 UDP + ML-KEM exchange and 2048-byte echo in the other direction.
3. Our `UpstreamStreams` harness (`scripts/interop/upstream-client`) to a driver around upstream `relay.NewServer`: 131072-byte TCP echo passes with negotiated capabilities `0x8` (CapStream).
4. Upstream `relay.Client` to our CLI `relay --carrier udp`: negotiated capabilities `0x9` (PQ plus CapStream), PQ exchange completes, 131072-byte TCP echo passes.

The upstream relay needs `Streams: true` and a client that requests CapStream; UDP suffices. The relay was fixed to answer upstream link FieldReport/timed report requests and honor the client stream token, which removed a stall after roughly 62 KB. This is clean-loopback evidence only, not timing parity under loss or latency. Still not measured as interoperable: Look/QUIC (synthetic Chrome-like hello, upstream shape capture only, no yamabiko harness), fake-TCP, TUN, relay UDP extension `0x100`, TSMS/1, multipath, yamabiko and obfuscated upstream runs.

Explicit validation gaps: privileged TUN interface/route/DNS mutation and OS elevation prompts on Windows/Linux/macOS, fake-TCP behavior across real networks, the gVisor helper under a live elevated TUN session, Android VPN on physical devices, the iOS Network Extension runtime on device or full Xcode publish, live Look interoperability (and upstream relay timing parity under impairment), Layer 3 gateway runtime administration, actual Linux/macOS one-click installation paths, and live Windows/Linux service installation. Keep tests/mocks separate from claims about field validation.

## Local checks

Run these from the repository root after editing docs, packaging or release tooling:

```sh
python scripts/ci/check-docs.py
python scripts/ci/check-privacy.py
python scripts/ci/check-release.py
python scripts/ci/check-package.py
python scripts/release/selftest.py --require-complete
python3 scripts/ci/validate_ios_tunnel.py
python3 scripts/ci/test-affected.py
```

`check-docs.py` enforces documentation page parity between English and Simplified Chinese, exact H1 titles, language links near the top, README links/images/license line, relative links, anchors and triple-backtick fences. `check-privacy.py` scans tracked text for private paths/hosts and credential patterns without printing matches. `check-package.py` checks static Linux package layout, unit hardening/reference consistency, installer docs, and touches release installer fixtures; it expects LF text in package files. `check-release.py` parses workflow YAML and release/update schema contracts. `selftest.py` creates temporary keys/archives and covers archive round-trips, Android signing preconditions, iOS signing/layout, bundle assembly, checksums and schemas; `--require-complete` turns unexpected skips into failures. `validate_ios_tunnel.py` checks project switches/plist/extensions statically. `test-affected.py` covers the CI dependency selector. Some checks skip tests unavailable on the host and are reported explicitly.

## CI

`.github/workflows/ci.yml` runs on pushes and pull requests, manual dispatch and a weekly schedule. It uses no event-level path filters, so required jobs stay visible and can be skipped with a recorded status. A `changes` job runs `scripts/ci/affected.py` over project references and shared inputs to decide impact. Manual and scheduled runs request full coverage.

- `checks` always runs privacy, package, release, selftest and workflow/shell syntax checks. Installer self-tests use local fixture servers for the Windows desktop/server bootstrap wrappers and the Linux bash wrappers; zsh scripts are skipped for syntax and self-test when `zsh` is unavailable on the runner, so actual Linux/macOS install paths are not executed there.
- `docs` runs `check-docs.py` for documentation, packaging/data inputs and the checker.
- `build-test` restores/builds/tests `TsubasaSharp.Core.slnf` on Windows and Ubuntu when core/shared inputs are affected, with native AEAD required on x64.
- `desktop-sanity`, `android-sanity` and `ios-sanity` build or statically validate their target only when relevant inputs change.
- `gvisor` vets/builds all six helper RIDs, verifies outputs and smoke-tests Linux x64 when the helper module, binaries or build script are affected.
- `CI result` is the aggregate required check. It succeeds only when every dependency succeeded or was skipped as unaffected; do not require individual conditional jobs alone in branch protection.

Inter-job handoff artifacts such as release jobs use short retention (three days). Dependencies come from `scripts/ci/affected.py` and the solution/project graph; unknown/global inputs fall back to full coverage. Paths that only change one mobile target select only that target while shared changes select all dependents.

## Release workflow

`.github/workflows/release.yml` runs for `v*` tags or manual dispatch with optional version/draft inputs. A manual run without a version uses `0.0.0-dev.<run>`; prerelease tags set the beta channel, otherwise stable. Jobs: `meta` computes version/channel/commit/timestamp; `gvisor` builds the six helpers; `cli` and `desktop` build and package five runtime identifiers (win-x64, win-arm64, linux-x64, linux-arm64, osx-arm64); `android` builds the universal APK; `ios` builds the ad-hoc signed device IPA (and, with complete optional signing secrets, an Apple-signed IPA); `assemble` signs/verifies the bundle, uploads all other assets with `gh release upload --clobber`, and uploads `update-feed.json` in a separate later invocation so a signed feed is never published before its assets. Superseded remote assets from an earlier rerun are not pruned.

`assemble` creates a release only when none exists for the tag. A new release is created with `--draft` when the manual draft input is true and with `--prerelease` for a non-stable channel. For an existing release, the workflow updates notes and assets but preserves existing draft/prerelease state unless explicitly setting it: it adds `--draft=true` only when the draft input is true and `--prerelease=true` only for a non-stable channel; it never adds `--draft=false` or `--prerelease=false`. A rerun therefore does not publish an existing draft or promote a prerelease to stable merely because the draft input is empty. Release identity validation accepts the checked-out commit when the local tag resolves to it, even if `gh` reports `targetCommitish` as a branch name. Upstream `gvisor` artifacts feed the CLI and desktop matrices; helper binaries are placed beside the CLI and in desktop bundles. Windows packaging requires Wintun payloads for both x64/arm64 and WinDivert for x64. The Windows CLI archive carries the server installer/uninstaller; Linux archives carry the systemd unit/install/uninstall scripts; desktop archives carry their own installer and `cli/` copy. `assemble` also uploads four bootstrap entry scripts at the release root: `install.ps1`, `install.sh` and `install.zsh` for desktop installs and `install-server.zsh` for the per-user macOS server CLI. With the existing four localized server wrappers, the release has 48 assets in total.

Android uses `ANDROID_KEYSTORE_*` repository secrets when supplied; otherwise its signing job generates an ephemeral demo keystore and records that mode, discarding the keystore afterward. iOS defaults to ad-hoc `selfsigned.ipa`; the optional Apple-signed path requires the complete set of six `IOS_*` signing secrets configured in the repository. A partial set fails packaging rather than mixing identities. Both the app and Network Extension must be re-signed with matching paid Apple team identities, App IDs (`io.github.aloento.tsubasharp` and `.PacketTunnel`), provisioning profiles and Network Extensions/App Groups entitlements; ad-hoc signing cannot activate the extension on stock devices. See [packaging/README.md](../../packaging/README.md#android-and-ios) for asset names and installer details.

By default `assemble` signs the bundle with an ephemeral demo key unless both `RELEASE_SIGNING_KEY_PEM` and `RELEASE_SIGNING_KEY_ID` are configured. Setting either member of the pair without the other fails the build; a provided key is never assigned an invented key id. The bundle includes SHA-256 checksums, signing metadata/public key, release notes, unsigned artifact manifest, signed update feed, signed Linux x64 rollout manifest and offline tools. The update feed lists five server + five desktop + Android assets; iOS is not discoverable through it. Windows executables are not Authenticode-signed; the macOS app is ad-hoc signed inside the build and not notarized. The repository publish workflow uploads release assets only to the GitHub Release, not as long-lived Actions artifacts. No release signing key should ever be committed.

## Adding or changing a feature

Keep protocol and capability changes explicit, update known-answer tests and the [compatibility matrix](protocol.md#upstream-compatibility), then check affected projects through `scripts/ci/affected.py`. Do not reuse upstream code; upstream references are PolyForm Noncommercial material for study/interoperability/benchmark only. Any new bundled component needs provenance/license text in its RID directory and an entry in [THIRD-PARTY-NOTICES.md](../../THIRD-PARTY-NOTICES.md). Any changed package manifest or installer contract needs corresponding checks under `scripts/ci` and `scripts/release`. Documentation must match actual shipped data paths, including validation limits; keep English and Simplified Chinese page structures aligned when changing required titles or links.
