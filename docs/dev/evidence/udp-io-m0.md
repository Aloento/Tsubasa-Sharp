# Evidence — M0/G0 UDP batch I/O (Linux loopback, E1)

**Claim status: not established (honest negative/partial result).** The C# libc P/Invoke PoC implements per-packet `sendto`/`recvfrom` and batched `sendmmsg`/`recvmmsg`, and cuts syscalls per message from **2.0000** to **0.0625** (batch 32) / **0.03125** (batch 64). Measured pps did not clearly or repeatably beat the per-packet baseline on E1 in either topology. These are actual measurements from the two canonical runs on 2026-12-24 UTC; no numbers are simulated or copied from another machine.

## Canonical results (medians of 5 samples after warmup)

| Topology | Payload (B) | Batch | Per-packet median pps | Batched median pps | Speedup | Syscalls/message (per-packet → batch) |
| --- | ---: | ---: | ---: | ---: | ---: | --- |
| Roundtrip, single thread pinned CPU 0 | 64 | 32 | 57,543 | 60,045 | 1.04× | 2.0000 → 0.0625 |
| Roundtrip, single thread pinned CPU 0 | 64 | 64 | 57,543 | 59,033 | 1.03× | 2.0000 → 0.03125 |
| Roundtrip, single thread pinned CPU 0 | 1200 | 32 | 56,659 | 60,177 | 1.06× | 2.0000 → 0.0625 |
| Roundtrip, single thread pinned CPU 0 | 1200 | 64 | 56,659 | 50,651 | 0.89× | 2.0000 → 0.03125 |
| Stream, sender CPU 0 / receiver CPU 1 | 64 | 32 | 26,132 | 25,738 | 0.98× | 2.0000 → 0.0625 |
| Stream, sender CPU 0 / receiver CPU 1 | 64 | 64 | 26,132 | 23,743 | 0.91× | 2.0000 → 0.0625 |
| Stream, sender CPU 0 / receiver CPU 1 | 1200 | 32 | 21,658 | 24,159 | 1.12× | 2.0000 → 0.0625 |
| Stream, sender CPU 0 / receiver CPU 1 | 1200 | 64 | 21,658 | 25,956 | 1.20× | 2.0000 → 0.0625 |

- **Roundtrip run** ([result.json](../benchmarks/udp-io/roundtrip/result.json), generated 2026-12-24T00:50:02Z, 13.93 s): 3 of 4 batched cases faster, speedups **0.89×–1.06×**; 1200 B batch 64 was 10.6% slower. Per-sample pps varied substantially (e.g. 64 B per-packet 44,406–65,690 pps; 1200 B batch 64 47,596–58,960 pps). Small 3–6% median differences are not a clear separation from noise.
- **Stream run** ([result.json](../benchmarks/udp-io/stream/result.json), generated 2026-12-24T00:49:15Z, 16.36 s): 2 of 4 batched cases faster, speedups **0.91×–1.20×**; 64 B batch medians were below per-packet. Per-sample pps were noisy (e.g. 64 B batch 32 23,780–30,971 pps; 1200 B batch 64 21,890–26,644 pps).
- **Conclusion:** syscall reduction is real and verified, but sustained pps is not clearly above per-packet syscalls on this host/topology. This does not satisfy the M0/G0 batching-pps expectation and should be reported as such rather than as a performance win.

## Environment

- **Host:** E1 (`<ssh-target>`), machine `Aloento-AMD-SJ-1`, KVM; AMD EPYC 7551 32-Core Processor; 2 logical CPUs online (0–1); cgroup cpuset 0–1; 952 MiB total RAM (~378–383 MiB available at start).
- **CPU topology (read-only probe):** `lscpu -e` lists both CPU 0 and CPU 1 as NODE 0 / SOCKET 0 / CORE 0; `thread_siblings_list` is `0-1` for both — they are SMT siblings of one physical core, so the two-thread stream has no second independent core. This is consistent with stream's lower absolute pps (~22–26k) than single-thread roundtrip (~57–60k).
- **OS/kernel:** Ubuntu 24.04.5 LTS; Linux 7.0.0-1013-oracle x86_64.
- **Runtime:** .NET 11.0.1 (Environment.Version 11.0.1), self-contained linux-x64 build published with .NET SDK 11.0.101 on the Windows host.
- **Commit:** `996383f769c981d3b448294818d00b1e132d8107` recorded in both JSONs with `commitDirty=true` (the working tree, including this work, was uncommitted at run time). Label `e1-loopback`.
- **Host load (start → end):** roundtrip 0.73 → 0.85; stream 0.24 → 0.56. Other host activity is uncontrolled.
- **Buffers:** requested 1,048,576 B each; effective SO_SNDBUF/SO_RCVBUF 2,097,152 B each. Both runs pinned CPU 0 (`--cpu 0`; stream receiver auto-selected allowed CPU 1).

## Method, data integrity, and limitations

- Payloads 64 B and 1200 B; batch sizes 32 and 64 versus per-packet (batch 1); loopback 127.0.0.1 IPv4 UDP; adaptive warmup (300 ms target) then 5 interleaved samples (400 ms target) per workload; order reversed on alternating sample rounds. Raw JSON records hardware, OS, runtime, commit, parameters, methodology, per-sample elapsedMs/pps/messagesSent/messagesReceived/bytesSent/bytesReceived/sendSyscalls/recvSyscalls/totalSyscalls, medians, totals, and comparison speedups.
- Roundtrip: one pinned thread sends a batch of B datagrams with `sendto` (per-packet) or `sendmmsg` (batch) then receives the same B with `recvfrom` or `recvmmsg`; send and receive do not overlap. Stream: sender (main thread, CPU 0) and receiver thread (CPU 1) overlap on the socket pair; a shared receive-progress counter caps outstanding datagrams at 320 (checked every 64 messages) to prevent UDP receive-queue overflow and the dropped-datagram deadlock seen in an earlier unthrottled attempt. Both modes use the same libc P/Invoke struct layouts (sockaddr_in 16, iovec 16, msghdr 56, mmsghdr 64, validated at startup).
- **Integrity:** in each canonical run all 6 workload self-tests passed, all 30 timed samples had messagesSent == messagesReceived and bytesSent == bytesReceived, every sample had bytes == messages × payload and totalSyscalls == sendSyscalls + recvSyscalls. Zero drops. Raw per-sample counters are in each result.json.
- **Limits:** loopback microbenchmark only; not a NIC, multi-flow, encryption, FEC, or general network-stack claim. E1 has only two SMT sibling vCPUs; shared-host activity fluctuated and is uncontrolled. The negative/partial result is specific to this PoC, topology, and host; it does not prove batching can never help on Linux or other hardware.

## Reproduce (exact commands)

Run from `<repo>` on the Windows host, in PowerShell 7 with git, Windows OpenSSH, and .NET SDK 11 (the runner uses the existing E1 key path by default; Windows line endings normal):

~~~powershell
pwsh -NoProfile -File scripts/bench/run-m0-udp-io.ps1 -OutDir 'docs/dev/benchmarks/udp-io/stream' -EvidencePath 'docs/dev/evidence/udp-io-stream-m0.md' -Samples 5 -WarmupMs 300 -SampleMs 400 -Payloads '64,1200' -BatchSizes '32,64' -BufferBytes 1048576 -Mode stream -Label 'e1-loopback' -Cpu 0 -Force
pwsh -NoProfile -File scripts/bench/run-m0-udp-io.ps1 -OutDir 'docs/dev/benchmarks/udp-io/roundtrip' -EvidencePath 'docs/dev/evidence/udp-io-roundtrip-m0.md' -Samples 5 -WarmupMs 300 -SampleMs 400 -Payloads '64,1200' -BatchSizes '32,64' -BufferBytes 1048576 -Mode roundtrip -Label 'e1-loopback' -Cpu 0 -Force
~~~

The runner publishes [src/TsubasaSharp.UdpIoBench/TsubasaSharp.UdpIoBench.csproj](../../../src/TsubasaSharp.UdpIoBench/TsubasaSharp.UdpIoBench.csproj) self-contained for linux-x64 into the gitignored `artifacts/udp-io/`, archives it, preflights E1 (refusing a pre-existing `/tmp/tsubasa-udpio` or leftover benchmark process), copies only to `/tmp/tsubasa-udpio`, runs the app under `timeout`, reads stdout JSON, removes `/tmp/tsubasa-udpio` via an EXIT trap, and verifies cleanup with a separate SSH command. Both canonical runs exited 0. Exact SSH/SCP/remote scripts and captured preflight/cleanup output are in the per-mode evidence notes linked below.

## Evidence trail and artifacts

- Human summary: [summary.md](../benchmarks/udp-io/summary.md)
- Stream run: [summary.md](../benchmarks/udp-io/stream/summary.md) · [result.json](../benchmarks/udp-io/stream/result.json) · `run.log` · [evidence note](udp-io-stream-m0.md)
- Roundtrip run: [summary.md](../benchmarks/udp-io/roundtrip/summary.md) · [result.json](../benchmarks/udp-io/roundtrip/result.json) · `run.log` · [evidence note](udp-io-roundtrip-m0.md)
- Runner: [scripts/bench/run-m0-udp-io.ps1](../../../scripts/bench/run-m0-udp-io.ps1); project: [src/TsubasaSharp.UdpIoBench](../../../src/TsubasaSharp.UdpIoBench/TsubasaSharp.UdpIoBench.csproj); JSON schema `tsubasa-udp-io-bench/1`.
- **Cleanup verification:** each run's separate verification SSH reported exit 0 with `REMOTE_ROOT_ABSENT (ls -d /tmp/tsubasa-udpio exited nonzero)` and `NO_BENCH_PROCESS`. Only `/tmp/tsubasa-udpio` was created on E1; it was removed after each run. No system packages were installed, no config/services/mesh were changed, and no benchmark process was left running. See the captured cleanup blocks in both evidence notes.
- **Scope discipline:** files added are under `src/TsubasaSharp.UdpIoBench/`, `scripts/bench/run-m0-udp-io.ps1`, `docs/dev/benchmarks/udp-io/`, and `docs/dev/evidence/udp-io-*` only. `TsubasaSharp.slnx`, the existing benchmark program, workflows, `docs/PLAN.md`, and other agents' files were not edited. No git commit or push was made.
