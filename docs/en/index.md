# Tsubasa-Sharp Documentation

**English** | [简体中文](../zh-CN/index.md) · [Project README](../../README.md)

Tsubasa-Sharp is a tunnel server and cross-platform client written in C# 15 / .NET 11. The server accepts authenticated UDP tunnel sessions and relays TCP streams and UDP datagrams. Clients reach the server directly from the CLI, through a local SOCKS5/HTTP proxy, or (on the command line) through a TUN device. A shared Avalonia UI provides desktop and mobile clients.

![Tsubasa-Sharp component architecture](../../assets/diagrams/architecture.svg)

## Start here

| Goal | Read |
| --- | --- |
| Install the server and client for the first time | [Getting Started](getting-started.md) |
| Run the server as a service, upgrade or roll back | [Server](server.md) |
| Use the desktop, Android, iOS or CLI client | [Client](client.md) |
| Look up commands, flags and exit codes | [CLI Reference](cli.md) |
| Understand server config, client profiles, share URIs and rules | [Configuration](configuration.md) |
| Learn how the protocol, cryptography and streams work | [Protocol](protocol.md) |
| Review the threat model and secret handling | [Security & Privacy](security.md) |
| Build, test, package or contribute | [Development](development.md) |
| Diagnose problems, uninstall or find an FAQ answer | [Operations & Troubleshooting](operations.md) |

## What is in the box

- **Server:** a self-contained NativeAOT executable with `setup server`, `serve`, status reporting, and Linux rollout commands. Server archives are published for Linux x64/arm64 and Windows x64/arm64, plus a macOS arm64 CLI-only archive without a background service. One-click installer scripts configure a Linux systemd service or a Windows per-user background Scheduled Task.
- **Desktop client:** Avalonia 12 UI for Windows x64/arm64, Linux x64/arm64, and macOS arm64. It manages local profiles, share URIs, connection lifecycle, language/theme, and the optional system proxy.
- **Android client:** a universal APK with a real VPN-service tunnel engine; starting it requires Android VPN consent. It has not been validated on physical hardware in this repository's checks. **iOS build:** a self-signed IPA containing only the shared UI, for manual sideloading, with no Network Extension or tunnel engine yet. Neither is distributed through an app store.
- **CLI:** the same executable can run a tunnel client/server, local mixed proxy, TUN session, diagnostics, share tools, release verification, and staging downloads.
- **Data and native pieces:** pinned open rule data under `data/rule-data`, and prebuilt AWS-LC libraries under `native` for the AES-GCM backend, with managed fallback.

## Platform support at a glance

| Capability | Windows | Linux | macOS | Android | iOS |
| --- | --- | --- | --- | --- | --- |
| Server | x64, arm64 archive; per-user background Scheduled Task installer | x64, arm64 archive; systemd service installer and CLI rollout | CLI-only archive; no background service | Not applicable | Not applicable |
| Desktop GUI | x64, arm64 | x64, arm64 | arm64 | Not applicable | Not applicable |
| Mobile app | Not applicable | Not applicable | Not applicable | APK with VpnService engine | Sideloaded IPA with UI only; no tunnel engine |
| CLI local proxy client | Yes | Yes | Yes | No | No |
| CLI TUN mode | Yes, requires Wintun | Yes, requires tunnel privileges | Not implemented | Not built | Not built |
| TUN capture in GUI | No | No | No | VpnService UI | No |

Platform archives are listed on the [Releases](https://github.com/Aloento/Tsubasa-Sharp/releases) page. Exact asset names can change between releases; use the release notes to pick an archive for your platform and CPU.

## How the pieces fit

1. **Applications** connect to the local mixed proxy listener, or on the CLI TUN path their packets enter a virtual network interface.
2. The **client** resolves the destination, chooses a proxy or direct route according to the available policy, and opens a stream or datagram flow through the tunnel.
3. The **protocol layer** authenticates the session over UDP and carries encrypted stream frames (TSMS/1 in the product proxy path) or the authenticated UDP datagram extension.
4. The **relay server** terminates the tunnel, connects to the requested TCP target, and returns traffic on the same session.
5. Server-side **rollout and update tools** verify signed metadata before switching a release or staging a download.

## Terms used in these pages

- **v2 session:** an authenticated association over UDP between the client and a relay or server. Its handshake, keys, and frame families are described in [Protocol](protocol.md).
- **PSK:** the pre-shared key derived from the shared password with Argon2id. A client profile stores the name of the password environment variable, not the password itself.
- **TSMS/1:** the stream multiplexer negotiated by the `relay` and `socks5` commands. It is not the upstream streams codec; see [Protocol](protocol.md#streams-and-local-proxy).
- **Authenticated UDP datagram extension:** capability `0x100`, used by the TUN data plane to carry proxied UDP through the relay. It is best effort and not repaired by FEC.
- **Outer FEC and HARQ:** optional wire-level repair around the direct `client`/`server` commands. The full relay command `serve` accepts only the baseline tuning without outer FEC, HARQ, or reordering.
- **Obfuscation (`--obfs`):** PSK-authenticated AES-256-CTR wrapping of wire datagrams with an optional prefix style. It changes packet bytes but is not a TLS implementation and does not hide traffic volume or timing.
- **Client profile:** a validated JSON description of a server, tuning, and routing preferences, stored under the local application data directory. It never stores the password and is limited to 64 profiles per store.
- **TUN data plane:** the IPv4 packet pipeline that joins routing, DNS, TCP termination, relay streams, and the datagram extension. It is used by the privileged CLI `tun` command and Android `VpnService`; desktop pages do not expose it as a TUN toggle.
- **Share URI:** a `tsubasa-sharp://v1/share?...` value containing a complete profile and the password in plaintext. A QR image or exported URI is a credential; inspect output without `--json` may still reveal sensitive fields.
- **Rule, Global, and Direct:** routing choices for client flows where the UI or command exposes them. Rule consults the built-in rule data or a supplied TUN rule manifest; there is no subscription or remote rule update.
- **Rollout:** Linux service management with a signed release manifest, installed service unit, health-check, and journal. **Update feed:** a signed catalog checked by `update check`; downloads are verified and staged only, never installed automatically.
## Current boundaries

The documentation describes what ships today. Several subsystems are libraries rather than wired product paths, and the following limits apply throughout:

- The product data path uses **UDP**. The fake-TCP transport, carrier auto-selection, look-alike first flights, and wire padding are not enabled in the CLI or GUI.
- Android has a VPN-service tunnel client but has not been validated on physical hardware here. iOS contains only the shared UI and cannot establish a VPN yet.
- The desktop GUI offers no TUN capture mode. TUN is a foreground, privileged CLI command with a narrower rule language than the Rules library; IPv6, ICMP, and per-process routing are not supported.
- `serve` accepts only the relay baseline tuning for FEC, HARQ, and reorder. The direct `server` command exposes the UDP tuning options for testing, but it is a simple single-upstream forwarder, not the full relay.
- The local SOCKS5/HTTP listener has no authentication and should be bound to loopback. The HTTP side is limited to CONNECT and single absolute-form plain HTTP requests.
- The update checker verifies signed feeds and stages a verified download only. It does not install or execute an update, and no feed URL is built in.
- iOS builds are manually signed and sideloaded; there is no App Store listing, TestFlight flow, or automatic update path.
- This is an actively developed project, not a claim of complete upstream compatibility or of resistance to every network filter. Read [Protocol](protocol.md) and [Security & Privacy](security.md) before relying on a boundary for a sensitive deployment.

## License and notices

The project is licensed under AGPL-3.0-only; see [LICENSE](../../LICENSE). Third-party libraries, native binaries, data, and reference material are credited in [THIRD-PARTY-NOTICES.md](../../THIRD-PARTY-NOTICES.md).
