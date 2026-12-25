# Protocol overview: implemented slices and boundaries

> Last updated: 2026-12-25 · Status: protocol slices, not complete upstream compatibility or a product protocol stack

[简体中文](../zh-CN/protocol-preview.md) · **English**

## High-level overview

Tsubasa-Sharp is a C# 15 / .NET 11 rewrite aimed at upstream tsubasa's wire protocol and network functionality. The current ordinary CLI path is a v2 **UDP** session (`client`/`server` advertise capabilities `0`). The local proxy experiment uses capability `0x8` and carries TCP streams through an in-house provisional TSMS/1 multiplexer to `relay`; its local listener also provides a limited SOCKS5 + HTTP mixed proxy. Upstream streams, the fake-TCP product carrier, automatic carrier selection, Look/QUIC, and more are currently libraries, harnesses, or target designs—not all wired into the product. FakeTcp reliable-channel and Carrier-coordinator libraries and Android VpnService host are committed but have no product data-plane wiring or acceptance; session lifecycle/system-proxy coordination is committed with local unit tests. The TUN device adapter libraries (`c2801e4`) are committed with unit tests, not wired into the product. Uncommitted working-tree CLI work is only in-development preview, not a delivered command.

The protocol is not a Clash/Mihomo/sing-box configuration compatibility layer and has no complete general HTTP forwarder; the `socks5` command's local listener provides only a limited HTTP bridge for `CONNECT` and single-request absolute-form plain HTTP (`caf2e57`, CLI `2956168`). The long-term target is [PLAN](../PLAN.md); current slice boundaries follow the [M6/M7 slice evidence](../dev/evidence/m6-m7-slices-zh.md) and the M0–M5 evidence/specs; check [Verification status](verification.md) separately for commits after the evidence snapshot.

## What is wired into the CLI path

| Part | Current implementation | Boundary |
|---|---|---|
| v2 base session | Password-derived Argon2id PSK, X25519 handshake, TLV capability negotiation, DATA/FRAG/KEEPALIVE/none frames, reassembly, replay windows, handshake retries | Base v2 slices; no complete upstream-stream data plane, PQ, carry/hops, or look |
| Outer FEC, HARQ, reorder | `client`/`server` can configure FEC/HARQ and inner DATA/FRAG sequence reorder; the default adaptive probe enables FEC + HARQ when fewer than 80% reply; capabilities remain `0` | A fixed configuration is not a global optimum or proven performance gain; `socks5` local proxy stream mode does not apply profile FEC/HARQ/reorder fields |
| Obfuscation | `--obfs`: PSK outer AES-256-CTR with a 17-byte header and `none`/`random` (5-byte) or `tls`-style prefix; wraps UDP wire datagrams for all commands | Not a TLS/QUIC handshake or complete camouflage; does not hide traffic-analysis metadata |
| Local stream proxy | One unauthenticated local port serves RFC 1928 SOCKS5 CONNECT and a limited HTTP proxy: `CONNECT` plus one absolute-form plain HTTP/1.x request, sharing in-house provisional TSMS/1 (STREAM `0x0f`, capability `0x8`) and `relay` as TCP exit | **Not upstream-streams wire-compatible**; no BIND, UDP ASSOCIATE, client authentication, HTTP keep-alive/upgrades, pacing/congestion control, or product leak protection; no real-browser/OS-proxy end-to-end acceptance for the HTTP bridge |
| Forwarding and exit | `client`/`server` forward UDP to one `--upstream`; `relay` resolves domains and opens target TCP connections for accepted streams | Server role is a test exit; no system service, helper, config generation, or operations commands |

For the v2 baseline see the [v2 wire spec](../dev/specs/v2-wire-zh.md) and [M1 protocol-core evidence](../dev/evidence/m1-protocol-core.md); for the proxy harness see [M3 local-proxy evidence](../dev/evidence/m3-proxy-slice.md); for obfuscation see the [M4 obfs spec](../dev/specs/m4-obfs-slice-zh.md).

## Library/harness work not yet wired

| Library/experiment | What exists or is evidenced | What is missing |
|---|---|---|
| Upstream streams compatibility (`UpstreamStreams`) | Upstream streams wire codec and minimal connection state machine (22 tests); a harness echoed 4096/131072/1048576 B | Not wired into CLI/SOCKS5; needs a harness-only `FieldReport`; no FEC/REPAIR generation, pacing/CC, adaptive window, loss, or AOT product validation; does not replace TSMS/1 |
| FakeTcp and reliable endpoint | Linux x64 raw-socket self-echo/framed interop, portable IPv4/TCP codecs, reliable-endpoint tests; `fa9739a` routes production connections through `ReliableTcpEndpoint` (library/tests) | Not wired into the product CLI/UI; no production carrier, congestion control, cross-host, real TUN, or performance completion; state-machine DPI can recognize it |
| Carrier auto-selection | Deterministic compatibility selector; `0b76dc1` adds a stateful UDP/fake-TCP coordinator with fail-closed blocked state and deterministic fake tests | Not wired into CLI/UI or real network adapters; no measured product carrier switching, cross-host validation, or G8 pass |
| Look, Config, Padding | Look first-flight shape/sampling research and mock (not full QUIC/TLS); setup v1 config validation/generation and padding length-model tests | Not wired into runtime/product; no complete Finished/certificate/ACK, capture schedule, real setup default generation, or wire padding KAT |
| `Client.Net`, `Dns`, `Rules` | IPv4 packet pipeline/UDP NAT, DNS cache/fake-IP/policy interfaces, rule compiler/engine tests | Not wired into real TUN, OS routes, port 53, or session routing; see [TUN/DNS/rules](tun-dns-rules.md) |
| `Tun`, Android VpnService host | `c2801e4` Linux TUN/Windows Wintun device adapter libraries with tests; `5fa8d0a` VpnService host with consent/notification/TUN lifecycle and engine seam | No wired data-plane engine or routes; by source the Android host reports Blocked/EngineUnavailable and never Running without an engine; no real-device/APK acceptance. Windows needs externally supplied wintun.dll |
| System-proxy manager and lifecycle | Reversible manager, restore ledger, three OS backend code paths and Settings UI; `48d7033` role reporting, `6c93eb5` capture/lifecycle coordination, both with local tests | Real OS enable/restore unverified, fake backend/ViewModel tests only; Running requires capture active, HTTP/HTTPS covered, and fresh stats health; see [Proxy modes](proxy-modes.md) |
| Share and QR libraries (`6aa92d5`, `068704c`) | Versioned `tsubasa-sharp://v1/share?...` URI, password generation, strict import, redacted export; QR renderer for terminal/PNG (payload cap 2331 bytes); URI contains a plaintext password and export has only an unkeyed checksum | Library-only: not wired into committed UI/CLI, scanning, or automatic profile writes; uncommitted `share` CLI preview is not delivered; see [Share in Configuration](configuration.md#share-uris-and-redacted-export-library-only-no-uicli-yet) |

## Explicit non-goals and non-claims

- There is no true slow TCP/TLS carrier and no automatic "slow first, fast later" fallback; when UDP is unavailable the preview may fail.
- It does not implement AnyTLS, VLESS, REALITY, TUIC, Hysteria, KCP, WebSocket, HTTP/2, gRPC, or other protocols/carriers, embed the sing-box/Mihomo Go core, or load Clash config/subscriptions.
- No undetectability, unblockability, full browser behavior, traffic-timing anonymization, multi-path, or load-balancing promise.
- Fake-TCP is not wired into the product, and the mobile target explicitly gives no fake-TCP. The committed Android VpnService host has no registered data-plane engine, reports Blocked/EngineUnavailable and never Running by source design, and must not be treated as a working phone VPN; iOS is conditional v1.1 scope.
- Implemented obfuscation, FEC, and protocol slices do not replace full M6/M7 and do not mean performance/security gates (G0–G14) passed.

## Evidence to check next

For tests and performance, trust [Verification status](verification.md): passing slice counts prove their unit/local scenarios, not protocol end-to-end, cross-platform, real-network, Android, or security acceptance. The committed UI/CLI has no share-URI import, QR, or scanning flow yet; the `TsubasaSharp.Share` and `TsubasaSharp.Qr` libraries provide share URIs/redacted export and rendering, but these are not encrypted transport, an encrypted backup, or a general subscription format—see [Configuration](configuration.md#share-uris-and-redacted-export-library-only-no-uicli-yet).

---

[简体中文](../zh-CN/index.md) · [English](index.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 slice evidence (Chinese)](../dev/evidence/m6-m7-slices-zh.md)
