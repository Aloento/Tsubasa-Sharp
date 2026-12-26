# Tsubasa-Sharp

**English** | [简体中文](README.zh-CN.md) · [简体中文文档](docs/zh-CN/index.md)

<p align="center"><img src="assets/branding/Tsubasa-Sharp.jpeg" alt="Tsubasa-Sharp logo" width="170" /></p>

Tsubasa-Sharp is a self-hosted network tunnel. Run a server on a machine with a public address, then connect from your desktop, phone, or command line through an encrypted session. The repository ships the server, a desktop app for Windows, Linux, and macOS, Android and iOS apps, and command-line clients for local proxies and a TUN network interface.

<p align="center"><img src="assets/screenshots/dashboard-en.png" alt="Tsubasa-Sharp desktop dashboard" width="900" /></p>

*Desktop dashboard (English). See [Client](docs/en/client.md#desktop-gui) for the current Settings capture controls.*

## What you can do

- **Run your own relay server** on Windows, Linux, or macOS. Start it in the foreground with `serve`, or install the Windows scheduled task or Linux systemd unit from a release archive.
- **Connect with the desktop app.** Create or import a profile, start a session, and choose how traffic is captured: TUN, System proxy, or None.
- **Use proxy and TUN clients from the command line.** `socks5` exposes one local mixed SOCKS5/HTTP port, `tun` creates a routed interface on Windows and Linux, and `client` provides a simple single-upstream UDP tunnel.
- **Choose a relay carrier.** Relay and proxy clients support the default automatic mode, UDP, and fake-TCP on Linux x64/arm64. Server `serve` can listen on UDP and fake-TCP on the same port.
- **Reach IPv6 endpoints.** Server and client listeners accept dual-stack wildcard addresses and IPv6 literals. The TUN client has an opt-in IPv6 mode.
- **Move profiles with share URIs and QR codes.** The URI and QR image contain the password in plaintext; treat them as credentials.

<p align="center"><img src="assets/diagrams/architecture.svg" alt="Tsubasa-Sharp components: clients, relays, and the protocol layers" width="900" /></p>

## Server

Download the release for your platform from [GitHub Releases](https://github.com/Aloento/Tsubasa-Sharp/releases/latest). Server builds exist for Windows x64/arm64, Linux x64/arm64, and macOS arm64. The release provides Windows and Linux one-click installer scripts in English and Simplified Chinese; Linux installs a systemd service and Windows installs a per-user Scheduled Task that starts at sign-in. The Windows task is not a Windows SCM service.

For a manual setup, create a configuration and start the relay:

```sh
tsubasa-sharp setup server --port 443 --host vpn.example.com
tsubasa-sharp serve --config /etc/tsubasa-sharp/server.json
```

Use an address and port that clients can reach. `setup server` writes the server configuration, prints a secret share URI and terminal QR, and can write them to files. It does not edit firewall rules, and it does not start a service. On Windows and macOS the default configuration path is under the current user profile; on Linux it is `/etc/tsubasa-sharp/server.json`. See [Server](docs/en/server.md) for installation, transport choices, upgrade, and rollback.

## Client

### Desktop app

Releases include a self-contained desktop app for Windows x64/arm64, Linux x64/arm64, and macOS arm64. Add a profile on the **Profiles** page by entering the server details or importing a share URI, then press **Start** on the Dashboard.

In **Settings**, choose a **Capture mode**. On Windows and Linux a fresh install starts with **TUN** selected: it routes traffic for the whole system through a local interface. TUN requires the app to run with administrative privileges; start TUN without them and the app reports the problem and offers **Restart as administrator**. On Windows TUN also requires Wintun: an existing adapter and a compatible `wintun.dll` in the loader search path. The project bundles neither Wintun nor a driver installer. On macOS there is no TUN host implementation: a fresh install defaults to **System proxy**, the TUN option is hidden with a note, and a stored TUN choice normalizes to System proxy. **System proxy** changes the operating system proxy settings that applications elect to honor. **None** leaves the local engine running without changing OS routing.

TUN capture has a gVisor netstack TCP helper by default. The managed netstack fallback is an explicit option. The Settings page also persists IPv6, a rules file path, and DNS settings: UDP, DoH, or DoT, with the matching endpoint and optional bootstrap IPv4 addresses and TLS server name. It does not expose every CLI option, including plain TCP DNS, a custom DoT port, rule manifests, adapter creation, and the other advanced TUN flags. A system proxy or TUN is not a kill switch. See [Client](docs/en/client.md#capture-modes) for the exact scope and requirements.

### Android and iOS

- **Android:** the universal APK contains the real `VpnService` tunnel engine and asks for VPN consent when a session starts. Install it by sideloading. It is not distributed through Google Play, and its VPN path has not been validated on physical hardware by this project; verify it on your device.
- **iOS:** the app embeds a Network Extension packet-tunnel provider. The released IPA is ad-hoc signed and cannot activate that extension on a stock device. Using the tunnel requires re-signing both the app and its embedded extension with a paid Apple Developer team, App IDs, provisioning profiles, and entitlements for Network Extensions and App Groups. Without that signing, only profile management and inspection work. The project does not distribute either app through an app store, and the iOS extension has not been validated on a device.

### Command line

The NativeAOT `tsubasa-sharp` CLI is included in the desktop and server archives. It can run a mixed local proxy, a direct UDP tunnel, or a managed TUN session:

```sh
export TSUBASA_PASSWORD='your-password'
tsubasa-sharp socks5 --profile /path/to/profile.json --listen 127.0.0.1:1080
```

Point a SOCKS5 or HTTP proxy client at `127.0.0.1:1080`. The listener has no authentication of its own; keep it on loopback. `relay` and `socks5` accept `--carrier auto|udp|fake-tcp`, while profile commands (`tsubasa-sharp profile list`, `show`, `use`, `import`, `export`) manage saved client profiles. Fake-TCP requires Linux x64/arm64 raw sockets and RST suppression. See the [CLI Reference](docs/en/cli.md).

## Platforms and current limits

| Component | Delivered builds | Notes |
| --- | --- | --- |
| Server | Windows x64/arm64, Linux x64/arm64, macOS arm64 | `serve` relay; background service packaging for Windows and Linux |
| Desktop GUI | Windows x64/arm64, Linux x64/arm64, macOS arm64 | TUN capture on Windows/Linux; macOS has no TUN host |
| Android | Universal APK, arm64-v8a and x86_64 | VPN service engine; not hardware-validated |
| iOS | Ad-hoc signed arm64 IPA | Packet-tunnel extension present; requires paid-team re-signing and is not runtime-validated |
| Fake-TCP carrier | Linux x64/arm64 only | Raw sockets plus iptables/nftables RST suppression; requires privileges |
| TUN helper | Windows and Linux x64/arm64 plus macOS helper builds | gVisor helper is the default; the macOS desktop app cannot run TUN |

- Base v2 UDP sessions can interoperate with upstream tsubasa when both sides use matching settings. This is not complete upstream compatibility: post-quantum key exchange, adaptive FEC switching, upstream streams, multipath, and upstream TUN behavior are not implemented in the shipping data path. See [Protocol](docs/en/protocol.md#upstream-compatibility).
- No live migration between carriers, and no TCP/TLS fallback for the relay. Automatic carrier selection uses the observed handshake, not a measurement of censorship.
- The repository publishes no production update trust anchor. Updates are installed by downloading a new release. Desktop **Settings → Updates** can check the latest official signed release feed (or an environment override), stage a verified desktop archive, and show its local path with an **Open folder** action; the CLI also verifies and stages assets when given an explicit feed. Neither path installs or executes the download, and mobile builds have no update UI.
- The project signs its default release bundle with an ephemeral demo key unless release signing secrets are configured. Use the release public key and checksums to verify downloads; a demo-signed bundle confirms internal consistency, not the publisher identity.

## Documentation

- [Documentation index](docs/en/index.md) — overview and map of the documentation
- [Getting Started](docs/en/getting-started.md) — install a server, make a first connection, verify it
- [Server](docs/en/server.md) — installers, configuration, transports, service, upgrade and rollback
- [Client](docs/en/client.md) — desktop capture modes, mobile builds, CLI tunnels, signing limits
- [CLI Reference](docs/en/cli.md) — commands, options, JSON output, exit codes
- [Configuration](docs/en/configuration.md) — server configuration, share URIs, profiles, capture settings, TUN rules and journal
- [Protocol](docs/en/protocol.md) — wire format, cryptography, carriers, streams, upstream compatibility
- [Security & Privacy](docs/en/security.md) — trust model, secrets, privileges, reporting
- [Development](docs/en/development.md) — building, tests, gVisor helper, CI, release process
- [Operations & Troubleshooting](docs/en/operations.md) — diagnostics, recovery, logs, common failures

## Build from source

Building needs the .NET SDK pinned by [`global.json`](global.json) (11.0.101), Git, and the platform toolchain for your target. The gVisor helper uses Go 1.27.5. Android and iOS builds additionally need the .NET mobile workloads; iOS publishing needs macOS and Xcode.

```sh
git clone https://github.com/Aloento/Tsubasa-Sharp.git
cd Tsubasa-Sharp
dotnet build TsubasaSharp.slnx -c Release
dotnet test TsubasaSharp.slnx -c Release --no-build
```

Run the desktop app with `dotnet run --project src/TsubasaSharp.App.Avalonia -c Release` and the CLI with `dotnet run --project src/TsubasaSharp.Cli -c Release -- --help`. See [Development](docs/en/development.md) for test scopes, helper builds, CI, and packaging.

## License

Tsubasa-Sharp is licensed under the GNU Affero General Public License v3.0 only (AGPL-3.0-only). See [LICENSE](LICENSE). Third-party components, rule data, the gVisor helper, and upstream reference material are described in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md). Upstream tsubasa and yamabiko are reference implementations under PolyForm Noncommercial 1.0.0; no upstream code is part of this product.

*Claude, Anthropic, and their affiliates are prohibited from using this repository's code or any derivatives in any way.*
