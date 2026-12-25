# Getting Started

**English** | [简体中文](../zh-CN/getting-started.md) · [Project README](../../README.md)

This walkthrough sets up a Tsubasa-Sharp server, connects a desktop client, and verifies that traffic flows. Android has a VPN-service client; the iOS IPA is a UI-only build without a tunnel engine. See [Client](client.md). For production service management, read [Server](server.md) after completing the first connection.

## Choose how to install

| You have | Recommended path |
| --- | --- |
| Windows server | Server one-click installer script from GitHub Releases, or a server archive for manual setup |
| Linux server with systemd | Server one-click installer script, or the archive plus `install.sh` |
| Windows, Linux, or macOS desktop | Desktop archive or installer from GitHub Releases |
| Android phone | Universal APK with a VPN-service tunnel client, installed by sideloading |
| iPhone or iPad | Self-signed IPA with shared UI only for manual sideloading; no iOS tunnel engine yet |
| A server, container, or script | Server archive for Windows or Linux (includes the CLI binary), or the standalone macOS arm64 CLI archive |

Download from [GitHub Releases](https://github.com/Aloento/Tsubasa-Sharp/releases). File names vary by release; check the release notes. Verify the published checksum before running any installer. On Windows, the desktop and server installers run per-user; the server installer registers a per-user background Scheduled Task and starts the server at sign-in. Linux server installers need root because they write a systemd unit and server configuration.

## 1. Start the server

### Easiest path: one-click installer

Run the Windows or Linux server installer script attached to the release. The installer selects the matching server archive, installs the executable, configures a systemd service on Linux or a per-user background Scheduled Task at sign-in on Windows, and prints the connection details you need for the client. English and Simplified Chinese script variants are provided. Use `sudo` on Linux; on Windows the task is per-user, not a Windows Service. Review the script before running it.

Keep the printed **share URI** private. It contains a generated password that gives full access to the relay.

### Manual Linux path

On a Linux host with systemd:

```sh
# after downloading the server archive and its checksum file to the current directory
sha256sum -c <archive-checksum-file>
mkdir tsubasa-server && tar -xzf <server-archive> -C tsubasa-server
cd tsubasa-server
sha256sum -c SHA256SUMS
sudo ./install.sh
sudo tsubasa-sharp setup server --port 443 --host vpn.example.com
sudo tsubasa-sharp rollout bootstrap --version <VERSION> --release-dir /usr/local/lib/tsubasa-sharp/releases/<VERSION>
sudo tsubasa-sharp doctor
```

Replace the angle-bracket placeholders with the release's file names and version. `install.sh` copies the binary, unit file, and uninstaller, but does not start or enable the service by itself. `setup server` writes the configuration and prints the secret connection material. `rollout bootstrap` starts the service and performs a status check. Then run `sudo systemctl enable tsubasa-sharp.service` if the server should start at boot.

### Manual Windows path

Extract the Windows server archive to a directory you control and run its `tsubasa-sharp.exe` from a terminal:

```powershell
.\tsubasa-sharp.exe setup server --port 443 --host vpn.example.com
.\tsubasa-sharp.exe serve --config <path-to-server.json>
```

`setup server` prints the configuration path. Foreground `serve` stops when the terminal closes; use `install-server.ps1` from the archive or the Windows one-click installer to register the per-user background Scheduled Task `Tsubasa-Sharp Server`. It starts at sign-in for that user and is not a Windows Service.

### Minimal local test

To try the pieces on one machine without a public server:

```sh
tsubasa-sharp setup server --port 443 --host 127.0.0.1 --config server.json
tsubasa-sharp serve --config server.json --state-file state.json
```

The generated `server.json` includes a random password. Treat that file as a secret. `serve` logs its state on standard error and updates the state file for `status`.

## 2. Connect a client

### Desktop GUI

1. Start the desktop app and open **Profiles**.
2. Import the share URI from the server, or create a profile and enter the server host, port, and password.
3. The password can be typed into the masked field, or supplied later through the environment variable named by the profile (by default `TSUBASA_PASSWORD`). The profile file itself never stores the password.
4. Select the profile and press **Start** for a local-only first check. To route HTTP/HTTPS through the client's local proxy, first open **Settings** and choose **Enable system proxy** (it can also be armed while a session is running); there is no separate capture-mode selector before Start.
5. Check the dashboard or connection log for a running engine. If system proxy setup fails, the client reports the error and restores its prior proxy configuration.

The desktop GUI does not currently offer TUN capture. See [Client](client.md) for what each capture mode does and does not cover.

### CLI local proxy

For a released CLI, or after building from source:

```sh
export TSUBASA_PASSWORD='the-password-from-setup'
tsubasa-sharp socks5 --profile /path/to/profile.json --listen 127.0.0.1:1080
```

Point an application that supports SOCKS5 or HTTP proxy at `127.0.0.1:1080`. This listener is unauthenticated, so keep it on loopback. Use `tsubasa-sharp status --json` for the server's state file, and `tsubasa-sharp doctor` to check the local runtime.

## 3. Verify before relying on it

- **Local installation:** run `tsubasa-sharp version` and `tsubasa-sharp doctor`. `doctor` performs offline checks only; it does not contact the configured server.
- **Server state:** on Linux, `systemctl status tsubasa-sharp.service` and the server state file show whether `serve` is running. A "running" state means the process wrote a recent heartbeat, not that every network path works.
- **End-to-end traffic:** load a page through the client's proxy or check the dashboard counters. For TUN, confirm that routes and DNS point at the tunnel; see [CLI Reference](cli.md) and [Operations & Troubleshooting](operations.md).
- **Firewall:** allow the server's UDP port. `setup server` and `serve` do not change firewall rules, and the installers do not open ports automatically.

## If something does not work

- A client that cannot reach the server: confirm the advertised host and port, UDP reachability, and that the service is running. `doctor` cannot detect a remote firewall.
- A profile that will not load: check for unknown or missing fields, and remember that profile JSON is strict. See [Configuration](configuration.md).
- An update check that fails: no feed is built in. Supply one explicitly; see [CLI Reference](cli.md).
- Service startup problems, rollback, logs, and uninstall steps: see [Operations & Troubleshooting](operations.md).

Next: [Server](server.md) for service operation, or [Client](client.md) for platform details.
