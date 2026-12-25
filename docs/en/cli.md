# CLI Reference

**English** | [简体中文](../zh-CN/cli.md) · [Project README](../../README.md)

The CLI is shipped as a NativeAOT executable named `tsubasa-sharp` (or `tsubasa-sharp.exe` on Windows). From a source checkout use `dotnet run --project src/TsubasaSharp.Cli -c Release -- <arguments>`. Run `tsubasa-sharp <command> --help` for the full option text for that command.

## Conventions

- Options accept `--name value`; negotiated options such as `--fec`, `--reorder`, and `--obfs` can be used without an argument.
- `--password` falls back to `TSUBASA_PASSWORD`. Avoid passwords in shell history or process listings; use the environment variable for automation.
- Ready/status/error logs go to standard error. Machine-readable JSON goes to standard output. `socks5 --control` emits newline-delimited JSON events on standard output.
- Usage errors exit **2**; runtime or validation failures exit **1**; success is **0**, except where a command defines a report-style success.
- Never paste a share URI, QR output, server configuration, or password into a public issue. See [Security & Privacy](security.md).

## Command groups

| Group | Commands |
| --- | --- |
| Inspection | `version`, `doctor`, `status` |
| Tunnels | `client`, `server`, `relay`, `socks5`, `tun` |
| Server setup | `setup server`, `serve` |
| Share material | `share inspect`, `share export`, `share qr` |
| Releases | `upgrade`, `rollback`, `rollout status`, `rollout recover`, `rollout bootstrap` |
| Update staging | `update check`, `update download` |

## Inspection

### `version`

`tsubasa-sharp version` prints product and runtime metadata; `version --json` is the machine-readable form, and `--version` is an alias for the JSON form. It does not read a profile or contact a server.

### `doctor`

`tsubasa-sharp doctor [--json] [--check] [--profile PATH] [--listen HOST:PORT] [--transport udp|tcp]` performs offline preflight checks: runtime and platform, executable footprint, and cryptographic self-tests. It never prompts, opens network connections, installs services, or repairs configuration. Output includes `notRun` entries for checks it cannot perform offline, including service state, clock skew, look-site reachability, a live handshake, listener health, TUN, routing/DNS/proxy residue, and installer permissions. Exit 0 only when every executed check passes; 1 when one fails; 2 for usage.

### `status`

`tsubasa-sharp status [--json] [--state-file PATH]` reads the service state file maintained by `serve` (schema `tsubasa-sharp.service-state`, version 1) and prints a report with its evidence source. The state is `running` only while the heartbeat is fresh, `stopped` after a clean stop, and `unknown` when the file is absent, stale, or invalid. It always exits 0 when it produced a report, including `unknown`; use `systemctl` to verify the actual service. Exit 2 is a usage error.

## Tunnel commands

### `client` and `server`: direct single-upstream UDP

```text
tsubasa-sharp client --listen HOST:PORT --server HOST:PORT [--password PW] [tuning options]
tsubasa-sharp server --listen HOST:PORT --upstream HOST:PORT [--password PW] [tuning options]
```

`client` binds a local UDP socket and forwards each local peer's datagrams through a v2 UDP session to the server. `server` forwards decrypted datagrams to one fixed `--upstream HOST:PORT` UDP target and returns replies. They are small data-path tools, not a local proxy or the full relay.

Tuning options:

- `--basic` turns off adaptive loss probing and sends plain DATA/FRAG frames.
- By default, small encrypted probes detect loss; when fewer than 80% of replies return, the sender enables outer FEC with generation 16 and 8 repairs plus HARQ. This is a local heuristic, not a performance guarantee.
- `--fec` or `--fec-repairs N` enables fixed outer FEC; `--fec-gen N` sets sources per generation (1–256, default 16).
- `--harq` requires FEC and adds NACK-driven fresh repairs.
- `--reorder` is opt-in; `--reorder-depth`, `--reorder-hold`, and `--reorder-late` tune receive reordering after FEC recovery.
- `--obfs` wraps wire datagrams in PSK-authenticated AES-256-CTR; `--obfs-prefix none|random|tls` selects the prefix style (default random).
- These commands advertise capabilities `0`. They do not negotiate post-quantum key exchange, streams, or extra carriers.

### `relay` and `socks5`: local mixed proxy

```text
tsubasa-sharp relay --listen HOST:PORT --password PW [--obfs ...]
tsubasa-sharp socks5 --listen HOST:PORT --server HOST:PORT --password PW [--profile PATH] [--control]
```

`relay` is the server endpoint: it terminates an authenticated v2 UDP session and opens TCP connections to requested destinations. It negotiates the stream capability `0x8` (the in-house TSMS/1 multiplexer) and the authenticated UDP datagram extension `0x100`. Target hostnames are resolved on the relay, preferring IPv4 and starting IPv6 attempts with a 250 ms stagger. `relay` does not apply outer FEC, HARQ, or reorder, and it is not wire-compatible with upstream streams.

`socks5` is the local mixed listener for clients. One TCP port serves RFC 1928 SOCKS5 no-auth CONNECT and a limited HTTP proxy: CONNECT plus a single absolute-form plain HTTP/1.x request. There is no listener authentication, HTTP keep-alive, WebSocket upgrade support, SOCKS5 BIND, or local SOCKS5 UDP ASSOCIATE. Bind it to loopback. Proxied UDP is carried only between a TUN data plane and the relay through the authenticated extension, not through local SOCKS5. `--profile` loads a v1 client profile and implies server, obfuscation, and password variable settings; FEC/HARQ/reorder fields are intentionally ignored on this stream path with a warning. Targets are resolved by the relay, not the local client. The reserved probe stream checks relay liveness. `--control` emits NDJSON ready, stats, health, and stopped events on stdout.

### `tun`: IPv4 TUN data path

```text
tsubasa-sharp tun --profile PATH [--password PW] [--rules PATH] [--rule-manifest PATH] [--dns IP[,IP]]
  [--relay-ip IP] [--interface NAME] [--mtu N] [--journal PATH] [--run-seconds N] [--system-dns]
  [--linux-dns-backend resolvectl|resolvconf] [--wintun-dll PATH] [--create-adapter]
  [--dns-protocol udp|tcp|doh|dot] [--doh-url URL] [--dot-host HOST] [--dot-port PORT]
  [--dns-bootstrap IP[,IP]] [--dns-server-name HOST]
```

`tun` is a foreground, privileged client. It creates an IPv4 interface (default `tsubasa0`, MTU 1400), installs routes covering `0.0.0.0/1` and `128.0.0.0/1` plus the tunnel subnet, redirects DNS, and forwards TCP and UDP through the relay. It uses fake-IP DNS, policy routing, a trusted local rule-data bundle when `--rule-manifest` is supplied, and a recovery journal. It restores routes and DNS on clean exit. Requires root/CAP_NET_ADMIN on Linux; Windows requires Wintun plus its driver (`wintun.dll`) and an existing adapter unless `--create-adapter` is given. Linux direct sockets need CAP_NET_RAW to bind to the physical interface. macOS TUN is not implemented.

- **Rules:** `--rules` accepts a constraining subset: a manual `GROUP` with the relay selected, `DOMAIN`/`DOMAIN-SUFFIX`/`DOMAIN-KEYWORD` entries routed to `PROXY` or `REJECT`, `GEOSITE` sites restricted to those three domain types, domain-only `RULE-SET` data, and a final `MATCH` to `PROXY`, `REJECT`, or `DIRECT`. `--rule-manifest` verifies a local signed-by-hash bundle manifest and adds its datasets; no data is downloaded. IP, port, process, protocol, and IPv6 conditions are rejected rather than ignored. `MATCH,DIRECT` is accepted only when a platform socket protector is available; other DIRECT entries are refused.
- **DNS:** `--dns` supplies plain UDP/TCP resolvers. `--dns-protocol doh` requires an HTTPS `--doh-url`; `--dns-protocol dot` requires `--dot-host` (default port 853). Certificates and hostnames are validated, plaintext fallback is not allowed, and `--dns-bootstrap` pins IPv4 resolver addresses. `--dns` cannot be combined with DoH/DoT. DNS server hostnames must resolve to IPv4 before routes change; pin addresses to avoid a bootstrap loop.
- **Transport:** TCP streams and proxied UDP use the relay session. Relay UDP is best effort: no retransmission or ordering, bounded queues with drop accounting, and no automatic relay reconnect. Direct sockets are permitted only for `MATCH,DIRECT` with a platform protector. IPv6, ICMP, per-process routing, and non-domain rules are not supported.
- **Limits:** the desktop GUI does not call `tun`. A full packet-capture leak test, crash-recovery soak, macOS/Android TUN validation, and performance validation are not complete. Run `tun` only in a controlled environment and have an out-of-band way to restore networking.

Errors include `E_TUN_RULES_UNREADABLE`, `E_TUN_RULE_DATA_INVALID`, `E_TUN_RULES_INVALID`, `E_TUN_RULES_UNSUPPORTED`, `E_TUN_RELAY_ADDRESS`, `E_TUN_OPTIONS_INVALID`, `E_TUN_RUN_FAILED`, `E_TUN_STOP_FAILED`, and `E_TUN_RESTORE_PENDING`. Exit 0 is a clean stop, 1 failure, 2 usage.

## Server setup and share tools

### `setup server`

`setup server --port PORT [--host HOST] [--listen HOST:PORT] [--name NAME] [--config PATH] [--uri-file PATH] [--qr-png PATH] [--force] [--json]` writes a strict server config and prints the client share URI and terminal QR. It generates a 32-byte random password (43-character base64url). Defaults: listen `0.0.0.0:PORT`, advertised host is the first usable non-loopback IPv4 (fallback `127.0.0.1`), config mode `relay` with `fecGeneration 16`, `fecRepairs 0`, `harq false`, `reorder false`, `obfsPrefix off`. Linux config defaults to `/etc/tsubasa-sharp/server.json`; Windows and macOS use a per-user location. `--force` overwrites an existing config. JSON output is secret-free. It does not install or start a service, probe the address, or edit firewall rules.

### `serve`

`serve --config PATH [--state-file PATH]` runs the full UDP relay. It refuses profiles with tuning beyond `fecGeneration 16`/`fecRepairs 0`/`harq false`/`reorder false` (`E_SERVE_PROFILE_UNSUPPORTED`), writes a heartbeat state file, and stops cleanly on Ctrl+C. It never logs the password. For installation, bootstrap, and service details see [Server](server.md).

### `share inspect|export|qr`

`share inspect (--uri TEXT | --file PATH)` validates a share URI and reports its fields without the password. `share export` produces the same secret-free description, with an unkeyed integrity checksum. Both set `containsSecret:false` and never encrypt anything. `share qr (--uri TEXT | --file PATH) [--png PATH] [--terminal] [--json] [--force]` renders the full URI, including its plaintext password, as terminal text or a PNG. QR payloads are limited to 2331 bytes; `--json` never includes the secret. Treat any QR image or terminal output as a credential. The URI is capped at 8192 UTF-16 code units; the password is 32–1024 UTF-8 bytes. There is no QR scanning in the product.

## Release and update commands

### `upgrade`, `rollback`, and `rollout`

These target the Linux packaged service layout. `upgrade --manifest PATH --artifact-dir DIR` verifies an ECDSA P-256 `tsubasa.release-manifest` v1 and the archive hash, requires a newer semantic version, journals the operation, swaps the active release, restarts the unit, and health-checks it. `rollback` activates the retained previous release. `rollout bootstrap --version SEMVER --release-dir DIR` seeds the rollout store from an already installed payload, starts the unit and health-checks it. `rollout status` reads the ledger; `rollout recover` retries a journal. Common deployment options override the root, unit, current link, health file/timeout, executable, runtime id, systemctl, public key file, and key id. Exit codes: 0 success or already active; 1 failure, rolled back, rollback failure, or unhealthy result; 2 usage. See [Server](server.md#upgrade-and-rollback-linux-service-layout) for paths and trust anchors.

### `update check|download`

`update check [--feed URL] [--channel NAME] [--asset-kind cli|desktop|installer|apk] [--public-key FILE --key-id ID] [--json]` and `update download` verify an ECDSA P-256 signed `tsubasa.update-feed` v1 document before trusting any version or asset field. The feed URL comes from `--feed` or `TSUBASA_UPDATE_FEED`; no URL is built in and nothing is contacted at startup. `--channel` falls back to `TSUBASA_UPDATE_CHANNEL` (default `stable`). By default verification uses only the embedded demo key (`tsubasa-demo-2026`); no production key is trusted automatically. To verify a release you obtained out of band, pass `--public-key FILE --key-id ID` or set both `TSUBASA_UPDATE_PUBLIC_KEY` (a file path) and `TSUBASA_UPDATE_KEY_ID`. `FILE` must be at most 16 KiB and contain exactly one ECDSA P-256 SubjectPublicKeyInfo public-key PEM; private keys, malformed or oversized files are rejected without printing file contents. The options override the environment, and supplying only one value is a usage error (exit 2). Downloads require HTTPS, follow policy-checked redirects (an HTTPS redirect may cross origins; a downgrade to HTTP is rejected), check size and SHA-256 while streaming, and write only to a private staging directory (default under local application data in `TsubasaSharp/updates`; override with `--updates-dir`). They never execute or install the asset. Exit 0 means up to date, available, no release for the platform, or staged; 1 is an error or cancellation; 2 is usage. There is no automatic installer handoff and no update UI. To install, use a new release from GitHub Releases.

## Examples

```sh
# Inspect local runtime and state
tsubasa-sharp version --json
tsubasa-sharp doctor --json

# Foreground relay server from an existing config
tsubasa-sharp serve --config /etc/tsubasa-sharp/server.json

# Local mixed proxy with a profile and control events
TSUBASA_PASSWORD='...' tsubasa-sharp socks5 --profile my.profile.json --listen 127.0.0.1:1080 --control

# View share fields without printing the secret
tsubasa-sharp share inspect --uri 'tsubasa-sharp://v1/share?...' --json

# Verify a feed and stage a client build (never installs)
tsubasa-sharp update download --feed https://example.invalid/update-feed.json --asset-kind cli --json
# Verify with a public key you obtained out of band (no default feed URL)
tsubasa-sharp update check --feed https://example.invalid/update-feed.json \
  --public-key release-signing-public.pem --key-id stable-2026 --json
```
