# Tsubasa v1 parity benchmark

Reproducible, measured evidence for whether our tunnel matches the pinned upstream
on the same workload and impaired paths, without a throughput/CPU regression. This
directory is a standalone benchmark harness: it does not touch product code, docs,
existing CI or release workflows, and it never copies upstream source into this repo.

* Upstream reference (read-only, PolyForm Noncommercial - reference/interoperate only):
  `https://github.com/AFK-in-RL/tsubasa` at
  `0fcb1e03fa8871aedeba6797a397129bd3f711ff` (upstream 312.25 plus its following performance fixes).
* Harness: Python 3 standard library only. `workload.py` is copied nowhere and has no
  product dependencies; `parity_bench.py` is the only entry point.
* The harness **does not encode pass/fail thresholds**. It writes machine-readable
  per-round metrics, aggregates, and descriptive noise-aware comparisons. Final
  judgement (parity, regression, acceptable variance) is for the reviewer/root agent.

## Files

| File | Role |
|---|---|
| `parity_bench.py` | CLI: `run`, `compare`, `preflight`, `scenarios`, `adapters`, `build-upstream` |
| `benchlib.py` | adapter schema/registry, scenario matrix, netem specs, statistics, comparisons, Markdown report |
| `linux_env.py` | fresh 3-namespace topology (client / router / server), veth, netem, forwarding counters and UDP block |
| `runner.py` | process lifecycle, readiness, CPU sampling, faults, aggregation, summaries, run-to-run compare |
| `workload.py` | UDP echo server + deterministic load generator (paced or windowed), writes the measurement report |
| `tests/` | unit tests plus one short real loopback workload smoke test |
| `examples/` | templates for the planned final CLI: `our-final-direct.adapter.json` (assumes `--carrier`) and `our-final-tun.adapter.json` (skeleton, not runnable unmodified) |
| `workflows/parity-bench-manual.yml` | inactive manual-only GitHub Actions template; copy to `.github/workflows/` on a temporary branch to dispatch |
| `results/` | committed before-change baseline evidence: `2026-12-26-windows-loopback/` (summary + report + commands) |

## Host requirements

* **Loopback suite** (`--suite loopback`): Linux/macOS/Windows host; no root needed.
  Needs a .NET SDK matching `global.json` and a way to build the pinned upstream
  binaries (Go 1.27.5 for upstream's `go.mod`). It only gives a host-loopback
  no-impairment throughput/CPU baseline. It is **not** cross-network weak-network evidence.
* **Netem suite** (`--suite netem`): Linux, root (or `sudo`), `ip`/`tc` (iproute2),
  `iptables` (for forwarding counters / the UDP-block carrier fault), `sysctl`,
  working network namespaces, and the `sch_netem` kernel module/qdisc. TUN adapter
  runs additionally need `/dev/net/tun` and CAP_NET_ADMIN. GitHub `ubuntu-latest`
  with passwordless sudo has all of this.
* The host used for the Windows baseline was Windows 10 x64, Python 3.14.7,
  .NET SDK 11.0.101, Go 1.27.3, 32 logical CPUs. The only Linux host available
  during this work (kernel 6.18.65) had no `/lib/modules/6.18.65`, so `modprobe
  sch_netem` failed and `tc qdisc add ... netem` returned `Error: Specified qdisc
  kind is unknown`; it also lacked `iptables`. Netem could therefore not be run
  there; no weak-network numbers are claimed from this harness in this change.

## Committed baseline evidence (before-change, loopback only)

`results/2026-12-26-windows-loopback/` (summary.json, report.md, commands.txt) is
the full 3-round local loopback run against the pre-change tree (`work/v1-parity-bench`,
base `a95d58f`): 18/18 cases ok, three settings x two adapters x three rounds on
Windows 10 with **no qdisc, no loss, no reorder, no RTT/jitter and no fault**. It is
**before-change loopback baseline/smoke evidence only**: it neither demonstrates nor
disproves weak-network resilience parity. Host CPU contention produced large variance
(our base rounds ranged 92.42-309.32 Mbps).

| Setting | Delivered Mbps median [min, max] upstream -> ours | CPU us/MiB delivered median upstream -> ours | Delivered Mbps range signal |
|---|---|---|---|
| base | 418.10 [417.46, 433.91] -> 286.24 [92.42, 309.32] | 51,133 -> 103,370 | below baseline range (regression_signal) |
| fec | 273.25 [223.28, 290.18] -> 156.79 [133.34, 237.85] | 55,223 -> 133,154 | overlapping ranges (within_variance) |
| adaptive | 328.01 [295.49, 331.25] -> 309.82 [211.28, 328.61] | 57,035 -> 126,386 | overlapping ranges (within_variance) |

All three `cpu_us_per_mib_delivered` ranges are above baseline (regression_signal).
Delivery-ratio medians were 100% upstream and 99.96/99.94/99.97% for our
base/fec/adaptive. These are descriptive range signals with n=3, not a significance
test or a gate. **No final parity claim is made from this run**; Linux netem (loss,
reorder, RTT, jitter, blackout and UDP-block carrier switch) must still be dispatched
with `workflows/parity-bench-manual.yml` and the final adapter.

## Quick start: local Windows loopback baseline

These are the commands used for `results/2026-12-26-windows-loopback/`.
User-specific paths are shown as placeholders; replace `<USERPROFILE>`, `<REPO>` and `<UPSTREAM_CHECKOUT>` with your checkouts and toolchains.

```bash
# 1. Build the current CLI (framework-dependent; keep bin/Release/net11.0/* near the DLL)
<USERPROFILE>/.dotnet/dotnet.exe build src/TsubasaSharp.Cli/TsubasaSharp.Cli.csproj -c Release --nologo

# 2. Build the pinned upstream binaries from the read-only upstream checkout.
#    build-upstream checks git HEAD equals the pin and that the checkout is clean.
GOTOOLCHAIN=local python scripts/bench/parity/parity_bench.py build-upstream \
  --src <UPSTREAM_CHECKOUT> \
  --out <USERPROFILE>/AppData/Local/Temp/pb-upstream-win \
  --go <USERPROFILE>/AppData/Local/Temp/pb-go/go/bin/go.exe

# 3. Run the no-impairment loopback suite: 3 profiles, 2 adapters, 3 rounds.
python scripts/bench/parity/parity_bench.py run \
  --suite loopback \
  --out <USERPROFILE>/AppData/Local/Temp/pb-runs/final-loopback \
  --rounds 3 --settings base,fec,adaptive \
  --dotnet <USERPROFILE>/.dotnet/dotnet.exe \
  --cli src/TsubasaSharp.Cli/bin/Release/net11.0/TsubasaSharp.Cli.dll \
  --upstream-bin <USERPROFILE>/AppData/Local/Temp/pb-upstream-win \
  --upstream-src <UPSTREAM_CHECKOUT>
```

Each run creates `<out>/run-<UTC>/` with `summary.json` (`tsubasa-parity-run/1`),
`report.md`, and `cases/<scenario>__<adapter>__r<N>/` holding `load-report.json`,
server/client/load/echo logs, and `failure.txt` on a failed case. The CLI prints
`RESULT_SUMMARY`, `RESULT_REPORT`, `RUN_DIR`, and exits non-zero if any case failed
or no case produced results. Cases that are capability gaps or unmet host
requirements are recorded as `skipped` with a reason (never silently dropped and
never scored as zero).

Note for cross-built upstream binaries: `build-upstream` appends the host suffix
(`.exe` on Windows) to target names. If you cross-compile Linux ELF binaries on
Windows (GOOS=linux CGO_ENABLED=0), rename the three outputs to `tsubasa-server`,
`tsubasa-client`, `tsubasa-tun` before shipping them to the Linux host.

## Linux netem run

### GitHub Actions (manual, temporary branch)

`workflows/parity-bench-manual.yml` is **inactive** where it sits. On a temporary
branch, copy it into `.github/workflows/` and dispatch it. It never modifies an
existing CI/release workflow. The template checks out the repo, sets up .NET from
`global.json`, Python 3.12 and Go 1.27.3, installs `iproute2 iptables kmod`, runs
`sudo modprobe sch_netem`, builds the CLI, clones upstream at the exact pin into
`$RUNNER_TEMP` and builds it, runs the unit tests, prints preflight, runs the
benchmark under `sudo env PATH=...`, appends `report.md` to the job summary, and
uploads the run directory + logs + preflight as an artifact even on failure.

```bash
git switch -c tmp/parity-bench-workflow
cp scripts/bench/parity/workflows/parity-bench-manual.yml .github/workflows/parity-bench-manual.yml
git add .github/workflows/parity-bench-manual.yml
git commit -m 'ci: temporary manual parity bench workflow'
git push -u origin tmp/parity-bench-workflow

# Full netem matrix with the two current adapters (upstream-direct vs our-direct):
gh workflow run parity-bench-manual.yml --ref tmp/parity-bench-workflow \
  -f suite=netem -f rounds=3 -f adapters=upstream-direct,our-direct
gh run list --workflow parity-bench-manual.yml --branch tmp/parity-bench-workflow --limit 1
gh run watch <run-id> --exit-status
gh run download <run-id> -n "parity-netem-<run-id>" -D parity-netem-artifacts
```

Useful narrower dispatches while developing:

```bash
# One loss sweep only:
gh workflow run parity-bench-manual.yml --ref tmp/parity-bench-workflow \
  -f suite=netem -f filter='^loss-' -f rounds=2 -f duration=4
# TUN / final CLI templates (edit the template first; see Adapters below):
gh workflow run parity-bench-manual.yml --ref tmp/parity-bench-workflow \
  -f suite=netem -f rounds=3 \
  -f adapters=upstream-direct,our-final-direct \
  -f adapter_files=scripts/bench/parity/examples/our-final-direct.adapter.json
gh workflow run parity-bench-manual.yml --ref tmp/parity-bench-workflow \
  -f suite=netem -f rounds=2 -f adapters=upstream-tun,our-final-tun \
  -f adapter_files=scripts/bench/parity/examples/our-final-tun.adapter.json
```

The workflow's `adapters` input is a comma-separated id list. `adapter_files` is a
comma-separated list of repo-relative JSON files passed as repeated `--adapter-file`.
`duration`/`warmup`/`drain` inputs are optional overrides; empty means per-scenario
defaults. `filter` is a regex over scenario ids. `fail_fast` stops at the first
failed case. Delete the temporary branch/workflow after collecting the artifact;
nothing in the default branch changes.

### Directly on any Linux host with netem

```bash
# preflight prints JSON and exits 0 only when Linux netns+netem+iptables are usable
sudo python3 scripts/bench/parity/parity_bench.py preflight
sudo env "PATH=$PATH" python3 scripts/bench/parity/parity_bench.py run \
  --suite netem --out "$PWD/.parity-runs" --rounds 3 --settings base,fec,adaptive \
  --dotnet "$(command -v dotnet)" \
  --cli "$(find src/TsubasaSharp.Cli/bin/Release -name TsubasaSharp.Cli.dll -not -path '*/ref/*' | head -n 1)" \
  --upstream-bin "$PWD/.cache/upstream-bin" --upstream-src "$PWD/.cache/upstream-src"
```

`--upstream-src` must be a clean checkout at the pinned commit (or pass
`--upstream-commit <pin>` when only binaries are available; a different commit is
rejected unless `--allow-other-upstream`, which is for intentional experiments and
is recorded in `summary.json`). `PATH` must include `dotnet` under sudo; the
workflow passes `sudo env "PATH=$PATH"` for exactly this reason.

## Adapters: parameterization for upstream and the final CLI

An adapter is a JSON document (`tsubasa-parity-adapter/1`) describing server and
client argv templates, per-setting argv fragments, per-transport argv fragments,
readiness regexes, optional env, optional files to materialize per case, and the
carriers/settings it declares. Unknown adapters can be loaded with
`--adapter-file FILE` (one object or `{"adapters": [...]}`); a loaded file
overrides or adds by `id`. Run `adapters` to validate and list:

```bash
python scripts/bench/parity/parity_bench.py adapters \
  --adapter-file scripts/bench/parity/examples/our-final-direct.adapter.json
```

Built-ins (`builtin_adapters()`):

| id | mode | carriers | settings -> flags | notes |
|---|---|---|---|---|
| `upstream-direct` | direct | udp, fake-tcp, auto | base: `-fec=false -harq=false -reorder=false`; fec: `-fec=true -harq=true -reorder=true`; adaptive: `-fec=true -fec-target 1 -harq=true -reorder=true` | both server and client also get `-window none -cc=false -obfs=false -look '' -password ...`; client adds `-calibrate=false -pmtu=false -paths 1`; `-transport udp|faketcp|auto` |
| `upstream-tun` | tun | udp, fake-tcp, auto | same settings as upstream-direct | `tsubasa-tun -mode server/client` inside fresh netns, TUN names `pbtuns`/`pbtunc`, addresses 10.252.0.1/2, MTU 1380; Linux + root + `/dev/net/tun` only |
| `our-direct` | direct | udp only (at a95d58f) | base: `--basic`; fec: `--fec --fec-gen 16 --harq --reorder`; adaptive: `--reorder` (adaptive probing is the CLI default) | current CLI; transport_args for udp is empty; fake-tcp/auto scenarios are recorded as skipped capability gaps |

The upstream flags are chosen to match the three our-side profiles as closely as
possible: `-window none` disables upstream's extra IPv4-total-length window shaping;
`-cc=false`, `-obfs=false`, `-look ''`, `-calibrate=false`, `-pmtu=false`, `-paths 1`
disable upstream features the v1 parity target does not claim. Note the upstream
server and client flag sets differ (`-calibrate`, `-pmtu`, `-paths` exist only on
the client; `-window` exists on both) - the templates encode this. Upstream 0% loss
still runs through its FEC/adaptive code paths; our `base` is plain DATA/FRAG, so
compare base to base, fec to fec, adaptive to adaptive using the profile column.

Template placeholders (whole-token `{setting_args}` / `{transport_args}` expand to
argv lists; other `{name}` placeholders are substituted inside tokens and unknown
names are an error): `{dotnet}`, `{cli_dll}`, `{upstream_server}`,
`{upstream_client}`, `{upstream_tun}`, `{server_wire_addr}`, `{server_ip}`,
`{server_port}`/`{wire_port}`, `{app_listen}`, `{app_port}`, `{client_ip}`,
`{echo_addr}`, `{echo_target}`/`{load_target}`, `{echo_port}`, `{password}`,
`{run_dir}`, `{tun_server_name}`, `{tun_client_name}`, `{tun_server_addr}`,
`{tun_client_addr}`, `{tun_server_ip}`, `{tun_client_ip}`, `{transport}`,
`{setting}`, `{python}`, `{workload_py}`. `server_argv`, `client_argv` and any
`files[].path/content` go through the same renderer; adapter `files` are written
under the case directory (or at an absolute rendered path) before start - useful
for serve configs and TUN profiles. `ready_regex_server`/`ready_regex_client` are
matched against each process's stdout+stderr as readiness.

Examples:

* `examples/our-final-direct.adapter.json` - a runnable-shaped template with id
  `our-final-direct`. It assumes final `client`/`server` accept `--carrier udp|fake-tcp|auto`.
  If the merged CLI uses `--transport`, a profile field, or behind `relay`/`socks5`,
  edit `transport_args`/argv (the harness does not care which flags are used as
  long as they are listed). It maps settings the same way as built-in `our-direct`.
  Pair it explicitly or let auto-pairing match `upstream-direct` by mode.
* `examples/our-final-tun.adapter.json` - skeleton for planned TUN/`serve`. It shows
  `serve --config {run_dir}/server-config.json` vs `tun --profile {run_dir}/tun-profile.json`
  and materialized placeholder files. **It is not runnable unmodified**: fill in
  the final config/profile schema and readiness strings (`ready_regex_*` are
  placeholders). If TUN uses explicit flags instead of profile files, remove
  `files` and put `{tun_server_name}`/`{tun_server_addr}` etc. in argv (see
  built-in `upstream-tun` for the pattern). When the final flags are known, you can
  also promote it into `builtin_adapters()` so `--adapters upstream-tun,our-tun`
  works on the default workflow inputs.

Current-branch baseline limitation: at `a95d58f` the direct `client`/`server`
commands have no `--carrier`/`--transport` option (the carrier option exists only
on relay/socks5), so built-in `our-direct` declares UDP only. Carrier auto-switch
scenarios are therefore skipped for `our-direct` now; they will run once the final
CLI template declares all three carriers / `--carrier auto`.

## Suites and scenarios (`scenarios --suite ...`)

`loopback` (3 scenarios, no qdisc; windowed 128-packet window, 8 s measurement,
1.5 s warmup, 1.2 s drain, 1200-byte payload):
`loopback-throughput-base`, `loopback-throughput-fec`, `loopback-throughput-adaptive`.
No configured loss; at saturation some adapters can still drop at their own socket
buffers, so `delivery_ratio` is reported rather than assumed to be 1.0.

`netem` (23 scenarios; fresh 3-namespace topology per case; netem on both router
egress links; 1200-byte payload):

| Scenario id | Profile | Transport | Impairment / fault |
|---|---|---|---|
| `throughput-clean-{base,fec,adaptive}` (3) | each | udp | no qdisc, windowed 256 packets, 8 s + 1.5 s warmup + 1.2 s drain |
| `loss-{00,01,05,10,20}-fec` and `...-adaptive` (10) | fec / adaptive | udp | `delay 60ms [loss P%] rate 100mbit limit 20000`; 1000 pps, 8 s + 1.5 s + 1.2 s |
| `reorder-25-fec` | fec | udp | `delay 20ms 5ms reorder 25% 50% rate 100mbit limit 20000`; 1000 pps, 6 s + defaults |
| `rtt-20-fec`, `rtt-100-fec`, `rtt-200-fec` | fec | udp | `delay 10ms`/`50ms`/`100ms`, `rate 100mbit limit 20000`; 1000 pps, 6 s |
| `jitter-20-fec`, `jitter-40-fec` | fec | udp | `delay 60ms 20ms` / `delay 80ms 40ms`, `rate 100mbit limit 20000`; 1000 pps, 6 s |
| `recovery-blackout-1s-fec`, `recovery-blackout-1s-adaptive` | fec / adaptive | udp | `delay 20ms rate 100mbit limit 20000`; 500 pps; qdisc loss 100% from t=3.5 s for 1.0 s, then restore; duration 12 s + 1.5 s + 2.0 s |
| `recovery-blackout-3s-fec` | fec | udp | same, 3.0 s blackout; duration 14 s + 1.5 s + 2.0 s |
| `carrier-udp-block-auto` | adaptive | auto | `delay 20ms rate 100mbit limit 20000`; 400 pps; at t=6.0 s iptables mangle FORWARD drops forwarded UDP of the wire port (both directions) and stays blocked; auto carrier must deliver through fake-TCP; duration 26 s + 1.5 s + 2.0 s |

Paced loss/RTT/jitter scenarios send at a fixed offered rate (1000 pps ~ 9.6 Mbit/s)
so delivery is comparable across adapters. Throughput scenarios are windowed
(`--pps 0`) to find each adapter's achievable rate. The measurement window is
between the workload's `PHASE measurement_begin` and `measurement_end` markers;
`warmup` precedes and `drain` follows for each case. Ports are freshly allocated
per case; password is a fresh random throwaway per case and is replaced by
`<password>` in recorded argv. `scenarios --suite netem [--filter REGEX]` prints
the authoritative list; scenario defaults can be overridden with `--duration`,
`--warmup`, `--drain` (for smoke runs only - final evidence should use defaults
and at least 3 rounds).

## Metrics and comparison semantics

From `workload.py`'s report (unique received echoes/sent during measurement):

* `sent`, `echoes_unique`, `duplicates`, `delivery_ratio` (echoes_unique/sent),
  `offered_mbps`, `delivered_mbps` (unique echoed payload bytes over the measurement
  wall time), `bytes_echoed`, RTT stats in ms (`rtt_p50_ms`, `rtt_p95_ms`,
  `rtt_p99_ms`, `rtt_max_ms`, plus min/mean inside `detail`), and 500 ms buckets.
* `tunnel_cpu_seconds`: server + client CPU time (process-tree on Linux via `/proc`,
  sum of descendants; on Windows own-process time via `GetProcessTimes` - the
  managed CLI is one process) sampled at the load generator's measurement markers,
  so it covers the measurement window only. `tunnel_cpu_pct = CPU seconds /
  measurement wall seconds * 100` (100 = one full core; >100 is possible).
  `cpu_us_per_mib_delivered = tunnel CPU seconds * 1e6 / MiB echoed` - lower is
  better for the same delivered work. `loadgen_cpu_pct`/`echo_cpu_pct` are
  recorded separately as workload-side context; they are not part of tunnel cost.
* Fault metrics: `recovery_ms`, `outage_echoes`, `fault_duration_ms`,
  `post_fault_delivery_ratio`, `echoes_after_fault`, plus counter deltas for the
  UDP block (`tcp_forwarded_packets`, `tcp_forwarded_bytes`,
  `udp_dropped_packets_after_fault`).

Fault definitions:

* **Blackout** (qdisc loss 100%): recovery reference is the wall time qdiscs were
  restored. The first echo whose *send* time (receive wall time - RTT from the
  echo header timeline) is at/after the restore timestamp gives `recovery_ms ==
  first_echo_recv - restore_wall`. Echoes arriving 50 ms..restore after the fault
  started are counted as `outage_echoes` but are not recovery evidence.
  `post_fault_delivery_ratio` sums workload 500 ms buckets whose bucket start is
  at/after the reference and leaves a 1 s tail guard before measurement end.
* **UDP block** (persistent): reference is the time the iptables FORWARD jump was
  inserted. Only echoes whose send time is at least 250 ms after the block count
  for recovery, so stale in-flight UDP echoes cannot masquerade as delivered
  traffic. Recovery is first eligible echo receive - block time; TCP forwarded
  packet/byte deltas and dropped-UDP counts come from iptables mangle chain
  counters (dport or sport == wire port). `post_fault_delivery_ratio` uses the same
  bucket rule starting at the block time.
* If no echo qualifies, `recovery_ms` and/or `post_fault_delivery_ratio` are
  `null` (never 0), and the case still reports the rest of its metrics.

Comparison: every metric's aggregate across rounds is `{n, median, mean, min,
max}`. A candidate is flagged only when its whole round range lies above/below the
baseline's whole round range (`above_baseline_range` / `below_baseline_range`),
then labelled `improvement_signal` or `regression_signal` according to
`METRIC_DIRECTIONS`; overlapping ranges are `within_variance`; directionless
metrics are `not_scored`. This is a variance-sensitive descriptive signal, **not a
significance test and not a gate**; fewer than 2 rounds per side sets
`single_round_caveat=true` in each comparison. No fixed thresholds are applied.
Per-run comparisons are embedded in `summary.json`/`report.md` (upstream→our pairs
auto-matched by mode, or explicit `--pair`). Use `compare` for two saved runs:

```bash
python scripts/bench/parity/parity_bench.py compare \
  --baseline runs/baseline/summary.json --candidate runs/candidate/summary.json \
  --pair upstream-direct:our-final-direct --out comparison.json
```

## Final rerun checklist

1. Merge the final shared adaptive rail / fake-TCP / TUN work; build the final CLI
   (`dotnet build ... -c Release`).
2. Confirm or edit adapter flags: `examples/our-final-direct.adapter.json` (carrier
   flag spelling) and `examples/our-final-tun.adapter.json` (config/profile schema,
   argv, readiness). Or promote into `builtin_adapters()`; the built-in `our-direct`
   stays as the a95d58f baseline for before/after comparison.
3. Dispatch the manual workflow on a temporary branch with `suite=netem`,
   `rounds=3`, all profiles, adapters `upstream-direct,our-direct` and optionally
   the TUN pair; download the artifact. Keep the baseline artifact from before the
   final merge for cross-run `compare` (or rely on within-run upstream comparisons).
4. Verify preflight JSON in the artifact shows `netem_available: true`, tools
   resolved, and that no case failed; read explicit `skipped` reasons (e.g. carrier
   auto for an adapter that still declares UDP only).
5. Read `report.md`/`summary.json`: delivery at each loss/reorder/RTT/jitter point,
   delivered Mbps/CPU efficiency in the matched profiles, recovery and post-fault
   delivery for blackout/UDP-block, and the range signals. Record raw artifacts as
   the evidence; do not reduce the gate to a single threshold.

## Known limitations / non-goals

* The committed baseline run is **Windows host loopback only**: no qdisc, no loss,
  no reorder, no RTT/jitter/fault injection. It says nothing about weak-network
  parity or cross-network performance; that requires the Linux netem suite.
* Upstream has many features beyond the selected profile (obfs, QUIC look, PQ,
  CC, multipath paths, relay streams). This harness disables or matches the ones
  our v1 tunnel does not claim and tests only the direct/TUN datagram tunnel
  path. Capability parity for those excluded features is not measured here.
* `carrier-udp-block-auto` is one block point (t=6 s) with one rate/impairment
  profile, for the auto carrier's UDP->fake-TCP switch. It is not a proof for all
  NATs/hostile network stacks; the blackouts cover abrupt outage/restoration.
* Paced scenarios use one offered rate (e.g. 1000 pps), not an adaptive rate sweep.
  The loopback and clean netem scenarios are windowed saturation tests; at
  saturation, application/socket drops are part of the reported delivery ratio.
* Windows CPU sampling covers the CLI process itself; Linux samples the process
  tree. Under GitHub's 2-4 vCPU runners, CPU% >100 can mean the workload and tunnel
  compete for the same cores; compare within the same run/host and keep the
  per-side rounds.
* Network namespaces and `tc netem`, `sysctl`, `iptables` require root; TUN also
  needs `/dev/net/tun`. Non-Linux hosts can only run `loopback` and unit tests.
