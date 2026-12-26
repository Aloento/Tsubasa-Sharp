# Server

**English** | [简体中文](../zh-CN/server.md) · [Project README](../../README.md)

The server is the CLI command `serve`: it runs the relay that terminates authenticated client sessions, opens destination connections, and carries TSMS/1 TCP streams plus the authenticated relay UDP datagram extension. The desktop GUI is a client only. The server has no GUI, no web panel, and no user database; a shared password configured in the server file authenticates clients.

Server CLI archives exist for Windows x64/arm64, Linux x64/arm64, and macOS arm64. A server can also be started from source or from the CLI bundled in a desktop archive. See [CLI Reference](cli.md#serve) for the exact syntax and [Configuration](configuration.md#server-configuration) for every field.

## Install

Each release publishes self-contained archives named `tsubasa-sharp-<version>-<rid>.zip` or `.tar.gz`, plus one-click scripts `install-server-en.ps1`, `install-server-zh-CN.ps1`, `install-server-en.sh`, and `install-server-zh-CN.sh`. The CLI is a NativeAOT executable named `tsubasa-sharp` (`tsubasa-sharp.exe` on Windows). Verify the archive and `SHA256SUMS` before running anything; read `SIGNING.txt` for the signing status of that release. On Linux, `install.sh` verifies and seeds `gvisor-helper` next to the CLI for `tun`; `serve` does not use it.

### Windows: per-user Scheduled Task

Run the English or Simplified Chinese Windows installer script from an elevated or user PowerShell as directed by its help. It verifies the checksum, copies the server under `%LOCALAPPDATA%\Programs\Tsubasa-Sharp\server` by default, and registers the per-user Scheduled Task **Tsubasa-Sharp Server** that runs the server at sign-in. It does not register a Windows SCM service and does not create firewall rules. The same archive has `install-server.ps1` for an offline or manual install with options to skip the task or the initial start.

The generated `server.json` lives with the server installation by default and contains the shared password. Treat it as a credential. If the machine has multiple interactive users, each user installs and runs their own server; the port can only be bound by one process at a time. Use Task Scheduler or the Task Scheduler logs to confirm the task is running. The Windows uninstaller removes only known Tsubasa-Sharp-owned files and preserves unrelated files in the install directory.

### Linux: systemd service

Run `sudo ./install-server-en.sh` (or the Simplified Chinese script) from the extracted server archive. The script verifies the archive, installs the versioned payload under `/usr/local/lib/tsubasa-sharp`, links `/usr/local/lib/tsubasa-sharp/current/tsubasa-sharp`, installs `/etc/systemd/system/tsubasa-sharp.service`, and seeds `/etc/tsubasa-sharp/server.json` as an owner-only file (0600). The unit runs:
The one-click Linux script is for a fresh installation. It refuses before changing files or services when `/var/lib/tsubasa-sharp/rollout/state.json` already exists, because the existing rollout stays active. Use the signed `sudo tsubasa-sharp upgrade --manifest <manifest> --artifact-dir <dir>` workflow for an installed server.

```text
ExecStart=/usr/local/lib/tsubasa-sharp/current/tsubasa-sharp serve --config /etc/tsubasa-sharp/server.json --state-file /run/tsubasa-sharp/status.json
```

The unit runs as the service manager's root identity because it reads the 0600 configuration. It keeps `ProtectSystem=strict` and grants only `CAP_NET_BIND_SERVICE`; the configuration directory stays on the read-only filesystem. The installer does not configure a firewall. Check `systemctl status tsubasa-sharp` and `tsubasa-sharp status --json` after the installer finishes.

### macOS and manual use

macOS has a CLI-only server archive for arm64 (`tsubasa-sharp-<version>-osx-arm64.tar.gz`). There is no launchd installer or background service bundle. Extract it, run `setup server`, and supervise `serve` with your own process manager. On any platform the archive's binary and scripts can be used without installing a service: start `serve` in a terminal, a container, or under a process supervisor.

## Server configuration

Create the first configuration with `setup server`:

```sh
tsubasa-sharp setup server --port 443 --host vpn.example.com --name office
```

Important options:

- `--port PORT` is required. `--host HOST` is the address clients will use; it is advertised in the share URI and may be a DNS name or an IPv4/IPv6 literal.
- `--listen HOST:PORT` sets the server bind address. If omitted, the server listens on `*:PORT` (dual-stack wildcard, binding IPv4 and IPv6 where the OS supports it). Use a concrete host only when you need to restrict the interface.
- `--transport udp|fake-tcp|auto` sets the server transport and the carrier recorded in the share material. The default is `auto`.
- `--config PATH` overrides the configuration location; `--uri-file PATH` writes the secret share URI to a file; `--qr-png PATH` writes a QR image; `--json` produces a secret-free report; `--force` replaces an existing configuration.

Without `--config`, Linux writes `/etc/tsubasa-sharp/server.json`; Windows writes `%LOCALAPPDATA%\TsubasaSharp\server.json`; macOS writes `~/Library/Application Support/TsubasaSharp/server.json`. `setup server` generates a random 32-byte password (43 base64url characters) and writes the file, then prints a warning if it used a loopback-only listen address or cannot confirm fake-TCP support. It never changes firewall rules and never starts a service.

The configuration is strict JSON, at most 64 KiB. Its fields are:

| Field | Value |
| --- | --- |
| `schema`, `version` | `tsubasa-sharp.server.config`, `1` |
| `mode` | `relay`; the only accepted mode |
| `transport` | Optional `auto`, `udp`, or `fake-tcp`; absent means `auto` |
| `listen` | `{ "host": ..., "port": ... }`; host is an IP literal or `*`; wildcard uses the dual-stack listener |
| `advertise` | `{ "host": ..., "port": ... }`; the client-facing address and port put into share material |
| `name` | Share/profile display name for the generated client material |
| `password` | Shared v2 pre-shared password; generated by setup and stored in plaintext |
| `fecGeneration`, `fecRepairs`, `harq`, `reorder` | Must be relay baseline: `16`, `0`, `false`, `false`; anything else is rejected by `serve` with `E_SERVE_PROFILE_UNSUPPORTED` |
| `obfsPrefix` | `off`, `random`, or `tls`; optional outer datagram obfuscation that both sides must match |

Unknown, duplicate, missing, or out-of-range fields are rejected without printing configuration contents. Hostnames are not accepted in `listen`; use an IP literal or `*`. `advertise.host` may be a DNS name. The configuration file contains the password, so restrict its permissions; the generated share URI, QR image, and terminal QR contain the same secret.

## Starting the relay

```sh
tsubasa-sharp serve --config /etc/tsubasa-sharp/server.json
```

`serve` loads the configuration, derives the pre-shared key with Argon2id, sets up optional obfuscation, and starts the listeners. It stays in the foreground until Ctrl+C. Running instances write a service state file, refreshed every 5 seconds, with `schema: tsubasa-sharp.service-state`, version 1, pid, process start time, listen address, and health `unknown`. Running state is written only after the listeners bind, and the state changes to `stopped` on a clean stop. A failed state-file write stops the relay rather than reporting a false running state.

The default state file is `/run/tsubasa-sharp/status.json` on Linux (created by the unit), `%ProgramData%\TsubasaSharp\status.json` on Windows, or `/Library/Application Support/TsubasaSharp/status.json` on macOS. `--state-file PATH` overrides it. `tsubasa-sharp status --json` reads the file and reports its evidence source; an absent, stale, or invalid file reports `unknown` and exits 0. Always cross-check the real service state with systemd or Task Scheduler. See [Operations & Troubleshooting](operations.md#service-state-and-status).

`serve` logs errors without echoing the configuration or password. Exit code 0 is a normal Ctrl+C shutdown, 1 is a configuration/listen/state/runtime failure, and 2 is a usage error.

## Transports

The server transport is the outer carrier for relay sessions. It does not change sessions, stream handling, or datagram semantics; all listeners share the same authentication, TSMS/1 streams, UDP extension, optional obfuscation, and state file.

| `transport` | Behavior |
| --- | --- |
| `udp` | Bind UDP only. This is the default behavior when fake-TCP support is absent. |
| `fake-tcp` | Bind the fake-TCP listener only. Requires Linux x64/arm64, raw sockets, and RST suppression; an unsupported platform or an IPv6 listen address fails clearly. On platforms without the prerequisite this is `E_TRANSPORT_UNSUPPORTED`. |
| `auto` | Bind UDP on the listen port and also fake-TCP on the same port when the listen address is IPv4 and the runtime probe passes. If probing fails, logs why and continues with UDP only. |

The probe opens a real raw IPv4/TCP socket, attaches the port filter, and installs then removes a scoped RST-suppression rule. Fake-TCP needs `CAP_NET_RAW` (raw sockets) and `CAP_NET_ADMIN` plus `iptables` or `nft` for the rule. It is IPv4-only. The server never pretends fake-TCP is active when the probe fails; a listen or bind failure after an explicit request is reported as `E_TRANSPORT_BIND_FAILED` or an equivalent transport error. `setup server --transport` records the choice but warns that it has not tested the machine's capability. See [Protocol](protocol.md#carriers) for the carrier handshake behavior.

Clients choose their carrier separately: a `relay`/`socks5` `--carrier` flag, or a client profile's `carrier` field. A `setup server --transport` value is also recorded in the generated share URI so imported profiles start with the same preference. `auto` on the client tries UDP first, then fake-TCP where available; it is not a guarantee against blocking and it does not switch after a session is established.

## Background services

**Linux.** The systemd unit is installed by the one-click script and `install.sh`. It runs under the service manager as root with `ProtectSystem=strict` and only `CAP_NET_BIND_SERVICE`. It is not socket-activated and does not run under a dedicated service user; the unit comments explain why the root-owned 0600 configuration requires the current arrangement. Logs are available with `journalctl -u tsubasa-sharp`. Stopping the unit sends SIGTERM, which lets `serve` replace the state with `stopped`.

**Windows.** The one-click server installer registers the per-user Scheduled Task `Tsubasa-Sharp Server` with an AtLogOn trigger for the installing user. It uses an interactive, limited run level; this is not a Windows SCM service, so services such as `Get-Service` do not list it. The task's action and working directory are under the installation directory; its state file path is passed on the command line. The task cannot start before the user signs in, and it runs only for that user. For a machine-wide server use a process supervisor or service wrapper you operate yourself, or run `serve` at startup through your own mechanism.

**Linux upgrade layout.** The installed executable is reached through the stable path `/usr/local/lib/tsubasa-sharp/current/tsubasa-sharp`. The unit runs that path, so a rollout can change releases by repointing `current`. See the next section.

## Upgrade and rollback

The Linux server layout supports signed, health-checked upgrades with automatic rollback:

- `tsubasa-sharp rollout status` shows the rollout ledger.
- `tsubasa-sharp rollout bootstrap --version SEMVER --release-dir DIR` seeds the rollout store from an already installed payload, starts the unit, and waits for its health state.
- `tsubasa-sharp upgrade --manifest PATH --artifact-dir DIR` verifies a signed `tsubasa.release-manifest` v1, verifies the archive hash, requires a newer semantic version, journals the operation, switches the active release, restarts the unit, and health-checks it. A failed check rolls back.
- `tsubasa-sharp rollback` activates the retained previous release; `tsubasa-sharp rollout recover` resumes a journal.

Use the release's `rollout-manifest-linux-x64.json` and `release-signing-public.pem`. The manifest signature is only as trustworthy as the public key you supply or trust; no production release key is built into this repository, and the default update trust store contains only a demo key. Run the command's `--help` for the root, unit, link, health-timeout, runtime-id, public-key, and key-id overrides. These commands target the Linux systemd layout; Windows task installs and macOS CLI archives are replaced by installing a newer release. A failed upgrade reports its failure rather than claiming success. For the state and signature details, see [packaging/UPDATE-CONTRACT.md](../../packaging/UPDATE-CONTRACT.md) for the update-feed contract and [Operations & Troubleshooting](operations.md#service-state-and-status) for health handling.

## Operational notes

- **Reachability.** Clients must reach the server address and port directly. The default `auto` transport uses UDP for all clients; when available, fake-TCP adds a raw-TCP listener on the same port. Allow the matching protocol through firewalls. There is no HTTP upgrade or TCP/TLS relay fallback.
- **One shared password.** Every client with the password can use the relay. The server authenticates sessions but does not assign user identities or restrict which destinations a client can request. Run it for people you trust, and keep the config and share material private.
- **What the relay sees.** It resolves destination names and sees target addresses plus traffic metadata. It does not implement TLS interception. See [Security & Privacy](security.md).
- **Resource limits and failure behavior.** Sessions, streams, and UDP queues are bounded. Excess datagrams may be dropped, and a relay UDP flow is best effort with no retransmission. A listener failure stops the relay. The relay does not apply FEC, HARQ, reorder, or adaptive probing to streams.
- **No server GUI, no client app service.** The desktop app does not manage the server. Do not expose an unauthenticated local proxy; `socks5` is a client-side listener and has no authentication of its own.
- **Verification status.** Server setup, strict configuration parsing, state reporting, and transport selection have automated tests. The repository does not run a live privileged fake-TCP server test in CI on every platform; capability failures appear through the probe and are reported in `doctor` for clients.
