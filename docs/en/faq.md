# Frequently asked questions

> Last updated: 2026-12-25 · Status: source-preview FAQ; answers are limited to current code and evidence

[简体中文](../zh-CN/faq.md) · **English**

## Installation and available features

### Is there a formal installer, app-store package, or one-click script?

No published installer or signed release archive exists; the verified route to try the current preview is still to [build from source](installation.md). Commit `fac46c2` adds a Linux server packaging slice (`packaging/linux`: build, checksum-checking `install.sh`, hardened systemd unit, `uninstall.sh`); it has static checks only and was not executed on a live OS here, and it does not bundle a client installer. The CLI exposes `setup server` and `serve` in committed code: `setup server` writes an owner-only strict server config plus a share URI/QR (or `--uri-file`/`--qr-png`), and `serve` runs a foreground relay from that config and writes a service-state file. Neither installs, enables, starts, or manages a system service, changes the firewall, or checks whether the server is reachable from the internet. There is no top-level `setup`, `upgrade`, or product rollback flow (see the [CLI command reference](cli.md)).

### Can I import a Clash/Mihomo/sing-box configuration or subscription directly?

No Clash/Mihomo/sing-box, subscription, YAML, or QR-code import is available. The strict Tsubasa client profile (`tsubasa-sharp.client-profile` v1; see [Configuration](configuration.md)) is the only committed client profile format. Tsubasa share URIs are a separate versioned format containing a plaintext password: the UI can import one pasted URI or UTF-8 file through its share dialog, and the CLI can validate/inspect them (see [the Share section in Configuration](configuration.md#share-uris-importexport-and-qr)). There is no QR scanner, subscription converter, or encrypted backup.

### How do I share a profile or server setup, and can I scan a QR code?

A Tsubasa share URI contains the connection settings and a plaintext password. Use the UI's share dialog to import a pasted URI or UTF-8 URI file into a strict client profile; the dashboard can copy a share URI only when the active profile's password is in memory for this run. On the CLI, `setup server` writes the owner-only server config and prints the URI plus a terminal QR (or writes `--uri-file`/`--qr-png`), `share inspect` and `share export` validate while keeping the password out of their output, and `share qr` renders the full URI to the terminal or a PNG. There is no QR scanner, UI QR rendering, or UI file export yet, and these files are not encrypted. See [Share in Configuration](configuration.md#share-uris-importexport-and-qr) and [Security and privacy](security-privacy.md).

### Can I turn on TUN or take over system DNS now?

No. The TUN packet pipeline, DNS library, and rule engine are testable libraries not yet wired to a session, and there is no `tun` CLI command (see [TUN/DNS/rules](tun-dns-rules.md)). `c2801e4` commits Linux TUN and Windows Wintun device adapters, `9b6dff8` a VpnHoodTcpTerminator adapter, and `294c6c0` Routing bridges; all remain library-level with tests, not a product TUN, OS route, or DNS takeover. `5fa8d0a` commits an Android VpnService host with no registered engine: by source it reports Blocked/EngineUnavailable and never Running; it is not a working phone VPN. iOS is unimplemented.

### Does the system-proxy settings page work?

The wiring exists, but enabling/disabling/restoring a real OS system proxy is **not validated**. An earlier audit found a proxy-role mismatch; `48d7033` reports the HTTP/HTTPS/SOCKS roles the mixed listener actually serves, and `6c93eb5` adds coordinated capture: enabling while stopped arms, a ready engine applies only when you explicitly enable capture, and stop/failure/dispose attempts restore. `Running` needs capture active, HTTP/HTTPS covered, and fresh stats health; these are local/fake-backend/ViewModel tests, not real-OS acceptance. You can manually configure a local SOCKS5/HTTP proxy as on the [Proxy modes page](proxy-modes.md). If software has already changed its own system settings, restore-ledger handling does not force an overwrite. Do not treat this as a stable system-wide VPN.

## Connections, configuration, and performance

### Why doesn't `socks5` use the profile's FEC/HARQ/reorder settings?

`socks5` reads the profile's server, port, and password settings, but FEC/HARQ/reorder are not yet applied to the local SOCKS5/HTTP proxy stream path and the CLI emits an ignored-field warning. These settings only take effect on the corresponding `client`/`server` UDP paths; they must not be expected to improve local proxy latency.

### Is adaptive FEC enabled by default proven to be faster?

No. The `client`/`server` default probe may enable FEC + HARQ when fewer than 80% of replies arrive; this is only a heuristic. A candidate configuration improved goodput by about 4.25% on one public path but worsened latency and CPU; it is not a global optimum. See [Verification status](verification.md) and the [protocol overview](protocol-preview.md) for benchmarks and limits.

### Why do clients connect but webpages fail to load?

First follow [Troubleshooting](troubleshooting.md) to check the UDP path, timeouts, domains, and manual proxy settings. The local stream path uses in-house provisional TSMS/1, not upstream-streams wire compatibility; upstream servers/third-party exits are not guaranteed to interop, and there is no slow TCP/TLS fallback. A listening port does not mean the exit works.

### Is IPv6 supported?

SOCKS5 CONNECT CLI parsing accepts IPv4, IPv6 literals, and domains; that does not mean end-to-end IPv6 support. For the HTTP bridge, see the [CLI HTTP section](cli.md) and error behavior. The Client.Net TUN pipeline currently covers IPv4 and IPv4 UDP NAT only; a complete IPv6 product policy is unimplemented.

### Where is the password stored?

The profile stores only an environment-variable **name**. A password entered in the UI is kept only in this process's memory and must be entered again after stopping/restarting. The environment-variable fallback applies only when no UI password is set. Changing the password while connected requires Stop then Start. See [Security and privacy](security-privacy.md) for details and boundaries.

## Platforms, diagnostics, and recovery

### Can Android or iOS be used as a phone VPN now?

No. Android has build/emulator-smoke slices, and `5fa8d0a` commits a VpnService host with consent, notification, and TUN lifecycle plus an engine seam. No engine is registered: by source design it reports Blocked/EngineUnavailable and never Running. There is no accepted phone VPN or device acceptance, and no installable APK; mobile fake-TCP is out of scope. iOS is not implemented. Windows desktop has partial smoke only; macOS/Linux desktop is not accepted.

### Can `version`, `doctor`, or `status` replace a pre-install check or system-service status?

No. `version` only reports the program's own version and checks no updates. `doctor` is offline preflight limited to the executed runtime/executable/crypto self-checks plus explicitly requested profile or listen-address checks; it does not read the password environment variable by default. `status` now reads the `tsubasa-sharp.service-state` v1 file that `serve` writes; a missing file yields `stopped` with `state_file_missing`. A fresh heartbeat and a matching live PID/start time are needed for `running`; `health` stays `unknown`, and it does not probe the listening service, system service manager, or user traffic. `setup server` creates files only and never starts `serve`. None proves system proxy, TUN, network reachability, or installation completeness; see the [CLI command reference](cli.md).

### Why can't the UI show per-connection rows or real tunnel latency?

Control events from the mixed listener currently provide aggregate totals across SOCKS5 and HTTP only, with no per-connection detail, so the Connections page explicitly reports it as unavailable. The dashboard latency probe is a direct TCP handshake outside the tunnel, not a measurement of a successful SOCKS5/HTTP stream.

### How do I uninstall and clean up?

If you used the Linux packaging slice, stop the service and run `uninstall.sh`; it keeps `/etc/tsubasa-sharp` by default, while `--purge` removes the default config when the service is inactive. For source builds, stop the program and delete only outputs you produced and profiles/preferences created in your local data directory. If you experimentally enabled the system proxy, restore it first. See [Uninstall, cleanup, and recovery](uninstall-recovery.md) for full steps. Do not remove other people's configuration or system-proxy settings.

### What should I include when reporting a privacy issue or severe connection failure?

Include OS, commands/UI actions, expected vs actual behavior, error text, and time; first remove real server addresses, passwords, environment-variable values, subscriptions, and private domains. Logs/snapshots may contain target-host information; see [Security and privacy](security-privacy.md). There is no committed support SLA or security audit, and credentials should never be pasted publicly.

## Documentation and evidence

### Does passing the docs check mean features are accepted?

No. `scripts/ci/check-docs.py` checks only the zh/en mirror, headings, relative file links, and anchors. It does not run code, fetch external links, or validate security/performance. See [Verification status](verification.md) for code evidence and [Known limitations and roadmap](limitations-roadmap.md) for overall direction.

---

[简体中文](../zh-CN/faq.md) · [English](faq.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 slice evidence (Chinese)](../dev/evidence/m6-m7-slices-zh.md)
