# Security and privacy

> Last updated: 2026-12-25 · Status: development preview; no independent security review and no "undetectable" or complete leak-protection claim

[简体中文](../zh-CN/security-privacy.md) · **English**

## Threat model and explicit non-claims

This preview is for source builds, local experiments, and protocol-slice validation, not an audited anonymity or anti-censorship product. A network observer can see timing, direction, and traffic volume between you and the endpoint, and may block UDP or actively probe traffic patterns. The password is shared; there are no user accounts, multi-user isolation, or a built-in anonymity network.

| Risk/boundary | Current fact |
|---|---|
| Upstream tsubasa and protocol | Slices follow v2 (Argon2id-derived PSK, X25519 handshake, AEAD data protection, replay protection, and so on), but this is not the complete upstream product or a formal security audit. Upstream names/copyrights belong to their authors; this is an independent rewrite |
| Obfuscation | Current CLI `--obfs` is a PSK outer AES-256-CTR layer with a 17-byte header; it is **not full TLS/QUIC**. Look experiment libraries and synthetic first-flight research are not wired into the product, so they do not justify claiming browser- or QUIC-like camouflage |
| fake-TCP | FakeTcp is a Linux raw-socket/endpoint and reliable-channel library; the Carrier coordinator is also a library slice. Commits `fa9739a`/`0b76dc1` add tests but no CLI/UI or real data-plane wiring, and no G2/G8 acceptance. Its state machine can be recognized by DPI that tracks connection state; it does not guarantee crossing a block |
| Traffic analysis | No anonymization of timing, packet sizes, or access patterns; no guarantee to hide that a tunnel is in use; no "undetectable" or "works on any network" claim |
| Mobile | The target design gives Android UDP only and no fake-TCP. `5fa8d0a` commits an Android VpnService host with consent/notification/TUN lifecycle and an engine seam, but no engine is registered: by source it reports Blocked/EngineUnavailable and never Running. No device validation or installable APK exists; it is not a working phone VPN. iOS is conditional v1.1 scope |
| No slow fallback | There is no automatic fallback to real TCP/TLS; when UDP is blocked, the experimental path may be unusable rather than silently changing protocols against your expectation |
| Global capture | No wired TUN, system DNS takeover, or automatic fail-closed. Apps not configured for the proxy can still connect directly; DNS leak protection is not implemented. System proxy affects only apps that honor it, and real OS behavior is unverified. An earlier audit found a proxy-role mismatch; `48d7033`/`6c93eb5` commit role reporting and lifecycle coordination, but these remain local-state/fake-backend results, not real-OS acceptance |

## Local proxy and shared password

The `socks5` command provides an **unauthenticated SOCKS5 + HTTP mixed proxy** on one local port: SOCKS5 supports CONNECT only; HTTP supports CONNECT and single-request absolute-form plain HTTP. It has no username/password or per-process ACL; any process that can reach the port with local permissions may use it. The profile defaults to `127.0.0.1:1080`; do not change the listener to `0.0.0.0` or a public address. `relay` is an experimental TCP exit and should run only on a host you control, with listener scope and firewall considered.

Never use the example `doc-test-password` as a real password. CLI `--password PW` can appear in shell history, process arguments, and process monitoring; prefer an environment variable. Environment variables are not invisible to every process either: processes with the same user or suitable permissions may read them. The UI password entry is masked and its value stays only in current process memory, never in profiles, settings, or logs; the environment variable is only a fallback source.

## Local data and logs

- Current preview profiles, theme/language preferences, and the system-proxy ledger live locally under `LocalApplicationData/TsubasaSharp`. There is no default cloud sync, telemetry, or automatic crash upload. This implementation does not encrypt them; they rely on OS account/file permissions.
- Profiles store only the password's **environment-variable name**, not a plaintext password. Do not write real passwords into profiles or examples. Profile saves use a same-directory temporary file and move, without parent-directory `fsync`, cross-process write locking, or network-filesystem guarantees.
- UI control-plane logs retain at most 500 entries of up to 1024 characters each and are redacted for known controller patterns. This is not full sanitization of arbitrary secrets, URLs, domains, or payloads. CLI logs go to stderr and may contain endpoints and error descriptions. Review and trim real addresses, passwords, and personal information before sharing logs.
- The local HTTP bridge parses and rewrites the single request line and headers and forwards the request body and response; this is not traffic retention or TLS MITM. TLS inside a `CONNECT` tunnel is not decrypted, and streams still use provisional TSMS/1. Do not rely on an unaudited preview for sensitive traffic on untrusted networks or shared accounts.
- **Share/QR/server secrets:** share URIs contain a plaintext password; do not log, screenshot, or post them. UI copy/import and `share qr` handle them in memory/OS clipboard or terminal/PNG output, and the UI share import writes a profile with a derived ID after validation. `setup server` writes an owner-only server config containing the password plus terminal/output URI or owner-only `--uri-file`/`--qr-png` files (0600 on Unix; Windows attempts a best-effort current-user-only ACL). `serve` reads that config and logs no password/URI. `--json` for setup/share deliberately omits the URI, password, and QR payload. QR codes and URI files are not encrypted; delete them when no longer needed. `share inspect/export` are redacted and contain no password.

## Protocol and dependency boundaries

Current CLI `relay`/`socks5` use an in-house provisional TSMS/1 multiplexer and are **not wire-compatible with upstream streams**. Plain `client`/`server` are UDP datagram slices. There is no PQ, no true TLS carrier, and no full traffic-analysis protection. See the [M6/M7 slice evidence](../dev/evidence/m6-m7-slices-zh.md), [M3 proxy evidence](../dev/evidence/m3-proxy-slice.md), and [M4 obfs slice spec](../dev/specs/m4-obfs-slice-zh.md) for related limits.

Third-party components, native libraries, and licensing information are in [LICENSE](../../LICENSE), [third-party notices](../dev/third-party-notices.md), and the [native provenance list](../../native/PROVENANCE.md). Build instructions do not waive licenses or security review.

## Sharing and reporting

Share URIs are now wired into the UI and CLI. `TsubasaSharp.Share` provides versioned URIs, password generation, strict import, and redacted export; `TsubasaSharp.Qr` renders terminal/PNG QR codes with a 2331-UTF-8-byte payload limit. UI import (text or UTF-8 file) validates, saves a profile, and keeps the password in the run's memory-only store; Dashboard copies a URI only when that password is still in memory and encodable. CLI `share inspect/export` prints redacted data; `share qr` and `setup server` intentionally output the full URI/QR (terminal, PNG, or URI file), while their `--json` mode never includes secret material. There is still no QR scanning, subscription import outside the strict URI format, encrypted link, or encrypted backup.

A share URI contains a **plaintext password of 32..1024 UTF-8 bytes**; anyone holding it can read the secret. It is not an encrypted link. Password generation uses cryptographic randomness but does not store the password securely. Redacted export sets `containsSecret=false` and `encrypted=false`; `integritySha256` is only an unkeyed checksum, **not a MAC, signature, or encrypted backup**, and cannot recover the password. See [Share in Configuration](configuration.md#share-uris-importexport-and-qr) and the [Share library README](../../src/TsubasaSharp.Share/README.md). The project has not published a subscription format beyond this strict format; do not invent one from planning docs. When reporting an issue, do not post share URIs, real passwords, private endpoints, unredacted logs, or complete profiles publicly; these docs publish no private security-reporting channel or response deadline.

---

[简体中文](../zh-CN/security-privacy.md) · [English](security-privacy.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 slice evidence (Chinese)](../dev/evidence/m6-m7-slices-zh.md)
