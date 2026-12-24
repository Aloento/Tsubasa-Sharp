# UDP 批量 I/O 基准 — E1 回环（schema/2）

生成时间 2026-12-24 15:10:16 UTC，执行主机 E1（<ssh-target>），脚本 scripts/bench/run-m0-udp-io.ps1。
原始数据：[result.json](./result.json)；远端控制台：`run.log`。

## 结果

每条消息是一个 UDP 数据报，在 127.0.0.1 发送一次并由回环接收一次；pps = 接收消息数 / 墙钟秒。每个 workload 预热后取 3 个样本（轮次内各 workload 交错，奇数轮逆序），表中为中位数。

| 负载 (B) | 批量大小 | 逐包中位 pps | 批量中位 pps | 中位 pps 比 | 配对倍速中位（范围） | syscalls/msg（逐包 → 批量） | CPU ms/msg（逐包 → 批量） |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 64 | 16 | 23,807 | 26,905 | 1.13× | 1.14×（1.11–1.15×） | 2.0000 → 0.6818 | 0.05677 → 0.05569 |
| 64 | 32 | 23,807 | 30,433 | 1.28× | 1.25×（1.03–1.32×） | 2.0000 → 0.6353 | 0.05677 → 0.04633 |
| 64 | 64 | 23,807 | 26,810 | 1.13× | 1.14×（0.93–1.43×） | 2.0000 → 0.6132 | 0.05677 → 0.05627 |
| 64 | 128 | 23,807 | 27,019 | 1.13× | 1.14×（1.11–1.16×） | 2.0000 → 0.5961 | 0.05677 → 0.04633 |
| 1200 | 16 | 26,336 | 22,596 | 0.86× | 0.98×（0.86–1.06×） | 2.0000 → 0.7697 | 0.05335 → 0.05134 |
| 1200 | 32 | 26,336 | 26,942 | 1.02× | 1.02×（0.98–1.27×） | 2.0000 → 0.7924 | 0.05335 → 0.05599 |
| 1200 | 64 | 26,336 | 27,186 | 1.03× | 1.00×（0.97–1.59×） | 2.0000 → 0.6094 | 0.05335 → 0.04963 |
| 1200 | 128 | 26,336 | 26,670 | 1.01× | 1.01×（0.94–1.28×） | 2.0000 → 0.6775 | 0.05335 → 0.04431 |

按中位 pps：7 / 8 个批量用例高于逐包；配对倍速中位数范围 0.98×–1.25×（配对倍速 = 同一轮样本中批量 pps / 逐包 pps，再取中位数）。
是否“明显高于逐包”需结合配对范围与中位数判断；若中位倍速接近 1、配对范围跨过 1，或逐包与批量的样本分布明显重叠，则本次数据不支持该结论。

完整性：10 个 workload 的 self-test 全部通过；30 个计时样本均满足发送数 = 接收数、发送字节 = 接收字节 = 消息数 × 负载字节、总 syscall 数 = send + recv 计数。

## 逐 workload 中位数

| 负载 (B) | 批量 | 每样本消息数 | 发送 syscall | 接收 syscall | 总 syscall | syscalls/msg | CPU ms/msg | user ms | system ms | 主动切换 | 被动切换 | send 阶段 ms | recv 阶段 ms | 流控窗口 |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 64 | 1 | 9,462 | 9,462 | 9,462 | 18,924 | 2.0000 | 0.05677 | 39.0 | 498.1 | 7,827 | 22 | — | — | 320 |
| 64 | 16 | 10,752 | 672 | 6,659 | 7,331 | 0.6818 | 0.05569 | 28.1 | 578.8 | 4,555 | 38 | — | — | 320 |
| 64 | 32 | 9,568 | 299 | 5,780 | 6,079 | 0.6353 | 0.04633 | 11.4 | 428.4 | 4,157 | 14 | — | — | 320 |
| 64 | 64 | 10,752 | 168 | 6,425 | 6,593 | 0.6132 | 0.05627 | 32.7 | 548.8 | 4,566 | 23 | — | — | 320 |
| 64 | 128 | 10,880 | 85 | 6,401 | 6,486 | 0.5961 | 0.04633 | 50.9 | 453.2 | 4,461 | 24 | — | — | 320 |
| 1200 | 1 | 8,348 | 8,348 | 8,348 | 16,696 | 2.0000 | 0.05335 | 27.7 | 350.8 | 6,253 | 23 | — | — | 320 |
| 1200 | 16 | 10,912 | 682 | 7,717 | 8,399 | 0.7697 | 0.05134 | 20.0 | 451.1 | 4,292 | 42 | — | — | 320 |
| 1200 | 32 | 10,880 | 340 | 8,281 | 8,621 | 0.7924 | 0.05599 | 27.8 | 574.9 | 5,075 | 19 | — | — | 320 |
| 1200 | 64 | 10,624 | 166 | 6,308 | 6,474 | 0.6094 | 0.04963 | 33.1 | 499.4 | 4,856 | 27 | — | — | 320 |
| 1200 | 128 | 10,752 | 84 | 7,200 | 7,284 | 0.6775 | 0.04431 | 37.1 | 449.8 | 4,443 | 22 | — | — | 320 |

CPU 口径：每样本前后各读一次 getrusage(RUSAGE_SELF)，取 user+system 的毫秒差，覆盖进程内全部线程（包含接收线程，若为 stream）；CPU ms/msg = CPU 毫秒差 / 该样本接收消息数。缓存与后台线程的影响使这些值略高于纯内联成本，只用于同轮相对比较。
syscall 探针：libc getpid 经 P/Invoke 在绑定的主线程紧循环调用；每轮 100000 次 × 5 轮，中位 736.8 ns/call。它只给 syscall 进入/退出成本量级作下界参考，不等于 sendto/recvmmsg 的完整成本。
阶段计时：未启用（默认；避免每迭代 3 次 Stopwatch.GetTimestamp 给逐包路径带来更大的相对开销）。

## 环境

| 项目 | 值 |
| --- | --- |
| CPU | AMD EPYC 7551 32-Core Processor; 2 logical CPUs (0-1 online); cgroup cpuset 0-1; cgroup cpu.max unavailable |
| CPU 拓扑 | physicalCoresUsed=1; threadSiblings=cpu0:0-1,cpu1:0-1 |
| CPU 亲和性 | sender requested 0 observed 0→0, receiver requested 1 observed 1; allowed 0-1 → 0 → 0 |
| 系统 | Ubuntu 24.04.5 LTS (version 24.04); kernel 7.0.0-1013-oracle; X64 |
| 内存 | 952 MiB total; available 332 MiB at start, 324 MiB at end |
| 负载均值 | 0.73 0.87 0.66 1/204 395670 at start; 0.61 0.83 0.65 1/205 395711 at end |
| 运行时 | .NET 11.0.1; Environment.Version 11.0.1; RID linux-x64; X64/X64; 64-bit=true |
| 提交 | 160c06cd55c6ace90574547c34e2e6e262ea99d3 (commitDirty=true); label batch-diagnosis-stream-legacy-spin |
| 发布工具链 | self-contained linux-x64 publish using .NET SDK 11.0.101 on the Windows host |
| 远端暂存 | /tmp/tsubasa-udpio only; cleanup verified=true |

## 方法

- 范围：单进程、two threads pinned to distinct allowed CPUs: sender thread (main) calls sendto/sendmmsg, receiver thread calls recvfrom/recvmmsg; send and receive overlap; each sample sends and receives the same fixed message count; outstanding datagrams are capped at StreamWindowMessages (per workload) via a shared receive-progress counter checked every StreamFlowCheckMessages messages and published with Monitor.PulseAll; sender flow wait mode is 'spin' (block = Monitor.Wait, spin = SpinWait); requested stream window: 320; stream recvmmsg uses MSG_WAITFORONE (drain what is queued after the first datagram) plus a 5s timeout and fails on timeout instead of hanging。预热后每 workload 3 个样本，轮内按 workload 交错，奇数轮逆序。
- 逐包：每条数据报一次 sendto + 一次 recvfrom（libc P/Invoke）。批量：每 B 条数据报一次 sendmmsg + 一次 recvmmsg（批量大小 16, 32, 64, 128）；启动时校验 Linux x64 结构体布局。
- 计数：消息为完成的数据报；字节为每个方向的 UDP 负载字节；syscall 数为 libc P/Invoke 调用次数，包含 EINTR 重试与短返回的续传。每样本消息数按预热吞吐自适应，目标时长 400 ms，见 result.json 的 messagesPerSample。
- 校验：每个 workload 计时前用不同槽位内容自检；消息数或字节不匹配即中止。请求 socket 缓冲 = 1048576 B；发送 socket 有效 SO_SNDBUF = 2097152 B，接收 socket 有效 SO_RCVBUF = 2097152 B。
- 流控：stream 使用的流控参数见上方 workload 表的“流控窗口”列与 parameters（streamWindowMessages / streamFlowCheckMessages / streamFlowWait）。recvmmsg 使用 MSG_WAITFORONE，在有数据时尽量一次排空，另带 5s 超时以防丢包后挂死。
- 限制：回环微基准仅测 syscall 批量；E1 只有 2 个逻辑 CPU 且为同一物理核的 SMT 兄弟（见 CPU 拓扑），两线程无法获得独立执行资源。这不代表 NIC、多流、加密或一般网络栈容量；宿主其他活动未受控。

## 复现

在仓库根目录、Windows 主机上运行（PowerShell 7、git、Windows OpenSSH、.NET SDK 11；使用本机默认 IdentityFile）：

~~~powershell
pwsh -NoProfile -File scripts/bench/run-m0-udp-io.ps1 -OutDir 'docs/dev/benchmarks/udp-io/2026-12-24-batch-pps-diagnosis/stream-legacy-spin' -Samples 3 -WarmupMs 300 -SampleMs 400 -Payloads '64,1200' -BatchSizes '16,32,64,128' -BufferBytes 1048576 -Mode stream -Label 'batch-diagnosis-stream-legacy-spin' -Cpu 0 -StreamWindow 320 -FlowWait spin -SkipPublish
~~~

脚本把项目发布为 linux-x64 self-contained，只暂存 /tmp/tsubasa-udpio 到 E1，用 timeout 运行，从 stdout 取回 JSON，删除目录并确认目录不存在且没有残留基准进程。详细说明与结论见 docs/dev/benchmarks/udp-io/ 和 docs/dev/evidence/udp-io-*.md。
