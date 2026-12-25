# Uninstall, cleanup, and recovery

> Last updated: 2026-12-25 · Baseline `ae7c4c0` · Status: Linux server packaging includes uninstall and signed rollout commands (not OS-executed here); no Windows/macOS uninstaller or published installer; manual source-preview cleanup below

[简体中文](../zh-CN/uninstall-recovery.md) · **English**

## What exists and what does not

No formal desktop or mobile installer or signed public download has been published. The committed `packaging/linux/` slice contains a server `install.sh` and `uninstall.sh`, a hardened systemd unit, and signed rollout commands `upgrade`/`rollback`/`rollout status|recover|bootstrap`; this environment has not executed them on a live Linux host. Release run `51813733907` at `ae7c4c0` succeeded, producing GitHub Actions artifacts for three-platform builds, an Android demo APK (ephemeral self-signed demo key this run), and related outputs; Windows/macOS packaging scripts and the Linux manifest/update feed are defined but the scripts were not run live, and there is no GitHub Release, public download, or installable release. There is no matching Windows uninstaller, macOS helper, production Android app uninstall flow, or production-signed release.

Library-level signed-feed verification and HTTPS staging in `TsubasaSharp.Update` are not a wired automatic update: there is no desktop/CLI/Android update entry, production trust pinning, verify-then-execute/unpack/replace, or general rollback. `version`, offline `doctor`, and state-file `status` are diagnostics only: they detect no system-proxy residue and perform no rollback. For a source-only preview, stop processes, check the system proxy and TUN journal, and clean local data manually in this order.

## 1. Stop the session and processes first

1. Click **Stop** on the desktop preview Dashboard and wait for the disconnected state.
2. Close the app window normally so it can try to stop its child process and disable a system proxy that it enabled. The coordinator attempts restore on stop, failure, and dispose; tests include fake-backend/ViewModel plus the opt-in Windows WinINet checks below. Afterward verify child processes and the real system proxy yourself.
3. For `relay`, `socks5`, `client`, `server`, or `tun` started directly in a terminal, press **Ctrl+C** there (or let `--run-seconds` end normally), wait for exit, and read restoration messages.
4. Confirm no leftover `TsubasaSharp.Cli` or `tsuba-sharp` process that you started remains, and local ports are no longer listening. Do not "end every dotnet process": that can kill unrelated projects.

If the UI or terminal exited abnormally, relaunch the app to trigger its one-time system-proxy recovery (next section). If abnormal `tun` exit left a pending journal, follow section 6 before deleting data.

## 2. System-proxy recovery

This is only needed if you enabled the system proxy from Settings. The safest order is: **stop the session, then disable the system proxy before deleting the restore ledger**.

- The ledger is normally `system-proxy-ledger.json` in the UI data root (`LocalApplicationData/TsubasaSharp`). Before enabling, the manager captures the original OS manual proxy settings, writes the ledger, then applies the change; the ledger also stores the applied endpoint and backend name.
- On the first Settings status read or normal app exit, it tries to restore. If the OS still equals what this app applied, it restores the original settings. If another program/user has changed them, it **leaves them alone** and removes the stale ledger instead of overwriting newer settings.
- A corrupt, wrong-version, or other-backend ledger is reported and **preserved**, never silently overwritten. Inspect OS proxy settings and keep a copy before deciding how to handle it; do not delete it without checking.
- If the app was killed before restoring, relaunch it and open Settings so the manager's first-read recovery can try again. If that cannot run or fails, disable the proxy/restore your original settings manually in the OS network settings; the exact UI depends on OS version. This page gives no risky registry or network scripting.

**Verification boundary:** the latest evidence records opt-in Windows live checks passing: two real WinINet settings/restore cases and one loopback HTTP GET through WinINet -> real CLI relay + mixed listener, with registry/ledger restored. The Linux gsettings and macOS networksetup backends still have fake-backend/ViewModel tests only; there is no browser/HTTPS E2E or general real-OS acceptance. A restore failure leaves the proxy disabled and does not re-arm automatically on the next Start (`d5e11ab`). After cleanup, verify yourself that the OS proxy no longer points at a stopped local endpoint.

## 3. Clean local data

After closing the app and handling the system proxy, inspect the data root `LocalApplicationData/TsubasaSharp` item by item:

| Item | Effect of deletion |
|---|---|
| One `*.profile.json` in `profiles/` | Deletes that profile; irreversible unless you kept a copy |
| `profiles/active-profile` | Clears the active-profile selection; choose again next time |
| `shell-theme.txt`, `shell-language.txt` | Restore the default Light theme and Simplified Chinese UI |
| `system-proxy-ledger.json` | Handle only after confirming the OS proxy is restored/no longer needs recovery; do not delete while it still points at this app |
| `tunnel-host.journal.json` | Remove only when there is no pending restore; preserve it for recovery, see section 6 |
| Entire `TsubasaSharp` data root | Deletes all local preview data; back up profiles you need and re-check proxy, TUN restore, and processes first |

The Windows data root is normally `%LOCALAPPDATA%\TsubasaSharp`; Linux is normally `${XDG_DATA_HOME:-~/.local/share}/TsubasaSharp`; other platforms use .NET local application data. See [Configuration and local data](configuration.md). Manual deletion cannot be undone; there is no built-in cleanup wizard.

### Passwords and backups

A password typed into the UI exists only in process memory and disappears on exit; it is **not** in `profiles/`, settings, or logs, so a profile backup does not need it. After deletion/exit, enter it again in a future run if needed.

An environment password such as `TSUBASA_PASSWORD` is independent of app data: clear it for the current session with `Remove-Item Env:TSUBASA_PASSWORD` (PowerShell) or `unset TSUBASA_PASSWORD` (bash). Values persisted in system/shell configuration must be removed separately there. Deleting the data folder does not delete those variables.

To keep a profile, copy valid JSON files from `profiles/` (and preference files if wanted). A profile alone does not contain the password. Password options: remember the environment variable you set, or keep a share URI that contains the password and re-import it later in the UI. Share copy in the UI and `share qr`/`setup server` output contain a plaintext password; a `share inspect`/`share export` redacted export (`containsSecret=false`) is **not** a restore backup because it has no password. Redacted CLI export is for diagnosis, not restore. These share formats are **not encrypted backups** and there is no cloud sync. The share-UI import writes a normal profile plus an in-memory password; the CLI `share inspect/export/qr` writes no profile itself. Do not treat the system-proxy ledger, share URIs, or export files as safe encrypted user backups, and do not put real passwords into tickets or logs.

## 4. Linux server package removal (scripted slice, not OS-executed here)

A package installed by `packaging/linux/install.sh` records `/usr/local/lib/tsubasa-sharp/tsubasa-sharp`, a `/usr/local/bin/tsubasa-sharp` symlink, an installed `uninstall.sh` copy, and `/etc/systemd/system/tsubasa-sharp.service`. According to the committed scripts and `packaging/linux/INSTALL.txt` (without live OS verification):

- Run `sudo /usr/local/lib/tsubasa-sharp/uninstall.sh` (or the `uninstall.sh` from the unpacked archive). It stops/disables the unit when `systemctl` is available, removes the unit and reloads systemd, removes the symlink, binary, and uninstaller copy, and removes the install directory if empty. It keeps `/etc/tsubasa-sharp` by default because the server password lives there; it does not touch custom config paths given to `setup server --config`.
- `sudo .../uninstall.sh --purge` also removes the default `/etc/tsubasa-sharp` directory, refusing while the service is still active when `systemctl` is available. It **always preserves rollout state and backups**, even with `--purge`. Run-time state under `/run/tsubasa-sharp` is managed by systemd and discarded by a clean service stop. `--root DIR` performs the same removals under a test prefix and never calls `systemctl`.
- The uninstaller does not remove an already generated `--uri-file`, `--qr-png`, or copied share URI outside those directories; those are secrets you must find and delete/revoke yourself. There is no built-in key rotation. Upgrade and rollback exist only for the signed Linux server rollout layout described in [Installation](installation.md) and [CLI](cli.md), not for desktop/mobile installs.
- This package slice has not been installed or removed on a live systemd host in this checkout's test record. Verify the actual unit, paths, and config before running OS commands; see [Installation](installation.md) and the [install notes](../../packaging/linux/INSTALL.txt).

## 5. Source build outputs

The preview runs directly from source; cleaning build outputs installs no system changes:

```bash
dotnet clean TsubasaSharp.slnx -c Release
```

If you also want to remove generated folders, manually handle only `bin`/`obj` and experiment output folders you created in this repository. Do not delete source, profile backups, or other people's files. There is no dedicated cleanup script or uninstaller.

## 6. Rollback and recovery boundaries

- Signed `rollback` exists only for the Linux packaged server rollout layout: it restores the single retained previous release after verification and health checks, not desktop apps, source builds, configuration, or the OS proxy. If a source rollback is necessary, build a known-good source version in a separate directory; this is a developer manual operation with no compatibility or migration guarantee. For transaction recovery use `rollout recover`; after a failed `rollout bootstrap` there is no journal, so rerun `rollout bootstrap` instead. Use `rollout status` to inspect the ledger. These commands have not been accepted on a live systemd host.
- **TUN residue:** in one isolated Linux netns live run, a clean 75-second exit 0 removed the interface/journal and restored `/etc/resolv.conf`. That proves the normal cleanup path, not crash-recovery acceptance. If the command reports pending restore (`E_TUN_RESTORE_PENDING` / `E_TUN_STOP_FAILED`) or exits abnormally, first preserve the journal selected by `--journal PATH` (default `LocalApplicationData/TsubasaSharp/tunnel-host.journal.json`) and do not hand-edit OS routes/DNS. After fixing the cause, rerun `tun --profile PATH` with the **same journal and interface** so `TunnelHost` recovers the stale journal before starting; note that `--run-seconds` does not make the session permanent. There is no standalone `tun recover`. With `--linux-dns-backend resolvconf`, the journal records the old `/etc/resolv.conf` target and content and attempts exact write-back; if the journal is corrupt/locked or restore still fails, inspect and repair the controlled host's original DNS configuration manually rather than applying a generic file.
- **System-proxy residue:** first try Disable in Settings or relaunch to trigger recovery. If still uncertain, inspect and restore the proxy manually using OS facilities. `doctor` is offline preflight and does not inspect or repair system-proxy residue.
- Profiles support v1 only; no v0/v2 migration. The UI reports/skips corrupt or invalid files and does not overwrite them silently. Keep the original before restoring/fixing from a copy; there is no built-in profile version history.
- Session-start failure or a leftover child: try UI Stop and normal exit first, then end the specific CLI process you started. Do not rush to delete local data; you would lose profile and diagnostic clues.
- Android/iOS: there is no installable production user release today, so there is no Android uninstall or iOS extension-removal procedure. `5fa8d0a` commits a VpnService host with no registered engine; later commits keep only the host seam and OS-version guards (`b0dcf22`), with no UI integration, engine factory, or production app. By source it reports Blocked/EngineUnavailable and never Running. The Release workflow produced this ephemeral self-signed demo APK as a GitHub Actions artifact for build-artifact checks only, not a working VPN or formal release; CI emulator smoke is not a user package or device acceptance.

## 7. What to keep

To keep participating in the preview or diagnosing issues, keep a copy of `profiles/` and avoid publishing real servers/passwords or unreviewed logs. The docs and [PLAN](../PLAN.md) contain no real user addresses or secrets; examples use reserved documentation values only. See [Security and privacy](security-privacy.md) for more boundaries and [TUN, DNS, and rules](tun-dns-rules.md) for TUN prerequisites and flags.

---

[简体中文](../zh-CN/uninstall-recovery.md) · [English](uninstall-recovery.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 slice evidence (Chinese)](../dev/evidence/m6-m7-slices-zh.md) · [Latest progress evidence (Chinese)](../dev/evidence/plan-progress-2026-12-25-zh.md)