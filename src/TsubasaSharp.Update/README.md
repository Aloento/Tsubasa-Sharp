# TsubasaSharp.Update

Client auto-update foundation: verify a signed `tsubasa.update-feed` v1 document, decide whether an update is available, download an asset into a private staging store with a streaming SHA-256 check, and hand a safe descriptor to a future platform installer. **Nothing in this library executes, extracts, elevates or replaces files.**

Target: `net11.0`, no package references, `IsAotCompatible`/`IsTrimmable` with AOT and trim analyzers enabled. Wired into the solution and the CLI (see [Wiring](#wiring)).

## Build and test

```powershell
dotnet build src/TsubasaSharp.Update/TsubasaSharp.Update.csproj -c Release -v:minimal
dotnet test tests/TsubasaSharp.Update.Tests/TsubasaSharp.Update.Tests.csproj -c Release -v:minimal
dotnet test tests/TsubasaSharp.Protocol.Tests/TsubasaSharp.Protocol.Tests.csproj -c Release -v:minimal --filter FullyQualifiedName~UpdateCommandTests
```

Verified test result (Release, `net11.0`, Windows): **89 passed, 0 failed, 0 skipped** in `TsubasaSharp.Update.Tests`, and **11 passed, 0 failed, 0 skipped** in the filtered `UpdateCommandTests` (real CLI host dispatch included). Tests include a feed signed by the repository's Python release signer (`scripts/release/update_feed.py`) with an ephemeral P-256 key and compare its canonical bytes byte-for-byte. No private key is written to the repository.

## Trust

`UpdateTrustStore.Default` contains exactly one key:

- keyId `tsubasa-demo-2026`
- P-256 SPKI PEM:

```pem
-----BEGIN PUBLIC KEY-----
MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE17wH6Y4TZj36MTM2emdd0B6j9Fw9
potPQ8uWTZH4EZBP1kAaYAIPAPXoyBZlUUmxLY974uLZlc4c1NDfO7bAlw==
-----END PUBLIC KEY-----
```

The demo public key is not a secret. The matching private key is **never** committed, embedded, logged or accepted from the feed; release CI must supply it only to the Python signer. For tests, inject another trust store with `UpdateVerificationKey.FromKey(keyId, ecdsa)` or `UpdateVerificationKey.Parse(keyId, publicPem)` and `new UpdateTrustStore([key])`; `UpdateCheckerOptions.TrustStore` and `UpdateFeedVerifier.Verify(..., trustStore, ...)` accept it. Production UI should replace the demo trust store when the real packaging key is chosen.

Signing is owned by `scripts/release/update_feed.py` (Python; `sign` and `check` subcommands — run its `--help` for current arguments). `tools/ReleaseSigner` was intentionally not added; there is one canonical signer and this library is the verifier. The .NET canonicalizer reproduces Python's bytes; the two implementations are covered by a cross-language fixture.

## Feed contract: `tsubasa.update-feed` v1

The whole document is at most **256 KiB** of strict UTF-8 JSON. Duplicate property names in any object, comments, trailing commas, BOM and trailing data are rejected. Unknown properties are rejected at every defined object. JSON numbers in signed content must be integers representable in signed 64-bit (all contract fields are bounded well below 2^53); floating point, NaN and Infinity are rejected.

Top-level object (required unless marked optional):

| Property | Type / rule |
|---|---|
| `schema` | exactly `tsubasa.update-feed` |
| `schemaVersion` | integer `1` |
| `channel` | `^[a-z0-9][a-z0-9-]{0,31}$` |
| `version` | release version, SemVer 2.0.0, at most 64 chars |
| `commit` | `^[0-9a-f]{7,40}$` |
| `publishedAt`, `generatedAt` | UTC timestamp `yyyy-MM-ddTHH:mm:ss` + optional 1–7 fractional digits + `Z` or `+00:00` |
| `minVersion` | optional SemVer; must be `<= version` |
| `releaseNotes` | optional string, at most 16,384 chars; no control chars below `0x20` except CR/LF/TAB and none in `0x7F..0x9F` |
| `assets` | 1–128 assets, objects described below |
| `signature` | envelope described below |

There is **one top-level `version`**; every asset in a feed describes that release. An asset has no `version` field. The unique slot is `(platform, kind, rid)` for desktop and `(platform, kind, ordered abis)` for Android, so a feed cannot contain two versions of the same slot. `UpdateChecker` compares the verified top-level `version` with the current version using semantic-version precedence (numeric major/minor/patch, then prerelease rules; build metadata ignored; `1.10.0 > 1.9.0`). It does not fetch or merge multiple feeds.

### Asset

| Property | Type / rule |
|---|---|
| `platform` | `windows`, `linux`, `macos`, or `android` |
| `kind` | `installer`, `cli`, `desktop`, or `apk` (`apk` only for `android`) |
| `file` | canonical relative forward-slash path, 1–256 chars: no `\\` or `:`, no leading/trailing `/`, no control chars or `0x7F`; no empty/`.`/`..` segments; segments may not end in a space or dot; the part before the first `.` may not be a Windows device name (`CON`, `PRN`, `AUX`, `NUL`, `COM1`–`COM9`, `LPT1`–`LPT9`); file names unique within the feed |
| `sha256` | exactly 64 lowercase hex digits |
| `size` | integer `0..9007199254740991` (v1 contract allows 0) |
| `rid` | non-Android: required, `^[a-z0-9](?:[a-z0-9.-]{0,62}[a-z0-9])?$`; Android: forbidden |
| `abis` | Android: required, unique array of 1–8 items matching `^[a-z0-9][a-z0-9_-]{0,31}$`; non-Android: forbidden |

`file` is informational; the download URL used by `UpdateDownloader` is derived from the verified asset `file` resolved against the signed feed URL. A relative asset URL must stay HTTPS; a signed feed served over HTTPS cannot contain a plain-HTTP asset URL. The downloader never uses feed text as a filesystem path: the staged asset receives a sanitized basename of the download URI (see [Staging](#staging)).

### Signature envelope

```json
"signature": {
  "algorithm": "ecdsa-p256-sha256",
  "keyId": "tsubasa-demo-2026",
  "value": "<standard base64 of exactly 64 bytes>"
}
```

- Exactly these three properties; `algorithm` must be exactly `ecdsa-p256-sha256`; `keyId` matches `^[A-Za-z0-9][A-Za-z0-9._:-]{0,63}$` and must exist in the trust store.
- `value` is canonical standard base64 decoding to exactly **64 bytes**: ECDSA P-256 / SHA-256, IEEE P1363 fixed-field `r || s` (two 32-byte big-endian integers), **not** ASN.1 DER.
- The signed payload is the canonical JSON of the entire feed object **with the top-level `signature` property removed** (a `signature` property inside a nested object is not removed; unknown top-level/nested properties are anyway rejected by schema validation). Verification is performed before trusting `version`, `file`, URLs, hashes, notes or any other field; semantic/schema errors after a valid signature are still errors.

### Canonicalization (must match `scripts/release/canonical_json.py`)

1. Parse strict JSON; every object must have unique property names. Integer number tokens only; decode strings to Unicode scalar values.
2. Remove the top-level `signature` property from the root object.
3. Recursively sort object properties by Unicode **code point** (the same order as Python `sort_keys=True`; this is not UTF-16 code-unit order). Array element order is preserved.
4. Emit compact UTF-8 with no whitespace: `,` and `:` separators, no trailing newline. Booleans/null are `true`/`false`/`null`; integers in decimal.
5. Strings: `"` and `\` are escaped as `\"` and `\\`; backspace, form feed, newline, carriage return and tab use `\b`, `\f`, `\n`, `\r`, `\t`; other C0 controls use lowercase `\u00xx`. `/` is not escaped. Non-ASCII scalars are emitted as raw UTF-8, not `\u` escapes (including line separators and private-use/emoji code points); lone surrogates are rejected.

Equivalently the signed bytes are Python:

```python
json.dumps(payload, ensure_ascii=False, sort_keys=True, separators=(",", ":")).encode("utf-8")
```

`UpdateFeedJson.CanonicalizePayload(root)` produces these bytes and `UpdateFeedVerifier.Verify(...)` returns them as `VerifiedUpdateFeed.CanonicalPayload` after checking the signature.

## Checking

```csharp
using TsubasaSharp.Update;

using var checker = new UpdateChecker(new UpdateCheckerOptions
{
    FeedUri = new Uri("https://updates.example.test/stable/latest.json"),
    // CurrentVersion, Platform, RuntimeIdentifier, AndroidAbis and TrustStore are optional:
    // defaults are assembly/product version, RuntimeInformation platform/RID/ABIs and the embedded demo store.
    AssetKind = UpdateAssetKind.Cli, // UI may leave this null and accept the preference order.
});

UpdateCheckResult check = await checker.CheckAsync(cancellationToken);
if (check.Status == UpdateCheckStatus.Available)
{
    VerifiedUpdateFeed feed = check.Feed!;
    VerifiedUpdateAsset asset = check.Asset!;
    // feed.Version, feed.ReleaseNotes, asset.File, asset.SizeBytes, asset.Sha256 are verified.
}
```

`Status`: `Available`, `UpToDate`, `NoReleaseForPlatform` (feed is valid but has no asset matching platform/RID or ABI/kind) or `Error`. `Error` carries a category in `Error` and a fixed, sanitized `Message`; raw HTTP bodies, HTML, exception text, URLs with credentials and signatures are never included. `MinimumVersionNotMet` is reported as `Error`: if `current < feed.minVersion`, the update requires a manual reinstall and is not offered as `Available`.

`UpdateChecker` owns a bounded `HttpClient` using `SocketsHttpHandler` (`AllowAutoRedirect = false`, max 5 individually validated redirects, 15 s request timeout by default, 256 KiB response bound). Every hop must be HTTPS; HTTPS to HTTP downgrade is rejected even when loopback test mode is enabled. Explicit `AllowInsecureLoopbackForTests = true` permits plain HTTP only for loopback URIs (tests only). `FeedFetch` allows injecting a delegate that returns feed bytes; it bypasses the internal HTTP transport but the returned bytes still pass the same verification. Caller cancellation is propagated as `OperationCanceledException`; an internal timeout becomes `Error`/`Timeout`.

Platform/RID/ABI defaults use `RuntimeInformation`. For Android, pass the current ABI list if the default is insufficient. Multiple matching assets for the same platform are allowed across different RIDs, kinds or Android ABI sets (slots must still be unique): with `AssetKind` set only that kind is eligible; otherwise desktop prefers `installer`, `desktop`, `cli`, `apk`, Android prefers `apk`, `installer`, `desktop`, `cli`, taking the first matching asset in feed order within a kind.

## Staging

```csharp
string updatesRoot = Path.Combine(appDataDirectory, "updates");
using var downloader = new UpdateDownloader(updatesRoot);
var progress = new Progress<UpdateDownloadProgress>(p => { /* p.BytesReceived / p.TotalBytes */ });
try
{
    StagedUpdate staged = await downloader.DownloadAsync(feed, asset, progress, cancellationToken);
    // staged.AssetPath is a completed, hash-verified file inside the owner-only updates root.
}
catch (UpdateDownloadException ex)
{
    // ex.Error (UpdateDownloadError) + ex.Message is a fixed sanitized message; safe to show.
}
```

- `updatesRoot` is the caller's app-owned directory. The library creates private subdirectories (Unix `0700`; Windows protected DACL granting only the current user SID) and creates temp files owner-only from the start (Unix `0600`; Windows protected DACL on `CreateNew`).
- Downloads stream to `<asset>.partial` (never the final name), with a manifest `size` bound, `UpdateLimits.MaxAssetBytes` (512 MiB) and `UpdateDownloaderOptions.AbsoluteMaximumBytes` (default and hard ceiling 512 MiB). Declared `Content-Length` over the bound fails before writing; actual bytes are counted independently, so lying or missing lengths are caught. A short body, oversized body, wrong size or wrong SHA-256 removes the temp and state and throws.
- HTTPS is enforced on the asset URL and every redirect; a redirect from HTTPS to HTTP is always rejected, max 5 redirects by default; each request has an overall default 10-minute timeout. `AllowInsecureLoopbackForTests` works only for loopback tests and never permits downgrade redirects.
- After a successful stream and SHA-256 match, the file is flushed and atomically moved (`Move` with overwrite) to its final staging path. State JSON is written atomically to `state.json` via a private `state.json.tmp` temp and rename. On failure, caller cancellation (propagated `OperationCanceledException`), or timeout, temp files and any new state are cleaned up. A retry cleans stale temp files and replaces state.
- State schema is non-secret: `{ schema: "tsubasa.update-state", schemaVersion: 1, platform, kind, version, rid (desktop) or abis (Android), url, sha256, sizeBytes, stagedAt, state: "staged", assetFile }` (exact field names are defined by `StagedUpdateStateJson`). Unknown, duplicate or malformed state fields are rejected. `stagedAt` is UTC ISO 8601, from the injectable clock in tests.
- Stored assets are found only from state and only with safe paths inside the private root: `store.GetStagedUpdates(verifyHash: true)` re-hashes each asset and filters out tampered files; `store.FindStagedUpdate(feed, asset, verifyHash: true)` finds the matching staged item; `store.Remove(staged)` deletes it; `store.Prune(TimeSpan? olderThan)` removes staging entries by age (or all when null); `store.CleanupIncomplete(minimumAge)` removes stale `.partial`/state temp files and invalid/incomplete trees left by crashes/restarts. State parsing rejects traversal and asset paths escaping the entry directory.
- Asset final names are sanitized basenames; path separators, `..`, control characters, Windows-reserved device names, collisions with `state.json`, and overlong names are rejected as invalid descriptors. Feed text never becomes an arbitrary path, and the asset `file` field is not used for staging paths.
- Nothing downloaded is executed, extracted, loaded or installed. No archive extraction is performed by this library.

## Product workflow and CLI

`UpdateWorkflow` combines checking and staging with the product rules the CLI needs. It checks the requested
channel after signature/schema verification and hides verified feed metadata on a channel mismatch. `CheckAsync`
returns `UpdateCheckResult`; `StageAsync` returns `UpdateStageResult` with `Outcome`
(`Staged`, `UpToDate`, `NoReleaseForPlatform`, `Error`), the original `Check`, optional `StagedUpdate`,
`DownloadError` and a fixed sanitized `Message`. A download error keeps `Outcome = Error`, reports the download
failure, and leaves the check's unchanged `Feed`/`Asset` fields. Caller cancellation propagates as
`OperationCanceledException`; unexpected failures become `InternalError` without exception text. The workflow
uses `UpdateTrustStore.Default` unless `UpdateWorkflowOptions.TrustStore` is supplied, and the library has no
built-in feed URL or startup network activity.

`UpdateWorkflowOptions` carries `FeedUrl` (or leave it null to get the explicit `FeedNotConfigured` error),
`Channel` (default `stable`), `AssetKind`, `CurrentVersion`, `Platform`, `RuntimeIdentifier`, `AndroidAbis`,
`TrustStore`, optional `FeedFetch`, request/download sizes and timeouts, `UpdatesRoot`, an optional clock, and
`AllowInsecureLoopbackForTests` for tests only. `UpdateWorkflow.OptionsFromEnvironment()` reads only
`TSUBASA_UPDATE_FEED` and `TSUBASA_UPDATE_CHANNEL` (trimmed; default channel `stable`); the CLI applies its own
command-line overrides first. `GetDefaultUpdatesRoot()` uses per-user `LocalApplicationData/TsubasaSharp/updates`.

CLI (implemented in `src/TsubasaSharp.Cli/UpdateCommand.cs`):

```text
tsubasa-sharp update check    [--feed URL] [--channel CHANNEL] [--asset-kind cli|desktop|installer|apk] [--json]
tsubasa-sharp update download [--feed URL] [--channel CHANNEL] [--asset-kind cli|desktop|installer|apk]
                              [--updates-dir DIR] [--json]
tsubasa-sharp update --help
```

- `check` verifies the feed and reports `upToDate`, `available` or `noReleaseForPlatform` without downloading.
- `download` performs the same check, then streams and SHA-256-verifies the selected asset into the private
  staging root. Success reports `staged` with `stagedPath`, `statePath`, hash, size and `stagedAt`; `executed` and
  `installed` are always `false`. An up-to-date or platform-missing result exits 0 with `staged = false` and does
  not fetch the asset. Nothing is executed, extracted, elevated or installed.
- Feed URL comes from `--feed` else `TSUBASA_UPDATE_FEED`; channel from `--channel` else
  `TSUBASA_UPDATE_CHANNEL` else `stable`. Default asset kind is `cli`; desktop platform/RID/ABI detection uses
  `RuntimeInformation`. `--asset-kind installer` on Windows needs an installer asset in the signed feed; an absent
  slot is honestly `noReleaseForPlatform`. Default staging root is `GetDefaultUpdatesRoot()` unless
  `--updates-dir` is given.
- Exit codes: `0` for honest non-error outcomes (check: `upToDate`/`available`/`noReleaseForPlatform`; download:
  `staged`/`upToDate`/`noReleaseForPlatform`), `1` for an error or cancellation, `2` for usage errors. Usage
  errors go to stderr (stdout stays empty); with `--json`, runtime success/error results are one compact JSON
  object on stdout and stderr stays empty for errors. Human success goes to stdout; human errors use stderr with
  `tsubasa-sharp: update: <code>: <message>`.
- JSON schemas: `tsubasa-sharp.update.check` v1 fields `schema`, `v`, `ok`, `status`, `currentVersion`,
  `latestVersion`, `channel`, `platform`, `assetKind`, `asset` (`platform`, `kind`, `file`, `sha256`,
  `sizeBytes`, `rid`, `abis`) or null, `releaseNotes` or null, `error` (`code`, `message`) or null.
  `tsubasa-sharp.update.stage` v1 fields `schema`, `v`, `ok`, `status`, `staged`, `currentVersion`, `version`,
  `channel`, `platform`, `assetKind`, `sha256`, `sizeBytes`, `stagedAt`, `stagedPath`, `statePath`, `executed`,
  `installed`, `error`. Failed checks hide verified notes and assets; a verified `noReleaseForPlatform` may still
  include the release notes. URLs, feed bodies, exception text and secrets are never echoed. Error codes are
  documented in `UpdateCommand.HelpLines` (for example `feedNotConfigured`, `channelMismatch`, `invalidSignature`,
  `hashMismatch`, `cancelled`). Full help is available with `tsubasa-sharp update --help`.
- Output is written with `Utf8JsonWriter` (no reflection serialization) to stay AOT-friendly. Staged paths and
  state paths are absolute paths under the chosen app-owned staging root; callers must treat them as local
  metadata, not something to render from untrusted feed text. Downloaded content is never handed to a shell.

## Installation seam (future UI / platform work)

```csharp
UpdateInstallDescriptor descriptor = staged.CreateInstallDescriptor();
// descriptor carries Platform, Kind, Version, Rid/Abis, DownloadUri, Sha256, SizeBytes,
// StagedAt and absolute AssetPath; it is a non-executing value object.

public sealed class WindowsUpdateInstaller : IUpdateInstaller
{
    public UpdatePlatform Platform => UpdatePlatform.Windows;
    public UpdateInstallPlan CreatePlan(UpdateInstallDescriptor descriptor, UpdateInstallOptions options)
    {
        // Pure: verify descriptor.Platform == Platform, re-check AssetPath is under the app's
        // private updates root, and choose app-defined extraction/command policy.
        // Do not pass feed text into a shell/command line.
        return new UpdateInstallPlan
        {
            Descriptor = descriptor,
            ExtractionDirectory = options.ExtractionDirectory,
            ExtractedEntryPoint = null,
            InstallCommand = [], // app-defined only
            Instructions = "Review and confirm the install before continuing.",
        };
    }
    public Task InstallAsync(UpdateInstallPlan plan, CancellationToken cancellationToken)
        => throw new NotSupportedException("Platform handoff is not implemented in this foundation.");
}
```

`IUpdateInstaller` is the seam: `CreatePlan` must be pure and reject wrong-platform/foreign descriptors; `InstallAsync` is the only method that may hand off to an OS installer after explicit user confirmation and any required elevation. `UpdateInstallPlan` is plain data for the UI: `Descriptor`, `ExtractionDirectory`, optional `ExtractedEntryPoint`, an app-selected `InstallCommand` argument list (never derived from feed text) and `Instructions` (never untrusted feed text). **No concrete installer is provided and no fake OS replacement exists.** The future installer should re-verify the staged file hash and path before use, extract archives with traversal-safe code if needed, and handle pending-file replacement/restart itself.

## Wiring

Wiring now in place:

1. `src/TsubasaSharp.Update/TsubasaSharp.Update.csproj` and `tests/TsubasaSharp.Update.Tests/TsubasaSharp.Update.Tests.csproj` are in `TsubasaSharp.slnx` (added by the lead).
2. `src/TsubasaSharp.Cli/TsubasaSharp.Cli.csproj` has the `TsubasaSharp.Update` project reference; `Program.cs` dispatches the `update` verb to `UpdateCommand.RunAsync` with Ctrl+C cancellation; `CommandLine.cs` lists the verb and short guidance in general help. `UpdateCommand.cs` implements `update check` and `update download` with the schemas, exit codes and sanitization described above.
3. Desktop UI integration is not present yet. A future UI should call `UpdateWorkflow.CheckAsync`/`StageAsync` only from an explicit user action (no startup check), show the verified version/notes or the honest error, show staging paths after download, and never imply installation. Pass its own trusted `UpdateWorkflowOptions.FeedUrl`/`TrustStore`; do not bake a test fixture or trust store override into production. Handle `OperationCanceledException` as cancellation and use only the fixed error/message already sanitized by the workflow.
4. UI should not call `IUpdateInstaller.InstallAsync` unless a real platform implementation has been reviewed and the user confirms; this foundation intentionally does not self-replace. No exit code or CLI message claims installation occurred.

## Tests

`tests/TsubasaSharp.Update.Tests` uses xUnit (central package versions; no new NuGet dependencies) and only ephemeral P-256 keys/example.test URLs (privacy-safe fixtures). Coverage:

- `FeedVerificationTests`: Python-signed fixture verification, canonical byte equality and demo-key check; code-point key sorting and Unicode/escape canonicalization; tampered fields/signature, wrong/unknown key, unsupported algorithm, strict envelope, duplicate/unknown/missing properties, malformed/BOM JSON, digest/URI checks, trust-store rejection.
- `UpdateCheckerTests`: available/up-to-date/error/no-release statuses, semantic version ordering (`1.10.0 > 1.9.0`), prereleases, platform/RID/kind/Android ABI matching, minimum-version rejection, invalid current version without network access, sanitized HTTP/tamper failures, declared and chunked oversized feeds, redirect-downgrade rejection, HTTPS redirect final URI and redirect limit, insecure initial URI policy and explicit loopback test opt-in, injected fetch delegate, timeout vs caller cancellation.
- `UpdateDownloaderTests`: successful staging with state JSON/documentation fields/progress; hash mismatch; declared/actual/chunked size limits; absolute-cap rejection before network; foreign asset rejection; caller cancellation cleanup; timeout cleanup; retry cleanup; downgrade rejection and allowed HTTPS redirect; loopback opt-in.
- `StagingAndMiscTests`: SemVer precedence/invalid input, product-version fallback, platform helpers, state listing order and pruning, hash-verification filtering, tampered state/path-traversal rejection, external forged descriptor removal refusal, incomplete-tree cleanup, sanitized asset filenames, inert installer seam and Android descriptor.
- `UpdateWorkflowTests`: workflow-level signed check and stage, channel mismatch rejection without asset fetch, invalid/missing configuration without network or echoed secrets, sanitized unexpected failures, up-to-date and no-release outcomes, hash mismatch cleanup, caller cancellation cleanup, pre-cancelled token propagation.
- `tests/TsubasaSharp.Protocol.Tests/UpdateCommandTests.cs`: JSON and human CLI contracts, up-to-date/no-release exit 0, tampered signature and sanitized error output, environment and CLI precedence, channel mismatch/missing feed/credential URL/invalid channel, usage and help without argument leaks, staged file/state/path output, hash mismatch, traversal-safe feed names, caller cancellation, and real `TsubasaSharp.Cli` host dispatch of `update --help`/missing-feed error.

Fixtures live under `tests/TsubasaSharp.Update.Tests/Fixtures/` (`python-signed-feed.json`, `python-signed-public.pem`, `python-signed-canonical.json`, `generate_python_feed_fixture.py`); the generator uses `scripts/release` and writes no private key. The signed fixture's key is an ephemeral test key, unrelated to the embedded demo key.

## Non-goals in v1

Multi-feed merging, incremental/delta updates, archive extraction, signature revocation/expiry policy beyond keyId lookup, platform installation, GUI integration, automatic installation, and a separate `tools/ReleaseSigner` executable. Signing stays in `scripts/release`; verification in this library must stay byte-compatible with it. Channel selection is limited to checking that the verified feed matches the requested channel; there is no built-in published feed URL and no startup network activity.
