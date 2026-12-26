# Tsubasa parity benchmark report

Generated: 2026-12-26T13:05:56Z

- Suite: `loopback`; rounds requested: 3; scenario count: 3
- Host: Windows 10 AMD64 / AMD64; kernel: 10; CPU count: 32
- CPU model: Intel64 Family 6 Model 173 Stepping 1, GenuineIntel
- Hostname: Soar-ECS
- Adapters: `upstream-direct` (direct, carriers: udp,fake-tcp,auto), `our-direct` (direct, carriers: udp)

## Scenario matrix

| Scenario | Setting | Transport | Impairment / fault |
|---|---|---|---|
| loopback-throughput-base | base | udp | host loopback, no qdisc |
| loopback-throughput-fec | fec | udp | host loopback, no qdisc |
| loopback-throughput-adaptive | adaptive | udp | host loopback, no qdisc |

Run results: ok=18

## Delivery, throughput and latency

Cells: median [min, max] across completed rounds. Delivered Mbps counts unique measurement payload bytes echoed. RTT is the application round trip through the tunnel.

| Scenario | Setting | Adapter | n | Delivered Mbps | Delivery % | RTT p50 ms | RTT p95 ms | RTT p99 ms |
|---|---|---|---:|---:|---:|---:|---:|---:|
| loopback-throughput-adaptive | adaptive | our-direct | 3 | 309.82 [211.28, 328.61] | 99.97 [99.94, 99.97] | 1.12 [0.79, 1.13] | 2.30 [1.97, 2.54] | 5.66 [4.14, 6.55] |
| loopback-throughput-adaptive | adaptive | upstream-direct | 3 | 328.01 [295.49, 331.25] | 100.00 [100.00, 100.00] | 3.46 [3.45, 3.53] | 5.07 [4.99, 6.15] | 9.20 [8.24, 17.80] |
| loopback-throughput-base | base | our-direct | 3 | 286.24 [92.42, 309.32] | 99.96 [99.84, 99.97] | 0.77 [0.28, 1.22] | 1.78 [0.79, 2.66] | 5.67 [1.57, 5.90] |
| loopback-throughput-base | base | upstream-direct | 3 | 418.10 [417.46, 433.91] | 100.00 [100.00, 100.00] | 2.45 [2.35, 2.46] | 4.98 [4.50, 5.09] | 9.63 [8.70, 10.11] |
| loopback-throughput-fec | fec | our-direct | 3 | 156.79 [133.34, 237.85] | 99.94 [99.93, 99.96] | 1.30 [1.25, 1.46] | 3.34 [3.17, 3.75] | 10.71 [10.14, 13.96] |
| loopback-throughput-fec | fec | upstream-direct | 3 | 273.25 [223.28, 290.18] | 100.00 [99.93, 100.00] | 3.50 [3.39, 3.50] | 5.37 [5.08, 7.38] | 9.46 [7.13, 26.11] |

## Tunnel CPU efficiency and fault recovery

Tunnel CPU is server+client process-tree CPU time sampled between the workload measurement_begin/measurement_end markers. Percent is that CPU time divided by measurement wall time (1.00 = one full core consumed). µs/MiB is tunnel CPU seconds per delivered MiB (server+client combined).

| Scenario | Adapter | n | Tunnel CPU s | Tunnel CPU % | CPU µs/MiB delivered | Recovery ms | Post-fault delivery % |
|---|---|---:|---:|---:|---:|---:|---:|
| loopback-throughput-adaptive | our-direct | 3 | 31.156 [25.828, 37.344] | 389.4 [322.8, 466.8] | 126386.0 [99417.4, 128183.2] | — | — |
| loopback-throughput-adaptive | upstream-direct | 3 | 17.312 [16.578, 17.844] | 216.4 [207.2, 223.0] | 57035.4 [54803.3, 58823.1] | — | — |
| loopback-throughput-base | our-direct | 3 | 26.219 [14.188, 28.219] | 327.7 [177.3, 352.7] | 103370.2 [88880.5, 160963.2] | — | — |
| loopback-throughput-base | upstream-direct | 3 | 20.516 [20.359, 21.125] | 256.4 [254.5, 264.1] | 51133.1 [51050.5, 51452.4] | — | — |
| loopback-throughput-fec | our-direct | 3 | 20.422 [16.125, 30.203] | 254.8 [201.6, 377.5] | 133154.5 [126802.0, 136334.1] | — | — |
| loopback-throughput-fec | upstream-direct | 3 | 14.391 [12.047, 15.188] | 179.9 [150.6, 189.8] | 55222.5 [54874.2, 56569.7] | — | — |

## Noise-aware signals versus baseline

The only signal rule is whether candidate round ranges and baseline round ranges overlap. It is descriptive and variance-sensitive, not a significance test or a gate. Fewer than 2 rounds per side is flagged in machine-readable output; treat those rows as smoke evidence only.

| Scenario | Candidate vs baseline | Metric | Baseline median [range] | Candidate median [range] | Position / signal |
|---|---|---|---|---|---|
| loopback-throughput-adaptive | our-direct vs upstream-direct | cpu_us_per_mib_delivered | 57035.39 [54803.27, 58823.09] | 126385.97 [99417.35, 128183.20] | above_baseline_range / regression_signal |
| loopback-throughput-adaptive | our-direct vs upstream-direct | delivered_mbps | 328.01 [295.49, 331.25] | 309.82 [211.28, 328.61] | overlapping_ranges / within_variance |
| loopback-throughput-adaptive | our-direct vs upstream-direct | delivery_ratio | 1.00 [1.00, 1.00] | 1.00 [1.00, 1.00] | below_baseline_range / regression_signal |
| loopback-throughput-adaptive | our-direct vs upstream-direct | duplicates | 0.00 [0.00, 0.00] | 0.00 [0.00, 0.00] | overlapping_ranges / within_variance |
| loopback-throughput-adaptive | our-direct vs upstream-direct | rtt_max_ms | 47.64 [29.17, 63.16] | 58.17 [57.99, 59.41] | overlapping_ranges / within_variance |
| loopback-throughput-adaptive | our-direct vs upstream-direct | rtt_p50_ms | 3.46 [3.45, 3.53] | 1.12 [0.79, 1.13] | below_baseline_range / improvement_signal |
| loopback-throughput-adaptive | our-direct vs upstream-direct | rtt_p95_ms | 5.07 [4.99, 6.15] | 2.30 [1.97, 2.54] | below_baseline_range / improvement_signal |
| loopback-throughput-adaptive | our-direct vs upstream-direct | rtt_p99_ms | 9.20 [8.24, 17.80] | 5.66 [4.14, 6.55] | below_baseline_range / improvement_signal |
| loopback-throughput-adaptive | our-direct vs upstream-direct | tunnel_cpu_pct | 216.41 [207.20, 223.02] | 389.45 [322.85, 466.79] | above_baseline_range / regression_signal |
| loopback-throughput-base | our-direct vs upstream-direct | cpu_us_per_mib_delivered | 51133.14 [51050.52, 51452.36] | 103370.17 [88880.54, 160963.23] | above_baseline_range / regression_signal |
| loopback-throughput-base | our-direct vs upstream-direct | delivered_mbps | 418.10 [417.46, 433.91] | 286.24 [92.42, 309.32] | below_baseline_range / regression_signal |
| loopback-throughput-base | our-direct vs upstream-direct | delivery_ratio | 1.00 [1.00, 1.00] | 1.00 [1.00, 1.00] | below_baseline_range / regression_signal |
| loopback-throughput-base | our-direct vs upstream-direct | duplicates | 0.00 [0.00, 0.00] | 0.00 [0.00, 0.00] | overlapping_ranges / within_variance |
| loopback-throughput-base | our-direct vs upstream-direct | rtt_max_ms | 35.83 [21.78, 43.08] | 29.29 [28.45, 42.01] | overlapping_ranges / within_variance |
| loopback-throughput-base | our-direct vs upstream-direct | rtt_p50_ms | 2.45 [2.35, 2.46] | 0.77 [0.28, 1.22] | below_baseline_range / improvement_signal |
| loopback-throughput-base | our-direct vs upstream-direct | rtt_p95_ms | 4.98 [4.50, 5.09] | 1.78 [0.79, 2.66] | below_baseline_range / improvement_signal |
| loopback-throughput-base | our-direct vs upstream-direct | rtt_p99_ms | 9.63 [8.70, 10.11] | 5.67 [1.57, 5.90] | below_baseline_range / improvement_signal |
| loopback-throughput-base | our-direct vs upstream-direct | tunnel_cpu_pct | 256.44 [254.47, 264.06] | 327.73 [177.34, 352.72] | overlapping_ranges / within_variance |
| loopback-throughput-fec | our-direct vs upstream-direct | cpu_us_per_mib_delivered | 55222.52 [54874.15, 56569.72] | 133154.53 [126802.02, 136334.10] | above_baseline_range / regression_signal |
| loopback-throughput-fec | our-direct vs upstream-direct | delivered_mbps | 273.25 [223.28, 290.18] | 156.79 [133.34, 237.85] | overlapping_ranges / within_variance |
| loopback-throughput-fec | our-direct vs upstream-direct | delivery_ratio | 1.00 [1.00, 1.00] | 1.00 [1.00, 1.00] | overlapping_ranges / within_variance |
| loopback-throughput-fec | our-direct vs upstream-direct | duplicates | 0.00 [0.00, 0.00] | 0.00 [0.00, 0.00] | overlapping_ranges / within_variance |
| loopback-throughput-fec | our-direct vs upstream-direct | rtt_max_ms | 31.26 [24.36, 82.66] | 1061.29 [67.48, 2345.44] | overlapping_ranges / within_variance |
| loopback-throughput-fec | our-direct vs upstream-direct | rtt_p50_ms | 3.50 [3.39, 3.50] | 1.30 [1.25, 1.46] | below_baseline_range / improvement_signal |
| loopback-throughput-fec | our-direct vs upstream-direct | rtt_p95_ms | 5.37 [5.08, 7.38] | 3.34 [3.17, 3.75] | below_baseline_range / improvement_signal |
| loopback-throughput-fec | our-direct vs upstream-direct | rtt_p99_ms | 9.46 [7.13, 26.11] | 10.71 [10.14, 13.96] | overlapping_ranges / within_variance |
| loopback-throughput-fec | our-direct vs upstream-direct | tunnel_cpu_pct | 179.88 [150.57, 189.82] | 254.82 [201.55, 377.54] | above_baseline_range / regression_signal |

## Notes

- `loopback` is a host-loopback, no-impairment path (no qdisc) throughput/CPU baseline only. Delivery at saturation is reported, not assumed. It says nothing about cross-network weak-network parity.
- `netem` uses fresh Linux network namespaces with veth links and a router namespace; qdiscs are applied to both router egress interfaces.
- Skipped cases are capability gaps or unmet host requirements, never scored as zero.
