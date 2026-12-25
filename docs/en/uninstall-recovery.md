# Uninstall, cleanup, and recovery

> Last updated: 2026-12-25 · Status: no uninstaller, rollback, or automatic recovery; manual source-preview steps below

[简体中文](../zh-CN/uninstall-recovery.md) · **English**

## What does not exist yet

There is no formal installer, so there is no matching Windows uninstaller, macOS helper tool, Linux uninstall script, or Android app-uninstall flow. There is no `upgrade`/`rollback` command, automatic update, service manager, system helper, or TUN recovery service. Existing `version`, offline `doctor`, and read-only `status` are diagnostic baselines only: they detect no system-proxy residue, perform no automatic rollback, and do not replace an uninstaller. Do not wait for a nonexistent uninstall command; stop processes, check the system proxy, and clean local data manually in this order.

## 1. Stop the session and processes first

1. Click **Stop** on the desktop preview Dashboard and wait for the disconnected state.
2. Close the app window normally so it can try to stop its child process and disable a system proxy that it enabled. The committed `6c93eb5` coordinator attempts restore on stop, failure, and dispose, backed by fake-backend/ViewModel tests only; afterward verify child processes and the real system proxy yourself.
3. For `relay`, `socks5`, `client`, or `server` started directly in a terminal, press **Ctrl+C** there and wait for a normal exit.
4. Confirm no leftover `TsubasaSharp.Cli` or `tsuba-sharp` process that you started remains, and local ports are no longer listening. Do not "end every dotnet process": that can kill unrelated projects.

If the UI or terminal exited abnormally, relaunch the app to trigger its one-time system-proxy recovery (next section) before deciding whether to delete data.

## 2. System-proxy recovery

This is only needed if you enabled the system proxy from Settings. The safest order is: **stop the session, then disable the system proxy before deleting the restore ledger**.

- The ledger is normally `system-proxy-ledger.json` in the UI data root (`LocalApplicationData/TsubasaSharp`). Before enabling, the manager captures the original OS manual proxy settings, writes the ledger, then applies the change; the ledger also stores the applied endpoint and backend name.
- On the first Settings status read or normal app exit, it tries to restore. If the OS still equals what this app applied, it restores the original settings. If another program/user has changed them, it **leaves them alone** and removes the stale ledger instead of overwriting newer settings.
- A corrupt, wrong-version, or other-backend ledger is reported and **preserved**, never silently overwritten. Inspect OS proxy settings and keep a copy before deciding how to handle it; do not delete it without checking.
- If the app was killed before restoring, relaunch it and open Settings so the manager's first-read recovery can try again. If that cannot run or fails, disable the proxy/restore your original settings manually in the OS network settings; the exact UI depends on OS version. This page gives no risky registry or network scripting.

**Unverified risk:** the system-proxy backends for Windows registry/WinINet, Linux gsettings, and macOS networksetup have fake-backend/ViewModel unit tests only, **no live OS enable/disable/restore test**. An earlier audit found the OS HTTP-proxy role did not match the then SOCKS5-only engine; `48d7033` and `6c93eb5` fix role reporting and lifecycle coordination in source, but real-OS capture/restore remains unvalidated. After cleanup, verify yourself that the OS proxy no longer points at a stopped local endpoint.

## 3. Clean local data

After closing the app and handling the system proxy, inspect the data root `LocalApplicationData/TsubasaSharp` item by item:

| Item | Effect of deletion |
|---|---|
| One `*.profile.json` in `profiles/` | Deletes that profile; irreversible unless you kept a copy |
| `profiles/active-profile` | Clears the active-profile selection; choose again next time |
| `shell-theme.txt`, `shell-language.txt` | Restore the default Light theme and Simplified Chinese UI |
| `system-proxy-ledger.json` | Handle only after confirming the OS proxy is restored/no longer needs recovery; do not delete while it still points at this app |
| Entire `TsubasaSharp` data root | Deletes all local preview data; back up profiles you need and re-check proxy/processes first |

The Windows data root is normally `%LOCALAPPDATA%\TsubasaSharp`; Linux is normally `${XDG_DATA_HOME:-~/.local/share}/TsubasaSharp`; other platforms use .NET local application data. See [Configuration and local data](configuration.md). Manual deletion cannot be undone; there is no built-in cleanup wizard.

### Passwords and backups

A password typed into the UI exists only in process memory and disappears on exit; it is **not** in `profiles/`, settings, or logs, so a profile backup does not need it. After deletion/exit, enter it again in a future run if needed.

An environment password such as `TSUBASA_PASSWORD` is independent of app data: clear it for the current session with `Remove-Item Env:TSUBASA_PASSWORD` (PowerShell) or `unset TSUBASA_PASSWORD` (bash). Values persisted in system/shell configuration must be removed separately there. Deleting the data folder does not delete those variables.

To keep a profile, copy valid JSON files from `profiles/` and the two text preference files as a manual backup. The current UI/CLI has no automatic import/export, secret-free export, encrypted backup, or cloud sync. The `TsubasaSharp.Share` library (`6aa92d5`) offers import and redacted export with `containsSecret=false`, and `TsubasaSharp.Qr` (`068704c`) renders QR codes; they are **library-only** in the committed baseline, not wired up, do not write this profile folder, and are not an encrypted backup; they cannot replace keeping a profile or recovering a password. An uncommitted `share` CLI preview is not an accepted import/export workflow. Do not treat the system-proxy ledger, share URIs, or export files as a user backup, and do not put real passwords into them.

## 4. Source build outputs

The preview runs directly from source; cleaning build outputs installs no system changes:

```bash
dotnet clean TsubasaSharp.slnx -c Release
```

If you also want to remove generated folders, manually handle only `bin`/`obj` and experiment output folders you created in this repository. Do not delete source, profile backups, or other people's files. There is no dedicated cleanup script or uninstaller.

## 5. Rollback and recovery boundaries

- There is no `rollback` command and no automatic restoration of old binaries, configuration, or the OS proxy. If a source rollback is necessary, build a known-good source version in a separate directory; this is a developer manual operation with no compatibility or migration guarantee.
- Profiles support v1 only; no v0/v2 migration. The UI reports/skips corrupt or invalid files and does not overwrite them silently. Keep the original before restoring/fixing from a copy; there is no built-in profile version history.
- Session-start failure or a leftover child: try UI Stop and normal exit first, then end the specific CLI process you started. Do not rush to delete local data; you would lose profile and diagnostic clues.
- System-proxy residue: first try Disable in Settings or relaunch to trigger recovery. If still uncertain, inspect and restore the proxy manually using OS facilities. `doctor` is offline preflight and does not inspect or repair system-proxy residue.
- Android/iOS: there is no installable user release today, so there is no Android uninstall or iOS extension-removal procedure. `5fa8d0a` commits a VpnService host with no registered engine and no UI integration; by source it reports Blocked/EngineUnavailable and never Running. CI emulator smoke is not a user package or device acceptance.

## 6. What to keep

To keep participating in the preview or diagnosing issues, keep a copy of `profiles/` and avoid publishing real servers/passwords or unreviewed logs. The docs and [PLAN](../PLAN.md) contain no real user addresses or secrets; examples use reserved documentation values only. See [Security and privacy](security-privacy.md) for more boundaries.

---

[简体中文](../zh-CN/index.md) · [English](index.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 slice evidence (Chinese)](../dev/evidence/m6-m7-slices-zh.md)
