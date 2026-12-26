# Protocol

**English** | [简体中文](../zh-CN/protocol.md) · [Project README](../../README.md)

Tsubasa-Sharp carries sessions in a version-2 wire protocol over UDP or a fake-TCP carrier on supported platforms. The relay path adds multiplexed streams and an authenticated UDP datagram extension. Optional post-quantum negotiation upgrades the session, and optional Look framing changes the UDP handshake shape. This page describes what the shipped paths use, where independent features stop being interoperable with upstream, and which capabilities are local library or test coverage rather than deployed interoperability.

<p align="center"><img src="../../assets/diagrams/architecture.svg" alt="Tsubasa-Sharp layered data path" width="900" /></p>

## Layered data path

1. **Local entry.** `socks5` accepts local mixed SOCKS5/HTTP connections. Normal `tun` captures TCP, policy-selected UDP and DNS, using either a gVisor TCP helper or the managed stack. Layer 3 `tun --l3-vpn` is a separate raw-IP path. Mobile apps use an in-process managed stack and native packet-flow device.
2. **Relay session.** The client completes an authenticated v2 session. It then opens a stream layer: TSMS/1 by default, or upstream-style CapStream when a profile selects it. TCP destinations and relayed UDP flows use that stream layer; the relay resolves names and connects or forwards to allowed destinations.
3. **Inner framing.** Encrypted DATA and FRAG frames carry payload and fragment metadata. KEEPALIVE and probe frames support liveness and local loss feedback. Direct datagram sessions use the same inner data framing more simply.
4. **Optional loss recovery.** Direct UDP sessions may use outer FECDATA/FECREPAIR symbols, NACK-driven HARQ and an optional reorder buffer. Relay stream sessions do not apply that outer FEC/HARQ/reorder layer; CapStream has its own stream-level REPAIR and pacing machinery.
5. **Carrier and wrapping.** A session uses UDP or fake-TCP. Obfuscation can wrap each wire datagram, or Look can shape the UDP handshake and flights. A carrier is fixed after establishment.

## Base v2 session

- **Pre-shared key.** Passwords are stretched with Argon2id v1.3 using the fixed 10-byte salt `tsubasa-psk-v1`, three iterations, 65,536 KiB memory, parallelism 4, and a 32-byte output. Both sides must use the same password.
- **Handshake.** Peers perform an ephemeral X25519 exchange authenticated through a transcript keyed by the stretched pre-shared key. A timestamp check accepts roughly ±120 seconds. Repeated ephemeral keys are cached for about four minutes. HKDF-SHA256 derives directional session keys from the X25519 shared secret and PSK with role and transcript context.
- **Record protection.** Session payloads use AES-256-GCM with a 12-byte nonce and a 16-byte tag. Replay windows reject duplicate or stale frames in each session phase. Outbound handshake retries back off from 250 ms, doubling to 5 seconds.
- **Capabilities.** TLV capability negotiation is part of the handshake. Constants include `CapPq = 1 << 0`, `CapStream = 1 << 3`, `CapDatagram = 1 << 4`, `CapCarry = 1 << 5`, `CapHops = 1 << 6`, and the Tsubasa-Sharp-defined `CapTsm = 1 << 12`. `CapTsm` identifies TSMS/1 stream frames (`0x0F`); it does not reuse the meaning of `CapStream`. Relay sessions advertise both stream modes and select CapStream when the client requests it, while default clients require CapTsm. The private relay UDP extension uses capability bit `0x100`; it is not an upstream capability.
- **Framing.** Inner frames include DATA, FRAG, KEEPALIVE and control types. Fragmented payloads reassemble with bounded state. The direct `client`/`server` commands use this datagram session with one fixed peer endpoint and no relay streams; `--paths`/`--carry` can add local multipath behavior.

## Post-quantum negotiation

ML-KEM-768 is available in the shipping data path. Eligible endpoints advertise `CapPq` and negotiate a hybrid session using KEM frames (`0x0e`). During phase 0, application data is forbidden; a successful exchange derives upgraded keys and switches the session to phase 1. If the exchange is rejected or times out, server and relay sessions are cleaned up rather than left in phase 0.

The CLI commands `client`, `server`, `relay`, `socks5` and `tun` accept `--pq off|auto|require`. `auto` is the default: advertise and attempt the hybrid upgrade when the peer supports it, but accept a non-upgraded base session if the peer does not. `require` refuses a session without CapPq. In a `serve` configuration `postQuantum` accepts `off`, `auto` or `require`; omitted means `auto`. `setup server` writes `require` for the recommended preset (default) and `auto` for `upstream-compatible`/`basic`. Client profiles store no post-quantum policy: the effective client policy comes from the command line (`--pq` on `socks5`, `tun`, `relay` and direct commands) or the default for that command.

Look mode is inherently hybrid: its handshake combines X25519 and ML-KEM-768 and rejects `--pq off` (and a profile whose Look name is combined with a disabled policy). Real-binary upstream interoperability is measured for the base v2 **UDP datagram session** with ML-KEM in both directions, and separately for CapStream streams over UDP (see [Upstream compatibility](#upstream-compatibility)). Do not extend that claim to Look, TUN, relay extension, multipath or obfuscated runs. The CapPq policy is local to this implementation; `require` is not proof about every property of an upstream peer implementation.

## Loss recovery and reordering

The outer FEC layer groups inner DATA/FRAG frames into generations. The sender emits FECDATA source frames and up to the configured number of FECREPAIR symbols. A partial generation flushes after 20 ms or when full, so generation size is a maximum batching policy rather than zero-delay buffering.

- `--fec` or `--fec-repairs N` enables fixed outer FEC. `--fec-gen N` sets `1..256` sources (default `16`); repairs range `0..256` (default `0`).
- `--harq` requires `repairs > 0`. It enables authenticated NACKs for missing sources and permits fresh repairs; recently sealed generations remain available for retry. Reorder depth must also be greater than zero.
- `--reorder` opts into receive-side reordering after outer-FEC recovery and inner fragment reassembly. `--reorder-depth` (default 256), `--reorder-hold` (default 40 ms), and `--reorder-late` (default 1000 ms) bound its ring and timing.
- Adaptive FEC is a direct-session probe behavior. Without explicit tuning, `client` and `server` run encrypted PROBEREQ/PROBE rounds. Two consecutive conclusive rounds with at most **50%** reply delivery in one direction (`TriggerDeliveryPercent = 50`) cause that receiver to signal the sender for that direction. The sender enables outer FEC with generation `16`, repairs `8`, and HARQ for outgoing traffic. Zero-reply rounds and peers that do not report arrival feedback are inconclusive. Clear paths remain on plain DATA/FRAG. `--basic` disables probing. This local heuristic is not an upstream adaptive declaration; upstream `Rest`/`Wide` adaptation is not implemented.

Relay stream sessions (`serve`, `relay`, `socks5` and normal/Layer 3 TUN) do not apply outer FEC, HARQ or reorder. They use the selected reliable stream layer over UDP or fake-TCP. Proxied UDP is best effort and is not repaired by outer FEC. FEC adds overhead and reduces some loss patterns; it does not invent bandwidth or guarantee latency.

## Carriers

### UDP and fake-TCP

UDP is the baseline carrier for every network command. Direct `client` and `server` are UDP-only and reject carrier selection. Relay, SOCKS5 and normal TUN sessions accept a carrier from the command/profile. Both carriers carry the same authenticated session and selected stream layer; changing carrier does not change end-to-end application encryption.

Fake-TCP builds TCP-looking IPv4 datagrams with a user-space sequence/ACK state machine. It is available on **Linux x64/arm64** and **Windows x64**; Windows arm64 and macOS fail explicitly with `E_TRANSPORT_UNSUPPORTED`. No IPv6 endpoint is supported. It requires:

- **Linux:** raw IPv4/TCP sockets, `CAP_NET_RAW` and `CAP_NET_ADMIN` (or root), and scoped RST suppression. The Linux implementation installs an iptables OUTPUT rule (`--tcp-flags RST RST`, comment `tsubasa-faketcp-rst-drop`) or falls back to a dedicated nftables table. The packaged systemd unit grants these capabilities and `AF_NETLINK`. Probe checks raw socket access, port filter and suppression, caches the result for the process, and reports reasons through `doctor` and `fakeTcpDetail`.
- **Windows x64:** Administrator and the bundled WinDivert 2.2.2 driver and DLL beside the executable. It uses WinDivert to intercept inbound and loopback packets for its local port and to inject outbound packets, including resets. Captured packets are checksum-validated and repaired before parsing; outbound traffic is not intercepted, so the endpoint can deliver its own resets to a peer. `native/win-x64` and win-x64 archives carry the files and licenses; other RIDs do not.

`--carrier auto|udp|fake-tcp` is available on `relay` and `socks5`; profiles store `auto|udp|fake-tcp` (default `auto`) for `socks5` and TUN. Server setup stores the same choices, including `auto`. Auto on a relay client tries UDP for 2 seconds, then fake-TCP for up to 5 seconds where the probe succeeds, bounded by the remaining 30-second handshake deadline, then returns to UDP for the rest. When fake-TCP is unavailable, auto stays on UDP. Auto on `serve` binds UDP and adds fake-TCP on the same port when the listen address is IPv4 and probing succeeds; otherwise it logs why and retains UDP. Explicit fake-TCP on an unsupported platform/listen fails rather than becoming UDP. A failed optional fake-TCP probe keeps the UDP relay running.

The carrier is fixed after connection; there is no live migration. Automatic selection depends on handshake probing, not censorship measurement. Fake-TCP is not a bypass guarantee: pattern-based middleboxes may recognize it, and there is no plain TCP/TLS or HTTP-upgrade fallback. Android/iOS use UDP and reject fake-TCP explicitly when unsupported; there is no desktop helper on mobile.

### Obfuscation and Look

Obfuscation (`--obfs`, profile `obfsPrefix`) wraps each wire datagram with PSK-keyed **AES-256-CTR** and a 17-byte outer header. Prefix styles are none, random (five bytes), or TLS-record-like. Both peers must enable matching styles. This layer has **no authentication tag** and is not authenticated encryption. It is not TLS or QUIC and does not hide traffic timing or volume. The session inside it is still AES-GCM protected; an XOR/CTR wrapper alone must not be described as authenticated. Obfuscation conflicts with Look.

Look (`--look quic`, `--look-name NAME` on `socks5`; `--look-site HOST:PORT [--look-shape PATH]` on raw `relay`; `serve` config `lookSite`/`lookShapePath`) is implemented over UDP only. It uses a hybrid X25519 + ML-KEM-768 Look handshake, Chrome-like ClientHello/QUIC-shaped flights, and a traffic shaper. A configured non-Look relay forwards non-Look datagrams to the real UDP look site, subject to destination validation and budgets. `serve` requires obfuscation off and `udp` or `auto`; Look forces/selects UDP when auto is requested. It conflicts with fake-TCP.

A look-shape file uses schema version 1. Its first valid sample sequence supplies packet sizes, flow classes and padding; `afterMs` values are validated but are **not applied as send delays**. Without a shape file, the first flight is two 1250-byte UDP datagrams. There is no automatic site-shape probing; a shape must be supplied. There is no TLS/TCP Look implementation and no fallback to a real QUIC/TLS server. Look has known-answer/unit and local integration coverage; its Chrome-like hello is synthetic and compared with the shape captured from upstream, but there is no live Look interoperability test against upstream or yamabiko harness evidence. It is distinct from upstream adaptive shaping and from obfuscation described above.

The [recommended preset](configuration.md#presets) enables TLS-record outer obfuscation for new profiles and servers; `upstream-compatible`/`basic` leaves obfuscation off. Obfuscation style must match between endpoints, so the presets are not interchangeable on one side only.

## Streams and relay UDP

### TSMS/1

TSMS/1 is Tsubasa-Sharp's default reliable stream multiplexer for `socks5`, relay and normal TUN. Relay sessions advertise both `CapTsm` and `CapStream`; default clients require `CapTsm`, while profiles with `upstreamStreams: true` request `CapStream`. TSMS/1 uses the `TSMS` magic, a 14-byte header and stream frame tag `0x0F`, and capability bit 12 (`0x1000`). Relay-side target hostnames resolve on the relay; domain connects prefer IPv4 with staggered IPv6 attempts (250 ms). A reserved probe stream provides relay liveness checks.

SOCKS5 accepts RFC 1928 no-auth CONNECT on the local unauthenticated listener. The limited HTTP proxy handles CONNECT or one absolute-form plain HTTP/1.x request, without keep-alive, WebSocket upgrade, SOCKS5 BIND or local UDP ASSOCIATE. The mixed listener is intended for loopback. TLS to destination applications stays end-to-end when the target uses TLS and no interception exists; Tsubasa-Sharp has no interception feature.

The relay UDP extension (private capability `0x100`) carries SOCKS5-linked and TUN proxy UDP flows over authenticated session records. It is Tsubasa-Sharp-specific and is not upstream `CapDatagram`/DATAGRAM semantics for TUN proxy flows. Destination binding and target validation apply. Relay stream sessions do not apply outer FEC, HARQ or reorder to their traffic, and proxied UDP is best effort. TCP stream sessions also do not gain direct UDP multipath.

### CapStream / UpstreamStreams

The `TsubasaSharp.UpstreamStreams` library implements the upstream stream layer separately from TSMS/1: capability `CapStream = 0x8`, stream FEC with REPAIR, pacing, congestion control, flow control and datagrams. A relay supporting it advertises both capabilities; a profile with `upstreamStreams: true` selects CapStream for `socks5` and normal TUN, and the relay's stream client uses it. The profile editor, CLI profile import/export and share URIs preserve `upstreamStreams` and `lookName`. Old share documents without those fields still parse.

**Measured interoperability (clean loopback).** The reproducible harness `scripts/interop/upstream/run.py` ([README](../../scripts/interop/upstream/README.md)) pins upstream `tsubasa` at `808c8d6b231d4e1fc29f75843717d72ce63227ff` and passes four real-binary scenarios on Windows with the Release CLI and no added loss:

- Our `UpstreamStreams` harness, which requests only CapStream (`0x8`), against a test driver around upstream `relay.NewServer` (`Streams: true`, `Transport: "udp"`, `Policy: sizing.Auto`, `MaxWire: 1452`): negotiated capabilities `0x8`, 131072-byte TCP echo passes.
- The upstream `relay.Client` driver (`upstream-stream-client/main.go`) against our CLI `relay --carrier udp`: upstream requests CapPq and CapStream, negotiated capabilities `0x9`, the hybrid PQ exchange completes and the 131072-byte TCP echo passes.

Upstream's relay requires `Streams: true` and a client that requests CapStream; UDP is sufficient. While developing this harness, upstream stalled after roughly 62 KB despite TALLYs; the product fix makes our relay answer upstream link FieldReport/timed report requests and honor the client stream token. This is clean-loopback evidence, not lossy or high-latency timing parity. It is not a universal parity guarantee. Layer 3 VPN uses TSMS/1 only and rejects a profile with `upstreamStreams: true` before creating a tunnel. Relay UDP extension `0x100` remains separate from CapStream DATAGRAM delivery.

## Multipath and roaming

The direct UDP commands implement local multipath over separate UDP sockets: `client --paths 1..16` opens one socket/platform endpoint per path (default 1), and `--carry 0..16` permits extra carry paths, with `0` meaning unlimited. Each path has independent scheduling/state. The library provides path reports (RTT and loss), dead-path selection, authenticated endpoint roaming/learning, and InPlaceOf send-placement/replacement primitives. A client learns peer endpoints for its paths.

Limits: packet transfer is wired for the application UDP socket path only, not the full FEC/HARQ/queue stack. Paths are fixed at startup; there is no automatic client-triggered endpoint replacement or key re-exchange in the shipped CLI. The hops API codec exists, but no shipped CLI flag or production caller uses it. The relay, local proxy, TUN and mobile paths do not negotiate this multipath feature. There is no upstream path negotiation or activation of upstream `CapCarry`/`CapHops` semantics. Command scheduling is round-robin; finer policies are library-level. Multipath is not an anonymity feature and does not create redundant encrypted copies of the same application stream.

## Layer 3 VPN

`tun --l3-vpn` is a separate gateway mode for complete raw IPv4/IPv6 packets. It exchanges frames over an authenticated stream to the reserved TSMS/1 target `l3-vpn.tsubasa.invalid:1` using **TSLV/1** (capability `1 << 9`). The 12-byte protocol header precedes frames Hello, HelloAck, Reject, Packet and Bye. Control payloads are bounded to 512 bytes; packets range from 576 to 65575 bytes. A profile must use TSMS/1; `upstreamStreams: true` is rejected before start.

The server must configure the `vpn` gateway object. It declares `forwarder: userspace`, allowed client networks, destination networks, local addresses, MTU, packet/session bounds and gateway ICMP echo. The gateway checks client identity/address ownership and uniqueness, destination allowlists, TTL decrement, return-path ownership and gateway-local ICMP echo; it dials or listens for no endpoints outside its configured rules. It enforces packet limits and rejects disallowed addresses and duplicate client addresses. Defaults include tunnel MTU 1400 and IPv4 client default `10.111.222.1`; IPv6 requires `--ipv6 --l3-ipv6-address ADDRESS`.

On the client, Layer 3 mandates the managed netstack and never runs the gVisor helper. It disables fake-IP, rules, and the in-process DNS interceptor. The OS resolver stays on the bypass unless `--system-dns` is set; only `udp` DNS transport is accepted. The forwarder carries TCP, UDP, and ICMP echo addressed to gateway-owned addresses. It drops fragments and unsupported protocols. This is not normal proxy TUN, not upstream VPN/gateway wire format, and not exposed in the desktop GUI. The gateway lacks live administrative/runtime end-to-end validation in this repository; unit and local integration tests do not replace deployment validation.

## Normal TUN data plane

Normal TUN is a local capture engine for Windows, Linux and macOS. It composes a TUN device, TCP terminator, DNS policy resolver, fake-IP (IPv4 mode), relay stream client, authenticated UDP relay extension, OS route/DNS ownership, and recovery journal. It is not an upstream VPN or transparent gateway. See [Client](client.md#desktop-app) and [TUN capture](client.md#tun-capture) for setup and operating instructions.

- **TCP terminator.** `--netstack gvisor` is the default. A bundled Go helper built from pinned gVisor source exchanges length-prefixed raw IP packets on stdin/stdout and requests each flow target over a loopback bridge authenticated by a per-session token. It never opens the TUN device. The host retains device I/O, routes, DNS and policy. Lookup fails with `E_TUN_GVISOR_HELPER` when no helper exists; there is no implicit managed fallback. `--netstack managed` selects the in-process .NET stack explicitly. The helper supports raw IPv4/IPv6 TCP for normal TUN and is built for win-x64, win-arm64, linux-x64, linux-arm64, osx-x64 and osx-arm64.
- **Addressing.** Normal TUN defaults to IPv4 plus a tunnel subnet. `--ipv6` adds IPv6 on Windows and Linux with default address `fd00:111:222::1/126`, IPv6 routes and DNS, and disables fake-IP in favor of real A and AAAA answers. Both direct and proxy DNS tiers serve real IPv4/IPv6 answers. Non-MATCH domain rules with action `PROXY` are refused in this mode because real-IP flows cannot be mapped back to a domain; non-MATCH `REJECT` is enforced only at DNS answers, not on later raw-IP flows. Layer 3 uses the managed stack instead. `--relay-ip` remains an IPv4 override resolved once before routes change.
- **TCP routing.** TCP flows enter the selected stream layer (TSMS/1 by default; CapStream when the profile requests it). Direct traffic is possible only through the restricted socket-protector path described in [Configuration](configuration.md#tun-rules).
- **ICMP.** Normal TUN drops ICMP rather than proxying it. Layer 3 permits ICMP echo only to gateway-owned addresses.
- **DNS.** Plain UDP/TCP or certificate-validated DoH/DoT is carried through configured resolver paths. Fake-IP answers IPv4 A locally, forwards non-A through configured proxy DNS transports and returns empty NODATA when none exists; real A/AAAA and SVCB/HTTPS address hints are stripped from proxy answers while fake-IP is active. IPv6 mode disables this mapping, configures both direct and proxy tiers for real A/AAAA answers and applies the DNS-only `REJECT` rule limitation described under Addressing. See [TUN DNS and journal](configuration.md#tun-dns-and-journal).
- **Rules.** Only manual relay groups, domain rules, selected domain-only rule sets and a final MATCH policy are accepted. IP/port/process/regex rules are refused; `MATCH,DIRECT` needs a platform socket protector. See [TUN rules](configuration.md#tun-rules).
- **Validation boundary.** Windows and Linux host tests cover route/DNS state machines with injected process runners and mock integration; the full privileged route-mutation path has not been live-validated here. macOS CLI host support, Android `VpnService` and the iOS Network Extension use separate platform code and are not device-validated in this repository. iOS runtime activation additionally requires paid-team signing. Android and iOS managed engines carry IPv6 in their default dual-stack configuration; the desktop gVisor helper is not used on mobile.

## Upstream compatibility

Tsubasa-Sharp is independent. References to upstream `tsubasa` at commit `808c8d6b231d4e1fc29f75843717d72ce63227ff` and `yamabiko` at `ea74a17` are for protocol study, test/benchmark comparison and black-box interoperability checks. Upstream is PolyForm Noncommercial 1.0.0 source-available software; no upstream code is copied into this AGPL product. The reference harnesses are not part of CI and do not imply feature parity.

**Measured interoperability:** the reproducible harness at [scripts/interop/upstream](../../scripts/interop/upstream/README.md) ran real pinned upstream binaries on a clean loopback and passed four scenarios: base v2 UDP with ML-KEM in both directions (upstream client to our CLI server and our client to an upstream server, 2048-byte UDP echo through FRAG, our `--basic --pq require` against upstream UDP/no-window/no-calibration/no-FEC/HARQ/reorder/one-path/no-obfs settings), and CapStream over UDP in both directions (capabilities `0x8` and `0x9`, 131072-byte TCP echo). It is not complete parity. In particular, defaults differ: Tsubasa-Sharp leaves HARQ and reorder off unless configured, while upstream defaults them on, and the recommended server requires hybrid PQ with TLS-record obfuscation while upstream uses no obfuscation by default. Mismatched tuning is not silently negotiated into compatibility; use `--preset upstream-compatible` (`basic`) for the matched baseline.

| Area | Tsubasa-Sharp behavior | Upstream compatibility boundary |
| --- | --- | --- |
| Base v2 UDP datagrams, obfs, ML-KEM exchange | Direct `client`/`server` and protocol libraries; `auto` PQ default outside the recommended setup, `off`/`require` available | Tested compatible on loopback for matched base settings, including the hybrid KEM exchange, in both directions. Not claimed for relay, Look, TUN or multipath, or for obfuscated runs. |
| Adaptive FEC | Two conclusive rounds at or below 50% delivery enable generation 16 / repairs 8 + HARQ for one direction; `--basic` disables | Upstream adaptive declarations `Rest`/`Wide` are absent. Local heuristic is not a substitute declaration. Fixed base FEC/HARQ/reorder compatible when settings match. |
| Outer FEC/HARQ/reorder | Direct UDP only; relay stream paths do not apply them | Base mechanisms compatible when configured identically; relay semantics not upstream. |
| Streams | TSMS/1 default (`CapTsm = 0x1000`); UpstreamStreams implements CapStream `0x8` incl. REPAIR/FEC, pacing, congestion/flow control and datagrams; default relay offers both | CapStream measured interoperable over UDP in both directions on clean loopback (negotiated `0x8` and `0x9`, 131072-byte TCP echo); timing parity under loss or latency is not established. TSMS/1 is proprietary to this project. |
| Relay UDP extension | Private capability `0x100`, destination-bound flows over authenticated session | Not an upstream capability; not upstream DATAGRAM/TUN proxy semantics. |
| Multipath, paths, carries | Direct UDP paths and carries, path reports/dead-path selection, authenticated roaming and in-place placement; CLI `--paths`/`--carry` | Local behavior only. No upstream multipath/path negotiation; hops codec lacks production caller. No relay/mobile coverage. |
| Look | QUIC-shaped UDP handshake with hybrid ML-KEM, shaper, shape files, relay site forwarding | Implemented and locally tested; not measured as interoperable with upstream Look (synthetic Chrome-like hello only; yamabiko harness absent). No TLS/TCP fallback or automatic shape probing. |
| TUN, mobile and gateway | Local TCP stack over TSMS/1 or optional CapStream, UDP relay extension, managed mobile stacks; Layer 3 TSLV/1 raw-IP gateway | Not upstream VPN/gateway or mobile protocol-compatible. Layer 3 is not upstream wire-compatible and is desktop CLI only. |
| Carrier selection | UDP + fake-TCP on Linux x64/arm64 and Windows x64; `auto`/`udp`/`fake-tcp` on relay, SOCKS5, normal TUN; direct commands UDP only | Carrier choices are Tsubasa-Sharp-specific. No migration, no plain TCP/TLS fallback. |
| CLI names, configs and schemas | `tsubasa-sharp` commands and documented JSON/share formats | Not upstream flag- or config-compatible. |

## Operational implications

- **Reachable endpoint.** A relay uses one port: allow inbound UDP for the baseline; fake-TCP uses raw TCP-looking packets on the same port and requires the platform/privilege prerequisites. Look requires a configured reachable UDP site where client traffic is forwarded. There is no generic TLS/HTTP upgrade fallback.
- **Matching policy matters.** Password, obfuscation, carrier, stream mode and (for direct sessions) outer FEC/HARQ/reorder and PQ policy affect establishment. Relay sessions ignore profile FEC/HARQ/reorder tuning and warn. A mismatch usually causes handshake failure or silence.
- **Cost of reliability.** FEC repair symbols and generation flush timers add bytes and latency; HARQ retains generation state and adds feedback; reordering buffers packets; CapStream pacing/congestion control changes burst behavior. The direct loss probe reacts to reply rate, not page latency or CPU cost.
- **Stateful privilege.** TUN routes, DNS and the restore journal are local OS state. Layer 3 gateway and fake-TCP raw sockets also affect host networking. Stop cleanly and use recovery for TUN rather than deleting the journal. No firewall rules are installed automatically.
- **No generic transparent proxy.** Normal TUN drops ICMP and supports only the documented rule subset. There is no bundled third-party proxy core, subscription loader, per-process matcher or transparent interception of arbitrary protocols. TLS remains end-to-end only when the destination supplies it.

For secret handling, host visibility and signing, see [Security & Privacy](security.md). For recovery steps, see [Operations & Troubleshooting](operations.md).