# Known limitations and roadmap

> Last updated: 2026-12-25 · Baseline `ae7c4c0` · Status: preview scope and PLAN direction; not a release-date commitment

[简体中文](../zh-CN/limitations-roadmap.md) · **English**

## Understand the current stage first

The repository has established several **independently testable slices** of the protocol, proxy, obfuscation, configuration, UI, TUN pipeline, DNS, rules, system proxy, packaging, and update work. Two validations have moved closer to real environments: one privileged TUN start/forward/cleanup in an isolated Linux network namespace, and proxied UDP echo through a relay. This is still not a releasable tunnel product: it does not justify calling it a complete VPN or promising censorship resistance, anonymity, or production remote work.

The authoritative target is [PLAN](../PLAN.md); actual test evidence is on [Verification status](verification.md) and in the [latest progress evidence (Chinese)](../dev/evidence/plan-progress-2026-12-25-zh.md). This page separates current limitations from planned direction and does not present direction as delivered.

## Current known limitations

### Delivery, installation, and support

- There is no publicly released formal installer, signed public download, or automatic update. The verified trial path remains to [build from source](installation.md). The Release workflow (three-platform CLI/desktop, Android self-signed demo APK, Windows/macOS packaging scripts, Linux manifest/update feed) succeeded at `ae7c4c0` in run `51813733907`, producing the GitHub Actions artifact `tsubasa-sharp-release-0.1.0-preview.1` (388227234 bytes). It is not a GitHub Release, public release, or download channel; Windows/macOS scripts were not run live and this Android build used an ephemeral self-signed demo key. The Linux **server packaging slice** (`packaging/linux`) and signed rollout commands still have static/helper tests only, not live Linux/systemd validation; checksums are not signatures, and there is no client installer.
- The committed CLI has `client`, `server`, `relay`, `socks5`, `tun --profile`, `version`/`--version`, `doctor`, `status`, `setup server`, `serve`, `share inspect|export|qr`, `upgrade`, `rollback`, and `rollout status|recover|bootstrap` (see the [CLI command reference](cli.md)). There is no top-level install command, `bench`, look-site probe, or wired automatic-update entry. `setup server` only writes an owner-only strict config and share URI/QR or files; it does not install or start a service, change the firewall, or probe remote reachability. `serve` runs the UDP relay in the foreground for relay-baseline tuning only; `status` only reads that state file and keeps `health` as `unknown`, without probing the service manager or listener. `doctor` only runs offline preflight, and `version` does not check updates. `upgrade`/`rollback`/`rollout` operate only on the Linux packaged server rollout layout or injected test layouts.
- The `TsubasaSharp.Update` library can verify a signed feed and stage over HTTPS, and Release run `51813733907` at `ae7c4c0` produced a signed update-feed Actions artifact; however, neither the library nor the feed is wired into the CLI, desktop UI, or Android, and it does not verify-then-execute, unpack, or replace downloaded objects. It is not a usable updater.
- No desktop platform service, privileged helper installation, delivery acceptance for the three desktop shells, Android device acceptance, or iOS implementation. Desktop validation is still limited to partial Windows smoke, opt-in WinINet loopback checks, and the isolated Linux netns CLI TUN path. No formal support channel, response-time commitment, or production-availability guarantee is currently promised.

### Tunnels, carriers, and protocol

- The ordinary UDP path is not the complete upstream-streams data plane; `relay`/`socks5` use in-house provisional TSMS/1, and upstream exit compatibility must not be assumed. Relay and local `socks5` now proxy per-flow UDP (handshake capabilities `0x108`: streams `0x8` plus UDP extension `0x100`; the legacy `0x8` string in command help may lag). It is best-effort with a bounded queue, a single relay, no automatic reconnect, and each flow pinned to a relay-validated fixed target; one authenticated proxied UDP echo has live evidence. The local SOCKS5 listener remains TCP CONNECT only and has no UDP ASSOCIATE; reliable retransmission, congestion guarantees, and a complete UDP product surface are absent.
- There is no true slow TCP/TLS carrier or automatic slow fallback; a network where UDP is unavailable or only TCP/443 is allowed may not work at all. Happy Eyeballs is an IPv4-first, 250ms-stagger slice, not complete carrier-grade connection management.
- There is no delivered FakeTcp production carrier, automatic carrier selection, multipath, load balancing, or complete Look/QUIC first-flight behavior. FakeTcp/Carrier/`Client.Relay` library slices (`fa9739a`, `0b76dc1`, `1bd98fd`) are not wired into the CLI/UI or a real data plane and have no G2/G8 acceptance. Even if FakeTcp is wired in later, it should not be advertised as undetectable.
- No post-quantum (PQ) capability and no Clash/Mihomo/sing-box core, YAML/subscription, or other proxy-protocol compatibility. Obfuscation is only a PSK UDP outer wrapper, not TLS/QUIC, and hides neither timing nor metadata. It does not promise DPI resistance, unblockability, or undetectability.

### Configuration, UI, and local stream proxy

- Only strict Tsubasa profile v1 and the separate strict server config are supported: no Clash/Mihomo/sing-box or subscription import and no encrypted profile backup. Tsubasa share URIs carry connection settings plus a plaintext password: the UI share dialog imports pasted URIs or UTF-8 files and copies the active URI only when its password is in memory; CLI `share inspect/export` validates and emits password-free descriptions, `share qr` renders the full URI to terminal/PNG. There is no QR scanner, UI QR renderer, UI file export, subscription converter, or cloud sync. Redacted export is not restorable and unkeyed checksums are not signatures (see [Share in Configuration](configuration.md#share-uris-importexport-and-qr)).
- The `socks5` command serves an **unauthenticated mixed SOCKS5/HTTP proxy** on the local engine listener: SOCKS5 supports CONNECT; HTTP supports CONNECT and single-request absolute-form plain HTTP. The local listener has no BIND, UDP ASSOCIATE, keep-alive, or protocol upgrade. It ignores profile FEC/HARQ/reorder, and performance is not accepted; the HTTP bridge has no real-browser or OS-system-proxy end-to-end acceptance yet.
- UI zh/en switching, themes, navigation, and password entry are slice features; partial smoke is not a full interaction or accessibility pass. The password lives only in process memory, needs re-entry after restart, and changing it while connected requires stopping first. There is no UI TUN switch, rule editor, update entry, or Android engine.
- Connection detail is unavailable (control events report totals only); the latency card is a direct TCP handshake, not tunnel RTT. The log view is bounded, not a durable audit system.

### TUN, DNS, rules, and system proxy

- The foreground elevated CLI `tun --profile` composes device adapters, TunnelHost OS route/DNS ownership with recovery journal, the TCP terminator, Routing, and the DNS policy bridge. One real run in an isolated Linux netns validated normal start/stop, IPv4 routes and DNS writes, fake-IP, domain PROXY/REJECT, per-flow relay UDP, and cleanup/restore on normal exit. **That is not full acceptance**: there is no leak capture, crash recovery, long soak, performance, Windows Wintun, macOS, or Android device run, and no UI TUN control. G12/G13 and the other gates remain unpassed.
- `tun` is currently IPv4-only with a narrow rule subset (at most 1 MiB: `GROUP` plus `DOMAIN`/`DOMAIN-SUFFIX` with `PROXY`/`REJECT`, and a final `MATCH,PROXY`/`MATCH,REJECT`/`MATCH,DIRECT`; non-MATCH DIRECT is refused). `MATCH,DIRECT` is accepted only when the platform socket protector is available and otherwise refused before start; only cached names use fake-IP, while misses resolve by protected direct DNS. Linux needs root/CAP_NET_ADMIN, `/dev/net/tun`, iproute2, and `resolvectl` or `resolvconf`; Windows needs an externally supplied `wintun.dll` (not shipped in the repository). DNS uses fixed default upstreams by default, an optional OS sink override, and `--linux-dns-backend resolvconf` writes `/etc/resolv.conf` with exact journal-based restore. This temporary wiring is not DoH/DoT encryption.
- DoH/DoT libraries have tests but are not wired into `tun` or the UI, and there is no real-TLS upstream switching, complete DNS policy, system port-53 takeover, or leak proof. Do not claim system DNS is encrypted or leak-protected.
- The repository bundles `data/rule-data` rule data (v2fly GeoSite, MetaCubeX GeoIP-lite, and rulesets with a SHA256 manifest and derivative-data licensing) and a library loader; **it is not wired into CLI `tun` or the UI**. There is no remote dataset download, port/process/GeoIP routing, or complete rule-library surface.
- The explicit system-proxy capture coordinator supports Windows WinINet HTTP/HTTPS only (no SOCKS5), macOS, and GNOME/All roles. Enabling while stopped arms, a ready engine applies, and stop/failure/dispose attempts restore; a restore failure keeps proxy capture disabled and does not re-arm on next Start (`d5e11ab`). `Running` requires active capture, HTTP+HTTPS coverage, and fresh stats/health evidence. Opt-in Windows WinINet loopback checks exist; Linux/macOS have fake-backend/ViewModel tests only, with no browser/HTTPS E2E or leak proof. Not a kill switch.
- Android has a VpnService host with consent, foreground notification, TUN lifecycle, and an engine seam, but no data-plane engine is registered: by source design it reports Blocked/EngineUnavailable and never Running. The Release workflow produced an Android demo APK GitHub Actions artifact (ephemeral self-signing this run), but there is no registered engine, device acceptance, or public download. iOS is not implemented.

### Verification, performance, and security

- The latest build/test snapshot (`5f1f659`; later changes only test retry and rule-data line endings) records **26 projects, 3124 passed, 4 skipped, 0 failed**, with zero build warnings/errors. Evidence also records opt-in live/E2E tests and the isolated Linux netns TUN normal run. These remain local slices: **none of G0–G14 has passed**, M6–M9 remain partial, and a test total is not acceptance. Real systemd rollout, real-network throughput/loss/latency product validation, and browser/HTTPS system-proxy acceptance are still missing.
- In the public v19 benchmark, goodput was at least upstream's on only 3/6 paths, and CPU/tail latency were not uniformly better. Long-term targets (for example goodput ≥110%, CPU s/GB ≤90%) are not proven met.
- No security audit, formal cryptography review, real adversary/censorship testing, or third-party compatibility matrix exists. The custom experimental protocol must not be treated as a peer-reviewed production security design.

## Subsequent direction in PLAN

The following comes from PLAN and the gaps listed by current evidence. It is **not a dated delivery commitment**, nor does every item imply work has started. Priority and acceptance gates follow the latest PLAN revision.

1. **Fill in real platform hosts and wiring:** extend the validated Linux TUN path toward complete platform lifecycle and helper design, Windows/macOS, and later an Android engine factory; wire existing DoH/DoT policy, rule data, and fuller DNS/routing into the real runtime and finish desktop/mobile product end-to-end wiring.
2. **Complete end-to-end and risk validation:** add real engine paths, system port-53/leak checks, real OS system-proxy enable/restore, crash/reinstall and fake-route tests, and platform-exclusion/loop protection; expand UDP reliability/capacity/failure-recovery evidence before changing its limits.
3. **Pass the remaining client gates:** evaluate G12/G13/G14 using devices, real networks, and complete interactions; TUN performance must meet PLAN's thresholds before it can be claimed as passed.
4. **Continue protocol and performance targets:** advance existing streams/FakeTcp/Carrier/Look slices toward PLAN's production carriers and interoperability, and keep benchmarking and reliability work going. Every optimization needs reproducible data.
5. **Productization and release:** build on the successful Release workflow artifacts, signed update library, and Linux packaging slice toward live installation and system-service validation, release trust (production signing/notarization/keys), installers, and update execution/rollback; do not promise public downloads before validation.

## Safety and scope boundaries the roadmap does not change

- Users must clearly see which mode they are using; the phrase "system VPN" must not disguise an unvalidated TUN.
- Code slices without device/real-OS/real-link validation are not presented as available. When a gap exists, UI unavailable/error hints remain instead of showing a fake success.
- Experimental protocols do not promise undetectability, and future work must not use this roadmap to claim a gate passed early.
- Formal installers, system services, mobile support, and performance acceptance change status only after the relevant code, evidence, and PLAN records are updated.

## What users can do now

On an isolated, authorized network, follow [Quick start](quick-start.md) to build from source, configure a manual local SOCKS5/HTTP proxy, and record issues without submitting real passwords or private addresses; Linux experimenters should evaluate [CLI TUN](tun-dns-rules.md) only within its current boundaries in an isolated environment. When finished, clean up using [Uninstall, cleanup, and recovery](uninstall-recovery.md), restoring the previous system proxy first if the experimental setting was enabled.

---

[简体中文](../zh-CN/limitations-roadmap.md) · [English](limitations-roadmap.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 slice evidence (Chinese)](../dev/evidence/m6-m7-slices-zh.md) · [Latest progress evidence (Chinese)](../dev/evidence/plan-progress-2026-12-25-zh.md)