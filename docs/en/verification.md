# Verification status and reading the evidence

> Last updated: 2026-12-25 · Baseline `ae7c4c0` · Status: evidence snapshot; local slices and one isolated live run, not product acceptance

[简体中文](../zh-CN/verification.md) · **English**

## Bottom line

This is **buildable preview source with local slice verification**, not a releasable tunnel product that has passed the v1.0 gates. The committed [2026-12-25 progress evidence (Chinese)](../dev/evidence/plan-progress-2026-12-25-zh.md) records a Release build with 0 warnings and 0 errors at `5f1f659`, and **3124 passed, 4 skipped, 0 failed across 26 local test projects**. The later `07f1c52` change only adjusted the UDP handshake test retry and rule-data line endings. **None of G0–G14 has fully passed**, and M6–M9 remain partial.

There are two additional validations closer to real environments: the `34ae414` Linux CLI completed one privileged TUN start/forward/cleanup lifecycle in an isolated network namespace, and proxied UDP echo through a relay. See the [privileged Linux TUN live-run evidence (Chinese)](../dev/evidence/live-tun-relay-2026-12-25-zh.md). They prove only the scenarios listed there, not complete G12/G13 or cross-platform acceptance.

Authoritative detail: [2026-12-25 progress evidence (Chinese)](../dev/evidence/plan-progress-2026-12-25-zh.md), [M6/M7 slice evidence (Chinese)](../dev/evidence/m6-m7-slices-zh.md) for the earlier `315c431` snapshot, and [PLAN](../PLAN.md).

## Latest local Release evidence (`5f1f659` test run)

| Test project | Passed | Skipped |
|---|---:|---:|
| Protocol | 230 | 0 |
| Socks5 | 105 | 0 |
| Crypto | 51 | 0 |
| Obfs | 24 | 0 |
| Config | 94 | 0 |
| Share | 338 | 0 |
| Qr | 47 | 0 |
| Look | 117 | 0 |
| Client.Net | 139 | 0 |
| Dns | 141 | 0 |
| Rules | 345 | 0 |
| Tun | 86 | 0 |
| TcpStack | 28 | 0 |
| Routing | 59 | 0 |
| Client.Relay | 43 | 0 |
| Client.Core | 277 | 1 |
| UpstreamStreams | 22 | 0 |
| Streams | 26 | 0 |
| FakeTcp | 84 | 0 |
| Carrier | 82 | 0 |
| Tun.Runtime | 60 | 0 |
| TunnelHost | 69 | 0 |
| SystemProxy | 210 | 3 |
| Presentation | 190 | 0 |
| Rollout | 179 | 0 |
| Update | 78 | 0 |
| **Total (26 projects)** | **3124** | **4** |

The four default-skipped tests are opt-in live/E2E scenarios. The evidence separately records them **passing** on Windows on 2026-12-25 when enabled: `SystemProxy` `WindowsLiveSmokeTests` (2) changed and restored real WinINet settings; `WindowsLiveEngineE2ETests` (1) drove a real CLI relay + mixed SOCKS5/HTTP listener through WinINet for a loopback HTTP GET and restored registry/ledger; `Client.Core` `ClientSessionControllerE2ETests` (1) launched a real CLI process, used loopback relay, and checked cleanup. These are gated by `TSUBASA_SYSTEM_PROXY_LIVE=1` / `TSUBASA_CLI_E2E=1`. They are not part of the 3124 default passes and are not browser/HTTPS or general real-network acceptance. The evidence also reports `check-privacy` 0 findings and `check-package` PASS for static/helper checks only.

Final baseline `ae7c4c0` CI run `51813734612` is green; Release run `51813733907` also succeeded in all jobs at the same commit, including the signed Android release APK and signed `assemble` release bundle, and produced the GitHub Actions artifact `tsubasa-sharp-release-0.1.0-preview.1` (388227234 bytes). That Android build used an ephemeral self-signed demo key (no persistent Android signing secrets were configured), not production trust; the workflow created no GitHub Release and made no push/deployment, so this is not a public download. The earlier `07f1c52` CI run `51812456734` was also green; the previous `315c431` 16-project snapshot (1906 passed, 1 skipped) stays historical and is not the current total. **Do not treat a test snapshot, CI, or a GitHub Actions artifact as a downloadable installer, live installation acceptance, or a passed gate.**

## What the newest slices do and do not prove

| Area | Executed in the evidence | Not proved / boundaries |
|---|---|---|
| Mixed local proxy + lifecycle | CLI `relay` + `socks5` one-port SOCKS5 CONNECT and limited HTTP; coordinator, role reporting, restore and fake-backend tests; real Windows loopback HTTP E2E listed above | No HTTP keep-alive/HTTPS plain-proxy E2E, real-browser suite, Linux/macOS live proxy, or leak-free guarantee |
| Proxied UDP and Happy Eyeballs | Authenticated UDP extension at relay/`socks5` capabilities `0x108`; per-flow proxy with relay-validated fixed target; authenticated proxied UDP echo direct and through TUN; domain-connect tests for IPv4-first, 250ms staggered start | Best-effort, bounded queue with drop count, no retransmit/ordering, single relay, no auto reconnect; local SOCKS5 listener still has no UDP ASSOCIATE; not tested on public networks/Windows/macOS/Android |
| Setup/serve/share | CLI setup server config/URI/QR, serve config/state heartbeat, share inspect/export/qr tests | No published download, service installer run, firewall change, look-site check, secret encryption, QR scanner, or secret-free automation that needs the URI without `--uri-file` |
| TUN command and libraries | One isolated Linux netns live privileged lifecycle (route/DNS setup, fake-IP, PROXY/REJECT, per-flow UDP, restore after 75-second clean exit); library/injected/fake-platform tests | **Only one Linux normal-path run**; unconditional DIRECT is still rejected, `MATCH,DIRECT` only with platform protector; no leak capture, crash recovery, long soak/performance, Windows Wintun, macOS, or Android live run; no UI TUN control; DoH/DoT and rule-data not wired |
| Signed rollout + Linux packaging | Rollout unit tests (manifest/signature/digest/ledger/lock/recovery/health), package static/helper checks, `check-package` PASS | No real systemd/install/upgrade/rollback/recover, NativeAOT archive generated here, release signing key/manifest, real key provisioning, or OS acceptance |
| Signed update library and Release workflow | 78 `Update` tests (signed-feed verification and HTTPS staging); Release run `51813733907` (`ae7c4c0`, all jobs passed) produced GitHub Actions artifacts including three-platform builds and a signed Android demo APK; the workflow also defines platform scripts and a Linux update feed | Not wired to CLI/desktop UI/Android; no verify-then-execute, unpack, or replace, and no production trust pinning (this Android build used an ephemeral self-signed demo key); artifacts are not a GitHub Release/public download and not live install/systemd acceptance; not a usable updater |
| FakeTcp / Carrier / Client.Relay | Library tests; Carrier coordinator state machine with deterministic fakes | Not wired into product data plane, no real adapter/G8/G2 acceptance, no automatic carrier product behavior |
| Android VpnService host | Source/tests for consent, notification, lifecycle and engine seam | No registered production engine factory; by source reports `Blocked`/`EngineUnavailable`, never `Running`; no UI integration, demo APK acceptance, or device test; not a working phone VPN |
| System proxy | Wired explicit capture in coordinator; Windows backend HTTP/HTTPS; loopback live checks listed above | No browser/HTTPS E2E, no Linux/macOS real OS validation, only apps honoring proxy are affected, no kill switch |

## Performance: targets, not achieved conclusions

README/PLAN targets are goodput geometric mean ≥110%, CPU s/GB ≤90% (80% tier), and p99 not worse. **They are not met globally.**

- G0 cryptography benchmark: C# hot loop 3.028 GB/s vs Go 4.752 GB/s = **63.73%**, below the ≥110% target; 0 managed bytes allocated in that measurement; 300 s soak work set grew 27.25→32.64 MB. Not a G0 pass.
- [Public-link v19 benchmark](../dev/benchmarks/public-links-v19-zh.md): final three-round median goodput at least upstream on only 3/6 paths (NL–E1 and NL–HK tied, CN–NL about +4.25%; E1–E2 99.93%, CN–HK 98.25%, CN–E1 99.33%). CPU/latency not uniformly better; G1/G4/G5 and performance target not passed.
- [M6 Client.Core slice evidence](../dev/evidence/m6-client-core-slice.md): CN–NL `fec8noharq` median goodput 2.7353 vs 2.6239 Mbit/s (about 104.25%), RTT p50 218.57 vs 194.65 ms and client CPU 1.22 vs 0.91 s—both worse. Preset is a candidate, not a global optimum.
- There is no TUN-vs-SOCKS throughput/p99/CPU/RSS comparison and no Android UDP baseline; the G13 performance gate is not passed.

## Gates and unverified scope

No v1.0 gate is marked complete. G0–G14 all have unmet evidence; in particular G12 (real TUN/DNS/rules/proxy integration, with only one Linux normal-path run), G13 (TUN performance), and G14 (UI/UX and mobile lifecycle) are **not passed**. Do not turn a local test pass into a gate claim.

Also unverified: Windows/macOS route/DNS mutation, cross-platform crash recovery or long-term stability for `tun`; Linux/systemd install/upgrade/rollback/recover; a formally signed release archive; actual release-key provisioning; Dns real DoH/DoT/TLS networking and port-53 takeover; complete DNS-leak tests; full IPv6; browser-level proxy behavior; real Android data plane; iOS (not implemented); security audit or anti-censorship guarantee. Automated tests and CI prove only the tested commit/scenarios.

## Reproducing and reading results

Prepare .NET SDK 11.0.101 as in [Installation](installation.md), then from the repository root (use `dotnet` if on PATH):

```bash
~/.dotnet/dotnet.exe build TsubasaSharp.slnx -c Release --nologo -v q
~/.dotnet/dotnet.exe test TsubasaSharp.slnx -c Release --no-build --nologo -v q
python scripts/ci/check-docs.py
```

One project, useful when parallel agents hold bin/obj locks (retry or use a separate output directory; do not kill other processes):

```powershell
& "$env:USERPROFILE\.dotnet\dotnet.exe" test tests/TsubasaSharp.Client.Core.Tests/TsubasaSharp.Client.Core.Tests.csproj -c Release
```

The four skipped live/E2E tests need explicit environment variables and real Windows facilities, as described above; never report a skip as a pass. Exact commands and output for the Linux TUN live run are in the [live-run evidence (Chinese)](../dev/evidence/live-tun-relay-2026-12-25-zh.md); it needs root and an isolated network namespace and is not an everyday install step. Before any manual cleanup of `tun`, follow [Uninstall and recovery](uninstall-recovery.md) and inspect the journal. The documentation checker uses Python 3 standard library only and does not build or fetch external URLs. Counts on this page describe their stated snapshots, not future commits.

---

[简体中文](../zh-CN/verification.md) · [English](verification.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [2026-12-25 progress evidence (Chinese)](../dev/evidence/plan-progress-2026-12-25-zh.md) · [Linux TUN live-run evidence (Chinese)](../dev/evidence/live-tun-relay-2026-12-25-zh.md)