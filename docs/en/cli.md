# CLI Reference

**English** | [简体中文](../zh-CN/cli.md) · [Project README](../../README.md)

`tsubasa-sharp` is a self-contained NativeAOT executable included in server and desktop archives. Every command has its own `--help` with the exact contract for its version. This page summarizes commands and stable interfaces; where code and this summary differ, the installed binary's `--help` and JSON schema are authoritative. No command prints the password or share URI unless it is explicitly documented as secret output.

## Command overview

| Area | Commands |
| --- | --- |
| Server | `setup server`, `serve`, `relay` |
| Client tunnels | `socks5`, `tun`, direct `client`, direct `server` |
| Profiles and sharing | `profile list|show|use|activate|delete|import|create|export`, `share inspect|export|qr` |
| Diagnostics | `version`, `doctor`, `status` |
| OS proxy | `system-proxy status|enable|disable|recover` |
| Release operations | `upgrade`, `rollback`, `rollout status|recover|bootstrap`, `update check|download` |

`tsubasa-sharp --version` and `version --json` print the same JSON object. `version --json` is preferred for scripts. Exit codes are normally `0` success, `1` operational/validation failure, `2` usage error, unless a command section states otherwise. Diagnostics written for humans go to stderr; `--json` commands emit one compact JSON object on stdout, including error objects where documented.

## Server and relay

### `setup server`

```text
tsubasa-sharp setup server --port PORT [--host HOST] [--listen HOST:PORT] [--name NAME]
    [--preset recommended|upstream-compatible|basic] [--look-site HOST:PORT] [--pq off|auto|require]
    [--config PATH] [--uri-file PATH] [--qr-png PATH] [--transport udp|fake-tcp|auto] [--force] [--json]
```

Generates the 32-byte random password and writes the strict schema-version-1 server configuration. `--listen` defaults to `*:PORT`. `--host` defaults to the first usable advertised IPv4 of an up, non-loopback, non-tunnel interface, skipping link-local addresses; if none exists it falls back to `127.0.0.1` and warns that the share is local-only. Defaults are the [recommended preset](configuration.md#presets): `--preset recommended`, name `recommended-v1`, transport `auto`, `obfsPrefix: tls` (TLS-record outer obfuscation), FEC `16/0`, HARQ/reorder false, `--pq require`, and no Look or VPN fields. The generated share profile carries the same preset values.

The upstream-compatible baseline is `--preset upstream-compatible` or its alias `--preset basic`: name `basic-v1`, `obfsPrefix: off`, no Look, `--pq auto`, with the same FEC `16/0` and HARQ/reorder off. `--pq` overrides the preset policy; `--transport` selects `auto`, `udp` or `fake-tcp`. `--look-site HOST:PORT` enables QUIC-like Look on UDP with the recommended preset: the DNS host is also the Look name and must not be an IP address, obfuscation becomes off, `transport` must be `udp` or `auto`, and the resolved endpoint is stored without probing; there is no fallback to the ordinary handshake. Look-site setup rejects fake-TCP transport, the upstream-compatible preset and `--pq off`. The config schema is unchanged: `postQuantum: require` is recorded explicitly, `auto` is omitted, and `lookSite` stores the resolved endpoint. FEC/HARQ/reorder are baseline compatibility fields that relay stream mode does not apply. Default config: `/etc/tsubasa-sharp/server.json` on Linux, per-user local application data on Windows/macOS. Existing config, URI or QR files need `--force`; all three paths must differ.

Text mode prints the secret share URI and terminal QR. `--uri-file` writes only the secret URI to an owner-only file and suppresses printed URI/QR. `--qr-png` writes a secret PNG and selects PNG-only QR output; text still prints the URI unless `--uri-file` also suppresses it. QR limit is 2331 UTF-8 bytes. JSON is always secret-free: `shareUri` is null, `containsSecret` is false, terminal QR is off and `configContainsSecret` is true; `qrPngContainsSecret` is true when a PNG was requested. Automation needing the URI must use `--uri-file`. Success schema is `tsubasa-sharp.setup.server` version 1; errors `tsubasa-sharp.setup.server.error`. The command does not install or start services, touch firewalls, or probe Look sites.

### `serve`

```text
tsubasa-sharp serve --config PATH [--state-file PATH] [--windows-service]
```

Runs the config-driven relay. `--windows-service` is for the SCM-installed LocalSystem service, not interactive use. Console mode needs no administrator privilege unless binding or carrier setup requires it. The strict config schema and fields are in [Configuration](configuration.md#server-configuration). `transport` omitted means `auto`; optional `postQuantum` omitted means `auto` (the recommended setup writes `require`; upstream-compatible writes `auto`); optional `lookSite`/`lookShapePath` and `vpn` enable those modes. FEC/HARQ/reorder must be baseline `16/0/false/false`, otherwise `E_SERVE_PROFILE_UNSUPPORTED`.

The relay reports Windows Service `START_PENDING` until listening, then `RUNNING`; it writes a five-second heartbeat state file after bind and writes `serve.log` next to it. A state write failure stops the relay. It supports shutdown and clean cancellation. Default state path is the platform default; services pass their own. Exit `0` normal shutdown, `1` config/listen/state/runtime/service failure, `2` usage. See [Server](server.md).

### `relay`

```text
tsubasa-sharp relay --listen HOST:PORT [--password PW] [--carrier udp|fake-tcp|auto]
    [--pq off|auto|require] [--look quic --look-site HOST:PORT [--look-shape PATH]]
```

Flag-driven local relay. Without `--password`, the environment can provide the secret through the normal password resolution path; prefer an environment variable over a command-line literal because process lists may expose arguments. It negotiates CapStream when requested and TSMS/1 otherwise, and serves the private relay UDP extension. `--carrier auto` tries/binds supported carriers as described in [Protocol](protocol.md#carriers). `--look quic` makes the listener a Look endpoint forwarding non-Look datagrams to the real UDP `--look-site`; it requires UDP and cannot combine with obfuscation. `--look-shape PATH` requires a Look site. `serve` is recommended for deployed relays.

## Local proxy, TUN and direct tunnels

### `socks5`

```text
tsubasa-sharp socks5 --listen HOST:PORT --server HOST:PORT [--password PW] [--obfs [--obfs-prefix STYLE]]
    [--carrier udp|fake-tcp|auto] [--look quic --look-name NAME] [--control]
    [--system-proxy [--system-proxy-data-dir DIR]] [--pq off|auto|require]
tsubasa-sharp socks5 --profile PATH [--listen HOST:PORT] [--server HOST:PORT] [--carrier ...]
    [--look quic --look-name NAME] [--control] [--system-proxy ...] [--pq ...]
```

Runs the local mixed SOCKS5/HTTP proxy on loopback. Without `--listen`, the default is loopback; never expose the unauthenticated listener to untrusted clients. It accepts SOCKS5 no-auth CONNECT and limited HTTP CONNECT or one absolute-form HTTP/1.x request, with no SOCKS5 BIND/UDP ASSOCIATE, keep-alive or WebSocket upgrade. Target names resolve on the relay. `--profile PATH` loads a file and supplies server, password environment-variable name, obfuscation, carrier, `upstreamStreams`, and `lookName`; explicit flags override where defined. `upstreamStreams: true` selects CapStream; otherwise TSMS/1. FEC/HARQ/reorder fields from a profile are ignored with a warning. `--look quic --look-name NAME` or a profile Look name selects Look and conflicts with obfuscation. Look inherently uses CapPq and rejects `--pq off`. `--system-proxy` applies the OS manual proxy after the engine and listener are ready, shares the desktop ledger, and restores on clean shutdown, Ctrl+C or relay failure. `--control` enables NDJSON events; see [Control events](#control-events-and-exit-codes).

### `tun`

```text
tsubasa-sharp tun --profile PATH [--password PW] [--rules PATH] [--rule-manifest PATH]
    [--dns IP[,IP]] [--relay-ip IP] [--interface NAME] [--mtu N] [--journal PATH]
    [--wintun-dll PATH] [--create-adapter] [--linux-dns-backend resolvectl|resolvconf]
    [--system-dns IP[,IP]] [--run-seconds N] [--dns-protocol udp|tcp|doh|dot]
    [--doh-url https://HOST/PATH] [--dot-host HOST] [--dot-port PORT]
    [--dns-bootstrap IP[,IP]] [--dns-server-name HOST]
    [--ipv6] [--l3-vpn] [--l3-address IP] [--l3-ipv6-address IP]
    [--control] [--stop-on-stdin-eof] [--pq off|auto|require]
```

Runs a foreground privileged TUN host from a version-1 profile path. The profile supplies server, password variable, obfuscation, carrier, `upstreamStreams` and `lookName`; `--password` overrides the password (its argument may be visible to other processes). Defaults include interface `tsubasa0` on Windows/Linux and `utun` on macOS, MTU `1400`, PQ `auto`, Linux DNS backend `resolvectl`, IPv4 DNS `1.1.1.1,9.9.9.9`, UDP DNS, rules policy `MATCH,PROXY`, and IPv4 tunnel host defaults. TUN always uses the built-in in-process managed netstack; there is no netstack option and no external helper binary or process. `--ipv6` enables normal dual-stack TUN with default local IPv6 `fd00:111:222::1/126`, disables fake-IP, and requires IPv6-capable DNS/bypass ranges where applicable. `--relay-ip` overrides the IPv4 relay address and is resolved before route changes. `--mtu` is validated by tunnel-host limits. `--run-seconds` is `1..86400`; expired runs stop cleanly. `--control` emits NDJSON events.

`--stop-on-stdin-eof` opts into graceful cancellation when standard input reaches EOF. The desktop TUN child process passes it so closing its stdin requests cleanup. Without the flag, a closed or redirected stdin is ignored and automation continues until cancellation or `--run-seconds` expires.

`--netstack` and `--gvisor-helper`, and the `TSUBASA_GVISOR_HELPER` environment variable, have been removed. Supplying either option is a usage error reporting that the TUN data plane is always the built-in in-process managed netstack and that no tunnel was started; `gvisor` and `managed` are no longer accepted as `--netstack` values. Windows looks for `wintun.dll` beside the executable or at `--wintun-dll PATH` and uses an existing adapter unless `--create-adapter` asks to create it. Linux requires root or `CAP_NET_ADMIN`, `iproute2`, and a DNS backend; direct-socket rules need the platform socket protector. macOS needs root or its networking entitlement. Rules, DNS bootstrap/DoH/DoT, system DNS, journal and platform requirements are detailed under [TUN rules](configuration.md#tun-rules) and [TUN DNS and journal](configuration.md#tun-dns-and-journal).

`--l3-vpn` switches to the separate Layer 3 raw-IP mode. It requires a TSMS/1 profile (`upstreamStreams: true` is refused), uses the same built-in in-process managed netstack as normal TUN, disables fake-IP/rules/in-process DNS interception, and accepts only UDP DNS protocol. `--l3-address` defaults to `10.111.222.1`; `--l3-ipv6-address` requires `--ipv6`. The server must have a configured VPN gateway. It is not exposed in the desktop UI; no normal rules/DNS tuning applies. See [Layer 3 VPN](protocol.md#layer-3-vpn) for forwarding scope and validation limits. Exit codes for normal `tun`: `0` clean stop, `1` setup/runtime/stop failure, `2` usage. Common failures include `E_TUN_RULES_UNREADABLE`, `E_TUN_RULE_DATA_INVALID`, `E_TUN_RULES_INVALID`, `E_TUN_RULES_UNSUPPORTED`, `E_TUN_RELAY_ADDRESS`, `E_TUN_OPTIONS_INVALID`, `E_TUN_RUN_FAILED`, `E_TUN_STOP_FAILED` and `E_TUN_RESTORE_PENDING`.

When a desktop stop ends with a nonzero TUN child exit, no known exit code, or a timeout, the app reports Error with restoration unconfirmed instead of claiming that routes and DNS were restored. A retained recovery journal remains for recovery before another capture is assumed safe.

### Direct `client` and `server`

```text
tsubasa-sharp client --listen HOST:PORT --server HOST:PORT --password PW [--fec[=N] | --fec-repairs N]
    [--fec-gen N] [--harq] [--reorder[=DEPTH|Nms]] [--paths N] [--carry N]
    [--pq off|auto|require] [--obfs] [--basic]
tsubasa-sharp server --listen HOST:PORT --upstream HOST:PORT --password PW [FEC/HARQ/reorder/PQ/obfs options]
```

These are the direct UDP datagram tunnel endpoints, not the relay server command. `client` binds a local UDP listener and forwards to one remote UDP server; `server` receives and forwards to its configured upstream. They are the path for fixed/adaptive outer FEC, HARQ, reorder, obfuscation and local multipath. Matching tuning and password are required. Without `--basic`, adaptive probes can enable FEC/HARQ when delivered replies fall to 50% or below for two conclusive rounds (generation 16, repairs 8). `--paths 1..16` sets one UDP socket per path, and `--carry 0..16` sets extra carries (`0` unlimited); CLI scheduling is round-robin. Multipath bound behavior is described in [Protocol](protocol.md#multipath-and-roaming). Direct endpoints do not accept carriers, streams or Look. NativeAOT CLI help gives the complete option combinations; password arguments are visible to local process observers, so restrict access to the host.

## Profile

```text
tsubasa-sharp profile list [--json] [--dir PATH]
tsubasa-sharp profile show [ID] [--json] [--dir PATH]
tsubasa-sharp profile use ID [--json] [--dir PATH]
tsubasa-sharp profile activate ID [--json] [--dir PATH]
tsubasa-sharp profile delete ID [--json] [--dir PATH]
tsubasa-sharp profile import (--uri TEXT | --file PATH) [--id ID] [--overwrite] [--json] [--dir PATH]
tsubasa-sharp profile create --server HOST:PORT [--preset recommended|upstream-compatible|basic] [--name NAME]
    [--look-name NAME] [--carrier auto|udp|fake-tcp] [--env ENV] [--id ID] [--overwrite] [--json] [--dir PATH]
tsubasa-sharp profile export ID [--json | --share-uri] [--dir PATH]
```

Profiles live in the same version-1 catalog as the desktop app (default: current user's `TsubasaSharp/profiles` directory). `--dir` selects another. Files store only a password environment-variable reference; plaintext passwords are never saved, printed or included in JSON.

- `list` shows valid profiles and invalid files, marking the active one with `*`. JSON schema `tsubasa-sharp.profile.list` v1 includes `directory`, `active {status,id,message}`, profiles and invalid entries. `active.status` can be `none`, `active`, `missingProfile`, `invalidProfile` or `invalidActiveFile`; an unusable pointer is reported without failing the listing.
- `show` with no ID reports the active profile; with an ID, that profile plus whether it is active. No pointer is a successful `none`; a broken pointer exits `1`. Schema `tsubasa-sharp.profile.show`.
- `use`/`activate` validates the profile and atomically persists the active pointer. It does not start, stop or redirect a client. `socks5`/`tun --profile PATH` take an explicit file path, not an ID. Schema `tsubasa-sharp.profile.use`.
- `delete` removes the profile file. If active, the pointer is intentionally left unchanged and reports `missingProfile`. It never deletes the only copy of unrelated data. Schema `tsubasa-sharp.profile.delete` includes `wasActive` and a warning.
- `import` decodes exactly one share URI or UTF-8 share file and strips the password. The default ID is the slug of the share name; `--id` overrides it. Existing IDs need `--overwrite`. If no profile is active, the imported ID becomes active. JSON schema `tsubasa-sharp.profile.import` includes `activated` and `passwordStored:false`. Set the password environment variable yourself.
- `create` builds a profile from a named preset without a share and without reading, generating, saving or printing a password. `--preset` defaults to `recommended` (`carrier auto`, `obfsPrefix tls`, FEC `16/0`, HARQ/reorder false, no Look); `upstream-compatible` (alias `basic`) selects obfuscation off, no Look and `carrier auto`. `--carrier` overrides the preset carrier. `--look-name NAME` must be a DNS name, not an IP address; it turns outer obfuscation off and requires UDP-compatible transport, so `--carrier auto` stays on UDP for Look and explicit fake-TCP is rejected. A Look name is rejected with `upstream-compatible`. `--name` defaults to `recommended-v1` or `basic-v1`; `--env` defaults to `TSUBASA_PASSWORD`; `--id` defaults to the GUI slug of the name. Existing IDs need `--overwrite`. If no profile is active the created ID becomes active. The profile stores no post-quantum policy; the recommended server requires hybrid PQ, while Look is inherently hybrid. JSON schema `tsubasa-sharp.profile.create` v1 has `ok:true`, `preset`, `profile`, `activated` and `passwordStored:false`. A preset/look/carrier profile validation error is `E_PROFILE_PRESET_INVALID`.
- `export` with no modifier or `--json` is the secret-free `tsubasa-sharp.share.export` v2 document and never reads the secret. `--share-uri` reads the profile's password environment variable, prints a warning to stderr and outputs the full secret URI; it cannot combine with `--json`. A missing or invalid variable fails without echoing it.

Profile objects include `id`, `name`, `serverHost`, `serverPort`, `passwordEnvironmentVariable`, `fecGeneration`, `fecRepairs`, `harq`, `reorder`, `obfsPrefix`, `carrier`, `upstreamStreams`, `lookName`, and `active`. Share URI/export round trips preserve carrier and optional stream/Look fields; legacy documents without them parse with defaults. Operational failures exit `1`; non-JSON stderr uses `tsubasa-sharp: CODE: message`. `--json` prints `tsubasa-sharp.profile.error` v1 with `ok:false`, `command`, `code`, `message`. Codes include `E_PROFILE_INVALID_ID`, `E_PROFILE_NOT_FOUND`, `E_PROFILE_EXISTS`, `E_PROFILE_PRESET_INVALID`, `E_PROFILE_PASSWORD_MISSING`, `E_PROFILE_PASSWORD_INVALID`, `E_PROFILE_ACTIVE_MISSING`, `E_PROFILE_ACTIVE_INVALID`, `E_PROFILE_ACTIVE_INVALID_FILE`, `E_PROFILE_INVALID_PROFILE_FILE`, `E_PROFILE_LIMIT_REACHED`, `E_PROFILE_IO_FAILURE`, `E_SHARE_IMPORT_*`, `E_SHARE_URI_*` and `E_PROFILE_EXPORT_*`.

## Sharing

```text
tsubasa-sharp share inspect (--uri TEXT | --file PATH) [--json]
tsubasa-sharp share export (--uri TEXT | --file PATH) [--json]
tsubasa-sharp share qr (--uri TEXT | --file PATH) [--png PATH] [--terminal] [--json] [--force]
```

`inspect` and `export` validate a share URI or file and produce a secret-free description/export. `share qr` is explicitly **secret output**: it renders the full URI (containing the password) as terminal QR, PNG, or both; `--json` never contains the secret payload. QR data is limited to 2331 UTF-8 bytes, and existing PNG targets need `--force`. File and URI formats, checksums and warnings are described under [Configuration](configuration.md#share-uri-and-qr).

## System proxy

```text
tsubasa-sharp system-proxy status [--data-dir DIR] [--json]
tsubasa-sharp system-proxy enable --endpoint HOST:PORT [--data-dir DIR] [--json]
tsubasa-sharp system-proxy disable [--data-dir DIR] [--json]
tsubasa-sharp system-proxy recover [--data-dir DIR] [--json]
```

Manages the OS manual proxy and ledger `system-proxy-ledger.json` in shared app data or `--data-dir DIR`. `status` is read-only and reports backend roles, ledger presence, endpoint and apply time. `enable` journals original settings, then points supported roles at the local listener; it keeps the ledger after exit. Repeating the same endpoint while applied is a no-op; a different endpoint resolves the old apply first. Failed apply attempts to restore captured settings. `disable` (alias `restore`) restores original settings and deletes the ledger; without a ledger it reports `alreadyDisabled`. `recover` handles a retained ledger without overwriting newer user modifications: it restores still-matching applied settings or drops a ledger already equal to the original; a corrupt/foreign ledger is preserved and fails. JSON uses `tsubasa-sharp.system-proxy` version 1; operational errors still print a JSON report with `ok:false` and `error {code,message}`, while usage errors stay on stderr. `socks5 --system-proxy` uses the same manager. Coverage is platform-dependent; Windows configures WinINet HTTP/HTTPS roles only. See [Operations](operations.md#system-proxy-control).

## Updates

```text
tsubasa-sharp update check [--feed URL] [--channel CHANNEL] [--asset-kind cli|desktop|installer|apk]
    [--public-key FILE --key-id ID] [--json]
tsubasa-sharp update download [--feed URL] [--channel CHANNEL] [--asset-kind cli|desktop|installer|apk]
    [--public-key FILE --key-id ID] [--updates-dir DIR] [--json]
```

`check` fetches and verifies a signed v1 feed, selects this device's asset and compares versions. `download` performs the same check then downloads and stages the selected asset transactionally; it never installs or executes it. Each attempt uses a unique asset filename, publishes that asset without overwriting the previous one, then replaces `state.json` as the commit point. Failure or cancellation before commit leaves the previous staged entry intact. Deletion of the superseded asset after commit is best-effort and can leave an unreferenced file; concurrent downloads to the same staging entry are not serialized. Removal is authorized only while `state.json` still identifies the same asset file, digest, size, source URI, timestamp and variant as the removal handle. Removing a superseded handle is a no-op returning `false`, so it cannot erase a newer state or orphan its asset. No feed URL is built in: specify `--feed` or `TSUBASA_UPDATE_FEED`. Channel comes from `--channel`, `TSUBASA_UPDATE_CHANNEL`, or `stable`; it must match the signed feed. Desktop channel overrides other than `stable` require an explicit feed. Asset kind defaults to `cli`; `desktop`, `installer` and `apk` are alternatives. Desktop platform/runtime is detected from the process. Updates default to a per-user `TsubasaSharp/updates` staging root overridden by `--updates-dir`.

Without trust flags, the CLI uses embedded demo key `tsubasa-demo-2026`. Another signer requires **both** `--public-key FILE` containing one ECDSA P-256 SubjectPublicKeyInfo public PEM and `--key-id ID`; equivalently use both `TSUBASA_UPDATE_PUBLIC_KEY` (file path) and `TSUBASA_UPDATE_KEY_ID`. Command-line flags override environment. Only one of the pair is a usage error. The key ID is never taken from the feed; private keys, multiple PEM blocks, trailing data or oversized files are rejected. Feeds and asset URLs must be HTTPS (bounded redirects never downgrade); feed size is limited to 256 KiB, 128 assets, 16 KiB notes and 256-character paths, downloads to 512 MiB and a bounded redirect count. Each asset's SHA-256 and size must match the signed feed before staging commit. `state.json` is non-secret transaction state. The staging batch is never serialized across concurrent processes. A different signing key can never be silently trusted by passing only a key ID.

Feed and asset redirects are policed separately. Relative asset paths resolve from the configured logical feed directory, never from a feed redirect target. Asset file names must be safe relative paths without queries, fragments or percent escapes, and the resolved URL must remain under that directory; feed `version` and `minVersion` reject SemVer build metadata.

Statuses are `upToDate`, `available`, `noReleaseForPlatform` and `error`. Check exits `0` for the first three, `1` for error/cancel, `2` usage. Download exits `0` for `staged`, `upToDate` or `noReleaseForPlatform`, `1` for error/cancel, `2` usage. JSON schemas are `tsubasa-sharp.update.check` and `tsubasa-sharp.update.stage`, version 1. URLs and response bodies are not echoed in output. The desktop update card uses its built-in demo key only and stages desktop archives; see [Update verification](operations.md#update-verification).

## Release rollouts

The Linux rollout commands manage `/var/lib/tsubasa-sharp/rollout` and the stable `current` launcher for the systemd unit. They require the trusted ECDSA P-256 public key at `/etc/tsubasa-sharp/release-public.pem` or `--public-key FILE`, with `--key-id ID` default `release`; private keys and manifests come from the operator. `--root DIR` overrides the rollout root for non-default layouts.

```text
tsubasa-sharp upgrade --manifest PATH --artifact-dir DIR [--version SEMVER] [--root DIR]
    [--public-key FILE] [--key-id ID] [--json]
tsubasa-sharp rollback [--root DIR] [--public-key FILE] [--key-id ID] [--json]
tsubasa-sharp rollout status [--json] [rollout options]
tsubasa-sharp rollout recover [--json] [rollout options]
tsubasa-sharp rollout bootstrap --version SEMVER --release-dir DIR [--json] [rollout options]
```

`upgrade` validates the ECDSA-signed `tsubasa.release-manifest` schema version 1, matching version, runtime identifier, artifact digest and strictly newer SemVer. `--version` constrains the expected version; same version/digest already active succeeds. It backs up the current payload and ledger, journals the transaction, stops the unit, switches atomically, starts the unit and health-checks it. `rollback` returns to the one previous release using its verified backup, consumes that previous target, and leaves no target for a second rollback. Both load the public key. `rollout status` reads the ledger without systemd access; `recover` retries an interrupted transaction idempotently and succeeds without changes if none exists; `bootstrap` registers and starts the first release and checks health. The packaged one-click installer invokes bootstrap; the manual layout has its own `INSTALL.txt`.

Rollout exit `0` is success/already active, `1` failure, `rolledBack`, `rollbackFailed`, unhealthy bootstrap or cancellation, `2` usage. JSON success schema is `tsubasa-sharp.rollout`, status `tsubasa-sharp.rollout.status`, errors `tsubasa-sharp.rollout.error`. `E_ROLLOUT_BOOTSTRAP_START_FAILED` and `E_ROLLOUT_BOOTSTRAP_UNHEALTHY` identify initial start/health failures. Use `--health-timeout`, `--health-state-file`, `--unit`, `--current-link`, `--executable`, `--runtime-id`, `--systemctl` only for non-default layouts; the packaged unit expects the defaults. See [Server](server.md#upgrading-and-rollback) and [Operations](operations.md#upgrading-and-recovery).

## Diagnostics

`doctor [--json] [--check] [--profile PATH] [--listen HOST:PORT] [--transport udp|tcp] [--recovery] [--data-dir PATH]` is an offline preflight. It checks runtime/platform, executable readability and embedded Argon2id/X25519/AES-256-GCM self-tests. Optional `--profile` strictly loads a v1 profile without reading or printing its password variable. Optional `--listen` validates numeric IP, `*` or `localhost` and attempts a bind with UDP (default) or TCP without DNS lookup. `--check` selects report-only automation and never prompts or repairs. `--recovery` adds `checks[].id="recovery"`, inspecting only the tunnel recovery journal and system-proxy restore ledger files in the data directory. `--data-dir PATH` implies `--recovery` and selects that directory instead of the default (including a `TSUBASA_ELEVATION_DATA_DIR`-derived default). The check returns `dataDirectory` and `tunnelJournal`/`systemProxyLedger` states of `absent`, `present`, `corrupt` or `unreadable`, never file contents. Missing files pass; a valid pending artifact is `E_DOCTOR_RECOVERY_PENDING` and can be normal during live capture (stop capture and rerun); corrupt is `E_DOCTOR_RECOVERY_CORRUPT`, unreadable is `E_DOCTOR_RECOVERY_UNREADABLE`, and an unresolvable directory is `E_DOCTOR_RECOVERY_DATA_DIRECTORY`. It creates no directories or locks, never restores or deletes, and does not inspect live OS routes, DNS, proxy settings or ownership. Without `--recovery`, the report is unchanged. The report always has `mode=preflight`, `complete=false`, and `ok` based only on executed passes/failures; `NotRun` lists unperformed runtime-only checks (service, clock skew, Look site, local handshake, listener health) and unavailable checks (TUN, live route/DNS/proxy state, install permissions). It makes no network, systemd, privileged or TUN state changes. Exit `0` all executed checks passed, `1` a check failed, `2` usage.

`status [--json] [--state-file PATH]` reads the service-state sidecar without contacting the service. A report is produced with exit `0` even when state is `unknown`. It validates the file schema, age (30-second freshness; five-second future tolerance), PID/process start identity and expected health. States are `running`, `stopped` or `unknown`; stale or contradictory evidence lowers the result to `unknown`. Health remains unknown for the local heartbeat; this is not network reachability. `--state-file` must match the server's sidecar. `version [--json]` returns product version, runtime and build metadata.

## Control events and exit codes

`socks5 --control` and `tun --control` emit compact newline-delimited JSON (one event per line) on stdout. Logs stay on stderr. Event kinds:

- `ready`: for `socks5` includes `listen` and `server` (bound actual values); for `tun` includes `command: "tun"`, `interface`, `ipv6` and `server`. It is emitted only after the listener or tunnel host reports readiness.
- `stats`: emitted every 500 ms with `timestampMs`, `activeConnections`, `totalConnections`, `bytesUp` and `bytesDown`, taken from the session/host data plane.
- `health`: SOCKS5 path event after a reserved probe stream checks relay reachability.
- `stopped`: final event after clean shutdown or failed runtime stop; the process then exits according to the outcome.

Machine consumers should ignore unknown fields, tolerate additive fields within schema v1, and stop reading when process EOF arrives. `tun` prints human status rather than events when `--control` is absent. Usage errors never start event output. See [Client](client.md#local-control-events) for operation.
