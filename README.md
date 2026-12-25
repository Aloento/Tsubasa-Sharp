# Tsubasa-Sharp

**English** | [简体中文](README.zh-CN.md) · [中文文档](docs/zh-CN/index.md)

<p align="center"><img src="assets/branding/Tsubasa-Sharp.jpeg" alt="Tsubasa-Sharp logo" width="170" /></p>

Tsubasa-Sharp is a cross-platform tunnel server and client written in **C# 15 / .NET 11**. It uses a compact UDP wire protocol, authenticated encryption, optional loss recovery, and a local proxy layer that turns ordinary apps into tunnel users. The same repository ships the server, desktop GUI, command-line tools, and mobile builds.

<p align="center"><img src="assets/screenshots/dashboard-en.png" alt="Tsubasa-Sharp desktop dashboard" width="900" /></p>

## What it does today

- **Tunnel server** on Linux x64/arm64 and Windows x64/arm64, with one-click installers, a foreground `serve` mode, status reporting, and signed upgrade/rollback for the Linux systemd service layout.
- **Desktop client** for Windows x64/arm64, Linux x64/arm64, and macOS arm64. Create a profile, import or export a share URI, start or stop the local engine, and optionally apply a system proxy.
- **Android client** as a universal APK with a real VPN-service tunnel engine, and an **iOS UI build** as a self-signed IPA for manual sideloading (no iOS tunnel engine yet).
- **Command-line client** with SOCKS5 and HTTP proxy listeners, a Linux/Windows TUN mode, diagnostics, share URI tools, and release verification utilities.
- **Share URIs and QR codes** for moving a profile to another device. The URI and QR contain the profile password in plaintext, so treat them as credentials.
- **Tunnel protocol v2** over UDP: Argon2id-derived pre-shared key, X25519 key exchange, HKDF-SHA256, AES-256-GCM, optional outer FEC with HARQ, optional packet reordering, and optional obfuscation.
- **Routing-aware TUN on the command line** with a hash-verified local rule-data bundle, fake-IP DNS, DoH/DoT resolvers, domain rules, and best-effort proxied UDP.

<p align="center"><img src="assets/diagrams/architecture.svg" alt="Tsubasa-Sharp component architecture" width="900" /></p>

## Downloads

Get builds from [GitHub Releases](https://github.com/Aloento/Tsubasa-Sharp/releases). Each release includes checksums and platform archives or install scripts. Downloads are grouped by platform; choose the one that matches your operating system and CPU.

### Server

- **Windows x64 and arm64:** download the server archive or the Windows server installer script (English or Simplified Chinese). The installer configures the server as a per-user background Scheduled Task that starts at sign-in; the archive also supports a manual install and foreground run.
- **Linux x64 and arm64:** download the server archive or the Linux server installer script (English or Simplified Chinese). The script installs the server, enables and starts its systemd unit, and includes helper commands. The archive also includes the lower-level `install.sh`.
- **Manual and infrastructure use:** server archives are self-contained and include the CLI binary. macOS arm64 ships only the CLI-only archive, with no systemd or launchd background setup. See [Server](docs/en/server.md) for service setup, configuration, upgrade, and rollback.

### Client

- **Windows x64/arm64, Linux x64/arm64, macOS arm64:** desktop GUI archives and installers. The desktop bundles are self-contained and do not need a separate .NET runtime.
- **Android:** a universal APK with a working VPN-service tunnel client, installable by sideloading. Android asks for VPN consent the first time you start it. The build has not been validated on physical hardware in this repository's test setup; verify it on your device.
- **iOS:** an ad-hoc signed IPA containing only the shared UI, for manual sideloading and re-signing. It has no Network Extension or tunnel engine yet, is not a working VPN client, and is not distributed through the App Store.
- **CLI:** the NativeAOT command-line tool is included in the Windows and Linux server archives, while macOS arm64 is distributed only as a standalone CLI archive. The desktop app, Android APK, and CLI are the supported ways to establish a working tunnel today.

Builds are not all signed with commercial certificates: Windows may show a SmartScreen warning, macOS builds are ad-hoc signed and may be blocked by Gatekeeper, and Android/iOS signing keys may be per-release. Verify checksums and review the signing notes in the release before installing. There is no automatic installer handoff; to upgrade, install a newer release.

## Quick start

### Server

1. From [GitHub Releases](https://github.com/Aloento/Tsubasa-Sharp/releases), choose the server installer script for Windows or Linux and follow its prompts (use `sudo` on Linux). It installs the server and configures a systemd service on Linux or a per-user background Scheduled Task at sign-in on Windows; the Windows path does not register a Windows Service.
2. Create the server configuration and client share material. On the manual Linux layout the equivalent steps are:

   ```sh
   sudo tsubasa-sharp setup server --port 443 --host vpn.example.com
   sudo tsubasa-sharp rollout bootstrap --version <VERSION> --release-dir /usr/local/lib/tsubasa-sharp/releases/<VERSION>
   ```

   `setup server` writes an owner-only configuration, prints a secret share URI, and can also write it to a QR image. `rollout bootstrap` starts the installed service and waits for its status file. The installers perform this background wiring for you.
3. Import the share URI in the client, or copy the generated configuration and choose your own client settings. Confirm the server reports a fresh heartbeat with `tsubasa-sharp status --json`, and check the systemd unit on Linux or Task Scheduler on Windows.

A minimal foreground server for local testing:

```sh
tsubasa-sharp setup server --port 443 --host 127.0.0.1 --config server.json
tsubasa-sharp serve --config server.json
```

`serve` answers client handshakes and forwards relay streams and UDP; it is not a general-purpose SOCKS server itself.

### Client

1. Install the desktop client, or open the provided archive, and start `TsubasaSharp.App.Avalonia`.
2. On the Profiles page, import a share URI or enter the server address, port, and password. Password entry can be stored through an environment variable instead of the profile file; profiles themselves contain no secret.
3. Set the connection password if prompted, then press **Start** on the dashboard. By default the engine only listens locally. To route HTTP/HTTPS from apps that honor system proxy settings, first open **Settings** and choose **Enable system proxy** (or arm it while the session is running). The desktop GUI has no TUN capture; the TUN data path is available only from the CLI.
4. Use `tsubasa-sharp version` and `tsubasa-sharp doctor` to diagnose the local installation. `doctor` is an offline preflight and does not test the remote server.

For a CLI tunnel with a local proxy:

```sh
export TSUBASA_PASSWORD='your-password'
tsubasa-sharp socks5 --profile ~/.config/tsubasa-sharp/my.profile.json --listen 127.0.0.1:1080
```

Then point a SOCKS5/HTTP client at `127.0.0.1:1080`. The listener is intended for loopback use and has no authentication of its own.

## Build from source

Requirements: the .NET SDK pinned by [`global.json`](global.json) (11.0.101), Git, and the platform toolchain for your target. On Linux, a C compiler is needed for NativeAOT publishing. Android/iOS publishing additionally needs the .NET Android/iOS workloads.

```sh
git clone https://github.com/Aloento/Tsubasa-Sharp.git
cd Tsubasa-Sharp
dotnet build TsubasaSharp.slnx -c Release
dotnet test TsubasaSharp.slnx -c Release --no-build
```

Run the desktop app from source with `dotnet run --project src/TsubasaSharp.App.Avalonia -c Release`. The CLI can be run with `dotnet run --project src/TsubasaSharp.Cli -c Release -- --help`. See [Development](docs/en/development.md) for tests, packaging, and release details.

## Documentation

| Page | What it covers |
| --- | --- |
| [Documentation index](docs/en/index.md) | Map of the documentation and platform support |
| [Getting Started](docs/en/getting-started.md) | Install, make a first connection, verify it |
| [Server](docs/en/server.md) | Server installers, manual setup, service, upgrade and rollback |
| [Client](docs/en/client.md) | Desktop, Android, iOS, and CLI client operation |
| [CLI Reference](docs/en/cli.md) | Commands, options, exit codes |
| [Configuration](docs/en/configuration.md) | Server config, client profiles, share URIs, TUN rules |
| [Protocol](docs/en/protocol.md) | Wire protocol, crypto, FEC/HARQ, streams and carriers |
| [Security & Privacy](docs/en/security.md) | Threat model, secret handling, limits |
| [Development](docs/en/development.md) | Building, tests, checks, release workflow |
| [Operations & Troubleshooting](docs/en/operations.md) | Diagnostics, service recovery, uninstall, FAQ |

## Contributing and security

Contributions are welcome through focused issues and pull requests. Keep protocol changes compatible with the documented v2 behavior and add tests for observable protocol or CLI behavior. Do not commit secrets, generated keys, or release signing material. Report security problems privately to the maintainers; see [Security & Privacy](docs/en/security.md) for the trust model and reporting guidance.

### Project scope

Tsubasa-Sharp is under active development. The UDP relay, CLI proxies, TUN command, desktop bundle, and installers are usable, but not every library capability is wired into every front end. In particular, the Android client has a VPN-service engine but has not been validated on physical hardware here, while the iOS IPA contains only the shared UI and has no tunnel engine yet. Fake-TCP and automatic carrier selection are not part of the shipping CLI data path; look-alike traffic shaping and padding are library research rather than runtime features; desktop settings do not expose TUN capture; server configs other than the relay baseline are rejected by `serve`; and the update checker only verifies and stages downloads. The [Protocol](docs/en/protocol.md) and [Client](docs/en/client.md) pages describe these boundaries in detail.

## License

Tsubasa-Sharp is licensed under the GNU Affero General Public License v3.0 only (AGPL-3.0-only). See [LICENSE](LICENSE). Third-party components, rule data, and reference material are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

*Claude, Anthropic, and their affiliates are prohibited from using this repository's code or any derivatives in any way.*
