# CLI command reference

> Last updated: 2026-12-25 · Status: development preview; in this page's committed baseline (`c2801e4` and earlier), `client`/`server`/`relay`/`socks5` and `version`/`doctor`/`status` exist; not installed on PATH; the formal installer `setup`, `upgrade`, and `rollback` are not delivered. A later commit (`fe7104a`) adds `setup server`, `serve`, and `share inspect/export`; it is outside this page's validated baseline — see the snapshot boundary below

[简体中文](../zh-CN/cli.md) · **English**

> **Snapshot boundary:** This page documents the seven-command CLI committed through `c2801e4` and tested in this documentation round. At that snapshot, source for `setup server`, `serve`, and `share inspect/export` was still uncommitted and had not been validated here. The subsequent commit `fe7104a` commits those commands and their tests, but this page does not describe or claim verification for them; read their `--help` and the commit's own tests instead. Likewise, the committed TUN device adapter library (`c2801e4`) has tests only and is not a product TUN or wired into this CLI.

## Invocation

The current build artifact is `TsubasaSharp.Cli.(dll|exe)`. `tsubasa-sharp` in help is the intended command name, but it is not packaged/installed on `PATH` yet. From the repository root:

```bash
dotnet run --project src/TsubasaSharp.Cli -c Release -- --help
# after building:
dotnet src/TsubasaSharp.Cli/bin/Release/net11.0/TsubasaSharp.Cli.dll --help
```

In the syntax below, `tsubasa-sharp` means this same CLI. The committed baseline has seven commands: `client`, `server`, `relay`, `socks5`, plus read-only `version`, `doctor`, and `status`. `--version [--json]` is an alias of `version [--json]`. Subcommand help is available; the delivered surface has **no** `bench`, `setup`, `upgrade`, or `rollback` command (uncommitted working-tree previews may show development entry points, which are not promises).

## Common behavior

- Help exits **0**; no arguments, unknown commands, parse errors, or usage errors exit **2**; a fatal runtime error exits **1**. `doctor` is the exception: 0 when every executed check passes, 1 when any executed check fails, 2 for usage. `status` exits 0 whenever it produces a report, even for `unknown`.
- `--password PW` or environment variable `TSUBASA_PASSWORD` provides the password. With `--profile`, the profile's named environment variable is the default and explicit `--password` wins. Prefer an environment variable so a real password does not remain in shell history or process arguments.
- Runtime commands `client`/`server`/`relay`/`socks5` accept `--obfs` for PSK outer obfuscation on the wire: currently AES-256-CTR with a 17-byte outer header, not full TLS. `--obfs-prefix` selects `none`/`random` (default random 5-byte prefix) or `tls`. Using `--obfs-prefix` without `--obfs` is an error unless `socks5 --profile` enables it from the profile.
- Current protocol slices stay on v2 UDP. `client`/`server` advertise capability bits `0`; `relay`/`socks5` use `0x8`. There is no PQ or accepted product-level carrier switching.
- `version`, `doctor`, and `status` write only text or JSON to **stdout** and start no network service. Runtime commands write readiness and logs to **stderr**; the NDJSON from `socks5 --control` is the exception.
- Do not treat example values `198.51.100.x`, `example.com`, or `doc-test-password` as a deployable endpoint/password.

## Commands

### client

```text
client --listen HOST:PORT --server HOST:PORT [--password PW] [--fec[=N] | --fec-repairs N] [--fec-gen N] [--harq] [--reorder[=DEPTH|Nms]] [--basic] [--obfs ...]
```

Binds a local UDP app socket. Each app peer gets a v2 UDP session to `--server`; handshake retries double from 250 ms to 5 s, and replies go to the originating app address. `--server` is the server's UDP endpoint. This is a UDP datagram forwarding experiment, not a SOCKS/HTTP proxy.

### server

```text
server --listen HOST:PORT --upstream HOST:PORT [--password PW] [--fec[=N] | --fec-repairs N] [--fec-gen N] [--harq] [--reorder[=DEPTH|Nms]] [--basic] [--obfs ...]
```

Receives v2 handshakes and data sessions on UDP `--listen`. Each session gets a UDP socket connected to `--upstream`, and decrypted DATA/FRAG datagrams go to that single target. There is no TCP/HTTP listener, arbitrary-target proxy, or system route control.

### relay

```text
relay --listen HOST:PORT --password PW [--obfs [--obfs-prefix STYLE]]
```

Binds UDP `--listen`, terminates v2 sessions with `capabilities=0x8`, decodes the **in-house provisional TSMS/1** STREAM frames, and opens a TCP connection to the target for each stream. Domains are resolved on the relay. There is no outer FEC, reorder, or PQ. With `--obfs`, it speaks only to obfuscated clients.

### socks5 (SOCKS5 + HTTP mixed listener)

```text
socks5 --listen HOST:PORT --server HOST:PORT --password PW [--obfs [--obfs-prefix STYLE]] [--control]
socks5 --profile PATH [--listen HOST:PORT] [--server HOST:PORT] [--password PW] [--obfs [--obfs-prefix STYLE]] [--control]
```

Binds one **no-auth mixed TCP port** that accepts both SOCKS5 CONNECT and HTTP proxy clients on the same `--listen` endpoint. With `--profile`, the default listener is `127.0.0.1:1080`; `--listen` may use port `0` for an OS-assigned port. A leading byte of `0x05` selects SOCKS5; otherwise the connection is parsed as an ASCII HTTP method token.

- **SOCKS5:** CONNECT only, for IPv4, IPv6, or domain targets; BIND and UDP ASSOCIATE are refused.
- **HTTP:** `CONNECT host:port` authority-form tunnels (answers `200 Connection Established`), and absolute-form plain HTTP/1.x requests (`GET`, `HEAD`, `POST`, `PUT`, `DELETE`, `OPTIONS`, `PATCH`). The proxy rewrites the request line to origin-form, replaces `Host` with the request-target authority, removes hop-by-hop proxy headers, adds `Connection: close`, forwards the request body, and relays the upstream response.
- **HTTP limits:** a plain HTTP client connection carries one request only; persistent keep-alive, response reframing, and protocol upgrades (for example WebSocket Upgrade in a plain HTTP request) are not implemented. Applications that need an end-to-end TCP stream, including TLS, must use HTTP `CONNECT`; that is not the plain-HTTP rewriting path. Request heads are capped at 32 KiB. Malformed/oversized heads get 400, unsupported methods 405, a head-read timeout 408, and connector failures 502/504.
- **Shared state:** both protocols share one `relay` UDP session, connector, and counter set. Target host names are resolved by the relay, never by the local `socks5` process. All streams still use the in-house TSMS/1, not upstream-streams wire compatibility.
- **No auth or ACL:** any process that can reach the port can use it; bind loopback only. Logs do not include request lines, targets, header values, payloads, or credentials.
- **Verification boundary:** the HTTP bridge and mixed listener first landed as a library plus unit tests in `caf2e57`; CLI wiring and mixed-listener tests were committed in `2956168`. There is no real-browser, real-network, or OS system-proxy end-to-end acceptance. Earlier builds may still be SOCKS5-only; trust `socks5 --help` for your build.

`--profile` loads a strict v1 client profile; explicit options override it. The profile's FEC/HARQ/reorder fields are ignored in local stream mode with a stderr warning.

### version

```text
version [--json]
--version [--json]
```

Reads the current CLI assembly and prints its version, build commit, runtime form, runtime version, and RID; it makes no network access. Text output has one field per line. `--json` prints one UTF-8 JSON object with schema `tsubasa-sharp.version` and `v` equal to `1`; fields are `version`, `buildCommit`, `runtime` (`CoreCLR` or `NativeAOT`), `runtimeVersion`, and `runtimeIdentifier`. Build metadata may be `unknown`; this is not a claim that a release installer or upgrade is available. Exit codes: 0 success, 2 usage error.

### doctor (offline preflight)

```text
doctor [--json] [--check] [--profile PATH] [--listen HOST:PORT] [--transport udp|tcp]
```

Runs an **offline preflight only**. By default it checks runtime/platform (.NET 11 or newer, Windows/Linux/macOS, x64/arm64), executable readability, and embedded crypto self-tests (Argon2id RFC 9106 vector, X25519 agreement, AES-256-GCM seal/open). Optional checks: `--profile PATH` strictly loads and validates an existing v1 client profile via ProfileStore (**without reading or printing** the named password environment variable); `--listen HOST:PORT` validates a listen host (numeric IP, `*`, or `localhost` only; no DNS lookup; port 1..65535) and tries to bind it using `--transport` (default `udp`). A successful bind proves only availability at check time; the check does not start a long-running listener.

`--check` is a report-only automation flag: it sets JSON `check` to `true` and never prompts, repairs, or changes which checks run.

Text and JSON expose the same fields. JSON has schema `tsubasa-sharp.doctor`, `v` equal to `1`, and fields `mode` (always `preflight`), `ok`, `complete` (always `false`), `check`, `checkedAt`, `summary` (`pass`/`fail`/`skipped`/`runtimeOnly`/`unavailable`), `checks[]` (`id`/`status`/`code`/`detail`/`data`), and `notRun[]`. Checks not executed are listed explicitly in `notRun` and never counted as passes:

- **runtime-only (not executed):** `service`, `clock-skew`, `look-site`, `local-handshake`, `listener-health`.
- **unavailable (not provided by this build):** `tun`, `route-dns-proxy-residue`, `install-permissions`.

Thus `ok: true` means **only that executed checks did not fail**. It does not say that the system service, clock skew, real network handshake, listener health, TUN, route/DNS/proxy residue, or install permissions were checked, and it does not mean the product works. `doctor` performs no service checks, network access, privilege requests, or TUN checks. Exit codes: 0 all executed checks pass; 1 any executed check fails; 2 usage error. Without `--profile` or `--listen`, the corresponding checks are `skipped` (`E_DOCTOR_NOT_REQUESTED`).

### status (read-only state file)

```text
status [--json] [--state-file PATH]
```

Reports `stopped`, `running`, or `unknown` from a **service-written state file**. It never asks systemd or another service manager and never probes a port or listener. At present no product service in this source writes that file (tests create sample files), so the default path normally does not exist: the result is `stopped`, `reason: state_file_missing`, and `health: unknown`. That means no running service is known, not a liveness probe of some external process.

Default state file: on Windows `CommonApplicationData/TsubasaSharp/status.json` (normally `C:\ProgramData\TsubasaSharp\status.json`); on macOS `/Library/Application Support/TsubasaSharp/status.json`; on Linux `/run/tsubasa-sharp/status.json`. `--state-file PATH` selects another file. No service in the committed baseline produces this file; the uncommitted `serve` preview claims to write it, but is unaccepted and is not a delivered service.

The state file is strict JSON: `schema` is `tsubasa-sharp.service-state`, `version` is `1`, and `state` (`running`/`stopped`/`unknown`) plus a UTC ISO-8601 `updatedAt` are required; `pid`, `processStartTimeUtc`, `listen`, and `health` are optional. Unknown, duplicate, or missing required fields are rejected. A file older than 30 seconds is stale and becomes `unknown` with `stale: true`; timestamps more than 5 seconds in the future, unreadable files, and invalid contents also become `unknown`. `running` requires `pid` and `processStartTimeUtc`; the process must be alive and its start time must match within 2 seconds, otherwise the result is `unknown`. Reported `health` is copied only after confirming `running`; otherwise it is `unknown`. `listen` is informational and never probed.

`--json` prints an object with schema `tsubasa-sharp.status` and `v` equal to `1`, containing `state`, `health`, `healthSource` (`state-file` or `none`), `stale`, `reason`, `detail`, `checkedAt`, `stateFile`, and `evidence[]`. Evidence for `listener` is always `not-checked`; `service-manager` evidence is always `unsupported`. Any produced report (including `stopped`/`unknown`) exits 0; usage errors exit 2. A state-file report does not prove listening, tunnel connectivity, or real health.

## Options

| Option | Commands | Range and notes |
|---|---|---|
| `--listen HOST:PORT` | client/server/relay/socks5/doctor | Runtime local listener; only socks5 allows port `0`; `*` means `0.0.0.0`; IPv6 hosts need `[::1]:port`. For doctor this is a bind preflight only, ports 1..65535 |
| `--server HOST:PORT` | client/socks5 | Server UDP endpoint (client) or relay UDP endpoint (socks5) |
| `--upstream HOST:PORT` | server | One UDP target for decrypted datagrams |
| `--password PW` | runtime commands | Explicit password; otherwise from the environment; with `--profile`, the named variable |
| `--profile PATH` | socks5/doctor | socks5: strictly load a v1 profile for the connection; doctor: validate the profile only, without reading the password environment variable |
| `--control` | socks5 | NDJSON ready/stats/stopped on stdout; logs remain on stderr |
| `--json` | version/doctor/status | Print one UTF-8 JSON object instead of text |
| `--check` | doctor | Report-only automation mode; sets `check=true`, never repairs |
| `--transport udp|tcp` | doctor | Transport for the optional `--listen` bind preflight; default `udp` |
| `--state-file PATH` | status | Override the default service state-file path; read-only |
| `--basic` | client/server | Disable the default adaptive loss probe; fixed DATA/FRAG inside plaintext frames (no FEC) |
| `--fec[=N]` | client/server | Fixed outer FEC with N repairs per generation; N defaults to 1, range 1..256 |
| `--fec-repairs N` | client/server | Repairs per generation 0..256; `0` disables FEC and adaptive probing |
| `--fec-gen N` | client/server | Source symbols per generation 1..256, default 16 |
| `--harq` | client/server | NACK-driven repair with FEC; requires repairs greater than 0 |
| `--reorder[=DEPTH|Nms]` | client/server | Enable receive reorder; a bare number is ring depth, an `ms` suffix is hold time; no value uses defaults |
| `--reorder-depth N` | client/server | Enable reorder and set ring depth 1..1048576 (rounded up to power of two, minimum 8; default 256) |
| `--reorder-hold MS` | client/server | Enable reorder and set hold time 1..60000 ms (default 40; optional `ms` suffix) |
| `--reorder-late MS` | client/server | Enable reorder and late-accept window 0..600000 ms (default 1000; 0 drops late data) |
| `--obfs` | runtime commands | Enable PSK outer obfuscation on every wire UDP datagram |
| `--obfs-prefix STYLE` | runtime commands (requires `--obfs` or profile-enabled) | `none`/`random` (default random 5 bytes) or `tls` (17-byte header with TLS-record-like start) |
| `-h`, `--help` | all and subcommands | Show help and exit 0 |
| `--version [--json]` | top-level alias | Equivalent to `version [--json]` |

Without `--basic` and without explicit FEC options, `client`/`server` default to an adaptive loss probe: small encrypted PROBEREQ/PROBE probes are sent periodically, and if fewer than 80% of a round's replies return, that sender enables outer FEC (`gen=16, repairs=8`) and HARQ. A lossless path stays on basic DATA/FRAG. `--fec` sends FECREPAIR every `--fec-gen` source blocks or 20 ms; `--harq` retains recent sealed generations and answers authenticated NACKs. Reorder applies to decrypted and reassembled inner DATA/FRAG sequence numbers, not the wire frame counter. Capabilities remain `0`.

## Control events

With `socks5 --control`, after the listener is bound, stdout emits one UTF-8 JSON object per line (flushed immediately); normal logs remain on stderr:

```json
{"v":1,"event":"ready","command":"socks5","listen":"127.0.0.1:1080","server":"198.51.100.20:8443"}
{"v":1,"event":"stats","timestampMs":1740000000000,"activeConnections":0,"totalConnections":0,"bytesUp":0,"bytesDown":0}
{"v":1,"event":"stopped"}
```

- `ready`: `listen` is the actual bound endpoint (important with port 0); `server` is the resolved relay endpoint. Current help also marks `proxy=socks5+http` in the ready log.
- `stats`: emitted immediately after ready, then about every 500 ms. `timestampMs` is Unix milliseconds. The fields cover SOCKS5 and HTTP clients on the shared mixed listener. `activeConnections` is the number of accepted client connections still open; `totalConnections` counts accepted connections since start. `bytesUp`/`bytesDown` are shared counters: SOCKS5 CONNECT and HTTP CONNECT count tunnel payload bytes after setup; for plain HTTP, `bytesUp` counts rewritten request-head bytes and forwarded client bytes, while `bytesDown` counts response bytes written to the client. These are totals, not per-connection detail.
- `stopped` is a best-effort shutdown event (after the final stats), not a success guarantee. No other event types exist. Without `--control`, stdout is unused.

## Local loopback example (topology only)

Set the same **test** environment password in both terminals first:

```bash
# bash: export TSUBASA_PASSWORD='doc-test-password'
# PowerShell: $env:TSUBASA_PASSWORD = 'doc-test-password'
```

Start relay in terminal 1 and the local mixed-proxy preview in terminal 2:

```bash
dotnet run --project src/TsubasaSharp.Cli -c Release -- relay --listen 127.0.0.1:8443
dotnet run --project src/TsubasaSharp.Cli -c Release -- socks5 --listen 127.0.0.1:1080 --server 127.0.0.1:8443 --control
```

Then configure one local app's SOCKS5 or HTTP proxy explicitly to `127.0.0.1:1080` (whether that app supports the chosen protocol is up to the app). This is only a local topology example, not an end-to-end connectivity check on this page; ports may be in use, the app must support the chosen proxy protocol, and no traffic or DNS is captured system-wide. Bind this no-auth mixed listener to loopback only. See [Proxy modes and limits](proxy-modes.md) for the full boundaries.

## Commands and capabilities that do not exist yet

Formal `setup`, `upgrade`, and `rollback` in [PLAN](../PLAN.md) chapter 8 and M8 remain undelivered: there is no formal installer, system service, automatic upgrade, product-grade rollback, signed release, privileged helper, or service-manager integration. `version`, `doctor`, and `status` are limited read-only/offline baselines and do not replace those flows: `doctor` is offline preflight only, `status` only reads a state file, and `version` is not an upgrade-availability check. The [Share library](../../src/TsubasaSharp.Share/README.md) now has versioned URI and import/export code, and `TsubasaSharp.Qr` (`068704c`) has terminal/PNG rendering libraries, but the committed CLI/UI has no share, QR-code, scan, or import entry point; the uncommitted `share` CLI is only a working-tree preview. Uncommitted `setup server` source only generates config/share URIs (it installs or starts no service), and `serve` is a preview background process; they are not validated by this page and are neither a usable installer nor service management.

---

[简体中文](../zh-CN/index.md) · [English](index.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 slice evidence (Chinese)](../dev/evidence/m6-m7-slices-zh.md)
