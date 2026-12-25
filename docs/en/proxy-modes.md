# Proxy modes and limits

> Last updated: 2026-12-25 · Baseline `ae7c4c0` · Status: experimental local mixed proxy and privileged TUN CLI; explicit system-proxy capture has limited Windows verification; Linux TUN has one isolated live run, still not a general VPN

[简体中文](../zh-CN/proxy-modes.md) · **English**

## Modes at a glance

| Mode | Current status | Traffic scope | Key limits |
|---|---|---|---|
| Local mixed proxy `socks5` | Preview: one loopback TCP port serving no-auth SOCKS5 CONNECT and limited HTTP proxy | TCP apps that support SOCKS5/HTTP proxy (TLS through CONNECT) | The local listener accepts no UDP; no SOCKS5 UDP ASSOCIATE, BIND or full HTTP proxy; bind loopback only, with no client authentication |
| `relay`/`socks5` to exit | Authenticated v2 session negotiates capability `0x108`: streams `0x8` + UDP datagram extension `0x100` | Proxied streams to target TCP; with TUN, UDP datagrams through the authenticated relay | TSMS/1 is a provisional in-house protocol, not upstream-streams wire compatible; one relay; UDP has no retransmission/reordering |
| Privileged TUN (`tun --profile`) | Foreground CLI; one normal lifecycle run in an isolated Linux netns; not in UI | Narrow-rule IPv4 TUN; TCP and proxy UDP; final `MATCH,DIRECT` only with a platform socket protector | No IPv6, ICMP, full non-domain rules or TUN DoH/DoT; no live Windows Wintun/macOS/Android run; no leak/crash-recovery acceptance |
| `client`/`server` v2 UDP | Datagram forwarders and FEC/HARQ/reorder/obfs options exist | One app UDP peer to one `--upstream` over a v2 UDP session | Not a TCP proxy or local SOCKS/HTTP; does not capture OS traffic; capabilities `0`, no PQ |
| Desktop system-proxy capture | Explicit switch; Windows WinINet programs HTTP and HTTPS roles; opt-in Windows loopback HTTP checks pass | Applications that honor the OS system proxy | No live Linux/macOS validation, browser/HTTPS E2E or kill switch; apps ignoring the proxy and DNS are not covered |

## Local SOCKS5 + HTTP mixed proxy

`socks5` binds one no-auth local TCP port and distinguishes SOCKS5 (`0x05`) by first byte from an ASCII HTTP method. It establishes streams over an authenticated relay session carried in UDP, not by contacting targets directly.

- SOCKS5 supports CONNECT only (IPv4, IPv6 or domain) and refuses BIND and UDP ASSOCIATE. HTTP supports `CONNECT host:port` and one absolute-form plain HTTP/1.x request, rewritten to origin-form, with `Host` set, hop-by-hop proxy headers stripped and `Connection: close` added.
- Plain HTTP handles one request per connection, with no keep-alive, response reframing or protocol upgrade. Request heads cap at 32 KiB; malformed/oversized 400, unsupported method 405, head timeout 408, connector failure 502/504. Use `CONNECT` for TLS.
- Target names are resolved on the relay side. Domain dialing on the relay/client path uses Happy Eyeballs (IPv4 first, 250 ms stagger, first successful connection), avoiding a long stall on unreachable IPv6.
- The local port has no client authentication and must bind loopback only. With `--profile` it reads the strict v1 profile's host, port, password environment-variable name and obfs prefix; profile FEC/HARQ/reorder are ignored with a warning.

Proxy UDP boundary: relay/socks5 wire capability is `0x108`; UDP is an authenticated additional datagram extension, not support for UDP ASSOCIATE on the local mixed listener. UDP is used only by the TUN data plane to relay-associated flows: each flow's target is fixed and validated by relay, service is best effort with no retransmission/ordering, a bounded queue records drop counts, and a single relay has no automatic reconnect. If relay does not negotiate the extension or rejects the target, that flow fails closed and never falls back to direct. Idle NAT eviction does not close self-created TCP relay flows.

## Privileged TUN CLI

`tun --profile PATH` is the foreground privileged IPv4 TUN entry using `TunnelHost`/`Tun.Runtime` to create the interface, half-default routes, DNS takeover and recovery journal. Defaults are `GROUP g type=manual nodes=relay selected=relay` plus `RULE MATCH,PROXY(g)`. See [TUN, DNS, and rules](tun-dns-rules.md) for rule and DNS details.

- Accepts `GROUP`, `DOMAIN`/`DOMAIN-SUFFIX` PROXY/REJECT and final MATCH. Final `MATCH,DIRECT` is accepted only when the platform can construct direct-socket protection (Linux `SO_BINDTODEVICE`; Windows `IP_UNICAST_IF`/`IPV6_UNICAST_IF` + bound upstream); otherwise it is refused before start. Non-MATCH domain-dependent DIRECT remains refused.
- TCP and proxy UDP through the authenticated relay extension are wired; ICMP is not forwarded and IPv6 is not managed. DoH/DoT and the broader rule bridge are library-level, not wired into CLI/UI TUN upstream or rule selection.
- The isolated Linux netns run observed: direct target timeout before TUN; half-default routes and `/etc/resolv.conf -> 10.111.222.2` after start; literal IPv4 HTTP marker, `example.org`/`example.net` HTTP 200 via fake-IP+relay, `example.com` `DOMAIN-SUFFIX REJECT` DNS failure (curl exit 6), and proxy UDP echo succeeded; after 75 s it exited 0, removed interface/journal and restored DNS. It proves one normal Linux lifecycle only, not full G12/G13; no packet-capture leak test, crash recovery, soak, Windows Wintun/macOS/Android or performance result exists.
- Do not use it as a general VPN; test only on a disposable, authorized host with clean interfaces. TUN is not wired into the desktop UI.

## System proxy, `client`/`server`, and boundaries

- Desktop system proxy is an explicit capture mode, never enabled automatically on `EngineReady`. Windows WinINet programs only HTTP/HTTPS on the same endpoint and neither reports nor supports a SOCKS5 role; macOS/GNOME backends report only programmable roles. See [Uninstall and recovery](uninstall-recovery.md) for the restore ledger and manual recovery.
- `client`/`server` are v2 UDP datagram forwarders: each app peer gets a session to one `--upstream`. They provide no local proxy protocol or OS route capture.
- There is no system-wide kill switch, automatic firewall change, IPv6 takeover or complete DNS leak protection. Proxy modes cover only explicitly configured apps; TUN covers only IPv4 traffic routed to its interface by the OS; apps on other network paths may still connect directly.
- No automatic carrier switching is delivered; FakeTcp/Carrier are not wired into the real product data plane. Read [Known limitations](limitations-roadmap.md) before choosing TUN, system proxy or local proxy.

---

[简体中文](../zh-CN/proxy-modes.md) · [English](proxy-modes.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [progress evidence (Chinese)](../dev/evidence/plan-progress-2026-12-25-zh.md) · [live TUN run evidence (Chinese)](../dev/evidence/live-tun-relay-2026-12-25-zh.md)
