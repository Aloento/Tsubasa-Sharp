# Security & Privacy

**English** | [简体中文](../zh-CN/security.md) · [Project README](../../README.md)

Tsubasa-Sharp protects the hop between a client and its relay with an authenticated session based on a shared password. It does not make you anonymous and does not replace end-to-end application encryption. This page describes who can see what, where secrets are stored, and which privileged components expand the trust boundary.

## Trust model

- **The relay is a trusted exit.** It authenticates you with a shared secret, resolves target hostnames for relay streams, opens outbound connections and forwards returned traffic. It can see destination addresses and ports, DNS names, timing, traffic volume, and application plaintext when the destination protocol is not encrypted or is intercepted by the destination. TLS to a destination remains end-to-end if the destination supplies valid TLS and nobody intercepts it; Tsubasa-Sharp has no TLS interception feature.
- **The server operator and host are trusted.** The password is in plaintext `server.json`, derived keys and session traffic are in process memory, and the host OS or compromised server can observe the relay's traffic and configuration. Run the server on a host you control and restrict configuration access.
- **The network sees carrier metadata.** A network observer can identify UDP or fake-TCP use, packet sizes, timing, volume and peer endpoints. Fake-TCP and Look change outer patterns but are not proofs against a determined middlebox. Tsubasa-Sharp has no traffic padding guarantee, censorship-resistance guarantee, traffic-analysis resistance, or cover traffic. Multipath is a reliability transport, not anonymity.
- **The local client is trusted.** Applications and users on the client host can read local process memory where the OS permits, the profile catalog, capture settings, environment variables and any secret share files you create. TUN capture requires elevated execution and therefore expands this boundary to the privileged child and helper.
- **No account service.** There is no identity provider, multi-tenant account database, telemetry, analytics pipeline or cloud sync. Every user of one relay password is indistinguishable at session authentication. There is no per-user revocation list; change the shared server password and restart to revoke knowledge of the old secret, then redistribute to remaining clients. Uninstalling a client does not revoke the server secret.

## Cryptographic boundary

The base v2 session uses Argon2id to stretch the shared password, authenticated ephemeral X25519 key agreement with a transcript keyed by that secret, HKDF-SHA256 directional keys, and AES-256-GCM records with per-phase replay protection. Eligible sessions negotiate a hybrid X25519 + ML-KEM-768 upgrade through CapPq before application data is allowed. `auto` accepts peers that do not negotiate CapPq; use `--pq require` and a relay with `postQuantum: require` when both sides must demand it. Look mode is inherently hybrid, but has no live upstream interoperability evidence.

Post-quantum key exchange in the session does not make the whole product post-quantum. Authentication still derives from the shared password through Argon2id, not a post-quantum signature scheme. `off` disables the upgrade, and a peer or policy mismatch can leave an `auto` session on the classical base. Do not treat opportunistic hybrid encryption as a guarantee against all future cryptanalysis.

Obfuscation is **PSK-keyed AES-256-CTR** over each wire datagram with a 17-byte outer header. It has no authentication tag, is not TLS or QUIC, and does not hide traffic timing or volume; do not call it authenticated encryption. The v2 records inside remain AES-GCM authenticated, but the obfuscation wrapper itself is malleable. Look adds a hybrid handshake, QUIC-shaped flights and shaping over UDP; it is not a complete TLS/QUIC stack, has no TCP/TLS fallback, and does not make the client indistinguishable under traffic analysis. Fake-TCP is a user-space TCP-looking carrier, not a general carrier replacement or censorship bypass guarantee.

## Secrets and storage

| Item | Protection |
| --- | --- |
| Server password in `server.json` | Plaintext; restrict file ownership/mode (setup writes owner-only where supported), backups, and access to the server host. It is not encrypted at rest. |
| Client profile | Stores an environment-variable **name**, never the plaintext password. It may contain target endpoint, tuning and optional Look name. |
| Desktop capture settings / tunnel journal | No password, relay keys, rule text or packets. The journal holds OS restore state and is writable only by the privileged user; protect it as local state. |
| Share URI, QR, setup output | Full credential: contains the password. Printed terminal output, `--uri-file`, `--qr-png`, `profile export --share-uri`, `share qr` and GUI secret sharing are intentionally sensitive. Do not paste them into logs, issue trackers or screenshots. |
| Secret-free share export / profile JSON | Omits the password and password digest; unkeyed integrity SHA-256 detects accidents only and is not a signature, MAC or encrypted backup. Do not treat it as a credential backup. |
| Tunnel credentials in memory | The client process, helper handshake and elevated child hold or receive secrets as needed. Memory protection depends on the OS; there is no hardware-backed vault or locked-memory guarantee. |
| Mobile credentials | Managed inside the app's sandbox and platform storage; profile import/share handling follows the app's own data lifecycle. The distributed IPA's Network Extension cannot activate on a stock device without proper paid-team signing. Confirm device backups and shared storage protect any app data. |
| System proxy ledger | Contains original/current OS proxy settings, not a password. Restoring uses the ledger; a corrupt or foreign ledger is preserved and fails rather than being overwritten. |
| Release staging | Stores verified archives and non-secret transaction state. Update downloads are not executed or installed by the staging code. |

`setup server --json` and other JSON automation output intentionally omit secrets. Text output and files may contain them when requested. No command prints a password in its error message; avoid placing a literal password on a command line because process listings can expose arguments. Use environment variables or an interactive environment where available.

## Privileged components and local attack surface

### TUN host and gVisor helper

Normal desktop TUN creates routes and a virtual interface, changes resolver settings, and holds an elevated child. The GUI keeps the invoking user's data directory by passing an internal environment override (`TSUBASA_ELEVATION_DATA_DIR`) to the elevated child; treat that variable and the elevation handshake path as trusted local inputs. The helper runs as a child of the privileged host and is located via explicit flag, environment, beside the executable, native runtime directory, or `PATH`. A missing or tampered helper can break TUN or change data handling; install releases from a trusted source and keep the binary directory writable only by administrators. There is no implicit fallback to another stack that would hide a missing helper.

The gVisor helper itself never opens a TUN device. The host passes framed raw IP packets on standard input/output; the helper opens a loopback TCP bridge and sends a per-session token and flow tuple, waiting for the host's acceptance. Packets and tokens are not logged; connection diagnostics may be logged. The helper's loopback bridge is local, but any local process able to observe or hijack that loopback control path is within the local trust boundary. The managed stack is an explicit, in-process alternative and avoids the helper process entirely. Layer 3 VPN always uses the managed stack.

`tun` installs routes and DNS, records them in its journal, and refuses conflicting/protected states. Do not run concurrent capture engines on one host. A stale journal must be recovered rather than deleted blindly. The tunnel is not a kill switch: if the session fails, OS behavior depends on route restoration and is not a guarantee that all packets are blocked. Traffic capture policy is limited to documented rules and DNS behavior; applications can bypass a system proxy that they ignore.

### Fake-TCP and packet redirection

On Linux fake-TCP uses raw sockets and adds a kernel firewall rule to suppress RST packets for its selected port, temporarily relaxing default TCP behavior for that port scope. It needs `CAP_NET_RAW` and `CAP_NET_ADMIN` (root in the packaged service), plus iptables or nftables and netlink. On Windows x64 it uses WinDivert as Administrator to divert, inject and suppress packets; the driver is a kernel component and the supplied binaries are signed upstream. These are high-privilege surfaces; only load official driver files and restrict unprivileged writes to the executable's directory. The Linux service unit bounds capabilities to the smallest set needed for ports, raw sockets and RST suppression, with filesystem protection. Fake-TCP is unavailable on Windows arm64 and macOS rather than emulated insecurely.

### Layer 3 userspace gateway

The Layer 3 gateway is opt-in in `server.json` and runs as part of the trusted relay process. It enforces configured client and destination allowlists, unique client ownership, local-address ownership, TTL decrement and gateway-owned ICMP echo. It forwards only TCP, UDP and allowed ICMP echo; fragments and unsupported protocols are dropped. It does not configure kernel forwarding or firewall policy. A misconfigured allowlist still exposes destination networks through the relay: treat the gateway configuration as a firewall-equivalent policy and review it before enabling. TSLV/1 is Tsubasa-Sharp-specific and has no upstream interoperability claim. This path lacks live administrative/runtime end-to-end validation in the repository.

### System proxy, elevation and update trust

The system-proxy manager can change OS proxy settings. It writes a ledger before mutation and restores only when current settings still match what it applied; it will skip restoring settings that another program changed. Review the ledger result and restore manually if needed. `socks5 --system-proxy` can run unprivileged but changes per-user OS settings, so run it as the user who owns the desired proxy configuration. The local SOCKS5/HTTP listener has no authentication; keep it bound to loopback and protect against other local users.

Desktop TUN elevation uses UAC (`runas`), `pkexec` or `osascript`; the CLI itself does not elevate. The original app waits for the child's readiness marker and keeps the user data directory override. Elevated processes can create files as Administrator/root; keep the data directory owned and writable by the intended account and avoid untrusted reparse points or paths. The elevation channel has injected-runner tests, not live prompt coverage for every OS. WebView/browser features are not used for elevation decisions.

Update checks verify signed feed metadata using embedded demo key `tsubasa-demo-2026` in the desktop app, or the embedded demo key unless both explicit public-key file and key ID are configured in the CLI. A release bundle assembled without configured signing secrets is signed with an ephemeral demo key; that can show internal consistency but not publisher identity. Neither desktop nor CLI staging installs or executes a download. Only trust an update feed/key you obtained through a channel you trust. Release operations that consume operator-supplied ECDSA P-256 keys still require protecting that public-key file and manifests; a public key verifies but does not protect against a stolen release signing private key. Release binaries are not Authenticode-signed on Windows; macOS bundles are ad-hoc signed and not notarized; SmartScreen/Gatekeeper warnings may appear.

## Logging, diagnostics and reporting

Diagnostics may include endpoint addresses, destination names, carrier state, errors, timing and counters. Passwords and share URIs are not intentionally logged, but user-created files, terminal output and shell history can contain them. Redact share credentials and private topology before sharing logs or `doctor` output. `doctor` does not contact the remote server or read password variables. `status` reports local heartbeat/process evidence and does not scan the network. Secret JSON modes suppress share URIs and passwords by contract.

Reporting a vulnerability: use the repository's [GitHub security advisory form](https://github.com/Aloento/Tsubasa-Sharp/security/advisories/new). Do not include live server passwords, private keys, share URIs, production endpoints or personal data in a report. If a relay password may have leaked, rotate it in `server.json`, restart the relay, and distribute a new share out of band.

See [Protocol](protocol.md) for exact negotiation and interoperability limits and [Operations](operations.md) for recovery and credential rotation checks.