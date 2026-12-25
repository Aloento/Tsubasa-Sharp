# TsubasaSharp.Rollout

Offline, AOT-friendly release verification and transactional upgrade/rollback orchestration for Tsubasa Sharp.
The library is self-contained (BCL only, no extra NuGet packages) and does not depend on the CLI. It is wired into the
CLI (`upgrade`, `rollback` and `rollout` commands) and the shipped `SystemdRolloutPlatform`. All adapter checks use an
injected runner or platform; no real systemd host was exercised in this round. This document describes the contract.

## What it does

- Verifies versioned, ECDSA P-256 signed release manifests **before** trusting any manifest field.
- Checks the exact SHA-256 of a local `.tar.gz`/`.tgz`/`.zip` artifact and extracts it safely into staging.
- Backs up the active payload and rollout ledger, drains/stops the service through an injected platform seam, switches
  the active-release pointer (the rollout ledger is replaced atomically; the optional active symlink is atomic on Unix and
  uses the documented Windows fallback), starts the new release and health-checks it.
- On any failure after the drain, restores the previous payload from backup, restarts it and health-checks it, returning a
  structured result that says whether the rollback worked.
- Records in-flight transactions in a journal so an interrupted operation is rolled back by `RecoverAsync` or automatically
  before the next upgrade/rollback.
- Bootstraps an empty layout from an existing installed payload directory (`BootstrapAsync`) under the same lock, ledger
  and release identity rules; no signed manifest is involved in that first step.
- Keeps bounded release/backup directories and cleans `staging/`.
- Ships a compact `SystemdRolloutPlatform` adapter (with optional `ActiveSymlinkPath` switching before start: single
  rename(2) on Unix; a remove-and-move fallback with restore on Windows) and a
  plain `IRolloutPlatform`/`IRolloutCommandRunner` seam.

## On-disk layout

All locations derive from the injected root (`new RolloutLayout(rootDirectory)`):

| Path | Purpose |
| --- | --- |
| `state.json` | Atomic active-release pointer **and** ledger (active/previous ids, versions, digests, backup id, generation, pending transaction id). Replaced by write-temp+fsync+rename. |
| `transaction.json` | Journal of a transaction between drain and commit. Present only while a transaction is in flight or awaiting recovery. |
| `releases/<releaseId>/` | Extracted payload directories. `releaseId` is the SemVer text (without build metadata) plus the first 12 hex characters of the SHA-256 that identifies the release: the artifact SHA-256 for upgrades, or the payload digest for a bootstrapped release (see `BootstrapAsync`). |
| `backups/<backupId>/` | Known-good copy of a previously active payload (`payload/`), its `backup.json` metadata (including a payload digest) and a copy of the ledger as `state.json`. |
| `staging/` | Temporary extraction, restore, backup and atomic-write files; cleared at the start and end of every operation while holding the lock. |
| `.rollout.lock` | Exclusive lock file used to serialize operations across orchestrator instances/processes. |

**The rollout ledger pointer switch is atomic** (`state.json`), not a directory/symlink swap: the new payload is already fully extracted in
`releases/<releaseId>/` and `state.json` is replaced atomically (same filesystem). The active payload directory of a release
is `<root>/releases/<state.activeReleaseId>`.

A service must therefore resolve the pointer. Typical options, left to the CLI/installer:

1. Use the `IRolloutPlatform` callbacks to start processes from `context.Target.PayloadDirectory` directly.
2. Give systemd a stable launcher that reads `state.json`, resolves `activeReleaseId` and execs
   `releases/<activeReleaseId>/<ExecutableRelativePath>`.
3. Let `SystemdRolloutPlatform` re-point a stable symlink through `SystemdRolloutOptions.ActiveSymlinkPath` (single rename on Unix; Windows fallback below)
   immediately before `systemctl start` (a rollback restart points it back at the previous release), or rewrite a systemd
   drop-in in a custom `IRolloutPlatform.StartAsync`.

The root, release directories, state file and staging directory must be on the same filesystem for the rename to be atomic.
The library does not provide the launcher or unit management.
`BootstrapAsync` uses the same active pointer and release naming, and `SystemdRolloutPlatform.StartAsync` can update an
optional stable symlink (`SystemdRolloutOptions.ActiveSymlinkPath`) before starting the unit; neither replaces the ledger
as the source of truth.

## Trust model

### Manifest

Schema id `tsubasa.release-manifest`, schema version `1`. Example signed document:

```json
{
  "schema": "tsubasa.release-manifest",
  "schemaVersion": 1,
  "version": "1.2.0",
  "runtimeIdentifier": "linux-x64",
  "artifact": "tsubasa-sharp-1.2.0-linux-x64.tar.gz",
  "sha256": "<64 lowercase hex>",
  "minVersion": "1.0.0",
  "releaseNotes": "Operator-facing, non-secret notes.",
  "publishedAt": "2026-12-25T00:00:00.0000000Z",
  "signature": {
    "algorithm": "ecdsa-p256-sha256",
    "keyId": "release-2026",
    "value": "<base64 of the 64-byte IEEE P1363 signature>"
  }
}
```

- `version`/`minVersion` are strict SemVer 2.0.0. `minVersion` (optional) is the minimum installed version from which an
  upgrade may be applied; it is enforced against the active ledger version. Downgrades and same-version/different-artifact
  attempts are rejected by `UpgradeAsync` (use `RollbackAsync` for a retained previous release).
- `runtimeIdentifier` must equal `RolloutOptions.RuntimeIdentifier` and match `[a-z0-9]+([.-][a-z0-9]+)*`.
- `artifact` is a canonical relative forward-slash path (no traversal, drive, backslash, control characters, trailing dots or
  spaces, Windows reserved device names) ending in `.tar.gz`, `.tgz` or `.zip`. It is resolved inside the injected
  `ArtifactDirectory`.
- `sha256` is exactly 64 lowercase hex characters and must match the artifact bytes.
- `publishedAt` must be an ISO 8601 UTC timestamp ending in `Z` (optional `+00:00`). `releaseNotes` is optional, at most
  16,384 characters, and must not contain secrets (only control characters are rejected except tab/newline/carriage return).
- **Signature scope:** ECDSA P-256 with SHA-256 over the canonical UTF-8 manifest bytes with the top-level `signature`
  property removed. Canonical form: no insignificant whitespace, object properties sorted by ordinal key (recursively),
  arrays in order, integers normalized, UTF-8 with deterministic escaping. Reformatting or reordering JSON properties
  therefore does not break a valid signature. The `keyId`/`algorithm` fields select/identify the verification method and are
  validated against the fixed algorithm and the injected trust store.
- **Verification order:** size limit → JSON parse → exact top-level property set (unknown/missing/duplicate properties are
  rejected, as are duplicates inside `signature`) → signature envelope/algorithm/base64 shape → key lookup → canonicalize →
  ECDSA verify → only then parse and validate field values. Any failure throws `ReleaseManifestException` with a
  `ReleaseManifestError` (`Malformed`, `TooLarge`, `MissingProperty`, `UnknownProperty`, `DuplicateProperty`,
  `UnsupportedSchema`, `UnsupportedAlgorithm`, `UnknownKey`, `InvalidSignature`, `InvalidField`).
- **Keys:** `ReleaseVerificationKey` is constructed from an injected ECDSA P-256 public key (SubjectPublicKeyInfo PEM or DER,
  or `FromKey(keyId, ecdsa)`); keys with other curves/sizes are rejected. `ReleaseTrustStore` holds one or more uniquely named
  keys, so key rotation is just a store containing both keys. There are no embedded keys, certificates, revocation lists or
  expiry checks.
- **Signer:** `ReleaseManifestSigner(ecdsa, keyId).Sign(manifest)` validates the manifest and returns the signed JSON (with
  `CreateVerificationKey()` for convenience). It never generates, loads or persists private keys; test code generates
  ephemeral P-256 keys in memory. Production tooling must supply its own private key from its own secure storage.

### Artifact extraction

`ReleaseArchiveExtractor.Extract(artifactPath, expectedSha256, destinationDirectory, limits, ct)`:

1. Opens the artifact, computes SHA-256 and compares it with the expected digest (constant-time) **before** creating the
   destination or reading the archive. Hashing and extraction use the same open file handle.
2. Detects the format from magic bytes and requires the file extension to agree (`.zip` ↔ zip, `.tar.gz`/`.tgz` ↔ gzip tar).
3. Extracts only regular files and directories. Rejected: absolute paths, `..`/`.` segments, empty segments, backslashes,
   drive letters/colons, control characters, non-portable characters, trailing dots/spaces, Windows reserved device names,
   duplicate or conflicting entries, zip symlink/special external attributes, tar symlinks, hard links, devices, FIFOs and any
   other non-regular entry type. Resolved paths are verified to stay below the destination root.
4. Enforces `ReleaseArchiveLimits`: `MaxEntries` (default 10,000), `MaxEntryBytes` (default 256 MiB), `MaxTotalBytes`
   (default 1 GiB) and `MaxPathLength` (default 512) on declared **and** actually written sizes. Destination is removed on
   failure.
5. The destination must not exist. The orchestrator extracts into `staging/`, verifies every `RequiredPayloadFiles` entry is
   present as a file, then renames the directory to `releases/<releaseId>`.

`ReleaseArtifactError` distinguishes `ArtifactNotFound`, `ArtifactUnreadable`, `HashMismatch`, `UnsupportedFormat`,
`FormatMismatch`, `InvalidDestination`, `InvalidEntryPath`, `DisallowedEntryType`, `DuplicateEntry`, `TooManyEntries`,
`EntryTooLarge`, `ArchiveTooLarge`, `CorruptArchive`.

### Bootstrapped payloads

`BootstrapAsync` initializes a clean layout from a payload directory that is already installed on the machine. This is a
trust-root step: it validates paths, links and required files but **does not verify a signed manifest, an artifact hash or an
archive**. The local payload directory selected by the operator is trusted in the same way as the rollout root; anyone who can
write that directory before bootstrap can choose the first payload.

- The version must be strict SemVer 2.0.0 and is stored in canonical form. The payload is copied to `staging/`, scanned
  again, hashed with the library's payload digest (canonical sorted relative paths and per-file SHA-256 values) and
  published as `releases/<releaseId>` with `releaseId = ReleaseIdentity.Create(version, payloadDigest)`.
- `state.json` records that payload digest as `activeSha256`, no previous release/backup and no pending transaction, with an
  incremented generation. Later upgrades back up this payload and verify the backup against those fields, so an upgrade
  followed by a rollback returns to the bootstrapped files.
- Upgrading from a bootstrapped release requires a strictly newer manifest version: a manifest with the same version has an
  artifact SHA-256 that differs from the payload digest, so `UpgradeAsync` returns `VersionConflict`. This is deliberate;
  bootstrapped and manifest artifact digests are different identifiers.
- The installed payload directory must be outside the rollout root (not equal to, inside, or a parent of it), must not be a
  link or reparse point, and must contain no links, junctions or other reparse points. Entries must be files or directories
  with portable relative names; required files must exist as files. Unsupported names or links give `PayloadUnsafe`; missing
  required files give `RequiredPayloadMissing`; other directory problems give `PayloadInvalid`.
- `BootstrapAsync` never calls the platform. Starting the bootstrapped release is the caller's/installer's step (for example
  by calling `SystemdRolloutPlatform.StartAsync` with `Operation = RolloutOperationKind.Bootstrap` and a target built from
  the resulting ledger, which also points `ActiveSymlinkPath` at the release when configured).

### What is trusted, and what is not

- The trusted roots are the **public keys injected into `ReleaseTrustStore`**, the local artifact/manifest files selected by
  the caller, and the rollout root directory. Anyone who can modify the root directory, backups, or the manifest/artifact
  directory, or who can cause the caller to trust their key, is outside this library's protection. There is no protection
  against a local attacker who already has write access to the rollout root or process memory.
- The signature proves knowledge of the private key for the manifest content; it does not by itself prove freshness,
  publisher identity, that the artifact is safe to run, or that release notes are truthful. Archive checks protect the
  extraction step only, not the runtime behaviour of the payload.
- Backups are integrity-checked with an unkeyed payload digest recorded at backup time (plus the ledger snapshot). This
  detects corruption and partial copies, not a malicious actor who can rewrite both payload and metadata in the backup
  directory.
- The state/journal/backup-metadata files are local state, not cryptographically authenticated. A corrupt ledger fails
  closed with `StateCorrupt`; it is never silently reset. A copied or replayed older `state.json` is not detected.

### Limits (explicitly out of scope)

- **No network, transport, download or feed handling** and no TUF/Notary-style metadata: no freshness, expiry, freeze,
  snapshot, key-revocation or rollback protection. Anti-downgrade is limited to the local ledger's SemVer comparison and the
  optional manifest `minVersion` check. Nothing checks that `publishedAt` is recent.
 - **First installation requires `BootstrapAsync` from an already-installed payload directory**: `UpgradeAsync` still
   requires a recorded active release. Bootstrap trusts that local payload (no signature, artifact or archive verification)
   and never calls the platform, so fetching, verifying and starting the initial release remain the installer/CLI's job.
   `RollbackAsync` requires a retained previous release and its backup.
- **No systemd manager, privilege handling, unit installation or security hardening** is built in. `SystemdRolloutPlatform`
  only shells out to an injected runner (default: `systemctl` with an argument list) and calls an optional probe. It does
   not install units, run `daemon-reload`, write unit files or elevate privileges. It resolves the active payload only when
   `ActiveSymlinkPath` is configured (by re-pointing that stable symlink in `StartAsync`); otherwise the unit or launcher must
   resolve the ledger itself.
- **No configuration/data migration or backup**: only the rollout payload directory and rollout ledger are backed up.
  Config schemas, databases and other state are the caller's responsibility.
- **No roll-forward / history browser**: a successful explicit rollback consumes the previous target
  (`previousReleaseId = null`); a second rollback fails with `NoPreviousRelease`. To go forward again, run an upgrade.
  Only one previous release is tracked.
- Not a package manager: no dependency resolution, script hooks or post-install actions beyond `StartAsync` and
  `HealthCheckAsync`.
- No cross-host coordination; the lock file serializes cooperating local processes only and is not a security boundary.
- Archive support is limited to gzip-compressed tar and zip (no plain tar, zstd, xz, 7z, …).
- A process crash or power loss can only be recovered if the filesystem preserves rename ordering/durability across the
  journal, pointer and payload directories; no explicit directory fsync or crash-consistency proof is provided.

## Operations and semantics

### `BootstrapAsync(BootstrapRequest { Version, PayloadDirectory }, ct)`

Initializes an empty layout from an already installed payload directory. It runs under the same in-process semaphore and
exclusive `.rollout.lock` as every other operation (a busy lock gives `Failed`/`Preflight`/`OperationInProgress`).

1. Read the ledger and journal without changing them. A corrupt ledger or journal gives `Failed`/`Preflight`/`StateCorrupt`.
   A valid journal gives `Failed`/`Preflight`/`RecoveryRequired` (run `RecoverAsync` first; bootstrap does not recover
   automatically).
2. If the ledger already has an active release, verify its payload directory and required files still exist. If they do, the
   result is `Operation = Bootstrap`, `Status = AlreadyActive`, `TargetReleaseId`/`TargetVersion` from the existing active
   release, with no files, ledger or platform touched. If they are missing, the result is `Failed` at `Preflight` with
   `ActivePayloadMissing` or `RequiredPayloadMissing`; bootstrap never repairs or overwrites an initialized layout.
3. Validate the requested SemVer version (`InvalidVersion`), resolve the payload directory and require it to exist outside
   the rollout root and not be a link (`PayloadInvalid`/`PayloadUnsafe`). Scan the tree and require the configured
   `RequiredPayloadFiles` (see the trust model above).
4. Check cancellation; copy into `staging/bootstrap-<guid>/`; re-scan and hash the copy; compute `releaseId`; replace any
   unreferenced `releases/<releaseId>` leftover; rename staging to the release directory; write `state.json`; prune. Failures
   map to `Extract`/`ExtractFailed`, `Extract` plus the payload scan code (`PayloadUnsafe`, `RequiredPayloadMissing`),
   `Switch`/`SwitchFailed` or `Commit`/`CommitFailed`. `state.json` is written once, so a failure before that leaves the
   layout uninitialized and removes staging and any partial release. No platform callback is invoked.

Before the ledger write, cancellation throws `OperationCanceledException` (not a `RolloutResult`) after cleaning staging and
any partial release; once the ledger is written the operation is complete. Retrying is idempotent: the next call sees the
valid active ledger and returns `AlreadyActive`.

### `UpgradeAsync(UpgradeRequest { ManifestFilePath, ArtifactDirectory }, ct)`

1. Acquire the in-process semaphore and exclusive `.rollout.lock` (if busy: `Failed`/`Preflight`/`OperationInProgress`).
   Read the ledger (`StateCorrupt` on failure). If `transaction.json` exists, recover it first (`RecoverAsync` logic); a
   failed recovery aborts the request.
2. Read the manifest bounded by `MaxManifestBytes`; verify signature and fields (`Stage.Verify`, `ManifestRejected`, with
   `ManifestError` set). Policy checks: runtime id, recorded active release, SemVer comparison, `minVersion`, active payload
   presence, artifact directory resolution (`Stage.Preflight`).
3. Call `IRolloutPlatform.PreflightAsync` (reject or throw → nothing extracted; `PreflightRejected`/`PreflightFailed`).
4. Extract + validate required payload files into staging, publish to `releases/<releaseId>` (`Stage.Extract`;
   `ArtifactHashMismatch`, `ArtifactFormatUnsupported`, `ArchiveUnsafeEntry`, `ArchiveLimitExceeded`, `ArchiveCorrupt`,
   `RequiredPayloadMissing`, `ExtractFailed`, `ArtifactUnavailable`). The target release directory is removed on later
   pre-activation failures.
5. Copy the active payload and ledger to `backups/<backupId>/` and record its payload digest (`Stage.Backup`, `BackupFailed`).
6. Write `transaction.json` (`Stage.Journal`, `JournalWriteFailed`).
7. Check cancellation, then call `DrainAsync` with the caller token. If it throws or observes cancellation, the library
   attempts to start + health-check the recorded active release again and cleans up the journal/backup/target release only if
   that recovery succeeds. Otherwise the journal is kept for a later `RecoverAsync`.
8. From here on cancellation is **not** observed. Write `state.json` pointing at the new release with
   `pendingTransactionId` set (`Stage.Switch`, `SwitchFailed`). The new state keeps `previousReleaseId` and
   `previousBackupId` so a rollback target exists even before health is known.
9. `StartAsync` then `HealthCheckAsync` for the new release (`StartFailed`, `HealthCheckFailed`).
10. Commit by rewriting `state.json` without `pendingTransactionId`, then delete the journal. A journal-delete failure is a
    warning: the next recovery sees a committed state and finishes cleanup. Then prune old releases/backups and clear staging.
11. Any failure in steps 8–10 triggers automatic repair: payload is restored from the previous-release backup (verified by
    its digest and required files), the pre-transaction ledger snapshot is written back, and the previous release is started
    and health-checked. If all that succeeds the result is `RolledBack` with `Recovery.Outcome = Restored`; if any part
    fails it is `RollbackFailed` with `Recovery.Outcome = Failed` and the journal is left in place for another
    `RecoverAsync` attempt. The original failed stage/code stays in `FailedStage`/`FailureCode`.

Idempotency: if the target version and artifact SHA-256 equal the recorded active release, `UpgradeAsync` returns
`AlreadyActive` without calling the platform or touching the filesystem (after re-verifying the manifest and policy). To
retry after a failure, simply call `UpgradeAsync` again. Recovery after a crash is safe to repeat; if the operation had
already committed, recovery only finishes cleanup.

### `RollbackAsync(ct)`

1. Recover any pending journal first; read the ledger and require `previousReleaseId` plus `previousBackupId`.
   `NoPreviousRelease` or `BackupMissing`/`BackupCorrupt` (backup directory/metadata missing, digest mismatch, required files
   absent, metadata not matching the ledger) fail in `Stage.Preflight` without calling the platform.
2. `PreflightAsync` (target = previous release), back up the currently active release, write the journal, then drain.
3. Copy the previous release from its backup into `releases/<previousId>` (replacing any existing copy; digest-verified), and
   write a pending pointer to it. Because `RollbackAsync` is also a transaction, the previously active release is backed up
   and can be restored if the rollback fails after switching.
4. Start and health-check the previous release; commit a ledger with `activeReleaseId = previousId`, no previous target,
   then remove the journal, the temp backup and the old active release directory, and prune.
5. On a failure after the switch, restore the release that was active before the rollback, start and health-check it, and
   return `RollbackFailed` with `Recovery.Outcome = Restored` (the original release is serving again). If even that fails,
   `RollbackFailed` with `Recovery.Outcome = Failed`. A successful rollback consumes the previous target (see limits).

### Cancellation

- Cancellation before the drain callback starts: preflight/extraction/backup/journal are rolled back locally, `state.json`
  is untouched and `OperationCanceledException` is thrown from `UpgradeAsync` (pre-cancelled token, or cancelled during
  preflight/extraction/backup). The target release, backup and journal from this attempt are removed. If cancellation is
  observed right before `DrainAsync` (after the journal is written), cleanup happens and `OperationCanceledException` is
  thrown as well.
- Cancellation while `DrainAsync` is running: the callback receives the caller token. If it throws
  `OperationCanceledException` and the token is cancelled, the library aborts without switching, tries to restart and
  health-check the recorded active release again, returns `Status = Cancelled` (with `Recovery` describing success or
  failure of that restart), and cleans up only when the restart succeeded. `RollbackAsync` behaves the same way.
- After `DrainAsync` completes, cancellation is deliberately ignored (the library passes `CancellationToken.None` to
  switch/start/health/recovery): the operation runs to a committed or restored end state.
- `RecoverAsync` checks the token before it starts; once a journal is being recovered, service actions ignore cancellation.
- `BootstrapAsync` checks the token during validation and copy, before publishing and before writing the ledger. Cancellation
  throws `OperationCanceledException`, removes staging and any partial release, and leaves the layout uninitialized. Once
  `state.json` is written, bootstrap is complete and cancellation is no longer observed.

### Crash recovery and the journal

The journal contains transaction id, operation (`upgrade`/`rollback`), source/target release ids, the backup id of the
release that was active before the transaction, the pre-transaction ledger snapshot and a timestamp. While a switch is
uncommitted, `state.json.pendingTransactionId` equals the journal transaction id. Recovery (`RecoverAsync`, or automatically
at the start of `UpgradeAsync`/`RollbackAsync`) decides from the ledger:

| Ledger vs journal | Recovery |
| --- | --- |
| `pendingTransactionId == journal.transactionId` | Switch happened but was not committed: restore the source payload from backup, write the pre-transaction ledger snapshot, start + health-check it, clean up, return `Succeeded` with `Recovery.Outcome = Restored`. On failure: `RollbackFailed` + `Recovery.Outcome = Failed`, journal kept. |
| no pending id and `activeReleaseId == targetReleaseId` | Commit already happened; finish cleanup (delete journal, unreferenced backup, prune). |
| no pending id and `activeReleaseId == fromReleaseId` | Crash before the switch (for example during drain): restart + health-check the recorded active release, clean up only on success. |
| anything else | Fail with `StateCorrupt`; manual inspection required. |

`RecoverAsync` with no journal returns `Succeeded` ("No interrupted transaction was found."). With pending state but no
journal it fails `StateCorrupt`. Recovery is intentionally not tied to the caller's cancellation token once it starts acting.

### Bounded retention

- `RolloutOptions.MaxRetainedReleases` (default 3, minimum 2): directories under `releases/` kept after a successful
  operation. Active and previous release directories are never removed; others (newest by directory timestamp) are pruned.
- `RolloutOptions.MaxRetainedBackups` (default 2, minimum 1): directories under `backups/` kept. The backup referenced by
  `state.previousBackupId` for the rollback target is always kept (and counts toward the limit). Older unreferenced backups
  are deleted; a failed delete becomes a warning.
- `staging/` is cleared at the start and end of every operation while the lock is held. Unreferenced release/backup
  directories left by a crash are removed by transaction cleanup or later pruning. Pruning failures never fail an otherwise
  successful operation; they appear in `RolloutResult.Warnings`.

## Result contract

`RolloutResult` fields: `Operation` (`Upgrade`, `Rollback`, `Recover`, `Bootstrap`), `Status`, `FailedStage`, `FailureCode`,
`ManifestError`, `Detail`, `TargetReleaseId`, `TargetVersion`, `State` (ledger as observed when the call returned),
`Recovery` (`RecoveryReport { Outcome: Restored|Failed, ReleaseId, Version, Detail }` or null), `Warnings`, `IsSuccess`.

| Status | Meaning |
| --- | --- |
| `Succeeded` | Target active and healthy (upgrade/rollback); recovery/cleanup completed (operation `Recover`); or bootstrap published the installed payload. |
| `AlreadyActive` | Upgrade target (same version and SHA-256) is already active, or bootstrap found an initialized layout; nothing was overwritten. |
| `Failed` | Failed before activation; active pointer was not switched. `Recovery` may still report a restart of the old release after a drain failure. |
| `RolledBack` | Upgrade failed after the service was drained; previous release restored from backup, started and health-checked successfully. |
| `RollbackFailed` | Upgrade failed and the previous release could not be restored to a healthy state, or an explicit rollback failed (in that case `Recovery` says whether reverting to the previously active release worked). Not a success. |
| `Cancelled` | Cancellation observed before activation; active pointer not switched (see cancellation section). |

`FailedStage` names the step that failed (`Preflight`, `Verify`, `Extract`, `Backup`, `Journal`, `Drain`, `Switch`,
`Start`, `HealthCheck`, `Commit`, `Recovery`). `FailureCode` is a stable enum for programmatic handling; `Detail` is
human-readable and must not be parsed. `GetStateAsync` returns the ledger and throws `RolloutStateException` if it is
malformed.
Bootstrap adds the failure codes `InvalidVersion`, `RecoveryRequired`, `PayloadUnsafe` and `PayloadInvalid`; it uses the
existing `StateCorrupt`, `ActivePayloadMissing`, `RequiredPayloadMissing`, `ExtractFailed`, `SwitchFailed` and `CommitFailed`
codes for the remaining cases described above.

## Platform seam

```csharp
public interface IRolloutPlatform
{
    Task<RolloutPreflightDecision> PreflightAsync(RolloutPreflightContext context, CancellationToken cancellationToken);
    Task DrainAsync(RolloutDrainContext context, CancellationToken cancellationToken);
    Task StartAsync(RolloutStartContext context, CancellationToken cancellationToken);
    Task<RolloutHealthDecision> HealthCheckAsync(RolloutHealthContext context, CancellationToken cancellationToken);
}
```

Contexts carry `Operation`, `Layout`, `Target` (`ReleaseId`, `Version`, `Sha256`, `PayloadDirectory`; for upgrades also the
local `ArtifactPath` and verified manifest), and either `State` (preflight/drain) or `IsRecovery` (start/health).
`DrainAsync` and `StartAsync` must be idempotent: draining when nothing runs succeeds; starting an already-serving release
is not an error. `PreflightAsync` runs before extraction, so for upgrades `Target.PayloadDirectory` does not exist yet;
check the artifact path, disk and service-manager preconditions there. `HealthCheckAsync` returning unhealthy, or
`StartAsync`/`HealthCheckAsync`/preflight callbacks throwing, is treated as failure. The library supplies
`CancellationToken.None` to start/health/recovery callbacks.

### `SystemdRolloutPlatform`

```csharp
var platform = new SystemdRolloutPlatform(
    new SystemdRolloutOptions
    {
        UnitName = "tsubasa-sharp.service",
        ExecutableRelativePath = "tsubasa-sharp",   // payload-relative; validated like RequiredPayloadFiles
        SystemctlPath = "systemctl",                 // default
        CommandTimeout = TimeSpan.FromSeconds(60),   // default
        ActiveSymlinkPath = "/usr/local/lib/tsubasa-sharp/current", // optional; null (default) disables link management
    },
    runner: null,          // IRolloutCommandRunner; null uses ProcessRolloutCommandRunner
    healthProbe: null);    // Func<RolloutHealthContext, CancellationToken, Task<RolloutHealthDecision>>?
```

- `PreflightAsync`: for upgrades requires the artifact file to exist and the root directory to exist; then runs
  `systemctl cat UNIT` and rejects if it fails. It does not check the target payload directory/executable because, by
  design, extraction happens after preflight; the library's `RequiredPayloadFiles` and the extractor cover that.
- `DrainAsync`: `systemctl stop UNIT` (waiting for the stop job is systemd's default; a failing exit code throws).
 - `StartAsync`: when `ActiveSymlinkPath` is set, first validate that `context.Target.PayloadDirectory` is absolute, exists
   and is strictly below `context.Layout.RootDirectory`, and that the link path is not the root and does not overlap the
   ledger, lock, releases, backups or staging paths; the link's parent directory must exist. Then point the link at the
   payload directory (a temporary symbolic link in the same parent renamed over the link path on Unix; on Windows an
   existing directory symlink is removed and the prepared link moved into place, recreating the old link if the move fails,
   so readers can briefly see no active link) and only then run
   `systemctl start UNIT`. A link already aimed at the target is left unchanged; a real directory or file at the link path is
   refused. If pointing the link or `systemctl start` fails, `StartAsync` throws; the orchestrator's automatic rollback then
   calls `StartAsync` for the previous release, which points the link back before starting it. An explicit `RollbackAsync`
   repoints the link the same way. With `ActiveSymlinkPath = null` (default) no link is touched and the existing start
   behaviour is unchanged.
 - `ActiveSymlinkPath` construction: the option must be absolute and not a filesystem root; it is normalized
   (`Path.TrimEndingDirectorySeparator(Path.GetFullPath(...))`) and rejected otherwise. Link switching uses the default
   `SymbolicLinkActiveReleaseLinkSwitcher` (temporary symlink plus rename(2), atomic on POSIX filesystems; Windows uses
   MoveFileEx without replace on a directory symlink, so removal and move are two steps); creating symbolic links and
   privileges are the caller's responsibility, and this mechanism targets Linux/systemd hosts. Serialization is
   provided by the rollout lock while called through the orchestrator.
- `HealthCheckAsync`: `systemctl is-active --quiet UNIT`; if the unit is active and `healthProbe` is provided, the probe
  is called (probe exceptions and unhealthy decisions become `RolloutHealthDecision.Unhealthy`). Without a probe, only
  systemd's active state is checked. For a real network service, supply a probe that performs the application-level local
  handshake/data round-trip required by the release plan.
 - **The unit must resolve the newly active payload itself** unless `ActiveSymlinkPath` is configured. With the option,
   ExecStart can use `<link>/<ExecutableRelativePath>` (for example `/usr/local/lib/tsubasa-sharp/current/tsubasa-sharp`);
   otherwise use a stable launcher that reads `state.json` or a drop-in rewritten in a custom platform's `StartAsync`. The
   adapter does not edit units. The default runner requires `systemctl` on `PATH` and sufficient privileges (normally root or
   an appropriate polkit rule) for `cat`/`stop`/`start`.
- `ProcessRolloutCommandRunner` uses `ProcessStartInfo.ArgumentList` (never a shell), redirects stdout/stderr, kills the
  process tree on cancellation and lets `SystemdRolloutPlatform` turn a command timeout into `TimeoutException`.
  `IRolloutCommandRunner` exists so tests and embedding code can inject a fake or restricted runner.
- All adapter tests use an injected fake runner; nothing in the test suite calls real systemd.

## CLI wiring sketch (implemented in `RolloutCommand.cs`; retained as an integration example)

```csharp
var layout = new RolloutLayout(rootDirectory);
var trust = new ReleaseTrustStore(new ReleaseVerificationKey(keyId, File.ReadAllText(publicKeyPemPath)));
var platform = new SystemdRolloutPlatform(new SystemdRolloutOptions
{
    UnitName = unitName,
    ExecutableRelativePath = executableRelativePath,
    ActiveSymlinkPath = activeSymlinkPath, // optional; null disables link management
}, healthProbe: async (context, ct) => await LocalProbeAsync(context.Target, ct));
var options = new RolloutOptions
{
    RuntimeIdentifier = runtimeIdentifier,
    RequiredPayloadFiles = [executableRelativePath],
};
var orchestrator = new RolloutOrchestrator(layout, platform, trust, options);

// First installation from an already-installed payload directory. This is a local trust-root step: no signed manifest,
// artifact hash or archive is checked. BootstrapAsync does not call the platform.
RolloutResult bootstrapped = await orchestrator.BootstrapAsync(new BootstrapRequest
{
    Version = installedVersion,
    PayloadDirectory = installedPayloadDirectory,
}, cancellationToken);
// Start the bootstrapped release yourself when needed, for example:
// new ReleaseTarget { ReleaseId = bootstrapped.State.ActiveReleaseId!, Version = installedSemVer, Sha256 = bootstrapped.State.ActiveSha256!,
//     PayloadDirectory = layout.GetReleaseDirectory(bootstrapped.State.ActiveReleaseId!) }
// then platform.StartAsync(new RolloutStartContext { Operation = RolloutOperationKind.Bootstrap, Layout = layout, Target = target, IsRecovery = false }, ct).
// With ActiveSymlinkPath set, that StartAsync also points the stable link at the bootstrapped release before systemctl start.

RolloutResult result = await orchestrator.UpgradeAsync(new UpgradeRequest
{
    ManifestFilePath = manifestPath,
    ArtifactDirectory = artifactDirectory,
}, cancellationToken);
// Print Status, FailureCode, Detail, State.ActiveVersion, Recovery.  "rollback": await orchestrator.RollbackAsync(ct).
// Startup/doctor: await orchestrator.RecoverAsync(ct) before starting the service.
```

The caller owns: loading the trusted public key and key id, selecting the runtime id/executable/unit names, configuring
artifact/manifest directories, implementing the application-level health probe, and mapping `RolloutResult` to CLI exit
codes and localized messages.

## Signing helper

```csharp
using var key = LoadPrivateSigningKeyFromYourSecureStorage(); // caller-owned Ecdsa P-256 key
var signer = new ReleaseManifestSigner(key, keyId);
var manifest = new ReleaseManifest
{
    Version = SemanticVersion.Parse("1.2.0"),
    RuntimeIdentifier = "linux-x64",
    ArtifactPath = "tsubasa-sharp-1.2.0-linux-x64.tar.gz",
    Sha256 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(artifactPath))),
    MinVersion = SemanticVersion.Parse("1.0.0"),
    ReleaseNotes = "Non-secret notes.",
    PublishedAt = DateTimeOffset.UtcNow,
};
File.WriteAllText(manifestPath, signer.Sign(manifest));
ReleaseVerificationKey publicKey = signer.CreateVerificationKey();
```

The signer validates the manifest first. Test keys are generated with `ECDsa.Create(ECCurve.NamedCurves.nistP256)` in
memory; no private key material or key fixtures are committed to this repository.

## Build and tests

```bash
dotnet build src/TsubasaSharp.Rollout/TsubasaSharp.Rollout.csproj -c Release
dotnet test tests/TsubasaSharp.Rollout.Tests/TsubasaSharp.Rollout.Tests.csproj -c Release
```

The project enables `IsAotCompatible`, `IsTrimmable`, `EnableAotAnalyzer` and `EnableTrimAnalyzer`, uses only BCL APIs
and manual JSON handling (no reflection-based serialization), and builds with zero warnings in Release. Tests cover SemVer,
manifest signing/verification (tampering, duplicates, key rotation, invalid fields), safe zip/tar.gz extraction (traversal,
links/devices, limits, digest checks), upgrade happy paths, tampered manifests/artifacts, wrong signers, drain failure,
automatic rollback on start/health failure, failed rollback honesty, explicit rollback, missing/corrupt backups, switch
failures, crash recovery via the journal, cancellation before/within/after drain, concurrency locking, retention, state
corruption, bootstrap from an installed payload (including upgrade-then-rollback, refusal to overwrite an initialized or
corrupt layout, unsafe names, links and missing required files) and the systemd adapter with an injected command runner and
link-switcher seam (ordering, repointing on rollback, failed link switch). Bootstrap link fixtures use NTFS junctions on
Windows and symbolic links on Unix; real-symbolic-link assertions return without failing when the host refuses link
creation. All tests use temporary directories and in-memory keys; no real OS services are invoked.
