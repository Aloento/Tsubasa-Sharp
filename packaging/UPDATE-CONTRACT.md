
# Auto-update feed contract (v1)

The release workflow produces `update-feed.json`, signs it, verifies it, and
ships verification tooling. The repository's `src/TsubasaSharp.Update` library
provides a C# feed model/verifier, checker, downloader, staging store and HTTPS
fetcher for this format. The shipping CLI exposes `update check` and
`update download`, which verify signed metadata and stage verified downloads.
Desktop **Settings → Updates** can also check the latest official signed feed
and stage a verified desktop archive when the user asks. The CLI has no
built-in feed URL; mobile builds have no update UI, and no client has an
automatic installer handoff. This document fixes the byte-level format for feed producers
and client integration.

## 1. Trust model

- Signatures use **ECDSA P-256 over SHA-256**. A signature value is the 64-byte
  IEEE P1363 `r || s` concatenation, base64-encoded. The signer emits low-S
  signatures; verification accepts any valid P-256 signature.
- The envelope is exactly:

  ```json
  {"algorithm": "ecdsa-p256-sha256", "keyId": "stable-2026", "value": "<base64 64 bytes>"}
  ```

- `keyId` only selects a key from a **pin set shipped/configured out of band**
  with the app (analogous to `ReleaseTrustStore` for Rollout). It is never a
  source of trust and never a URL or file name inside the feed.
- Key distribution: the release workflow takes the private key only from the
  GitHub Actions secret `RELEASE_SIGNING_KEY_PEM` (a PKCS#8 or SEC1 P-256 PEM),
  with `RELEASE_SIGNING_KEY_ID` naming it; setting only one of the pair fails the build and a provided key is never assigned an invented key id. No private key belongs in the repo.
  The matching public key is exported as `release-signing-public.pem` in each
  bundle. When the secret is absent the workflow generates an **ephemeral demo
  key** for that run (`signing.mode = "ephemeral-demo"`); that public key is
  only good for checking consistency of that run and is not a durable trust
  anchor. `UpdateTrustStore.Default` pins only key id `tsubasa-demo-2026` (a
  demo public key; no private key is checked in). A default CI feed
  (`ephemeral-demo`) or a feed signed with any other `RELEASE_SIGNING_KEY_ID`
  will not verify against `Default`. Callers may pin the bundle's
  `release-signing-public.pem` with its key id only after obtaining that key
  through an independently trusted channel. No production release key is
  provisioned or pinned in the default trust store, so a CI feed requires an
  explicit caller-supplied pin. Never read the trust key from the feed.
  For the CLI, an operator can explicitly pin a different key for a single
  invocation with `--public-key FILE --key-id ID` (or the paired
  `TSUBASA_UPDATE_PUBLIC_KEY` and `TSUBASA_UPDATE_KEY_ID` environment variables).
  CLI options take precedence over the environment; supplying only one half is
  a usage error. The key file is bounded to 16 KiB and must contain exactly one
  ECDSA P-256 SubjectPublicKeyInfo public-key PEM. The key id comes only from
  this local configuration, never from the feed.
- Rotation: a new key gets a new `keyId`; clients pin both keys during a
  rotation window. A feed has exactly one signature (no multi-signature).

## 2. Canonical payload and signature verification

The signed payload is the complete JSON document **without the top-level
`signature` property**, serialized as canonical UTF-8 JSON:

- compact separators (`,` and `:`), no insignificant whitespace, no BOM, no trailing newline;
- object keys sorted by ordinal string order (Unicode code point order) recursively;
- arrays keep their order; integer values in invariant decimal form;
- strings use the minimal JSON escaping (`"`, `\\`, control characters only; non-ASCII literal).

This is the same canonicalization and envelope used by
`src/TsubasaSharp.Rollout/ReleaseManifestJson.cs` (`CanonicalizeManifestPayload`)
and `ReleaseManifestVerifier.cs`; `scripts/release/canonical_json.py` and
`signing.py` implement it in stdlib Python. Feed limits: **256 KiB** serialized
(Rollout manifests keep their existing 64 KiB limit).

Verification order (required): reject duplicate JSON keys and malformed JSON;
check the envelope fields; look up `keyId` in the pinned trust set; verify the
signature over the canonical payload; only then parse and trust schema fields.
Never trust feed-provided keys, feed-provided digests without checking, or a
`keyId` that is not explicitly trusted. `scripts/release/update_feed.py check`
and `verify_feed_document` follow this order.

The C# library (`UpdateFeedJson`, `UpdateFeedValidation`, `UpdateFeedVerifier`)
implements the same canonicalization with `System.Text.Json` and enforces the
same schema plus extra client-side limits: feed <= 256 KiB, <= 128 assets,
release notes <= 16 KiB, relative path <= 256 characters, per-asset download
<= 512 MiB. It requires an HTTPS feed URI (a loopback HTTP opt-in exists only
for tests), resolves each asset `file` below that feed URI, and rejects
duplicate asset files/slots, non-HTTPS asset URLs, `rid` on Android and `abis`
on non-Android assets.

`scripts/release/dotnet_interop.py` checks Python/C# interoperability: a feed
with `minVersion` and non-ASCII `releaseNotes` verifies in `UpdateFeedVerifier`
and both sides produce the same canonical payload SHA-256 (the manifest was
likewise checked with `ReleaseManifestVerifier`). Any producer change to
escaping or fields must rerun that check.

## 3. `update-feed.json` schema (`tsubasa.update-feed`, `schemaVersion: 1`)

Top-level properties (required unless marked optional):

| Property | Meaning |
| --- | --- |
| `schema` | `"tsubasa.update-feed"` |
| `schemaVersion` | integer `1` |
| `channel` | lowercase `[a-z0-9][a-z0-9-]{0,31}`; this repository's workflow emits `stable` or `beta` |
| `version` | release version, SemVer 2.0.0 without build metadata, at most 64 characters |
| `commit` | 7–40 lowercase hex source revision |
| `publishedAt` | UTC timestamp `YYYY-MM-DDTHH:MM:SSZ` |
| `generatedAt` | UTC timestamp `YYYY-MM-DDTHH:MM:SSZ` |
| `minVersion` (optional) | minimum installed version allowed to upgrade directly from; if installed < `minVersion`, an intermediate upgrade is required (Rollout semantics); must not exceed `version` |
| `releaseNotes` (optional) | text, at most 16 KiB; not emitted by the release workflow |
| `assets` | non-empty array, at most 128 entries (the release workflow emits 11) |
| `signature` | envelope from section 1 |

Each asset:

| Property | Meaning |
| --- | --- |
| `platform` | one of `windows`, `linux`, `macos`, `android` |
| `kind` | one of `installer`, `cli`, `desktop`, `apk` |
| `file` | safe relative file name below the feed directory; no `..`, absolute path, backslash or colon |
| `sha256` | 64 lowercase hex SHA-256 of the file |
| `size` | file size in bytes (integer) |
| `rid` | non-Android assets only: runtime identifier (`linux-x64`, `win-x64`, `osx-arm64`, ...); required by the validator |
| `abis` | Android assets only: non-empty array of ABI names; `rid` must be absent for Android; `kind: "apk"` is Android-only |

Asset file names and (`platform`, `kind`, `rid`/`abis`) slots are unique.
Release workflow assets:

| platform | kind | rid / abis | file |
| --- | --- | --- | --- |
| `windows` | `cli` | `win-x64` | `tsubasa-sharp-<version>-win-x64.zip` |
| `windows` | `cli` | `win-arm64` | `tsubasa-sharp-<version>-win-arm64.zip` |
| `linux` | `cli` | `linux-x64` | `tsubasa-sharp-<version>-linux-x64.tar.gz` |
| `linux` | `cli` | `linux-arm64` | `tsubasa-sharp-<version>-linux-arm64.tar.gz` |
| `macos` | `cli` | `osx-arm64` | `tsubasa-sharp-<version>-osx-arm64.tar.gz` |
| `windows` | `desktop` | `win-x64` | `tsubasa-sharp-client-<version>-win-x64.zip` |
| `windows` | `desktop` | `win-arm64` | `tsubasa-sharp-client-<version>-win-arm64.zip` |
| `linux` | `desktop` | `linux-x64` | `tsubasa-sharp-client-<version>-linux-x64.tar.gz` |
| `linux` | `desktop` | `linux-arm64` | `tsubasa-sharp-client-<version>-linux-arm64.tar.gz` |
| `macos` | `desktop` | `osx-arm64` | `tsubasa-sharp-client-<version>-osx-arm64.tar.gz` |
| `android` | `apk` | `["arm64-v8a", "x86_64"]` | `tsubasa-sharp-android-<version>-universal.apk` |

The Linux CLI tarballs use the same flat layout as
`packaging/linux/build-release.sh` (server install scripts included); the
linux-x64 archive is also the artifact named by the signed Rollout manifest
`rollout-manifest-linux-x64.json`. The Android ABI list mirrors the Android
project `RuntimeIdentifiers` (`android-arm64;android-x64`).

GitHub Release assets also include the self-signed iOS IPA (and an Apple-signed
IPA when the complete optional signing configuration is present), the four
one-click server install scripts (English and Simplified Chinese, PowerShell
and shell), the four bootstrap entry scripts `install.ps1`, `install.sh`,
`install.zsh` and `install-server.zsh`, release notes, signing material and
checksums. Those bootstrap scripts resolve a release, verify its archive
against `SHA256SUMS` and invoke an installer from the verified archive; they
are discovery helpers, not update-feed installers. Only the 11 artifacts in
the table above are listed in `update-feed.json`; neither iOS artifact and no
standalone installer script is part of the update feed.

## 4. Feed endpoint and file contract

The feed format does not require one fixed host. The CLI has no built-in feed
URL; desktop Settings defaults to this repository's latest GitHub Release
`update-feed.json` and accepts the environment overrides described below.
Other publishers may serve the layout over HTTPS from a stable origin; the URL
below is only a format illustration:

```text
https://updates.example.com/tsubasa-sharp/<channel>/latest.json   # signed feed
https://updates.example.com/tsubasa-sharp/<channel>/<file>        # each asset in assets[].file
```

- `GET` feed URL: exact signed `update-feed.json` bytes, `Content-Type: application/json; charset=utf-8`; channels are separate paths.
- Asset URL: the directory of the **configured** logical feed URL joined with `assets[].file`; bytes must match `size` and `sha256`. A feed redirect target is never used as the asset base: GitHub, for example, redirects a feed request to a short-lived signed CDN object URL whose derived sibling paths do not exist. Asset requests start from the stable configured directory and follow their own policy-checked redirects.
- URL join rule: `<configured-feed-directory>/<file>`, no absolute URLs in the feed, no query strings, no path normalization beyond a safe relative name. `VerifiedUpdateFeed.FeedUri` is the configured logical URI even after a feed redirect. Asset file names must be safe relative paths without percent escapes, query strings or fragments, and the joined URL must stay within the configured feed directory; feed `version` and `minVersion` reject SemVer build metadata.
- Required transport: HTTPS with certificate validation, bounded response size (feed ≤ 256 KiB; asset bounded by expected `size`), and manual policy-checked redirects (301/302/303/307/308). The default redirect limit is 5 hops (configurable from 0 to 20 in the client). An HTTPS redirect may cross origins, for example from a release feed to a CDN or GitHub asset host; every hop is revalidated. Embedded user-info is rejected, and any redirect from HTTPS to plain HTTP is rejected, even when loopback HTTP is enabled for tests.
- Caching: `latest.json` should be short-lived (`Cache-Control: no-cache` or a few minutes); assets are immutable per version and may be cached for long periods. ETag / If-None-Match is an optimisation only; cached feeds still need signature verification every time.
- Publication is atomic in effect: upload assets first, then the feed; never replace a feed before all referenced assets return the right bytes.
- The release workflow publishes the signed feed and its assets as GitHub Release assets; it does not deploy to an update host. Deployment credentials and hosting are out of scope.

## 5. Client flow and boundaries (CLI check/download; no automatic install)

1. Choose channel from local configuration: the CLI uses `--channel`, else `TSUBASA_UPDATE_CHANNEL`, default `stable`; desktop Settings defaults to `stable` and reads `TSUBASA_UPDATE_CHANNEL`. Reject a channel mismatch between the requested and signed feed. On desktop, a channel other than `stable` requires an explicit `TSUBASA_UPDATE_FEED`; reject before any network request when it is missing.
2. Fetch `latest.json` with strict size limit; parse JSON with duplicate-key rejection; verify envelope/signature against the pinned trust set before using any field.
3. Validate schema. Accept a release only when its SemVer `version` is greater than the installed version and satisfies `minVersion` gating; reject same/older versions and build metadata. Downgrades require a separate explicit action and are not covered by this feed contract.
4. Select assets for the local platform. CLI and desktop are separate `kind`s; the CLI can verify and stage any supported `--asset-kind` when explicitly asked, while desktop Settings only requests the `desktop` asset for its own platform. Android has one APK asset with manual installation and no in-app update path.
5. CLI `update download` and desktop **Download and stage** download into a private staging directory and enforce the exact byte count and SHA-256 while streaming. They persist non-secret state and never execute, unpack, or install the file. After a verified stage, desktop Settings shows the archive's local path and may open its containing folder; it does not pass the archive to a shell for execution. A check stops before downloading.
   Staging transaction: each attempt downloads to a unique asset filename and writes a temporary state descriptor. It publishes that asset without overwriting the previous one, then replaces `state.json` as the commit point. Failure or cancellation before commit removes only the attempt's files and leaves the old state and asset intact. After commit, deletion of the superseded asset is best-effort; an unreferenced leftover can remain after a lock failure or crash. `UpdateStagingStore.Remove` re-reads `state.json` and requires the current entry to identify the same asset file, digest, size, source URI, timestamp, and variant as the supplied handle. Removing a superseded handle is a no-op returning false, so it cannot erase a newer state or orphan its asset. Concurrent downloads to the same staging entry are not serialized.
6. Not implemented: automatic installation or handoff. Windows, macOS, Linux, Android, and iOS updates are installed manually from a release. Desktop Settings provides only the user-triggered check and verified staging flow; mobile has no update UI, and no client has a startup check, background polling, or rollback. A verified staged file is not an installed update.

Rollout remains a separate mechanism for the Linux CLI/server:
`rollout-manifest-linux-x64.json` in this bundle is the existing
`tsubasa.release-manifest` v1 contract (verified by
`ReleaseManifestVerifier` and `scripts/release/rollout_manifest.py`). It uses
the same canonical JSON and signature envelope but **not** the feed schema;
`Rollout` must not be asked to parse `update-feed.json`.

## 6. Producer and tooling

Producer and tooling in this scope:

- `scripts/release/update_feed.py` — build/sign/check CLI (`sign`, `check`).
- `scripts/release/release_schema.py`, `canonical_json.py`, `signing.py`, `p256.py` — stdlib-only validation, canonicalization and ECDSA; copies ship in `release-tools-<version>.zip` for offline verification.
- `.github/workflows/release.yml` — publishes the signed feed, public key, Rollout manifest and release bundle as GitHub Release assets. It does not deploy to an update host.
- Rollout C# code (`ReleaseManifestVerifier`, `ReleaseTrustStore`, `ReleaseManifestJson`) — verifies `rollout-manifest-linux-x64.json`; its parser accepts only the Rollout schema and must not be asked to parse `update-feed.json`.

Client library and CLI in the repository (`src/TsubasaSharp.Update`, net11.0; referenced by the CLI `update` command and the desktop-only Avalonia adapter, not by mobile builds):

- `UpdateFeedVerifier.Verify(json, UpdateTrustStore, feedUri, ...)` verifies the signature and schema through `UpdateFeedJson` / `UpdateFeedValidation`.
- `UpdateTrustStore` / `UpdateVerificationKey.Parse(keyId, publicKeyPem)` hold explicitly trusted keys. `UpdateTrustStore.Default` pins only key id `tsubasa-demo-2026` (demo public key; no private key is checked in).
- `UpdateChecker`, `UpdateDownloader`, `UpdateStagingStore`, `UpdateHttpFetcher` and `UpdatePlatforms` cover checking, HTTPS download, staging and platform/asset selection. `IUpdateInstaller` is only an interface: there is no concrete installer or handoff.
- `UpdateWorkflow` and the CLI `update check|download` commands connect discovery, signature verification, download, hash verification, and staging. The CLI selects its trust store from `--public-key`/`--key-id` or the paired environment variables, falling back to the embedded demo key only when none are supplied. On desktop, `AvaloniaUpdateService` implements `IUpdateService` over `UpdateWorkflow` for Settings: it defaults to the latest official GitHub Release `update-feed.json` (stable channel, desktop-kind asset), reads `TSUBASA_UPDATE_FEED`/`TSUBASA_UPDATE_CHANNEL` as overrides, accepts only `UpdateTrustStore.Default`, and exposes no custom trust-key input. Construction performs no network I/O. A non-stable channel without an explicit feed is rejected before network I/O; after a successful stage the Settings card exposes the verified archive path and can open its containing folder without executing it. Asset file links are resolved from the configured logical feed URL, never from a redirect target.
- Limits enforced by `UpdateLimits`: feed 256 KiB, 128 assets, 16 KiB notes, 256-character relative path, 512 MiB per downloaded asset. The Python schema allows a larger integer range by itself; the C# client is stricter.
- `scripts/release/dotnet_interop.py` exercises this integration locally against the actual C# projects and passes (both signed documents verify, canonical payload SHA-256 values match, tampered copies are rejected).

Not present in the current client or front ends:

- No update check on startup, background polling, user-selectable channel in the GUI, installer handoff, rollback, or update telemetry exists. Only an explicit CLI invocation or user click in desktop Settings runs `TsubasaSharp.Update`. A passing verifier is not an auto-updater.
- **Trust-anchor mismatch:** standard CI may sign the feed with key id `ephemeral-demo` or a configured `RELEASE_SIGNING_KEY_ID`, while `UpdateTrustStore.Default` trusts only `tsubasa-demo-2026`. Such a feed fails default verification. An operator can explicitly pin a trusted public key and key id on the CLI after obtaining them out of band (for example from the release bundle's `release-signing-public.pem` and trusted release notes); the feed never supplies its own trust key. No production release public key is trusted automatically, and there is no trust-on-first-use shortcut.
- No production release public key is checked in; no real HTTPS endpoint is hosted or configured; no publisher/deployment job exists; no Android in-app updater or key-rotation runbook exists.
- The CI feed signs `commit`; the library's assets list carries relative names and per-asset hashes, but no end-to-end app download/install test exists.

Current front-end boundaries:

- Desktop Settings has a user-triggered Updates card for checking the official feed and staging a verified desktop archive, with an environment override and the built-in demo trust store only. Mobile builds have no update UI. There is no startup or background check and no GUI field for a caller-owned trust key or feed URI; the CLI public-key flags are not a background trust mechanism.
- No concrete installer handoff, rollback, or automatic staging cleanup exists. A verified staged file is not an installed update; installation is manual.
- The repository contains no production HTTPS update endpoint, hosting-credential publisher job, or Android in-app updater/key-rotation runbook. Publication is an operator/external responsibility.

## 7. Commands

From a repository checkout:

```sh
python3 scripts/release/update_feed.py check \
  --feed update-feed.json --public-key release-signing-public.pem \
  --assets-dir . --require-platforms windows,linux,macos,android

# sign an unsigned feed using a private key that is already in an env var
RELEASE_SIGNING_KEY_PEM=... RELEASE_SIGNING_KEY_ID=stable-2026 \
  python3 scripts/release/update_feed.py sign --input unsigned-feed.json --output update-feed.json \
  --public-key-out release-signing-public.pem
```

From an extracted `release-tools-<version>.zip` the same commands are
`python3 update_feed.py ...` and `python3 rollout_manifest.py ...`. `check` never reads a public key
from the feed; the caller supplies the trusted key file explicitly.

On a client machine, after obtaining the release public key through a trusted
channel, verify or stage an update (no URL is built in):

```sh
tsubasa-sharp update check --feed https://updates.example.com/tsubasa-sharp/stable/latest.json \
  --public-key release-signing-public.pem --key-id stable-2026 --json
tsubasa-sharp update download --feed https://updates.example.com/tsubasa-sharp/stable/latest.json \
  --public-key release-signing-public.pem --key-id stable-2026 --json
```

Use `TSUBASA_UPDATE_PUBLIC_KEY` (a file path) and `TSUBASA_UPDATE_KEY_ID` instead
of the two flags when appropriate. The flags override the environment. Without
either pair, verification uses only the embedded demo key. `download` stages the
verified asset and still does not install or run it.
