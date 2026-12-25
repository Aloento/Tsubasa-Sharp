# Client UI and current actions

> Last updated: 2026-12-25 · Baseline `ae7c4c0` · Status: shared UI preview; partial Windows smoke and opt-in Windows live proxy checks only; no browser/HTTPS E2E, Linux/macOS live check, or device acceptance

[简体中文](../zh-CN/client-ui.md) · **English**

## Scope

The Avalonia 12 shell is the shared desktop client preview. It defaults to Simplified Chinese (`zh-Hans`) and Light, with English (`en-US`), Dark, and System options. It has five pages: **Dashboard, Nodes & profiles, Connections, Logs, and Settings**. At this `ae7c4c0` snapshot it does not scan or render QR codes, has no TUN/DNS/rules UI, and does not start the CLI `tun` command; the update library and Release workflow add no UI update entry. This page describes the committed controls and their boundaries, not the complete client in [PLAN](../PLAN.md) as delivered behavior.

Build and launch instructions are in [Installation](installation.md). To start a session the UI needs a locally built CLI it can discover (see [Configuration: how the UI finds the CLI](configuration.md#how-the-ui-finds-the-cli)). The UI starts `socks5 --profile … --control`, whose listener serves SOCKS5 and HTTP on one port. It has no TUN switch or route takeover. Share URI import and share-link copy (`07c7488`) are now committed UI features; see below.

## The five pages

| Page | Available actions today | Important limits |
|---|---|---|
| Dashboard | Start/stop with the active profile; view lifecycle state, capture state, local proxy endpoint, active/total connections, sent/received counters, connected-since time; enter the in-memory password; show errors; import a shared profile; copy a share URI under conditions below | `EngineReady` only means the local engine is ready and traffic is not captured. `Running` requires explicit system-proxy capture that covers HTTP/HTTPS plus fresh `stats` health evidence; that is control-plane state, not Internet reachability |
| Nodes & profiles | List valid profiles and show invalid files; create/edit/delete (with confirmation); set active, reload; measure latency to the node port; open share import | Import is strict Tsubasa share URI text/file only (no Clash/subscription/YAML/QR scan); there is no QR image import; profile edits and active changes apply when the session is next started |
| Connections | Show current-session total counters, lifecycle/capture state, and last-update time | **Per-connection details are unavailable**; mixed-listener control events report totals only |
| Logs | Filter by level/text, auto-scroll, clear; view bounded logs from the current session controller | At most **500 entries**, each up to **1024 characters**; control-plane event logs, not packet captures or complete debug logs |
| Settings | Switch/save language and theme; on desktop view/enable/disable/refresh system proxy and recovery notices; view app/runtime/UI framework/OS information | System-proxy switch is an explicit capture choice; fake-backend/ViewModel tests plus opt-in real WinINet settings/restore and loopback HTTP GET checks exist, but no browser/HTTPS E2E or Linux/macOS live validation; no TUN, DNS, or rule settings |

### Dashboard, password, and lifecycle

- Starting needs a valid active profile and an available password. Without one, the UI opens a **masked input** and blocks start. The password lives only in this UI process's memory, not in profiles, settings, or logs. The profile's `passwordEnvironmentVariable` is a fallback; an in-memory value wins. Imported share passwords are also stored only in this in-memory store.
- Changing the password while connected/connecting does not apply automatically. **Stop** first, enter/change it, then start. Clearing/deleting removes that in-memory value immediately.
- Lifecycle states come from `ClientSessionCoordinator`: `Stopped`, `Starting`, `EngineReady`, `Running`, `Degraded`, `Blocked`, `SwitchingCarrier` (reserved), `Stopping`, `Error`. Capture states are `Inactive`, `Applying`, `Active`, `Failed`, `Restoring`. `EngineReady` is not protection. `Running` requires capture `Active`, HTTP and HTTPS roles covered, and fresh `stats` health after ready. `Degraded`/`Blocked` reflect incomplete capture roles or stale/unhealthy stats; they are not network reachability tests.
- The UI shows the local endpoint, totals, and lifecycle/capture state; it invents no carrier-switch, TUN-authorized, or per-connection rows. Per-connection detail does not exist.

### Share import and export

- **Open import:** a Share button on Dashboard/Nodes & profiles/Profiles empty state opens a modal. With no active profile, the Dashboard shows a first-run CTA. The modal accepts pasted `tsubasa-sharp://v1/share?...` text or a UTF-8 text file containing one URI (up to 64 KiB; text limit 8192 characters after trimming). Decoding is local and uploads nothing.
- **What import does:** validates through `ShareImport`; derives a slug-style profile ID; if that ID already exists, asks for explicit overwrite confirmation; saves the profile through the normal catalog; only after a successful save puts the password in the in-memory store; if there is no active profile, imports it as active. Success is reported and the input is cleared. Save/refresh failures are surfaced, not silently swallowed. Errors do not echo the secret.
- **Copy share URI:** available only when there is an active profile, its password is in the in-memory store for this run, and the profile/password can be encoded (password 32–1024 UTF-8 bytes). The button writes the full URI, including the plaintext password, to the OS clipboard and reports copy success/failure. It does not log or save the URI.
- **Limits:** there is no QR render in the UI, no QR/image scanning, no share-file save, no encrypted link/backup, no subscription/Clash import, and no cloud sync. `share qr` and redacted `share inspect/export` are CLI features only; a copied URI is a credential and must be shared only through trusted channels. The password is not persisted, so closing the app loses it; reimporting the share URI is required to restore it.

### Latency probe on Nodes & profiles

"Measure latency" measures the **direct TCP handshake to `serverHost:serverPort`** from the profile, default timeout 3 seconds. It is not tunnel round-trip latency and does not prove a usable Tsubasa server. Timeout displays as timeout, not 0 ms. See [Configuration and local data](configuration.md).

### Invalid profiles and errors

Corrupt files, unknown versions, or invalid fields in the profile directory are listed and skipped without blocking valid profiles; the UI does not silently overwrite them. An import may deliberately overwrite an existing profile only after confirmation. See [Configuration](configuration.md) and [Troubleshooting](troubleshooting.md).

### Language and theme

Language changes update UI text immediately without affecting a running session. Themes: Light (default), Dark, System. Preferences are written to the local data directory; a failed write does not crash the app, and the UI explains the in-memory change still applies this run. Contrast, font scaling, screen reader, and keyboard accessibility have no passed acceptance (G14 not passed).

## Desktop system-proxy capture

Settings exposes system-proxy status, enable/disable, refresh, applied endpoint, backend name, and recovery notices. The committed coordinator (`6c93eb5`, `48d7033`) treats system proxy as an **explicit capture mode**, not the default and not implied by `EngineReady`:

- Enabling while stopped only **arms** the next session; enabling after local engine readiness tries to apply the system proxy immediately; disabling tries to restore it. The coordinator restores capture on stop, failure, and dispose. Default initial capture mode is None.
- The desktop reports only the proxy roles the platform stack can program: Windows WinINet backend supports HTTP and HTTPS but not SOCKS5; macOS and GNOME backends report All. `SystemProxyRoleSet.RequiredForProtection` is HTTP+HTTPS, and coverage checks both roles. This fixes the earlier audit mismatch where only SOCKS was reported while OS proxy settings expected HTTP.
- Before changing OS proxy settings, the manager records original values in a local restore ledger and attempts to restore them on a later status read or on disable. If another program changed the originals, it preserves the newer user settings. For crash or manual recovery rules see [Uninstall, cleanup, and recovery](uninstall-recovery.md).
- **Live verification is limited to the opt-in Windows checks**: the evidence records two real WinINet settings/restore tests and one loopback HTTP GET through WinINet -> real CLI relay + mixed listener, all restored afterwards. There has been no browser/HTTPS E2E, no Linux/macOS live test, and no leak proof. System proxy affects only apps that honor it, not all apps or DNS. Do not treat it as accepted production behavior or leak protection. A restore failure does not silently re-arm system proxy on the next Start (`d5e11ab`).

## Sessions and exit

- The UI starts `socks5` in mixed mode through the selected local CLI and reads stdout `ready`/`stats`/`stopped` NDJSON; logs and errors come from stderr. Fields are in [CLI control events](cli.md#control-events).
- Session start has a 10-second ready timeout; failure or early exit shows an error. Normal stop tries to end the child and release the local port. The coordinator tries to restore system-proxy settings it applied on stop/failure/exit; it has local unit tests and the Windows loopback checks above. If the app is killed, the backend fails, or real OS behavior differs from test doubles, check manually with the [recovery guide](uninstall-recovery.md); this is not crash-recovery or general live OS acceptance.
- No tray icon, startup item, auto-update, rule/DNS page, node groups, delivered automatic carrier switching, QR scan, or TUN capture exists. Android commits a VpnService host with no registered engine (source reports `Blocked`/`EngineUnavailable` and never `Running`), no UI integration, and no device acceptance: it is not a working phone VPN. See [Known limitations](limitations-roadmap.md).

## Not yet accepted

Only partial Windows desktop launch/page smoke testing and the opt-in Windows proxy loopback checks exist; not every interaction has been rechecked after the final password-input change. macOS/Linux desktop has not been run. The Android host has no engine factory, UI wiring, or real-device TUN validation; the demo/self-signed APK artifact produced by the Release workflow has no working production engine. Accessibility, scaling, contrast, focus, and performance remain unaccepted. The latest progress evidence records 190 Presentation tests; these are unit/ViewModel tests, not live UI acceptance. See [Verification status](verification.md).

---

[简体中文](../zh-CN/client-ui.md) · [English](client-ui.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 slice evidence (Chinese)](../dev/evidence/m6-m7-slices-zh.md)
