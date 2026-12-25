# Verification status and reading the evidence

> Last updated: 2026-12-25 · Status: evidence snapshot; local slice verification, not product acceptance

[简体中文](../zh-CN/verification.md) · **English**

## Bottom line

This is currently **buildable preview source with local slice verification**, not a releasable tunnel product that has passed the v1.0 gates. The latest M6/M7 integration evidence (2026-12-25, snapshot `315c431`) records a solution Release build with 0 warnings and 0 errors and **1906 passed, 1 skipped, 0 failed across 16 test projects**. That proves only the library/local paths those tests cover; it does not establish real-network, real-TUN, real-OS-proxy, Android-device, or complete M6/M7 acceptance. That snapshot **does not include** the later HTTP/mixed listener, CLI diagnostics, Share/QR libraries, FakeTcp/Carrier, VpnService host, lifecycle coordination, TUN adapters, or current uncommitted in-progress changes.

Authoritative detail: [M6/M7 client slice integration evidence](../dev/evidence/m6-m7-slices-zh.md) (Chinese). Project targets: [PLAN](../PLAN.md).

## Test distribution in the evidence snapshot

| Test project | Passed | Skipped | What it alone does not prove |
|---|---:|---:|---|
| Protocol | 158 | 0 | Complete upstream-streams data plane or real network |
| Socks5 | 44 | 0 | Production-grade forwarding performance/security or Clash compatibility |
| Crypto | 51 | 0 | A cryptography audit or post-quantum capability |
| Obfs | 24 | 0 | Complete TLS, undetectability, or resistance to traffic analysis |
| FakeTcp | 83 | 0 | Production carrier integration, real TUN, or cross-host performance |
| Look | 117 | 0 | A complete QUIC/TLS handshake or browser emulation |
| Config | 94 | 0 | Product CLI acceptance, install/upgrade flows, or a complete client profile |
| UpstreamStreams | 22 | 0 | CLI/SOCKS5 is wired to upstream streams |
| Streams | 26 | 0 | Complete flow-control or compression capability |
| Carrier | 45 | 0 | Runtime carrier switching or a G8 pass |
| Client.Net | 139 | 0 | Real TUN, full IPv6, or cross-platform routing |
| Dns | 132 | 0 | Real DoH/DoT/TLS networking or port-53 takeover |
| Rules | 342 | 0 | Remote dataset download or wired session routing |
| SystemProxy | 201 | 1 | Real OS proxy changes/restoration; the single skip is an environment-gated smoke |
| Client.Core | 262 | 0 | End-to-end connection success or durability guarantees beyond the password path |
| Presentation | 166 | 0 | All three desktop UIs / Android-device UI, accessibility, or a G14 pass |
| **Total (16 projects)** | **1906** | **1** | Local Release, unit/fake-backend/temp-file scenarios |

The skipped item is not counted as passed. See the respective evidence pages for separate M1–M5 slice results; do not simply add 1906 to them and present the sum as product passes.

## Work after the snapshot that is not in this table

This table is the M6/M7 slice evidence at `315c431`, not a full test summary of the current working tree. Later merged feature commits include:

- `caf2e57`: HTTP proxy bridge and the SOCKS5/HTTP mixed-listener library;
- `a1e69ed`: the `version`, offline `doctor`, and read-only `status` CLI baselines;
- `6aa92d5`: the Share library for versioned URIs, password generation, and redacted import/export;
- `2956168`: the CLI local engine listener now serves HTTP alongside SOCKS5;
- `fa9739a`: FakeTcp production connections through a reliable endpoint (library/tests);
- `0b76dc1`: stateful UDP/fake-TCP Carrier coordinator (library/tests, fail-closed when blocked);
- `5fa8d0a`: Android VpnService host with consent, foreground notification, TUN lifecycle, and an engine seam; no engine is registered;
- `6c93eb5` and `48d7033`: honest client lifecycle/system-proxy capture coordination and actual mixed-listener role reporting;
- `068704c`: terminal/PNG QR rendering library for share URIs;
- `c2801e4`: Linux TUN and Windows Wintun device adapter libraries with unit tests.
- `fe7104a`: CLI `setup server`, `serve`, and `share inspect/export`;
- `07c7488`: UI share URI/file import, first-run CTA, and dashboard copy when a password is in memory;
- `c8668f7`: setup reachable-host selection, default listen `0.0.0.0`, terminal QR and owner-only `--uri-file`/`--qr-png`, with secret-free JSON;
- `294c6c0`: Routing adapters bridging Rules/Dns/Client.Net (library, 56 offline tests per its commit);
- `9b6dff8`: VpnHoodTcpTerminator adapter behind the `Client.Net` terminator boundary (library/tests);
- `1bd98fd`: Client.Relay authenticated TCP stream client over the UDP relay (library/tests);
- `fac46c2`: Linux server packaging scripts, hardened systemd unit, uninstaller, and static package checker (not OS-executed in this documentation environment; NativeAOT publish not verified here);
- `b0dcf22` and `14d2db3`: Android foreground-notification API guards and a CLI AOT mixed-proxy smoke-test adjustment, not product acceptance.
- `2e0d50a` (current HEAD at this sync): CI workflow steps to run the bilingual docs and Linux packaging static checks; no product capability change, and this documentation environment did not verify a CI run.

These commits are not among the 1906 passes above, and none adds a v1.0 gate-pass conclusion. The later libraries have their own committed unit tests but are not accepted end to end. The Android host has no registered data-plane engine and by source never reaches `Running`; lifecycle/system-proxy coordination has fake-backend/ViewModel tests only and no real-OS validation. The TUN device adapters, TcpStack adapter, Routing bridges, and Client.Relay are library-level and not wired into a product session. The Linux packaging slice has static checks only here; installation and systemd were not executed on a live OS. This sync updated documentation and ran the docs checker only; it does not claim a fresh .NET test run for these later commits.

Earlier local documentation spot checks (on the `c2801e4` baseline, before the `fac46c2` sync) ran targeted Release tests on committed projects: Client.Core **275**, Presentation **170**, SystemProxy **201 passed / 1 skipped**, Carrier **82**, FakeTcp **84**, Share **338**, and Tun **86** passed, with 0 failed (the one SystemProxy skip is environment-gated). These are separate local spot checks, not the 1906 integration record, and do not cover later commits or close gates. Check “Gates and unverified scope” below for live OS proxy behavior, Android devices, and other boundaries.

The [PLAN gap audit](../dev/evidence/plan-gap-audit-zh.md) for `315c431` records the G0–G14 gaps at that point; the later commits above did not close those gates. When judging whether a working-tree result represents the current state, check the commit, test scope, and date together.

## Reproducing the run

Prepare .NET SDK 11.0.101 as described on the [Installation page](installation.md). From the repository root, replace `~/.dotnet/dotnet.exe` with `dotnet` if it is on PATH:

```bash
# For this repository's Release source verification only
~/.dotnet/dotnet.exe build TsubasaSharp.slnx -c Release --nologo -v q
~/.dotnet/dotnet.exe test TsubasaSharp.slnx -c Release --no-build --nologo -v q
```

If parallel agents hold `obj/`/`bin/` locks, use a separate output directory for one test project or retry after the lock is released; do not kill another agent's processes. Example of rerunning one project independently:

```powershell
& "$env:USERPROFILE\.dotnet\dotnet.exe" test tests/TsubasaSharp.Client.Core.Tests/TsubasaSharp.Client.Core.Tests.csproj -c Release
```

Document mirror/link checking (Python 3 standard library, no build):

```bash
python scripts/ci/check-docs.py
```

## Performance: targets, not achieved conclusions

PLAN and the [README](../../README.md) require throughput, CPU, tail latency, and reliability not to regress against the upstream proxy. Long-term targets include goodput geometric mean ≥110%, CPU s/GB ≤90% (with an 80% target tier), and p99 not worse. **These are acceptance targets; current evidence does not show all of them met.**

- [Public-link v19 benchmark](../dev/benchmarks/public-links-v19-zh.md): in the final three-round local results, median goodput was at least as good as upstream for only 3/6 paths (NL–E1 and NL–HK tied, CN–NL about +4.25%; E1–E2 99.93%, CN–HK 98.25%, CN–E1 99.33%). CPU and latency were not uniformly better; G1/G4/G5 and the performance target are not passed.
- [M6 Client.Core slice evidence](../dev/evidence/m6-client-core-slice.md): for CN–NL, `fec8noharq` had median goodput 2.7353 vs 2.6239 Mbit/s (about 104.25%), but RTT p50 was 218.57 vs 194.65 ms and client CPU was 1.22 vs 0.91 s—both worse. The preset is therefore a candidate, not a global optimum or a guarantee for every network.
- Android emulator smoke and successful CI builds are not device acceptance; there are no new TUN performance (G13) data.

## Gates and unverified scope

No v1.0 gate is marked globally complete. G12 (real TUN/DNS/rules/system-proxy integration), G13 (TUN performance), and G14 (UI/UX and mobile lifecycle) are **not passed**, and open M0–M5 evidence items remain open. Limitations listed by the evidence include:

- No wired product TUN adapter, product-level VpnHood/user-space TCP termination, or end-to-end real system routing/helper path. TUN device adapters (`c2801e4`), the VpnHoodTcpTerminator adapter (`9b6dff8`), routing bridges (`294c6c0`), TcpStack, and FakeTcp/Carrier remain libraries with tests, not a session.
- No live OS system-proxy enable/disable/restore tests; no real DoH/DoT TLS network tests, complete DNS-leak tests, or port-53 takeover.
- Only partial Windows desktop smoke; no delivery acceptance for the three desktop shells, Android device, or iOS implementation.
- No complete engine end-to-end, throughput/loss/latency validation, security audit, or anti-censorship guarantee.
- Automated tests, privacy scans, and CI prove only the tested commit and scenarios; they do not cover a user's private network, third-party software compatibility, or untested failure modes.

For the latest status, check `docs/dev/evidence/` and the PLAN gate record. Dates and test counts on this page are not a promise about future commits.

---

[简体中文](../zh-CN/verification.md) · [English](verification.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 slice evidence (Chinese)](../dev/evidence/m6-m7-slices-zh.md)
