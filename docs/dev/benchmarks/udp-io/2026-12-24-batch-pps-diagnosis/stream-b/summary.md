# UDP 批量 I/O 基准 — E1 回环（schema/2）

生成时间 2026-12-24 15:07:57 UTC，执行主机 E1（<ssh-target>），脚本 scripts/bench/run-m0-udp-io.ps1。
原始数据：[result.json](./result.json)；远端控制台：`run.log`。

## 结果

每条消息是一个 UDP 数据报，在 127.0.0.1 发送一次并由回环接收一次；pps = 接收消息数 / 墙钟秒。每个 workload 预热后取 5 个样本（轮次内各 workload 交错，奇数轮逆序），表中为中位数。

| 负载 (B) | 批量大小 | 逐包中位 pps | 批量中位 pps | 中位 pps 比 | 配对倍速中位（范围） | syscalls/msg（逐包 → 批量） | CPU ms/msg（逐包 → 批量） |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 64 | 16 | 23,917 | 24,830 | 1.04× | 1.04×（1.03–1.18×） | 2.0000 → 0.7566 | 0.05389 → 0.05148 |
| 64 | 32 | 23,917 | 26,693 | 1.12× | 1.12×（0.97–1.12×） | 2.0000 → 0.6315 | 0.05389 → 0.05690 |
| 64 | 64 | 23,917 | 26,694 | 1.12× | 1.11×（1.01–1.33×） | 2.0000 → 0.6238 | 0.05389 → 0.04814 |
| 64 | 128 | 23,917 | 27,310 | 1.14× | 1.13×（1.03–1.18×） | 2.0000 → 0.6600 | 0.05389 → 0.05566 |
| 1200 | 16 | 22,927 | 24,320 | 1.06× | 1.06×（1.06–1.20×） | 2.0000 → 0.7408 | 0.05933 → 0.05175 |
| 1200 | 32 | 22,927 | 26,865 | 1.17× | 1.17×（1.04–1.37×） | 2.0000 → 0.7061 | 0.05933 → 0.04788 |
| 1200 | 64 | 22,927 | 27,240 | 1.19× | 1.18×（1.04–1.37×） | 2.0000 → 0.6049 | 0.05933 → 0.05340 |
| 1200 | 128 | 22,927 | 23,483 | 1.02× | 1.02×（1.01–1.30×） | 2.0000 → 0.6166 | 0.05933 → 0.05411 |

按中位 pps：8 / 8 个批量用例高于逐包；配对倍速中位数范围 1.02×–1.18×（配对倍速 = 同一轮样本中批量 pps / 逐包 pps，再取中位数）。
是否“明显高于逐包”需结合配对范围与中位数判断；若中位倍速接近 1、配对范围跨过 1，或逐包与批量的样本分布明显重叠，则本次数据不支持该结论。

完整性：10 个 workload 的 self-test 全部通过；50 个计时样本均满足发送数 = 接收数、发送字节 = 接收字节 = 消息数 × 负载字节、总 syscall 数 = send + recv 计数。

## 逐 workload 中位数

| 负载 (B) | 批量 | 每样本消息数 | 发送 syscall | 接收 syscall | 总 syscall | syscalls/msg | CPU ms/msg | user ms | system ms | 主动切换 | 被动切换 | send 阶段 ms | recv 阶段 ms | 流控窗口 |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 64 | 1 | 14,414 | 14,414 | 14,414 | 28,828 | 2.0000 | 0.05389 | 51.3 | 690.1 | 11,861 | 37 | — | — | 963 |
| 64 | 16 | 14,432 | 902 | 10,017 | 10,919 | 0.7566 | 0.05148 | 41.4 | 716.6 | 6,466 | 38 | — | — | 963 |
| 64 | 32 | 16,096 | 503 | 9,662 | 10,165 | 0.6315 | 0.05690 | 54.2 | 839.2 | 6,849 | 35 | — | — | 963 |
| 64 | 64 | 16,320 | 255 | 9,925 | 10,180 | 0.6238 | 0.04814 | 45.6 | 688.7 | 7,013 | 32 | — | — | 963 |
| 64 | 128 | 19,456 | 152 | 12,688 | 12,840 | 0.6600 | 0.05566 | 90.8 | 884.0 | 6,958 | 56 | — | — | 963 |
| 1200 | 1 | 16,146 | 16,146 | 16,146 | 32,292 | 2.0000 | 0.05933 | 103.1 | 854.9 | 10,587 | 43 | — | — | 471 |
| 1200 | 16 | 16,624 | 1,039 | 11,276 | 12,315 | 0.7408 | 0.05175 | 32.7 | 834.5 | 7,311 | 47 | — | — | 471 |
| 1200 | 32 | 16,416 | 513 | 11,079 | 11,592 | 0.7061 | 0.04788 | 39.9 | 748.1 | 7,367 | 52 | — | — | 471 |
| 1200 | 64 | 14,144 | 221 | 8,334 | 8,555 | 0.6049 | 0.05340 | 49.2 | 704.9 | 6,046 | 44 | — | — | 471 |
| 1200 | 128 | 16,000 | 125 | 9,740 | 9,865 | 0.6166 | 0.05411 | 56.4 | 815.0 | 6,120 | 45 | — | — | 471 |

CPU 口径：每样本前后各读一次 getrusage(RUSAGE_SELF)，取 user+system 的毫秒差，覆盖进程内全部线程（包含接收线程，若为 stream）；CPU ms/msg = CPU 毫秒差 / 该样本接收消息数。缓存与后台线程的影响使这些值略高于纯内联成本，只用于同轮相对比较。
syscall 探针：libc getpid 经 P/Invoke 在绑定的主线程紧循环调用；每轮 100000 次 × 5 轮，中位 709.4 ns/call。它只给 syscall 进入/退出成本量级作下界参考，不等于 sendto/recvmmsg 的完整成本。
阶段计时：未启用（默认；避免每迭代 3 次 Stopwatch.GetTimestamp 给逐包路径带来更大的相对开销）。

## 环境

| 项目 | 值 |
| --- | --- |
| CPU | AMD EPYC 7551 32-Core Processor; 2 logical CPUs (0-1 online); cgroup cpuset 0-1; cgroup cpu.max unavailable |
| CPU 拓扑 | physicalCoresUsed=1; threadSiblings=cpu0:0-1,cpu1:0-1 |
| CPU 亲和性 | sender requested 0 observed 0→0, receiver requested 1 observed 1; allowed 0-1 → 0 → 0 |
| 系统 | Ubuntu 24.04.5 LTS (version 24.04); kernel 7.0.0-1013-oracle; X64 |
| 内存 | 952 MiB total; available 347 MiB at start, 336 MiB at end |
| 负载均值 | 0.87 0.80 0.58 1/208 395255 at start; 1.72 1.02 0.67 1/209 395317 at end |
| 运行时 | .NET 11.0.1; Environment.Version 11.0.1; RID linux-x64; X64/X64; 64-bit=true |
| 提交 | e430cdfd560eed817fd7d727599d6289a685c8e5 (commitDirty=true); label batch-diagnosis-stream-b |
| 发布工具链 | self-contained linux-x64 publish using .NET SDK 11.0.101 on the Windows host |
| 远端暂存 | /tmp/tsubasa-udpio only; cleanup verified=true |

## 方法

- 范围：单进程、two threads pinned to distinct allowed CPUs: sender thread (main) calls sendto/sendmmsg, receiver thread calls recvfrom/recvmmsg; send and receive overlap; each sample sends and receives the same fixed message count; outstanding datagrams are capped at StreamWindowMessages (per workload) via a shared receive-progress counter checked every StreamFlowCheckMessages messages and published with Monitor.PulseAll; sender flow wait mode is 'block' (block = Monitor.Wait, spin = SpinWait); requested stream window: auto = max(batchSize, min(8192, (effective SO_RCVBUF / (payload + 1024)) / 2)); stream recvmmsg uses MSG_WAITFORONE (drain what is queued after the first datagram) plus a 5s timeout and fails on timeout instead of hanging。预热后每 workload 5 个样本，轮内按 workload 交错，奇数轮逆序。
- 逐包：每条数据报一次 sendto + 一次 recvfrom（libc P/Invoke）。批量：每 B 条数据报一次 sendmmsg + 一次 recvmmsg（批量大小 16, 32, 64, 128）；启动时校验 Linux x64 结构体布局。
- 计数：消息为完成的数据报；字节为每个方向的 UDP 负载字节；syscall 数为 libc P/Invoke 调用次数，包含 EINTR 重试与短返回的续传。每样本消息数按预热吞吐自适应，目标时长 600 ms，见 result.json 的 messagesPerSample。
- 校验：每个 workload 计时前用不同槽位内容自检；消息数或字节不匹配即中止。请求 socket 缓冲 = 1048576 B；发送 socket 有效 SO_SNDBUF = 2097152 B，接收 socket 有效 SO_RCVBUF = 2097152 B。
- 流控：stream 使用的流控参数见上方 workload 表的“流控窗口”列与 parameters（streamWindowMessages / streamFlowCheckMessages / streamFlowWait）。recvmmsg 使用 MSG_WAITFORONE，在有数据时尽量一次排空，另带 5s 超时以防丢包后挂死。
- 限制：回环微基准仅测 syscall 批量；E1 只有 2 个逻辑 CPU 且为同一物理核的 SMT 兄弟（见 CPU 拓扑），两线程无法获得独立执行资源。这不代表 NIC、多流、加密或一般网络栈容量；宿主其他活动未受控。

## 复现

在仓库根目录、Windows 主机上运行（PowerShell 7、git、Windows OpenSSH、.NET SDK 11；使用本机默认 IdentityFile）：

~~~powershell
pwsh -NoProfile -File scripts/bench/run-m0-udp-io.ps1 -OutDir 'docs/dev/benchmarks/udp-io/2026-12-24-batch-pps-diagnosis/stream-b' -Samples 5 -WarmupMs 300 -SampleMs 600 -Payloads '64,1200' -BatchSizes '16,32,64,128' -BufferBytes 1048576 -Mode stream -Label 'batch-diagnosis-stream-b' -Cpu 0 -SkipPublish
~~~

脚本把项目发布为 linux-x64 self-contained，只暂存 /tmp/tsubasa-udpio 到 E1，用 timeout 运行，从 stdout 取回 JSON，删除目录并确认目录不存在且没有残留基准进程。详细说明与结论见 docs/dev/benchmarks/udp-io/ 和 docs/dev/evidence/udp-io-*.md。
