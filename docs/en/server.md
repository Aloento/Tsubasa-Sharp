# Server

**English** | [简体中文](../zh-CN/server.md) · [Project README](../../README.md)

The server role is a relay. It authenticates clients with a shared password, opens outbound TCP connections and, where permitted, UDP flows or raw IP packets, and sends replies back through the tunnel. The relay does not provide a shell, listen for arbitrary destinations, or configure your firewall. It runs as `tsubasa-sharp serve --config PATH`, or as `relay` with flags. `setup server` writes the configuration used by `serve`.

## Installation

Release server builds are NativeAOT, self-contained executables for Windows x64/arm64, Linux x64/arm64 and macOS arm64. Each archive also carries `gvisor-helper`, `VERSION`, `BUILD-INFO.txt`, and `SHA256SUMS`; Windows archives carry official Wintun for both Windows RIDs and WinDivert runtime files for x64. The Linux archive carries the service unit and the Windows archive carries service installer scripts. Verify archive checksums and `SIGNING.txt` from the release bundle before installing.

The one-click server entry scripts on the latest release resolve the latest stable version, download the archive and `SHA256SUMS`, verify the checksum and run the bundled installer:

```powershell
# Windows: already-elevated PowerShell
irm https://github.com/Aloento/Tsubasa-Sharp/releases/latest/download/install-server-en.ps1 | iex
```

```sh
# Linux
curl -fsSL https://github.com/Aloento/Tsubasa-Sharp/releases/latest/download/install-server-en.sh | sudo bash

# macOS: Apple silicon, per-user CLI and starter config, no daemon
curl -fsSL https://github.com/Aloento/Tsubasa-Sharp/releases/latest/download/install-server.zsh | zsh
```

Pin a version by exporting `TSUBASA_VERSION` first (for the `sudo` Linux one-liner, `... | sudo TSUBASA_VERSION=0.4.0 bash`); in PowerShell set `$env:TSUBASA_VERSION = '0.4.0'` before `irm`. The Windows wrapper needs an elevated shell. The Simplified Chinese `install-server-zh-CN.ps1` is UTF-8 with a BOM: run it as a downloaded file (for example `powershell -ExecutionPolicy Bypass -File .\install-server-zh-CN.ps1`) instead of a bare `irm ... | iex`, and use the English wrapper for a piped install. When run as files, the server scripts can also verify an offline archive placed beside them. The zsh scripts are not syntax-checked in CI and real Linux/macOS install paths are not executed there; see [packaging](../../packaging/README.md) for the verification scope.

### Windows service

Use the one-click command above, `install-server-en.ps1`/`install-server-zh-CN.ps1` as files, or unpack a server archive and run its bundled `install-server.ps1` from an elevated PowerShell. The installer:

- installs under `%ProgramData%\Tsubasa-Sharp\server` with a versioned/current layout and creates `server.json` when missing;
- registers the auto-start LocalSystem SCM service `TsubasaSharpServer` (display name `Tsubasa-Sharp Server`) running `tsubasa-sharp serve --windows-service --config ... --state-file ...`;
- configures restart-on-failure and removes legacy scheduled-task registrations for the server.

`-NoService` stages the files for the current user under `%LOCALAPPDATA%\Programs\Tsubasa-Sharp\server` without registering a service. `-NoTask` is a compatibility alias for `-NoService`; it does not restore the old per-user task model. `--windows-service` is the SCM entry point, not an option for an ordinary console run. Run `serve` from an elevated terminal when starting the installed configuration manually.

The Windows server package contains the relay CLI, not the desktop app. The generic Windows bundle also includes separate desktop and CLI directories with their matching helper and driver files.

### Linux systemd

Use `install-server-en.sh` or `install-server-zh-CN.sh` with `sudo bash`. The script installs to `/usr/local/lib/tsubasa-sharp/releases/<VERSION>`, points `/usr/local/lib/tsubasa-sharp/current` and `/usr/local/bin/tsubasa-sharp` at the active payload, installs `/etc/systemd/system/tsubasa-sharp.service`, creates `/etc/tsubasa-sharp/server.json` when missing, enables the unit and performs the initial signed-rollout bootstrap. The unit runs:

```sh
tsubasa-sharp serve --config /etc/tsubasa-sharp/server.json --state-file /run/tsubasa-sharp/status.json
```

The service runs under root because its configuration is owner-only. Its capability set is limited to `CAP_NET_BIND_SERVICE`, `CAP_NET_RAW` and `CAP_NET_ADMIN`, with address families IPv4, IPv6 and `AF_NETLINK`. These support privileged ports, the fake-TCP raw socket, and its scoped RST-suppression rule through iptables or nft. The unit uses `Restart=on-failure`, `RestartSec=5`, `TimeoutStopSec=15`, `NoNewPrivileges=yes`, `ProtectSystem=strict`, `MemoryDenyWriteExecute=yes` (valid for the packaged NativeAOT binary) and `/run/tsubasa-sharp` as the only writable product path. Logs go to the journal. The unit never updates itself; rollout CLI commands repoint `current`.

The manual archive installer `packaging/linux/install.sh` only seeds a payload, links, the unit and uninstaller. It requires and checksum-verifies `gvisor-helper` from `SHA256SUMS`, installs it with mode `0755` beside `tsubasa-sharp` under the versioned release directory, and leaves it for local TUN use; `--skip-verify` skips helper verification too for a local development build. The uninstaller removes the installer-owned helper with the rest of the seed payload. The installer does not enable or start the unit. Follow the archive's `INSTALL.txt` to create configuration, run `rollout bootstrap`, then enable the unit for boot. The standalone `packaging/linux/INSTALL.txt` documents a manual server layout; the one-click script performs the full service setup.

### macOS

The `install-server.zsh` bootstrap installs the arm64 CLI and a starter configuration under your user directories, prints a foreground `serve` command and needs no `sudo`. It does not install a launchd daemon. Unpack the arm64 CLI archive if you prefer a manual install, then run `serve` under a supervisor of your choice. The binary is a single NativeAOT CLI; keep its sibling `gvisor-helper` if you also run a local TUN client from this archive.

## Create a configuration

Run `setup server` on the server machine. For example:

```sh
sudo tsubasa-sharp setup server --port 443 --host vpn.example.com --config /etc/tsubasa-sharp/server.json --uri-file /root/share.txt
```

`--preset recommended|upstream-compatible|basic` selects the starting profile (default `recommended`); `--look-site HOST:PORT` selects the QUIC-like Look endpoint; `--pq off|auto|require` overrides the post-quantum policy. Flags also select the listening socket, advertised host, configuration path, share credential filename, transport, optional QR image and overwrite behavior. Without `--host`, setup chooses the first usable advertised IPv4 address of an up, non-loopback, non-tunnel interface, skipping link-local addresses, and falls back to `127.0.0.1`. Prefer an explicit public DNS name or address. `--listen` accepts an IP literal, `*` (all IPv4/IPv6 interfaces) or `localhost` with a port. It does not resolve arbitrary listen hostnames.

The command generates a 32-byte random password, writes the server file atomically with owner-only permissions where supported, and emits the share credential. Text output prints the URI and terminal QR unless `--uri-file` suppresses them. `--uri-file` and `--qr-png` are secret files. Existing target files are refused unless `--force`; `--config`, `--uri-file` and `--qr-png` must be different paths. JSON output is always secret-free (`shareUri` null, `containsSecret` false), so automation that needs the credential must name `--uri-file`. A URI exceeding the QR limit of 2331 UTF-8 bytes fails before files are written.

By default `setup server` applies the [recommended preset](configuration.md#presets): `mode: relay`, `transport: auto`, name `recommended-v1`, FEC `16/0`, HARQ and reorder off, `obfsPrefix: tls`, `postQuantum: require` and no Look or VPN gateway settings. Clients must then offer hybrid post-quantum key exchange and TLS-record obfuscation. `--preset upstream-compatible` (alias `basic`) restores the earlier baseline: name `basic-v1`, `obfsPrefix: off`, no Look and `postQuantum: auto`. Explicit `--pq` and `--transport` values override the preset when valid.

`--look-site HOST:PORT` sets the Look name to the DNS host, resolves and stores its endpoint, forces `obfsPrefix` off and requires `transport` `udp` or `auto`. It rejects fake-TCP, the upstream-compatible preset and `--pq off`. The host is resolved during setup but not probed; no fallback is added, and the site must serve HTTP/3 for the chosen name. Without it, setup creates no Look fields. Setup never starts a service or changes firewall rules. Its JSON schema is `tsubasa-sharp.setup.server` version 1; text and JSON fields describe the advert, listen, transport, tuning, file paths and any loopback warning. Review [Configuration](configuration.md#server-configuration) before editing the generated JSON.

## Run and observe

```sh
tsubasa-sharp serve --config /etc/tsubasa-sharp/server.json
tsubasa-sharp serve --config server.json --state-file /run/tsubasa-sharp/status.json
```

`serve` binds its listeners and then publishes heartbeat state. On Windows and macOS the default config path is in the user's local application data; Linux defaults to `/etc/tsubasa-sharp/server.json`. A manual run needs no administrator rights on Windows; binding privileged ports or enabling fake-TCP can still require privileges. `--state-file PATH` overrides the heartbeat path. The state file uses schema `tsubasa-sharp.service-state` version 1 and is consumed by `status`. Normal shutdown exits `0`; configuration/listener/state/runtime failure exits `1`; usage error exits `2`. Diagnostics go to stderr and the state records failures.

`serve` is deterministic relay mode. Accepted connections are TSMS/1 streams by default, or CapStream when a client requests it and the relay offers both. Relay UDP extension capability `0x100` is Tsubasa-Sharp-specific and binds destination flows through the relay. It does not apply the direct client's outer FEC/HARQ/reorder layer. `postQuantum` controls hybrid CapPq negotiation; omitted in configuration it means `auto`, and `setup server` writes `require` for the recommended preset and `auto` for upstream-compatible. The examples in [Protocol](protocol.md) describe how these layers compose.

## Transports and optional gateway modes

`transport` chooses how the relay receives its session packets:

- `udp` listens on UDP only and needs no elevated carrier privileges.
- `fake-tcp` additionally serves fake-TCP on the same port. On Linux x64/arm64 it needs root or `CAP_NET_RAW` plus `CAP_NET_ADMIN`, raw socket support, and iptables or nftables for scoped RST suppression. On Windows x64 it needs Administrator and the bundled WinDivert driver files beside the executable. Windows arm64 and macOS report `E_TRANSPORT_UNSUPPORTED`; there is no fallback implementation.
- `auto` is the default. It binds UDP and adds fake-TCP on the same port where probing and privileges allow. If fake-TCP setup fails, the UDP relay remains available and the failure is reported.

After a session is established, its carrier is fixed. Changing transport settings requires a relay restart. Clients using automatic carrier selection try UDP and then fake-TCP where probing succeeds; a client cannot move an existing session.

Optional `postQuantum` accepts `auto`, `off` or `require`. Omitted means `auto`; the recommended setup writes `require`, while upstream-compatible writes `auto`. With `off` no hybrid upgrade is advertised. `require` refuses sessions that do not negotiate CapPq. See [Protocol](protocol.md#post-quantum-negotiation).

`lookSite` enables the UDP-only Look entry point and forwards non-Look traffic to that configured site; `lookShapePath` supplies a shape profile. `setup server --look-site HOST:PORT` writes `lookSite`, sets the Look name and turns outer obfuscation off. Look requires obfuscation off and `transport` `udp` or `auto`. Look is not TLS and has no TCP fallback. It needs a reachable site; setup does not probe it and adds no fallback.

The optional `vpn` object enables the userspace Layer 3 gateway for TSLV/1 raw-IP clients. It configures client address allowlists, permitted destination networks, local gateway addresses, MTU limits, session and packet limits, and gateway-owned ICMP echo. TSLV is carried only over the TSMS/1 stream path and is distinct from normal TUN capture. It does not perform IP forwarding in the kernel. See [Layer 3 VPN](protocol.md#layer-3-vpn).

## State and service operation

The state file has a heartbeat timestamp, process identifiers, listening endpoints, transport/mode and lifecycle status. `tsubasa-sharp status --json` reports `running`, `stopped` or `unknown`; a stale or malformed record is never proof that the process is dead or healthy. Use the service manager for process control. The Linux unit writes `/run/tsubasa-sharp/status.json`; the Windows service writes under its installation's `state\status.json`; a manually started Mac CLI uses its default state path. `--state-file` on `serve` and the matching status lookup must refer to the same file.

On Windows use `Get-Service TsubasaSharpServer`, `Start-Service`, `Stop-Service`, `Restart-Service` or `sc.exe`. On Linux use `systemctl status tsubasa-sharp.service`, `systemctl restart tsubasa-sharp.service`, and `journalctl -u tsubasa-sharp.service -f`. Do not edit the state file to change server behavior. See [Operations](operations.md#service-state-and-status) for diagnosis.

## Upgrading and rollback

### Linux signed rollout

After the initial bootstrap, manage server binaries with the signed rollout commands. The package installer itself is not an in-place upgrade tool. The operator supplies both the release archive and a signed `tsubasa.release-manifest` whose artifact name and SHA-256 match the chosen archive. Verification uses an ECDSA P-256 SubjectPublicKeyInfo PEM key at `/etc/tsubasa-sharp/release-public.pem` or `--public-key FILE`; the default key ID is `release`. Signing keys and manifests are supplied by the operator; `build-release.sh` alone generates none.

```sh
sudo tsubasa-sharp upgrade --manifest /path/to/release-<version>.json --artifact-dir /path/to/artifacts
sudo tsubasa-sharp rollback
sudo tsubasa-sharp rollout status --json
sudo tsubasa-sharp rollout recover
```

`upgrade` verifies the manifest signature, version requirements, runtime identifier and artifact digest, then backs up the active payload and ledger under `/var/lib/tsubasa-sharp/rollout/backups`, writes a transaction journal, stops the unit, atomically switches the active ledger and `current` link, starts the unit and waits for health. It requires a strictly newer SemVer unless the same version and digest are already active. `rollback` returns to the single previous release retained by the last upgrade; a successful rollback consumes that previous target, and a fresh bootstrap has none. Both reload the trusted public key. A failed upgrade or rollback after switching attempts to restore, restart and health-check the previous release. Recovery outcomes include `rolledBack` (exit 1) and `rollbackFailed`; `rollout recover` retries from the journal and is safe to repeat. Do not delete `state.json`, `transaction.json` or backups by hand unless you accept losing the ledger.

Defaults can be overridden for a non-default layout with `--root`, `--unit`, `--current-link`, `--health-state-file`, `--health-timeout`, `--executable`, `--runtime-id`, `--systemctl`, `--public-key` and `--key-id`. These are for advanced deployments; the packaged unit expects the default current link and state file. Use root or matching file/service permissions. Rollout JSON uses schema `tsubasa-sharp.rollout`; exit `0` means success or already active, `1` means failure/rollback/unhealthy/cancelled, `2` is usage. Read the archive's installation notes for initial bootstrap and exact operator paths. They also state a validation limitation: the Linux/systemd rollout lifecycle has not been verified live in this repository.

### Windows and macOS

To update a Windows service, download a newer release and rerun its elevated server installer. It retains the existing `server.json`, updates files and restarts the service. To update a manual macOS CLI, verify and unpack the newer arm64 archive, replace the supervised executable when the service is stopped, and start it again with the same configuration. Back up configuration and keep the previous archive for rollback. There is no signed rollout controller for Windows or macOS. Profile and shared data are separate from server configuration.

## Uninstall and limits

Windows installers provide `uninstall-server.ps1`. It stops and deletes the service and removes installed files; configuration is preserved unless a purge option is requested. The Linux package's `uninstall.sh` stops and disables the unit, removes installed links, unit and payloads, and can be asked to remove configuration or rollout state with explicit purge options. Preserve configuration before uninstalling if you intend to reinstall. Never let an old server process keep using a password you consider compromised.

A relay with `auto` transport opens both UDP and a raw TCP-looking carrier where possible; allow UDP and relevant fake-TCP traffic in your firewall. Look uses the same UDP listener with its configured site. `serve` never creates firewall rules. The relay opens arbitrary destination TCP streams within its configured Layer 3 network policy only for TSLV; ordinary TSMS/1 streams do not have an IP allowlist. There is no built-in traffic accounting, multi-tenant account system, TLS termination for tunnel traffic, or connection migration between carriers. See [Security & Privacy](security.md) for the trust model.