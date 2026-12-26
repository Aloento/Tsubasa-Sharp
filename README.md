# Tsubasa-Sharp

**English** | [简体中文](README.zh-CN.md) · [简体中文文档](docs/zh-CN/index.md)

<p align="center"><img src="assets/branding/Tsubasa-Sharp.jpeg" alt="Tsubasa-Sharp logo" width="170" /></p>

Tsubasa-Sharp is a self-hosted network tunnel for your own server. Run the relay where clients can reach it, then connect with the desktop app, Android or iOS app, or the `tsubasa-sharp` command line. Traffic enters through a local proxy or TUN capture and travels in encrypted sessions to the relay, which opens outbound connections on your behalf.

## Screenshots

<p align="center"><img src="assets/screenshots/dashboard-en.png" alt="Tsubasa-Sharp desktop dashboard" width="900" /></p>
<p align="center"><em>Dashboard: check connection status and start or stop the tunnel.</em></p>

<p align="center"><img src="assets/screenshots/profiles-en.png" alt="Tsubasa-Sharp profiles page" width="900" /></p>
<p align="center"><em>Profiles: manage servers, starting presets and advanced connection options.</em></p>

<p align="center"><img src="assets/screenshots/profiles-new-en.png" alt="Tsubasa-Sharp new profile editor" width="900" /></p>
<p align="center"><em>New profile: pick a starting setup, then fill in the everyday connection fields.</em></p>

<p align="center"><img src="assets/screenshots/settings-en.png" alt="Tsubasa-Sharp settings page" width="900" /></p>
<p align="center"><em>Settings: choose the capture mode and expand advanced TUN options when needed. The <a href="docs/en/client.md#desktop-app">Client guide</a> covers every view.</em></p>

## Install

Install the desktop app with one command. The bootstrap script resolves the latest stable release, downloads the matching archive and `SHA256SUMS`, verifies the SHA-256 checksum, and runs the bundled verified installer. Desktop installs are per-user and need no administrator rights.

**Windows desktop (PowerShell):**

```powershell
irm https://github.com/Aloento/Tsubasa-Sharp/releases/latest/download/install.ps1 | iex
```

**Linux desktop:**

```sh
curl -fsSL https://github.com/Aloento/Tsubasa-Sharp/releases/latest/download/install.sh | bash
```

**macOS desktop:**

```sh
curl -fsSL https://github.com/Aloento/Tsubasa-Sharp/releases/latest/download/install.zsh | zsh
```

To run the server side, choose one of these:

**Windows server** (run in an already-elevated PowerShell; the installer creates the service):

```powershell
irm https://github.com/Aloento/Tsubasa-Sharp/releases/latest/download/install-server-en.ps1 | iex
```

**Linux server:**

```sh
curl -fsSL https://github.com/Aloento/Tsubasa-Sharp/releases/latest/download/install-server-en.sh | sudo bash
```

**macOS server CLI** (Apple silicon, per-user; no daemon):

```sh
curl -fsSL https://github.com/Aloento/Tsubasa-Sharp/releases/latest/download/install-server.zsh | zsh
```

The macOS server script installs the CLI and a starter configuration under your user directories, prints the foreground `serve` command, and installs no launchd daemon; no `sudo` is required. The Windows server script needs an elevated shell. For localized server wrappers, use the `-zh-CN` files from the release; run them as downloaded files rather than piping the UTF-8 BOM script through `irm | iex`, for which the English wrapper above is the supported choice.

To pin a release instead of following the latest stable one, export `TSUBASA_VERSION` in the shell that runs the script before the same command, for example `export TSUBASA_VERSION=0.4.0` for the Linux and macOS desktop commands and the macOS server CLI. For the `sudo` Linux one-liner use `curl -fsSL https://github.com/Aloento/Tsubasa-Sharp/releases/latest/download/install-server-en.sh | sudo TSUBASA_VERSION=0.4.0 bash`. In PowerShell set `$env:TSUBASA_VERSION = '0.4.0'` before `irm`. Supply the version without a leading `v`; run scripts as files with `--version`/`-Version` instead of the environment variable if you prefer.

Prefer a manual download? Pick the desktop archive for Windows x64/arm64, Linux x64/arm64 or macOS arm64 on [GitHub Releases](https://github.com/Aloento/Tsubasa-Sharp/releases/latest), unpack it, and run its bundled installer. Server CLI archives and checksums are on the same release. Scripts are not yet exercised on real Linux or macOS installation paths in CI, and the zsh scripts are not syntax-checked there; see [packaging](packaging/README.md) for the verification scope.

## What you can do

- **Run your own relay.** The Windows installer registers an auto-start LocalSystem service; the Linux installer prepares a hardened systemd unit and signed rollout workflow. A standalone server CLI is available for every supported platform.
- **Capture traffic on the desktop.** Choose **TUN**, **System proxy**, or **None**. A fresh TUN installation creates a local interface, applies routing and DNS policy, and terminates TCP with the bundled gVisor helper by default. A managed stack is the explicit alternative.
- **Use local proxies or a TUN device from the CLI.** `socks5` exposes a mixed SOCKS5/HTTP listener on loopback, `tun` manages the system interface and its recovery journal, and `relay` forwards through an upstream relay. `client` and `server` expose the direct UDP tunnel.
- **Select a carrier.** UDP is the baseline. Fake-TCP is available for relay, SOCKS5 and TUN sessions on Linux x64/arm64 and Windows x64. `auto` tries UDP, then fake-TCP where supported.
- **Start from a working preset.** New profiles and `setup server` default to `recommended`: carrier `auto`, TLS-record outer obfuscation, FEC `16/0`, HARQ/reorder off and, on the server, a required hybrid ML-KEM session. `upstream-compatible` (alias `basic`) restores the previous baseline with obfuscation off and opportunistic post-quantum negotiation.
- **Negotiate a hybrid post-quantum session.** Endpoints advertise ML-KEM-768 through CapPq; `off`, `auto` and `require` are available per command or server configuration. The recommended server setup requires the upgrade, while Look mode is inherently hybrid (X25519 + ML-KEM-768).
- **Share and manage profiles.** The CLI `profile` commands and desktop app use the same on-disk catalog. Profiles store the name of a password environment variable, not the password. Share URIs and QR images contain the password in plaintext.
- **Route selected traffic over IPv6.** Server and client listeners accept IPv6 literals and dual-stack wildcards. Normal TUN sessions on Windows and Linux have opt-in IPv6 alongside IPv4; the Layer 3 VPN mode is a separate raw-IP gateway feature.

<p align="center"><img src="assets/diagrams/architecture.svg" alt="Tsubasa-Sharp components: local entries, shared client core, carriers, relay and upstream network" width="900" /></p>

## Server

Server versions exist for Windows x64/arm64, Linux x64/arm64, and macOS arm64. The Windows and Linux server installers exist in English and Simplified Chinese; macOS uses the server CLI archive with your own supervisor. Prefer a manual install? Download the server archive from [GitHub Releases](https://github.com/Aloento/Tsubasa-Sharp/releases/latest) and use its bundled installer.

```sh
tsubasa-sharp setup server --host vpn.example.com --port 443
tsubasa-sharp serve --config /etc/tsubasa-sharp/server.json
```

`setup server` uses the [recommended preset](docs/en/configuration.md#presets) by default: carrier `auto`, `obfsPrefix: tls`, FEC `16/0`, no Look name, and `postQuantum: require`, with profile name `recommended-v1`. It generates a password, writes owner-only configuration where supported, and prints a secret share URI and terminal QR; it can also save them to files. Choose an address and port clients can reach and allow the traffic through your firewall and NAT. `setup server` does not configure a firewall or install a service. On Linux the default path is `/etc/tsubasa-sharp/server.json`; Windows and macOS default to a per-user path. The release installers create the system configuration for you.

Clients must then offer hybrid post-quantum key exchange and the same TLS-record obfuscation. For older or non-matching clients, create the server with `tsubasa-sharp setup server --preset upstream-compatible --host vpn.example.com --port 443` (alias `--preset basic`), which writes obfuscation off and `postQuantum: auto`. `--pq off|auto|require` and `--transport auto|udp|fake-tcp` remain explicit overrides. To run the QUIC-like Look endpoint instead of outer obfuscation, add `--look-site HOST:PORT`; setup resolves the site but does not probe it, requires UDP-compatible transport and rejects the upstream-compatible preset or `--pq off`.

`serve` reads a strict JSON relay configuration, accepts UDP and optionally fake-TCP on the same endpoint, and writes heartbeat state for `tsubasa-sharp status`. Optional settings enable a QUIC-like Look endpoint or the Layer 3 raw-IP gateway; hybrid post-quantum negotiation is controlled by `postQuantum`. See [Server](docs/en/server.md) for service operation, upgrades, rollback and recovery.

## Client

### Desktop app

Self-contained desktop builds are available for Windows x64/arm64, Linux x64/arm64, and macOS arm64. Add a profile under **Profiles** or import a share URI, select it, and press **Start** on the Dashboard.

In **Settings**, choose the capture mode:

- **TUN** is the default on a fresh installation on Windows, Linux, and macOS when the host supports it. The app requests elevation through UAC on Windows, `pkexec` on Linux, or `osascript` on macOS, and preserves your user data directory for the elevated child. Windows TUN uses the bundled Wintun driver library; Linux needs `iproute2` plus `resolvectl` or the `resolvconf` backend; macOS uses a kernel-assigned `utun` interface.
- **System proxy** updates the proxy settings your platform exposes and restores them through a journal. It covers only applications that honor those settings and does not carry UDP.
- **None** starts the local engine without changing routing or system proxy state.

If an existing `capture.json` is empty, oversized, unreadable, malformed or contains invalid values, the app warns and refuses Start/Restart until you save valid options or select a capture mode. It does not silently fall back to defaults, plaintext UDP or system proxy capture. Capture transitions are serialized: changing modes during a start or retrying after a readiness timeout waits for the previous helper to exit and clean up before another backend starts.

The default TCP terminator for desktop TUN is the bundled `gvisor-helper`. The app locates it next to the executable, in a native runtime directory, through `TSUBASA_GVISOR_HELPER`, or on `PATH`. A missing helper is an error; TUN does not silently switch to the managed stack. Choose managed explicitly in Settings or with `--netstack managed`. The helper is not used by the Layer 3 VPN mode.

A new profile in the desktop editor starts from the recommended preset (`recommended-v1`, `127.0.0.1:443`, TLS-record obfuscation). The **Starting setup** selector offers **Recommended** and **Upstream-compatible** only while creating a profile; editing an existing profile hides it and never rewrites its settings. Choosing Upstream-compatible clears the Look host (the hint explains this) and applies the baseline while keeping what you typed for name, host, port, password, ID, environment variable and upstream streams. A recommended draft with a valid Look name turns TLS obfuscation off; fake-TCP is rejected. Name, host, port, server password, ID, environment variable, **UpstreamStreams** and **LookName** are editable. Only the common fields are shown at first; **Show/Hide advanced connection options** reveals the rest and expands automatically for non-default settings or validation errors.

Importing a share whose ID already exists offers **Import as a copy (keep both)** as the primary action: the copy gets a new ID suffix (for example `-2`), a ` (copy)` display name and its own password, and the existing profile is left untouched. **Replace** is styled as a danger action. The active profile carries an **Active** badge and does not show a redundant **Set active** button.

In **Settings**, TUN fields (netstack, IPv6, rules and rule manifests, DNS transports, MTU, interface, relay address, system DNS servers, journal path, Linux DNS backend and Wintun options) sit behind **Show/Hide advanced TUN options**. The section expands automatically when invalid stored preferences need attention and hides fields that the current platform does not support. Advanced CLI-only controls include an explicit helper path, password override, run duration, control events, and some rule and socket-protection tuning. TUN is not a kill switch. The desktop app does not expose the Layer 3 VPN mode.

See [Client](docs/en/client.md#capture-modes) for operating details and the [Configuration guide](docs/en/configuration.md#desktop-capture-preferences) for persisted fields.

### Android and iOS

- **Android:** the universal APK bundles `VpnService` with the shared managed tunnel engine. Fresh sessions use IPv4/IPv6 dual-stack TUN settings by default, with relay carrier, upstream-stream and Look preferences forwarded. Fake-TCP outside UDP is rejected explicitly where unsupported. Sideload the APK; it is not on Google Play. Physical-device VPN validation is not part of this repository's test evidence.
- **iOS:** the app embeds a Network Extension packet-tunnel provider and forwards profile transport options. The ad-hoc signed release IPA cannot activate a Network Extension on a stock device. A release can be signed with a paid Apple Developer team when all optional iOS signing secrets are configured; both the app and extension must carry matching identities and entitlements. Without that signing, profile management and inspection remain available. The extension's runtime is not device-validated here.

Neither mobile app is distributed through an app store. See [Client](docs/en/client.md#mobile-apps) for installation and signing.

### Command line

The NativeAOT `tsubasa-sharp` executable ships in every server and desktop build. The CLI and GUI share the same profile catalog and active-profile pointer:

```sh
export TSUBASA_PASSWORD='your-password'
tsubasa-sharp profile import --uri 'tsubasa-sharp://v1/share?...' --id office
tsubasa-sharp profile use office
tsubasa-sharp socks5 --profile /path/to/TsubasaSharp/profiles/office.profile.json --listen 127.0.0.1:1080
```

`socks5` accepts SOCKS5 CONNECT and limited HTTP proxy requests. Its listener has no authentication of its own, so keep it on loopback. `profile use` only updates the active pointer; commands that take `--profile` need the profile JSON file path. For example, after the `profile use office` above, run `tsubasa-sharp tun --profile /path/to/TsubasaSharp/profiles/office.profile.json` to create the local interface with the gVisor helper by default. Use `--carrier auto|udp|fake-tcp`, `--pq off|auto|require`, and `--look quic --look-name NAME` where applicable. `client` and `server` provide a direct UDP tunnel with optional multipath (`--paths`, `--carry`). `doctor --recovery` adds a read-only check for a pending tunnel journal or system-proxy ledger. Commands, flags and JSON contracts are in the [CLI Reference](docs/en/cli.md).

On macOS the installer's default prefix is `~/.local`, with the CLI command at `~/.local/bin/tsubasa-sharp`. The installed app finds that default CLI outside its bundle. If you install with a custom `--prefix`, start the app with `TSUBASA_CLI_PATH` pointing to the installed CLI executable. See [Environment variables](docs/en/configuration.md#environment-variables).

## Platform support and limits

| Component | Release builds | Scope and requirements |
| --- | --- | --- |
| Server `serve` / `setup server` | Windows x64/arm64, Linux x64/arm64, macOS arm64 | Standalone CLI on all three OSes; service installers for Windows and Linux |
| Desktop app | Windows x64/arm64, Linux x64/arm64, macOS arm64 | TUN on all three OSes with elevation; bundled gVisor helpers for six RIDs |
| TUN helper | win-x64, win-arm64, linux-x64, linux-arm64, osx-x64, osx-arm64 | Go binary; default TCP terminator for normal TUN only, not Layer 3 VPN |
| Fake-TCP | Linux x64/arm64; Windows x64 | Linux raw sockets and scoped RST suppression; Windows x64 uses WinDivert and needs Administrator. Not available on Windows arm64 or macOS. |
| Android | Universal APK, arm64-v8a and x86_64 | Real `VpnService` engine; device runtime not validated here |
| iOS | arm64 ad-hoc signed IPA, optional Apple-signed build | App extension included; stock use needs paid-team signing; runtime not validated here |
| Layer 3 VPN | CLI `tun --l3-vpn` with relay or `serve` gateway | Managed netstack, raw IPv4/IPv6 packets over TSLV/1; gateway configuration required |

### Upstream compatibility

Tsubasa-Sharp is an independent implementation, not feature parity with upstream. Measured on a clean loopback with pinned upstream `tsubasa` binaries (`808c8d6b`):

- **Base v2 UDP session with ML-KEM, both directions.** An upstream client connects to our CLI server and our client connects to an upstream server, carrying a 2048-byte UDP echo through FRAG. Both runs require hybrid post-quantum key exchange; matched settings use UDP, one path, no obfuscation and baseline FEC/HARQ/reorder.
- **CapStream (upstream streams) over UDP, both directions.** Our `UpstreamStreams` harness against an upstream `relay.NewServer` driver exchanges a 131072-byte TCP echo with negotiated capabilities `0x8`; the upstream `relay.Client` against our CLI relay negotiates `0x9` (PQ plus CapStream) and exchanges the same echo.

These are real-binary loopback checks without added loss; they do not establish lossy or high-latency timing parity. Look/QUIC, fake-TCP, TUN, the relay UDP extension `0x100`, TSMS/1, multipath and the yamabiko harness are not measured as interoperable with upstream. Upstream adaptive FEC (`Rest`/`Wide`) is not implemented. The adaptive FEC rule here is based on acknowledged delivery falling below 50%, not on an upstream strategy. See the full [compatibility matrix](docs/en/protocol.md#upstream-compatibility) and the reproducible harness in [scripts/interop/upstream](scripts/interop/upstream/README.md).

### Security, signing, and limits

- The baseline relay encrypts sessions with AES-GCM. The obfuscation layer is PSK-keyed AES-CTR without an authentication tag; it is not a TLS/QUIC implementation and is distinct from Look mode. Look shapes UDP handshakes and packets to resemble QUIC but provides no TLS/TCP fallback or automatic site-shape probing.
- TUN is a local capture product over TSMS/1 streams, UDP relay extension and policy-aware DNS. It is not an upstream VPN gateway protocol. Layer 3 VPN is a separate, explicitly configured gateway mode using TSLV/1; it drops unsupported protocols and is not presented as a general-purpose VPN appliance.
- `socks5 --system-proxy` and the desktop proxy capture update OS proxy configuration through a restore ledger. They do not intercept every application and are not kill switches or anonymity systems.
- No update path installs a download automatically. Desktop **Settings → Updates** checks the official signed feed (or `TSUBASA_UPDATE_FEED`), verifies and stages a desktop archive, then shows its path and an **Open folder** action. CLI `update check` and `update download` require an explicit feed and verify against the supplied trust material. Android and iOS have no update UI.
- The default release bundle is signed with an ephemeral demo key unless release signing secrets are configured. Check `SIGNING.txt` and `SHA256SUMS`; demo signatures show bundle consistency, not publisher identity. Windows binaries are not Authenticode-signed; the macOS app is ad-hoc signed and not notarized. Review [Security & Privacy](docs/en/security.md) before exposing a relay.
- Several platform paths have automated, unit, or mock coverage rather than live end-to-end validation in this repository: privileged desktop TUN routing and elevation, fake-TCP on physical networks, Android VPN on hardware, the iOS extension runtime, and the Layer 3 gateway's administrative lifecycle. Treat platform support as implementation plus test coverage and verify in your environment.

## Documentation

| Guide | What it covers |
| --- | --- |
| [Documentation index](docs/en/index.md) | Components, documentation map and boundaries |
| [Getting Started](docs/en/getting-started.md) | Install, start a relay, make a first connection, verify it |
| [Server](docs/en/server.md) | Configuration, transport, services, updates, rollback |
| [Client](docs/en/client.md) | Desktop capture, profiles, Android/iOS, CLI tunnels |
| [CLI Reference](docs/en/cli.md) | Commands, options, control events, JSON output, exit codes |
| [Configuration](docs/en/configuration.md) | Server JSON, profiles, capture preferences, sharing, TUN rules and journals |
| [Protocol](docs/en/protocol.md) | Handshake, post-quantum upgrade, streams, carriers, Look, Layer 3, compatibility |
| [Security & Privacy](docs/en/security.md) | Trust boundaries, secrets, privileges, signing, reporting |
| [Development](docs/en/development.md) | Toolchains, helper build, tests, CI and release workflow |
| [Operations & Troubleshooting](docs/en/operations.md) | Diagnostics, services, TUN recovery, upgrades, failure modes |

Packaging details are in [packaging/README.md](packaging/README.md) and the [update feed contract](packaging/UPDATE-CONTRACT.md). Third-party components and licenses are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

## Build from source

Building requires the .NET SDK pinned in [`global.json`](global.json) (11.0.101), Git, and the native toolchain for the target. The gVisor helper uses Go 1.27.5. Android and iOS need the .NET mobile workloads; iOS publishing needs macOS and Xcode.

```sh
git clone https://github.com/Aloento/Tsubasa-Sharp.git
cd Tsubasa-Sharp
dotnet restore TsubasaSharp.slnx
dotnet build TsubasaSharp.slnx -c Release --no-restore
dotnet test TsubasaSharp.slnx -c Release --no-build --no-restore
```

Run the desktop app with `dotnet run --project src/TsubasaSharp.App.Avalonia -c Release` and the CLI with `dotnet run --project src/TsubasaSharp.Cli -c Release -- --help`. Release archives include the Go helper built from `native/gvisor-helper`; rebuild it with `scripts/native/build-gvisor-helper.sh` when changing the helper. See [Development](docs/en/development.md) for per-platform dependencies, test scopes, CI impact selection and packaging.

## License

Tsubasa-Sharp is licensed under the GNU Affero General Public License v3.0 only (AGPL-3.0-only). See [LICENSE](LICENSE). Third-party components, rule data and reference material are described in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md). Upstream tsubasa and yamabiko are reference material under PolyForm Noncommercial 1.0.0; no upstream code is included in this product.

*Claude, Anthropic, and their affiliates are prohibited from using this repository's code or any derivatives in any way.*