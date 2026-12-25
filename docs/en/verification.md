# Verification status and reading the evidence

> Last updated: 2026-12-25 · Baseline `b9db154` · Status: evidence snapshot; local slice verification, not product acceptance

[简体中文](../zh-CN/verification.md) · **English**

## Bottom line

This is **buildable preview source with local slice verification**, not a releasable tunnel product that has passed the v1.0 gates. The committed [2026-12-25 progress evidence](../dev/evidence/plan-progress-2026-12-25-zh.md) (test snapshot `b9db154`) records a Release build with 0 warnings and 0 errors and **2951 passed, 4 skipped, 0 failed across 25 local test projects**. No G0–G14 gate is fully passed.

The later section records what was executed and what remains fake-platform, static, or unverified. Passing counts prove their local scenarios only—not real-network, real-TUN, real-OS system-proxy (beyond the listed opt-in Windows loopback checks), Android-device, or end-to-end acceptance.

Authoritative detail: [2026-12-25 progress evidence (Chinese)](../dev/evidence/plan-progress-2026-12-25-zh.md), [M6/M7 slice evidence (Chinese)](../dev/evidence/m6-m7-slices-zh.md) for the earlier `315c431` snapshot, and [PLAN](../PLAN.md).

## Latest local Release evidence (`b9db154` test run, `b9db154` packaging baseline)

| Test project | Passed | Skipped |
|---|---:|---:|
| Protocol | 225 | 0 |
| Socks5 | 102 | 0 |
| Crypto | 51 | 0 |
| Obfs | 24 | 0 |
| Config | 94 | 0 |
| Share | 338 | 0 |
| Qr | 47 | 0 |
| Look | 117 | 0 |
| Client.Net | 139 | 0 |
| Dns | 132 | 0 |
| Rules | 342 | 0 |
| Tun | 86 | 0 |
| TcpStack | 28 | 0 |
| Routing | 56 | 0 |
| Client.Relay | 27 | 0 |
| Client.Core | 277 | 1 |
| UpstreamStreams | 22 | 0 |
| Streams | 26 | 0 |
| FakeTcp | 84 | 0 |
| Carrier | 82 | 0 |
| Tun.Runtime | 30 | 0 |
| TunnelHost | 43 | 0 |
| SystemProxy | 210 | 3 |
| Presentation | 190 | 0 |
| Rollout | 179 | 0 |
| **Total (25 projects)** | **2951** | **4** |

The four default-skipped tests are opt-in live/E2E scenarios. The evidence separately records them **passing** on Windows on 2026-12-25 when enabled: `SystemProxy` `WindowsLiveSmokeTests` (2) changed and restored real WinINet settings; `WindowsLiveEngineE2ETests` (1) drove a real CLI relay + mixed SOCKS5/HTTP listener through WinINet for a loopback HTTP GET and restored registry/ledger; `Client.Core` `ClientSessionControllerE2ETests` (1) launched a real CLI process, used loopback relay, and checked cleanup. These are gated by `TSUBASA_SYSTEM_PROXY_LIVE=1` / `TSUBASA_CLI_E2E=1`. They are not part of the 2951 default passes and are not browser/HTTPS or general real-network acceptance. The evidence also reports `check-privacy` 0 findings and `check-package` PASS for static/helper checks only.

The previous `315c431` 16-project snapshot (1906 passed, 1 skipped) remains historical and is **not** the current total. The [PLAN gap audit](../dev/evidence/plan-gap-audit-zh.md) at that snapshot lists earlier gaps; the later work did not close the gates.

## What the newest slices do and do not prove

| Area | Executed in the evidence | Not proved / boundaries |
|---|---|---|
| Mixed local proxy + lifecycle | CLI `relay` + `socks5` one-port SOCKS5 CONNECT and limited HTTP; coordinator, role reporting, restore and fake-backend tests; real Windows loopback HTTP E2E listed above | No HTTP keep-alive/HTTPS plain-proxy E2E, real-browser suite, Linux/macOS live proxy, or leak-free guarantee |
| Setup/serve/share | CLI setup server config/URI/QR, serve config/state heartbeat, share inspect/export/qr tests | No published download, service installer run, firewall change, look-site check, secret encryption, QR scanner, or secret-free automation that needs the URI without `--uri-file` |
| TUN command and libraries | CLI help/validation/composition/error tests; `TunnelHost`/`Tun`/`Dns`/`Rules`/`TcpStack`/Routing/Tun.Runtime tests with injected or fake platforms | **No real privileged TUN run** on Linux `/dev/net/tun` or Windows Wintun; no real OS route/DNS takeover or crash-recovery proof; IPv4 TCP relay only; every DIRECT rule rejected; no proxy UDP |
| Signed rollout + Linux packaging | Rollout unit tests (manifest/signature/digest/ledger/lock/recovery/health), package static/helper checks, `check-package` PASS | No real systemd/install/upgrade/rollback/recover, NativeAOT archive generated here, release signing key/manifest, real key provisioning, or OS acceptance |
| FakeTcp / Carrier / Client.Relay | Library tests; Carrier coordinator state machine with deterministic fakes | Not wired into product data plane, no real adapter/G8/G2 acceptance, no automatic carrier product behavior |
| Android VpnService host | Source/tests for consent, notification, lifecycle and engine seam | No registered production engine factory; by source reports `Blocked`/`EngineUnavailable`, never `Running`; no UI integration, APK acceptance, or device test; not a working phone VPN |
| System proxy | Wired explicit capture in coordinator; Windows backend HTTP/HTTPS; loopback live checks listed above | No browser/HTTPS E2E, no Linux/macOS real OS validation, only apps honoring proxy are affected, no kill switch |

## Performance: targets, not achieved conclusions

README/PLAN targets are goodput geometric mean ≥110%, CPU s/GB ≤90% (80% tier), and p99 not worse. **They are not met globally.**

- G0 cryptography benchmark: C# hot loop 3.028 GB/s vs Go 4.752 GB/s = **63.73%**, below the ≥110% target; 0 managed bytes allocated in that measurement; 300 s soak work set grew 27.25→32.64 MB. Not a G0 pass.
- [Public-link v19 benchmark](../dev/benchmarks/public-links-v19-zh.md): final three-round median goodput at least upstream on only 3/6 paths (NL–E1 and NL–HK tied, CN–NL about +4.25%; E1–E2 99.93%, CN–HK 98.25%, CN–E1 99.33%). CPU/latency not uniformly better; G1/G4/G5 and performance target not passed.
- [M6 Client.Core slice evidence](../dev/evidence/m6-client-core-slice.md): CN–NL `fec8noharq` median goodput 2.7353 vs 2.6239 Mbit/s (about 104.25%), RTT p50 218.57 vs 194.65 ms and client CPU 1.22 vs 0.91 s—both worse. Preset is a candidate, not a global optimum.

## Gates and unverified scope

No v1.0 gate is marked complete. G0–G14 all have unmet evidence; in particular G12 (real TUN/DNS/rules/proxy integration), G13 (TUN performance), and G14 (UI/UX and mobile lifecycle) are **not passed**. Do not turn a local test pass into a gate claim. Open M0–M5 evidence items remain open.

Also unverified: real OS route/DNS mutation or crash recovery for `tun`; Linux/systemd install/upgrade/rollback/recover; NativeAOT release archive; actual release-key provisioning; Dns real DoH/DoT/TLS networking and port-53 takeover; complete DNS-leak tests; full IPv6; browser-level proxy behavior; real Android data plane; iOS (not implemented); security audit or anti-censorship guarantee. Automated tests and CI prove only the tested commit/scenarios.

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

The four skipped live/E2E tests need explicit environment variables and real Windows facilities, as described above; never report a skip as a pass. The documentation checker uses Python 3 standard library only and does not build or fetch external URLs. For the current status, check `docs/dev/evidence/` and the PLAN gate record; counts on this page describe their stated snapshots, not future commits.

---

[简体中文](../zh-CN/verification.md) · [English](verification.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [2026-12-25 progress evidence (Chinese)](../dev/evidence/plan-progress-2026-12-25-zh.md)
