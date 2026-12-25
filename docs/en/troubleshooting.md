# Troubleshooting

> Last updated: 2026-12-25 · Baseline `ae7c4c0` · Status: manual preview troubleshooting; offline `doctor`, read-only `status`, and signed Linux rollout commands exist, **no automatic diagnosis or repair**

[简体中文](../zh-CN/troubleshooting.md) · **English**

## First identify the layer

The CLI includes `setup server`/`serve`, a foreground privileged `tun --profile`, and signed rollout commands, but it does not install or start a service, and the Linux packaging scripts are not executed here. `doctor` only runs offline preflight and `status` only reads a state file written by `serve`, so neither inspects services or live networking. Decide whether the problem is in the SDK build, CLI arguments, profile validation, UI child-process launch, local SOCKS5/HTTP/relay networking and per-flow UDP, system-proxy manager, setup/serve/state files, privileged TUN, or signed rollout. Use the checks below; do not hand-create TUN routes or firewall rules to make the preview behave like a finished product.

## Common symptoms

| Symptom | Check first | Action/boundary |
|---|---|---|
| `unknown command '…'` or misremembered command | Committed: `client`, `server`, `relay`, `socks5`, `tun`, `version` (or `--version`), `doctor`, `status`, `setup server`, `serve`, `share inspect|export|qr`, `upgrade`, `rollback`, `rollout status|recover|bootstrap` | Run `--help` for current usage. There is no top-level install command or `bench`; `setup server` only writes files; rollout/TUN need privileges, local trust material, or packaging inputs |
| Exit code `2` | Missing required options, unknown option, invalid port/number, missing password, argument format, or TUN option range | Read the first stderr error and general help; bracket IPv6 as `[host]:port`. `tun --run-seconds` accepts only 1..86400; rules are capped at 1 MiB |
| Exit code `1` | Fatal runtime error (busy port, missing password, invalid profile, network/listener failure), `tun` failure or pending restore, any executed `doctor` failure, or `serve` config/listen/state/runtime failure | Read stderr; in `--json` mode inspect the error schema/code. Set `TSUBASA_DEBUG=1` only while diagnosing to print exception stack traces; do not publish unreviewed logs or secrets. Clean TUN exit is 0 |
| Build fails | Is `dotnet --version` in the 11.0.101 band selected by [global.json](../../global.json)? | Use the matching SDK; if `dotnet` is not on PATH, invoke its actual path. Linux packaging also needs clang/zlib headers |
| UI says it cannot find the CLI | Did the CLI build? Does `TSUBASA_CLI_PATH` point to a real file? | Build, restart UI, or point to `src/TsubasaSharp.Cli/bin/Release/net11.0/TsubasaSharp.Cli.dll` (or `.exe`) |
| UI requires a password | Is the Dashboard in-memory password or profile environment variable missing? | Save it in the masked field or set the correct environment variable; stop before changing it |
| Profile list shows invalid/skipped files | JSON fields, version, enum case, duplicate keys, document size | Fix from the reported error or restore a backup; do not replace a valid profile with invalid content |
| Session stays `Starting` or times out | UI logs for CLI launch failure/port in use/ready event; default ready timeout is 10 s | Check whether the CLI itself can print `--help`; check endpoint and ports; stop and retry. `EngineReady` is not capture; see [Client UI](client-ui.md) |
| `setup` refuses to write, or JSON has no share URI | Existing config/URI/PNG needs `--force`; paths collide; URI over 2331 bytes; `--json` deliberately omits secrets | Use new paths or explicit `--force`; obtain a secret URI with `--uri-file` in automation. Treat config/URI/PNG as credentials; see the [setup contract](cli.md) |
| `serve` exits 1 or `status` says `unknown` | Config strictness, port permission/busy, state-file path writability, PID freshness | Run `serve` in the foreground and read stderr; check the state file and `status --json`; `running` needs a fresh heartbeat and live matching PID. `unknown`/`stopped` is a state-file report, not a network probe |
| Share import/QR fails | URI completeness/version/flags, file UTF-8 and size, output collision, QR 2331-byte cap | UI accepts only pasted text or one-URI UTF-8 file (64 KiB); confirm overwrite only for the named ID. CLI `--json` omits secrets; `share qr --png` refuses existing files unless `--force`. Never paste real URIs into reports |
| Local SOCKS5/HTTP client connects but sites fail | Is relay running? UDP reachable? Same password/obfuscation? Is the app actually using the proxy? Target type/port? | Local SOCKS5 supports TCP CONNECT only; HTTP supports CONNECT or one absolute-form plain HTTP request, with no keep-alive/upgrade. Proxied UDP exists only as the relay per-flow extension; local SOCKS5 has no UDP ASSOCIATE. UDP is best-effort with a bounded queue that may drop, and no automatic reconnect. DNS is not captured by the local proxy; a UDP-blocked path may be unusable. See [Proxy modes](proxy-modes.md) |
| Settings system-proxy error or odd status | Is the backend supported? Is the ledger corrupt? Did another app change the OS proxy? Is capture armed but waiting for engine readiness? | Do not delete the ledger by hand; read [recovery instructions](uninstall-recovery.md), check actual OS settings. Windows has opt-in real WinINet loopback checks; Linux/macOS are untested and there is no browser/HTTPS E2E |
| No TUN/DNS/rules switch in the desktop UI | Not wired into the UI | The foreground privileged CLI `tun --profile` is the only TUN entry; one isolated Linux netns normal lifecycle has run, not full acceptance. See [TUN, DNS, and rules](tun-dns-rules.md) |
| `tun` refuses to start on rules/DIRECT | `E_TUN_RULES_*`; rule file size/types; whether the host offers a usable socket protector | Only narrow rules are accepted; non-MATCH DIRECT and `MATCH,DIRECT` without a protector are refused. Do not remove limits or hand-add routes; see section 9 |
| Duplicate address, gateway/DNS anomaly, or interrupted `tun` | Residual journal, interface, routes/DNS; whether this is an isolated environment; exit output | Do not delete a pending journal or hand-edit routes/DNS. Rerun with the same journal/interface to trigger recovery; see section 9 and [Uninstall and recovery](uninstall-recovery.md) |

## Diagnostic steps

### 1. Confirm the command surface with help and exit codes

```bash
dotnet run --project src/TsubasaSharp.Cli -c Release -- --help
dotnet run --project src/TsubasaSharp.Cli -c Release -- socks5 --help
dotnet run --project src/TsubasaSharp.Cli -c Release -- tun --help
```

Help exits 0 and lists current options. No arguments, an unknown command, or parse errors exit 2, with a specific stderr reason first. Fatal errors exit 1. Top-level `--version` (equivalent to the `version` command) only reports version information and checks no updates. Only after help and exit codes look sane should you inspect listeners and networking.

### 2. Narrow the problem with `version`/`doctor`/`status`

- `version` reports the program version, build commit, and runtime. By default `doctor` runs offline runtime/executable/crypto self-tests; an explicit `--profile PATH` performs strict read-only profile validation, and `--listen ADDR` performs a local bind preflight for default UDP or the named protocol. `--check` is report-only automation and performs no repair. Exit 0 means executed checks passed, 1 means any failed, and 2 is a usage error. It does not access the network, read the password environment variable named by a profile, inspect system services, or prove installation completeness.
- `status` only reads a state file. Committed `serve` is its writer: it writes `running` only after bind, refreshes every 5 seconds, and writes `stopped` on clean Ctrl+C. A missing default file yields `stopped`/`state_file_missing` (not a probe of processes, ports, or systemd). Older than 30 seconds is `unknown`/stale; `running` also requires a live PID matching the recorded start time. `health=unknown` is copied from serve and is not a look-site probe. Evidence for listeners is always `not-checked`; service-manager evidence is `unsupported`.
- A `doctor` item of `skipped`/`notRun` means not requested or unavailable in this runtime, not passed. See the [CLI doctor section](cli.md#doctor-offline-preflight) and [status section](cli.md#status-read-only-service-state) for complete fields and exit codes.

### 3. Fix profile and password issues

Profile validity is strict: `schema` must be `tsubasa-sharp.client-profile`, `version` must be 1, fields are camelCase with no extras/duplicates/missing values, and the limit is 16 KiB. With `harq: true`, `fecRepairs` must be greater than 0. The password environment-variable name must match `[A-Z][A-Z0-9_]{0,127}`. Full rules: [Configuration and local data](configuration.md).

If `socks5 --profile PATH` says the password is missing, it reads only the environment variable named by the profile (or uses an explicit `--password`); it does not fall back to `TSUBASA_PASSWORD`. Check that the variable is set and non-empty in that terminal or UI process. A variable set temporarily in one terminal usually does not exist in a newly launched UI. `tun --password` is visible in process arguments; prefer the environment variable, and never share password-bearing logs.

Invalid files in the UI folder are shown and skipped while valid profiles still load; the app does not silently overwrite them. If you must repair one, keep a copy of the original first and never store a real password in it. A share import with a conflicting derived ID asks before overwrite; errors are shown on the page and do not write a memory password.

### 4. Check session startup

The UI's Start command launches a local `socks5 --profile … --control` child through CLI discovery. Confirm:

- There is an active, valid profile (or first import a share URI/file).
- The CLI is discoverable (after building, in the repository's `src/TsubasaSharp.Cli/bin/Release/net11.0`, or via `TSUBASA_CLI_PATH`).
- The profile listener port is free; the default local listener is `127.0.0.1:1080`.
- UI logs contain `ready` and an endpoint; if no ready arrives within 10 seconds, startup fails with an error.
- Editing a password/profile while connected does not auto-restart; stop and start again.

When running the CLI directly, structured `ready`/`stats`/`stopped` lines appear only on `socks5 --control` stdout; regular logs always go to stderr. Do not parse stdout for logs.

### 5. Check the mixed proxy, relay, and UDP

- Both processes need the same password and obfuscation settings; enabling `--obfs` on only one side, or differing `--obfs-prefix`, fails.
- `socks5` sends UDP to the relay at `--server`; check address/port, UDP firewall, and blocking. `relay` opens TCP to the target and forwards proxied UDP per flow through the authenticated UDP extension. Relay/`socks5` handshake capability is `0x108` (streams `0x8` + UDP extension `0x100`); if help text still lists the old value but the handshake/data plane reports incompatibility, trust the code and [protocol overview](protocol-preview.md).
- Configure the client app to explicitly use this local proxy address; for an HTTP proxy, HTTPS should use `CONNECT`, while plain HTTP is one absolute-form request only. Many apps resolve domains locally by default. The local `socks5` has no TUN/DNS capture, so it cannot force an app to hand host names to the proxy. Real-browser, OS-proxy, and HTTP-bridge end-to-end compatibility are not accepted yet.
- **The local SOCKS5 listener supports TCP CONNECT only**, with no BIND, UDP ASSOCIATE, or client authentication; HTTP has no keep-alive/upgrade. Proxied UDP is the relay per-flow extension, not local SOCKS5 UDP exposed to apps. Do not bind the unauthenticated listener beyond loopback.
- If proxied UDP drops or the target stops responding: it is best-effort with a bounded queue and drop counts, no retransmission/ordering, a single relay, and no automatic reconnect. Each flow is pinned to its relay-validated target, so later datagrams cannot be redirected to a new target. NAT idle eviction does not close the flow, but after relay loss stop and restart rather than expecting recovery. It returned the right payload in one authenticated echo and one run through TUN, not as a public-network reliability guarantee.
- For slow domain connects, there is an IPv4-first, 250ms-staggered Happy Eyeballs slice; some networks still require manual DNS/UDP-blocking checks. Profile FEC/HARQ/reorder are ignored in `socks5`/`tun` stream paths with a stderr warning; there is no delivered automatic carrier switching or product-level performance guarantee.

See the [CLI command reference](cli.md) for the two-process loopback topology. Until real end-to-end network acceptance exists, a local port being open is not proof that Internet access works.

### 6. Check setup, serve, share, and delivery state

- `setup server` generates a random 32-byte password in a strict server config (`tsubasa-sharp.server.config` v1) and, in text mode, a share URI plus terminal QR. Existing config/URI/PNG paths are refused unless `--force`; config, URI, and PNG must be three distinct paths; URIs above 2331 bytes fail before writing. `--json` never contains the URI, password, QR, or payload, so use `--uri-file PATH` when automation needs the secret. `setup` does not install/start a service, change firewall, or probe look-site. If the advertised host fell back to `127.0.0.1`, the text warning says local-only; pass explicit `--host`/`--listen` for a reachable endpoint. See the [CLI reference](cli.md).
- `serve --config PATH [--state-file PATH]` loads strict config v1, derives the PSK with Argon2id, and runs the UDP relay in the foreground until Ctrl+C. It accepts only relay-baseline `fecGeneration=16`, `fecRepairs=0`, `harq=false`, `reorder=false`; other tuning exits 1 with `E_SERVE_PROFILE_UNSUPPORTED`. Exit 1 can also mean invalid config, bind/permission failure, state-file write failure, or runtime failure. A state-file write failure stops the relay; it does not keep claiming running. Default Linux state path is `/run/tsubasa-sharp/status.json`, which normally requires the packaged systemd unit's `RuntimeDirectory`; a source run may pass an owned `--state-file`. Without a running heartbeat or on PID/start mismatch, `status` reports `unknown`/`stopped`, not a live probe.
- `share inspect`/`share export` are secret-free and reject invalid URIs with exit 1 (JSON errors use `tsubasa-sharp.share.error`). `share qr` intentionally prints the full URI in terminal QR and/or PNG. Non-JSON errors may name a code such as `E_SHARE_QR_TOO_LARGE`, `E_SHARE_QR_PNG_EXISTS`, or `E_SHARE_QR_PNG_WRITE_FAILED`; supply `--force` only for the PNG you intend to replace. A missing share URI in `setup --json` output is expected; recover it from the explicit text output or `--uri-file`, never from logs.
- Release run `51813733907` at `ae7c4c0` succeeded in all jobs and produced GitHub Actions artifacts, including an Android demo APK (ephemeral self-signed demo key this run), but created no GitHub Release and offers no public download; install/systemd/Windows/macOS scripts still lack live acceptance. `TsubasaSharp.Update` only verifies/stages in the library, is not wired into CLI/UI/Android, and has no execute/unpack/replace. If you expected an installer/update entry, first [build from source](installation.md).

### 7. System-proxy errors and recovery

In the committed coordinator, enabling while stopped only arms capture for the next session; it applies once the local engine is ready and tries to restore on stop/failure/dispose. If the status is Unsupported, this build/environment has no usable backend. For recovery notices or errors, follow [Uninstall, cleanup, and recovery](uninstall-recovery.md): **do not delete `system-proxy-ledger.json` directly**. A corrupt ledger is preserved with an error; if another program changed the original settings, recovery skips and keeps the user's settings. The latest evidence records opt-in Windows WinINet settings/restore and loopback HTTP GET checks passing; Linux/macOS have fake-backend/ViewModel tests only, and there is no browser/HTTPS E2E. A restore failure leaves proxy capture disabled and does not re-arm on next Start (`d5e11ab`). `Running` requires active capture covering HTTP/HTTPS plus recent stats/health evidence, not just a local endpoint.

### 8. Logs and privacy

CLI logs go to stderr. The UI retains at most 500 entries of up to 1024 characters each for control-plane logs, redacted by the controller for known secret patterns but not guaranteed to recognize every form of secret. `tun` also prints errors/restoration messages to stderr; the journal and logs may contain endpoints/targets or interface metadata, though they are not designed to store passwords/payloads. Do not paste raw logs containing real servers, environment variables, passwords, private network details, or unreviewed output into public issues/chat; review and trim them using [Security and privacy](security-privacy.md). Use `TSUBASA_DEBUG=1` briefly and locally only.

### 9. TUN and signed rollout checks

- **`tun` fails before start (`E_TUN_RULES_UNSUPPORTED`/`E_TUN_RULES_INVALID`):** only `GROUP`, `DOMAIN`/`DOMAIN-SUFFIX` with PROXY/REJECT actions, and a final `MATCH,PROXY(group)`/`MATCH,REJECT`/`MATCH,DIRECT` are accepted, with a 1 MiB cap. Non-MATCH DIRECT is always rejected. `MATCH,DIRECT` is accepted only when the platform socket protector is available (Linux `SO_BINDTODEVICE`/`CAP_NET_RAW`; Windows bound-interface `IP_UNICAST_IF`/`IPV6_UNICAST_IF`/upstream), and otherwise refused before start. Without a protector do not expect a direct bypass; the rule set is not the full rule library, and `data/rule-data` is not wired in.
- **`tun` requires privilege or platform pieces:** Linux needs root/CAP_NET_ADMIN, `/dev/net/tun`, iproute2, and `resolvectl` or `resolvconf` (default `resolvectl`); Windows needs elevation, PowerShell networking modules, an existing Wintun adapter or `--create-adapter`, and an externally supplied `wintun.dll` via the app directory or `--wintun-dll PATH` (not shipped). It is IPv4 only; non-MATCH DIRECT is refused, as is `MATCH,DIRECT` without a protector. Do not delete unrelated network configuration to satisfy a clean-interface requirement.
- **DNS options:** `--dns IP[,IP]` defaults to `1.1.1.1,9.9.9.9`; the OS sink defaults to TunnelAddress+1 and can be overridden by `--system-dns IP[,IP]`, but must be a usable tunnel-subnet host distinct from the tunnel address, upstream DNS, and bypass. `--linux-dns-backend resolvconf` is Linux-only, atomically writes `/etc/resolv.conf`, and journals the old target/content for exact restoration; check an isolated environment first on a daily-use host. DoH/DoT and broader DNS policy are not wired in.
- **`tun` pending/failure:** after `E_TUN_RESTORE_PENDING`/`E_TUN_STOP_FAILED` or an abnormal exit, do not delete the journal or hand-edit routes/DNS. After fixing the cause, rerun `tun --profile` with the same journal/interface so `TunnelHost` can recover the stale journal before start; there is no standalone `tun recover`. `tun` exits 1 on failure/required restore and 2 on usage errors. One isolated Linux netns normal lifecycle proved normal cleanup, not crash-recovery acceptance; there is no leak capture or long-soak test either.
- **Signed rollout errors:** `E_ROLLOUT_MANIFEST_REJECTED`/`KEY_INVALID`/`VERSION_MISMATCH`/`OPTIONS_INVALID`: check the manifest schema, signature/key id, `--public-key`, runtime-id/version and options; do not bypass verification. `E_ROLLOUT_BOOTSTRAP_UNHEALTHY`/`E_ROLLOUT_BOOTSTRAP_START_FAILED`: the release stays recorded active; fix the service and rerun `rollout bootstrap`. There is no bootstrap transaction journal, so `rollout recover` is a no-op in this case. `rollout status --json` reports the ledger without calling systemd. For an upgrade/rollback exit 1 with `status=rolledBack`, the old release was restored and healthy; `rollbackFailed` needs investigation. Preserve `state.json`, `transaction.json`, and backups. No live Linux/systemd rollout is verified here.
- **Password visibility:** `tun --password` does not print the value, but it is visible in process argv/process listings; prefer the profile environment variable.

## If the problem remains

Check whether you are using the slices recorded in [Verification status](verification.md), rather than expecting a complete v1.0. There is no official release support channel. Rollback exists only for signed Linux server rollouts, not source builds or desktop installs. If validation says a capability is only planned or a library slice, the correct conclusion is that it is unavailable, not that an undocumented flag can force it on.

---

[简体中文](../zh-CN/troubleshooting.md) · [English](troubleshooting.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 slice evidence (Chinese)](../dev/evidence/m6-m7-slices-zh.md) · [Latest progress evidence (Chinese)](../dev/evidence/plan-progress-2026-12-25-zh.md)