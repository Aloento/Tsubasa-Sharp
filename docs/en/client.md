# Client

**English** | [简体中文](../zh-CN/client.md) · [Project README](../../README.md)

Clients create a local entry point and carry its traffic to a relay or direct server. The desktop app uses the same core and NativeAOT CLI that ship in the release. Mobile apps embed the shared managed tunnel engine with a native VPN entry point. This page describes how to choose and operate each client; wire details are in [Protocol](protocol.md) and flag-level contracts in the [CLI Reference](cli.md).

## Desktop app

The Avalonia desktop app is a self-contained CoreCLR build for Windows x64/arm64, Linux x64/arm64 and macOS arm64. The archive includes the CLI under `cli/` and a matching `gvisor-helper` next to the app executable; Windows builds also carry Wintun, and win-x64 additionally carries WinDivert. Install it per-user with the desktop one-liner from the [README Install section](../../README.md#install), or download the archive from Releases and run its bundled installer. The **Dashboard** starts and stops the selected profile. **Profiles** creates, edits, imports, deletes and shares profiles. **Settings** persists capture preferences and update controls. The app does not have a separate relay-server management UI.

<p align="center"><img src="../../assets/screenshots/profiles-en.png" alt="Profiles page" width="900" /></p>
<p align="center">Profile list and active profile</p>

<p align="center"><img src="../../assets/screenshots/profiles-new-en.png" alt="New profile editor" width="900" /></p>
<p align="center">New profile: starting setup and common fields</p>

<p align="center"><img src="../../assets/screenshots/settings-en.png" alt="Settings page" width="900" /></p>
<p align="center">Settings: capture method and advanced TUN options</p>

The macOS installer defaults to prefix `~/.local` and the CLI command `~/.local/bin/tsubasa-sharp`. The installed app auto-detects that default installation outside its bundle. With a custom `--prefix`, start the app with `TSUBASA_CLI_PATH` set to the installed CLI executable.

### Profiles

A profile stores the endpoint, tuning, carrier (`auto`, `udp`, `fake-tcp`), optional `lookName`, and `upstreamStreams`. It has a name and ID and identifies a password environment variable (default `TSUBASA_PASSWORD`); it never stores a plaintext password. The app asks for or reads the password when starting. Importing a share URI keeps the password for that running app; subsequent starts can use the stored environment-variable name in the desktop process, which may not inherit a variable exported only in another shell. Export is secret-free by default and can be copied to the clipboard or shown as a QR code; use the explicit secret-sharing output only with a trusted recipient. A share URI or PNG QR includes the password.

A new profile starts from the [recommended preset](configuration.md#presets): name `recommended-v1`, host `127.0.0.1`, port `443`, carrier `auto`, TLS-record obfuscation, FEC `16/0`, HARQ/reorder off and no Look name. The **Starting setup** selector offers **Recommended** and **Upstream-compatible** only for a new profile. Editing an existing profile hides the selector and never silently overwrites its fields. Switching a draft to Upstream-compatible clears the Look host (the hint says so) and applies the baseline: obfuscation off, no Look, `postQuantum: auto` on a server. It keeps what you typed for name, host, port, password, ID, environment variable and upstream streams. Setting a valid Look name on a recommended draft turns TLS obfuscation off; Look requires a UDP-compatible carrier and fake-TCP is rejected.

Only the common fields are shown first. **Show/Hide advanced connection options** reveals the rest and expands automatically for non-default settings or validation errors. Name, host, port, server password, ID, environment variable, **UpstreamStreams** and **LookName** are editable. Server password input is used for the running app and is not saved into the profile. Changes are written to the same version-1 profile catalog as `tsubasa-sharp profile`. The catalog lives under the current user's local application data (`TsubasaSharp/profiles`); use the CLI `--dir` option or `profile list --json` to locate or target a non-default catalog.

When an imported share uses an ID that already exists, the primary action is **Import as a copy (keep both)**: the existing profile and password are preserved, and the copy gets a new ID suffix (for example `-2`), a ` (copy)` display name and its own password. **Replace** is styled as a danger action. The active profile shows an **Active** badge and hides the redundant **Set active** button.

### Capture modes

| Mode | Behavior | Important limits |
| --- | --- | --- |
| TUN | Creates a local interface via the bundled helper, installs routes and DNS policy, and forwards TCP, DNS/UDP and synthetic fake-IP traffic to the relay. | Requires elevation and platform tooling; default gVisor helper must exist; not a kill switch; local capture uses TSMS/1 by default or CapStream when the profile selects upstream streams; neither is the Layer 3 TSLV gateway. |
| System proxy | Applies OS proxy settings and journals the previous state for restoration. | Only applications that honor those settings; no UDP; backend coverage differs by OS. |
| None | Runs the local engine without modifying routing or system proxy state. | No automatic interception. |

`CapturePreferences.DefaultForPlatform` selects TUN wherever the host supports it, so fresh Windows, Linux and macOS installations start on TUN when no capture file exists. `--netstack managed` or the Settings checkbox selects the managed in-process stack explicitly. TUN does not silently fall back to managed when the gVisor helper is missing: the child fails with `E_TUN_GVISOR_HELPER`. The helper is a child process speaking framed raw IP packets over standard input/output and a loopback TCP bridge to the host. It never opens a TUN device itself. Lookup checks an explicit path (`--gvisor-helper`), `TSUBASA_GVISOR_HELPER`, locations next to the executable and native runtime directory, then `PATH`.

Stored capture preferences fail closed. If `capture.json` exists but is empty, oversized, unreadable, malformed, a directory or contains invalid values, the Settings/capture card reports **Invalid**. **Start** and **Restart** return `Error`/`Failed` without launching a backend or applying capture; the app does not fall back to plaintext UDP, a system proxy or default capture. Saving valid options or selecting a capture mode rewrites a valid file and clears the warning. Capture transitions are serialized: changing mode during a start, updating preferences during a gated start or retrying after a readiness timeout cannot orphan a launched backend. A retry waits for the previous helper to exit and clean up before starting another.

Platform setup:

- **Windows:** install and run the packaged app. It carries the official Wintun DLL for the matching architecture and checks for an existing adapter, creating one by default (`--create-adapter`). Linux and macOS installs do not create Windows adapters. Driver installation may require Administrator. TUN also requires elevation. The app requests UAC `runas` and passes an internal handshake so the elevated child keeps the invoking user's data directory. The UI waits for its readiness marker; a live child without the marker does not time out automatically.
- **Linux:** TUN needs root or `CAP_NET_ADMIN` for the interface and routes, `iproute2` (`ip`), and `resolvectl` or `resolvconf` for DNS. Captured upstream sockets that opt into direct bypass may need `CAP_NET_RAW` for `SO_BINDTODEVICE`. The desktop app requests elevation with `pkexec` and falls back to instructions for running `tun` under `sudo` if polkit is unavailable. The CLI never escalates itself.
- **macOS:** uses a `utun` control socket, `/sbin/ifconfig`, route and `/usr/sbin/networksetup`. It needs root or the system networking entitlement. The kernel selects the actual `utunN` name; the requested default interface is `utun`. On macOS, legacy stored `tsubasa0` is migrated to `utun`; other accepted interface values are `auto` or an explicit canonical `utunN` (`utun0` through `utun65534`, no leading zeros). Invalid macOS names fail save or start validation before elevation. The app requests elevation with `osascript`. TUN is unavailable without the required privileges.

Fake-TCP is a carrier for the relay session and is separate from TUN capture. Desktop profiles can select it for relay/socks5/TUN sessions. Linux x64/arm64 needs raw-socket privileges and scoped RST suppression; Windows x64 needs Administrator and WinDivert. Windows arm64 and macOS do not support it. See [Carriers](protocol.md#carriers).

### TUN settings

The Settings page stores `capture.json` through the shared capture-preferences model. TUN-specific controls are collapsed behind **Show/Hide advanced TUN options** and platform-gated. The section expands automatically when invalid stored preferences need attention. Its controls include:

- capture mode and managed-stack checkbox, IPv6 checkbox, interface name, MTU and optional IPv4 relay address override;
- rules path and a rule-manifest path; Linux `resolvconf` backend selection; journal path;
- DNS transport UDP, TCP, DoH or DoT, matching server URLs/host/port, plain DNS server list, bootstrap IPv4 addresses and TLS server name;
- system DNS server override, and on Windows the create-adapter switch and optional Wintun DLL path.

The process builder maps these to `tun --profile PATH --control --stop-on-stdin-eof --netstack gvisor|managed` plus the applicable flags. MTU `1400` and the platform-default interface are omitted because they are defaults. Stopping closes the helper's stdin to request cleanup. Only helper exit code `0` is shown as Stopped with routes and DNS restored. A nonzero or unknown exit code, or a stop timeout, produces Error with restoration explicitly unconfirmed instead of claiming cleanup; a retained recovery journal must be recovered before assuming traffic bypasses the tunnel. Some controls are CLI-only: `--gvisor-helper PATH`, `--run-seconds`, `--password`, `--l3-vpn` and its addresses, and advanced rule/socket-protection choices. Invalid active TUN DNS fields fail save validation; inactive fields are draft input. Preferences affect the next Start or restart, not an active session. See [Configuration](configuration.md#desktop-capture-preferences) for persisted names and validation rules.

Normal IPv4 TUN uses fake-IP DNS. `--ipv6` enables dual-stack normal TUN on Windows and Linux, disables fake-IP and configures both the direct and proxy DNS tiers so real A and AAAA answers can resolve. In this mode non-MATCH domain rules with action `PROXY` are refused before capture starts; non-MATCH `REJECT` is enforced only at DNS answers, not for later raw-IP flows. UDP relay flows use capability `0x100`; standard direct UDP datagrams do not carry arbitrary TUN UDP destinations. DNS is sent through configured tunnel transports or the system resolver as chosen; DoH/DoT validate certificates and hostnames and do not fall back to plaintext. `--linux-dns-backend resolvectl` is the default; `resolvconf` journals replacement of `/etc/resolv.conf` so exact contents and symlink state can be restored. A system DNS override must be a usable host inside the tunnel subnet and cannot be the tunnel address, upstream address or relay bypass. The default ruleset has one manual relay group and `MATCH,PROXY`; rules files are local policy, not downloaded rule subscriptions. See [TUN rules](configuration.md#tun-rules) for the accepted subset.

### Elevation and updates

Capture requires moving an already running app's engine to an elevated child. The original window waits for readiness and exposes no cancel control for an in-flight OS prompt. Closing the original window only stops waiting; it does not dismiss the OS prompt or terminate an elevated child that becomes ready. The elevated process may create or update journal and preference-adjacent files under its elevated identity; keep application data writable to it and avoid UNC or reparse-point paths. Elevation and prompt handling have automated coverage with injected channels, not live OS prompt tests.

The **Updates** card checks only on explicit request. By default it reads the latest official signed feed for the stable channel and stages the desktop asset for this runtime. `TSUBASA_UPDATE_FEED` and `TSUBASA_UPDATE_CHANNEL` override the location/channel; selecting a non-stable channel requires an explicit feed override. The GUI uses its built-in demo trust store and accepts no custom trust-key field. It verifies feed signatures, metadata limits and archive digests, stages the archive transactionally, and shows the staged path with **Open folder**. It does not run the installer, replace the running app, or launch a background service. A feed signed by an ephemeral demo key different from the built-in demo key will not verify; see [Update verification](operations.md#update-verification). The CLI update commands accept an explicit feed and optional public-key material and stage files to a selected directory.

## Mobile apps

### Android

The universal APK targets arm64-v8a and x86_64. Its Avalonia UI includes profile management and a real `VpnService`; starting a session asks for Android VPN consent. The engine uses the shared managed stack and rule/DNS pipeline, with no desktop helper process or gVisor helper. New tunnel configuration enables IPv6 by default with a dual-stack local address, routes and DNS settings; relay carrier, `upstreamStreams` and `lookName` options are forwarded to the relay session. Unsupported carriers fail explicitly rather than being silently replaced; automatic carrier selection can settle on UDP where fake-TCP is unavailable.

Install by sideload. Releases are not published on Google Play. The APK uses a repository keystore when all optional Android signing secrets are configured; otherwise the workflow generates an ephemeral demo key. Updating a build signed with a different key requires uninstalling or restoring a backup of profiles. No in-app updater is included. The VPN engine resolves the password strictly by the selected catalog profile ID; it does not substitute another profile with the same display name, and stale prompts are released when the selected profile changes. The Android VPN path has not been validated on physical hardware in this repository; interface consent, routes and real-network behavior should be verified on the target device.

### iOS

The iOS app manages profiles and embeds a Network Extension packet-tunnel provider (`TsubasaPacketTunnelProvider`) that adopts the shared managed tunnel engine through a packet-flow device. The extension forwards profile transport options and enables IPv6 in its network settings with a managed data plane. It does not use the desktop gVisor helper or a privileged TUN host.

The normal release IPA is ad-hoc signed. Stock iOS will not activate a Network Extension signed that way, so only profile management and inspection work. Tunnel use requires re-signing both the outer app and `PlugIns/*.appex` with a paid Apple Developer team, matching App IDs and provisioning profiles, and Network Extensions and App Groups capabilities. A release workflow path can produce an Apple-signed IPA when the complete set of optional iOS repository secrets is configured; a partial set fails the build. See [Signing releases](development.md#release-workflow). Deleting an iOS profile removes its corresponding secret from the app's Keychain store. Startup adoption of a system VPN session is serialized through a single gate, so relaunching the app cannot adopt the same session twice. No iOS app is distributed through an app store, and no app-store update mechanism exists. The embedded extension's runtime has not been device-validated here; its plist and project switches have static checks.

## Command line

Every release archive carries the NativeAOT native executable (`tsubasa-sharp.exe` on Windows). The server archives expose the same client commands; use the desktop archive's `cli/` directory if you specifically want the bundled copy. `--help` and per-command `--help` report the exact options, defaults and JSON schemas.

### Local SOCKS5 and HTTP proxy

```sh
export TSUBASA_PASSWORD='your-password'
tsubasa-sharp socks5 --listen 127.0.0.1:1080 --server vpn.example.com:443 --control
tsubasa-sharp socks5 --profile /path/to/profile.json --system-proxy
```

`socks5` listens on loopback by default and has no client authentication; do not expose it to untrusted networks. A connection beginning with `0x05` is handled as SOCKS5 no-authentication CONNECT. Other requests get a limited HTTP proxy: CONNECT tunnels, or one absolute-form HTTP/1.x request rewritten to origin form. Hop-by-hop proxy headers are stripped, target authority sets Host, and keep-alive, WebSocket upgrade, SOCKS5 BIND and UDP ASSOCIATE are not supported. Target hostnames are resolved at the relay.

Streams use TSMS/1 by default. A profile with `upstreamStreams: true` selects CapStream for the stream layer. There is no standalone flag to toggle upstream streams; import or edit a profile. The profile also supplies `carrier`, `lookName`, obfuscation and password environment-variable name; explicit flags override applicable values. FEC, HARQ and reorder profile fields are validated but ignored in stream mode with a warning. `--carrier auto` tries UDP first and fake-TCP when possible; `--look quic --look-name NAME` enables Look over UDP, which conflicts with obfuscation. `--pq off|auto|require` sets post-quantum policy; Look is inherently hybrid and rejects `off`. `--control` emits NDJSON lifecycle and stats events on stdout while logs stay on stderr. `--system-proxy` applies the OS proxy after the relay and listener are ready, keeps a restore ledger, and restores on normal exit, relay failure and Ctrl+C. A leftover ledger is recovered before a new change.

### TUN capture

```sh
export TSUBASA_PASSWORD='your-password'
tsubasa-sharp tun --profile /path/to/profile.json --control
tsubasa-sharp tun --profile /path/to/profile.json --netstack managed --rules my-rules.txt
```

`tun` is a foreground, privileged command. It loads the profile, selects the relay session's carrier/stream/Look options, creates the interface and policy, journals changes for recovery and restores them on clean shutdown (`--run-seconds` and Ctrl+C). It defaults to the gVisor helper for TCP; `--netstack managed` explicitly selects the in-process stack. Capture is local TUN functionality: TCP uses TSMS/1 by default, or the selected CapStream when the profile sets `upstreamStreams: true`; UDP uses the private authenticated relay extension, and DNS follows rules. Layer 3 rejects `upstreamStreams`. It is not a transparent upstream-compatible VPN.

`--ipv6` enables dual-stack normal capture on Windows and Linux and disables fake-IP; the default IPv6 tunnel address is `fd00:111:222::1/126`. Relay-IP override remains IPv4. macOS CLI TUN support uses `utun`. Normal TUN DNS transports are UDP, TCP (port 53), DoH (HTTPS URL) and DoT (host, default port 853). The default plain DNS servers are `1.1.1.1,9.9.9.9`; without a tunnel DNS sink they remain on the OS bypass. `--dns-bootstrap` pins IPv4 addresses for dialing an encrypted DNS hostname and `--dns-server-name` sets TLS verification/SNI; certificates and hostnames are verified and there is no plaintext fallback. Encrypted DNS cannot be combined with `--dns`. See [Configuration](configuration.md#tun-rules) and [DNS](configuration.md#tun-dns-and-journal) for accepted rules, fake-IP behavior and recovery journal details.

### Layer 3 VPN client

```sh
tsubasa-sharp tun --profile /path/to/profile.json --l3-vpn --l3-address 10.111.222.1
```

`--l3-vpn` is separate from normal proxy TUN. It completes a TSLV/1 handshake inside an authenticated session, receives a client address from the gateway configuration, and exchanges complete raw IPv4 packets; add `--ipv6 --l3-ipv6-address ADDRESS` for IPv6. The tunnel local IPv4 default is `10.111.222.1`. The server's `vpn` object must enable the userspace gateway and allow the client, destination networks and local addresses. Layer 3 always uses the managed netstack; the gVisor helper is not run. It disables fake-IP, rules and the in-process DNS interceptor, so OS DNS stays on the bypass unless `--system-dns` is set. Only UDP DNS transport is accepted for this mode. It rejects profiles with `upstreamStreams: true`. The userspace forwarder handles TCP, UDP and ICMP echo to gateway-owned addresses; fragments and unsupported protocols are dropped. It is not exposed in the desktop GUI, does not interoperate with upstream VPN/gateway protocols, and has not been validated as a live administrative/runtime end-to-end path in this repository.

### Relay, direct UDP and multipath

`relay` is a flag-driven relay for local or test setups. It supports `--carrier`, `--pq`, and `--look quic --look-site HOST:PORT --look-shape PATH`; `serve` is preferred for installed relays because it uses a strict configuration file. Relay non-Look sessions use TSMS/1 or CapStream when requested. The relay's UDP extension is not upstream DATAGRAM semantics.

`client` and `server` are the direct UDP endpoint commands. They omit the relay's stream/extension layer and use matching FEC/HARQ/reorder/obfs settings. `client --paths N` opens 1..16 UDP sockets (one platform endpoint each) and `--carry K` permits 0..16 extra carry paths (0 means unlimited). The server records multiple paths and reports; the client learns endpoints. Library primitives cover authenticated endpoint roaming/learning, RTT and loss reports, dead-path selection, and InPlaceOf send-placement/replacement. Packet transfer is wired for the application UDP socket path only, not the complete FEC/HARQ/queue stack. Paths are chosen at startup; there is no automatic client-triggered replacement or rekey. The hop codec API has no shipped CLI flag or production caller. Direct client/server do not offer Look, relay streams, mobile support or upstream multipath negotiation. See [Multipath and roaming](protocol.md#multipath-and-roaming).

### Profiles, system proxy and updates

`profile create --server HOST:PORT [--preset recommended|upstream-compatible|basic] [--name NAME] [--look-name NAME] [--carrier auto|udp|fake-tcp] [--env ENV] [--id ID] [--overwrite] [--json]` creates a profile without needing a share. It starts from the recommended preset by default, never reads, generates, saves or prints a password, and stores only the environment-variable name (default `TSUBASA_PASSWORD`). `profile list`, `show`, `use`/`activate`, `delete`, `import` and `export` operate on the shared catalog; `--dir PATH` selects another. `use` validates a profile and atomically writes the active pointer without touching running clients. `delete` removes only the profile file; if it was active, the pointer remains and reports `missingProfile`. `import` decodes one share URI or share file, saves a slug or `--id` name, refuses an existing ID without `--overwrite`, activates only when nothing is active, and never stores or prints the password. `export` defaults to a secret-free diagnostic document. `export --share-uri` is explicitly secret and reads the password from the profile's environment variable. Secret-free exports are not importable as working shares because they omit the password; the URI or full share file is required. Profile commands print JSON with `--json`; usage failures exit `2`, operational errors exit `1` with stable `E_PROFILE_*` or `E_SHARE_*` codes.

`system-proxy status|enable --endpoint HOST:PORT|disable|recover` manages the OS proxy ledger without running a tunnel; `--json` and `--data-dir` are available. Windows system proxy covers WinINet settings only. macOS and GNOME use their platform proxy backends where present; unsupported environments report no usable backend. Existing settings are journaled before changes. A failed restore blocks further automatic changes until `recover` succeeds. See [Operations](operations.md#system-proxy-control).

`update check` and `update download` require an explicit feed via `--feed` or `TSUBASA_UPDATE_FEED`. They verify signed feed metadata with the built-in demo key or an explicitly paired public-key/key-ID setting, enforce HTTPS and size limits, and stage verified archives. They never execute or install the archive. The desktop app has its own feed check described above. There is no mobile update UI.

### Local control events

`socks5 --control` and `tun --control` write newline-delimited JSON to stdout. Ready events identify `socks5` with bound `listen` and `server`, or `tun` with `command: tun`, interface, netstack, IPv6 flag and server. Stats events every 500 ms contain `timestampMs`, `activeConnections`, `totalConnections`, `bytesUp` and `bytesDown`. The SOCKS5 stream also emits a `health` event after its peer-reachability probe. A final `stopped` event ends the stream. Without `--control`, status is human-readable. Exit `0` is clean shutdown, `1` runtime/failure and `2` usage. Logs remain on stderr so parsers can consume stdout.
