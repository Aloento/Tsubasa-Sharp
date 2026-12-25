# Protocol

**English** | [简体中文](../zh-CN/protocol.md) · [Project README](../../README.md)

Tsubasa-Sharp carries tunnel sessions over UDP using a v2 wire protocol. This page explains the layers that ship in the product, the cryptography and loss-recovery mechanisms behind them, and the boundaries of the current data path. Some protocol libraries are more complete than the shipping front ends; those cases are marked explicitly.

![Layered path from applications through local proxy or TUN to the relay](../../assets/diagrams/architecture.svg)

## Layers

1. **Local intake.** A local mixed SOCKS5/HTTP listener (`socks5`) accepts TCP connections and, on the TUN path, an IPv4 TUN device collects TCP and UDP traffic. `tun` adds fake-IP DNS and policy routing before flows reach the relay client.
2. **Stream and datagram multiplexing.** A relay session negotiates capabilities and opens logical streams (TSMS/1) or authenticated datagrams. The relay resolves target names and connects to destinations.
3. **Session framing.** Inner DATA/FRAG frames carry payloads; a sequence number supports fragment reassembly and optional reordering. KEEPALIVE and control frames support liveness and probes.
4. **Loss recovery (optional).** Outer FECDATA/FECREPAIR frames and NACK-driven HARQ protect the inner session, with an optional receive reorder buffer.
5. **Wire wrapping (optional).** Outer obfuscation can wrap each datagram. The product path is UDP; fake-TCP is a library carrier with no wired data plane in the CLI or GUI.

## Base v2 session

- **Pre-shared key.** The password is stretched with Argon2id using the fixed `tsubasa-psk-v1` label as salt, time cost 3, 64 MiB of memory, parallelism 4, and a 32-byte output. The same password yields the same key on client and server.
- **Handshake.** The initiator and responder perform an ephemeral X25519 exchange authenticated through a shared-key keyed transcript. A timestamp check accepts a limited clock window (about ±120 seconds), and repeated ephemeral keys are remembered for about four minutes. Directional session keys are derived with HKDF-SHA256, separated by role and transcript context.
- **Record protection.** Session payloads use AES-256-GCM with a 12-byte nonce and a 16-byte tag. Replay windows per session phase and path reject duplicate or stale frames. Outbound handshake retries back off from 250 ms, doubling to a 5-second interval.
- **Framing.** TLV capability negotiation is part of the handshake. Inner frame types include DATA, FRAG, KEEPALIVE, and none (`Data`). Fragmented payloads are reassembled with bounded state. Capability bitmaps stay `0` for the plain `client`/`server` UDP commands and are extended only by the relay/proxy path described below.
- **Post-quantum primitives.** ML-KEM-768 primitives and known-answer test vectors are present in the cryptography layer, but post-quantum key exchange is not negotiated by the shipping CLI data path. Treat session key establishment as X25519-based today.

The base v2 session has limits: it is not a complete implementation of every upstream behavior, and the CLI does not negotiate carries or look-alike flows. The plain `client` and `server` commands are best understood as a UDP tunnel to one fixed upstream.

## Optional loss recovery and reordering

The outer FEC layer groups inner DATA/FRAG frames into generations. The sender emits FECDATA sources and up to a configured number of FECREPAIR symbols. Generations flush on a 20 ms partial timer or when full, so a configured generation size is a maximum rather than a minimum latency.

- `--fec` or `--fec-repairs N` enables fixed outer FEC. `--fec-gen N` sets the source count (1–256, default 16).
- `--harq` requires FEC. It enables authenticated NACKs for missing sources and lets the sender answer with fresh repair symbols; recently sealed generations are retained for that purpose.
- `--reorder` opts into receive-side reordering **after** outer FEC recovery and inner fragment reassembly. `--reorder-depth`, `--reorder-hold`, and `--reorder-late` control the ring depth, hold timer, and late-accept window.
- Without explicit options, `client` and `server` send small encrypted PROBEREQ/PROBE rounds. If fewer than 80% of a round's replies return, the sender enables outer FEC with generation 16 and 8 repairs plus HARQ. Lossless paths stay on plain DATA/FRAG. `--basic` disables probing. The threshold is a heuristic, not an automatic best configuration; the profile that helps one path may not help another.

The stream-mode relay path (`relay`/`socks5`) does not apply this outer FEC/HARQ/reorder logic; its sessions use plain v2 stream delivery over UDP. Proxied UDP is best effort and is not repaired. FEC reduces some loss types but does not create bandwidth or guarantee performance.

## Streams and local proxy

The mixed listener is one unauthenticated local port. It accepts RFC 1928 SOCKS5 no-auth CONNECT and a limited HTTP proxy service: a CONNECT tunnel, or a single absolute-form plain HTTP/1.x request. It has no HTTP keep-alive, WebSocket upgrade, SOCKS5 BIND, or local UDP ASSOCIATE.

A local connection opens a logical stream inside the relay session. The current relay advertises capabilities `0x108`: `0x8` for the in-house provisional **TSMS/1** stream multiplexer (STREAM frame tag `0x0F`) and `0x100` for the authenticated UDP datagram extension. Each stream is opened as a TCP connection by the relay to the requested target. Target hostnames are resolved by the relay, never by the local proxy client. Domain connects use a Happy Eyeballs strategy: IPv4 preference with IPv6 attempts started in 250 ms steps. This behavior belongs to the product relay path and is not a claim of full upstream-streams wire compatibility.

A reserved probe stream reports relay liveness; `socks5 --control` publishes ready, stats, health, and stopped events as NDJSON on stdout. Privacy detail: streams are encrypted between client and relay. The relay can see target addresses, resolve names, and observe traffic metadata; TLS to a target stays end-to-end only if the target uses TLS and no interception is configured (Tsubasa-Sharp does not implement interception).

The `UpstreamStreams` library contains an upstream streams wire codec and a small state machine exercised by a harness. It is not wired into the CLI/SOCKS5 path and does not replace TSMS/1. Complete upstream streams behavior, including FEC/REPAIR generation, pacing/congestion control, and adaptive windows, is not shipping.

## Authenticated UDP extension

For TUN-originated UDP flows, `relay` and `tun` negotiate the `0x100` capability. Each flow is bound to a relay-validated target address; the relay does not allow a datagram to switch destinations. Datagrams are encrypted with the session and sent best effort: there is no retransmission or ordering guarantee, queues are bounded, excess packets are dropped and counted, and a lost relay path is not automatically reconnected. Local SOCKS5 does not expose UDP; this extension exists only between the TUN data plane and the relay. Network address translation entries age out independently of flow teardown.

## TUN data plane

The privileged `tun` command is IPv4-only and has a narrower rule set than the Rules library. On Linux it uses a TUN device; on Windows it requires Wintun and its driver. It composes the tunnel host with a TCP terminator, DNS policy resolver, fake-IP domain lookup, relay stream client, datagram extension, route/DNS ownership, and a recovery journal.

- **Routing and DNS.** It installs the split routes and a tunnel subnet, makes the tunnel peer the DNS sink, and restores routes and resolver configuration from the journal on clean stop. DNS can use plain UDP/TCP or encrypted DoH/DoT; certificate and hostname validation are always on for DoH/DoT, with no plaintext fallback. Hostname resolvers must be resolved to IPv4 before routes change, or pinned with `--dns-bootstrap`.
- **Fake-IP answers.** Fake-IP mode only synthesizes IPv4 A answers. For proxy-tier questions that reach the proxy DNS transports, A/AAAA records in every response section and SVCB/HTTPS IPv4/IPv6 address hints are removed before caching or returning the answer, so a client cannot obtain a real address that bypasses the fake-IP domain mapping. If no proxy DNS transport is configured, non-A queries receive an empty answer and never fall back to direct DNS.
- **Rules.** Accepted rules cover manual-group selection of the relay, exact/suffix/keyword domain rules, `GEOSITE` and domain-only `RULE-SET` entries, and a final `MATCH`. IP, port, protocol, process, and IPv6 conditions cause refusal rather than being ignored. `MATCH,DIRECT` needs a platform socket protector; other DIRECT rules are refused.
- **Direct sockets.** Linux binds direct sockets to the physical interface (`SO_BINDTODEVICE`); Windows uses unicast interface selection. Without that protector, DIRECT is unavailable. Proxied UDP uses the relay extension described above.
- **Validation scope.** A normal start/route/DNS/proxy/direct/clean-stop lifecycle has been exercised on Linux in an isolated network namespace. Windows, macOS, and Android TUN paths have not had equivalent live validation here; macOS TUN is not implemented. Packet-capture leak testing, crash/restart soak testing, and comparative throughput measurements are not complete. The desktop GUI does not expose TUN.

## Other carrier research

- **Fake-TCP.** This library builds TCP-looking datagrams with its own sequence/ACK state machine rather than using the kernel's TCP stack. A reliable endpoint adds bounded buffers, retransmission, and flow control; raw-socket and framed harness tests exist on Linux. The shipping CLI and GUI do not select it, no congestion control or cross-host performance result is claimed, and mobile builds do not provide it. Pattern-based middleboxes may recognize this traffic.
- **Carrier selection.** The `Carrier` library contains the upstream-compatible wire selector and a stateful coordinator. It is not connected to the CLI, UI, or real network adapters, so automatic switching between UDP and fake-TCP does not occur in the product.
- **Look-alike and padding research.** `Look` and related projects model first-flight packet shapes and length budgets. They are not wired into the runtime, do not implement complete TLS/QUIC handshakes, and should not be treated as disguising traffic from a determined observer.
- **Obfuscation.** `--obfs` wraps each wire datagram with AES-256-CTR under a PSK-derived key and a 17-byte outer header. Prefix styles include none, a random 5-byte prefix (default), and a TLS-record-like prefix. This changes bytes on the wire; it is not TLS, QUIC, or a promise of untraceability, and it does not hide timing or volume metadata.

## Operational implications

- **One UDP endpoint.** A relay listens on a single UDP socket and clients must reach it directly. Inbound UDP must be allowed at every firewall/NAT boundary; there is no TCP/TLS fallback, HTTP upgrade, or port-sharing fallback in the shipping code. `setup server --host` and any server firewall are responsibilities of the operator.
- **Rollout settings are part of the session profile.** Both ends must agree on password, transport settings, FEC/HARQ/reorder, and `--obfs`. A mismatch usually appears as a handshake failure or silence, not a helpful application error. Servers cannot enable outer FEC on the relay stream path; use the baseline configuration with `serve`.
- **FEC costs packets and added latency.** Every generation adds repair symbols and waits for its flush timer; HARQ retains recent generation state and can add feedback traffic. The adaptive probe responds to observed reply rate, not to measured page latency or CPU cost. Compare settings on your own path rather than assuming more repairs are always better.
- **Reordering has its own buffer trade-off.** `--reorder` delays delivery up to its hold window and accepts a bounded late window. It can recover ordering where packets arrive early relative to the normal path; it cannot repair packets that never arrive.
- **DNS and routes are local state.** The relay resolves names for relay streams. TUN installs routes/DNS and records a journal; stopping cleanly restores them from that journal. An unclean stop needs recovery with the same journal/interface, and the client should not be started twice on one host.
- **Android shares the data plane, not every desktop feature.** Its VpnService client uses the shared TUN pipeline, protection hooks, relay client, and datagram extension. That engine has not been validated on physical devices in this repository's checks. The iOS IPA contains no equivalent engine.

## Compatibility and non-goals

Tsubasa-Sharp is an independent C# implementation guided by the v2 protocol and selected upstream behavior. The CLI's local proxy uses TSMS/1 and is not a drop-in replacement for an upstream streams endpoint. There is no generic TCP/TLS fallback when UDP is blocked, no embedded sing-box/Mihomo core, and no support for loading Clash-style subscription files. Multi-path, load balancing, IPv6 TUN, ICMP, per-process rules, and full browser transparency are out of scope for the current release. Security properties and deployment guidance are covered in [Security & Privacy](security.md).
