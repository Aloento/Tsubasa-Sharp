# Protocol

**English** | [简体中文](../zh-CN/protocol.md) · [Project README](../../README.md)

Tsubasa-Sharp carries sessions in a v2 wire protocol over UDP, or over its fake-TCP carrier on supported Linux hosts. The relay path adds authenticated multiplexed TCP streams and an authenticated UDP datagram extension. This page describes what the shipped data paths actually use, how they relate to upstream tsubasa, and which parts of the libraries are research or test code.

![Layered path from applications through local proxy or TUN to the relay](../../assets/diagrams/architecture.svg)

## Layers

1. **Local intake.** `socks5` accepts local mixed SOCKS5/HTTP TCP connections. `tun` captures IPv4 traffic (IPv6 when `--ipv6` is enabled) and answers DNS through its policy resolver and fake-IP mapping.
2. **Relay session.** A relay client negotiates a v2 session, then opens TSMS/1 logical streams for TCP or uses the authenticated UDP datagram extension. The relay resolves target names and connects to destinations.
3. **Inner session framing.** Encrypted DATA/FRAG frames carry stream and datagram payloads. Sequence numbers support fragment reassembly; KEEPALIVE and probe frames support liveness.
4. **Optional loss recovery.** For direct UDP datagram sessions, outer FECDATA/FECREPAIR frames and NACK-driven HARQ protect inner frames, with an optional receive reorder buffer. Relay stream sessions do not use these outer mechanisms.
5. **Carrier and wrapping.** A session runs over UDP datagrams or over fake-TCP on supported Linux hosts. Optional outer obfuscation wraps each wire datagram. There is no live carrier migration after establishment.

## Base v2 session

- **Pre-shared key.** The password is stretched with Argon2id v1.3 using a fixed 10-byte `tsubasa-psk-v1` label as salt, three iterations, 65,536 KiB of memory, parallelism 4, and a 32-byte output. Client and server derive the same key from the same password.
- **Handshake.** Peers perform an ephemeral X25519 exchange authenticated through a shared-key keyed transcript. A timestamp check accepts a clock window of about ±120 seconds, and repeated ephemeral keys are remembered for about four minutes. Directional session keys are derived with HKDF-SHA256 from the X25519 shared secret and the stretched PSK, separated by role and transcript context.
- **Record protection.** Session payloads use AES-256-GCM with a 12-byte nonce and a 16-byte tag. Replay windows per session phase reject duplicate or stale frames. Outbound handshake retries back off from 250 ms, doubling to a 5-second interval.
- **Capabilities.** TLV capability negotiation is part of the handshake. The protocol constants define `CapPq = 0x1`, `CapStream = 0x8`, `CapDatagram = 0x10`, `CapCarry = 0x20`, and `CapHops = 0x40`. Shipping direct `client`/`server` sessions advertise `0`. The relay stream runtime advertises `0x108`: `0x8` for TSMS/1 streams and the private relay datagram capability `0x100`. `CapPq` (bit 0) is never advertised by shipping endpoints, and no KEM exchange or phase switch exists, so post-quantum key exchange is not part of a session. ML-KEM-768 primitives and known-answer tests exist in the cryptography library only.
- **Framing.** Inner frame types include DATA, FRAG, KEEPALIVE, and the frame-JSON control type. Fragmented payloads are reassembled with bounded state. The direct `client` and `server` commands use this datagram session with a fixed upstream and no stream layer.

The base UDP datagram session is the only layer for which upstream tsubasa compatibility is claimed, and only with matching settings. It is not a general drop-in replacement for an upstream deployment; see [Upstream compatibility](#upstream-compatibility).

## Loss recovery and reordering

The outer FEC layer groups inner DATA/FRAG frames into generations. The sender emits FECDATA sources and up to a configured number of FECREPAIR symbols. A partial generation flushes on a 20 ms timer (or when full), so the configured generation size is a maximum rather than a minimum latency.

- `--fec` or `--fec-repairs N` enables fixed outer FEC. `--fec-gen N` sets the source count (1–256, default 16).
- `--harq` requires FEC. It enables authenticated NACKs for missing sources and lets the sender answer with fresh repair symbols; recently sealed generations are retained for that purpose.
- `--reorder` opts into receive-side reordering **after** outer FEC recovery and inner fragment reassembly. `--reorder-depth`, `--reorder-hold`, and `--reorder-late` control the ring depth, hold timer, and late-accept window.
- Without explicit options, direct `client` and `server` sessions run small encrypted PROBEREQ/PROBE rounds. Two consecutive conclusive rounds with at most 50% reply delivery in one direction make the receiver signal that direction's sender, which enables outer FEC with generation 16 and 8 repairs plus HARQ for its outgoing traffic. Zero-reply rounds and replies from legacy peers without arrival feedback are inconclusive. Lossless and clearer paths stay on plain DATA/FRAG. `--basic` disables probing. This threshold is a product heuristic, not an upstream declaration and not an automatic best configuration.

The relay stream path (`serve`, `relay`, `socks5`, and TUN relay sessions) does not apply outer FEC, HARQ, or reorder; it uses the reliable TSMS/1 stream transport over the chosen UDP or fake-TCP carrier. Proxied UDP is best effort and is not repaired. FEC reduces some loss patterns but does not create bandwidth or guarantee performance.

## Streams and local proxy

The mixed listener is one unauthenticated local port. It accepts RFC 1928 SOCKS5 no-auth CONNECT and a limited HTTP proxy service: a CONNECT tunnel or a single absolute-form plain HTTP/1.x request. It has no HTTP keep-alive, WebSocket upgrade, SOCKS5 BIND, or local SOCKS5 UDP ASSOCIATE.

A local connection opens a logical TSMS/1 stream inside the relay session. TSMS/1 is this project's stream multiplexer: it uses the `TSMS` magic, a 14-byte header, and STREAM frame tag `0x0F`. The relay requires `0x8` and advertises `0x108` (including `0x100` for datagrams). Each stream is opened as a TCP connection by the relay to the requested target. Target hostnames are resolved by the relay, not by the local proxy client. Domain connects use an IPv4-preference addresses/resolution strategy: IPv6 attempts are staggered by 250 ms. This is the product relay path and is not upstream streams wire-compatible.

A reserved probe stream reports relay liveness; `socks5 --control` publishes `ready`, `stats`, `health`, and `stopped` events as NDJSON on stdout. Streams are encrypted between client and relay. The relay can see target addresses, resolve names, and observe traffic metadata. TLS to a target remains end-to-end when the target uses TLS and no interception is configured; Tsubasa-Sharp has no interception feature.

The `UpstreamStreams` library contains an upstream-style streams codec and a partial `StreamConnection` state machine exercised by test harnesses. It is not wired into any shipping path and does not replace TSMS/1. It has no complete REPAIR/FEC generation, pacing or congestion control, datagram delivery, or upstream flow-control parity. Upstream harness scripts exist outside CI; they are reference material, not a compatibility guarantee.

## Carriers

A relay session can run over two carriers: UDP datagrams (default) and fake-TCP. Both carry the same encrypted v2 session and TSMS/1 stream layer; the carrier changes how datagrams are transported, not the encryption or application policy.

**UDP.** A relay session sends v2 records as UDP datagrams. The direct `client`/`server` commands are UDP-only and reject `--carrier`. `serve`, `relay`, `socks5`, and TUN relay sessions use the profile or server transport setting and keep the chosen carrier for the life of the session.

**Fake-TCP.** Fake-TCP builds TCP-looking IPv4 datagrams with its own user-space sequence/ACK state machine instead of using the kernel TCP stack. It is available only on Linux x64 and arm64. Capability probing checks for real raw IPv4/TCP socket access, the port filter, and the scoped RST-suppression rule; it requires CAP_NET_RAW and CAP_NET_ADMIN. On Linux the suppression rule drops outgoing TCP RSTs for the configured port using an iptables OUTPUT rule (`--tcp-flags RST RST`, comment `tsubasa-faketcp-rst-drop`) with a dedicated nftables table as fallback. The probe caches its result for the process and reports a detailed reason when unavailable; `doctor` exposes `fakeTcp` and `fakeTcpDetail`. Other operating systems and IPv6 endpoints are unsupported. An explicit `fake-tcp` request there fails with `PlatformNotSupportedException` and CLI `E_TRANSPORT_UNSUPPORTED`. The endpoint failure is the same error code in CLI validation. The fake-TCP endpoint has bounded buffers, retransmission, and flow control; there is no claim of congestion control or cross-host performance validation in this repository.

**Selection.** `ClientProfile.Carrier` / JSON `carrier` is `auto`, `udp`, or `fake-tcp`, default `auto`. `socks5` and `relay` accept `--carrier auto|udp|fake-tcp`, overriding the profile default. TUN uses the profile carrier (its GUI and CLI expose no carrier flag). `setup server --transport udp|fake-tcp|auto` stores the share/profile carrier; server `transport` is in `server.json`.

**Auto on the client.** `RelayStreamClient` tries UDP first for 2 seconds (`UdpFallbackDelay`), then fake-TCP for up to 5 seconds (`FakeTcpConnectTimeout`, bounded by the remaining handshake deadline), then UDP for the rest of the 30-second `HandshakeTimeout`. When fake-TCP is unavailable (Windows, macOS, other OS, or an IPv6 endpoint) the attempt stays on UDP for the full timeout. Auto never makes an unsupported platform fail just because fake-TCP is missing. There is no migration after a session is established.

**Auto on the server.** `serve` with `transport: auto` (or the absent default) binds UDP and fake-TCP on the same port when the listen address is IPv4 and the runtime probe succeeds. Otherwise it logs why and stays on UDP. Explicit `fake-tcp` on an unsupported platform or IPv6 listen fails with `E_TRANSPORT_UNSUPPORTED`; failure to bind either listener is `E_TRANSPORT_BIND_FAILED`. A fake-TCP listener still requires the Linux raw-socket, port-filter, and scoped-RST-rule prerequisites.

**Android/iOS.** Their mobile engines use the UDP path and fail closed on IPv6; they do not ship the Linux fake-TCP carrier. TUN fake-TCP additionally requires `RelayBypassAddresses` so raw carrier packets bypass the TUN routes; this TUN-specific combination is unit-tested but not runtime-validated in this repository. Fake-TCP is not a censorship-proof transport, and pattern-based middleboxes can recognize it.

## Obfuscation and research features

`--obfs` wraps each wire datagram with AES-256-CTR under a PSK-derived key and a 17-byte outer header. Prefix styles are none, a random prefix (5 bytes by default), and a TLS-record-like prefix. Both peers must enable matching obfuscation; a mismatched setting fails the session. Obfuscation changes bytes on the wire. It is not TLS or QUIC, adds no encryption beyond the session's own AEAD, and does not hide timing or volume metadata.

The `Look` project and related padding/shape research code are not wired into any shipped path. It does not implement complete TLS/QUIC handshakes or synthetic cover protocols; there is no real TLS/QUIC fallback, and an observer can still distinguish the traffic by protocol-level and timing behavior.

## TUN data plane

`tun` is a privileged local client for Windows and Linux (macOS has no TUN host). It composes the TUN device, a TCP terminator, DNS policy resolver, fake-IP domain lookup when IPv4, relay stream client, datagram extension, route/DNS ownership, and recovery journal. It is not an upstream VPN or gateway implementation and has no multi-client gateway mode.

- **TCP stack.** By default the TCP terminator is the bundled gVisor netstack helper (`--netstack gvisor`). The helper is a Go process that exchanges length-prefixed raw IP packets with the .NET host over stdin/stdout and asks the host, over a loopback bridge, which target each flow belongs to. A missing helper is a hard `E_TUN_GVISOR_HELPER`; there is no silent fallback. `--netstack managed` explicitly selects the in-process .NET netstack. UDP, DNS, TUN device I/O, routes, and policy remain in the .NET host. The helper binary is shipped for win-x64/win-arm64/linux-x64/linux-arm64/osx-x64/osx-arm64; OS TUN support is still only Windows and Linux.
- **Routing and DNS.** The host installs split routes and a tunnel subnet, makes the tunnel peer the DNS sink when safe, and restores routes and resolver state from the journal on clean stop. DNS uses plain UDP/TCP or encrypted DoH/DoT; DoH/DoT validate certificates and hostnames and never fall back to plaintext. Resolver hostnames must be resolved to IPv4 before routes change or pinned with `--dns-bootstrap`. Linux needs `iproute2` plus `resolvectl` (default) or `resolvconf`; Windows requires Wintun and a driver.
- **IPv4 fake-IP.** By default the resolver synthesizes IPv4 A answers and forwards non-A queries such as AAAA to configured proxy DNS transports, never directly; with no proxy transport it returns an empty NODATA answer. When fake-IP is enabled, real A/AAAA records in every section of proxy-tier answers and SVCB/HTTPS IPv4/IPv6 address hints are stripped before caching or returning, so a client cannot obtain an address that bypasses the fake-IP mapping.
- **IPv6.** `--ipv6` enables a real-address IPv6 tunnel: default tunnel address `fd00:111:222::1`, prefix length 126, with IPv6 address, routes, and DNS installed by the Windows and Linux hosts and recorded in the recovery journal. It turns fake-IP off and configures real-address resolution in both direct and proxy DNS tiers. Enabling both is rejected by `TunnelHostOptions.Validate`. IPv6 DNS servers or bypass addresses require IPv6. With `--ipv6`, non-MATCH domain rules with action `PROXY` are refused, and non-MATCH `REJECT` is enforced at DNS only. The rule engine handles IPv6/IP-CIDR6, but `tun --rules` refuses IP-address rules because of the fake-IP DNS bridge. Android and iOS remain IPv4 fail-closed; the iOS extension requests IPv6 routes from the system but sets `AllowIpv6=false`/`Ipv6Enabled=false` and does not carry IPv6 traffic.
- **Rules.** Accepted rules are a manual relay `GROUP`, exact/suffix/keyword `DOMAIN` rules to `PROXY`/`REJECT`, `GEOSITE` and domain-only `RULE-SET` entries restricted to those kinds, plus a final `MATCH,PROXY|REJECT|DIRECT`. IP, port, protocol, process, and regex-based rules are refused rather than ignored. `MATCH,DIRECT` requires a platform socket protector (Linux `SO_BINDTODEVICE`; Windows unicast interface binding); other DIRECT rules are refused.
- **Platform boundary.** The Windows and Linux hosts install and restore IPv4, and IPv6 when enabled. Route mutation and full TUN paths have unit/mock coverage only; there has been no live elevated end-to-end TUN validation on Windows or Linux in this repository, and the Linux pkexec elevation flow is not tested locally. macOS has no TUN host and offers no TUN elevation. Android has a production VpnService data-plane engine that is not validated on physical hardware. The iOS app-extension tunnel path is not runtime-validated and the distributed IPA cannot activate Network Extensions on a stock device without re-signing; see [Client](client.md#ios).

## Upstream compatibility

Tsubasa-Sharp is an independent C# implementation. Upstream `tsubasa` (pinned commit `808c8d6`) and `yamabiko` (pinned commit `ea74a17`) are PolyForm Noncommercial 1.0.0 projects; no upstream source code is copied into this AGPL product. Upstream trees are used as protocol references and for test/benchmark comparison only, with independent implementations. The upstream test/interoperability harness scripts are not part of this repository's CI.

**Defensible claim:** base v2 **UDP datagram session** compatibility with matching settings — X25519 + Argon2id PSK key establishment, AES-256-GCM records, TLV handshake, base DATA/FRAG/FEC/HARQ/reorder and obfuscation. It is not complete feature parity and does not cover the relay, stream, TUN, or multipath feature set.

| Area | In Tsubasa-Sharp | Upstream compatibility boundary |
| --- | --- | --- |
| Base v2 UDP datagram session | Direct `client`/`server` commands; cryptography and base framing implemented | Compatible only with matching password, obfuscation, tuning, and version settings. Defaults differ: HARQ and reorder are off by default in the direct commands and `serve` baseline; upstream defaults them on. Do not assume silent negotiation of differing defaults. |
| Post-quantum key exchange | ML-KEM-768 primitives/KATs; `CapPq` (bit 0) never advertised | No KEM exchange or phase switch; PQ session establishment is unavailable |
| Adaptive FEC declaration | Local probe heuristic (two conclusive rounds with <=50% reply delivery enable generation-16/8 repairs + HARQ for that direction); `--basic` disables | Upstream adaptive declarations Rest/Wide are not implemented; the local heuristic is not a substitute declaration |
| Outer FEC/HARQ/reorder | Direct UDP sessions; fixed or local adaptive settings | Base mechanisms are compatible with matching settings; relay stream sessions do not apply them |
| Upstream streams wire protocol | `UpstreamStreams` codec and partial `StreamConnection` are test-only | No shipping REPAIR/FEC generation, pacing/congestion control, datagram delivery, or full stream behavior; relay uses TSMS/1 `0x8` instead |
| Relay UDP extension | Private capability `0x100`; relay advertises `0x108` including stream `0x8` | Not an upstream capability; not interoperable with an upstream relay |
| Multipath, paths, port ranges, roaming, reports, hop/carry | Not implemented; path 0 only; `CapCarry`/`CapHops` never negotiated by shipping sessions | Upstream capabilities absent |
| TUN and VPN gateway | Own local TCP stack over TSMS/1 streams; Windows/Linux host; no multi-client gateway | Not upstream VPN/gateway/multiclient-compatible; IPv4 default and optional IPv6 |
| CLI names and configuration | `tsubasa-sharp` commands and schemas in this documentation | Not upstream flag- or config-compatible |
| Look-alike/padding, TLS/QUIC fallback | `Look` synthetic padding/shape code is research, unwired | No real TLS/QUIC fallback and no claim of mimicking a complete upstream transport |
| fake-TCP carrier | First-class relay carrier on Linux x64/arm64; auto/udp/fake-tcp selection | A Tsubasa-Sharp carrier option; not evidence of upstream parity and not available on mobile or other desktop OSes |

## Operational implications

- **Reachable endpoint.** A relay listens on one TCP/UDP port number. For UDP, allow inbound UDP at every firewall/NAT boundary. With fake-TCP on Linux, the port is also used by the raw-socket carrier and its scoped RST-suppression rule; both ends need the prerequisites. There is no generic TCP/TLS or HTTP-upgrade fallback when UDP is blocked.
- **Agreement matters.** For direct UDP sessions, both ends must agree on password, obfuscation, and the FEC/HARQ/reorder configuration. For relay sessions, password, obfuscation, and carrier selection matter; stream sessions ignore outer FEC tuning. A mismatch usually appears as a handshake failure or silence.
- **Loss recovery has a cost.** Every FEC generation adds repair symbols and can wait for its flush timer; HARQ retains recent generation state and adds feedback traffic. Reordering delays delivery up to its hold window. The local probe reacts to reply rate, not page latency or CPU cost.
- **DNS and routes are local state.** The relay resolves names for relay streams. TUN installs routes/DNS and records a journal; stop cleanly or recover with the same journal and interface. Do not run two captures on one host.
- **No ICMP or generic gateway.** ICMP is not proxied. There is no embedded sing-box/Mihomo core, Clash-style subscription loader, per-process matching, load balancing, or multipath. TLS to destinations is end-to-end only when the destination uses TLS; the relay can observe metadata.

Security properties, credential handling, and deployment guidance are covered in [Security & Privacy](security.md).
