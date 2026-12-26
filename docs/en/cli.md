# CLI Reference

**English** | [简体中文](../zh-CN/cli.md) · [Project README](../../README.md)

The CLI is a self-contained NativeAOT executable named `tsubasa-sharp` (`tsubasa-sharp.exe` on Windows). From a source checkout use `dotnet run --project src/TsubasaSharp.Cli -c Release -- <arguments>`. Run `tsubasa-sharp <command> --help` for the complete option text and JSON field documentation. This page summarizes the commands and the behavior you need to operate them safely.

## Conventions

- Options accept `--name value`. Toggle options such as `--fec`, `--reorder`, and `--obfs` can be used without a value; follow-up tuning options set their numbers.
- `--password` falls back to `TSUBASA_PASSWORD`. The flag value appears in the process command line; prefer the environment variable where possible. The CLI never prints the password.
- Human logs and errors go to standard error. Machine-readable JSON goes to standard output. `socks5 --control` and `tun --control` emit newline-delimited JSON events on standard output.
- Exit code 2 is a usage error, 1 an operational or validation failure, and 0 success unless a command documents report-style success (for example `status` exits 0 for `unknown`).
- Share URIs, QR output, server configuration, and passwords are secrets. Never paste them into a public issue. Redacted JSON outputs omit secrets; they are not encrypted backups.

## Command groups

| Group | Commands |
| --- | --- |
| Inspection | `version`, `doctor`, `status` |
| Tunnels | `client`, `server`, `relay`, `socks5`, `tun` |
| Server setup | `setup server`, `serve` |
| Client profiles | `profile list`, `profile show`, `profile use`/`activate`, `profile delete`, `profile import`, `profile export` |
| Share material | `share inspect`, `share export`, `share qr` |
| Release and update | `upgrade`, `rollback`, `rollout`, `update check`, `update download` |

## Inspection

### `version`

`tsubasa-sharp version` prints product and runtime metadata; `version --json` is the machine-readable form and `--version` is an alias for the JSON form. It does not read a profile or contact a server.

### `doctor`

`tsubasa-sharp doctor [--json] [--check] [--profile PATH] [--listen HOST:PORT] [--transport udp|tcp] [--recovery [--data-dir PATH]]` runs offline preflight checks: runtime and platform, executable, an optional profile, optional listener binding, and cryptographic known-answer tests. Profile checks include its carrier and probe fake-TCP support; a profile that requires fake-TCP on a platform where it is unavailable fails the check, with an explanatory `fakeTcpDetail`. `--listen`/`--transport` test whether that listener can be opened and are not carrier selection. `doctor` never prompts, opens network connections, installs services, or repairs configuration. Its `notRun` list names checks that require a real session or TUN, including handshake round-trips and TUN/carrier loopback tests. Exit 0 only when every executed check passes; 1 when one fails; 2 for usage.

`--recovery` adds a read-only local filesystem check (`checks[].id = "recovery"`). It validates a TUN recovery journal and system-proxy restore ledger when present in the desktop data directory, or in `--data-dir PATH`, which implies `--recovery` and overrides `TSUBASA_ELEVATION_DATA_DIR`. The check reports `pass` when neither artifact exists and `fail` with `E_DOCTOR_RECOVERY_PENDING` for a valid pending artifact (this can be normal during live capture; stop capture and rerun), `E_DOCTOR_RECOVERY_CORRUPT`, `E_DOCTOR_RECOVERY_UNREADABLE`, or `E_DOCTOR_RECOVERY_DATA_DIRECTORY`. Its `data` fields are `dataDirectory`, `tunnelJournal`, and `systemProxyLedger` with values `absent`, `present`, `corrupt`, or `unreadable`; file contents are never included. The check creates no directories or locks, never restores or deletes anything, and does not verify live OS routes, DNS, proxy settings, or ownership of a live capture. Without `--recovery`, the checks and output are unchanged.

### `status`

`tsubasa-sharp status [--json] [--state-file PATH]` reads the state file maintained by `serve` (schema `tsubasa-sharp.service-state`, version 1) and reports `running`, `stopped`, or `unknown` together with its evidence source. `running` requires a fresh heartbeat from a live pid; `stopped` is written on a clean stop; an absent, stale, or invalid file is `unknown`. It always exits 0 when it produced a report, including `unknown`; use systemd, Task Scheduler, or the process list to verify the actual service. Exit 2 is usage. See [Operations & Troubleshooting](operations.md#service-state-and-status).

## Tunnel commands

### `client` and `server`

```text
tsubasa-sharp client --listen HOST:PORT --server HOST:PORT [--password PW] [tuning options]
tsubasa-sharp server --listen HOST:PORT --upstream HOST:PORT [--password PW] [tuning options]
```

`client` binds a local UDP socket and forwards each local peer's datagrams through a v2 UDP session to the server. `server` forwards decrypted datagrams to one fixed `--upstream HOST:PORT` UDP target and returns replies. They are small UDP forwarders, not proxies or relays. Tuning: `--basic` disables adaptive probing; by default, two consecutive conclusive probe rounds with at most 50% reply delivery in one direction enable outer FEC (generation 16, 8 repairs) plus HARQ for that direction's sender. `--fec`/`--fec-repairs N`, `--fec-gen N` (sources 1–256, default 16), `--harq` (requires FEC), `--reorder` with `--reorder-depth`, `--reorder-hold`, and `--reorder-late`, and `--obfs` with `--obfs-prefix none|random|tls` select fixed behavior. These commands advertise capabilities `0`, are UDP-only, and reject `--carrier`.

### `relay` and `socks5`

```text
tsubasa-sharp relay --listen HOST:PORT --password PW [--obfs ...] [--carrier auto|udp|fake-tcp]
tsubasa-sharp socks5 --listen HOST:PORT --server HOST:PORT --password PW [--profile PATH] [--obfs ...] [--carrier ...] [--control]
```

`relay` is the client-facing side of the local proxy protocol: it terminates authenticated sessions, opens TCP connections to requested targets, and carries authenticated UDP datagrams for TUN-originated flows. It negotiates TSMS/1 streams (`0x8`) and the relay UDP extension (`0x100`); target hostnames are resolved on the relay, preferring IPv4 with IPv6 attempts staggered by 250 ms. It does not apply outer FEC, HARQ, or reorder and is not upstream-streams wire-compatible. `socks5` is the local listener: one unauthenticated port serves SOCKS5 no-auth CONNECT and limited HTTP proxy traffic (CONNECT plus single absolute-form plain HTTP/1.x requests). There is no HTTP keep-alive, WebSocket upgrade, SOCKS5 BIND, or local SOCKS5 UDP ASSOCIATE; bind it to loopback.

`--carrier auto|udp|fake-tcp` selects the relay carrier and overrides the profile's `carrier` value. `auto` tries UDP for 2 seconds, then fake-TCP where the runtime supports it for up to 5 seconds (or the remaining handshake deadline), then UDP for the remaining `HandshakeTimeout` (30 seconds). Unavailable fake-TCP or an IPv6 relay endpoint stays UDP for the full timeout. Explicit `fake-tcp` on an unsupported platform or with an IPv6 endpoint is a clear `PlatformNotSupportedException` / `E_TRANSPORT_UNSUPPORTED`. There is no migration after establishment. `--profile` loads the shared client profile file (host, port, tuning, carrier, password environment variable); FEC/HARQ/reorder fields are ignored with a warning on this stream path. `--control` writes NDJSON events `ready`, `stats`, `health`, and `stopped` to stdout. The reserved probe stream checks relay liveness.

### `tun`

```text
tsubasa-sharp tun --profile PATH [--password PW] [--rules PATH] [--rule-manifest PATH] [--dns IP[,IP]]
  [--relay-ip IP] [--interface NAME] [--mtu N] [--journal PATH] [--run-seconds N] [--system-dns IP[,IP]]
  [--linux-dns-backend resolvectl|resolvconf] [--wintun-dll PATH] [--create-adapter]
  [--netstack gvisor|managed] [--gvisor-helper PATH] [--ipv6] [--control]
  [--dns-protocol udp|tcp|doh|dot] [--doh-url https://HOST/PATH] [--dot-host HOST] [--dot-port PORT]
  [--dns-bootstrap IP[,IP]] [--dns-server-name HOST]
```

`tun` is a privileged, foreground client. By default it creates an interface named `tsubasa0` with MTU 1400 (or opens the existing Wintun adapter on Windows), installs split routes and a tunnel subnet, makes the tunnel peer the DNS sink, and carries TCP through TSMS/1 streams and UDP through the authenticated relay datagram extension over the profile's carrier. It uses a recovery journal and restores routes and DNS on clean exit. It is IPv4 by default and **Windows and Linux only**: macOS has no `TunnelPlatformFactory` host and fails with an unsupported-platform error. Requires root/CAP_NET_ADMIN on Linux; Windows requires Wintun and a driver (`wintun.dll` in the application directory or `--wintun-dll PATH`, and an existing adapter unless `--create-adapter`). Linux needs `iproute2` plus `resolvectl` (default) or the Linux-only `resolvconf` backend, and `CAP_NET_RAW` for direct-socket binding or fake-TCP. The project bundles neither Wintun nor a driver installer. `--netstack gvisor` is the default: a bundled gVisor helper terminates TCP; a missing helper is a hard `E_TUN_GVISOR_HELPER`, with no silent fallback. `--netstack managed` is the explicit in-process fallback. The helper path can be set with `--gvisor-helper` (only with gvisor) or `TSUBASA_GVISOR_HELPER`; the default lookup is next to the executable.

**Rules.** `--rules PATH` limits input to 1 MiB and accepts: a manual `GROUP` that selects the relay, `DOMAIN`/`DOMAIN-SUFFIX`/`DOMAIN-KEYWORD` entries to `PROXY` or `REJECT`, `GEOSITE` sites restricted to those three domain kinds, domain-only `RULE-SET` data with those kinds, and a final `MATCH,PROXY|REJECT|DIRECT`. IP and process kinds (`IP-CIDR`, `IP-CIDR6`, `DST-PORT`, `GEOIP`, `PROCESS-NAME`), mixed or IP RULE-SETs, and regex-bearing GEOSITEs are refused rather than ignored. `MATCH,DIRECT` is accepted only when the platform socket protector is available (Linux `SO_BINDTODEVICE`; Windows unicast interface binding); other DIRECT rules are refused, and with `MATCH,DIRECT` the resolver default becomes direct real-IP DNS. The default policy is a manual relay group selected as `PROXY` with final `MATCH,PROXY`. The general rule engine supports IPv6/IP-CIDR6, but `tun` does not accept IP-address rules because of its fake-IP DNS bridge. `--rule-manifest PATH` loads and hash-verifies a local rule-data bundle (no download) and adds its GEOSITE/RULE-SET datasets before any device or state change; it is validated with `--rules` if given. Errors: `E_TUN_RULES_UNREADABLE`, `E_TUN_RULE_DATA_INVALID`, `E_TUN_RULES_INVALID`, `E_TUN_RULES_UNSUPPORTED`.

**DNS.** `--dns` defaults to `1.1.1.1,9.9.9.9` and stays in the OS bypass; plain UDP is the default protocol, and `--dns-protocol tcp` uses TCP port 53. DoH requires an HTTPS `--doh-url`; DoT requires `--dot-host` (default port 853). `--doh-url` or `--dot-host` implies the protocol when `--dns-protocol` is omitted. Certificates and hostnames are validated and there is no plaintext fallback. `--dns-bootstrap` pins IPv4 dial addresses, and `--dns-server-name` sets the TLS/HTTP server name. Without `--dns-bootstrap`, a resolver hostname is resolved once before routes change and all dial addresses are bypassed. `--dns` cannot combine with DoH or DoT; use `--dns-bootstrap` instead. By default the OS DNS sink is the tunnel peer if that is safe; otherwise it is left on legacy OS DNS. `--system-dns` overrides it with a usable host in the tunnel subnet. `--relay-ip` is an IPv4 address used for both the relay connection and its bypass route; when omitted, the profile server is resolved once before routes change.

**IPv6.** `--ipv6` sets `EnableIpv6` and turns off fake-IP DNS, so resolution uses real A/AAAA answers. The CLI configures both direct and proxy DNS tiers for real-address resolution in this mode; non-MATCH domain rules with action `PROXY` are refused as unsupported because real-address flows cannot be matched back to a domain, while non-MATCH `REJECT` is enforced at DNS only. Tunnel IPv6 defaults: address `fd00:111:222::1`, prefix length 126. The Windows and Linux hosts install IPv6 address, routes, and DNS when enabled, and the journal schema version 2 stores and restores them; version 1 journals read as IPv6 off. Enabling IPv6 together with fake-IP is rejected by `TunnelHostOptions.Validate`; the CLI derives one from the other. IPv6 DNS servers or bypass addresses require `--ipv6`. OS route changes and full IPv6 TUN have unit/mock coverage only; they have not been run live in this repository. Mobile engines remain IPv4 fail-closed.

**Files and control.** `--journal PATH` overrides the recovery journal, default `<LocalAppData>/TsubasaSharp/tunnel-host.journal.json`. `--run-seconds N` (1–86400) links a timeout into session cancellation and stops cleanly, restoring routes, DNS, and journal; it is intended for automated validation. Without it, `tun` runs until Ctrl+C. `--control` emits ready/stats/stopped JSONL events. `--password` overrides the profile's environment variable and is visible in the process command line; it is never printed. Exit 0 is a clean stop, 1 an operational failure, 2 a usage error. Errors also include `E_TUN_RELAY_ADDRESS`, `E_TUN_OPTIONS_INVALID`, `E_TUN_RUN_FAILED`, `E_TUN_STOP_FAILED`, and `E_TUN_RESTORE_PENDING`. See [Configuration](configuration.md#tun-rules-and-dns) and [Operations](operations.md#tun-recovery).

### `serve`

`serve --config PATH [--state-file PATH]` runs the relay from a strict server configuration. It validates that tuning is the relay baseline (generation 16, zero repairs, HARQ and reorder off; other values are `E_SERVE_PROFILE_UNSUPPORTED`), sets up optional obfuscation, binds UDP/fake-TCP according to `transport`, and writes a heartbeat state file. `--state-file` defaults to the platform status path (`/run/tsubasa-sharp/status.json` on Linux, `%ProgramData%\TsubasaSharp\status.json` on Windows, `/Library/Application Support/TsubasaSharp/status.json` on macOS). `transport` is optional and defaults to `auto`: UDP plus fake-TCP on the same port when the listen address is IPv4 and the probe succeeds; otherwise it logs why and stays on UDP. Explicit `fake-tcp` on an unsupported platform or IPv6 listen fails (`E_TRANSPORT_UNSUPPORTED`), and a bind failure is `E_TRANSPORT_BIND_FAILED`. See [Server](server.md).

### `setup server`

`setup server --port PORT [--host HOST] [--listen HOST:PORT] [--name NAME] [--config PATH] [--uri-file PATH] [--qr-png PATH] [--transport udp|fake-tcp|auto] [--force] [--json]` writes a strict server configuration and prints a share URI and terminal QR. It generates a 32-byte random password, uses listen `*:PORT` unless `--listen` is given, advertises the first usable non-loopback IPv4 address unless `--host` is given (fallback `127.0.0.1`), and sets the client-facing share name and carrier from `--name` and `--transport` (default `auto`). JSON output contains no secret. `--uri-file` and `--qr-png` write secret material to files and must differ from the configuration and each other. The command warns about loopback-only listeners and about fake-TCP prerequisites it has not checked. It does not install, start, or configure a firewall.

## Client profile commands

```text
tsubasa-sharp profile list [--json] [--dir PATH]
tsubasa-sharp profile show [ID] [--json] [--dir PATH]
tsubasa-sharp profile use ID [--json] [--dir PATH]
tsubasa-sharp profile activate ID [--json] [--dir PATH]
tsubasa-sharp profile delete ID [--json] [--dir PATH]
tsubasa-sharp profile import (--uri TEXT | --file PATH) [--id ID] [--overwrite] [--json] [--dir PATH]
tsubasa-sharp profile export ID [--json | --share-uri] [--dir PATH]
```

These commands manage the same catalog as the desktop GUI: profile files contain a password environment-variable reference only; the active pointer is atomic; IDs must match `[a-z0-9][a-z0-9-]{0,39}`, there is a limit of 64 profiles, and reserved Windows device names are refused. `--dir` selects another catalog directory. `show` and `use` act on the active profile when no ID is given. `import --uri` validates a share URI and discards its password; `import --file` reads a share export (schema version 1 or 2; v1 reads with carrier `auto`). `export --json` is a secret-free redacted document with an unkeyed integrity checksum (accidental-change detection only, not a signature). `export --share-uri` is secret output: it reads the password from the profile's environment variable, prints a warning to standard error, and writes the full URI including the password to standard output; it cannot be combined with `--json` and fails without printing the value if the variable is missing. List/show JSON includes the carrier. `delete` leaves the active pointer unchanged if it pointed at the deleted profile and reports that; choose another profile with `use`.

## Share tools

`share inspect (--uri TEXT | --file PATH) [--json]` validates a share URI or export file and reports fields without a password. `share export (--uri TEXT | --file PATH) [--json]` is the secret-free export path; the output uses schema `tsubasa-sharp.share.export` version 2 (reads version 1 with carrier `auto`), `containsSecret:false`, `encrypted:false`, profile fields (including optional `carrier`), and an unkeyed `integritySha256` for accidental modification only. `share qr (--uri TEXT | --file PATH) [--png PATH] [--terminal] [--json] [--force]` renders the full URI including its plaintext password as terminal text or a PNG. QR payloads are limited to 2331 bytes; `--json` is always secret-free. The URI is capped at 8192 UTF-16 code units and the password at 32–1024 UTF-8 bytes. The product has no QR scanner. Treat any QR image or terminal output as a credential.

## Release and update commands

`upgrade`, `rollback`, and `rollout` target the Linux packaged release layout. `upgrade --manifest PATH --artifact-dir DIR` verifies a signed `tsubasa.release-manifest` v1 and archive hash, requires a newer semantic version, journals the operation, swaps the active release symlink, restarts the systemd unit, and health-checks it (rolling back on failure). `rollback` activates the retained previous release. `rollout bootstrap --version SEMVER --release-dir DIR` seeds the rollout store from an already installed payload and starts/checks the unit. `rollout status` reads the ledger; `rollout recover` retries a journal. Common options override the root, unit, current link, health file/timeout, executable, runtime ID, systemctl path, public key file, and key ID. Exit 0 is success or already active; 1 is failure, rolled back, rollback failure, or unhealthy; 2 is usage. See [Server](server.md#upgrade-and-rollback).

`update check [--feed URL] [--channel NAME] [--asset-kind cli|desktop|installer|apk] [--public-key FILE --key-id ID] [--json]` and `update download` verify an ECDSA P-256 signed `tsubasa.update-feed` v1 before trusting any version or asset field. The feed URL comes from `--feed` or `TSUBASA_UPDATE_FEED`; none is built in and nothing is contacted at startup. `--channel` falls back to `TSUBASA_UPDATE_CHANNEL` (default `stable`). The default trust store contains only the demo key `tsubasa-demo-2026`; a release signed with an ephemeral or configured key must be verified with `--public-key FILE --key-id ID` (or `TSUBASA_UPDATE_PUBLIC_KEY` as a file path and `TSUBASA_UPDATE_KEY_ID`) using a key obtained out of band. Supplying only one of the pair is a usage error. The public-key file is at most 16 KiB and must contain exactly one ECDSA P-256 SubjectPublicKeyInfo PEM. Downloads require HTTPS, follow policy-checked redirects (cross-origin allowed, HTTPS-to-HTTP rejected; default 5 hops, 0–20 configurable), check size and SHA-256 while streaming, and write only to a private staging directory (default `TsubasaSharp/updates` under local application data; `--updates-dir` overrides). They never execute or install the asset. Each attempt downloads to a unique asset name and writes a temporary state file; publishing the new asset never overwrites the previous file. Replacing `state.json` is the commit point, so a failure or cancellation before that commit cleans up only the new attempt and leaves the previous verified entry and its state intact. After the commit, deletion of the superseded asset is best-effort; a leftover unreferenced file can remain (for example if it is locked or the process crashes). Concurrent downloads to the same staging entry are not serialized. Exit 0 means up to date, available, no release for the platform, or staged; 1 is error/cancellation; 2 is usage. This command-line flow has no automatic installer or startup check. Desktop **Settings → Updates** is a separate, user-initiated flow (absent on mobile): it checks the latest official signed feed by default (stable channel, desktop asset), accepts only the built-in `UpdateTrustStore.Default` demo key, and has no custom trust-key field; `TSUBASA_UPDATE_FEED` and `TSUBASA_UPDATE_CHANNEL` also override its default feed and channel. Its **Download and stage** action rechecks, shows progress, can be cancelled, and stages only a size- and SHA-256-verified archive without unpacking, launching, or installing it. After a verified stage, the card displays the archive's local path and offers **Open folder** to reveal its containing folder. A non-stable desktop channel requires an explicit feed URL; relative asset file links are resolved from the configured logical feed URL, never from a redirect target. The public-key environment pair above is CLI-only. See [packaging/UPDATE-CONTRACT.md](../../packaging/UPDATE-CONTRACT.md).

## Examples

```sh
# Preflight and status
tsubasa-sharp version --json
tsubasa-sharp doctor --json
tsubasa-sharp status --json

# Foreground relay from a configuration
tsubasa-sharp serve --config /etc/tsubasa-sharp/server.json

# Local proxy from a saved profile, with control events and fake-TCP
export TSUBASA_PASSWORD='...'
tsubasa-sharp socks5 --profile ./my.profile.json --listen 127.0.0.1:1080 --carrier fake-tcp --control

# Import a share and inspect the catalog (redacted)
tsubasa-sharp profile import --uri 'tsubasa-sharp://v1/share?...'
tsubasa-sharp profile list --json

# Privileged TUN with encrypted DNS and IPv6
tsubasa-sharp tun --profile ./my.profile.json --dns-protocol doh --doh-url https://dns.example.com/dns-query --ipv6

# Verify an update feed using a key obtained out of band
tsubasa-sharp update check --feed https://updates.example.com/stable/latest.json \
  --public-key release-signing-public.pem --key-id stable-2026 --json
```
