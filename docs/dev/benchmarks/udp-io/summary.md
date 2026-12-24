# M0/G0 UDP batch I/O benchmark — summary

**Outcome: the batch-pps claim is not established on E1.** The C# libc P/Invoke PoC reduced syscalls per message from **2.0000** (sendto + recvfrom) to **0.0625** at batch 32 and **0.03125** at batch 64 (sendmmsg + recvmmsg), as designed. Median throughput, however, did not separate clearly or repeatably from the per-packet baseline in either tested topology. All numbers below are actual measured medians of 5 samples from the two canonical runs on E1 (2026-12-24 UTC); raw per-sample JSON is linked below.

## Results

| Topology | Payload (B) | Batch | Per-packet median pps | Batched median pps | Speedup | Syscalls/message (per-packet → batch) |
| --- | ---: | ---: | ---: | ---: | ---: | --- |
| Roundtrip (single thread, CPU 0) | 64 | 32 | 57,543 | 60,045 | 1.04× | 2.0000 → 0.0625 |
| Roundtrip (single thread, CPU 0) | 64 | 64 | 57,543 | 59,033 | 1.03× | 2.0000 → 0.03125 |
| Roundtrip (single thread, CPU 0) | 1200 | 32 | 56,659 | 60,177 | 1.06× | 2.0000 → 0.0625 |
| Roundtrip (single thread, CPU 0) | 1200 | 64 | 56,659 | 50,651 | 0.89× | 2.0000 → 0.03125 |
| Stream (sender CPU 0, receiver CPU 1) | 64 | 32 | 26,132 | 25,738 | 0.98× | 2.0000 → 0.0625 |
| Stream (sender CPU 0, receiver CPU 1) | 64 | 64 | 26,132 | 23,743 | 0.91× | 2.0000 → 0.0625 |
| Stream (sender CPU 0, receiver CPU 1) | 1200 | 32 | 21,658 | 24,159 | 1.12× | 2.0000 → 0.0625 |
| Stream (sender CPU 0, receiver CPU 1) | 1200 | 64 | 21,658 | 25,956 | 1.20× | 2.0000 → 0.0625 |

- **Roundtrip** (send a batch, then receive the same batch on one pinned thread): 3 of 4 cases faster, speedups **0.89×–1.06×**. 1200 B batch 64 was slower than per-packet. Per-sample pps varied substantially (e.g. per-packet 64 B: 44,406–65,690 pps), so the small 3–6% medians do not demonstrate a clear gain.
- **Stream** (two pinned threads, overlapping one-way send/receive with a 320-datagram in-flight window): 2 of 4 cases faster, speedups **0.91×–1.20×**. Per-sample pps were noisy (e.g. 64 B batch 32: 23,780–30,971 pps), and the 64 B medians were below per-packet.
- **Verdict:** syscall count fell by 32×/64×, but pps did not clearly rise. These measurements do **not** satisfy the M0/G0 expectation that batch I/O pps is clearly above the per-packet-syscall baseline. They are real loopback measurements of this PoC and host, not a simulated or general network-stack claim.

## Environment (from raw JSON and read-only E1 probe)

| Item | Value |
| --- | --- |
| Host | E1 (`<ssh-target>`), machine `Aloento-AMD-SJ-1`; KVM |
| CPU | AMD EPYC 7551 32-Core Processor; 2 logical CPUs (0–1 online); cgroup cpuset 0–1 |
| CPU topology | `lscpu -e`: both CPUs are NODE 0 / SOCKET 0 / CORE 0; `thread_siblings_list` = `0-1` for both → two SMT siblings of one physical core, not two independent cores |
| OS / kernel | Ubuntu 24.04.5 LTS; Linux 7.0.0-1013-oracle x86_64 |
| Runtime | .NET 11.0.1, self-contained linux-x64 publish built with .NET SDK 11.0.101 on the Windows host |
| Git commit recorded | `996383f769c981d3b448294818d00b1e132d8107`, `commitDirty=true` (work was uncommitted at run start) |
| Memory | 952 MiB total; ~378–383 MiB available at start |
| Load average (start → end) | Roundtrip 0.73 → 0.85; stream 0.24 → 0.56 (5 s / 1 min / 15 min averages; other host activity uncontrolled) |
| Socket buffers | requested SO_SNDBUF/SO_RCVBUF 1,048,576 B; effective 2,097,152 B each |

## Method and integrity

- Payloads 64 B and 1200 B; batch sizes 32 and 64 versus per-packet sendto/recvfrom (batch 1); 127.0.0.1 IPv4 UDP loopback; adaptive warmup (~300 ms target), then 5 interleaved samples (~400 ms target) per workload; workload order reversed on alternating sample rounds.
- Roundtrip is one serialized thread (send batch, then receive same batch). Stream uses a receiver thread pinned to CPU 1 and sender thread pinned to CPU 0, with a shared receive-progress window of 320 outstanding datagrams checked every 64 messages to prevent UDP receive-queue drops.
- Integrity per run: all 6 workload self-tests passed; all 30 timed samples had equal messages sent/received and bytes sent/received; every sample satisfied bytes = messages × payload and total syscalls = send + recv. Zero drops.
- Transport is P/Invoke into libc (`sendto`, `recvfrom`, `sendmmsg`, `recvmmsg`); Linux x64 struct sizes are validated at startup (sockaddr_in 16, iovec 16, msghdr 56, mmsghdr 64).
- Both canonical runs exited 0; each run's cleanup verification reported `REMOTE_ROOT_ABSENT` and `NO_BENCH_PROCESS` on E1. Remote staging was only `/tmp/tsubasa-udpio`; no system packages or config/services were changed.

## Evidence and raw artifacts

- Overall evidence note: [udp-io-m0.md](../../evidence/udp-io-m0.md)
- Stream: [summary.md](./stream/summary.md), [result.json](./stream/result.json) (raw JSON: hardware/OS/runtime/commit, per-sample pps, message/byte/syscall counts and medians), `run.log`; evidence note [udp-io-stream-m0.md](../../evidence/udp-io-stream-m0.md)
- Roundtrip: [summary.md](./roundtrip/summary.md), [result.json](./roundtrip/result.json), `run.log`; evidence note [udp-io-roundtrip-m0.md](../../evidence/udp-io-roundtrip-m0.md)
- Code: [src/TsubasaSharp.UdpIoBench](../../../../src/TsubasaSharp.UdpIoBench/TsubasaSharp.UdpIoBench.csproj); runner: [scripts/bench/run-m0-udp-io.ps1](../../../../scripts/bench/run-m0-udp-io.ps1); results schema `tsubasa-udp-io-bench/1`.

## Reproduce

Run from the repository root on the Windows host (PowerShell 7, git, Windows OpenSSH client, .NET SDK 11; default E1 key path):

~~~powershell
pwsh -NoProfile -File scripts/bench/run-m0-udp-io.ps1 -OutDir 'docs/dev/benchmarks/udp-io/stream' -EvidencePath 'docs/dev/evidence/udp-io-stream-m0.md' -Samples 5 -WarmupMs 300 -SampleMs 400 -Payloads '64,1200' -BatchSizes '32,64' -BufferBytes 1048576 -Mode stream -Label 'e1-loopback' -Cpu 0 -Force
pwsh -NoProfile -File scripts/bench/run-m0-udp-io.ps1 -OutDir 'docs/dev/benchmarks/udp-io/roundtrip' -EvidencePath 'docs/dev/evidence/udp-io-roundtrip-m0.md' -Samples 5 -WarmupMs 300 -SampleMs 400 -Payloads '64,1200' -BatchSizes '32,64' -BufferBytes 1048576 -Mode roundtrip -Label 'e1-loopback' -Cpu 0 -Force
~~~

The runner publishes `src/TsubasaSharp.UdpIoBench` self-contained for linux-x64, stages only `/tmp/tsubasa-udpio` on E1, runs the app under `timeout`, retrieves raw JSON, cleans up via an EXIT trap, and verifies both directory absence and no leftover benchmark process. Failed runs exit nonzero and do not write evidence notes.

## Limits

Loopback microbenchmark only; no NIC, multi-flow, encryption, FEC, or general network-stack throughput claim. E1's two vCPUs are SMT siblings on one physical core, so the two-thread stream topology has no second independent core to scale onto; that is the likely explanation for its lower absolute pps (~22–26k vs ~57–60k roundtrip), though not a proven root cause for every sample. Shared-host load fluctuated during runs and other host activity is uncontrolled. The negative/partial conclusion is specific to this PoC, topology, and host; it does not prove batching can never help on Linux or on other hardware.
