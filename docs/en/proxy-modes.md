# Proxy modes and limits

> Last updated: 2026-12-25 · Status: local mixed SOCKS5/HTTP proxy is an experimental preview; system proxy is not live-validated; TUN is not implemented as a product capability

[简体中文](../zh-CN/proxy-modes.md) · **English**

## Modes that exist today

| Mode | Status today | Traffic scope | Key limits |
|---|---|---|---|
| Local mixed proxy (`socks5` command) | The command exists and serves SOCKS5 + HTTP; CLI wiring landed in `2956168` as a development preview; the desktop UI starts a session through it | Only TCP apps explicitly configured to use that local endpoint | SOCKS5 is unauthenticated CONNECT only; HTTP is CONNECT or one absolute-form plain HTTP request; no BIND/UDP ASSOCIATE, keep-alive, or upgrade. Uses provisional TSMS/1 to `relay`, not upstream-streams compatible and not a global proxy |
| UDP datagram forwarding (`client` + `server`) | M1/M2 slice commands exist | Datagrams from a local UDP peer, forwarded by the server to one fixed UDP `--upstream` | Not an HTTP/TCP proxy and not system capture; no DNS proxy, rule routing, or automatic carrier |
| System proxy (desktop Settings) | Manager, restore ledger, Windows/Linux/macOS backend code, Settings wiring; committed `6c93eb5` coordinates capture with engine readiness, and `48d7033` reports roles actually served by the mixed listener | Only apps that honor system proxy settings; not DNS or all traffic | **Real OS enable/disable/restore are not live-tested**, only fake-backend/ViewModel tests. `Running` needs capture active, HTTP/HTTPS roles covered, and fresh stats health; this is a local state, not real-network acceptance |
| TUN | **Not implemented as a product capability**; no UI switch or CLI flag | None | No product TUN wiring, OS routes, DNS takeover, loopback protection, or privileged helper. `c2801e4` commits Linux/Windows TUN device adapter libraries, `9b6dff8`/`294c6c0` add TcpStack and Routing adapters, and `5fa8d0a` commits an Android VpnService host with an engine seam, but none is wired into a runtime session and the host has no registered engine, so it never reaches `Running`. See the [dedicated page](tun-dns-rules.md) |
| Rule / Global / Direct modes | Implemented/tested only in the rules library | None (not wired) | Current CLI/UI cannot switch these modes; no rule-hit explanation or proxy-group UI |

No mode takes over all apps automatically today. `socks5` provides a local mixed-proxy listener that applications must configure explicitly, not a transparent proxy; there is no global TUN, per-app routing, delivered automatic carrier switching, or system-level block-on-disconnect. OS proxy settings or an app's own direct connections can bypass this preview.

## Local mixed-proxy preview path (SOCKS5 and HTTP)

The CLI command is still named `socks5`, but it accepts two proxy protocols on one local TCP port (CLI wiring committed in `2956168`): a leading byte of `0x05` selects SOCKS5; otherwise the connection is parsed as an ASCII HTTP method token. With `--profile`, the default listener is `127.0.0.1:1080`; `--listen` can set it explicitly or use port 0.

- **SOCKS5:** unauthenticated CONNECT only, for IPv4, IPv6, or domain targets; BIND and UDP ASSOCIATE are refused.
- **HTTP:** supports `CONNECT host:port` tunnels (answering `200 Connection Established`) and absolute-form ordinary HTTP/1.x requests (`GET`, `HEAD`, `POST`, `PUT`, `DELETE`, `OPTIONS`, `PATCH`). The proxy rewrites the request line to origin-form, replaces `Host` with the request-target authority, strips hop-by-hop proxy headers, adds `Connection: close`, then relays the request body and response. Apps needing TLS or an end-to-end stream use `CONNECT`.
- **HTTP limits:** a plain HTTP client connection carries one request only; persistent keep-alive, response reframing, and protocol upgrades (for example WebSocket Upgrade) are unsupported. Request heads are capped at 32 KiB; malformed/oversized heads get 400, unsupported methods 405, a head-read timeout 408, and connector failures 502/504.
- **Shared path:** both protocols share one `relay` UDP session, connector, and counter set. The client connects to another `relay` process over an **in-house, provisional TSMS/1 stream multiplexer** with capability `0x8`, carrying STREAM frames inside v2 UDP; `relay` opens the TCP connection to the target. This is not upstream-streams wire compatible.
- **Verification boundary:** mixed listening has library and CLI unit/local integration tests in `caf2e57`/`2956168`; there is no real-browser, real-network, or OS system-proxy end-to-end acceptance, and earlier builds may still be SOCKS5-only. See the [CLI command reference](cli.md) for all options.

Whether a domain is resolved locally depends on the app: if it hands the domain to the proxy, resolution happens at `relay`; if it resolves locally first, DNS behavior belongs to the app. This preview has no DNS takeover or leak protection. Treat it as a local experiment, not a leak-protecting global VPN.

The local mixed listener has no client authentication; any local process that can reach that port can use it. Do not expose the listener to a LAN or the public Internet.

## Boundaries of the UDP forwarding commands

`client` binds a local UDP port and creates a v2 UDP session to `server` for each local app peer. `server` forwards decrypted datagrams to one UDP address given by `--upstream` and tunnels replies back. These are protocol slices and test entry points, not a browser or system proxy:

- They do not listen for TCP, interpret SOCKS5/HTTP, or support arbitrary targets.
- They do not support upstream streams, real TLS, or a delivered fake-TCP carrier. `fa9739a` and `0b76dc1` commit FakeTcp reliable-channel and Carrier-coordinator libraries with tests, but they are not wired into the CLI/UI or accepted for real networks. `--fec`, `--harq`, `--reorder`, `--basic`, and `--obfs` affect only this UDP experiment.
- The adaptive default differs between `client`/`server` and static `socks5`; `socks5` ignores a profile's FEC/HARQ/reorder fields. Do not use UDP tuning as proof of local SOCKS5/HTTP stream acceleration.

## System proxy: status and risk

After a local session supplies an endpoint, desktop Settings can ask the system-proxy manager to enable the OS manual proxy. The manager first resolves an older ledger, captures current settings, writes a restore ledger, then applies the change; disable or the next status read tries to restore. Backend code covers Windows registry/WinINet, Linux `gsettings`, and macOS `networksetup`.

These backends have only **fake-backend and ViewModel tests**: no real OS enable/disable/restore result, and no guarantee to cover every desktop environment or every app that honors proxy settings. An earlier audit found that system-proxy wiring requested the OS HTTP-proxy role while the engine only served SOCKS5; commits `48d7033` (role reporting) and `6c93eb5` (coordinated capture) address that source-level mismatch. Enabling while stopped arms the next session; a ready engine applies immediately, and stop/failure/dispose attempts restore. `Running` requires active capture, HTTP and HTTPS roles covered, and fresh stats health; `Degraded`/`Blocked` are coordinator states, not a network probe. The existence of a mixed listener or OS backend code still does not establish that Settings works on a real system. Treat it as an untested entry, not an accepted feature. If you enabled it, read [Uninstall, cleanup, and recovery](uninstall-recovery.md) before cleanup, keep the restore ledger, and check the actual OS proxy state.

## What is not guaranteed on failure

- There is no TUN today, so no product-level fail-closed/block-on-disconnect promise; apps not configured for the proxy can still connect directly.
- SOCKS5 streams support CONNECT only, not BIND or UDP ASSOCIATE; plain HTTP handles one request and does not guarantee keep-alive/upgrades. Refused or unimplemented features do not silently fall back to direct or UDP.
- There is no slow-then-fast TCP/TLS fallback and no undetectability or works-on-any-network guarantee. If UDP is blocked, this carrier may be unusable.
- No measured automatic carrier selection exists; the committed `Carrier` coordinator and FakeTcp reliable-channel libraries are not wired into the CLI/UI and have no real-network G8 acceptance. There is no PQ or complete QUIC/TLS look product implementation.
- This remains a development preview: real end-to-end networking, live system-proxy behavior, DNS leaks, and performance acceptance are incomplete. See [Verification status](verification.md) and [Known limitations](limitations-roadmap.md).

---

[简体中文](../zh-CN/proxy-modes.md) · [English](proxy-modes.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 slice evidence (Chinese)](../dev/evidence/m6-m7-slices-zh.md)