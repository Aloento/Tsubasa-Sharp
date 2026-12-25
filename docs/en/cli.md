# CLI command reference

> Last updated: 2026-12-25 · Status: development preview at product baseline `fac46c2` (current HEAD `2e0d50a` adds CI static-check steps only); `setup server`/`serve`/`share` are committed but not a released installer or service manager

[简体中文](../zh-CN/cli.md) · **English**

## Invocation

The build artifact is `TsubasaSharp.Cli.(dll|exe)`. The Linux packaging slice can install it as `tsubasa-sharp`, but a source checkout has no installed PATH entry. From the repository root:

```bash
dotnet run --project src/TsubasaSharp.Cli -c Release -- --help
dotnet src/TsubasaSharp.Cli/bin/Release/net11.0/TsubasaSharp.Cli.dll --help
```

`tsubasa-sharp` below stands for that same CLI. Help lists: `client`, `server`, `relay`, `socks5`, `version` (and `--version`), `doctor`, `status`, `setup server`, `serve`, `share inspect`, `share export`, and `share qr`. There is no `upgrade`, `rollback`, `bench`, top-level `setup` installation flow, or `tun` command.

## Common behavior

- Help exits **0**; missing arguments, unknown commands, and usage errors exit **2**; runtime/config failures exit **1**. `setup server`/`serve`/`share` follow 0 success, 1 operational or validation failure, 2 usage. `doctor` exits 0 only if all executed checks pass, 1 if any executed check fails. `status` exits 0 for any produced report, including `unknown`, and 2 for usage.
- `--password PW` or `TSUBASA_PASSWORD` supplies a runtime password. With `socks5 --profile`, the profile's named environment variable is the default and an explicit `--password` wins. Prefer environment variables so real passwords do not remain in shell history or process lists.
- Runtime commands accept `--obfs` (AES-256-CTR outer layer with 17-byte header, not full TLS) and `--obfs-prefix none|random|tls`. `--obfs-prefix` requires `--obfs` unless `socks5 --profile` enables it.
- Capabilities stay on v2 UDP: `client`/`server` advertise `0`, `relay`/`socks5` use `0x8`. No PQ or accepted product carrier switching exists.
- Runtime readiness/logs go to **stderr**; `socks5 --control` NDJSON is the stdout exception. `setup`/`share` secrets go to stdout only as documented below; `--json` intentionally omits them.
- Example values `198.51.100.x`, `example.com`, and `doc-test-password` are reserved/test values, not deployable endpoints or passwords.

## Commands

### client

```text
client --listen HOST:PORT --server HOST:PORT [--password PW] [--fec[=N] | --fec-repairs N] [--fec-gen N] [--harq] [--reorder[=DEPTH|Nms]] [--basic] [--obfs ...]
```

Binds a local UDP app socket and forwards each app peer's datagrams through a v2 UDP session to `--server`; replies return to the originating app address. It is a UDP datagram forwarder, not a SOCKS/HTTP proxy.

### server

```text
server --listen HOST:PORT --upstream HOST:PORT [--password PW] [--fec[=N] | --fec-repairs N] [--fec-gen N] [--harq] [--reorder[=DEPTH|Nms]] [--basic] [--obfs ...]
```

Receives v2 handshakes and data sessions on UDP `--listen`. Each session gets a UDP socket to the single `--upstream` target. This is not a general TCP proxy, service installer, or TUN.

### relay

```text
relay --listen HOST:PORT --password PW [--obfs [--obfs-prefix STYLE]]
```

Binds UDP `--listen`, terminates v2 sessions with `capabilities=0x8`, decodes in-house provisional TSMS/1 STREAM frames, and opens a TCP connection to each requested target. Domains are resolved on the relay. There is no outer FEC, reorder, or PQ here.

### socks5 (SOCKS5 + HTTP mixed listener)

```text
socks5 --listen HOST:PORT --server HOST:PORT --password PW [--obfs [--obfs-prefix STYLE]] [--control]
socks5 --profile PATH [--listen HOST:PORT] [--server HOST:PORT] [--password PW] [--obfs [--obfs-prefix STYLE]] [--control]
```

Binds one **no-auth mixed TCP port** accepting both SOCKS5 CONNECT and HTTP proxy clients. `--profile` defaults the listener to `127.0.0.1:1080`; `--listen` may use port `0`. A first byte `0x05` selects SOCKS5; otherwise the stream is parsed as an ASCII HTTP method token.

- **SOCKS5:** CONNECT only for IPv4, IPv6, or domain targets; BIND and UDP ASSOCIATE are refused.
- **HTTP:** `CONNECT host:port` tunnels (it answers `200 Connection Established`), and absolute-form plain HTTP/1.x requests (`GET`, `HEAD`, `POST`, `PUT`, `DELETE`, `OPTIONS`, `PATCH`). It rewrites to origin-form, sets `Host` from the target authority, removes hop-by-hop proxy headers, adds `Connection: close`, forwards the body, and relays the response.
- **HTTP limits:** one request per plain HTTP connection; no persistent keep-alive, response reframing, or protocol upgrades. TLS must use `CONNECT`. Request heads cap at 32 KiB; malformed/oversized heads get 400, unsupported methods 405, head timeout 408, connector failures 502/504.
- **Shared state and auth:** both protocols share one relay UDP session, connector, and counters. The relay resolves target names. Any local process that can reach the port can use it; bind loopback only. It is not a system-wide secure proxy; no real-browser/OS E2E acceptance exists.
- `--profile` loads a strict v1 client profile; explicit options override defaults. Profile FEC/HARQ/reorder fields are ignored in stream mode with a stderr warning.

### version

```text
version [--json]
--version [--json]
```

Reads the CLI assembly and prints version, build commit, runtime form, runtime version, and RID; no network access. `--json` uses schema `tsubasa-sharp.version`, `v=1`, fields `version`, `buildCommit`, `runtime` (`CoreCLR` or `NativeAOT`), `runtimeVersion`, `runtimeIdentifier`. Metadata may be `unknown`; this is not an update check. Exit 0 success, 2 usage.

### doctor (offline preflight)

```text
doctor [--json] [--check] [--profile PATH] [--listen HOST:PORT] [--transport udp|tcp]
```

Offline preflight only. Default checks: runtime/platform (.NET 11+, Windows/Linux/macOS, x64/arm64), executable readability, and embedded crypto self-tests (Argon2id RFC 9106 vector, X25519 agreement, AES-256-GCM seal/open). Optional `--profile PATH` validates a v1 client profile without reading/printing the named password environment variable. Optional `--listen HOST:PORT` validates a numeric IP, `*`, or `localhost` (no DNS) and tries a bind with `--transport` (default `udp`); success proves availability only at check time. `--check` is report-only automation: it sets `check=true` and never prompts or repairs.

JSON schema `tsubasa-sharp.doctor`, `v=1`: `mode=preflight`, `ok`, `complete=false`, `check`, `checkedAt`, `summary`, `checks[]`, `notRun[]`. `notRun` items include runtime-only `service`, `clock-skew`, `look-site`, `local-handshake`, `listener-health` and unavailable `tun`, `route-dns-proxy-residue`, `install-permissions`. `ok: true` means only that executed checks did not fail; it does not verify systemd, network, look-site, TUN, or install. Exit 0 all executed checks pass, 1 any executed fails, 2 usage; unrequested `--profile`/`--listen` checks are `skipped` (`E_DOCTOR_NOT_REQUESTED`).

### status (read-only state file)

```text
status [--json] [--state-file PATH]
```

Reports `stopped`, `running`, or `unknown` from a service-written state file. It never asks systemd or another service manager and never probes a port. A foreground `serve` is the committed writer: running is written only after bind, refreshed every 5 seconds, and replaced by stopped on clean shutdown. If no writer exists the missing default file yields `stopped`, `reason=state_file_missing`, `health=unknown`; that is no known running service, not proof about other processes.

Default state file: Windows `CommonApplicationData/TsubasaSharp/status.json` (normally `C:\ProgramData\TsubasaSharp\status.json`); macOS `/Library/Application Support/TsubasaSharp/status.json`; Linux `/run/tsubasa-sharp/status.json`. `--state-file PATH` overrides it.

The state file is strict JSON: schema `tsubasa-sharp.service-state`, version `1`, required `state` (`running`/`stopped`/`unknown`) and UTC ISO-8601 `updatedAt`; optional `pid`, `processStartTimeUtc`, `listen`, `health`. Unknown, duplicate, or missing fields are rejected. Older than 30 seconds is stale -> `unknown` with `stale: true`; timestamps more than 5 seconds in the future, unreadable files, or invalid content also become `unknown`. `running` requires a live `pid` with matching start time within 2 seconds; reported `health` is copied only after confirming running (currently `serve` writes `health=unknown`), and `listen` is informational, never probed.

`--json` uses schema `tsubasa-sharp.status`, `v=1`, fields `state`, `health`, `healthSource` (`state-file` or `none`), `stale`, `reason`, `detail`, `checkedAt`, `stateFile`, `evidence[]`. Listener evidence is always `not-checked`; service-manager evidence is always `unsupported`. Any report exits 0; usage exits 2. This is not end-to-end health.

### setup server

```text
setup server --port PORT [--host HOST] [--listen HOST:PORT] [--name NAME]
             [--config PATH] [--uri-file PATH] [--qr-png PATH] [--force] [--json]
```

Generates a 32-byte random share password and a strict v1 server config (`tsubasa-sharp.server.config`, mode `relay`). Defaults: `--listen 0.0.0.0:PORT`; `--host` is the first usable advertised IPv4 address from an up, non-loopback, non-tunnel interface (excluding loopback and `169.254.0.0/16`), falling back to `127.0.0.1` with a local-only warning. Explicit `--host`/`--listen` are preserved. Other defaults: `--name basic-v1`, FEC generation 16/repairs 0, HARQ/reorder off, `obfsPrefix=off`; `--config` defaults to Linux `/etc/tsubasa-sharp/server.json` or a per-user directory on Windows/macOS. `--listen` accepts IP literal, `*`, or `localhost` plus port. Config fields are schema, version, mode, listen, advertise, name, password, fecGeneration, fecRepairs, harq, reorder, obfsPrefix.

Existing config/URI/QR files are refused unless `--force`; config, URI, and PNG must be different paths. Files are written atomically with owner-only permissions (0600 on Unix; Windows attempts a best-effort current-user-only ACL). A share URI over QR's 2331 UTF-8 byte maximum fails with `E_SETUP_QR_TOO_LARGE` before any files are written. No firewall rules are changed.

**Output contract:** text mode prints a warning, the secret share URI, and a terminal QR containing the same password. `--uri-file PATH` writes the URI to an owner-only file and suppresses both URI and terminal QR from text output. `--qr-png PATH` writes an owner-only secret PNG and suppresses terminal QR; text still prints the URI unless `--uri-file` is also given. Treat URI/QR files as secrets.

**JSON contract:** success/error JSON NEVER contains the share URI, password, QR payload, or terminal QR. On success: schema `tsubasa-sharp.setup.server`, `v=1`, `shareUri=null`, `containsSecret=false`, `terminalQr=false`, `configContainsSecret=true`, `qrPngContainsSecret` true only when requested, plus `ok`, `started=false`, `serviceManaged=false`, `lookSiteChecked=false`, `configPath`, `uriFile`, `name`, `advertise`, `listen`, tuning fields, `qrPng`, `warning`, `nextSteps`. Errors use schema `tsubasa-sharp.setup.server.error`, `v=1`, `ok=false`, `started=false`, `code`, `message` (secret-free). Automation must use `--uri-file` to obtain the secret.

`setup server` creates files only: it never installs or starts a service, changes firewall rules, or probes look-site connectivity. Exit 0 created, 1 operational/config failure, 2 usage.

### serve

```text
serve --config PATH [--state-file PATH]
```

Loads the strict v1 server config, derives the PSK with Argon2id, configures optional OBFS, and runs the real UDP relay until Ctrl+C. It needs no GUI or administrator privileges. Running state is written only after the listener binds and is refreshed every 5 seconds; state schema is `tsubasa-sharp.service-state` v1, with `pid`, `processStartTimeUtc`, `listen`, `health=unknown`. A state-file write failure stops the relay and reports an error rather than claiming running. Ctrl+C replaces running with stopped; exit 0 normal shutdown, 1 config/listen/state/runtime failure, 2 usage. It does not install/start a system service, probe look-site, or manage TUN, and logs no password or share URI.

### share inspect / export

```text
share inspect (--uri TEXT | --file PATH) [--json]
share export  (--uri TEXT | --file PATH) [--json]   (same secret-free output)
```

Validates one share URI (inline text or UTF-8 file) and prints a secret-free profile description. Text output redacts the password. `--json` uses schema `tsubasa-sharp.share.export`, schemaVersion 1, `containsSecret=false`, `encrypted=false`, `warning`, `profile`, `integritySha256`. Neither stdout nor stderr contains the password/URI. Validation errors exit 1: non-JSON prints `tsubasa-sharp: CODE: message` to stderr; `--json` emits schema `tsubasa-sharp.share.error`, `v=1`, `ok=false`, `code`, `importError`, `uriError`, `message` to stdout. Codes start with `E_SHARE_URI_` or `E_SHARE_IMPORT_`. Usage errors exit 2. These commands do not generate QR codes, save profiles, mutate the environment, or access the network.

### share qr (explicit secret output)

```text
share qr (--uri TEXT | --file PATH) [--png PATH] [--terminal] [--json] [--force]
```

Validates the same inputs and renders the FULL share URI as a QR code. Text mode prints a warning and, by default, a terminal QR containing the password; `--png PATH` writes an owner-only atomic PNG instead of the terminal QR, and `--terminal` prints both. Existing PNG is refused unless `--force`; `--png` must differ from `--file`. Failures such as `E_SHARE_QR_TOO_LARGE` (max 2331 UTF-8 bytes), `E_SHARE_QR_PNG_EXISTS`, and `E_SHARE_QR_PNG_WRITE_FAILED` do not echo the secret.

`--json` never prints the terminal QR, share URI, password, or payload bytes; if combined with `--terminal`, JSON takes precedence. Success schema `tsubasa-sharp.share.qr`, `v=1`, `ok=true`, `containsSecret=true` (the operation handles a secret), `jsonContainsSecret=false`, `terminalQr=false`, `pngWritten`, `pngPath`, `pngContainsSecret`, `warning`. Errors use the `share.error` schema. This is deliberate secret output: do not screenshot, paste, or log it.

## Options

| Option | Commands | Notes |
|---|---|---|
| `--listen HOST:PORT` | client/server/relay/socks5/doctor | Runtime listener; only socks5 allows port 0; `*` means `0.0.0.0`; IPv6 as `[::1]:port`; doctor is a bind preflight only (ports 1..65535) |
| `--server HOST:PORT` / `--upstream HOST:PORT` | client/socks5 / server | Server or relay UDP endpoint; server's one UDP upstream target |
| `--password PW` | runtime commands | Explicit password; otherwise env; with `--profile`, the named variable |
| `--profile PATH` | socks5/doctor | socks5 loads v1 profile; doctor validates without reading password env |
| `--control` | socks5 | NDJSON ready/stats/stopped on stdout; logs on stderr |
| `--json` | version/doctor/status/setup server/share inspect/export/qr | One UTF-8 JSON object; never carries setup/share secret material except reporting booleans |
| `--check` / `--transport udp|tcp` | doctor | Report-only automation; transport for optional bind preflight |
| `--state-file PATH` | status/serve | status reads it; serve writes/heartbeats it |
| `--port PORT` / `--host HOST` / `--name NAME` | setup server | Listen port; advertised host; server config name (default `basic-v1`) |
| `--config PATH` | setup server/serve | Output config path for setup; input strict v1 config for serve |
| `--uri-file PATH` / `--qr-png PATH` / `--force` | setup server | Owner-only secret URI/PNG files; suppress text secret output as described; overwrite existing files |
| `--png PATH` / `--terminal` / `--force` | share qr | Owner-only PNG; also print terminal QR; overwrite existing PNG |
| `--basic` | client/server | Disable adaptive loss probe; fixed DATA/FRAG |
| `--fec[=N]` | client/server | Fixed outer FEC, N repairs/generation default 1, range 1..256 |
| `--fec-repairs N` / `--fec-gen N` | client/server | Repairs 0..256 (0 disables FEC/adaptive probing); sources 1..256 default 16 |
| `--harq` | client/server | NACK-driven repair with FEC; requires repairs > 0 |
| `--reorder[=DEPTH|Nms]` / `--reorder-depth N` / `--reorder-hold MS` / `--reorder-late MS` | client/server | Receive reorder: depth 1..1048576 (power-of-two min 8, default 256), hold 1..60000 ms (default 40), late window 0..600000 ms (default 1000) |
| `--obfs` / `--obfs-prefix STYLE` | runtime commands | PSK outer obfuscation; prefix `none`/`random` default or `tls`; `--obfs-prefix` needs `--obfs` unless profile enables it |
| `-h`, `--help` | all and subcommands | Show help, exit 0 |

Without `--basic` or explicit FEC, `client`/`server` adaptively probe loss: if fewer than 80% of a round's replies return, that sender enables outer FEC (gen=16, repairs=8) + HARQ. Lossless paths stay basic. `--fec` flushes a partial generation every 20 ms; `--harq` retains recent sealed generations and answers authenticated NACKs. Reorder applies to reassembled inner DATA/FRAG sequence numbers. Capabilities remain `0`.

## Control events

With `socks5 --control`, after bind stdout emits one JSON object per line (flushed):

```json
{"v":1,"event":"ready","command":"socks5","listen":"127.0.0.1:1080","server":"198.51.100.20:8443"}
{"v":1,"event":"stats","timestampMs":1740000000000,"activeConnections":0,"totalConnections":0,"bytesUp":0,"bytesDown":0}
{"v":1,"event":"health","peerReachable":true}
{"v":1,"event":"stopped"}
```

- `ready`: actual bound `listen` (important with port 0), resolved relay `server`; ready logs also mark `proxy=socks5+http`.
- `stats`: immediately after ready, then about every 500 ms. `timestampMs` is Unix ms. Fields cover all clients on the shared listener; `activeConnections` counts still-open accepted client connections, `totalConnections` accepted since start. `bytesUp`/`bytesDown` are shared totals: tunnel payload bytes for SOCKS5/HTTP CONNECT; for plain HTTP, rewritten request-head plus forwarded client bytes versus response bytes written. Totals only, no per-connection detail.
- `health`: emitted periodically while running. `peerReachable` says whether the authenticated relay answered a reserved probe stream (a rejection counts as an answer). Local `stats` may keep arriving when the relay is unreachable, so they are not evidence of peer liveness.
- `stopped`: best-effort shutdown after final stats, not a success guarantee. These are the only events; without `--control`, stdout is unused.

## Examples (reserved documentation values only)

Local relay + mixed proxy: set `TSUBASA_PASSWORD=doc-test-password` in both terminals, then:

```bash
dotnet run --project src/TsubasaSharp.Cli -c Release -- relay --listen 127.0.0.1:8443
dotnet run --project src/TsubasaSharp.Cli -c Release -- socks5 --listen 127.0.0.1:1080 --server 127.0.0.1:8443 --control
```

Configure one app's SOCKS5 or HTTP proxy explicitly to `127.0.0.1:1080`; this is a topology example, not an end-to-end test. Bind loopback only; there is no authentication. For setup, serve, and share examples see [Quick start](quick-start.md); file formats and UI behavior are in [Configuration](configuration.md).

## Not available

No `upgrade`, `rollback`, `bench`, top-level install command, `tun`, or `setup` service installation exists. `doctor` is offline preflight; `status` only reads a state file; `version` does not check updates. The Linux `packaging/linux/install.sh` installs a binary/unit statically checked by `scripts/ci/check-package.py`, not executed here; signing and published archives are absent. Share/QR are implemented, but there is no encrypted backup, QR scanner, or automatic import outside the desktop UI. See [Known limitations](limitations-roadmap.md).

---

[简体中文](../zh-CN/cli.md) · [English](cli.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 slice evidence (Chinese)](../dev/evidence/m6-m7-slices-zh.md)
