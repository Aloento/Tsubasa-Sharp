# Security & Privacy

**English** | [简体中文](../zh-CN/security.md) · [Project README](../../README.md)

Tsubasa-Sharp protects the path between a client and the relay it trusts. It is not an anonymity system, does not defeat a determined network observer by itself, and cannot protect data after the relay forwards it. This page states the trust boundaries, credential locations, integrity mechanisms, and practical hardening steps for the current release.

## Trust model

- **Your relay and password are the root of trust.** Anyone with the server password and reachability can use the relay; anyone who controls the server can observe target addresses, resolved names, timing, volume, and unencrypted application payloads. Run the relay where you are willing to place that trust.
- **The local client is trusted.** Profiles, preferences, environment variables, and the in-memory password are readable by the user and typically by administrators or malware running as that user. There is no client-side vault or hardware-key requirement.
- **Network attackers** see a UDP or fake-TCP conversation to the relay's address. They can observe addresses, packet sizes and timing, block it, or attempt active interference. They do not see session plaintext without the password; the v2 session uses ephemeral X25519 and authenticated encryption. Obfuscation is not a guarantee against inspection.
- **Destinations and applications** are outside the relay encryption boundary. TLS to a destination is end-to-end when the destination uses TLS and nothing on the host intercepts it; Tsubasa-Sharp implements no interception. The relay itself can still see the metadata above and can resolve target names for streams.
- **No anonymity, Tor, or onion routing is provided.** There is no multipath, cover traffic, or traffic-analysis protection. Fake-TCP is a carrier for restrictive networks, not a claim that traffic is indistinguishable from ordinary TCP.

## Transport security

The base v2 UDP datagram session uses Argon2id to stretch the shared password into a key, an ephemeral X25519 exchange authenticated by a keyed transcript, and AES-256-GCM records with directional keys derived through HKDF-SHA256. Timestamp checks, replay windows, a bounded fragment state, and retry backoff limit abuse. Relay streams add TSMS/1 framing inside that encrypted session; the authenticated UDP extension binds each datagram flow to its relay-validated target. See [Protocol](protocol.md) for constants and limits.

Post-quantum key exchange is not available: the shipping handshake does not perform a KEM exchange or phase switch and never advertises the PQ capability bit. ML-KEM-768 primitives and known-answer tests are library code only. `--obfs` wraps each datagram with AES-256-CTR under a PSK-derived key and a 17-byte header; it does not replace the session AEAD, is not TLS, and does not hide traffic shape. Fake-TCP is Linux-only and uses a user-space TCP-like state machine; middleboxes may recognize it.

The fake-TCP carrier on Linux needs raw sockets and installs an outgoing TCP RST-suppression rule scoped to its port (iptables, with a dedicated nftables table fallback). Those rules and the relay port must be restricted to the hosts and networks you intend. `doctor` reports probe failure but is not a network scanner.

## Secrets and where they live

| Secret or credential | Where it exists | Protection and caveats |
| --- | --- | --- |
| Shared relay password | `server.json` (plaintext); mobile keychain for the iOS App Group; GUI memory; optionally an environment variable or `--password` | Server config files and share URIs must be owner-only. The CLI/GUI never prints the password; `--password` is visible in the process command line. Environment variables are readable by the same user's processes. There is no encrypted server-config store. |
| Share URI or QR payload | Whatever screen, clipboard, file, chat, or image you put it in | The URI embeds the password in plaintext. `share qr` output and `profile export --share-uri` are secret output. Importing into a profile drops the password and stores an environment-variable name only. The product has no QR scanner. |
| Redacted profile export | Files you create with `share export` or `profile export --json` | Omits the password and contains no encryption. `integritySha256` is an unkeyed checksum: it detects accidental changes only, not authorship. It is not a share credential or backup. |
| Client environment variable | The shell or process environment named by the profile | Never written to the profile. Choose a dedicated variable; do not export it in shared shells or commit it to version control. |
| Server share material | `--uri-file`, `--qr-png`, setup output | Files created by `setup server` are secret. Treat them like the password; delete when distributed through a safer channel. |
| iOS credentials | App Group keychain (`group.io.github.aloento.tsubasharp`) for the app and extension | Managed by IosSessionService. The extension cannot be activated on a stock device with the ad-hoc release IPA; see [Client](client.md#ios). |
| Rule data and logs | Local rule bundle, journal, state file, stderr | No password is logged. Logs and journals may contain addresses, paths, and interface state; review before sharing. |

There is no cloud sync, analytics, crash upload, or built-in telemetry. Client profiles and preferences stay in local app data; Android and iOS use app sandboxes. `server.json`, share URIs, and exported QR images remain outside any uninstaller's secret cleanup: deleting a client or app does not revoke a leaked password. Change the server password by regenerating configuration and updating all clients; the old password stops working after the relay restarts with the new config. There is no account system, session revocation list, or key-rotation command.

## Relay, local proxy, and TUN boundaries

- **Local proxy listener.** `socks5` is intentionally unauthenticated: any local process (and anything that can reach its bind address) can use it. Bind it to loopback. It offers SOCKS5 no-auth CONNECT and limited HTTP proxy handling; it has no SOCKS5 UDP ASSOCIATE, BIND, or full HTTP proxy semantics. It is not a browser sandbox or a substitute for per-app firewalls.
- **Relay.** `serve` accepts the shared password over the v2 session and connects streams or UDP datagrams to requested destinations. There is no per-user authorization, rate policy UI, or egress ACL beyond what the OS and network provide. The relay can observe destination addresses and names; the UDP extension binds each flow to a validated target, while TCP streams can open connections to arbitrary targets the relay can reach.
- **TUN capture.** `tun` changes OS routes and DNS and must run elevated. Its rule validator refuses IP, port, process, and regex rules for the TUN path and restricts DIRECT to a platform socket protector; it is not a general policy engine. Fake-IP DNS strips real address records from proxy-tier answers when enabled. `--ipv6` disables fake-IP and installs real IPv6 routes/DNS, which expands what is captured. Review rules and keep the recovery journal. Route changes and restoration have unit/mock coverage only and have not been live-validated end to end; macOS has no TUN host. Android is IPv4 fail-closed and not validated on physical hardware; the iOS extension is not runtime-validated.
- **Desktop capture.** TUN capture runs the bundled CLI as a child process; the password is passed only in the child environment and the temporary profile contains no password. Settings and capture preferences are validated locally, and the GUI does not expose the advanced CLI DNS, adapter, journal, and rules-data options. System proxy capture records the previous OS settings in a ledger before changing them; keep that ledger until restoration succeeds. Elevation prompts use OS mechanisms (Windows UAC `runas`, Linux `pkexec`, macOS `osascript`) and have not been exercised in this repository's local checks. For an elevated desktop child, the invoking user's data directory is forwarded through an internal override; files created there by the elevated process may be owned by root or the administrator.
- **gVisor helper.** The default TUN TCP terminator is a bundled Go process. It listens only on a loopback bridge and exchanges framed raw IP packets and flow target requests over standard streams. It inherits the privileges of the TUN host and must remain next to the executable or at an explicit trusted `--gvisor-helper` path. A missing helper is a hard startup error; no fallback runs silently.
- **Mobile.** Android's VpnService engine is IPv4 fail-closed and not validated on physical hardware. The iOS extension exists and shares the data-plane design, but the distributed IPA is ad-hoc signed and cannot activate Network Extensions on a stock device. Using the tunnel requires re-signing both the app and `PlugIns/*.appex` with a paid Apple Developer team, App IDs with Network Extensions and App Groups, and matching profiles/entitlements. Free Apple teams cannot use Network Extensions. The extension has not been runtime-validated on a device or via a full Xcode publish.

## Release, update, and data integrity

- **Artifact checksums.** Releases publish `SHA256SUMS`, `RELEASE-NOTES.md`, `SIGNING.txt`, `README.txt`, release metadata, and an ECDSA P-256 signed Linux rollout manifest. Verify checksums before installing. Package signing is not universal: Windows builds may be unsigned and macOS artifacts may be ad-hoc signed, so SmartScreen or Gatekeeper warnings are possible.
- **Release signing key.** The default release signing key is an ephemeral demo key unless the operator configures `RELEASE_SIGNING_KEY_PEM` and `RELEASE_SIGNING_KEY_ID`. `SIGNING.txt` and signing evidence record what was used. A demo-signed manifest is integrity evidence for that build only; it is not proof of a stable publisher identity. For production, configure and distribute a trusted public key out of band.
- **Update feed.** `update check` and `update download` verify an ECDSA P-256 signature over canonical feed fields before trusting version or asset data. The embedded default trust store contains only the demo key `tsubasa-demo-2026`. The CLI requires an explicit feed; a feed signed with an ephemeral or operator key must be verified with an explicitly trusted public-key file and matching key id (`--public-key`/`--key-id` or `TSUBASA_UPDATE_PUBLIC_KEY`/`TSUBASA_UPDATE_KEY_ID`). Desktop Settings defaults to the latest official signed feed and built-in demo trust store only; it has no custom trust-key input, and a feed not verifiable by that built-in key is rejected. Both paths require HTTPS, reject HTTPS-to-HTTP redirects, enforce size limits, verify SHA-256, and stage files without unpacking, executing, or installing them. There is no automatic startup check or installer handoff.
- **Integrity of app data.** Profiles, capture preferences, and exports use JSON validation and atomic writes where applicable. The share-export checksum is unkeyed and only detects accidental modification. Do not accept a profile, rule bundle, or release from an untrusted source merely because it parses.

## Logging, telemetry, and data retention

Human logs and errors go to stderr; machine-readable output goes to stdout for `--json` and control-event commands. Logs may contain addresses, target hostnames, interface names, state paths, and error details. The server state file contains pid, start time, listen address, and heartbeat; profiles contain server addresses and tuning; journals contain route/DNS recovery data; the system-proxy ledger contains prior OS proxy settings. These persist until removed. Review them before posting logs. There is no built-in log upload or retention policy; that is up to the platform and operator.

## Hardening checklist

1. Use a long, unique relay password and restrict `server.json`, setup outputs, share URIs, QR images, and client exports. Prefer the environment variable over `--password`.
2. Keep the local proxy bound to loopback. Use a firewall on the relay and expose only the required TCP/UDP port; with fake-TCP, review the RST-suppression rule and raw-socket privileges.
3. Keep OS and runtime dependencies patched. Run TUN only with the privileges it needs and use the bundled gVisor helper unless you deliberately choose `--netstack managed`. On Windows, install a trusted Wintun driver and place the DLL where the loader finds it or pass an explicit path.
4. Validate release checksums and configure a trusted release signing key for production. Verify update feeds with a public key obtained out of band. Never distribute the demo trust anchor as a production identity.
5. Protect the TUN journal and system-proxy ledger; recover network state before deleting them. Review TUN rules and the fake-IP/IPv6 choice for your threat model; avoid installing untrusted rule bundles.
6. Remember what the relay can see, and prefer end-to-end TLS for sensitive applications. Do not rely on this project for anonymity, censorship immunity, or hiding traffic volume.

## Reporting

Report security bugs through the repository's private security advisory channel at [github.com/Aloento/Tsubasa-Sharp](https://github.com/Aloento/Tsubasa-Sharp/security/advisories/new), not a public issue. Include the affected release, platform, reproduction steps, and impact. Do not include live passwords, share URIs, private keys, or production logs. Reports about upstream tsubasa or yamabiko belong with those projects.
