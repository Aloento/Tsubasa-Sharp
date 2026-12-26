# Client

**English** | [简体中文](../zh-CN/client.md) · [Project README](../../README.md)

Tsubasa-Sharp clients capture local traffic and carry it in authenticated v2 sessions to the relay. The desktop app is the main graphical client for Windows, Linux, and macOS. Android uses a `VpnService` engine and iOS embeds a Network Extension packet-tunnel provider; both mobile engines share the TUN data plane. The CLI offers local proxies, a direct UDP tunnel, and the privileged TUN host. Read this page for operating the clients and for their actual limits; exact flags are in the [CLI Reference](cli.md).

## Desktop GUI

The desktop app is a self-contained Avalonia application built for Windows x64/arm64, Linux x64/arm64, and macOS arm64. Release archives also contain the matching NativeAOT CLI in `cli/` and the gVisor helper. Install archives use a per-user installer:

- **Windows:** run `install.ps1` from the extracted archive. The default directory is `%LOCALAPPDATA%\Programs\Tsubasa-Sharp` with `app/` and `cli/`; the installer can add `cli` to the user PATH and creates Start Menu and desktop shortcuts. It does not require administrator rights. The executable is not Authenticode-signed, so SmartScreen may warn.
- **Linux:** run `./install.sh` from the archive. The default payload goes under `${XDG_DATA_HOME:-$HOME/.local/share}/tsubasa-sharp/client/<version>` with a `current` link; the installer verifies `SHA256SUMS`, writes the `tsubasa-sharp-client` launcher, and adds a desktop entry. GUI dependencies come from the distribution's Avalonia/X11/Wayland stack.
- **macOS arm64:** run `zsh install.zsh` from the archive. The app installs under `~/Applications` and the CLI link under `~/.local/bin` by default. The app is ad-hoc signed, not Developer ID signed or notarized, so Gatekeeper may block it; the installer does not bypass Gatekeeper. The default CLI prefix is `~/.local`, and the installed app auto-detects a CLI installed there. If you choose a custom `--prefix`, launch the app with `TSUBASA_CLI_PATH` set to the installed CLI executable.

### Profiles and sessions

Open **Profiles** to create a profile or import a `tsubasa-sharp://v1/share?...` URI. A profile holds the server host, port, name, tuning, carrier, and an environment-variable name for the password (default `TSUBASA_PASSWORD`); it never holds the password. The desktop app and the CLI `profile` commands share one on-disk catalog, so profiles and the active selection survive restarts and are visible in both. Saved profiles contain no secret. Passwords entered in the GUI are kept in memory only; importing a share URI keeps its password in memory for that session.

Select an active profile and press **Start** on the Dashboard. The lifecycle controller starts the selected capture engine, runs a local health check, and reports starting, connected, failed, or stopped states. A health state is a local lifecycle signal, not proof that the internet works. **Stop** ends it. The **Logs** page shows the current session's bounded controller logs with level and text filters. **Copy filtered logs** copies only the rows you currently see to the clipboard as plain text with invariant timestamps and fixed uppercase levels. **Save logs…** opens the platform save dialog and writes that same filtered plain-text view as UTF-8 to the file you choose; cancelling the dialog writes nothing. The file is only as redacted as the controller log buffer and may contain session details, so review it before sharing. The clipboard text stays in the clipboard until you replace or clear it.

The desktop **profile editor does not expose a carrier selector**. Profiles created in the GUI keep the default `auto`. A profile imported from a v2 share URI or share export keeps the `carrier` value in its file. To choose a carrier for a saved profile, import a share URI that contains `carrier=...`, use the CLI `--carrier` flag on `relay`/`socks5`, or edit the profile JSON field directly. The CLI reference lists the accepted values and the [Protocol](protocol.md#carriers) page explains what each mode does. The Dashboard can export a share only when the password is present in memory; the exported URI contains the password and is a credential.

### Settings

**Settings** holds the capture controls described in [Capture modes](#capture-modes), the application theme and language, and—on desktop—an **Updates** card described below. Pressing Save validates and persists the selected capture mode, managed-netstack toggle, IPv6 toggle, rules path, and DNS settings (protocol, mode-specific endpoint, optional bootstrap addresses, and TLS server name); these apply at the next Start or restart. Changes cannot be made while a capture is live—stop the session first. Invalid active encrypted-DNS settings are rejected at Save with a localized error and leave the stored preferences unchanged. The Settings page does not expose every TUN CLI knob: plain TCP DNS, a custom DoT port, `--rule-manifest`, journal path, adapter creation, Wintun DLL path, Linux DNS backend, relay address override, MTU, interface name, run timeout, and system DNS override remain CLI-only. Other invalid TUN input can surface as the tail of the CLI's standard error rather than a field-level check.

### Updates

The desktop **Settings** page includes a compact **Updates** card. **Check for updates** runs only when clicked. It fetches the signed `update-feed.json` from this repository's latest GitHub Release (stable channel) and verifies it with the repository's built-in trust store (`UpdateTrustStore.Default`, a demo key, not a general production trust policy). `TSUBASA_UPDATE_FEED` and `TSUBASA_UPDATE_CHANNEL` override the default feed and channel for desktop checks; a channel other than `stable` (for example `beta` or `nightly`) requires an explicit feed URL, otherwise the card reports a configuration error before any network request. The app does not contact the feed at startup. If a newer desktop asset is listed, **Download and stage** rechecks the feed, streams the archive into a private staging directory while showing progress, and verifies its size and SHA-256; you can cancel it. Asset links are resolved from the configured feed URL, not from a redirecting CDN target. After a verified stage, the card shows the archive's local path and **Open folder**, which opens only its containing folder; the path is kept only for that verified staged result. Staging never extracts, launches, or installs the archive. To upgrade, quit the app and install a newer desktop release manually, then confirm the running version with `tsubasa-sharp version`. The CLI has no default feed and its custom public-key options are CLI-only. Mobile builds have no update UI.

## Capture modes

**Settings → Capture mode** selects how the desktop session sends traffic. The choice and the TUN options live in [capture preferences](configuration.md#desktop-capture-preferences), separately from profiles. A fresh installation defaults to **TUN** on Windows and Linux and to **System proxy** on macOS.

| Mode | What the desktop session does | Requirements and limits |
| --- | --- | --- |
| **TUN** | Runs the bundled `tun` command under a gVisor or managed TCP terminator, creates a local TUN interface, sets routes and DNS for the host, captures TCP and UDP, and carries flows through the relay. | Windows and Linux only; elevated app; Windows Wintun prerequisites; gVisor helper present; not a kill switch; no ICMP or per-process routing; no macOS host. |
| **System proxy** | Starts the local proxy and writes the operating system's proxy configuration for the roles its backend supports. | Does not capture applications that ignore system proxy settings, and does not carry traffic on non-proxy protocol paths (for example most UDP). |
| **None** | Starts the local engine without changing OS routing or proxy settings. | You must point applications at a local listener yourself, where the session exposes one. |

### TUN on the desktop

With **Capture mode = TUN**, the GUI starts the bundled CLI as a child process with a temporary profile and control mode. The arguments passed to the CLI are:

```text
tun --profile <temp-profile> --control --netstack gvisor|managed [--ipv6] [--rules PATH]
# UDP (only when nonempty): --dns LIST
# DoH: --dns-protocol doh --doh-url URL [--dns-bootstrap LIST] [--dns-server-name HOST]
# DoT: --dns-protocol dot --dot-host HOST [--dns-bootstrap LIST] [--dns-server-name HOST]
```

Only the DNS arguments for the selected mode are added: encrypted modes never receive `--dns` or the inactive protocol's flags. For DoH or DoT, `--dns-bootstrap LIST` and `--dns-server-name HOST` are appended only when nonempty. The GUI uses the CLI default DoT port 853 and has no `--dot-port` control.

The temporary profile has no password; the password is passed to the child only through its environment. The service reads the CLI's newline-delimited JSON control events (`ready`, `stats`, `stopped`), monitors startup and health, kills the child after the stop grace, and removes temporary files. Ready timeout is 25 seconds. If no stats arrive for 5 seconds, health becomes unhealthy/blocked. The gVisor helper is the **default** TCP terminator; the **managed netstack** toggle is an explicit opt-in to use the in-process managed terminator instead. A missing helper is a hard `E_TUN_GVISOR_HELPER` error, never a silent fallback. The helper is bundled next to the CLI and desktop app.

TUN changes host networking, so the desktop app must be elevated on Windows and Linux. Without elevation, **Start** with TUN selected reports the reason, and the Dashboard and Settings show **Restart as administrator**. The relaunch path uses UAC `runas` on Windows and `pkexec` on Linux (forwarding `DISPLAY`, `WAYLAND_DISPLAY`, `XAUTHORITY`, `XDG_RUNTIME_DIR`, and `DBUS_SESSION_BUS_ADDRESS` where set; if no usable prompt is available the app explains the command to run). These paths forward the invoking user's data directory through an internal override so the elevated child reads the same profiles, capture preferences, journals, and update staging; files it writes there may be owned by root or the administrator until ownership is corrected. The original unelevated window stays open while authorization is pending and closes only after the elevated copy reports that its main window opened. A cancelled prompt or an elevated process that exits before opening its window leaves the original open with an error. While the elevated process remains alive, the original waits without a readiness deadline, so a late window cannot appear after an ordinary timeout. Current Dashboard and Settings commands expose no cancellation; an API caller that cancels may be unable to terminate an elevated child, so a later window remains possible. If the child stays alive without opening its window, Restart waits indefinitely. Closing the original window abandons only the wait, not the OS prompt or elevated child: on Linux, approving a still-open `pkexec` prompt after the window closes can still launch the elevated window. Cancel the OS prompt to stop it. The child retries a transient readiness-marker write while its window remains open, replacing a wrong stale marker, and concurrent Restart actions share one in-flight prompt and handoff. This readiness handshake is unit-tested with a synthetic channel; the OS elevation prompt paths have not been exercised locally. On **macOS there is no TUN host implementation at all**: fresh installs default to System proxy, stored TUN choices normalize to System proxy, the TUN option is hidden in Settings, and no capture elevation prompt is offered.

Platform prerequisites for TUN are:

- **Windows:** an existing Wintun adapter and a compatible `wintun.dll` in the native loader path (the application directory is searched). The GUI never passes `--create-adapter` or `--wintun-dll`, so both must already be provisioned; the project bundles neither Wintun nor a driver installer. TUN can fail to open the adapter if the DLL or adapter is missing or mismatched. The CLI can create an adapter when invoked directly with `--create-adapter`.
- **Linux:** root (or equivalent capabilities) for route/DNS changes. The CLI defaults to the `resolvectl` DNS backend; the GUI does not pass `--linux-dns-backend`, so it uses that default. Linux needs `iproute2` and `resolvectl`; direct sockets need `CAP_NET_RAW` for `SO_BINDTODEVICE`. The GUI does not expose the `resolvconf` backend, per-interface DNS choice, or `MATCH,DIRECT` tuning.

GUI TUN options that are persisted and applied at the next start: **managed netstack** (off by default), **Enable IPv6** (off by default), a **rules file path**, and DNS settings. The DNS protocol selector offers **UDP**, **DoH**, and **DoT** (plain TCP is CLI-only). **Plain DNS servers** applies only to UDP and is passed as `--dns` when nonempty. For DoH the endpoint field is the **DoH URL**; for DoT it is the **DoT host**. Encrypted modes show optional **Bootstrap IPv4 addresses** and **TLS server name** fields. Inactive encrypted fields stay trimmed as drafts in `capture.json` but are never passed to the CLI; a UDP session ignores them. The rules path is passed as `--rules`. Rules are validated by the CLI when the session starts; the GUI does not offer rule-manifest loading. If an existing `capture.json` is unreadable or invalid, the capture settings card shows a warning and Start or Restart fails closed without launching TUN or applying capture, instead of using plaintext defaults; save valid options or select a capture mode again to replace the file. The saved values are in [capture preferences](configuration.md#desktop-capture-preferences). The TUN rule subset, DNS behavior, IPv6 behavior, journal, and validation status are described in [CLI Reference](cli.md#tun) and [Configuration](configuration.md#tun-rules-and-dns).

**DNS input validation in the GUI.** Active encrypted settings are validated when saved:

- **DoH URL:** an absolute `https://` URL with no userinfo or `#` fragment, 1–2048 characters. An IPv6-literal endpoint is rejected because the desktop dialer uses IPv4 bootstrap addresses; use an IPv4 address or hostname.
- **DoT host:** a hostname or IPv4 address without a scheme or port, 1–253 characters; IPv6 is rejected.
- **Bootstrap IPv4 addresses:** optional, 1–8 comma-separated IPv4 addresses (at most 256 characters). When empty, the CLI resolves the endpoint hostname once before routes change.
- **TLS server name:** an optional hostname without a port, at most 253 characters; an IP literal is rejected.

Invalid active values produce a localized error at Save and do not change the stored preferences. If invalid preferences reach the Start provider directly, `DesktopTunSessionService` reports `Invalid TUN preferences. No tunnel was started…` and launches no process; it never falls back to plain UDP. Validation and launch wiring have unit tests; they do not establish live network behavior or validate every resolver.

**IPv6 in TUN.** Enabling IPv6 lets the host install an IPv6 tunnel address (default `fd00:111:222::1`, prefix length 126) and IPv6 routes plus DNS on Windows and Linux, and persists them in the recovery journal (schema version 2). It requires real-address DNS: the CLI sets `EnableFakeIp = !EnableIpv6`, because fake-IP allocation is IPv4-only; with IPv6 enabled, the CLI configures both the direct and proxy DNS tiers for real-address resolution and the TUN resolver returns real A and AAAA answers through the policy. Non-MATCH domain rules with action `PROXY` are refused in this mode because real-IP flows cannot be matched back to a domain; a non-MATCH `REJECT` is enforced only at DNS for those queries, not for later raw-IP flows. The host platform code and journal transitions have unit/mock tests, but a full privileged IPv6 TUN path has not been run live in this repository. Mobile engines remain IPv4 fail-closed (see below). The relay address used by `tun` (`--relay-ip`) is IPv4.

Limits shared with the CLI TUN: it is a single-user local capture interface, not a VPN gateway. It supports only the domain-oriented rule subset described in the CLI reference (no TUN IP-CIDR/IP-CIDR6, port, process, or GEOIP rules), has no kill switch, no ICMP handling, and no per-process split tunneling. Leak testing and elevated end-to-end validation are not part of the repository checks. Stop TUN with the app's Stop button or Ctrl+C; if the process is killed or the machine crashes, use the journal recovery path in [Operations & Troubleshooting](operations.md#tun-recovery).

### System proxy

With **System proxy**, the local proxy engine writes the operating system proxy settings for supported roles. Windows configures HTTP/HTTPS through WinINet only. macOS and GNOME desktop environments expose all-protocol proxy settings; unsupported environments report that no usable backend exists. The controller records the original settings in a ledger and restores them when the session stops. If restoration fails, proxy capture is left disabled for the next start rather than overwriting settings again. A system proxy is not a VPN or a kill switch: it does not cover applications that ignore system proxy settings, several non-proxy protocol paths on Windows, or general UDP traffic. Live proxy-settings tests exist for Windows only; treat macOS and Linux proxy behavior as platform- and desktop-dependent. See [Configuration](configuration.md#proxy-capture-ledger) for ledger storage.

### None

**None** leaves the engine/listener available without changing system traffic routing. It is the right choice when you drive a local proxy manually, or on macOS when you do not want the TUN mode (which cannot start there).

## Android

The Android build is the shared Avalonia UI packaged as a **universal APK** for `arm64-v8a` and `x86_64`. Install it by sideloading and allow the file manager or browser to install unknown apps for that step. There is no Google Play listing. A release is signed with the configured Android keystore when the release workflow has those secrets; otherwise it uses an ephemeral demo keystore, so a later APK may not upgrade an earlier install in place. Removing the app removes its profiles and saved preferences.

When a session starts, Android asks for VPN consent. The app's `VpnService` creates the tunnel interface, uses the shared TUN data plane and rule engine, prepares protected relay and direct socket paths, and reports status back to the Dashboard. If consent is denied, the service is revoked, or preparation fails, the session reports the state and stops. Android does **not** offer the desktop proxy files, the desktop capture preference store, fake-TCP carriers, or a separate `tun` CLI. The shared TUN engine is **IPv4 fail-closed**: `AllowIpv6=false` and the resolver has `Ipv6Enabled=false`, so IPv6 packets are not carried.

The production `VpnService` data-plane engine exists in this build, but this repository's checks have **not validated it on physical Android hardware**. Treat it as implemented and unit-covered, not field-proven; verify on your device. Manual profile import, share QR handling, and updates are app-store-free: install a newer APK manually. No in-app updater exists.

## iOS

The iOS app embeds a Network Extension appex whose provider is `TsubasaPacketTunnelProvider` and whose device is `NEPacketTunnelFlow`. The app side (`IosSessionService`) uses a `NETunnelProviderManager`/`NETunnelProviderSession` per profile, stores secrets in the App Group keychain (`group.io.github.aloento.tsubasharp`), adopts an active session across relaunch, and can restart and stop it. The extension uses the same `TunDataPlane`, rule engine, DNS resolver, and relay wire protocol as Android, with `net11.0-ios` targets and entitlements for Network Extensions and App Groups. The extension requests `NEIPv6Settings` default routes to avoid leaking IPv6 outside the tunnel, but the shared pipeline runs with `AllowIpv6=false`/`Ipv6Enabled=false` — it is IPv4 fail-closed. Do not describe it as an IPv6 tunnel.

**Signing limit (critical).** The released IPA is **ad-hoc signed**: the build uses `EnableCodeSigning=false` and then `codesign --force --deep --sign -`. It has no Apple Developer account or provisioning profile. Ad-hoc signing **cannot activate a Network Extension on a stock device**. To use the tunnel you must re-sign both the app **and** `PlugIns/*.appex` with a paid Apple Developer team, using App IDs `io.github.aloento.tsubasharp` and `io.github.aloento.tsubasharp.PacketTunnel`, with provisioning profiles and matching entitlements that include Network Extensions and App Groups. Free Apple Developer teams cannot use Network Extensions. Without that signing, the IPA supports only profile management and inspection; it is for manual sideload or re-sign, not the App Store or TestFlight. There is no App Store listing and no automatic update.

The extension and app-side tunnel code have unit coverage plus a static validation script and a scratch compile against Microsoft.iOS reference assemblies. They have **not** been runtime-validated on a device or through a full Xcode publish/signing flow in this repository. Treat the extension as unvalidated until you perform that signing and device test yourself.

## Command-line tunnels

The NativeAOT CLI is the headless client. It is included in the desktop and server archives, and its profile commands operate on the same profile catalog as the desktop app.

### Local mixed proxy (`socks5`/`relay`)

```sh
export TSUBASA_PASSWORD='your-password'
tsubasa-sharp socks5 --server vpn.example.com:443 --listen 127.0.0.1:1080 --carrier auto
```

`socks5` starts a local mixed listener that accepts SOCKS5 no-auth CONNECT and limited HTTP proxy traffic: CONNECT plus single absolute-form plain HTTP/1.x requests. One port has no local authentication, so bind it to loopback. It has no HTTP keep-alive, WebSocket upgrade, SOCKS5 BIND, or local UDP ASSOCIATE. Target hostnames are resolved by the relay. Proxied UDP is available only between a TUN data plane and the relay through the authenticated relay UDP extension, not through local SOCKS5. `relay` is the server-side endpoint for this protocol; it is not a general SOCKS server.

`--carrier auto|udp|fake-tcp` selects the relay carrier for these commands and overrides the profile default. `--profile PATH` supplies server settings and the password environment-variable name; FEC/HARQ/reorder fields are ignored on this stream path with a warning. `--obfs` and its prefix option must match the server. `--control` emits NDJSON ready/stats/health/stopped events on stdout. FEC/HARQ/reordering are not applied on the stream path; proxied UDP is best effort with no retransmission. See [Protocol](protocol.md#carriers) for timeout and fallback details.

### Direct single-upstream UDP (`client`/`server`)

```sh
tsubasa-sharp server --listen '*:4444' --upstream 127.0.0.1:9000 --basic
tsubasa-sharp client --listen 127.0.0.1:4445 --server vpn.example.com:4444 --basic
```

These are small datagram forwarders, not a local proxy: `client` binds a local UDP socket and carries each local peer's datagrams to `server`, which forwards them to one fixed UDP upstream. They advertise capabilities `0`, support optional FEC/HARQ/reorder and obfuscation, and use UDP only. `--carrier` is rejected for these two commands. Use `socks5`/`relay` for TCP proxy traffic.

### Privileged TUN (`tun`)

```sh
tsubasa-sharp tun --profile /path/to/profile.json --ipv6 --netstack gvisor --dns 1.1.1.1,9.9.9.9
```

`tun` is a foreground command that needs elevation. It creates an interface (`tsubasa0` by default, MTU 1400), installs routes and DNS, runs the gVisor helper by default (or an explicitly selected managed netstack), and carries TCP through the relay's TSMS/1 streams and UDP through the relay UDP extension, all within the selected carrier. It writes a recovery journal and restores routes and DNS on clean stop. It has more flags than the GUI, including the rule manifest, plain TCP DNS and a custom DoT port, journal, interface, MTU, adapter creation, Wintun DLL, Linux DNS backend, relay address, run timeout, and system DNS override. See [CLI Reference](cli.md#tun) for the complete option set, prerequisites, and error codes.

The TUN command does not exist as a host on macOS; `tun` fails there with an unsupported-platform error. TUN is not implemented in the desktop Android/iOS apps through this CLI; they use the shared in-process data plane. The relay address for TUN is IPv4. `tun` does not support arbitrary IP-CIDR/IP-CIDR6 rules, per-process rules, ICMP, or a kill switch; the supported rule subset is in the CLI reference.

### Profile catalog commands

```sh
tsubasa-sharp profile list --json
tsubasa-sharp profile import --uri 'tsubasa-sharp://v1/share?...'
tsubasa-sharp profile show my-profile --json
tsubasa-sharp profile use my-profile
tsubasa-sharp profile export my-profile --json
```

`profile` reads and writes the desktop catalog under local application data. Passwords are never stored: profiles reference an environment variable (default `TSUBASA_PASSWORD`), and imports discard the share password. A redacted export (`--json`) omits the password. `profile export ID --share-uri` is secret output: it reads the profile's password environment variable and prints the full URI, including the password, to standard output. It cannot be combined with `--json`. Use `tsubasa-sharp profile --help` for the full option set, `--dir`, IDs, overwrite rules, and exit codes. The JSON output of list/show includes the carrier field.

## Where client data lives

Desktop profiles, the active-profile pointer, capture preferences, theme, language, and any proxy restore ledger live under the platform local application data directory in `TsubasaSharp` (for example `%LOCALAPPDATA%\TsubasaSharp` on Windows or `~/.local/share/TsubasaSharp` on Linux). Android and iOS keep profiles and preferences in their app sandboxes; iOS stores tunnel secrets in the App Group keychain. The server configuration is separate and contains a plaintext shared password. See [Configuration](configuration.md#client-paths-and-profiles).

## Limits at a glance

- No QR scanning, subscription import, cloud sync, or encrypted share links; share URIs are plaintext credentials.
- No kill switch, split-tunneling UI, or per-app routing beyond Android's own VPN builder.
- No live carrier migration after a session is established; no TCP/TLS fallback when the relay path is blocked; no traffic-shaping/cover protocol.
- The desktop GUI lacks a carrier picker, rule-manifest control, plain TCP DNS and custom DoT port controls, and the other advanced TUN flags listed above.
- Android and iOS engines are IPv4 fail-closed; Android has not been validated on physical hardware and the iOS extension requires paid-team re-signing and has not been device-validated.
- macOS has no TUN host. `serve` accepts only relay baseline tuning; client profiles' FEC/HARQ/reorder fields are ignored with a warning on stream proxies.
- Updates are manual installs. Desktop Settings and CLI `update check`/`update download` verify a signed feed and stage a download only; neither installs or executes it, and mobile apps have no update UI.
