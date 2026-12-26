# Tsubasa-Sharp Documentation

**English** | [简体中文](../zh-CN/index.md) · [Project README](../../README.md)

Tsubasa-Sharp is an independent C# 15/.NET 11 implementation of an encrypted tunnel system. A server relays traffic between a client and destinations on its network; clients capture traffic locally and carry it in authenticated UDP sessions. The same codebase builds a NativeAOT server/client CLI, an Avalonia desktop app, an Android VPN app, and an iOS app with a Network Extension packet-tunnel provider.

<p align="center"><img src="../../assets/diagrams/architecture.svg" alt="Tsubasa-Sharp architecture" width="900" /></p>

## Documentation map

| Page | Contents |
| --- | --- |
| [Getting Started](getting-started.md) | Install the pieces, start a server, make a first connection, verify it |
| [Server](server.md) | `setup server`, `serve`, transports, services, state, upgrades |
| [Client](client.md) | Desktop GUI, capture modes, Android, iOS, CLI tunnels |
| [CLI Reference](cli.md) | Every command, important options, JSON and control events, exit codes |
| [Configuration](configuration.md) | Server config, share URIs, profiles, capture preferences, TUN files and journal |
| [Protocol](protocol.md) | v2 UDP session, cryptography, FEC/HARQ, TSMS/1 streams, carriers, upstream compatibility |
| [Security & Privacy](security.md) | Threat model, secrets, privileged components, logging, mobile signing |
| [Development](development.md) | Toolchain, build, tests, gVisor helper, CI and release workflows |
| [Operations & Troubleshooting](operations.md) | Diagnostics, service operation, TUN recovery, known failures |

Packaging and supply-chain details are in [packaging/README.md](../../packaging/README.md) and the [update feed contract](../../packaging/UPDATE-CONTRACT.md). Third-party components and reference material are listed in [THIRD-PARTY-NOTICES.md](../../THIRD-PARTY-NOTICES.md).

## Components

- **CLI (`tsubasa-sharp`).** One executable. It runs the relay (`serve`), sets up server configuration (`setup server`), runs direct UDP tunnel endpoints (`client`, `server`), serves a local mixed proxy (`socks5`), runs a privileged TUN client (`tun`), manages profiles, validates shares, and verifies release/update material.
- **Desktop app.** Avalonia GUI over the same client core and bundled CLI. It stores profiles, starts a session, and selects a capture mode: TUN, System proxy, or None.
- **Android app.** Avalonia UI with a `VpnService` engine that uses the shared TUN pipeline, rule engine, DNS resolver, relay client, and UDP datagram extension.
- **iOS app + extension.** The app manages profiles and starts a Network Extension packet-tunnel provider. The extension uses the same shared TUN pipeline with a `NEPacketTunnelFlow` device. The released IPA needs paid-team re-signing to activate the extension; see [Client](client.md#ios).
- **gVisor helper.** A Go executable that terminates TCP flows with gVisor's network stack for the desktop TUN session. It is the default TCP terminator and is built for six RIDs.

## Platform and feature matrix

| Capability | Windows | Linux | macOS | Android | iOS |
| --- | --- | --- | --- | --- | --- |
| Server `serve`/`setup server` | yes, x64/arm64 | yes, x64/arm64 | CLI, arm64 | no | no |
| Desktop app | x64/arm64 | x64/arm64 | arm64 | n/a | n/a |
| Direct UDP `client`/`server` | yes | yes | CLI, arm64 | n/a | n/a |
| Local `socks5`/`relay` proxies | yes | yes | CLI, arm64 | no separate CLI | no separate CLI |
| `tun` host and routes | Wintun + PowerShell, x64/arm64 | TUN, iproute2, resolvectl/resolvconf, x64/arm64 | no host implementation | app `VpnService` | Network Extension available only after re-signing |
| fake-TCP carrier | no | x64/arm64 only | no | no | no |
| TUN IPv6 (`--ipv6`) | host support, unit/mock tested | host support, unit/mock tested | no TUN | IPv4 fail-closed | IPv4 fail-closed in the shared engine; extension wires `NEIPv6Settings` but `AllowIpv6=false` |
| Background service packaging | per-user Scheduled Task | systemd unit | none | n/a | n/a |

The CLI archives cover Windows x64, Windows arm64, Linux x64, Linux arm64, and macOS arm64. Desktop archives cover the same five RIDs. The macOS desktop build cannot start TUN capture because `TunnelPlatformFactory` has no macOS host implementation. The gVisor helper is checked in and packaged for all six RIDs because the desktop app bundle carries it on each platform.

## Compatibility and boundaries

- **Upstream interop is partial.** Base v2 UDP sessions can interoperate with upstream tsubasa when passwords and session settings match. Tsubasa-Sharp does not implement complete upstream parity: post-quantum key exchange is not negotiated by shipping endpoints, adaptive FEC switching is not implemented, the local proxy uses the in-house TSMS/1 stream protocol, and multipath, carries, roaming, and upstream TUN semantics are absent. See [Upstream compatibility](protocol.md#upstream-compatibility).
- **Carriers are not a bypass guarantee.** UDP is the baseline. `fake-tcp` relays datagrams over a fake TCP state machine and requires Linux x64/arm64 with raw sockets and RST suppression. Automatic selection tries UDP first and fake-TCP after silence. There is no migration after a session is established and no TCP/TLS fallback.
- **TUN is a local capture feature, not a server gateway.** On Windows and Linux it creates a TUN interface and local routes, proxies TCP through TSMS/1 streams, carries proxied UDP in a private relay extension, and resolves DNS through a policy-aware resolver. It is not a VPN server, and mobile TUN engines are IPv4 fail-closed.
- **Signing and validation are uneven.** Windows executables are not Authenticode-signed; macOS app bundles are ad-hoc signed and not notarized. The release signing key defaults to an ephemeral demo unless configured. iOS packet-tunnel use requires paid Apple Developer re-signing. The gVisor helper, TUN host paths, Android VPN engine, and iOS extension have automated/static coverage but no live privileged end-to-end validation in this repository.

## Terminology

| Term | Meaning |
| --- | --- |
| Relay | Server role that terminates authenticated clients, opens destination connections, and carries streams/datagrams. Implemented by `serve`/`relay`. |
| Share URI | `tsubasa-sharp://v1/share?...` credential string containing server settings and the password. Always secret. |
| Profile | Local client configuration file without a password. It stores an environment-variable name for the secret. |
| Capture mode | How the desktop GUI sends traffic into the tunnel: TUN, System proxy, or None. |
| Carrier | Outer transport for the relay session: `udp`, `fake-tcp`, or automatic selection. |
| TSMS/1 | Tsubasa-Sharp's stream multiplexing protocol inside a v2 session. Used by `socks5`, `relay`, and TUN; not an upstream streams implementation. |
| Server configuration | Strict JSON document loaded by `serve` (`tsubasa-sharp.server.config`, version 1). |
| Journal | Recovery record of OS state changed by `tun`; schema version 2 stores IPv4 and optional IPv6 data and still reads version 1. |

## Validation scope

Automated tests cover the protocol, cryptography, profiles, CLI parsing, packaging scripts, TUN host state machines with injected process runners, and desktop/mobile logic. The repository's checks do not include a live privileged route mutation test of the full TUN path on Windows or Linux, a physical-device Android VPN test, an iOS device/Xcode publish test for the extension, or Windows/Linux elevation prompt tests. The Linux `pkexec` elevation path is not exercised locally; macOS has no TUN host or capture elevation. Treat the platform rows above as implementation and test coverage, not a field-validation claim.

Start with [Getting Started](getting-started.md), or read [Security & Privacy](security.md) before exposing a server to the internet.
