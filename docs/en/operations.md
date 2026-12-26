# Operations & Troubleshooting

**English** | [简体中文](../zh-CN/operations.md) · [Project README](../../README.md)

Use the service manager for process lifecycle, `status` for local heartbeat evidence, and `doctor` for offline preflight. None of these proves that an internet destination is reachable through the tunnel. Start diagnosis with the executable version, the exact error code, and whether failure happens during elevation, carrier setup, handshake, capture, or data flow.

## First checks

```sh
tsubasa-sharp version --json
tsubasa-sharp doctor --json
tsubasa-sharp doctor --profile /path/to/profile.json --json
tsubasa-sharp doctor --recovery --json
tsubasa-sharp status --json
```

`doctor` performs offline runtime/executable checks and embedded Argon2id, X25519 and AES-256-GCM self-tests. Optional profile, listener and recovery-artifact checks are opt-in. It does not read a profile's password variable, contact the remote server, inspect systemd, modify routes, or perform privileged TUN checks. `--recovery` adds a read-only check of a local tunnel journal and system-proxy ledger, described under [TUN recovery](#tun-recovery). Its `NotRun` list is important: not-run checks are not passes and `complete` is always false. A successful `--listen` bind only shows availability at that moment.

For a relay, check configuration syntax and that the advertised host/port is reachable from the client. For a client, check the target endpoint, whether UDP or TCP-looking fake-TCP traffic is admitted along the path, and whether the client and relay share the same password and applicable tuning. `serve` requires baseline tuning `16/0/false/false`; relay sessions do not use outer FEC/HARQ/reorder. `socks5` ignores profile FEC fields with a warning. Direct `client`/`server` sessions must match each other's FEC/HARQ/reorder and obfuscation. A mismatched carrier policy or a blocked carrier normally appears as handshake timeout.

## Service state and status

`serve` writes the state sidecar after binding successfully, updates it every five seconds, and replaces it with stopped state on clean shutdown. Default paths: Linux `/run/tsubasa-sharp/status.json` for the unit; Windows service under `%ProgramData%\Tsubasa-Sharp\server\state\status.json`; manually run Mac/Linux/Windows commands use the platform-default state path unless `--state-file` overrides it. The status reader must receive the same path via `--state-file`.

`tsubasa-sharp status --json` reports `running`, `stopped`, or `unknown` and always exits `0` when it can produce a report. A running heartbeat must be no older than 30 seconds (a five-second future tolerance applies). It also checks PID/process start identity when available and validates schema `tsubasa-sharp.service-state` version 1. Missing, stale, invalid, unreadable, or contradictory evidence becomes `unknown`, never a guessed `running`. `health` is `unknown` in the local heartbeat; this is local process evidence, not a remote reachability check.

- **Windows service:** installed as LocalSystem auto-start `TsubasaSharpServer`, displayed as `Tsubasa-Sharp Server`. Inspect with `Get-Service TsubasaSharpServer`, control with `Start-Service`, `Stop-Service`, `Restart-Service`, or `sc.exe`. The service executable uses `serve --windows-service`; do not run that mode as a normal console command. `serve.log` is written beside the state file. Console `serve` needs no administrator rights for unprivileged ports; installed service files under ProgramData are protected.
- **Linux systemd:** `systemctl status tsubasa-sharp.service`, `sudo journalctl -u tsubasa-sharp.service -f`, and `sudo systemctl restart tsubasa-sharp.service`. The unit uses `Restart=on-failure`, five-second restart delay, 15-second stop timeout, `RuntimeDirectory=tsubasa-sharp` and root UID with a bounded capability set. `CAP_NET_BIND_SERVICE`, `CAP_NET_RAW`, `CAP_NET_ADMIN` and `AF_NETLINK` support low ports and fake-TCP; filesystem restrictions keep `/etc` and `/usr` read-only. Logs go to the journal. Do not add `User=` without also changing config ownership and granting the needed carrier capabilities.
- **macOS and manual runs:** run `serve` under your own supervisor or terminal. There is no packaged launchd unit. A clean Ctrl+C/SIGINT shutdown records stopped state. A process killed hard cannot update the state; status becomes stale/unknown after 30 seconds.

If `status` is `unknown`, check whether the process or service is alive and whether the state file is being written. Do not treat a stale file as success and do not hand-edit it as a fix. Check service logs and rerun with a writable state path or correct service account. Windows service startup writes service-specific `serve.log` diagnostics next to state; a failure before running state leaves Service Control Manager evidence and the log rather than a fabricated heartbeat.

## TUN recovery

To inspect local recovery artifacts without changing them, run `tsubasa-sharp doctor --recovery [--data-dir PATH] [--json]`. `--data-dir` implies `--recovery` and checks that directory instead of the default resolved from the user data directory (honoring `TSUBASA_ELEVATION_DATA_DIR` when present, unless `--data-dir` is explicit). The added check has ID `recovery`; its data reports `dataDirectory` and the states of `tunnelJournal` and `systemProxyLedger` as `absent`, `present`, `corrupt` or `unreadable`. It never returns file contents. Neither file present passes. A valid pending journal or ledger returns `E_DOCTOR_RECOVERY_PENDING`; this can be normal during live capture, so stop capture and run the check again. Corrupt files return `E_DOCTOR_RECOVERY_CORRUPT`, unreadable files `E_DOCTOR_RECOVERY_UNREADABLE`, and a directory that cannot be resolved `E_DOCTOR_RECOVERY_DATA_DIRECTORY`. The check creates no directories or locks, never restores or deletes anything, and does not inspect live OS routes, DNS, proxy settings or file ownership. It is preflight evidence only; use the restoration steps below when a pending artifact remains after a clean stop. Without `--recovery`, the doctor report is unchanged.

`tun` owns a virtual interface, routes, resolver configuration and, on Linux, optional `/etc/resolv.conf` changes. Before mutating networking it writes a recovery journal; clean shutdown restores the previous state and removes it. Default journal: `<LocalApplicationData>/TsubasaSharp/tunnel-host.journal.json` (`%LOCALAPPDATA%\TsubasaSharp` on Windows, typical `~/.local/share/TsubasaSharp` on Linux; the elevated desktop child gets the invoking user directory through `TSUBASA_ELEVATION_DATA_DIR`). `--journal PATH` overrides it. The journal is schema `tsubasa.tunnel-host.journal` version 2, accepts version 1 as IPv6-disabled, is at most 1 MiB, and includes IPv4 plus optional IPv6 restore state.

If a session ends badly, `tun` may report `E_TUN_RESTORE_PENDING` or an incomplete stop (`E_TUN_STOP_FAILED`). The journal remains the source of truth. Preserve it and the same interface name; do not start a second capture or delete the journal before restoration succeeds.

1. Stop the affected tunnel client and avoid changing routes/DNS by hand unless necessary. Note its error code and interface. Do not run two TUN hosts with the same journal or device.
2. Rerun the elevated `tun` command with the **same journal and interface** (`--journal PATH --interface NAME`) using the appropriate profile (or let the desktop GUI start the same capture and perform recovery). Recovery needs the platform tools that made the original changes: `iproute2`/`resolvectl` or `resolvconf` on Linux, Wintun/Windows networking on Windows, `ifconfig`/`route`/`networksetup` on macOS.
3. After restore succeeds, verify routes and DNS with OS tools before removing anything. Only then delete a leftover journal if the tool does not remove it. If recovery cannot run, preserve the journal and use console access to restore networking or reboot into a safe environment; do not edit its JSON.

On a normal stop, confirm virtual routes are gone before assuming traffic bypasses the tunnel. There is no kill switch; if cleanup fails, packets may follow broken routes or leak through other interfaces depending on OS policy. A missing helper is not a recovery failure: restore the packaged `gvisor-helper` beside the executable, set `TSUBASA_GVISOR_HELPER`/`--gvisor-helper PATH`, or explicitly select `--netstack managed`. The app does not silently fall back.

Common TUN errors:

| Code | Meaning and next check |
| --- | --- |
| `E_TUN_GVISOR_HELPER` | Default TCP helper not found/unstartable. Keep packaged helper next to the app or use managed explicitly. |
| `E_TUN_RULES_UNREADABLE`, `E_TUN_RULES_INVALID`, `E_TUN_RULES_UNSUPPORTED` | Rules file missing/unreadable, malformed, or uses unsupported forms such as DIRECT/IP/port/process/regex. In `--ipv6` mode, non-MATCH domain rules with action `PROXY` are also refused. Reduce the rule file to the documented subset. |
| `E_TUN_RULE_DATA_INVALID` | Rule manifest/data failed validation or hash checks. Restore bundled data rather than editing counts/hashes. |
| `E_TUN_RELAY_ADDRESS`, `E_TUN_OPTIONS_INVALID` | Relay address could not be resolved/used or option combination invalid (for example IPv6 requirements or invalid DNS endpoint/MTU). |
| `E_TUN_RESTORE_PENDING`, `E_TUN_STOP_FAILED` | Previous network state is still pending restoration or stop failed. Follow the recovery steps above. |

Windows TUN needs Wintun, elevation, and working adapter creation; the package includes `wintun.dll` and adapter creation defaults on in the GUI. To use a specific DLL or existing adapter inspect the Settings Wintun fields or CLI `--wintun-dll` and `--create-adapter`. Linux needs `iproute2`, root or `CAP_NET_ADMIN`, a working DNS backend and (for direct bypass rules) `CAP_NET_RAW`. macOS uses `utun` and elevation or networking entitlement. If privileged TUN appears to start but traffic fails, inspect host route/DNS state, helper startup errors, and the selected carrier; route mutation itself has unit/mock coverage rather than live validation here.

## System proxy control

The desktop app and CLI share `system-proxy-ledger.json`. `socks5 --system-proxy` applies a ledger after its listener/session is ready; `--system-proxy-data-dir DIR` isolates its ledger like CLI `--data-dir` for standalone system-proxy commands. Standalone `system-proxy enable --endpoint HOST:PORT` leaves the OS proxy applied after it exits, so run `disable`/`recover` or the matching desktop restore. The listener must still be running for proxy traffic to work.

Recovery follows three safe cases: restore when OS settings still match the applied record; drop the ledger when settings already equal the original; leave newer user settings untouched when they differ. A corrupt or foreign ledger is preserved and reported as an error rather than cached data overwriting the user's configuration. Unsupported backends or unavailable platform roles produce a report; Windows covers WinINet HTTP/HTTPS roles, while macOS/GNOME use their backends where present. Applications that ignore system proxy, most UDP, and protocols the backend does not cover bypass this capture. If proxy settings point to a dead port, disable or recover through the tool or restore manually using the reported error context.

## Upgrading and recovery

### Linux signed rollout

Use signed rollout commands, not a rerun of the bootstrap installer, to update a Linux server. Supply a matching signed manifest, archive and trusted public key. See [Server](server.md#upgrading-and-rollback) for verification and backup steps. Typical operator sequence:

```sh
sudo tsubasa-sharp upgrade --manifest /path/to/release-<version>.json --artifact-dir /path/to/artifacts
sudo tsubasa-sharp rollout status --json
sudo tsubasa-sharp rollback
sudo tsubasa-sharp rollout recover
```

A failed or interrupted switch triggers automatic restore when possible. Exit `1` with `rolledBack` means the new release did not stay active and the previous one was restored; `rollbackFailed` means automatic recovery could not finish and the transaction journal remains. `rollout recover` retries from that journal and is safe to repeat; with no pending transaction it makes no changes. `rollback` uses the single previous verified backup retained by the last upgrade and consumes it, so a second rollback is unavailable. Preserve `/var/lib/tsubasa-sharp/rollout/state.json`, `transaction.json` and backups. `rollout status` reads the ledger without calling systemd; cross-check with `systemctl status` and the health state file. Initial bootstrap failures surface as `E_ROLLOUT_BOOTSTRAP_START_FAILED` or `E_ROLLOUT_BOOTSTRAP_UNHEALTHY`; check unit logs and health state before retrying. The Linux/systemd package and rollout lifecycle have not been verified live in this repository; validate on a staging host before production.

Windows updates use a newer release's server installer, which preserves existing `server.json` and restarts the service. macOS CLI updates replace the supervised executable while stopped. Keep the previous archive for manual rollback. Never downgrade by deleting the rollout ledger; a signed upgrade to a newer version is the supported forward path.

### Client updates

Desktop and CLI archives are updated by installing a newer verified release; there is no automatic installation. The desktop **Settings → Updates** card checks on explicit click, using the stable official feed unless `TSUBASA_UPDATE_FEED`/`TSUBASA_UPDATE_CHANNEL` overrides it. Non-stable channels require an explicit feed. It verifies signed metadata and the archive digest, commits staging transactionally, and displays the staged path with **Open folder**. It does not execute the archive or replace the app. No feed URL is hardcoded for the CLI: supply `--feed` or `TSUBASA_UPDATE_FEED`. Android and iOS have no update UI, and no mobile release is discoverable through the desktop update staging card.

## Update verification

Both feed formats require HTTPS, enforce bounded redirects that never downgrade to HTTP, and verify an ECDSA P-256 signature and schema before trusting notes, versions or asset URLs. Feed JSON limits are 256 KiB, 128 assets, 16 KiB release notes and 256-character asset paths; downloads are limited to 512 MiB and a bounded redirect count (default five). Asset size and SHA-256 must match the signed feed before atomic staging commit. A staged archive is never executed or installed by the client staging libraries. Concurrent download commands use separate slots; staging state is committed via `state.json`, and cleanup of superseded files is best-effort.

The desktop app trusts only embedded demo key ID `tsubasa-demo-2026` (the default demo anchor) and provides no custom key field. It does not accept arbitrary update URLs beyond the documented feed override or use a feed's key ID to replace trust. The official feed published by a workflow without release signing secrets is typically signed with a fresh ephemeral demo key, which the built-in demo trust anchor will not accept. Do not disable verification to work around this: configure stable release signing, or use CLI `--public-key FILE --key-id ID` (or both `TSUBASA_UPDATE_PUBLIC_KEY` and `TSUBASA_UPDATE_KEY_ID`) with the matching release public key and key ID. A key ID alone is insufficient; the CLI uses embedded demo trust unless both are supplied. `SIGNING.txt` and `release-signing-public.pem` identify the trust material for a release bundle.

`update check` exit `0` covers `upToDate`, `available` and `noReleaseForPlatform`; `download` exit `0` covers `staged`, `upToDate` and `noReleaseForPlatform`. Errors/cancel are `1`, usage `2`. `stagedPath` is present only when a file was staged. See the [CLI Reference](cli.md#updates) and [update feed contract](../../packaging/UPDATE-CONTRACT.md) for field-level details; the relative link resolves inside the repository documentation tree.

## Credentials, logs and cleanup

To rotate a relay password, stop the service, generate a new owner-only `server.json` or replace its `password` privately, start and confirm the heartbeat, then redistribute a new share URI out of band. Restart is required; running servers do not hot-reload config. Old clients fail authentication. There is no account database to revoke individually. Do not reuse the old URI/QR; delete old secret files and shell history containing it where practical. Server logs and client diagnostics don't print passwords by design, but can reveal endpoints, destination names and timing. Redact before sharing. Full server uninstall removes the service/files but typically keeps configuration unless purged; remove secret backups and config deliberately. Desktop uninstallers may leave user profiles, capture settings and journals; keep a pending tunnel journal until routes/DNS recover, and remove the system-proxy ledger only after proxy settings no longer point at the app.

## Known failure patterns

| Symptom | Check |
| --- | --- |
| TLS handshake or session timeout | Password mismatch, endpoint/firewall, wrong obfuscation, mismatched carrier, upstream peer lacking CapPq under `require`. |
| `E_TRANSPORT_UNSUPPORTED` | fake-TCP requested on Windows arm64, macOS, mobile unsupported path, or bad IPv6 endpoint; choose UDP where appropriate. |
| Fake-TCP bind/probe failure | Linux raw socket capabilities and iptables/nftables RST suppression; Windows x64 Administrator and WinDivert files beside executable. Auto mode should still retain UDP. |
| Look fails | Must be UDP, no obfs/fake-TCP, valid reachable `lookSite`, valid shape file; no TCP/TLS fallback. Check non-Look traffic forwarding separately. |
| TUN helper failure | Missing `gvisor-helper` or invalid helper path; verify architecture/RID, executable permission and adjacent files. Managed is opt-in. |
| TUN IPv6 fails | Host must support IPv6 setup; default address/prefix/DNS must be valid; layer 3 requires its own IPv6 client flag; fake-IP must be off. In normal `--ipv6` TUN, remove non-MATCH domain rules whose action is `PROXY`; non-MATCH `REJECT` affects only DNS answers. |
| Mobile tunnel unavailable | Android needs VPN consent and is not hardware-validated here. iOS release IPA lacks usable extension signing on a stock device; re-sign both targets with paid-team profiles. |
| Upstream stream/relay mismatch | Upstream interoperability is only established for base v2 UDP datagrams with matching settings. Local TSMS/1, Look, Layer 3, relay extension and multipath are not upstream protocols. |

For security implications and report handling, see [Security & Privacy](security.md).