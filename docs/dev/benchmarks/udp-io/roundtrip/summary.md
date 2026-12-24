# M0/G0 UDP batch I/O benchmark — Linux loopback

Generated 2026-12-24 00:50:02 UTC on E1 (<ssh-target>) by scripts/bench/run-m0-udp-io.ps1.
Raw result: [result.json](./result.json). Remote console log: `run.log`.

## Result

Each message is one UDP datagram sent once and received once on 127.0.0.1; pps = received messages / elapsed. Values are medians of 5 interleaved samples per workload after warmup.

| Payload (B) | Batch | Per-packet median pps | Batched median pps | Speedup | Syscalls/message (per-packet → batch) |
| ---: | ---: | ---: | ---: | ---: | ---: |
| 64 | 32 | 57,543 | 60,045 | 1.04× | 2.0000 → 0.0625 |
| 64 | 64 | 57,543 | 59,033 | 1.03× | 2.0000 → 0.0313 |
| 1200 | 32 | 56,659 | 60,177 | 1.06× | 2.0000 → 0.0625 |
| 1200 | 64 | 56,659 | 50,651 | 0.89× | 2.0000 → 0.0313 |

3 of 4 batched cases were faster than per-packet (speedup 0.89x–1.06x). This run does not establish that batching is clearly faster than per-packet.

Zero drops: all 30 timed samples sent and received the same message count; all 6 workload self-tests passed.

## Workload detail (median counts per sample)

| Payload (B) | Mode | Batch | Messages/sample | Send syscalls | Recv syscalls | Bytes sent | Bytes received | Syscalls/message |
| ---: | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 64 | per-packet | 1 | 22,802 | 22,802 | 22,802 | 1,459,328 | 1,459,328 | 2.0000 |
| 64 | batch | 32 | 24,384 | 762 | 762 | 1,560,576 | 1,560,576 | 0.0625 |
| 64 | batch | 64 | 23,680 | 370 | 370 | 1,515,520 | 1,515,520 | 0.0313 |
| 1200 | per-packet | 1 | 22,800 | 22,800 | 22,800 | 27,360,000 | 27,360,000 | 2.0000 |
| 1200 | batch | 32 | 20,320 | 635 | 635 | 24,384,000 | 24,384,000 | 0.0625 |
| 1200 | batch | 64 | 18,560 | 290 | 290 | 22,272,000 | 22,272,000 | 0.0313 |

## Environment

| Item | Value |
| --- | --- |
| CPU | AMD EPYC 7551 32-Core Processor; 2 logical CPUs (0-1 online); cgroup cpuset 0-1 |
| CPU affinity | requested 0; observed CPU 0→0; allowed 0-1 → 0 → 0 |
| OS | Ubuntu 24.04.5 LTS (version 24.04); kernel 7.0.0-1013-oracle; X64 |
| Memory | 952 MiB total; available 383 MiB at start, 378 MiB at end |
| Load average | 0.73 0.32 0.22 1/206 382649 at start; 0.85 0.36 0.23 1/207 382650 at end |
| Runtime | .NET 11.0.1; Environment.Version 11.0.1; RID linux-x64; X64/X64; 64-bit=true |
| Commit | 996383f769c981d3b448294818d00b1e132d8107 (commitDirty=true); label e1-loopback |
| Publish toolchain | self-contained linux-x64 publish using .NET SDK 11.0.101 on the Windows host |
| Remote staging | /tmp/tsubasa-udpio only; cleanup verified=true |

## Method

- Scope: single process, single benchmark thread, 127.0.0.1 IPv4 UDP loopback. Each iteration sends a batch of B datagrams and then receives the same B datagrams (send and receive do not overlap). Every workload runs warmup followed by 5 samples; workload order is reversed on alternating sample rounds.
- Per-packet: one sendto + one recvfrom syscall per datagram via libc P/Invoke. Batched: one sendmmsg + one recvmmsg syscall per B datagrams (batch sizes 32, 64), with Linux x64 struct layouts validated at startup.
- Counts: messages are completed datagrams; bytes are UDP payload bytes in each direction; syscall counts are libc P/Invoke calls including any EINTR retry or short-return continuation. Messages per sample are sized adaptively from warmup throughput to target 400 ms; see messagesPerSample in result.json.
- Validation: every workload self-test checks distinct per-slot test payloads before timing; count and byte mismatches abort the run. Requested socket buffer = 1048576 B; effective SO_SNDBUF on the sending socket = 2097152 B, effective SO_RCVBUF on the receiving socket = 2097152 B.
- Limits: loopback microbenchmark of syscall batching (single thread, serialized send/receive). It is not a NIC, multi-flow, encryption, or general network-stack capacity claim; other host activity is uncontrolled.

## Reproduce

Run from the repository root on the Windows host (PowerShell 7, git, Windows OpenSSH client, .NET SDK 11; default IdentityFile path on this host):

~~~powershell
pwsh -NoProfile -File scripts/bench/run-m0-udp-io.ps1 -OutDir 'docs/dev/benchmarks/udp-io/roundtrip' -EvidencePath 'docs/dev/evidence/udp-io-roundtrip-m0.md' -Samples 5 -WarmupMs 300 -SampleMs 400 -Payloads '64,1200' -BatchSizes '32,64' -BufferBytes 1048576 -Mode roundtrip -Label 'e1-loopback' -Cpu 0 -Force
~~~

The runner publishes the project self-contained for linux-x64, stages only /tmp/tsubasa-udpio on E1, runs the app under timeout, retrieves the JSON from stdout, removes the directory, and verifies that it is absent with no benchmark process left. The paired evidence note under docs/dev/evidence/udp-io-*.md records exact commands and cleanup output.
