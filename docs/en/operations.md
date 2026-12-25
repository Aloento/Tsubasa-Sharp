# Operations & Troubleshooting

**English** | [简体中文](../zh-CN/operations.md) · [Project README](../../README.md)

Tsubasa-Sharp leaves OS service management, firewall rules, DNS, and release signing to you and your platform. This page covers day-two checks, upgrades and rollback, uninstall, recovery from interrupted network changes, and common questions. For every option and exit code, see [CLI Reference](cli.md); for schema and paths, see [Configuration](configuration.md).

## First checks

1. **Is the process recent and healthy?** `tsubasa-sharp version` reports the binary version and build information. `tsubasa-sharp status --json` reads the state file written by `serve`: `running` requires a fresh heartbeat (about every five seconds; data older than about 30 seconds is `unknown`), pid/start-time agreement, and a valid schema. It always exits 0 when it produced a report, including `unknown`; use the OS service manager for the actual process state. On Linux run `systemctl status tsubasa-sharp.service` and `journalctl -u tsubasa-sharp.service`. On Windows use `Get-ScheduledTask -TaskName 'Tsubasa-Sharp Server'` and Task Scheduler, not `Get-Service`: the Windows server is a per-user background Scheduled Task with an AtLogOn trigger, not a Windows Service.
2. **Run offline preflight.** `tsubasa-sharp doctor [--json]` checks the runtime, executable footprint, and cryptographic self-tests. Add `--profile PATH` to validate a profile schema or `--listen HOST:PORT` for a local bind preflight. It is offline and read-only: it does not check the remote server, firewall, clock skew, system proxy, routes, or DNS, and `notRun`/`skipped` entries are not passes. Exit 1 means an executed check failed; exit 2 is a usage error.
3. **Separate the layers.** Client startup errors (profile, password variable, local port) differ from path failures (wrong server address, blocked UDP, mismatched password or obfuscation settings) and application failures (destination refused, DNS failure, unsupported protocol through the local proxy).

## Common symptoms

| Symptom | What to check |
| --- | --- |
| `serve` exits immediately or status says `unknown` | Read stderr in the foreground. Check JSON syntax and strict fields, whether `serve` accepts the tuning (it requires `fecGeneration 16`, `fecRepairs 0`, `harq false`, `reorder false`; otherwise `E_SERVE_PROFILE_UNSUPPORTED`), port permission/conflict, and write access to the state and runtime directories |
| Windows task exists but server is not reachable | The task starts at sign-in of its owning user and may not be running before that; start it with `Start-ScheduledTask`. Confirm the action, config path, working directory, and that the executable exists. Check UDP firewall rules |
| Linux unit is stopped or disabled | `systemctl status tsubasa-sharp.service`; inspect `systemctl cat` and journal. The one-click Linux installer enables and starts the unit. A manual `install.sh` leaves it alone; follow [Server](server.md) to bootstrap/enable it |
| Client starts but no traffic flows | Use the same password and obfs settings on both ends. Verify the advertised host and port from outside, allow UDP and port 443 (or your chosen port), and check that the relay is bound to the intended address. `doctor` cannot test this |
| Browser or app ignores the tunnel | Check capture mode. The desktop GUI offers no TUN; its system proxy only affects apps that honor system proxy settings. QUIC/HTTP3 or apps with their own proxy settings may bypass it. Use a CLI proxy explicitly or configure the app |
| Local connection refused or port busy | The local listener binds `127.0.0.1:1080` by default; pick another `--listen` port. The listener is intentionally unauthenticated: keep it on loopback |
| Proxy connects but the target times out | The local listener forwards TCP through the relay (plus a limited HTTP/1.x request mode). A target that requires UDP is not reachable through SOCKS5; TUN's UDP extension is separate. Check relay DNS resolution and the target itself |
| TUN refuses to start | Run with required privileges (root or the needed network capability on Linux; administrator on Windows) and install Wintun for Windows. Review rejected rule types: only the narrow IPv4 rule subset is accepted; DIRECT needs a socket protector. Keep using the same journal and interface after an interruption |
| Routes or DNS are wrong after a TUN crash | Do not delete a pending journal or hand-edit routes first. Rerun the TUN command with the same journal/interface so `TunnelHost` can complete its recorded restore, then inspect routes and resolver configuration. Have out-of-band access. A pending journal is a recovery artifact, not a log |
| System proxy points at a dead local port | Relaunch the GUI and open Settings so system-proxy recovery can run; if the app's applied settings were overwritten by another program it leaves them alone. Restore the original proxy settings in your OS network settings if recovery cannot run. A corrupt or foreign ledger is preserved rather than overwritten |
| `missing password` | The client reads only the environment variable named by the profile or an explicit `--password`; it does not fall back to a default variable. Export it in the same terminal/profile environment as the process. The GUI keeps a password in memory for that session only |
| `update check` fails | No feed URL is built in; pass `--feed` or set `TSUBASA_UPDATE_FEED`. The feed must use HTTPS. Without trust options the CLI uses only the embedded demo key; pin the release key out of band with both `--public-key FILE --key-id ID` (or the paired environment variables), matching the key id that signed the feed. `update download` stages a verified file only; intentionally there is no install/execute handoff |
| Linux `upgrade` refuses | Supply the trusted public key at `/etc/tsubasa-sharp/release-public.pem` or `--public-key` and the matching key id. The manifest must be newer SemVer and its artifact/hash must match. If an operation was interrupted, inspect `rollout status` and run `rollout recover` before deleting anything |

## Logs, state, and privacy

The CLI writes human logs and errors to stderr; structured JSON is emitted only for commands with `--json` or the `socks5 --control` NDJSON stream on stdout. Do not parse stdout for log messages. Set `TSUBASA_DEBUG=1` only while diagnosing a failure; stack traces and upstream errors may include private addresses. Never publish passwords, share URIs, QR images, server configs, private keys, or item-level logs without review.

Useful inspection points are the state file (`--state-file`, default printed by the installer), server config (`--config`), TUN journal (`--journal`), and the platform service logs. The server's state heartbeat proves a process wrote recent data; it does not prove that a client can reach it or that forwarding works. TUN journal and the desktop system-proxy ledger hold recovery data and should be deleted only after the corresponding network configuration is restored. The server never logs the tunnel password.

## Upgrade, rollback, and recovery

### Linux server

The supported signed workflow uses `upgrade --manifest <manifest> --artifact-dir <directory>`. It verifies the ECDSA P-256 manifest with your public key and checks the archive hash before extracting; it requires a newer SemVer, saves the active payload and ledger, switches releases, restarts systemd, and health-checks the unit. Failure triggers automatic rollback. Only one previous release is retained; `rollback` consumes it. A fresh `rollout bootstrap` has no previous release. `rollout recover` retries an interrupted journal. Upgrades do not migrate or back up configuration, runtime state, or other data, and never generate, rotate, or revoke keys. Back up `/etc/tsubasa-sharp` and custom config yourself.

### Windows, macOS, desktop, mobile, and CLI

- **Windows server:** install a newer server archive or wrapper for the owning user. It replaces files and re-registers the per-user Scheduled Task; configuration is not migrated automatically. Re-run `setup server` only if you intend to create a new configuration and password.
- **macOS server CLI:** replace the CLI binary from a newer archive. There is no launchd service, background rollout, or server installer.
- **Desktop:** install a newer desktop archive/installer. There is no wired auto-update or installer handoff. Quit the app first and keep your own backup of profiles; a profile contains no password.
- **Android:** install a newer APK signed with the same release key through the normal installer. If the signing key changed, Android rejects it as an update; uninstall the old app (which removes its app data) after backing up what you need, then install the new one. The VPN tunnel engine is not validated on physical devices in this repository's checks.
- **iOS:** the IPA is a UI-only build without a tunnel engine. Re-sign and sideload again to replace it. No App Store or TestFlight update path is provided.
- **CLI:** replace the executable from a newer archive. `update check`/`update download` only verify and stage downloads under their staging directory; they never install or execute them in this release.

For any manual upgrade, verify checksums from the release page and keep a copy of the previous working artifact. Package signing is not universal: Windows builds may be unsigned and macOS builds ad-hoc signed, so SmartScreen or Gatekeeper may warn. The release workflow handles artifact assembly for tagged builds; see [Development](development.md).

## Uninstall and cleanup

### Linux server

Run `sudo /usr/local/lib/tsubasa-sharp/uninstall.sh` (the path installed by `install.sh`). It stops and disables the unit when systemd is available, removes the unit and managed links/payloads, and keeps `/etc/tsubasa-sharp` by default. Pass `--purge` to remove the default config directory; rollout state under `/var/lib/tsubasa-sharp/rollout` is never removed by the uninstaller. Runtime files under `/run/tsubasa-sharp` are managed by systemd. Custom config paths, firewall rules, `--uri-file` output, `--qr-png` images, and copied share URIs are outside the uninstaller and must be removed separately.

### Windows server and desktop

Run `uninstall-server.ps1` from the archive or installed location (or the wrapper's uninstall entry) to remove the per-user Scheduled Task `Tsubasa-Sharp Server` and server files. Stop the task before manual file removal. Remove the server config and any exported URIs/QR images separately; the task uninstaller does not remove firewall rules you added. Use the desktop uninstaller (or Apps & Features) for the desktop app and its bundled CLI; it does not remove the server. Desktop and server installations are independent.

### Desktop, mobile, and CLI data

Desktop uninstallers remove installed programs and usually leave local data; confirm each bundle's prompts. The desktop profile store is under the platform local application data directory in `TsubasaSharp/profiles` (`%LOCALAPPDATA%\TsubasaSharp` on Windows, `~/.local/share/TsubasaSharp` or `$XDG_DATA_HOME/TsubasaSharp` on Linux). Inspect and back up profiles before deleting the data root. Remove `system-proxy-ledger.json` only after confirming the OS proxy no longer points at this app; a pending `tunnel-host.journal.json` should be kept until routes/DNS are restored. Android app data, including profiles and the VPN permission, is removed when you uninstall the app. Uninstalling the app does not remove any server-side data or rule datasets.

Passwords that existed only in app memory disappear at exit. An environment variable such as `TSUBASA_PASSWORD` persists separately in your shell or profile. Credentials embedded in share URIs are not revoked by uninstalling a client: change the server password (regenerate the config), update all legitimate clients, and discard old share material. There is no built-in account system, session revocation list, or key-rotation command.

## Frequently asked questions

**Is there a Windows Service or a Linux service?** On Linux the packaged unit is a systemd service. On Windows the server is a per-user Scheduled Task triggered at sign-on, not a Windows Service, and does not run before that user signs in. macOS has only a CLI archive.

**Does the desktop GUI support TUN?** No. The GUI offers None and System proxy capture. Use the privileged CLI `tun` for IPv4 TUN capture on Linux and Windows; macOS TUN is not implemented.

**Can I use the local proxy for UDP?** No. The local mixed listener supports SOCKS5 CONNECT over TCP and a limited HTTP proxy mode. Proxied UDP is available only through the relay/TUN UDP extension.

**Can I import a Clash/Mihomo/sing-box subscription?** No. Tsubasa-Sharp uses its own strict client profile and share URI formats. It does not parse third-party configuration files, and it does not provide a generic TCP/TLS fallback if UDP is blocked.

**Is Android/iOS a working VPN client?** Android has a production VpnService data-plane engine that asks for system VPN consent; it has not been validated on physical hardware in this repository's setup. The iOS IPA is a UI-only build with no Network Extension and cannot establish a VPN.

**Why are my FEC/HARQ/reorder settings ignored by the proxy?** The `socks5`, `relay`, and `tun` stream paths use plain v2 stream delivery over UDP. Outer FEC/HARQ/reorder apply only to the direct `client`/`server` UDP path at their supported settings; `serve` accepts only the baseline relay tuning. They are not a general latency fix.

**What if I forget the server password?** It is stored in the server config; read it from `server.json` as its owner. Client profiles contain no password, so retrieve it from a secure share URI or re-enter it. If it leaked, regenerate with `setup server --force` and reissue client configuration; the old password stops working when the server restarts with the new config.

**Does it log or phone home?** No telemetry or cloud sync is built in. The server can observe target addresses, DNS names it resolves, timing, and volume, as described in [Security & Privacy](security.md). The client stores local profiles and preferences only.

**Where is the full compatibility list?** See [Protocol](protocol.md) and [Client](client.md). Fake-TCP, carrier selection, look-alike traffic shaping, and padding are library work not wired into the shipping data path. This documentation describes what is available today, without promising every library capability as a product feature.
