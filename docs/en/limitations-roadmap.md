# Known limitations and roadmap

> Last updated: 2026-12-25 · Baseline `b9db154` · Status: preview scope and PLAN direction; not a release-date commitment

[简体中文](../zh-CN/limitations-roadmap.md) · **English**

## Understand the current stage first

The repository has established several **independently testable slices** of the protocol, proxy, obfuscation, configuration, UI, TUN pipeline, DNS, rules, and system proxy, but it is not yet a releasable tunnel product. It is suitable now for source review, laboratory library tests, and manually configured local SOCKS5/HTTP proxy experiments—not for relying on it for anonymity, censorship circumvention, or production remote work.

The authoritative target is [PLAN](../PLAN.md); actual test evidence is on [Verification status](verification.md). This page separates current limitations from planned direction and does not present direction as delivered.

## Current known limitations

### Delivery, installation, and support

- No published formal installer, signed release archive, or automatic update. The verified trial path is still to [build from source](installation.md). The Linux **server packaging slice** (`packaging/linux`) has a build script, SHA256-checking `install.sh`, hardened systemd unit, `uninstall.sh`, and static package checker. `98a089a` adds signed rollout commands `upgrade`, `rollback`, and `rollout status|recover|bootstrap` for that layout; trusted keys/manifests are operator-supplied. None was executed on a live OS here; no NativeAOT archive was generated here; checksums are not signatures; there is no signing-key/manifest generator, client installer, or published archive.
- The committed CLI has `client`, `server`, `relay`, `socks5`, `tun --profile`, `version`/`--version`, `doctor`, `status`, `setup server`, `serve`, `share inspect|export|qr`, `upgrade`, `rollback`, and `rollout status|recover|bootstrap` (see the [CLI command reference](cli.md)). There is no top-level install command or `bench`, look-site probe, download feed, or automatic update. `setup server` only writes an owner-only strict config and share URI/QR or files; it does not install or start a service, change the firewall, or probe remote reachability. `serve` runs the UDP relay in the foreground for relay-baseline tuning only, writes/refreshes service state from bind onward, and stops on Ctrl+C; it does not install or manage a service. `status` only reads that state file: fresh heartbeat plus a matching live PID/start time can show `running`, with `health` still `unknown` and no service-manager or listener probe. `doctor` only runs offline preflight, and `version` does not check for updates. `upgrade`/`rollback`/`rollout` operate only on the Linux packaged server rollout layout or injected test layouts.
- No desktop platform service, privileged helper installation, delivery acceptance for the three desktop shells, Android device acceptance, or iOS implementation; Windows desktop has partial smoke and opt-in WinINet loopback checks only. The Linux unit/install/rollout scripts are validated statically or by helper tests, not live installation, systemd, upgrade/rollback, or recovery. No real privileged TUN run has been executed.
- No formal support channel, response-time commitment, or production-availability guarantee is currently promised.

### Tunnels, carriers, and protocol

- The ordinary UDP path is not the complete upstream-streams data plane; `relay`/`socks5` use in-house provisional TSMS/1, and upstream exit compatibility must not be assumed.
- There is no true slow TCP/TLS carrier or automatic slow fallback; a network where UDP is unavailable or only TCP/443 is allowed may not work at all.
- There is no delivered FakeTcp production carrier, automatic carrier selection, multipath, load balancing, or complete Look/QUIC first-flight behavior. `fa9739a` and `0b76dc1` commit FakeTcp reliable-channel and Carrier-coordinator libraries with tests, and `1bd98fd` adds an authenticated TCP stream client over the UDP relay (`Client.Relay`); they are not wired into the CLI/UI or a real data plane and have no G2/G8 acceptance. Session lifecycle/system-proxy coordination (`6c93eb5`, `48d7033`, `d5e11ab`) is committed; tests include fake backends/ViewModels and the opt-in Windows live loopback checks, but there is no Linux/macOS live or browser/HTTPS E2E acceptance. Even if FakeTcp is wired in later, it should not be advertised as undetectable.
- No post-quantum (PQ) capability and no Clash/Mihomo/sing-box core, YAML/subscription, or other proxy-protocol compatibility.
- Obfuscation is only a PSK UDP outer wrapper, not TLS/QUIC, and hides neither timing nor metadata. It does not promise DPI resistance, unblockability, or undetectability.

### Configuration, UI, and local stream proxy

- Only strict Tsubasa profile v1 is supported: no Clash/Mihomo/sing-box or subscription import and no encrypted profile backup. Tsubasa share URIs are versioned and carry connection settings plus a plaintext password: the UI share dialog imports pasted URIs or UTF-8 files and can copy the active URI only when its password is in memory; CLI `share inspect/export` validates and emits password-free descriptions, `share qr` renders the full URI to terminal/PNG, `setup server` emits URI/QR, and `serve` reads a separate strict server config. There is no QR scanner, UI QR renderer, UI file export, subscription converter, or cloud sync. Redacted export is not restorable and unkeyed checksums are not signatures (see [Share in Configuration](configuration.md#share-uris-importexport-and-qr)).
- The `socks5` command serves an **unauthenticated mixed SOCKS5/HTTP proxy** on the local engine listener (`2956168`): SOCKS5 supports CONNECT; HTTP supports CONNECT and single-request absolute-form plain HTTP. There is no BIND, UDP ASSOCIATE, keep-alive, protocol upgrade, or production flow control/pacing. It ignores profile FEC/HARQ/reorder, and performance is not accepted; the HTTP bridge also has no real-browser or OS-system-proxy end-to-end acceptance yet.
- UI zh/en switching, themes, five-page navigation, and password entry are slice features; partial smoke is not a full interaction or accessibility pass. The password lives only in process memory, needs re-entry after restart, and changing it while connected requires stopping first.
- Connection detail is unavailable (control events report totals only); the latency card is a direct TCP handshake, not tunnel RTT. The log view is bounded, not a durable audit system.

### TUN, DNS, rules, and system proxy

- A foreground privileged CLI `tun --profile` (`2f41ed0`) **does** compose Linux TUN/Windows Wintun adapters (`c2801e4`; Windows requires externally supplied `wintun.dll`), VpnHood.Net.TcpStack behind the terminator boundary (`9b6dff8`), Routing/Dns/Client.Net bridges (`294c6c0`), `TunnelHost` OS route/DNS ownership plus recovery journal, and `Tun.Runtime`. It is IPv4 only, forwards **only TCP**, accepts only `GROUP`, `DOMAIN`/`DOMAIN-SUFFIX` with PROXY/REJECT actions, and a final `MATCH,PROXY`/`MATCH,REJECT`; **every DIRECT rule is rejected** (`E_TUN_RULES_UNSUPPORTED`) to prevent direct bypass looping into the TUN. Proxy UDP is unimplemented. **No real privileged TUN run, real OS route/DNS mutation, crash-recovery proof, DNS port-53 takeover, leak test, desktop UI TUN control, or G12/G13 acceptance exists.**
- DoH/DoT have only offline fake-transport tests, no real TLS/network; do not claim system DNS is encrypted or leak-protected.
- Only a narrow rule subset is wired into CLI `tun`; there is no remote GeoSite/GeoIP/RuleSet dataset download, port/process/GeoIP routing, or complete rule library surface.
- The explicit system-proxy capture coordinator and recovery ledger support Windows WinINet HTTP/HTTPS only (no SOCKS5), macOS, and GNOME/All roles. Enabling while stopped arms, a ready engine applies, and stop/failure/dispose attempts restore; a restore failure keeps proxy capture disabled and does not re-arm on next Start (`d5e11ab`). `Running` requires active capture, HTTP+HTTPS coverage, and fresh stats/health evidence. The latest evidence records opt-in Windows live WinINet settings/restore and loopback HTTP GET checks passing; Linux/macOS have fake-backend/ViewModel tests only, with no browser/HTTPS E2E or leak proof. Not a kill switch.
- `5fa8d0a` commits an Android VpnService host with consent, foreground notification, TUN lifecycle, and an engine seam, but no data-plane engine is registered: by source design it reports Blocked/EngineUnavailable and never Running. There is no deliverable APK, UI integration, or real-device TUN acceptance; iOS is not implemented.

### Verification, performance, and security

- The latest committed progress evidence (`b9db154` test snapshot, 25 projects) records **2951 passed, 4 skipped, 0 failed**; the older M6/M7 `315c431` 1906-pass snapshot is historical. The evidence separately records the four opt-in live/E2E tests passing on Windows. These remain local slices and do not close G0–G14; in particular G12/G13/G14 are not passed and open M0–M5 gates are not closed. No real privileged TUN, real systemd rollout, real-network throughput/loss/latency product validation, or browser/HTTPS system-proxy acceptance exists.
- In the public v19 benchmark, goodput was at least upstream's on only 3/6 paths, and CPU/tail latency were not uniformly better. Long-term targets (for example goodput ≥110%, CPU s/GB ≤90%) are not proven met.
- No security audit, formal cryptography review, real adversary/censorship testing, or third-party compatibility matrix exists. The custom experimental protocol must not be treated as a peer-reviewed production security design.

## Subsequent direction in PLAN

The following comes from PLAN and the gaps listed by the 2026-12-25 evidence. It is **not a dated delivery commitment**, nor does every item imply work has started. Priority and acceptance gates follow the latest PLAN revision.

1. **Fill in real platform hosts and wiring:** connect the TUN packet pipeline, committed TUN device adapters, the VpnHoodTcpTerminator/TcpStack adapter, and Routing bridges to a real session and default routing/dialer; implement Windows/macOS/Linux routing/permissions/helper design, and wire the real runtime combination of DNS, rules, and system proxy. Finish the Android engine factory and end-to-end product wiring.
2. **Complete end-to-end and risk validation:** fill in the actual engine path, real DoH/DoT, system port 53/DNS leaks, real OS system-proxy enable/restore, crash/reinstall and fake-route tests, and check platform exclusion and loop protection.
3. **Pass the remaining client gates:** evaluate G12/G13/G14 using devices, real networks, and complete interactions; TUN performance must meet PLAN's thresholds before it can be claimed as passed.
4. **Continue protocol and performance targets:** advance existing streams/FakeTcp/Carrier/Look slices toward PLAN's production carriers and interoperability, and keep benchmarking and reliability work going. Every optimization needs reproducible data; a candidate configuration is not a global optimum.
5. **Productization and mobile targets:** build on the committed CLI `tun`, `setup server`/`serve`/`share`, signed rollout commands, and Linux packaging slice toward live-validated OS TUN and service installation/rollout, actual release-key provisioning and manifests, reachability checks, published installers, and three-desktop delivery, plus Android engine factory, real VpnService/TUN, and lifecycle targets. iOS is conditional v1.1 scope and is not implemented.

## Safety and scope boundaries the roadmap does not change

- Users must clearly see which mode they are using; the phrase "system VPN" must not disguise an unvalidated TUN.
- Code slices without device/real-OS/real-link validation are not presented as available. When a gap exists, UI unavailable/error hints remain instead of showing a fake success.
- Experimental protocols do not promise undetectability, and future work must not use this roadmap to claim a gate passed early.
- Formal installers, system services, mobile support, and performance acceptance change status only after the relevant code, evidence, and PLAN records are updated.

## What users can do now

On an isolated, authorized network, follow [Quick start](quick-start.md) to build from source, configure a manual local SOCKS5/HTTP proxy, and record issues without submitting real passwords or private addresses. When finished, clean up using [Uninstall, cleanup, and recovery](uninstall-recovery.md), restoring the previous system proxy first if the experimental setting was enabled.

---

[简体中文](../zh-CN/limitations-roadmap.md) · [English](limitations-roadmap.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 slice evidence (Chinese)](../dev/evidence/m6-m7-slices-zh.md)
