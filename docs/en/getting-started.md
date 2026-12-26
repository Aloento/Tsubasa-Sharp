# Getting Started

**English** | [简体中文](../zh-CN/getting-started.md) · [Project README](../../README.md)

This walkthrough runs a relay server, connects a client, and verifies the path. It uses a foreground server so you can see errors immediately; [Server](server.md) covers the installed service layouts.

## What you need

- A machine that can stay online and accept the server port. Clients need its address and port; the server itself needs no inbound privileges beyond binding the port.
- The Tsubasa-Sharp release for the server platform and for each client platform. Builds are on [GitHub Releases](https://github.com/Aloento/Tsubasa-Sharp/releases/latest); verify downloads against `SHA256SUMS` and read `SIGNING.txt` in the release.
- For TUN capture: administrative privileges and a supported platform. Windows needs Wintun; Linux needs `iproute2` and `resolvectl` or the `resolvconf` backend. Android needs VPN consent. iOS needs a paid-team re-signing of the released IPA before the Network Extension can activate on a stock device.
- A password for the session. Prefer keeping it in an environment variable or a password prompt; share URIs, server configuration, terminal QR output, and QR images contain it in plaintext.

## 1. Start a server

### From a release archive

Use the release installer script for your platform. The Windows script creates a per-user Scheduled Task that starts the server at sign-in; it is not a Windows SCM service. The Linux script creates a systemd unit. Both verify the archive when checksums are available and then run the bundled setup/install flow.

The Linux one-click script bootstraps a fresh installation only. If an existing rollout ledger is present, it refuses before changing files or services and exits nonzero; update an installed server with the signed `tsubasa-sharp upgrade --manifest <manifest> --artifact-dir <dir>` workflow instead of re-running the installer.

- Windows: `install-server-en.ps1` (or `install-server-zh-CN.ps1`) from a release.
- Linux: `install-server-en.sh` (or `install-server-zh-CN.sh`) from a release; run it with `sudo` as the script requires.
- macOS: use the `tsubasa-sharp-<version>-osx-arm64.tar.gz` CLI archive and run `serve` under a supervisor of your choice. No launchd service installer is provided.

### Manual setup and foreground run

Use a build of the CLI from a release archive or source checkout. Create a configuration and capture its share material:

```sh
tsubasa-sharp setup server --port 443 --host vpn.example.com --config server.json --uri-file share.txt
tsubasa-sharp serve --config server.json
```

`setup server` generates a random password, writes `server.json` (owner-only where supported), and puts the share URI in `share.txt`. The URI is a credential: do not print it into logs or commit it. Without `--uri-file`, setup prints the URI and a terminal QR. `--host` is the address clients will use; choose a public DNS name or address reachable from the clients and allow the port through the server firewall and any NAT.

`serve` stays in the foreground until Ctrl+C. It writes a service state file consumed by `tsubasa-sharp status`. By default the configuration has `mode: relay`, `transport` omitted (automatic), and baseline tuning only. The relay accepts client sessions, opens destination connections, resolves target hostnames on the server, and carries TSMS/1 streams and the authenticated relay UDP extension.

For a loopback test on one machine:

```sh
tsubasa-sharp setup server --port 443 --host 127.0.0.1 --config server.json --uri-file share.txt
tsubasa-sharp serve --config server.json
```

See [Server](server.md) for `server.json` fields, transports, installers, upgrade, and rollback.

## 2. Connect a client

### Desktop app

1. Start the desktop app for Windows, Linux, or macOS. Open **Profiles**.
2. Import the share URI from `share.txt`, or create a profile with the server host, port, and tuning. A profile stores the name of an environment variable for the password, not the password itself. Importing a share URI keeps the password in memory for the current session; enter it or set the profile's environment variable when asked.
3. Select the profile and press **Start** on the Dashboard. The controller launches the local engine and reports connecting, connected, failed, or stopped states. The health state is a local lifecycle signal, not an internet reachability test.
4. Open **Settings** and confirm **Capture mode**. On Windows and Linux a fresh installation selects **TUN** by default; without administrative privileges, Start reports why it cannot run and offers **Restart as administrator**. TUN on Windows requires an existing Wintun adapter and `wintun.dll`; the package does not supply them. On macOS there is no TUN host: a fresh installation defaults to **System proxy**, the TUN choice is hidden with a note, and you can select **System proxy** or **None**.
5. In TUN, the default TCP terminator is the bundled gVisor helper; choose the managed netstack option only deliberately. IPv6, a rules file, and DNS settings can be saved on the same page and take effect at the next Start or restart. For DNS, choose UDP, DoH, or DoT and fill the mode-specific fields; plain TCP DNS and a custom DoT port remain CLI-only. Invalid active encrypted settings are rejected at Save with a localized error and are not stored.

Capture mode choices:

| Mode | What it does | Main limits |
| --- | --- | --- |
| TUN | Creates a local TUN interface, captures TCP and UDP, applies the rule policy and DNS policy, and routes through the relay. | Windows/Linux only; elevated app; Windows Wintun prerequisites; not a kill switch; mobile not IPv6-enabled. |
| System proxy | Writes the OS proxy settings for the roles the platform backend supports. | Only applications that honor system proxy settings are covered; UDP and some Windows protocol paths are not. |
| None | Starts the local engine without changing OS routing. | Apps must be pointed at a local listener themselves, if the chosen engine exposes one. |

TUN and capture preferences persist separately from profiles. See [Client](client.md#capture-modes) and [Configuration](configuration.md#desktop-capture-preferences).

### Command-line local proxy

The CLI is the headless client. The proxy path does not accept proxy authentication, so bind it to loopback unless you put your own access control in front:

```sh
export TSUBASA_PASSWORD='your-password'
tsubasa-sharp socks5 --listen 127.0.0.1:1080 --server vpn.example.com:443 --carrier auto --control
```

One local port accepts SOCKS5 no-auth CONNECT and limited HTTP proxy requests (CONNECT and single absolute-form HTTP/1.x requests). Target names are resolved by the relay. Set the carrier with `--carrier auto|udp|fake-tcp`; UDP is the default fallback when fake-TCP is unavailable. If you have a profile file, use `--profile /path/to/profile.json` to take the server, password environment variable, and carrier from it. FEC, HARQ, and reorder fields are ignored on this stream path, with a warning.

To import a share into the same profile catalog as the desktop app and then use it:

```sh
tsubasa-sharp profile import --uri 'tsubasa-sharp://v1/share?...'
tsubasa-sharp profile show --json
tsubasa-sharp profile use my-profile
tsubasa-sharp socks5 --profile /path/to/my-profile.profile.json --listen 127.0.0.1:1080
```

`profile show` without an ID and `profile use` act on the active profile. Import discards the share password and stores an environment-variable reference. Run `tsubasa-sharp profile --help` for the catalog directory and options. On a browser or client that supports a SOCKS5/HTTP proxy, point it at `127.0.0.1:1080`.

### Android and iOS

Install the universal APK by sideloading, then create or import a profile and press Start; Android will ask for VPN consent. The Android VPN engine has not been validated on physical hardware by this project. The iOS build is an ad-hoc signed IPA whose Network Extension cannot activate on stock devices; after re-signing both targets with a paid Apple Developer team and the required capabilities, the app can start the packet-tunnel provider. Until then the iOS app only manages and inspects profiles. Neither app is distributed through an app store.

## 3. Verify the path

- On the server, run `tsubasa-sharp status --json` after `serve` has started and confirm a fresh heartbeat. A clean stop reports `stopped`; an absent, stale, or invalid state file reports `unknown`, so also check the process or service manager.
- Run `tsubasa-sharp doctor` and `tsubasa-sharp doctor --json` on the client. This is an offline preflight: it validates the executable, cryptography self-checks, profile, carrier availability, and optional listener configuration. It does not contact the remote server.
- With the local proxy, request a page or resolve a name through the configured client. A handshake failure usually means the server is unreachable, the port is filtered, the password differs, or the server and client tuning differ. For `serve`, tuning must be the baseline: generation 16, zero repairs, HARQ and reorder off, `obfsPrefix` `off` unless both sides configure the same obfuscation.
- With TUN, confirm the interface exists and default routes point into it while running, then stop cleanly with Ctrl+C and confirm the previous routes and DNS return. Use the journal if a previous run ended uncleanly; see [Operations & Troubleshooting](operations.md#tun-recovery).

## Next steps

- [Server](server.md): installed services, `server.json`, transport selection, signed upgrade.
- [Client](client.md): desktop capture details, carrier behavior, mobile signing, CLI tunnels.
- [CLI Reference](cli.md): every command and option.
- [Operations & Troubleshooting](operations.md): diagnostics, recovery, common failures.
- [Security & Privacy](security.md): what the relay and privileged components can see, and how secrets are handled.
