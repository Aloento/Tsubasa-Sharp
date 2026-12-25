# Tsubasa-Sharp release and packaging

This directory contains the release automation for the demonstrable end-to-end
product: NativeAOT CLIs for Linux x64, Windows x64 and macOS arm64; the Avalonia
desktop app for the same three platforms; and a release-signed Android APK.
`.github/workflows/release.yml` builds and packages them together, assembles a
single release bundle with SHA256SUMS, signs the Rollout manifest and the
update feed, and uploads the bundle as a GitHub Actions artifact.

Nothing in this automation pushes commits, creates GitHub Releases, publishes a
feed, or deploys to a server. The workflow itself was not executed by the change
that introduced it; local validation covers Python/unit tests and static checks
(see "Local checks" below).

## Workflow

`.github/workflows/release.yml` (workflow name `Release`):

- `workflow_dispatch` inputs: `version` (optional; strict SemVer without build
  metadata, at most 64 characters; default `0.0.0-dev.<run_number>`) and
  `channel` (`stable` default, `beta`, `nightly`).
- `push` tags `v*`: the version is the tag without the leading `v`; a tag with
  a prerelease suffix uses channel `beta`, otherwise `stable`.
- Top-level `permissions: contents: read`, no write scopes; `concurrency` keyed
  by `github.ref`.

| Job | Runner(s) | Result | Uploaded artifact |
| --- | --- | --- | --- |
| `meta` | ubuntu-latest | Resolves version, channel, commit, publishedAt | none (job outputs) |
| `cli` | linux-x64 on ubuntu-latest; win-x64 on windows-latest; osx-arm64 on macos-latest | NativeAOT CLI archives per platform | `release-cli-linux-x64`, `release-cli-win-x64`, `release-cli-osx-arm64` |
| `desktop` | same three runner/RID pairs | Self-contained Avalonia desktop archives; macOS `.app` zip is ad-hoc signed on the runner | `release-desktop-win-x64`, `release-desktop-linux-x64`, `release-desktop-osx-arm64` |
| `android` | ubuntu-latest | Release-signed APK plus certificate and verification evidence | `release-android` |
| `assemble` | ubuntu-latest | Windows/macOS installers, signed Rollout manifest + update feed, public key, summary manifests, SHA256SUMS | `tsubasa-sharp-release-<version>` |

Build details:

- `cli`: Linux uses the existing `packaging/linux/build-release.sh` with
  `PUBLISH_AOT=1` (flat tarball with the server install scripts). Windows and
  macOS publish with `-p:PublishAot=true -p:SelfContained=true`, then
  `scripts/release/package_cli.py` normalizes the executable name to
  `tsubasa-sharp`/`tsubasa-sharp.exe`, adds VERSION/BUILD-INFO/SHA256SUMS and
  runs the archive smoke check (`--help` and `--version --json`, Runtime
  `NativeAOT`, expected version) on the native runner. The Linux job runs the
  same smoke check against the tarball.
- `desktop`: `dotnet restore -r <rid>` and `dotnet publish -c Release -r <rid>
  --self-contained true --no-restore` of `src/TsubasaSharp.App.Avalonia`
  (the same publish pattern as `m0-desktop.yml`), then
  `scripts/release/package_desktop.py`. On macOS the job creates
  `TsubasaSharp.app` with `Info.plist` (bundle id `io.github.aloento.tsubasharp`),
  signs ad-hoc (`codesign --force --deep --sign -`), verifies with
  `codesign --verify --deep --strict`, and zips with `ditto`. The release
  workflow does not launch the GUI (the existing m0-desktop workflow keeps its
  smoke test); there is no macOS Developer ID signing or notarization.
- `android`: matches the existing Android workflow toolchain - .NET Android
  workload, TFM `net11.0-android37.0`, Java 21 (Temurin), Android SDK packages
  `platform-tools`, `platforms;android-37.0`, `build-tools;37.0.0`,
  `cmdline-tools;21.0` - then signs with the AndroidKeystore MSBuild properties
  and `-p:AndroidPackageFormat=apk -p:AndroidEnableProfiledAot=false`.
  `scripts/release/android_sign.py collect` requires exactly one distinct
  `*-Signed.apk`, runs `apksigner verify --verbose --print-certs`, exports the
  signer certificate and verifies that the APK signer digest equals the
  keystore certificate digest. Signing material is deleted in an `if: always()`
  cleanup step.
- `assemble`: downloads all `release-*` artifacts and runs
  `scripts/release/build_release.py`. It verifies every per-file `.sha256`,
  cross-checks the Android certificate digest, builds the two installers, signs
  the Rollout manifest and update feed, writes the unsigned bundle manifest and
  `SHA256SUMS`, then self-verifies signatures and hashes. No secret values are
  written to artifacts or logs.

## Release bundle contents

Artifact name: `tsubasa-sharp-release-<version>` (a directory; download it as a
zip from the Actions run). For version `<V>`:

- `tsubasa-sharp-<V>-linux-x64.tar.gz` (flat Linux CLI payload from `packaging/linux/build-release.sh`, also the Rollout artifact), `tsubasa-sharp-<V>-win-x64.zip`, `tsubasa-sharp-<V>-osx-arm64.tar.gz` and their `.sha256` sidecars.
- `tsubasa-sharp-app-<V>-win-x64.zip`, `tsubasa-sharp-app-<V>-linux-x64.tar.gz`, `tsubasa-sharp-app-<V>-osx-arm64.zip` and their `.sha256` sidecars. The macOS desktop archive contains `TsubasaSharp.app/` with an ad-hoc signature.
- `tsubasa-sharp-installer-<V>-win-x64.zip`: `install.ps1`, `uninstall.ps1`, `README.txt`, `VERSION`, `cli/`, `app/`, `SHA256SUMS`. See `packaging/windows/README.txt`.
- `tsubasa-sharp-installer-<V>-osx-arm64.tar.gz`: `install.zsh`, `uninstall.zsh`, `README.txt`, `VERSION`, `cli/`, `TsubasaSharp.app/`, `SHA256SUMS`. See `packaging/macos/README.txt`.
- `tsubasa-sharp-android-<V>.apk` (+ `.sha256`), `tsubasa-sharp-android-<V>.cert.pem`, `.cert.der`, `apksigner-verify.txt`, `android-signing.json`, `signing-info.txt`.
- `rollout-manifest-linux-x64.json`: ECDSA-signed `tsubasa.release-manifest` v1 for the Linux x64 CLI tarball, matching the existing Rollout verifier schema and canonicalization.
- `update-feed.json`: ECDSA-signed auto-update feed (`tsubasa.update-feed` v1, nine assets). See `packaging/UPDATE-CONTRACT.md`; the `TsubasaSharp.Update` client library can verify it, but no CLI/Avalonia/Android entry point is wired to an update flow yet.
- `release-signing-public.pem` (+ `.sha256`): public key for verifying both signed documents.
- `release-manifest.json`: unsigned `tsubasa.release-bundle` v1 summary (version, commit, channel, timestamps, signing modes, key id/public key hash, Android signer digest, and all nine assets with file, size and SHA-256).
- `SIGNING.txt`: exact signing mode, scope and limitations. `README.txt`: bundle guide with verification commands.
- `tools/`: stdlib-only copies of `p256.py`, `canonical_json.py`, `release_schema.py`, `signing.py`, `archive_utils.py`, `rollout_manifest.py`, `update_feed.py` for offline verification.
- `SHA256SUMS`: SHA-256 of every other file in the bundle.

Installation instructions per platform live in `packaging/windows/README.txt`,
`packaging/macos/README.txt`, and the existing `packaging/linux/INSTALL.txt`.
Windows installs per-user under `%LOCALAPPDATA%\Programs\Tsubasa-Sharp` without
administrator rights (PATH, Start Menu/Desktop shortcuts, HKCU uninstall entry).
macOS installs the CLI symlink under `~/.local` and the app under
`~/Applications` by default. The Linux scripts are unchanged and already consume
the NativeAOT tarball built by the workflow.

## Signing: GitHub Actions secrets and assumptions

Only **names** are listed here; no secret values, private keys or passwords are
in the repository or in build artifacts.

| Secret name (optional) | Purpose |
| --- | --- |
| `RELEASE_SIGNING_KEY_PEM` | P-256 private key PEM (PKCS#8 or SEC1) used by `assemble` to sign the Rollout manifest and update feed. Supports real newlines or escaped `\n` newlines in the secret value. |
| `RELEASE_SIGNING_KEY_ID` | Key id placed in the signature envelope; defaults to `release-ci` when a key is supplied. |
| `ANDROID_KEYSTORE_BASE64` | Base64 of the PKCS#12 or JKS Android release keystore. |
| `ANDROID_KEYSTORE_PASSWORD` | Keystore password. |
| `ANDROID_KEY_ALIAS` | Signing key alias inside the keystore. |
| `ANDROID_KEY_PASSWORD` | Key password. All four Android secrets must be supplied together. |

Release signing (Rollout manifest + update feed):

- If `RELEASE_SIGNING_KEY_PEM` is absent, `build_release.py` generates a fresh
  ephemeral P-256 demo key inside the assemble job. `signing.mode` is
  `ephemeral-demo`, the key id is `ephemeral-demo`, and `SIGNING.txt` plus the
  job summary carry a warning. Only the public key is written to the bundle;
  the private key is never written to disk by this script or printed. Such a
  signature only proves consistency of that one run and is not a durable trust
  anchor.
- If the key secret is set, `signing.mode` is `provided-key`. Setting
  `RELEASE_SIGNING_KEY_ID` without the key secret is rejected to avoid labelling
  an ephemeral key as a durable one. An invalid key fails the job; it never
  silently falls back to a demo key.
- Create a P-256 key outside the repository, for example with
  `openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256` (or a
  hardware/HSM-backed equivalent), store the PEM in the repository secret
  `RELEASE_SIGNING_KEY_PEM` and its stable key id in `RELEASE_SIGNING_KEY_ID`,
  and keep the private key offline. Do not paste it into issues, commits or
  workflow files.
- No production public key or private key is checked in. `TsubasaSharp.Update`'s
  `UpdateTrustStore.Default` currently pins only the demo key id `tsubasa-demo-2026`.
  A CI feed signed with `ephemeral-demo` or with your `RELEASE_SIGNING_KEY_ID` will
  **not** verify against `Default`: the app must construct a trust store from the
  bundle's `release-signing-public.pem` plus a key id it trusts out of band, or
  maintainers must pin a production key and sign releases with its secret. Never
  derive trust from the feed itself (see `packaging/UPDATE-CONTRACT.md`).

Android signing:

- All four Android secrets absent: `android_sign.py prepare` generates a
  self-signed RSA 4096-bit PKCS#12 demo keystore (alias `release`, random
  passwords) inside the job workspace. `signing.mode` is `ephemeral-demo`.
  The certificate fingerprint is printed to the job summary/`signing-info.txt`
  and uploaded as `cert.pem`/`cert.der`/`android-signing.json`. Releases signed
  with a per-run demo key are installable for demonstration but cannot update a
  previous demo APK in place (Android requires the same signer).
- All four Android secrets present: the base64 keystore is decoded to a private
  job workspace file, validated with `keytool -list` (alias must exist), and
  used through `AndroidKeyStore=true`. `signing.mode` is `provided-key`. The
  APK signer certificate digest is checked against the keystore certificate.
- Some but not all Android secrets: the job fails before publishing.
- Signing material (keystore, passwords) is held only in the job workspace and
  `GITHUB_ENV` (heredoc-safe); passwords are passed to tools through
  `-storepass:env`/MSBuild `env:` references and never written to artifacts.
  A cleanup step removes the keystore files even if later steps fail. The upload
  only includes `artifacts/release/android/out/`.

Explicit non-goals today: no Authenticode signature for Windows PE files, no
Apple Developer ID signature or notarization (macOS app is ad-hoc signed only;
Gatekeeper may block it, see the macOS README), no GPG signature for Linux
archives, and no GPG signing of the release bundle. SHA256SUMS and
`release-manifest.json` are integrity metadata, not signatures. The two JSON
documents are the only release-key-signed objects.

## Local checks

All tooling is stdlib-only Python (3.10+ syntax) plus Bash/PowerShell/zsh
scripts already present in the repository:

```sh
set -euo pipefail
python3 scripts/release/p256.py                      # RFC 6979 self-test
python3 scripts/release/rollout_manifest.py --help
python3 scripts/release/update_feed.py --help
python3 scripts/release/selftest.py                  # full offline test suite
python3 scripts/release/dotnet_interop.py            # optional: needs .NET SDK from global.json
python3 scripts/ci/check-release.py                  # static checks over this scope
python3 scripts/ci/check-package.py                  # existing Linux packaging checks
```

`check-release.py` validates workflow YAML with PyYAML and duplicate-key
rejection (when PyYAML is installed), runs `bash -n` on shell/zsh scripts and
`zsh -n` when zsh is available, parses PowerShell files with `pwsh` when
available, compiles the release Python modules, checks the release job/artifact/
secret wiring and scans owned files for private-network or secret-like literals.
An unavailable PyYAML, zsh or pwsh is reported as an explicit `SKIP`, not silent
success for that sub-check. `selftest.py` never needs network access or secrets;
it uses generated P-256 keys in temporary directories. `dotnet_interop.py`
passed locally against the repository's `ReleaseManifestVerifier` and
`UpdateFeedVerifier` (payload SHA-256 agreement, tampered documents rejected).

## Known gaps / next work

- The release workflow has not been run on GitHub Actions yet; first-run issues
  (Android SDK/workload versions, macOS runner tools, signing property quoting)
  must be validated by an actual workflow_dispatch run.
- macOS `.app` creation and ad-hoc codesigning, Android keytool/apksigner, the
  .NET Android workload and the PowerShell installers were not executed
  end-to-end on the Windows workstation used for local checks. Local coverage is
  the Python self-tests, `dotnet_interop.py`, the static checker (PowerShell
  parser via pwsh; `bash -n` on both zsh scripts) and syntax checks only. Windows
  install/uninstall behavior, shortcut creation and per-user PATH handling need a
  real Windows smoke run. macOS `install.zsh` needs zsh on a Mac (the release
  workflow runs `zsh -n` on the macOS job).
- The updater is not a shipped end-to-end flow. `src/TsubasaSharp.Update`
  provides a C# feed model/verifier, checker, downloader, staging store and HTTPS
  fetcher, and `dotnet_interop.py` verifies the generated feed against it. No
  CLI/Avalonia/Android entry point references the library yet: no automatic or
  manual check UI, channel setting, installer handoff (`IUpdateInstaller` is an
  interface only), rollback or telemetry. There is no hosted endpoint or
  deployment job and no production public key pinned in the app. See the next
  bullet for the trust-anchor mismatch.
- Default trust mismatch: standard CI runs sign the feed with key id
  `ephemeral-demo` (or `RELEASE_SIGNING_KEY_ID` from secrets), while
  `UpdateTrustStore.Default` trusts only `tsubasa-demo-2026`. A caller must build
  the trust store from the bundle's `release-signing-public.pem` with an
  explicitly trusted key id, or maintainers must provide a release secret whose
  public key is pinned in the app, before a CI feed verifies.
- Android is signed but not uploaded to Play; the update feed lists one universal
  APK. If the Android build ever emits multiple distinct `*-Signed.apk` files,
  `collect` fails loudly and the feed schema/pipeline must be extended for
  per-ABI APKs.
- Windows install is a per-user archive installer without a native MSI/MSIX;
  macOS has no DMG/PKG and is arm64-only; no Intel macOS or Linux arm64 release
  assets are produced by this workflow (existing scripts still support
  `linux-arm64` separately).
- No supply-chain transparency (Sigstore/in-toto/SLSA), no artifact attestations,
  and no release-bundle signature beyond the JSON documents.
