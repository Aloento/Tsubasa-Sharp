# CLI command reference

> Last updated: 2026-12-25 · Baseline `ae7c4c0` · Status: development preview; includes privileged `tun` and signed `upgrade`/`rollback`/`rollout` commands; Linux TUN has one isolated live run, but there is still no published installer or live Linux/systemd rollout acceptance

[简体中文](../zh-CN/cli.md) · **English**

## Invocation

A source build is `TsubasaSharp.Cli.dll` (with a Windows `.exe` beside it). The Linux package layout installs a launcher named `tsubasa-sharp`, but a source checkout adds nothing to `PATH`. From the repository root:

```bash
dotnet run --project src/TsubasaSharp.Cli -c Release -- --help
dotnet src/TsubasaSharp.Cli/bin/Release/net11.0/TsubasaSharp.Cli.dll --help
```

`tsubasa-sharp` below means the same CLI. Committed top-level commands and aliases: `client`, `server`, `relay`, `socks5`, `tun`, `version` (also `--version`), `doctor`, `status`, `setup server`, `serve`, `share inspect`, `share export`, `share qr`, `upgrade`, `rollback`, and `rollout status|recover|bootstrap`. Some require OS privileges, a signed manifest, a trusted public key, or an installed rollout layout; being listed in help is not acceptance.

## Common behavior

- **Exit codes:** help exits 0; missing/invalid arguments, unknown commands, and usage errors exit 2; runtime/config/validation failures exit 1. `setup server`/`serve`/`share` use 0 success, 1 operational or validation failure, 2 usage. `doctor`: 0 only when every executed check passes, 1 if an executed check fails, 2 usage. `status`: 0 for any produced report (including `unknown`), 2 usage. `tun`: 0 clean stop, 1 operation failure or pending restore, 2 usage. `upgrade`/`rollback`/`rollout bootstrap`/`rollout recover`: 0 success or already active, 1 failed/rolled back/rollback failed/unhealthy bootstrap/cancelled, 2 usage; `rollout status`: 0 success, 1 state/IO failure, 2 usage.
- **Passwords:** `--password PW` overrides environment defaults; without it, `TSUBASA_PASSWORD` is used by `client`/`server`/`relay` and non-profile `socks5`. With `socks5 --profile` or `tun --profile`, the profile-named environment variable is the default and `--password` wins. Prefer environment variables; command-line secrets may appear in history/process lists.
- **Obfuscation:** `--obfs` enables the PSK outer AES-256-CTR layer with a 17-byte header (not full TLS). `--obfs-prefix none|random|tls` requires `--obfs` except where `socks5 --profile`/`tun --profile` enables it from the profile.
- **Capabilities:** `client`/`server` advertise `0`; `relay`/`socks5` handshake negotiates `0x108` (provisional stream capability `0x8` + authenticated UDP datagram extension `0x100`). The UDP extension is used only by the TUN/relay data plane; the local `socks5` listener still accepts TCP only. No PQ or accepted product carrier switching exists.
- **Streams/logs:** readiness and logs go to **stderr**; `socks5 --control` NDJSON is the stdout exception. `version --json`, diagnostics, setup/share, serve logs and rollout may print documented structured output on stdout. Without `--control`, `socks5` stdout is unused.
- **Examples:** `198.51.100.x`, `example.com`, and `doc-test-password` are reserved/test values, not deployable endpoints or credentials.

## Network and service commands

### client

```text
client --listen HOST:PORT --server HOST:PORT [--password PW] [--fec[=N] | --fec-repairs N]
    [--fec-gen N] [--harq] [--reorder[=DEPTH|Nms]] [--basic] [--obfs ...]
```

Binds a local UDP app socket and forwards each app peer datagram through a v2 UDP session to `--server`; replies return to the originating app peer. It is a UDP datagram forwarder, not SOCKS/HTTP or TUN capture. Without `--basic` or explicit FEC, the sender adaptively probes loss: if fewer than 80% of a probe round replies, it enables outer FEC (`gen=16`, `repairs=8`) plus HARQ. Lossless paths stay basic. `--fec` keeps capabilities at 0 and flushes partial generations after 20 ms. `--harq` needs repairs > 0. Reorder is opt-in with depth 1–1048576 (default 256, min 8/power-of-two), hold 1–60000 ms (default 40), late window 0–600000 ms (default 1000).

### server

```text
server --listen HOST:PORT --upstream HOST:PORT [--password PW] [--fec[=N] | --fec-repairs N]
    [--fec-gen N] [--harq] [--reorder[=DEPTH|Nms]] [--basic] [--obfs ...]
```

Receives v2 handshakes/data sessions on UDP `--listen`; each session gets a UDP socket to the one `--upstream` target. It is not a general TCP proxy, service installer, or TUN.

### relay

```text
relay --listen HOST:PORT --password PW [--obfs [--obfs-prefix STYLE]]
```

Binds UDP `--listen`, terminates v2 sessions (negotiated capability `0x108`: streams `0x8` + authenticated UDP extension `0x100`), decodes the provisional in-house TSMS/1 stream multiplexer, resolves requested domains and opens target TCP connections; when negotiated it also serves authenticated UDP datagram flows with a fixed relay-validated target per flow, best-effort delivery, no retransmission/reordering, a bounded queue with drop counts, and no automatic reconnect for the single relay. Relay domain dialing uses Happy Eyeballs, IPv4 first with 250 ms stagger. It has no outer FEC/reorder/PQ and is not upstream-streams wire compatible.

### socks5 (mixed SOCKS5 + HTTP listener)

```text
socks5 --listen HOST:PORT --server HOST:PORT --password PW [--obfs [--obfs-prefix STYLE]] [--control]
socks5 --profile PATH [--listen HOST:PORT] [--server HOST:PORT] [--password PW] [--obfs [--obfs-prefix STYLE]] [--control]
```

Binds one **no-auth local TCP port** for SOCKS5 CONNECT and HTTP proxy clients. `--profile` defaults the listener to `127.0.0.1:1080`; `--listen` may use port 0. A first byte `0x05` selects SOCKS5; otherwise the connection is parsed as an ASCII HTTP method token.

- **SOCKS5:** CONNECT only for IPv4, IPv6, or domain targets; BIND and UDP ASSOCIATE are refused.
- **HTTP:** `CONNECT host:port` tunnels and one absolute-form plain HTTP/1.x request (`GET`, `HEAD`, `POST`, `PUT`, `DELETE`, `OPTIONS`, `PATCH`). It rewrites to origin-form, sets `Host` from the target authority, strips hop-by-hop proxy headers, adds `Connection: close`, forwards the body, and relays the response.
- **HTTP limits:** one request per plain HTTP connection; no persistent keep-alive, response reframing, or protocol upgrades. Request heads cap at 32 KiB; malformed/oversized heads get 400, unsupported methods 405, head timeout 408, connector failures 502/504. Use `CONNECT` for TLS.
- **Shared/auth:** both protocols share one relay UDP session, connector, resolver and counters; the handshake with relay negotiates `0x108`, but the local listener itself still refuses UDP ASSOCIATE—UDP is used only for authenticated TUN-to-relay flows. Target names are resolved by relay. Any local process that can reach the port may use it; bind loopback only. No full-browser acceptance exists.
- **Profile:** strict v1 profile supplies server, port, named password env var, and obfs prefix. Explicit options override. Profile FEC/HARQ/reorder are ignored in stream mode with a stderr warning.

### tun (privileged IPv4 TUN front end)

```text
tun --profile PATH [--password PW] [--rules PATH] [--dns IP[,IP]] [--relay-ip IP]
    [--interface NAME] [--mtu N] [--journal PATH] [--wintun-dll PATH] [--create-adapter]
    [--linux-dns-backend resolvectl|resolvconf] [--system-dns IP[,IP]] [--run-seconds N]
```

Starts an elevated, foreground IPv4 TUN session through `TunnelHost` + `Tun.Runtime`. Defaults are `GROUP g type=manual nodes=relay selected=relay` plus `RULE MATCH,PROXY(g)`. `--rules PATH` reads at most 1 MiB and accepts only `GROUP`, `DOMAIN`/`DOMAIN-SUFFIX` with PROXY/REJECT, and final `MATCH,PROXY(group)`, `MATCH,REJECT` or `MATCH,DIRECT`; other rule types are refused before start. **Every non-MATCH DIRECT rule is refused** (`E_TUN_RULES_UNSUPPORTED`); domain-dependent DIRECT is not wired. Final `MATCH,DIRECT` is accepted only when the platform can construct direct-socket protection for the captured upstream (Linux `SO_BINDTODEVICE`; Windows `IP_UNICAST_IF`/`IPV6_UNICAST_IF` + bound upstream), otherwise it is refused before start. With it, unmatched names default to direct real-IP DNS (no fake-IP). Proxied names use fake-IP (`198.18.0.0/16`) and relay-side resolution.

TCP and proxy UDP through the authenticated relay are available: relay/socks5 handshake capability `0x108` (streams `0x8` + UDP extension `0x100`). Each flow's target is fixed and validated by relay; delivery is best effort with no retransmission/reordering, a bounded queue records drops, a single relay has no automatic reconnect, and a flow fails closed if UDP is not negotiated or the target is refused, never falling back to direct. ICMP, IPv6, full non-domain rules and DoH/DoT TUN wiring are unfinished; `DnsTls`/`DnsTransportFactory` and `data/rule-data` remain library-level.

`--dns` takes 1–4 IPv4 upstreams (default `1.1.1.1,9.9.9.9`). The OS DNS sink defaults to tunnel peer `TunnelAddress + 1`, so app DNS enters TUN for fake-IP/domain rules. `--system-dns IP[,IP]` overrides the sink but must be a usable host in the tunnel subnet and differ from the tunnel address, upstreams and relay bypass. `--linux-dns-backend` defaults to per-link `resolvectl`; `resolvconf` is Linux-only, atomically writes `/etc/resolv.conf`, journals the previous target/content and restores it exactly. `--run-seconds N` (`1..86400`) wires timeout cancellation to clean stop for automated validation; without it, run until Ctrl+C.

`--relay-ip` is used for the relay connection and bypass route; omitted means resolving the profile server IPv4 once before routes change. `--interface` defaults to `tsubasa0`; `--mtu` defaults to `1400` (`576..65535`); `--journal` overrides `LocalApplicationData/TsubasaSharp/tunnel-host.journal.json`. `--password` is not printed, but its value is visible in argv/process listings; prefer the profile environment variable. `--create-adapter` creates a Wintun adapter; otherwise Windows needs an existing one. `wintun.dll` lives in the application directory or at `--wintun-dll` and is not bundled. Linux needs root/`CAP_NET_ADMIN`, `/dev/net/tun`, iproute2 and the chosen DNS backend's tooling; `SO_BINDTODEVICE` direct protection also needs `CAP_NET_RAW`.

Exit codes: 0 clean stop, 1 failure/pending restore, 2 usage. Help-listed errors: `E_TUN_RULES_UNREADABLE`, `E_TUN_RULES_INVALID`, `E_TUN_RULES_UNSUPPORTED`, `E_TUN_RELAY_ADDRESS`, `E_TUN_RUN_FAILED`, `E_TUN_STOP_FAILED`, `E_TUN_RESTORE_PENDING` (invalid combined options may show `E_TUN_OPTIONS_INVALID`). Linux has one 75-second normal-lifecycle run in an isolated netns proving route/DNS takeover, fake-IP+relay TCP, domain REJECT, proxy UDP echo and exit restoration; see [TUN, DNS, and rules](tun-dns-rules.md). It is not full G12/G13 and Windows Wintun/macOS/Android were not live-run. TUN is not wired into the desktop UI.

### version

```text
version [--json]
--version [--json]
```

Reads CLI assembly metadata: `version`, `buildCommit`, runtime form (`CoreCLR` or `NativeAOT`), `runtimeVersion`, `runtimeIdentifier`. JSON uses schema `tsubasa-sharp.version`, `v=1`; metadata may be `unknown`. No network/update check. Exit 0 success, 2 usage.

### doctor (offline preflight)

```text
doctor [--json] [--check] [--profile PATH] [--listen HOST:PORT] [--transport udp|tcp]
```

Offline preflight only. Default: runtime/platform, executable readability, embedded crypto self-tests (Argon2id, X25519, AES-256-GCM). Optional `--profile PATH` validates a v1 client profile without reading/printing the named password env var. Optional `--listen` validates a numeric IP, `*`, or `localhost` (no DNS) and tries a bind with `--transport` (default `udp`; ports 1..65535); success proves only availability at check time. `--check` sets `check=true` report-only automation and never prompts/repairs.

JSON schema `tsubasa-sharp.doctor`, `v=1`: `mode=preflight`, `ok`, `complete=false`, `check`, `checkedAt`, `summary`, `checks[]`, `notRun[]`. `notRun` lists runtime-only `service`, `clock-skew`, `look-site`, `local-handshake`, `listener-health` and unavailable `tun`, `route-dns-proxy-residue`, `install-permissions`. Unrequested optional checks are `skipped` (`E_DOCTOR_NOT_REQUESTED`). `ok: true` means executed checks did not fail, not that systemd/network/TUN/install is sound. Exit 0 all executed pass, 1 any executed fail, 2 usage.

### status (read-only service state)

```text
status [--json] [--state-file PATH]
```

Reports `stopped`, `running`, or `unknown` from a state file written by `serve`. It does not query systemd or probe ports. Default: Linux `/run/tsubasa-sharp/status.json`; Windows normally `CommonApplicationData/TsubasaSharp/status.json`; macOS `/Library/Application Support/TsubasaSharp/status.json`; override with `--state-file PATH`. A missing default file yields `stopped`, `reason=state_file_missing`, `health=unknown`—no known running service, not proof about other processes.

State file: strict JSON schema `tsubasa-sharp.service-state`, version 1, required `state` (`running|stopped|unknown`) and UTC ISO-8601 `updatedAt`; optional `pid`, `processStartTimeUtc`, `listen`, `health`. Unknown/duplicate/missing fields fail. Older than 30 s is stale -> `unknown`, `stale=true`; invalid/unreadable files or future timestamps also become `unknown`. `running` requires a live `pid` with matching start time within 2 s; `health` is copied only after confirming running (`serve` writes `unknown`). `listen` is informational and never probed. `serve` refreshes every 5 s after bind; clean Ctrl+C writes stopped.

JSON schema `tsubasa-sharp.status`, `v=1`: `state`, `health`, `healthSource` (`state-file` or `none`), `stale`, `reason`, `detail`, `checkedAt`, `stateFile`, `evidence[]`. Listener evidence is always `not-checked`; service-manager evidence is always `unsupported`. Exit 0 for any report, 2 usage. Not end-to-end health.

## Setup, serve, and share commands

### setup server

```text
setup server --port PORT [--host HOST] [--listen HOST:PORT] [--name NAME]
    [--config PATH] [--uri-file PATH] [--qr-png PATH] [--force] [--json]
```

Generates a 32-byte random share password and strict v1 server config (`tsubasa-sharp.server.config`, mode `relay`). Defaults: `--listen 0.0.0.0:PORT`; `--host` is the first usable advertised IPv4 on an up, non-loopback, non-tunnel interface (excluding loopback and link-local), falling back to `127.0.0.1` with a local-only warning. Explicit host/listen are preserved. `--name` defaults to `basic-v1`; FEC generation 16/repairs 0, HARQ/reorder off, obfsPrefix `off`. `--config` defaults to Linux `/etc/tsubasa-sharp/server.json` or a per-user directory on Windows/macOS. `--listen` accepts an IP literal, `*`, or `localhost` plus port. Fields: schema, version, mode, listen, advertise, name, password, fecGeneration, fecRepairs, harq, reorder, obfsPrefix.

Existing config/URI/QR files are refused unless `--force`; config, URI, and PNG must be different paths. Files are atomic and owner-only (0600 on Unix; best-effort current-user ACL on Windows). A share URI over QR max 2331 UTF-8 bytes fails with `E_SETUP_QR_TOO_LARGE` before writing. No firewall change.

Text mode prints a warning, secret share URI, and a terminal QR by default. `--uri-file PATH` writes an owner-only URI file and suppresses URI and terminal QR from text output. `--qr-png PATH` writes an owner-only secret PNG and suppresses terminal QR; text still prints the URI unless `--uri-file` is also given. JSON success/error NEVER contains URI/password/QR payload; success schema `tsubasa-sharp.setup.server`, `v=1`: `ok`, `shareUri=null`, `containsSecret=false`, `terminalQr=false`, `configContainsSecret=true`, `qrPngContainsSecret` (only if requested), `started=false`, `serviceManaged=false`, `lookSiteChecked=false`, paths, `name`, `advertise`, `listen`, tuning fields, `warning`, `nextSteps`. Errors use `tsubasa-sharp.setup.server.error`, `v=1`. Automation needing the secret must use `--uri-file`. Creates files only; no service install/start, firewall change, or reachability probe. Exit 0 created, 1 operational failure, 2 usage.

### serve

```text
serve --config PATH [--state-file PATH]
```

Loads strict server config v1, derives the PSK with Argon2id, configures optional OBFS, and runs the UDP relay until Ctrl+C. No GUI or admin required. It supports only relay-baseline `fecGeneration=16`, `fecRepairs=0`, `harq=false`, `reorder=false`; other tuning is rejected with `E_SERVE_PROFILE_UNSUPPORTED` rather than ignored. Running state is written only after bind and refreshed every 5 s; it includes `pid`, `processStartTimeUtc`, `listen`, `health=unknown`. A state write failure stops the relay; it never keeps reporting running. Ctrl+C writes stopped. Exit 0 normal shutdown, 1 config/listen/state/runtime failure, 2 usage. It does not install/start a service, probe look-site, or manage TUN, and logs no password/URI. Default state path follows `status` for the platform; under the packaged unit it is `/run/tsubasa-sharp/status.json`.

### share inspect / export

```text
share inspect (--uri TEXT | --file PATH) [--json]
share export  (--uri TEXT | --file PATH) [--json]   (same secret-free output)
```

Validates one share URI (inline text or UTF-8 file) and prints a secret-free description. Text redacts the password. `--json`: schema `tsubasa-sharp.share.export`, schemaVersion 1, `containsSecret=false`, `encrypted=false`, `warning`, `profile`, `integritySha256`. Neither stdout nor stderr contains the password/URI. Validation errors exit 1: non-JSON prints `tsubasa-sharp: CODE: message` on stderr; `--json` emits schema `tsubasa-sharp.share.error`, `v=1`, `ok=false`, `code`, `importError`, `uriError`, `message` on stdout. Codes start `E_SHARE_URI_` / `E_SHARE_IMPORT_`. Usage errors exit 2. No QR generation, profile save, env mutation, or network access.

### share qr (explicit secret output)

```text
share qr (--uri TEXT | --file PATH) [--png PATH] [--terminal] [--json] [--force]
```

Validates the same inputs and renders the FULL share URI as QR. Text mode warns and prints a terminal QR by default; `--png PATH` writes an owner-only atomic PNG **instead of** terminal output; `--terminal` prints both. Existing PNG is refused unless `--force`; `--png` must differ from `--file`. Errors such as `E_SHARE_QR_TOO_LARGE` (max 2331 UTF-8 bytes), `E_SHARE_QR_PNG_EXISTS`, and `E_SHARE_QR_PNG_WRITE_FAILED` do not echo the secret. `--json` never prints terminal QR, URI, password, or payload bytes; it takes precedence over `--terminal`. Success schema `tsubasa-sharp.share.qr`, `v=1`: `ok=true`, `containsSecret=true` (operation handles a secret), `jsonContainsSecret=false`, `terminalQr=false`, `pngWritten`, `pngPath`, `pngContainsSecret`, `warning`. Errors use `share.error`. This is deliberate secret output: do not paste, log, or screenshot it.

## Signed rollout commands

These commands manage a **Linux packaged server rollout layout** or test/injected layouts. They do not update a source build, any desktop install, or arbitrary operating-system service. `upgrade`, `rollback`, and `rollout` accept deployment options below; all support help and `--json`.

```text
upgrade --manifest PATH --artifact-dir DIR [--version SEMVER] [deployment options] [--json]
rollback [deployment options] [--json]
rollout recover [deployment options] [--json]
rollout bootstrap --version SEMVER --release-dir DIR [deployment options] [--json]
rollout status [--root DIR] [--json]
```

**Deployment options:**

| Option | Meaning / Linux packaged default |
|---|---|
| `--root DIR` | Rollout ledger/releases root; Linux package default `/var/lib/tsubasa-sharp/rollout` |
| `--public-key FILE` | Trusted ECDSA P-256 release public key, SubjectPublicKeyInfo PEM; default `/etc/tsubasa-sharp/release-public.pem`. Not needed by `rollout bootstrap` or `rollout status` |
| `--key-id ID` | Key id that must match the manifest signature; default `release` |
| `--runtime-id RID` | Required manifest release RID; default this binary RID |
| `--unit NAME` | systemd unit to stop/start/check; default `tsubasa-sharp.service` |
| `--executable REL` | Required payload file relative to release root; default `tsubasa-sharp` |
| `--systemctl PATH` | systemctl executable to invoke; default `systemctl` |
| `--current-link PATH` | Stable symlink repointed to the active release before start; Linux package default `/usr/local/lib/tsubasa-sharp/current`; `none` disables switching (tests only) |
| `--health-state-file PATH` | State file that must show a recent running matching PID; Linux package `/run/tsubasa-sharp/status.json`; `none` uses systemd is-active only |
| `--health-timeout SECONDS` | Wait after start for state-file health, 1..120; default 15 |

`upgrade` verifies the manifest signature and artifact digest **before extraction**. For CLI `upgrade`, trusted public keys and signed manifests are local operator-supplied files; the command downloads no artifact itself. The Release workflow succeeded at `ae7c4c0` and produced signed manifest/update-feed artifacts in Actions, but does not wire feed downloads into `upgrade`; `TsubasaSharp.Update` signature verification/HTTPS staging is likewise not wired into CLI/UI/Android. The trusted key must be provisioned before a signed upgrade; `rollout bootstrap` intentionally needs no public key because an administrator already placed the local payload. `rollout status` does not load the key. Defaults vary by platform; run `upgrade --help` for the current host and rely on `packaging/linux/INSTALL.txt` for the packaged layout.

`upgrade` accepts a newer strict SemVer version; an identical version and artifact digest is reported already active, and a non-newer manifest is rejected. It backs up the active payload and ledger, writes a transaction journal, stops the unit, switches the ledger/current link, starts and health-checks; on failure it tries automatic recovery. `--version SEMVER` requires the verified manifest to match that expected version before changes. `rollback` uses the single retained previous release, still loads the trusted key, and consumes the previous target on success; a fresh bootstrap has none. `rollout recover` retries from the journal and is safe to repeat. `rollout bootstrap` copies an already installed local payload into the rollout root and writes the full ledger; if a ledger already exists it starts/verifies the recorded active release rather than adopting the new seed. It runs systemctl start and health-check, but does not enable the unit.

**JSON and errors:** `--json` prints one secret-free object. Result schema `tsubasa-sharp.rollout`, `v=1`, includes `ok`, `exitCode`, `operation`, `status`, `failedStage`, `failureCode`, `manifestError`, `detail`, target fields, `healthProbe`, `state` (active/previous IDs, versions, SHA-256 values, pending transaction, generation, updatedAt), `recovery`, and `warnings`. Status schema `tsubasa-sharp.rollout.status`, `v=1`, includes root/initialized/state/exitCode. Operational errors use `tsubasa-sharp.rollout.error`, `v=1`: `ok=false`, `code`, `message`, `exitCode=1`. Usage errors exit 2.

Stable CLI-level error codes include `E_ROLLOUT_CANCELLED`, `E_ROLLOUT_STATE_CORRUPT`, `E_ROLLOUT_BOOTSTRAP_UNHEALTHY`, `E_ROLLOUT_BOOTSTRAP_CANCELLED`, `E_ROLLOUT_BOOTSTRAP_START_FAILED`, `E_ROLLOUT_OPTIONS_INVALID`, `E_ROLLOUT_KEY_UNREADABLE`, `E_ROLLOUT_KEY_INVALID`, `E_ROLLOUT_VERSION_INVALID`, `E_ROLLOUT_MANIFEST_UNREADABLE`, `E_ROLLOUT_MANIFEST_REJECTED`, and `E_ROLLOUT_VERSION_MISMATCH`. Exit **1** with `status=rolledBack` means the previous release was restored and healthy; `rollbackFailed` means restoration was not confirmed. Inspect JSON and `rollout status`; do not delete `state.json`, `transaction.json`, or backups by hand.

`rollout bootstrap` start or health failure exits 1 and leaves the release recorded active so the operator can fix the service and rerun `rollout bootstrap`. With `--json`, start/check failures are structured as `E_ROLLOUT_BOOTSTRAP_START_FAILED` (except the explicit unhealthy case `E_ROLLOUT_BOOTSTRAP_UNHEALTHY`). Do **not** prescribe `rollout recover` for this: no transaction journal exists after bootstrap, so recover is a no-op. It verifies a recent running state file/PID when configured; `none` health uses systemd is-active only. Real Linux/systemd mutation, live upgrade/rollback, and failure recovery have **not** been executed in this checkout; the Release workflow at `ae7c4c0` produced NativeAOT/desktop packages and signed-feed GitHub Actions artifacts, but that is not live systemd upgrade/rollback acceptance. See [Installation](installation.md) and [Verification status](verification.md).

## Options at a glance

| Option | Commands | Notes |
|---|---|---|
| `--listen HOST:PORT` | client/server/relay/socks5/doctor | Runtime listener; socks5 allows port 0; `*` means `0.0.0.0`; IPv6 as `[::1]:port`; doctor is a bind preflight only (1..65535) |
| `--server HOST:PORT` / `--upstream HOST:PORT` | client/socks5 / server | Relay UDP endpoint / one UDP upstream |
| `--password PW` | client/server/relay/socks5/tun | Explicit password; otherwise env/profile-named env; prefer env |
| `--profile PATH` | socks5/tun/doctor | socks5 and tun load v1 profile; doctor validates without reading password env |
| `--control` | socks5 | NDJSON ready/stats/health/stopped on stdout; logs on stderr |
| `--json` | version/doctor/status/setup/share/upgrade/rollback/rollout | One UTF-8 JSON object; setup/share JSON omits secrets; rollout JSON is secret-free |
| `--check` / `--transport udp|tcp` | doctor | Report-only automation / optional bind transport |
| `--state-file PATH` | status/serve | serve writes/heartbeats; status reads |
| `--port PORT` / `--host HOST` / `--name NAME` | setup server | Listen port, advertised host, config name (`basic-v1`) |
| `--config PATH` | setup server/serve | Output config for setup; input strict v1 config for serve |
| `--uri-file PATH` / `--qr-png PATH` / `--force` | setup server | Owner-only secret URI/PNG; overwrite existing files when `--force` |
| `--png PATH` / `--terminal` / `--force` | share qr | Owner-only PNG; also print terminal QR; overwrite PNG |
| `--basic` | client/server | Disable adaptive loss probe; fixed DATA/FRAG |
| `--fec[=N]` | client/server | Fixed outer FEC, N repairs/generation default 1, range 1..256 |
| `--fec-repairs N` / `--fec-gen N` | client/server | Repairs 0..256 (0 disables FEC/adaptive); sources 1..256 default 16 |
| `--harq` | client/server | NACK-driven repair with FEC; needs repairs > 0 |
| `--reorder[=DEPTH|Nms]` / `--reorder-depth N` / `--reorder-hold MS` / `--reorder-late MS` | client/server | Receive reorder; defaults and ranges as above |
| `--obfs` / `--obfs-prefix STYLE` | runtime commands with UDP wire | Outer PSK obfuscation; prefix `none`/`random` default or `tls`; prefix needs obfs unless profile enables it |
| `-h`, `--help` | all and subcommands | Show help, exit 0 |

## Control events

With `socks5 --control`, after bind stdout emits one JSON object per line (flushed):

```json
{"v":1,"event":"ready","command":"socks5","listen":"127.0.0.1:1080","server":"198.51.100.20:8443"}
{"v":1,"event":"stats","timestampMs":1740000000000,"activeConnections":0,"totalConnections":0,"bytesUp":0,"bytesDown":0}
{"v":1,"event":"health","peerReachable":true}
{"v":1,"event":"stopped"}
```

- `ready`: actual bound `listen` (important with port 0) and resolved relay `server`; ready logs also mark `proxy=socks5+http`.
- `stats`: immediately after ready, then about every 500 ms; `timestampMs` is Unix ms. Fields cover all clients on the shared listener: still-open accepted local connections, accepted total, and shared byte totals (tunnel frame payload for SOCKS5/HTTP CONNECT; for plain HTTP, rewritten request-head plus forwarded client bytes versus response bytes written). Totals only, no per-connection detail.
- `health`: periodic relay-liveness evidence. `peerReachable` says whether the authenticated relay answered a reserved probe stream (a rejection counts as an answer). The client uses this fresh health evidence when reported; local `stats` continuing does not prove the relay is reachable. Without a health event, a fresh stats event after ready is a liveness fallback.
- `stopped`: best-effort shutdown after final stats, not a success guarantee. These are the only events; without `--control`, stdout is unused.

## Examples (reserved documentation values only)

Local relay + mixed proxy: set `TSUBASA_PASSWORD=doc-test-password` in both terminals, then:

```bash
dotnet run --project src/TsubasaSharp.Cli -c Release -- relay --listen 127.0.0.1:8443
dotnet run --project src/TsubasaSharp.Cli -c Release -- socks5 --listen 127.0.0.1:1080 --server 127.0.0.1:8443 --control
```

Configure one app SOCKS5 or HTTP proxy explicitly to `127.0.0.1:1080`; this is a topology example, not an end-to-end acceptance test. Bind loopback only; there is no authentication. For setup/serve/share examples see [Quick start](quick-start.md) and [Configuration](configuration.md).

Read-only diagnostics:

```bash
dotnet run --project src/TsubasaSharp.Cli -c Release -- version --json
dotnet run --project src/TsubasaSharp.Cli -c Release -- doctor --profile ./profile.json --json
dotnet run --project src/TsubasaSharp.Cli -c Release -- status --state-file ./service-state.json --json
dotnet run --project src/TsubasaSharp.Cli -c Release -- rollout status --root ./rollout-demo --json
```

Privileged TUN and signed upgrade are **not** part of this quick example. Read the detailed sections, `--help`, and the [TUN page](tun-dns-rules.md); test only on disposable authorized hosts with a clean interface. These docs supply no production-ready TUN or signed rollout archive; for the one isolated Linux TUN run see the [live TUN evidence](../dev/evidence/live-tun-relay-2026-12-25-zh.md).

## Not available or not accepted

The CLI has no top-level installer/setup installation flow, `bench`, look-site probe, automatic firewall changes, automatic updates or feed-download entry point. `doctor` is offline preflight; `status` reads one file; `version` checks no updates. There is no CLI key generation/rotation/revocation tool; `upgrade`/`rollback` read local files only. The Release workflow defines signed manifest/update feeds, and `TsubasaSharp.Update` can verify signed feeds and download over HTTPS into staging, but neither is wired into these CLI flows; the Release workflow succeeded at `ae7c4c0` and produced GitHub Actions artifacts, but there is no GitHub Release or public download. Linux installer/systemd/rollout scripts have only static, helper-level or injected tests—not live Linux/systemd acceptance; privileged `tun` has one isolated Linux netns normal-lifecycle evidence record, while other platforms and full G12/G13 remain unaccepted. Android has no production engine factory; the desktop UI has no TUN capture. Share/QR have no encryption, QR scanner or cloud sync. See [Known limitations](limitations-roadmap.md).

---

[简体中文](../zh-CN/cli.md) · [English](cli.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [2026-12-25 progress evidence (Chinese)](../dev/evidence/plan-progress-2026-12-25-zh.md)
