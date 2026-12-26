# Tsubasa-Sharp Documentation

**English** | [简体中文](../zh-CN/index.md) · [Project README](../../README.md)

Tsubasa-Sharp is an independently implemented encrypted tunnel in C# 15/.NET 11. A relay opens outbound connections on behalf of authenticated clients. Clients capture traffic with a local TUN interface, a system proxy, or local SOCKS5/HTTP listeners, and carry it to the relay over UDP or fake-TCP. The repository builds one NativeAOT CLI, an Avalonia desktop app, Android and iOS apps with native VPN entry points, and a Go gVisor helper for the default desktop TCP terminator.

<p align="center"><img src="../../assets/diagrams/architecture.svg" alt="Tsubasa-Sharp architecture: clients, shared core, carriers, relay and upstream network" width="900" /></p>

## Documentation map

| Page | Contents |
| --- | --- |
| [Getting Started](getting-started.md) | Start a relay, import a client profile, verify the path |
| [Server](server.md) | `setup server`, `serve`, services, upgrades and rollback |
| [Client](client.md) | Desktop capture, profiles, Android/iOS, CLI tunnels |
| [CLI Reference](cli.md) | Commands, options, control events, JSON output and exit codes |
| [Configuration](configuration.md) | Server JSON, profiles, capture preferences, sharing, TUN rules and journals |
| [Protocol](protocol.md) | Session, cryptography, post-quantum frames, streams, carriers, Look, Layer 3 and upstream compatibility |
| [Security & Privacy](security.md) | Trust boundaries, secrets, privileged helpers, signing and reporting |
| [Development](development.md) | Toolchains, builds, tests, gVisor helper, CI and release pipeline |
| [Operations & Troubleshooting](operations.md) | Diagnostics, service state, TUN recovery, updates and failure modes |

Packaging and supply-chain details are in [packaging/README.md](../../packaging/README.md) and the [update feed contract](../../packaging/UPDATE-CONTRACT.md). Third-party components are listed in [THIRD-PARTY-NOTICES.md](../../THIRD-PARTY-NOTICES.md).

## Components

- **CLI (`tsubasa-sharp`).** The relay entry points are `serve` (configuration file) and `relay` (flags). `client` and `server` speak the direct UDP tunnel; `socks5` exposes a local mixed proxy; `tun` creates a routed interface, normal proxy capture, or a Layer 3 VPN client. The same executable creates server configuration, manages the shared profile catalog, validates share URIs, controls update staging and system-proxy state, and verifies release rollouts.
- **Desktop app.** An Avalonia GUI on Windows x64/arm64, Linux x64/arm64 and macOS arm64. It launches the bundled CLI for the session, stores profiles and capture preferences, requests elevation for TUN capture, and stages verified update archives on request.
- **Android app.** A universal arm64-v8a + x86_64 APK with a real `VpnService` engine, the shared managed tunnel pipeline, DNS/rule handling and relay client. Fresh profiles default to dual-stack IPv4/IPv6 TUN settings; the runtime is not validated on physical devices here.
- **iOS app and extension.** Profile management plus an embedded Network Extension packet-tunnel provider. The release IPA is ad-hoc signed unless configured with paid Apple signing material. A stock device cannot activate the extension without suitable re-signing; runtime validation is not part of the repository checks.
- **gVisor helper.** A Go child process built from pinned `gvisor.dev/gvisor` source for six runtime identifiers. It terminates TCP flows for the default desktop TUN path. Binaries are checked in and rebuilt, verified and packaged by the helper and release jobs.

## Platform and capability matrix

| Capability | Windows | Linux | macOS | Android | iOS |
| --- | --- | --- | --- | --- | --- |
| Server `serve` / `setup server` | x64, arm64 | x64, arm64 | arm64 CLI | — | — |
| Desktop app | x64, arm64 | x64, arm64 | arm64 | — | — |
| Normal TUN capture | `wintun.dll` + elevation, x64/arm64 | `iproute2`, `resolvectl` or `resolvconf`, privileges | `utun`, elevation or networking entitlement | `VpnService` | `NEPacketTunnelProvider` after suitable signing |
| TUN gVisor TCP helper | bundled, default | bundled, default | bundled, default | in-process managed stack | in-process managed stack |
| TUN IPv6 (`--ipv6`) | normal TUN dual-stack host support | normal TUN dual-stack host support | not supported in normal TUN | dual-stack default | extension IPv6 configuration; runtime unvalidated |
| Fake-TCP carrier | x64 only, WinDivert, Administrator | x64/arm64 raw sockets | unsupported | rejected when unsupported | rejected when unsupported |
| System proxy capture | WinINet roles | supported desktop backend | supported desktop backend | n/a | n/a |
| Direct UDP multipath (`--paths`, `--carry`) | yes | yes | CLI arm64 | no separate CLI | no separate CLI |
| Layer 3 VPN `tun --l3-vpn` | CLI with gateway | CLI with gateway | CLI with gateway | no | no |
| Background service packaging | Windows SCM service | systemd unit + signed rollout | none, manual supervisor | n/a | n/a |

Release archives cover Windows x64, Windows arm64, Linux x64, Linux arm64, and macOS arm64 for both server CLI and desktop app. The gVisor helper additionally has an osx-x64 binary. The Windows archives include official Wintun for both Windows RIDs; WinDivert runtime files are included only in win-x64. Mobile apps are separate assets.

## Boundaries that define the product

- **Compatibility is layered.** Real-binary loopback tests show the base v2 UDP datagram session (with the hybrid ML-KEM exchange) and UpstreamStreams/CapStream interoperable with pinned upstream tsubasa, in both directions. TSMS/1, the relay UDP extension, Look, Layer 3 TSLV, local TUN and multipath remain independent implementations; do not assume upstream interop outside what the [compatibility matrix](protocol.md#upstream-compatibility) states.
- **TUN is local capture, not a VPN gateway protocol.** Normal TUN proxies TCP through TSMS/1 or CapStream and UDP through the authenticated relay extension, with policy-based DNS. Layer 3 VPN instead carries raw IPv4/IPv6 packets in TSLV/1 through a configured `serve` gateway. Mobile apps use the managed in-process stack.
- **Carriers have explicit limits.** No live migration between carriers, no plain TCP/TLS fallback for the relay, and no automatic fallback from a missing gVisor helper to the managed stack. Fake-TCP has platform and privilege requirements.
- **Connections remain inspectable at the exit.** The relay terminates your tunnel and sees destination addresses and, unless your application uses its own end-to-end encryption, application data. Local proxy listeners on loopback have no authentication. See [Security & Privacy](security.md).
- **Some platform paths have limited live validation.** Automated tests cover protocol state machines, host logic with injected process runners, CLI and packaging. The repository does not claim live end-to-end validation of privileged TUN routing, fake-TCP across physical networks, Android VPN on hardware, iOS extension execution, or Layer 3 gateway operations.

Start with [Getting Started](getting-started.md), or read [Security & Privacy](security.md) before exposing a relay to the internet.