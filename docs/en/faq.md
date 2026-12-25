# Frequently asked questions

> Last updated: 2026-12-25 · Status: source-preview FAQ; answers are limited to current code and evidence (baseline `ae7c4c0`)

[简体中文](../zh-CN/faq.md) · **English**

## Installation and available features

### Is there a formal installer, app-store package, or one-click script?

There is no publicly released formal installer, store package, or signed public download. The established way to try this preview remains to [build from source](installation.md) or use the GitHub Actions artifacts produced by the Release workflow. The Linux server packaging slice (`packaging/linux`: build, checksum-checking `install.sh`, hardened systemd unit, `uninstall.sh`) has static/helper checks only, has not been executed on a live OS here, and includes no client installer. The Release workflow (three-platform CLI/desktop builds, a self-signed demo Android APK, Windows/macOS packaging scripts, and a Linux manifest/update feed) succeeded at `ae7c4c0` in run `51813733907`, producing the GitHub Actions artifact `tsubasa-sharp-release-0.1.0-preview.1` (388227234 bytes); this Android build used an ephemeral self-signed demo key, not production trust. It is not a GitHub Release, public release, or download channel, and install scripts were not run live (see [Installation](installation.md)).

The CLI exposes `setup server` and `serve`: `setup server` writes an owner-only strict server config plus a share URI/QR (or `--uri-file`/`--qr-png`), and `serve` runs a foreground relay from that config and writes a service-state file. Neither installs, enables, or starts a service, changes the firewall, or checks public reachability. The same Linux packaged server layout has signed `upgrade`, `rollback`, and `rollout status|recover|bootstrap` commands (local manifests/trusted keys are operator-supplied; no live systemd verification here). There is no top-level install command, desktop updater, or auto-download/release signing service; the `TsubasaSharp.Update` library and update-feed steps are not a wired desktop/CLI/Android update entry (see [CLI](cli.md) and [Installation](installation.md)).

### Can I import a Clash/Mihomo/sing-box configuration or subscription directly?

No Clash/Mihomo/sing-box, subscription, YAML, or QR-code import is available. The strict Tsubasa client profile (`tsubasa-sharp.client-profile` v1; see [Configuration](configuration.md)) is the only committed client profile format. Tsubasa share URIs are a separate versioned format containing a plaintext password: the UI can import one pasted URI or UTF-8 file through its share dialog, and the CLI can validate/inspect them (see [the Share section in Configuration](configuration.md#share-uris-importexport-and-qr)). There is no QR scanner, subscription converter, or encrypted backup.

### How do I share a profile or server setup, and can I scan a QR code?

A Tsubasa share URI contains the connection settings and a plaintext password. Use the UI's share dialog to import a pasted URI or UTF-8 URI file into a strict client profile; the dashboard can copy a share URI only when the active profile's password is in memory for this run. On the CLI, `setup server` writes the owner-only server config and prints the URI plus a terminal QR (or writes `--uri-file`/`--qr-png`), `share inspect` and `share export` validate while keeping the password out of their output, and `share qr` renders the full URI to the terminal or a PNG. There is no QR scanner, UI QR rendering, or UI file export yet, and these files are not encrypted. See [Share in Configuration](configuration.md#share-uris-importexport-and-qr) and [Security and privacy](security-privacy.md).

### Can I turn on TUN or take over system DNS now?

Not in the desktop UI or on a phone. There is a foreground, elevated CLI `tun --profile PATH`, and there is now **one real privileged TUN normal-lifecycle run in an isolated Linux network namespace** (see [TUN/DNS/rules](tun-dns-rules.md)): it composes the TUN device adapters, TunnelHost OS route/DNS ownership and recovery journal, TCP terminator adapter, Routing, and DNS policy bridge, and it is wired to per-flow proxied UDP and conditional DIRECT. It remains IPv4-scoped with narrow rule semantics; `MATCH,DIRECT` is accepted only when the platform socket protector is available and otherwise refused before start. The temporary DNS bridge still starts with fake-IP and fixed upstreams; DoH/DoT, full DNS policy, and the `data/rule-data` rule bundles remain library-level and are **not wired into `tun` or the UI**. That evidence covers only normal start/forwarding/cleanup in an isolated netns, not leak capture, crash recovery, long soak, performance, Windows Wintun, macOS, or Android acceptance; no gate has passed. Android has a VpnService host with no registered engine: by source it reports Blocked/EngineUnavailable and never Running. The signed Android demo APK artifact produced by the Release workflow is not a usable phone VPN. iOS is unimplemented.

### Does the system-proxy settings page work?

It is wired as an **explicit** capture choice, but acceptance is limited. The Windows WinINet backend supports HTTP/HTTPS only (not SOCKS5); macOS/GNOME report All. Enabling while stopped arms capture, a ready engine applies it, and stop/failure/dispose attempts restore. `Running` needs capture active, HTTP+HTTPS covered, and fresh stats/health evidence, not merely `EngineReady`. The latest evidence records opt-in Windows live WinINet settings/restore and loopback HTTP GET checks passing; Linux/macOS have fake-backend/ViewModel tests only, with no browser/HTTPS E2E. A failed restore keeps capture disabled and does not re-arm on the next Start (`d5e11ab`). If another program changed OS settings, the ledger does not force an overwrite. See [Proxy modes](proxy-modes.md) and [Security and privacy](security-privacy.md); this is not a stable system-wide VPN or kill switch.

## Connections, configuration, and performance

### Why doesn't `socks5` use the profile's FEC/HARQ/reorder settings?

`socks5` and `tun` read the profile's server/port/password settings, but FEC/HARQ/reorder are not applied to their TCP stream paths; the CLI emits an ignored-field warning. These settings only take effect on the corresponding `client`/`server` UDP paths; they must not be expected to improve local proxy latency. `serve` accepts only relay-baseline `fecGeneration=16`, `fecRepairs=0`, `harq=false`, `reorder=false` and rejects other tuning with `E_SERVE_PROFILE_UNSUPPORTED`.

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

No. Android has build/emulator-smoke slices, and `5fa8d0a` commits a VpnService host with consent, notification, and TUN lifecycle plus an engine seam. No engine is registered: by source design it reports Blocked/EngineUnavailable and never Running. At `ae7c4c0` the Release workflow produced a signed Android release APK GitHub Actions artifact (ephemeral self-signed demo key because no persistent Android signing secrets were configured, not production trust), but there is still no usable engine, device acceptance, or public download; mobile fake-TCP is also out of scope. iOS is not implemented. Windows desktop has partial smoke plus the opt-in WinINet loopback checks above; macOS/Linux desktop has not been run and is not accepted.

### Can `version`, `doctor`, or `status` replace a pre-install check or system-service status?

No. `version` only reports the program's own version and checks no updates. `doctor` is offline preflight limited to the executed runtime/executable/crypto self-checks plus explicitly requested profile or listen-address checks; it does not read the password environment variable by default. `status` reads the `tsubasa-sharp.service-state` v1 file that `serve` writes; a missing file yields `stopped` with `state_file_missing`. A fresh heartbeat and a matching live PID/start time are needed for `running`; `health` stays `unknown`, and it does not probe the listening service, system service manager, or user traffic. `setup server` creates files only and never starts `serve`. None proves system proxy, TUN, network reachability, or installation completeness; see the [CLI command reference](cli.md).

### Why can't the UI show per-connection rows or real tunnel latency?

Control events from the mixed listener currently provide aggregate totals across SOCKS5 and HTTP only, with no per-connection detail, so the Connections page explicitly reports it as unavailable. The dashboard latency probe is a direct TCP handshake outside the tunnel, not a measurement of a successful SOCKS5/HTTP stream.

### How do I uninstall and clean up?

If you used the Linux packaging slice, stop the service and run `uninstall.sh`; it keeps `/etc/tsubasa-sharp` by default, while `--purge` removes the default config when the service is inactive. It always preserves rollout state and backups, even with `--purge`. For TUN residue, rerun `tun --profile` with the same journal/interface; do not delete a pending journal. For source builds, stop the program and delete only outputs you produced and profiles/preferences created in your local data directory. If you experimentally enabled the system proxy, restore it first. See [Uninstall, cleanup, and recovery](uninstall-recovery.md) for full steps. Do not remove other people's configuration or system-proxy settings.

### What should I include when reporting a privacy issue or severe connection failure?

Include OS, commands/UI actions, expected vs actual behavior, error text, and time; first remove real server addresses, passwords, environment-variable values, subscriptions, and private domains. Logs/snapshots may contain target-host information; see [Security and privacy](security-privacy.md). There is no committed support SLA or security audit, and credentials should never be pasted publicly.

## Documentation and evidence

### Does passing the docs check mean features are accepted?

No. `scripts/ci/check-docs.py` checks only the zh/en mirror, headings, relative file links, and anchors. It does not run code, fetch external links, or validate security/performance. See [Verification status](verification.md) for code evidence and [Known limitations and roadmap](limitations-roadmap.md) for overall direction.

---

[简体中文](../zh-CN/faq.md) · [English](faq.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 slice evidence (Chinese)](../dev/evidence/m6-m7-slices-zh.md) · [Latest progress evidence (Chinese)](../dev/evidence/plan-progress-2026-12-25-zh.md)