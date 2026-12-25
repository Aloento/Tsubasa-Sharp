# Client

**English** | [简体中文](../zh-CN/client.md) · [Project README](../../README.md)

Tsubasa-Sharp clients share the same Avalonia interface and client core where the platform allows. Desktop builds are self-contained for Windows x64/arm64, Linux x64/arm64, and macOS arm64 and can establish tunnels with a profile. Android has a VPN-service tunnel client (not validated on physical devices here); the iOS IPA contains only the shared UI and has no tunnel engine. The NativeAOT CLI is included in the Windows and Linux server archives, with a standalone macOS arm64 CLI archive, and is the supported headless client.

## Desktop GUI (Windows, Linux, macOS)

### Install

- **Windows x64/arm64:** download the desktop installer or archive from [GitHub Releases](https://github.com/Aloento/Tsubasa-Sharp/releases). The installer places the client under `%LOCALAPPDATA%\Programs\Tsubasa-Sharp`, adds the CLI to the user path, and creates Start Menu and desktop shortcuts. It does not require administrator rights. Windows may warn that the installer is unsigned; only continue if you trust the source.
- **Linux x64/arm64:** use the desktop archive or installer flow from the release. The desktop bundle is self-contained. The server `install.sh` is not a desktop installer, and the desktop `install.ps1` is not a server installer.
- **macOS arm64:** download the installer archive and run `zsh install.zsh`. It installs the app bundle under `~/Applications` and a CLI link under `~/.local/bin` by default. The app is ad-hoc signed, not Developer ID signed or notarized, so Gatekeeper may block it. You may need to remove the quarantine attribute yourself after verifying the checksum; the installer does not bypass Gatekeeper.

Each installer has its own help text for install location, PATH, shortcut, and verification options. Uninstall removes the application and links and preserves your profile data by default.

### First connection

1. Open the app. The interface remembers theme and language separately from network profiles.
2. Go to **Profiles**. Either create a profile or paste/import a `tsubasa-sharp://v1/share?...` URI from the server.
3. Fill in the server host, port, and protocol tuning. A profile references a password environment variable (default `TSUBASA_PASSWORD`). Passwords typed in the UI are held only in memory and are not saved into profile JSON. An imported share URI creates a profile and keeps its password in memory for the current session.
4. Select the profile and press **Start**. The connection controller starts the local engine, performs a health check, and shows a running, failed, or stopped state. A health check is a local lifecycle signal, not an internet reachability test.
5. To send HTTP/HTTPS from applications that honor system proxy settings through the local mixed proxy, open **Settings** and choose **Enable system proxy**. The toggle can be armed before a session starts or while one is running; without it the engine only listens locally. The client records the original proxy settings in a ledger and restores them on stop. If restoration fails, proxy capture is left disabled for the next start so it will not silently overwrite settings again.

Desktop profiles are local files. They contain no password. The Dashboard can export a share URI only when the password is present in memory; the exported URI is a secret. QR images can be generated in the CLI, but the desktop UI does not scan QR codes or save QR images.

The **Logs** page shows the current session's bounded controller logs with level and text filters. **Copy filtered logs** copies only the rows you currently see to the clipboard as plain text with invariant timestamps and fixed uppercase levels. **Save logs…** opens the platform save dialog and writes that same filtered plain-text view as UTF-8 to the file you choose; cancelling the dialog writes nothing. The file is only as redacted as the controller log buffer and may contain session details, so review it before sharing. The clipboard text stays in the clipboard until you replace or clear it.

### Capture and system proxy boundaries

- **No system proxy (default):** the engine runs and listens locally, but the GUI does not change OS traffic routing by itself. You can point an app at its local port if a profile flow exposes one, or use the CLI proxy.
- **System proxy (Settings toggle):** writes the operating system's proxy settings for the roles the platform backend supports. Windows configures HTTP/HTTPS through WinINet only. macOS and GNOME desktop environments expose all-protocol proxy settings. Unsupported environments report no usable backend.
- **TUN:** not selectable in the desktop GUI. The TUN data path is available only through the privileged CLI `tun` command.
- A system proxy is not a VPN or kill switch. Apps that ignore system proxy settings, traffic to non-HTTP protocols on Windows, and UDP are not covered. Some Windows applications use WinINet only for certain protocols. Verify the applications you need.

Only Windows has opt-in live tests for proxy settings and the loopback CLI engine. Treat macOS and Linux proxy behavior as platform-dependent until you verify it on your machine.

### Updates

The desktop app has no wired update UI. The release workflow may publish a signed update feed, and the CLI can verify and stage an asset, but nothing in the GUI installs it. To upgrade, download and install a newer release; then confirm the running version with `tsubasa-sharp version`. Remove the old release through its uninstaller if it is no longer needed.

## Android

The Android build is the shared Avalonia client packaged as a universal APK. Install it by sideloading, allowing your browser or file manager to install unknown apps for that step. There is no Google Play listing, and the APK may be signed with a per-release or self-signed certificate.

Starting a connection asks Android for VPN consent. The app uses Android's `VpnService` to establish a tunnel interface and route traffic, with a production engine registered through `TsubasaVpnAndroidHost`. The service reads the active profile and in-memory password provider, prepares protected relay and direct-socket paths, and drives the `TunDataPlane` session from the shared dashboard. If consent is denied, the service is revoked, or preparation fails, the connection reports the state and stops.

- Android-specific validation: the VPN-service path has not been exercised on physical devices in this repository's checks. Treat it as functional but verify it on your own device before relying on it.
- Uninstalling the app removes its private app data, including profiles. Back up share URIs only where protected; they contain a password.
- There is no Google Play listing, app-store update, or in-app installer handoff. Install a newer APK manually.
- Android has no CLI TUN command. Use the GUI.

## iOS

iOS is distributed as a self-signed, ad-hoc IPA from GitHub Releases. The current iOS head is the shared Avalonia UI only: there is no Apple Network Extension or tunnel engine yet, so this build cannot establish a VPN. Treat it as a UI-only build useful for reviewing the interface, not as a VPN client.

Download the IPA and install it through a compatible sideload workflow with a signing identity you control. There is no Apple Developer account requirement imposed by this project, no App Store or TestFlight listing, and no automatic updates. Because signing is ad hoc or self-signed, you may need to re-sign it for your device; installation can expire or fail depending on iOS version and device policy. Only use builds whose checksum matches the release. If you cannot re-sign an IPA, there is no supported iOS installation path in this release.

## CLI client

The CLI exposes the tunnel engines directly and is useful on desktops, servers, and headless machines. It supports the simple single-upstream `client`, the `relay` endpoint for local proxies, `socks5` (mixed SOCKS5 and limited HTTP proxy), `tun` for a privilege-requiring IPv4 tunnel interface, and diagnostics such as `doctor`, `status`, `version`, and share tools.

```sh
tsubasa-sharp --help
tsubasa-sharp doctor
tsubasa-sharp socks5 --profile /path/to/profile.json --listen 127.0.0.1:1080
```

The `socks5`/`relay` path terminates TCP streams and carries proxied UDP through an authenticated capability-negotiated datagram extension. The local SOCKS5 listener itself handles TCP CONNECT only; the HTTP side handles CONNECT plus a single absolute-form plain HTTP request. The listener has no local authentication, so keep it on loopback. Target TCP hostnames are resolved by the relay. The `tun` command needs elevated operating-system privileges and a supported adapter; see [CLI Reference](cli.md) for options, filtering rules, and limitations. TUN is IPv4-only and supports a narrow rule set; it does not support IPv6, ICMP, or per-process matching.

## Where profiles and secrets live

Profiles live under the platform local application data directory inside `TsubasaSharp`. Profiles are JSON files with no password fields. The active profile marker, theme, language, and system-proxy restore ledger live in the same directory. Server configuration is separate and contains a plaintext shared password by design. Share URIs and full QR output include the password; redacted `share inspect`/`export` output omits it. See [Configuration](configuration.md) for every field and path.

## Current limitations

- No QR scanning, subscription import, cloud sync, or encrypted share links. Share URIs are plaintext credentials.
- No desktop TUN capture, kill switch, split tunneling UI, or per-app routing outside Android's own VPN builder.
- Only the relay baseline tuning is accepted by `serve`; client profiles with FEC/HARQ/reorder fields are ignored with a warning on stream proxy clients.
- The protocol has no fake-TCP carrier in the shipping client, no IPv6 TUN, and no built-in upstream streams compatibility in the local proxy.
- Update check/download staging is a CLI facility only; the desktop and mobile apps do not consume it.
- Android’s VPN-service tunnel engine is new and has not been validated on physical devices here. iOS cannot establish a VPN yet; use the desktop app or CLI.
