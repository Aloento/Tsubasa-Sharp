# Operations & Troubleshooting

**English** | [简体中文](../zh-CN/operations.md) · [Project README](../../README.md)

Tsubasa-Sharp leaves service management, firewall rules, DNS, and release signing to the operator and platform. This page covers health checks, recovery, upgrades, uninstall, and common failures. Options live in [CLI Reference](cli.md); schemas and paths in [Configuration](configuration.md).

## First checks

1. **Confirm the binary and offline prerequisites.** `tsubasa-sharp version --json`; `tsubasa-sharp doctor --json`; add `--profile PATH` to validate a profile/carrier and `--listen HOST:PORT --transport udp|tcp` to check a local listener. `doctor` is offline and read-only: it does not test the remote endpoint, firewall, clock skew, routes, or DNS. Entries in `notRun` are not passes. Exit 1 is a failed check, 2 a usage error. For a read-only local check of pending recovery files, add `--recovery [--data-dir PATH]`; it validates only the TUN journal and system-proxy ledger files and never restores or verifies live OS state.
2. **Read service state.** `tsubasa-sharp status --json` reads the state file written by `serve` (see [Service state and status](#service-state-and-status)). It reports `unknown` when the file is missing, stale, or invalid; it always exits 0 when it produced a report. Cross-check with systemd or Task Scheduler.
3. **Separate the layers.** Profile/password/local-port errors are client startup failures. Handshake failure or silence points at the relay address, blocked carrier traffic, clock skew, or mismatched password/obfuscation/carrier. Successful connection but failing requests points at relay DNS, target reachability, or a protocol the local proxy does not handle.

## Service state and status

`serve` writes a JSON state file atomically: running records include pid, process start time, listen address, and a heartbeat refreshed about every 5 seconds; a clean stop records `stopped`. `status` requires schema `tsubasa-sharp.service-state` version 1, a fresh heartbeat (older than about 30 seconds is `unknown`), and agreement between pid and start time. Default state paths: `/run/tsubasa-sharp/status.json` on Linux, `%ProgramData%\TsubasaSharp\status.json` on Windows, and `/Library/Application Support/TsubasaSharp/status.json` on macOS; `serve --state-file` or `status --state-file` overrides the path.

- **Linux:** `systemctl status tsubasa-sharp.service`, `systemctl cat tsubasa-sharp.service`, and `journalctl -u tsubasa-sharp.service`. The packaged unit runs as root with `ProtectSystem=strict` and only `CAP_NET_BIND_SERVICE`; it is not socket-activated. `SIGTERM` lets `serve` record `stopped`.
- **Windows:** the server is a per-user Scheduled Task named `Tsubasa-Sharp Server` with an AtLogOn trigger, **not** a Windows Service. Use `Get-ScheduledTask -TaskName 'Tsubasa-Sharp Server'` and `Start-ScheduledTask`, not `Get-Service`. It does not run before that user signs in.
- **macOS:** there is a CLI archive only: no launchd service, background rollout, or server installer. Run it under your own supervision.

A fresh heartbeat shows a process is writing state; it does not prove a client can reach it or that forwarding works. `serve` transport `auto` binds UDP and fake-TCP on the same port only for an IPv4 listen when the runtime probe succeeds, otherwise logs why and stays on UDP. `E_TRANSPORT_UNSUPPORTED` means an explicit unsupported carrier/IPv6 combination; `E_TRANSPORT_BIND_FAILED` means a listener could not bind. Check those stderr messages before changing firewall rules.

## Common symptoms

| Symptom | What to check |
| --- | --- |
| `serve` exits immediately or status is `unknown` | Run in the foreground and read stderr. Validate strict JSON, the relay tuning baseline (`fecGeneration 16`, `fecRepairs 0`, `harq false`, `reorder false`), port permission/conflict, and write access to state/runtime paths. `E_SERVE_PROFILE_UNSUPPORTED` means tuning differs from that baseline. |
| Windows task exists but server is unreachable | The task starts at sign-in of its owning user; start it with `Start-ScheduledTask`. Check the executable/config path, working directory, and host firewall rules for the chosen port and carrier. |
| Linux unit is stopped or disabled | Use `systemctl status` and `journalctl`; inspect `systemctl cat`. The one-click installer enables and starts the unit; a manual `install.sh` with no service arguments does not. |
| Client starts but no traffic flows | Match password and `--obfs` on both ends. Check clock skew (handshake accepts about ±120 s). Confirm the advertised address/port is reachable and the relay listener is intended. For explicit fake-TCP, check `doctor --profile` (`fakeTcp`, `fakeTcpDetail`), Linux x64/arm64, IPv4 endpoint, CAP_NET_RAW/CAP_NET_ADMIN, and the port's RST-suppression rule. Auto stays on UDP when fake-TCP is unavailable. `doctor` cannot test the path. |
| Fake-TCP works on the server but not the client (or vice versa) | Both ends must support the chosen carrier. Fake-TCP is Linux x64/arm64 only and IPv4 only; auto clients still try UDP. There is no live switch after a session is established. On the server, `auto` with unavailable prerequisites warns and uses UDP only. TUN with fake-TCP also needs `RelayBypassAddresses`; that combination is not runtime-validated. |
| Browser or app ignores the tunnel | In desktop Settings confirm Capture mode. TUN is the fresh-install default; System proxy affects only apps honoring OS proxy settings; None captures nothing. Capture settings are persisted on Save and applied on the next Start/restart. QUIC/HTTP3 or apps with their own proxy settings can bypass the system proxy. TUN requires elevation; use the Restart as administrator prompt if shown. Review whether the app honors the system proxy or needs CLI proxy settings. |
| Local connection refused or port busy | `socks5` defaults to `127.0.0.1:1080`; choose another `--listen` port. The local listener is unauthenticated: keep it on loopback. |
| Proxy connects but a target times out | SOCKS5/HTTP local forwarding is TCP (plus single HTTP/1.x requests); it has no SOCKS5 UDP ASSOCIATE. Proxied UDP exists only through the TUN relay extension. Check relay DNS and the target itself. |
| TUN refuses to start | Needs root/CAP_NET_ADMIN on Linux or administrator on Windows. Linux needs `iproute2` plus `resolvectl` (default) or `resolvconf`. Windows needs an existing Wintun adapter plus a compatible driver and `wintun.dll` in the loader path; the GUI cannot pass `--wintun-dll` or `--create-adapter`, so prepare those out of band. `E_TUN_GVISOR_HELPER` means the bundled helper is missing; do not rename it, or choose `--netstack managed` explicitly. Review refused rule types, DIRECT socket-protector requirements, and pending recovery state. macOS has no TUN host. |
| TUN exits or crashes and leaves routes/DNS changed | Follow [TUN recovery](#tun-recovery). Do not delete the journal or hand-edit routes first. |
| IPv6 TUN has no IPv6 connectivity | `--ipv6` (or capture `enableIpv6`) is required; IPv6 DNS servers/bypass addresses also require it. IPv6 turns off fake-IP, resolves real A/AAAA addresses through both direct and proxy DNS tiers, refuses non-MATCH `PROXY` rules, and enforces non-MATCH `REJECT` at DNS only. IPv6 route/DNS installation is Windows/Linux host code with unit/mock coverage only, not live-validated here. Android/iOS stay IPv4 fail-closed. |
| System proxy points at a dead local port | Relaunch the desktop GUI/open Settings so recovery runs. The manager restores from `system-proxy-ledger.json` only when the applied OS settings still match its record; if another program changed them it leaves them alone. If recovery cannot run, restore OS proxy settings manually. A corrupt or foreign ledger is preserved, not overwritten. |
| Profile says password missing | Profiles store only an environment-variable name. Export that variable in the environment of the CLI process (or pass `--password`); a custom name does not fall back to `TSUBASA_PASSWORD`. The GUI keeps its entered password in memory for that session only and passes it to the TUN child through the environment, never a stored profile. |
| CLI `update check` fails | No feed URL is built into the CLI: pass `--feed` or set `TSUBASA_UPDATE_FEED`, using HTTPS. Without trust options only the demo key `tsubasa-demo-2026` is trusted; verify an ephemeral/operator-signed feed with a public key obtained out of band and its matching key id. `download` stages only; there is no install or startup check. Desktop Settings uses the latest official signed feed and the built-in demo trust store by default; `TSUBASA_UPDATE_FEED`/`TSUBASA_UPDATE_CHANNEL` override the default feed and channel, a non-stable channel requires an explicit feed URL, and its localized error is fixed text with no feed contents. A verified staged archive shows its local path and an Open folder action. |
| Linux `upgrade` refuses | Supply the trusted public key (default `/etc/tsubasa-sharp/release-public.pem` or `--public-key`) and matching key id. The manifest must be signed, newer SemVer, and match the artifact hash. After an interruption inspect `rollout status` and run `rollout recover` before deleting anything. |
| iOS cannot start the VPN | The release IPA is ad-hoc signed and cannot activate Network Extensions on a stock device. Tunnel use requires re-signing both the app and `PlugIns/*.appex` with a paid Apple Developer team, the stated App IDs/capabilities, and matching profiles/entitlements. Otherwise only profile management/inspection works. The extension is not runtime-validated. |

## TUN recovery

TUN owns OS routes, DNS, and an interface while it runs. It records the previous state in a recovery journal before making changes and removes it after a clean restore. The default journal is `<LocalAppData>/TsubasaSharp/tunnel-host.journal.json`; `--journal PATH` selects another. Journal schema version 2 includes IPv4 and optional IPv6 state; version 1 journals read as IPv6 off. A start or restore failure can leave `E_TUN_RESTORE_PENDING`. The journal is recovery state, not a log.

If a TUN session is interrupted or route/DNS state looks wrong:

1. Get console/out-of-band access before changing networking. Do not delete the journal, restart the machine expecting cleanup, or hand-edit routes first.
2. Rerun the elevated `tun` command with the **same journal and interface** (`--journal PATH`, `--interface NAME`) so the tunnel host can complete its recorded restore. If the previous run was launched by the desktop GUI, the journal is in the default location; run the bundled CLI elevated with `--journal` pointing there, or let the GUI start TUN again. Keep the same profile and carrier where applicable.
3. After restore succeeds, verify routes and DNS with OS tools before removing anything. Only then delete a leftover journal. If recovery cannot run, use your OS network tools or reboot with console access to restore connectivity, keeping the journal for diagnosis.
4. A missing gVisor helper is `E_TUN_GVISOR_HELPER`; restore the bundled helper next to the executable (or use `--gvisor-helper PATH` with gVisor, or `--netstack managed` explicitly). A failed stop can report `E_TUN_STOP_FAILED`; treat it as needing the same recovery.

On Windows, Wintun is not bundled and the GUI cannot create an adapter or pass a DLL path. Install a trusted Wintun driver, create an adapter if needed, and make `wintun.dll` available in the application directory or via a CLI `--wintun-dll PATH`. Linux needs `iproute2` plus `resolvectl` (default) or `resolvconf`; direct sockets and fake-TCP need additional privileges (`CAP_NET_RAW`). IPv6 uses the same journal and restore path. Real OS mutation and full TUN paths have unit/mock coverage only. The Linux pkexec elevation flow is not locally tested. macOS has no TUN host and offers no TUN elevation. The gVisor helper and managed netstack were not live-validated under an elevated TUN session in this repository.

For System proxy capture, relaunch the GUI so its system-proxy recovery can run. The ledger is `system-proxy-ledger.json` in the desktop data directory; as with the TUN journal, preserve it until restoration succeeds.

To inspect these recovery artifact files without changing them, run `tsubasa-sharp doctor --json --recovery [--data-dir PATH]`. `E_DOCTOR_RECOVERY_PENDING` means a valid journal or ledger is present and may belong to a live capture: stop capture and rerun. `E_DOCTOR_RECOVERY_CORRUPT` and `E_DOCTOR_RECOVERY_UNREADABLE` mean preserve the file for manual recovery. This check is local and read-only; it does not prove whether OS routes, DNS, or proxy settings still point at the tunnel, and it never repairs them.

## Logs, state, and privacy

Human logs and errors go to stderr. Machine-readable output goes to stdout only with `--json` or control-event commands (`socks5 --control`, `tun --control`, NDJSON). Do not parse stdout for logs. Useful inspection points are the state file, server config, TUN journal, capture preferences, system-proxy ledger, and platform service logs. Logs and journals can contain addresses, target names, interface names, and error details; review before sharing. The server never logs the password. The product has no telemetry upload. Never publish passwords, share URIs, QR images, `server.json`, private keys, or unreviewed logs.

## Upgrade, rollback, and recovery

### Linux server

The signed path uses `tsubasa-sharp upgrade --manifest <manifest> --artifact-dir <directory>`. It verifies the ECDSA P-256 manifest with your public key, checks the archive hash before extraction, requires a newer SemVer, saves the active payload/ledger, switches releases, restarts systemd, and health-checks the unit. Failure triggers automatic rollback. Only one previous release is retained; `rollback` consumes it. A fresh `rollout bootstrap` has no previous release. `rollout recover` retries an interrupted journal. Upgrades do not migrate or back up configuration, runtime state, or other data and never rotate keys. Back up `/etc/tsubasa-sharp` and custom configuration yourself.

### Windows, macOS, desktop, mobile, and CLI

- **Windows server:** install a newer archive or wrapper for the owning user. It replaces files and re-registers the per-user Scheduled Task; configuration is not migrated automatically. Re-run setup only if you intend to create a new configuration/password.
- **macOS CLI:** replace the CLI binary from a newer archive. There is no launchd service, background rollout, or server installer.
- **Desktop:** **Settings → Updates** can check the official signed feed (or the environment override) and download a verified desktop archive into staging; it never installs or launches it and has no custom trust-key field. To upgrade, quit the app and install a newer archive/installer manually; back up profiles/preferences first. Installed and released desktop builds carry a matching CLI archive under `cli/` and a gVisor helper; replace the package as a whole.
- **Android:** install a newer APK signed with the same release key through the usual installer. If the signing key changed (for example, a build using an ephemeral demo keystore), Android rejects the update; back up anything you need, uninstall the old app (which removes app data), then install. The VpnService engine is not validated on physical hardware here.
- **iOS:** the IPA is ad-hoc signed and not an App Store/TestFlight deliverable. Re-sign and sideload again to replace it; back up data first. Without paid-team re-signing including the extension, the tunnel cannot activate. The extension has not been runtime-validated.
- **CLI:** replace the executable from a newer archive. `update check`/`update download` verify and stage only; they never install or execute the asset.

Verify checksums from the release page and keep a copy of the previous working artifact. Package signing is not universal: Windows builds may be unsigned and macOS builds ad-hoc signed, so SmartScreen or Gatekeeper may warn. Release signing defaults to an ephemeral demo key unless the operator configures one; verify the release public key out of band for production. See [Development](development.md) for the release pipeline.

## Uninstall and cleanup

### Linux server

Run `sudo /usr/local/lib/tsubasa-sharp/uninstall.sh` (installed by the server package). It stops/disables the unit when systemd is available and removes managed links, release payloads, and the installed uninstaller. It keeps `/etc/tsubasa-sharp` (which holds the password) by default; `--purge` removes that default directory. It never removes the rollout ledger, releases, or backups under `/var/lib/tsubasa-sharp/rollout`. Runtime files under `/run/tsubasa-sharp` are managed by systemd. Custom config paths, firewall rules, `--uri-file` output, `--qr-png` images, and copied share URIs must be removed separately. Desktop Linux installs have their own bundled desktop `uninstall.sh`; it does not remove the server.

### Windows server and desktop

Run `uninstall-server.ps1` from the installed location (or use the wrapper's uninstall entry) to remove the per-user Scheduled Task `Tsubasa-Sharp Server` and server files. Stop the task before manual file removal. The server uninstaller does not remove the config, exported URIs/QR images, or firewall rules you added. Use the desktop uninstaller or Apps & Features for the desktop app and bundled CLI; it does not remove the server. Desktop and server installations are independent.

### Desktop, mobile, and CLI data

Desktop uninstallers remove programs and may leave local data; confirm each bundle's prompts. The desktop profile store is under local app data in `TsubasaSharp/profiles` (`%LOCALAPPDATA%\TsubasaSharp` on Windows, `~/.local/share/TsubasaSharp` or `$XDG_DATA_HOME/TsubasaSharp` on Linux). Inspect and back up profiles before deleting the data root. Remove `system-proxy-ledger.json` only after confirming the OS proxy no longer points at this app; keep a pending `tunnel-host.journal.json` until routes/DNS are restored. Remove `capture.json` with other desktop data if you want fresh capture defaults. Android app data, profiles, and VPN permission are removed when uninstalling the app; iOS app data and its App Group keychain items follow OS reinstall/cleanup rules. Uninstalling a client does not remove server-side data, rule datasets, or change the relay password.

Passwords that existed only in app memory disappear at exit. Environment variables persist separately in shells or profiles. Credentials embedded in share URIs are not revoked by uninstalling: change the server password, update legitimate clients, and discard old share material. There is no built-in account system, session revocation list, or key-rotation command.

## Frequently asked questions

**Does the desktop GUI support TUN?** Yes, on Windows and Linux only. There Settings offers TUN (the fresh-install default), System proxy, and None; TUN requires elevation and, if not elevated, Start fails with an explanation and Settings/Dashboard can offer an OS administrator restart prompt. The GUI exposes a limited set of TUN options: managed-netstack opt-in, IPv6, rules path, and DNS protocol selection (UDP, DoH, or DoT) with the mode-specific endpoint, optional bootstrap IPv4 addresses, and optional TLS server name. These options are saved on Save and applied at the next Start/restart; invalid active encrypted-DNS settings are rejected at Save. Plain TCP DNS, a custom DoT port, rule-manifest loading, and the other advanced CLI flags are CLI-only. macOS has no TUN host: fresh installs default to System proxy, the TUN option is hidden with a note, and stored TUN choices normalize to System proxy.

**Can I use the local proxy for UDP?** No. The local mixed listener supports SOCKS5 CONNECT and limited HTTP proxy requests over TCP. Proxied UDP exists only through the relay/TUN UDP extension.

**Can I import a Clash/Mihomo/sing-box subscription?** No. Profiles and share URIs are Tsubasa-Sharp formats only. There is no embedded third-party core or generic TCP/TLS fallback.

**Is Android/iOS a working VPN client?** Android contains a production VpnService data-plane engine with IPv4 fail-closed behavior; it is not validated on physical hardware here. iOS contains an app extension and tunnel data plane, but the release IPA is ad-hoc signed and cannot activate Network Extensions on a stock device. It requires paid-team re-signing of app and extension and has not been runtime-validated; without that it is profile management/inspection only.

**Why are FEC/HARQ/reorder settings ignored by the proxy?** Relay stream paths (`serve`, `relay`, `socks5`, TUN) use reliable TSMS/1 streams over UDP or fake-TCP and do not apply the outer FEC/HARQ/reorder layer. Those settings belong to the direct `client`/`server` UDP datagram path; `serve` accepts only baseline tuning.

**Can I use fake-TCP on Windows, macOS, mobile, or IPv6?** No. It is Linux x64/arm64 only and IPv4 only. Auto clients stay on UDP where unavailable; explicit fake-TCP fails clearly. Server auto warns and stays UDP when its probe fails.

**What if I forget the server password?** It is in `server.json`; read it as the owner. Client profiles contain no password. If it leaked, regenerate configuration with `setup server --force`, restart the relay, and reissue client configuration; the old password stops working with the new config. There is no account-level rotation API.

**Does it log or phone home?** No telemetry, cloud sync, or analytics are built in. The relay can observe target addresses, DNS names it resolves, timing, and volume. Local profiles, settings, logs, and recovery files persist until removed.

**Where are the compatibility limits?** See [Protocol](protocol.md) and [Client](client.md). Base v2 UDP datagram sessions are compatible with upstream tsubasa only with matching settings; upstream streams, multipath, post-quantum key exchange, and other upstream features are not at parity. Fake-TCP is wired into relay paths but limited to Linux x64/arm64, and Look/UpstreamStreams remain unwired or test-only where noted.
