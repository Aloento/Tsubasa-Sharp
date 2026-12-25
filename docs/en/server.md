# Server

**English** | [简体中文](../zh-CN/server.md) · [Project README](../../README.md)

The server accepts v2 tunnel sessions and relays TCP streams and UDP datagrams. Release builds target Linux x64/arm64 and Windows x64/arm64; macOS arm64 ships a NativeAOT CLI-only archive with no background service. The Linux systemd layout supports signed upgrade and rollback. On Windows, the server can run in a per-user background Scheduled Task.

## Installation paths

| Path | Best for | What it does |
| --- | --- | --- |
| Windows server installer script | Most Windows hosts | Downloads or uses the matching archive, installs the executable, configures a per-user background Scheduled Task and configures startup at sign-in |
| Linux server installer script | Most Linux hosts with systemd | Downloads or uses the matching archive, installs it with the systemd unit, enables and starts the unit, and configures the service |
| Linux manual archive + `install.sh` | Custom layouts, configuration management | Copies the release payload, unit file and uninstaller; starting/enabling the service and configuration remain explicit |
| Windows manual archive (also usable as the installer payload) | Foreground testing or the scheduled-task setup | Contains `tsubasa-sharp.exe`, `install-server.ps1`, `uninstall-server.ps1`, and `README.txt`; the helper registers the per-user Scheduled Task |
| macOS arm64 CLI-only archive | CLI use on macOS | NativeAOT executable only; no launchd job, server installer, or background setup |

Server installer scripts are attached in English and Simplified Chinese forms. Download them only from the project's GitHub Releases page and review them before running; on Linux, use `sudo` for installation. Exact archive names change by version; the installer picks the matching platform build.

### Linux one-click installer

1. Download the Linux server installer script for your language from the latest release.
2. Run it with `sudo`. It installs the server and helper scripts with the systemd unit, enables and starts the unit, and configures the service.
3. Save the connection details printed at the end. If automatic setup is skipped, run `sudo tsubasa-sharp setup server --port 443 --host <reachable-host>` yourself and start the service as described below.
4. Confirm with `tsubasa-sharp status --json` and `systemctl status tsubasa-sharp.service`.

### Windows one-click installer

Download the Windows server installer script (English or Simplified Chinese), or use `install-server.ps1` from the server archive, and run it for the account that should own the background task. It installs the Windows server binary, registers a per-user Scheduled Task named `Tsubasa-Sharp Server` with an AtLogOn trigger, and configures it. The task runs `tsubasa-sharp serve --config … --state-file …` when that user signs in.

This is **not a Windows Service**: it is not listed in the Services console and `Get-Service` will not show it. It does not run before the user signs in. Inspect it in Task Scheduler or with `Get-ScheduledTask -TaskName 'Tsubasa-Sharp Server'`, start/stop it with the ScheduledTasks cmdlets (for example `Start-ScheduledTask` and `Stop-ScheduledTask`), and check `tsubasa-sharp status --json` for a fresh heartbeat. Allow the UDP listen port through Windows Firewall for the profile in use. The desktop's per-user `install.ps1` is a different installer and does not install the server.

### Manual Linux installation

The server archive is a flat tarball containing the NativeAOT `tsubasa-sharp` executable, `VERSION`, the systemd unit, `install.sh`, `uninstall.sh`, `SHA256SUMS`, and `INSTALL.txt`. See [packaging/linux/INSTALL.txt](../../packaging/linux/INSTALL.txt) for the distribution's full text.

```sh
sha256sum -c <archive-checksum-file>
mkdir tsubasa-server
tar -xzf <server-archive> -C tsubasa-server
cd tsubasa-server
sha256sum -c SHA256SUMS
sudo ./install.sh
```

By default the installer places versioned payloads under `/usr/local/lib/tsubasa-sharp/releases/<VERSION>`, points `current` at the selected release, links `/usr/local/bin/tsubasa-sharp`, installs the systemd unit, and creates `/etc/tsubasa-sharp` with restrictive permissions. It never starts or enables the service, writes a server configuration, bootstraps rollout state, or changes firewall rules. Re-running it with a different version selects that installed payload. `install.sh --help` lists its version, verification, and staging-root options.

### Manual Windows use

The Windows server archive contains `tsubasa-sharp.exe`, `install-server.ps1`, `uninstall-server.ps1`, and `README.txt`. Extract it to a directory you control and run `tsubasa-sharp.exe` from a terminal for foreground use. `setup server` writes its default configuration beneath the current user's local application data unless `--config` is given. Foreground `serve` exits when closed. For start at sign-in, run `install-server.ps1`, which registers the per-user Scheduled Task `Tsubasa-Sharp Server`; it does not register a Windows Service. macOS arm64 has only the CLI-only archive: run the NativeAOT `tsubasa-sharp` command in the foreground or under your own supervisor.

## Configure and run

### Create the first configuration

On Linux after installation:

```sh
sudo tsubasa-sharp setup server --port 443 --host vpn.example.com
```

Common options: `--listen HOST:PORT` (default `0.0.0.0:PORT`), `--name NAME`, `--config PATH`, `--uri-file PATH`, `--qr-png PATH`, `--force`, and `--json`. `--host` sets the host advertised in the share URI; it must be reachable by clients. If omitted, `setup server` chooses the first usable non-loopback IPv4 address. Use `--host` whenever the guessed address is a private or wrong interface.

The command generates a random password, writes a strict `tsubasa-sharp.server.config` v1 file with owner-only permissions, and prints the secret share URI and a terminal QR code. `--json` output is always secret-free: it returns `shareUri: null` and `containsSecret: false`. To obtain the secret in a file, use `--uri-file`; `--qr-png` writes a QR image that also contains the secret. `setup server` does not install a service, probe the advertised address, or open a firewall.

A generated configuration looks like this (the password is replaced here):

```json
{
  "schema": "tsubasa-sharp.server.config",
  "version": 1,
  "mode": "relay",
  "listen": { "host": "0.0.0.0", "port": 443 },
  "advertise": { "host": "vpn.example.com", "port": 443 },
  "name": "basic-v1",
  "password": "<generated-password>",
  "fecGeneration": 16,
  "fecRepairs": 0,
  "harq": false,
  "reorder": false,
  "obfsPrefix": "off"
}
```

The server config contains the shared password in plaintext. Protect it like any other credential; it is readable only by its owner when created by `setup server`. Field reference and validation rules are in [Configuration](configuration.md).

### Run in the foreground

```sh
tsubasa-sharp serve --config /etc/tsubasa-sharp/server.json
# or, for a non-default state file:
tsubasa-sharp serve --config /etc/tsubasa-sharp/server.json --state-file /run/tsubasa-sharp/status.json
```

`serve` loads the strict configuration, derives the PSK, binds the UDP relay listener, then serves until interrupted. It does not install, probe, or modify OS networking. Readiness and errors go to standard error; the password is never logged. The service state file uses schema `tsubasa-sharp.service-state` v1 and is refreshed by a five-second heartbeat. `tsubasa-sharp status --json` reads it; exit code 0 means a report was produced, including `unknown` when no fresh state exists.

`serve` only accepts the relay baseline tuning: `fecGeneration: 16`, `fecRepairs: 0`, `harq: false`, `reorder: false`. Relay sessions carry TCP streams (and the authenticated UDP extension for TUN clients) without outer FEC or HARQ; other tuning fails with `E_SERVE_PROFILE_UNSUPPORTED`. Obfuscation and the advertised name are part of the relay profile. For the simple single-upstream UDP tunnel with explicit FEC/HARQ, use the `server` command instead; it is not a replacement for the full relay.

### Linux service

```sh
sudo tsubasa-sharp setup server --port 443 --host vpn.example.com
sudo tsubasa-sharp rollout bootstrap --version <VERSION> --release-dir /usr/local/lib/tsubasa-sharp/releases/<VERSION>
sudo tsubasa-sharp doctor
sudo systemctl enable tsubasa-sharp.service   # start at boot
```

The packaged unit runs `/usr/local/lib/tsubasa-sharp/current/tsubasa-sharp serve --config /etc/tsubasa-sharp/server.json --state-file /run/tsubasa-sharp/status.json`. The unit uses a runtime directory under `/run/tsubasa-sharp` and keeps only the capability needed to bind the port. `rollout bootstrap` copies the installed payload into the rollout store, records a ledger, switches `current`, starts the unit, and checks that it is active and writing a fresh state file (up to 15 seconds). It uses the administrator-supplied local payload as its trust root; it does not fetch or verify a manifest. It does not enable the unit for boot.

Logs go to the journal (`journalctl -u tsubasa-sharp.service`). The install helper does not change firewall rules; allow UDP to the listen port with your firewall manager. `setup server` does not test the advertised hostname, so verify from an external client.

### Windows background task

`install-server.ps1` (also used by the one-click Windows wrapper) registers the per-user Scheduled Task `Tsubasa-Sharp Server`. Its AtLogOn trigger starts the server when the owning user signs in; the action is `tsubasa-sharp serve --config … --state-file …`. It is not a Windows Service and is unavailable before sign-in. Manage it with Task Scheduler or the `Get-ScheduledTask`/`Start-ScheduledTask`/`Stop-ScheduledTask` cmdlets. Configuration is created with `setup server`; the installer prints or passes the config path. Allow the UDP listen port through Windows Firewall for the profile in use. There is no Windows rollout/upgrade layout: install a newer server archive or installer to update, and re-run `setup server` only if you intend to regenerate the configuration and secret.

## Upgrade and rollback (Linux service layout)

Signed upgrade applies to the installed Linux server layout. Obtain a release manifest JSON and the corresponding server archive from a trusted release channel. The manifest has schema `tsubasa.release-manifest` v1 and carries the version, runtime identifier, artifact name, SHA-256 of the archive, publish time, and an ECDSA P-256 signature. Place the trusted public key at `/etc/tsubasa-sharp/release-public.pem` (or pass `--public-key`) and use the matching key id (`release` by default, or `--key-id`). Verification uses that configured trust anchor; a manifest or public key shipped inside the download is not trusted automatically.

```sh
sudo tsubasa-sharp upgrade --manifest /path/to/<release-manifest>.json --artifact-dir /path/to/downloads
sudo tsubasa-sharp rollback
sudo tsubasa-sharp rollout status
```

`upgrade` verifies the manifest signature and the archive's size and SHA-256 before extracting, requires a newer semantic version, records a journal, backs up the active payload and ledger, switches the release, restarts the service, and health-checks it. Failure triggers automatic rollback. Only one previous release is retained; `rollback` consumes it on success. A fresh bootstrap has no previous release. `rollout recover` retries or completes an interrupted journal operation. Configuration, server state, and data are not backed up or migrated, and rollout does not generate, rotate, or revoke keys. Use `--json` for structured results. Exit code 0 means success or already active, 1 means failure (including unhealthy or rolled-back outcomes), and 2 is a usage error.

The bootstrap path does not require a manifest; subsequent upgrades and rollbacks do. Back up `/etc/tsubasa-sharp` and any custom configuration before changing releases.

## Uninstall

- **Linux:** run `sudo /usr/local/lib/tsubasa-sharp/uninstall.sh`. It stops and disables the service and removes the unit, managed links, and installed payloads. By default it keeps `/etc/tsubasa-sharp`; pass `--purge` to remove the default configuration directory. Rollout state under `/var/lib/tsubasa-sharp/rollout` is never removed by the uninstaller.
- **Windows:** run `uninstall-server.ps1` (or the server uninstaller included by the wrapper) to remove the per-user Scheduled Task `Tsubasa-Sharp Server` and the installed server files. Then remove its configuration directory if no longer needed. Stop the scheduled task before removing files by hand. The desktop uninstaller removes only the desktop client and CLI.
- **Both:** firewall rules you created are not removed. Back up anything you need before deleting directories.

## Operational limits

- The installer assumes systemd on Linux. Hosts without systemd can run `serve` in their own supervisor, but the packaged rollout commands expect the systemd layout unless you pass explicit deployment path options.
- `serve` does not apply FEC/HARQ or reorder. A failed or overloaded UDP path simply loses packets; use the direct UDP commands only for controlled experiments.
- On Windows, background startup is a per-user Scheduled Task at sign-in, not a Windows Service; signed rollout does not cover Windows. The macOS arm64 build is CLI-only and has no background service. There is no macOS launchd setup.
- There is no built-in TLS termination, ACME client, web administration UI, or multi-tenant account system. The server has one shared password per configuration file.
- No installer opens firewall ports, and `rollout` does not migrate configuration or check clock skew. See [Operations & Troubleshooting](operations.md) for diagnosis.
