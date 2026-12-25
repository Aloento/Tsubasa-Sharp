# Client UI and current actions

> Last updated: 2026-12-25 · Status: shared UI preview shell; partial Windows desktop smoke only, G14 not passed

[简体中文](../zh-CN/client-ui.md) · **English**

## Scope

The Avalonia 12 shell is the current shared client UI preview. It defaults to Simplified Chinese (`zh-Hans`) and the Light theme, with English (`en-US`), Dark, and System options. It has five pages: **Dashboard, Nodes & profiles, Connections, Logs, and Settings**. This page describes existing controls and boundaries, not the complete client in PLAN as shipped behavior.

See [Installation](installation.md) for build and launch instructions. Starting a session from the UI requires a locally built CLI that the app can discover (see [Configuration and local data](configuration.md#how-the-ui-finds-the-cli)). The UI has no TUN permission or route takeover and installs no service; it starts the local `socks5 --profile … --control` preview session, and that CLI command now provides a mixed SOCKS5/HTTP listener (`2956168`).

This page uses the committed state as its baseline, including session lifecycle/system-proxy coordination from `6c93eb5` and the mixed-listener proxy-role correction from `48d7033`. The coordinator has unit tests but no live enable/restore test on a real operating system. `5fa8d0a` commits an Android VpnService host and engine seam, but no data-plane engine is registered; by source design it reports `Blocked`/`EngineUnavailable` without an engine and never enters `Running`. This is still not a working phone VPN.

## The five pages

| Page | Available actions today | Important limits |
|---|---|---|
| Dashboard | Start/stop with the active profile; view lifecycle state (`EngineReady`/`Running`/`Degraded`/`Blocked`, etc.), local proxy endpoint, active/total connections, sent/received counters, and connected-since time; enter the in-memory password; show errors | `EngineReady` only means the local engine is ready and has not captured traffic; `Running` also requires system-proxy capture covering HTTP/HTTPS and recent `stats` health evidence. The latter is local control-plane liveness, not end-to-end reachability, live-OS proxy validation, or performance acceptance |
| Nodes & profiles | List valid profiles from the local directory and show invalid files; create, edit, delete (with confirmation), set active, reload; measure latency to the node port | No share-URI/QR import, scanning, subscription, or cloud sync; settings and active-profile changes take effect when the session is next started |
| Connections | Show current-session total counters, lifecycle/capture state, and last-update time | **Per-connection details are unavailable**; mixed-listener control events have totals only and the UI fabricates no connection rows. Coordinator state is committed, but there is no real-device/system-proxy end-to-end acceptance |
| Logs | Filter by level and text, auto-scroll, clear; view bounded logs produced by the current session controller | At most **500 entries**, each up to **1024 characters**; these are control-plane event logs, not packet captures or complete debug logs |
| Settings | Switch and save language/theme; on desktop view/enable/disable/refresh system proxy and recovery notices; view app/runtime/UI framework/OS information | The system-proxy switch can arm in the coordinator or apply to a ready engine; real-OS behavior is untested, with fake-backend/ViewModel tests only; no TUN, DNS, or rule settings |

### Dashboard and password

- Starting requires a valid active profile. Without one, Start does not conjure a session; the UI asks you to create or choose a profile first.
- Without an available password, the UI opens a **masked input** and blocks start. The password stays only in that UI process's memory; it is not written to the profile, settings, or logs. The profile's `passwordEnvironmentVariable` is a fallback, and an in-memory entry takes priority.
- Changing the password while connected or connecting does not apply automatically. **Stop** first, then enter or change the password and start again. Deleting/clearing the in-memory password removes that value immediately.
- The UI shows only the local endpoint, totals, and lifecycle state; it displays no invented "carrier switched", TUN-authorized, or per-connection rows. For the `Running` threshold, see the system-proxy section below and [Verification status](verification.md): local engine readiness alone is not protection.

### Latency probe on Nodes & profiles

"Measure latency" measures the **direct TCP handshake to `serverHost:serverPort`** in the profile, with a default timeout of 3 seconds. It is not round-trip latency through the tunnel and does not prove a usable Tsubasa server is listening. A timeout shows as a timeout, not 0 ms. See [Configuration and local data](configuration.md).

### Invalid profiles and errors

Corrupt files, unknown versions, or invalid fields in the profile directory are listed and skipped without blocking other valid profiles. The UI does not silently overwrite corrupt files. See [Configuration](configuration.md) and [Troubleshooting](troubleshooting.md) for exact formats and error handling.

### Language and theme

Language changes immediately update UI text and do not affect a running session. Themes are Light, Dark, and System; Light is the default. Preferences are written to the user's local data directory; a failed write does not crash the app and the UI explains that the in-memory change still applies for this run. Contrast, font scaling, screen-reader support, and keyboard accessibility have no passed acceptance (G14 not passed).

## Desktop system-proxy switch

In desktop builds, Settings provides system-proxy status, enable/disable, refresh, applied endpoint, backend name, and recovery notices. The committed coordinator (`6c93eb5`) treats the system proxy as an explicit capture mode: enabling while stopped only **arms** the next session; enabling after local engine readiness tries to apply the system proxy immediately; disabling tries to restore. After `48d7033` the desktop implementation reports all roles it can serve for the mixed listener (HTTP/HTTPS/SOCKS). The old audit's "reports SOCKS only, HTTP/HTTPS uncovered" mismatch is fixed in source, but **live operating-system enable/restore is still untested**, so this does not accept the system proxy as a product feature.

Lifecycle `EngineReady` means only that the local engine is ready; `Running` requires active capture, roles covering HTTP and HTTPS, and recent `stats` health evidence after ready. `Degraded` means roles are incomplete or health is not yet confirmed; `Blocked` means capture is active but health is stale/unhealthy. These are coordinator states, not a real network reachability test.

Before changing the OS proxy, the manager records original settings in a local restore ledger and tries to restore them on the next status read or on disable. If another program has modified the original settings, it preserves the user's newer settings instead of overwriting them. More recovery rules are in [Uninstall, cleanup, and recovery](uninstall-recovery.md). There has been **no live enable/disable/restore test on a real OS**, only fake-backend and ViewModel unit tests; do not treat this as accepted production behavior. It also affects only apps that honor system proxy settings, not all apps or DNS.

## Sessions and exit

- The UI starts the `socks5` mixed-proxy session through the selected local CLI and reads its stdout `ready`/`stats`/`stopped` JSON lines; logs and errors come from stderr. See [CLI command reference](cli.md#control-events) for `--control` fields.
- Session start has a 10-second ready timeout; failure or early exit shows an error. Normal stop tries to end the child process and release the local port; the committed coordinator also tries to restore system-proxy settings it applied on stop, failure, and exit, with related unit tests passing. However, if the app is killed, the system-proxy backend fails, or real OS behavior differs from test doubles, still check manually using the [recovery guide](uninstall-recovery.md); these changes are not crash-recovery or live system-proxy acceptance.
- This preview has no tray icon, startup item, auto-update, rule/DNS page, node groups, delivered automatic carrier switching, share-URI import, or QR scanning. Android has a committed VpnService host but no data-plane engine, UI integration, or device acceptance; by current source it never enters `Running` and is not a working phone VPN. See [Known limitations](limitations-roadmap.md).

## Not yet accepted

Only partial launch and page smoke testing has been done on Windows desktop; all interactions were not re-checked after the final password-input change. The Android VpnService host is committed, but has no registered engine, UI integration, real-device TUN validation, or installable APK; macOS/Linux desktop has not been run. Accessibility, scaling, contrast, focus, and real performance remain unaccepted. Of the 1906 slice tests (`315c431` snapshot), the 166 Presentation entries are unit/ViewModel tests and exclude later commits. This documentation update separately ran the current committed code's Release Presentation tests: 170 passed. That is local test evidence, not live UI acceptance. See [Verification status](verification.md).

---

[简体中文](../zh-CN/index.md) · [English](index.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 slice evidence (Chinese)](../dev/evidence/m6-m7-slices-zh.md)
