# Getting Started

**English** | [简体中文](../zh-CN/getting-started.md) · [Project README](../../README.md)

This walkthrough starts a foreground relay, connects a client, and checks the result. A foreground run shows errors directly; [Server](server.md) covers the installed service layouts.

## What you need

- A reachable address and port for the relay, and a firewall/NAT rule that admits the traffic. The relay opens outbound destination connections itself.
- Tsubasa-Sharp releases for the server and client platforms from [GitHub Releases](https://github.com/Aloento/Tsubasa-Sharp/releases/latest), or the [one-click installers](../../README.md#install) that download and verify them for you. If you unpack an archive manually, verify it against `SHA256SUMS` and read `SIGNING.txt`.
- A session password. Prefer an environment variable. Share URIs, server configuration, terminal QR output and QR images contain the password in plaintext.
- For TUN capture: a supported host and the required privileges. Windows packages include Wintun and the gVisor helper; Linux TUN needs root or `CAP_NET_ADMIN`, `iproute2`, and `resolvectl` or `resolvconf`. The desktop app requests elevation. Android asks for VPN consent. The stock iOS IPA cannot activate its Network Extension; see [Client](client.md#mobile-apps).

## 1. Start a server

### Installed server

Run one command from the latest release:

```powershell
# Windows: already-elevated PowerShell
irm https://github.com/Aloento/Tsubasa-Sharp/releases/latest/download/install-server-en.ps1 | iex
```

```sh
# Linux
curl -fsSL https://github.com/Aloento/Tsubasa-Sharp/releases/latest/download/install-server-en.sh | sudo bash

# macOS (Apple silicon, per-user)
curl -fsSL https://github.com/Aloento/Tsubasa-Sharp/releases/latest/download/install-server.zsh | zsh
```

The bootstrap scripts resolve the latest stable release, download the archive and `SHA256SUMS`, verify the checksum and call the bundled installer. They also accept an offline archive beside the script when run as downloaded files.

Bootstraps follow redirects explicitly: HTTPS is required and a redirect to plain HTTP is refused (only validated loopback development URLs may use HTTP). When an archive is selected, its embedded `VERSION` must match the requested or inferred version before any installer runs. The Linux server wrapper also refuses to run over an existing rollout ledger and points to the signed upgrade workflow.

- Windows: the installer creates the auto-start LocalSystem service `TsubasaSharpServer` under `%ProgramData%\Tsubasa-Sharp\server`. It needs an elevated shell. The localized `install-server-zh-CN.ps1` works when run as a downloaded file; for a bare `irm ... | iex` use the English wrapper above. Pass `-NoService` (or compatibility alias `-NoTask`) to stage files for the current user without registering a service.
- Linux: the script installs a versioned NativeAOT payload, enables the hardened `tsubasa-sharp.service`, bootstraps the signed rollout record and keeps the configuration under `/etc/tsubasa-sharp`. Never rerun the bootstrap installer over an existing rollout; use the signed upgrade flow in [Server](server.md#upgrading-and-rollback).
- macOS: the server CLI script installs the CLI and a starter configuration under your user directories, prints the foreground `serve` command and installs no launchd daemon. No `sudo` is needed. Supervise `serve` yourself or unpack the arm64 server CLI archive manually.

### Foreground setup

With `tsubasa-sharp` available from a release archive or source build:

```sh
tsubasa-sharp setup server --port 443 --host vpn.example.com --config server.json --uri-file share.txt
tsubasa-sharp serve --config server.json
```

`setup server` generates a random password, writes a strict v1 `server.json` with owner-only permissions where supported, and places the secret share URI in `share.txt`. Without `--uri-file`, it prints the URI and terminal QR. Copy the URI through a private channel. `--host` is what clients will dial; choose a reachable public address or DNS name. `serve` runs until Ctrl+C and writes heartbeat state read by `tsubasa-sharp status`.

The default `recommended` preset writes `mode: relay`, `transport: auto`, profile name `recommended-v1`, baseline FEC settings (`16` generation sources, `0` repairs, HARQ and reorder off), `obfsPrefix: tls` and `postQuantum: require`. The relay accepts authenticated sessions, opens destination connections, resolves target hostnames, and serves TSMS/1 streams plus the authenticated relay UDP extension; it can also offer the upstream CapStream stream layer. New clients also start from the recommended preset, so they match these defaults. See [Presets](configuration.md#presets) for every value.

If clients are older or cannot offer hybrid post-quantum negotiation, create the server with `--preset upstream-compatible` (alias `basic`), which writes `obfsPrefix: off` and `postQuantum: auto`, and use a client with obfuscation off. Explicit `--pq` and `--transport` values override the preset. To offer the QUIC-like Look endpoint instead of outer obfuscation, add `--look-site HOST:PORT`: it forces obfuscation off, requires UDP-compatible transport and rejects fake-TCP, the upstream-compatible preset or `--pq off`. The host is resolved during setup but not probed, and there is no fallback. See [Configuration](configuration.md#server-configuration) for every field.

For a loopback experiment on one machine:

```sh
tsubasa-sharp setup server --port 443 --host 127.0.0.1 --config server.json --uri-file share.txt --force
tsubasa-sharp serve --config server.json
```

`--force` is needed if those files already exist; use fresh names instead if you want to keep earlier output. The loopback URI is local-only. Setup never opens a firewall port, starts a service, or checks Look-site reachability.

## 2. Connect a client

### Desktop

1. Start the app for Windows, Linux, or macOS and open **Profiles**.
2. Import the share URI from `share.txt`, or create a profile. A new profile starts from the recommended preset and shows a **Starting setup** selector for **Recommended** or **Upstream-compatible**; the selector is hidden when editing an existing profile. Enter the password separately or export an environment variable matching the profile's `passwordEnvironmentVariable` (default `TSUBASA_PASSWORD`). A profile never stores the plaintext password. An imported share URI supplies the password to that running app; standalone CLI code later needs the environment variable. The editor stores carrier, `upstreamStreams` and `lookName` when you configure them. The rest of the connection fields sit behind **Show/Hide advanced connection options** and expand automatically for non-default settings or validation errors. If the ID in an imported share already exists, choose **Import as a copy (keep both)** to keep the old profile and create one with a new ID and its own password.
3. Select the profile, go to **Dashboard**, and press **Start**. Lifecycle states report the local engine and session; they are not an internet reachability test.
4. In **Settings**, confirm **Capture mode**. TUN is the fresh-install default on Windows, Linux and macOS when available. Without local privileges, Start reports the problem and offers elevation; the app requests UAC, `pkexec`, or `osascript` as appropriate and keeps your user data directory for the elevated child. If an existing `capture.json` is invalid, Settings warns and Start fails without applying capture or falling back to another mode; save valid options to repair the file.
5. For TUN, open **Show/Hide advanced TUN options** and leave netstack on the default gVisor helper unless you deliberately select managed. The section expands automatically when invalid stored preferences need attention. The helper is packaged next to the app and must exist. Adjust IPv6, rules, DNS, MTU and interface fields here; they apply at the next Start and are validated when saved. Normal TUN IPv6 on Windows and Linux disables fake-IP; non-MATCH domain rules with action `PROXY` must be removed in that mode, and non-MATCH `REJECT` applies only to DNS answers.

| Mode | Does | Limits |
| --- | --- | --- |
| TUN | Creates a local interface, captures TCP and UDP, applies rules and DNS policy, sends traffic to the relay. | Elevated app; platform prerequisites; not a kill switch. Desktop TUN is local capture over TSMS/1, not the Layer 3 gateway. |
| System proxy | Writes supported OS proxy settings and keeps a restore ledger. | Only proxy-aware applications are covered; UDP is not. |
| None | Starts the local engine without touching OS routing or proxy state. | Point applications at a local listener yourself. |

Capture preferences are stored separately from profiles. On Windows, Wintun is bundled; the app passes `--create-adapter` by default so it can create its adapter if absent. Linux needs `iproute2` and a DNS backend. macOS uses the kernel-assigned `utun` interface. See [Client](client.md#capture-modes) and [Configuration](configuration.md#desktop-capture-preferences).

### Command-line proxy

The mixed proxy listener has no authentication of its own, so keep it on loopback. FEC, HARQ, and reorder profile fields are ignored with a warning on this stream path.

```sh
export TSUBASA_PASSWORD='your-password'
tsubasa-sharp socks5 --listen 127.0.0.1:1080 --server vpn.example.com:443 --carrier auto --control
```

Point a SOCKS5 CONNECT or supported HTTP-proxy client at `127.0.0.1:1080`. Target hostnames are resolved by the relay. `--carrier auto` tries UDP and then fake-TCP on platforms that support it; `--look quic --look-name NAME` selects Look mode instead. By default the session uses TSMS/1 streams; use a profile with `upstreamStreams: true` (edited in the desktop profile editor or imported from a share) to select CapStream. There is no separate `socks5 --upstream-streams` flag. `--pq off|auto|require` selects the post-quantum policy.

The CLI shares the desktop profile catalog. Catalog IDs identify entries; commands that accept `--profile PATH` need the profile file path (`<catalog>/<id>.profile.json`). `profile use` changes only the active pointer and does not launch clients. For example, with the default catalog:

```sh
export TSUBASA_PASSWORD='your-password'
tsubasa-sharp profile import --uri 'tsubasa-sharp://v1/share?...' --id office
tsubasa-sharp profile use office
tsubasa-sharp profile list --json
tsubasa-sharp profile export office
tsubasa-sharp socks5 --profile /path/to/TsubasaSharp/profiles/office.profile.json --listen 127.0.0.1:1080
```

`profile import` also accepts `--file share.txt`, defaults the ID from the profile name, and activates it only if no profile is active. Import discards the password; it does not print or store it. `profile export --share-uri` is a separate, explicitly secret output that reads the profile's environment variable. Substitute your real catalog path shown by `profile list --json`. See [CLI Reference](cli.md#profile).

### Mobile

Android: install the universal APK by sideloading, add or import a profile, then press Start and approve VPN consent. The engine uses dual-stack IPv4/IPv6 TUN settings and forwards transport preferences; physical-device VPN behavior is not validated by this repository.

iOS: the ad-hoc signed IPA supports profile management and inspection. Activating the embedded packet-tunnel provider on a stock device requires re-signing the app and extension with a paid Apple Developer team, matching App IDs, provisioning profiles and entitlements. The repository's release workflow can produce that signed IPA when all optional iOS signing secrets are configured. Runtime device validation is still absent. Neither mobile app is distributed through an app store.

## 3. Verify

- On the server, `tsubasa-sharp status --json` reports a fresh heartbeat after `serve` binds. `stopped` is a clean stop; an absent, stale, or invalid state file reports `unknown`. Cross-check the service manager if needed.
- On the client, `tsubasa-sharp doctor --profile /path/to/profile.json` performs an offline preflight: executable, cryptography self-checks, profile validation, carrier availability and optional listener configuration. It does not contact the remote server.
- Through the local proxy, load a page. A failed handshake usually means wrong endpoint or filtering, wrong password, or mismatched settings. A recommended server requires hybrid post-quantum key exchange and `obfsPrefix: tls` on clients; a client with obfuscation off connects only to an `upstream-compatible`/`basic` server or one started with `--pq auto` and matching obfuscation. The `serve` configuration baseline for relay mode is generation `16`, repairs `0`, HARQ and reorder off; those stream-layer fields are ignored there.
- Carrier selection: `--carrier auto` starts with UDP and, where probing succeeds, adds fake-TCP to the same session. `fake-tcp` requires Linux x64/arm64 raw sockets and scoped RST suppression, or Windows x64 with WinDivert and Administrator. Windows arm64 and macOS fail explicitly. The carrier is fixed after connection; there is no live migration.
- With TUN, confirm the interface and default route while running. Stop cleanly and verify previous routes and DNS return. If a previous run ended uncleanly, run recovery before starting another session; see [Operations](operations.md#tun-recovery). `tsubasa-sharp doctor --recovery --json` checks local recovery artifacts without restoring or changing them; a pending report can be normal during capture and should be rerun after stopping.

## Next steps

- [Server](server.md): services, configuration, transport, upgrades and rollback.
- [Client](client.md): desktop operation, mobile signing and CLI tunnels.
- [CLI Reference](cli.md): commands, flags and structured output.
- [Protocol](protocol.md): session details and the exact upstream compatibility matrix.
- [Security & Privacy](security.md): trust boundaries, secrets and privileged components.