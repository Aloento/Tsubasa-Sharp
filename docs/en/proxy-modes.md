# Proxy modes and limits

> Last updated: 2026-12-25 · Baseline `c2a23b1` · Status: experimental local mixed proxy; explicit system-proxy capture has limited opt-in Windows verification; foreground `tun` CLI exists but no real privileged TUN has been run

[简体中文](../zh-CN/proxy-modes.md) · **English**

## Modes that exist today

| Mode | Status at `c2a23b1` | Traffic scope | Key limits |
|---|---|---|---|
| Local mixed proxy (`socks5`) | Serves SOCKS5 + limited HTTP on one loopback TCP port; the desktop UI starts a session through it | Only TCP apps explicitly configured to use that endpoint | No-auth SOCKS5 CONNECT; HTTP CONNECT or one absolute-form plain HTTP/1.x request; no BIND/UDP ASSOCIATE, keep-alive, or upgrade; in-house TSMS/1, not upstream streams |
| UDP datagram forwarding (`client` + `server`) | M1/M2 slice commands remain | Datagrams from a local UDP peer to one fixed server-side UDP `--upstream` | Not HTTP/TCP proxy or system capture; no DNS proxy, rules, or automatic carrier |
| System proxy (desktop Settings) | Reversible manager, restore ledger and OS backend code; coordinator ties capture to engine readiness; opt-in Windows loopback HTTP tests passed | Only apps honoring OS proxy settings | Windows backend sets HTTP/HTTPS only; macOS/GNOME untested live. No browser/HTTPS E2E, no leak-free claim; explicit capture only |
| TUN (`tun --profile`) | Committed foreground privileged desktop CLI (`2f41ed0`) using TunnelHost/Tun.Runtime/TcpStack/Routing/Dns | IPv4 TUN traffic governed by narrow accepted rule set; only TCP forwarded via relay; no DIRECT rules/UDP forwarding | **No real privileged TUN run here**, no UI/DNS/rule editor, no proxy UDP, no DoH/DoT product path, no IPv6. See [TUN, DNS, and rules](tun-dns-rules.md) |
| Rule / Global / Direct modes | Full Rules library plus a narrow bridge used by `tun --rules` | Only the accepted `tun` rule subset is wired | No general mode switch, full rule types, remote datasets, hit diagnostics, or rule UI; not wired into the local proxy command |

No mode is an accepted system-wide, leak-free VPN. Apps not configured to use the local proxy can still connect directly. TUN requires administrator/root and explicit desktop CLI use; the desktop UI has no TUN capture. OS proxy behavior and TUN host behavior remain OS-dependent and only partially tested.

## Local mixed-proxy preview (SOCKS5 and HTTP)

`socks5` accepts two proxy protocols on one local TCP port: a leading byte `0x05` selects SOCKS5; otherwise the connection is parsed as an ASCII HTTP method token. With `--profile`, the default listener is `127.0.0.1:1080`; `--listen` sets it explicitly and may use port 0. The listener is unauthenticated: bind loopback only.

- **SOCKS5:** CONNECT only for IPv4, IPv6, or domain targets; BIND and UDP ASSOCIATE are refused.
- **HTTP:** supports `CONNECT host:port` tunnels (answering `200 Connection Established`) and absolute-form ordinary HTTP/1.x requests (`GET`, `HEAD`, `POST`, `PUT`, `DELETE`, `OPTIONS`, `PATCH`). The proxy rewrites the request line to origin-form, replaces `Host` with the request-target authority, strips hop-by-hop proxy headers, adds `Connection: close`, then relays the request body and response.
- **HTTP limits:** one plain HTTP request per client connection; no persistent keep-alive, response reframing, or protocol upgrades such as WebSocket. Request heads are capped at 32 KiB; malformed/oversized heads return 400, unsupported methods 405, head-read timeout 408, connector failures 502/504. Use `CONNECT` for TLS.
- **Shared path:** both protocols share one authenticated relay UDP session, connector, and counters. The client uses an **in-house provisional TSMS/1 stream multiplexer** (`STREAM` frames, capability `0x8`) over v2 UDP; `relay` opens the target TCP connection and resolves names. This is not upstream-streams wire compatible.
- **Profile tuning:** `socks5 --profile` reads server host/port, password environment-variable name, and obfuscation prefix; it ignores the profile FEC/HARQ/reorder fields with a warning. Do not treat UDP FEC tuning as stream acceleration.
- **Verification boundary:** mixed listening has library and CLI unit/local integration tests; no full-browser, HTTPS-system-proxy, or third-party app acceptance. The relay HTTP bridge parses/rewrites headers and forwards bodies; it does not decrypt TLS inside CONNECT or retain traffic.

Whether a name is resolved locally depends on the app: if it hands the domain to the proxy, `relay` resolves it; if it resolves first, that DNS belongs to the app. There is no DNS capture in this mode. See [CLI reference](cli.md) for all options and control events.

## TUN CLI (foreground, unverified privileged path)

`tun --profile PATH` uses the committed TunnelHost data plane rather than a helper daemon. It requires a clean IPv4 interface, administrator/root, platform networking tools, and on Windows an externally supplied `wintun.dll`. It captures the original interface state, writes a recovery journal, applies OS routes/DNS, and restores on clean stop. Current rules accept only `GROUP`, `DOMAIN`/`DOMAIN-SUFFIX` with PROXY or REJECT actions, and a final `MATCH,PROXY`/`MATCH,REJECT`; every DIRECT rule is rejected, only TCP is forwarded, and proxy UDP is not implemented. The final catch-all keeps unknown fake-IP domains fail-closed. There is no real TUN run, real crash-residue test, full leak test, or UI integration yet.

Do not confuse this with a mature VPN kill switch: only traffic routed by the OS into the TUN is covered, only TCP is forwarded (no UDP/ICMP), IPv6 is not managed, and other DNS/route changes or apps can bypass it. Details, OS prerequisites, journal role, and errors are on the [TUN page](tun-dns-rules.md).

## System proxy: status and risk

System proxy is an **explicit capture choice** in desktop Settings, not automatic and not implied by local engine readiness. The coordinator applies it only after the local engine is ready (or arms the next session when stopped), and tries to restore on stop, failure, and dispose. After a restore failure it does not silently re-arm on the next start; inspect the real OS state. The manager captures original OS settings into a restore ledger before applying, skips restoration if another program/user changed them, and preserves a corrupt ledger instead of overwriting it.

- Backends report only roles they program: Windows WinINet supports HTTP/HTTPS (no SOCKS claim); macOS and GNOME paths report all roles; invalid/unsupported backends report none. Protection requires HTTP and HTTPS coverage. The listener serves the matching roles.
- `Running` requires capture `Active`, the required roles covered, and fresh engine health evidence (relay-liveness `health` when reported, otherwise a fresh `stats` fallback after ready). This is control-plane state, not proof of Internet reachability or absence of leaks.
- Opt-in Windows tests on 2026-12-25 passed: two real WinINet settings/restore cases and one HTTP GET through real CLI `relay` + mixed engine listener driven via the WinINet system proxy, with registry and ledger restored afterward. These tests are **skipped by default** (`TSUBASA_SYSTEM_PROXY_LIVE=1` enables them) and use loopback HTTP. There is no browser/HTTPS end-to-end, no Linux/macOS live validation, no full coverage of proxy-aware/ignoring apps, and no production acceptance.
- Do not delete `system-proxy-ledger.json` by hand. See [Uninstall and recovery](uninstall-recovery.md) for the safe recovery order.

## What is not guaranteed on failure

- Local proxy mode covers only explicitly configured apps. TUN CLI covers only OS-routed IPv4 traffic accepted by its rules; proxy UDP is absent and there is no system-wide kill switch. Apps using another network path can still connect directly.
- No true slow TCP/TLS carrier or automatic slow fallback exists; a network blocking the relay UDP path may have no usable route.
- FakeTcp production connections use the reliable endpoint library and Carrier has a coordinator with fake tests, but neither is wired into the CLI/UI data plane or accepted as a real carrier switch. No G2/G8 (or G0–G14) gate passed; no PQ, full QUIC/TLS look, or undetectability claim.
- Performance, IPv6, full DNS leak behavior, real privileged TUN recovery, and Linux/macOS system-proxy mutation are not accepted. See [Verification status](verification.md) and [Known limitations](limitations-roadmap.md).

---

[简体中文](../zh-CN/proxy-modes.md) · [English](proxy-modes.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [2026-12-25 progress evidence (Chinese)](../dev/evidence/plan-progress-2026-12-25-zh.md)
