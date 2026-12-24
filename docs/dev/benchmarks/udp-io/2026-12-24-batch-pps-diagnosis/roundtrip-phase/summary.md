# UDP 批量 I/O 基准 — E1 回环（schema/2）

生成时间 2026-12-24 15:09:30 UTC，执行主机 E1（<ssh-target>），脚本 scripts/bench/run-m0-udp-io.ps1。
原始数据：[result.json](./result.json)；远端控制台：`run.log`。

## 结果

每条消息是一个 UDP 数据报，在 127.0.0.1 发送一次并由回环接收一次；pps = 接收消息数 / 墙钟秒。每个 workload 预热后取 3 个样本（轮次内各 workload 交错，奇数轮逆序），表中为中位数。

| 负载 (B) | 批量大小 | 逐包中位 pps | 批量中位 pps | 中位 pps 比 | 配对倍速中位（范围） | syscalls/msg（逐包 → 批量） | CPU ms/msg（逐包 → 批量） |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 64 | 16 | 56,621 | 58,363 | 1.03× | 1.03×（1.03–1.08×） | 2.0000 → 0.1250 | 0.01773 → 0.01713 |
| 64 | 32 | 56,621 | 55,217 | 0.98× | 0.99×（0.98–1.13×） | 2.0000 → 0.0625 | 0.01773 → 0.01811 |
| 64 | 64 | 56,621 | 55,219 | 0.98× | 0.97×（0.95–1.07×） | 2.0000 → 0.0313 | 0.01773 → 0.01811 |
| 64 | 128 | 56,621 | 54,885 | 0.97× | 0.99×（0.91–1.10×） | 2.0000 → 0.0156 | 0.01773 → 0.01824 |
| 1200 | 16 | 49,626 | 56,420 | 1.14× | 1.14×（1.04–1.33×） | 2.0000 → 0.1250 | 0.02016 → 0.01772 |
| 1200 | 32 | 49,626 | 55,206 | 1.11× | 1.09×（1.06–1.12×） | 2.0000 → 0.0625 | 0.02016 → 0.01812 |
| 1200 | 64 | 49,626 | 53,048 | 1.07× | 1.03×（1.03–1.18×） | 2.0000 → 0.0313 | 0.02016 → 0.01897 |
| 1200 | 128 | 49,626 | 52,800 | 1.06× | 1.06×（1.01–1.20×） | 2.0000 → 0.0156 | 0.02016 → 0.01893 |

按中位 pps：5 / 8 个批量用例高于逐包；配对倍速中位数范围 0.97×–1.14×（配对倍速 = 同一轮样本中批量 pps / 逐包 pps，再取中位数）。
是否“明显高于逐包”需结合配对范围与中位数判断；若中位倍速接近 1、配对范围跨过 1，或逐包与批量的样本分布明显重叠，则本次数据不支持该结论。

完整性：10 个 workload 的 self-test 全部通过；30 个计时样本均满足发送数 = 接收数、发送字节 = 接收字节 = 消息数 × 负载字节、总 syscall 数 = send + recv 计数。

## 逐 workload 中位数

| 负载 (B) | 批量 | 每样本消息数 | 发送 syscall | 接收 syscall | 总 syscall | syscalls/msg | CPU ms/msg | user ms | system ms | 主动切换 | 被动切换 | send 阶段 ms | recv 阶段 ms | 流控窗口 |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 64 | 1 | 22,976 | 22,976 | 22,976 | 45,952 | 2.0000 | 0.01773 | 25.3 | 378.9 | 1 | 5 | 365.9 | 37.2 | — |
| 64 | 16 | 28,912 | 1,807 | 1,807 | 3,614 | 0.1250 | 0.01713 | 0.9 | 494.4 | 0 | 4 | 441.7 | 44.3 | — |
| 64 | 32 | 27,520 | 860 | 860 | 1,720 | 0.0625 | 0.01811 | 0.0 | 495.7 | 0 | 5 | 407.7 | 87.5 | — |
| 64 | 64 | 30,656 | 479 | 479 | 958 | 0.0313 | 0.01811 | 0.0 | 555.1 | 1 | 7 | 474.7 | 55.1 | — |
| 64 | 128 | 26,752 | 209 | 209 | 418 | 0.0156 | 0.01824 | 2.5 | 485.4 | 1 | 5 | 388.0 | 38.9 | — |
| 1200 | 1 | 25,402 | 25,402 | 25,402 | 50,804 | 2.0000 | 0.02016 | 42.9 | 477.2 | 1 | 6 | 442.4 | 46.3 | — |
| 1200 | 16 | 26,368 | 1,648 | 1,648 | 3,296 | 0.1250 | 0.01772 | 0.0 | 467.3 | 0 | 4 | 398.2 | 56.5 | — |
| 1200 | 32 | 28,192 | 881 | 881 | 1,762 | 0.0625 | 0.01812 | 0.5 | 510.2 | 0 | 5 | 463.0 | 48.5 | — |
| 1200 | 64 | 26,752 | 418 | 418 | 836 | 0.0313 | 0.01897 | 7.3 | 500.7 | 1 | 7 | 411.5 | 91.4 | — |
| 1200 | 128 | 26,368 | 206 | 206 | 412 | 0.0156 | 0.01893 | 0.0 | 491.9 | 1 | 4 | 399.5 | 99.9 | — |

CPU 口径：每样本前后各读一次 getrusage(RUSAGE_SELF)，取 user+system 的毫秒差，覆盖进程内全部线程（包含接收线程，若为 stream）；CPU ms/msg = CPU 毫秒差 / 该样本接收消息数。缓存与后台线程的影响使这些值略高于纯内联成本，只用于同轮相对比较。
syscall 探针：libc getpid 经 P/Invoke 在绑定的主线程紧循环调用；每轮 100000 次 × 5 轮，中位 257.8 ns/call。它只给 syscall 进入/退出成本量级作下界参考，不等于 sendto/recvmmsg 的完整成本。
阶段计时：已启用（仅 roundtrip）。每个迭代在 send 前、send 后、recv 后各读一次 Stopwatch.GetTimestamp；send 阶段 ms 与 recv 阶段 ms 为该样本内累计的墙钟时间。它多出 3 次时间戳读取/迭代，会给逐包路径带来更大的相对开销，因此仅作诊断，正式 pps 对比应在关闭阶段计时的运行中读取。

## 环境

| 项目 | 值 |
| --- | --- |
| CPU | AMD EPYC 7551 32-Core Processor; 2 logical CPUs (0-1 online); cgroup cpuset 0-1; cgroup cpu.max unavailable |
| CPU 拓扑 | physicalCoresUsed=1; threadSiblings=cpu0:0-1,cpu1:0-1 |
| CPU 亲和性 | requested 0; observed CPU 0→0; allowed 0-1 → 0 → 0 |
| 系统 | Ubuntu 24.04.5 LTS (version 24.04); kernel 7.0.0-1013-oracle; X64 |
| 内存 | 952 MiB total; available 330 MiB at start, 326 MiB at end |
| 负载均值 | 0.77 0.89 0.65 1/209 395510 at start; 0.91 0.92 0.66 1/205 395514 at end |
| 运行时 | .NET 11.0.1; Environment.Version 11.0.1; RID linux-x64; X64/X64; 64-bit=true |
| 提交 | 160c06cd55c6ace90574547c34e2e6e262ea99d3 (commitDirty=true); label batch-diagnosis-roundtrip-phase |
| 发布工具链 | self-contained linux-x64 publish using .NET SDK 11.0.101 on the Windows host |
| 远端暂存 | /tmp/tsubasa-udpio only; cleanup verified=true |

## 方法

- 范围：单进程、单基准线程、127.0.0.1 IPv4 UDP 回环。每个迭代先发送 B 个数据报，再接收同样 B 个（收发不重叠）；预热后每 workload 3 个样本，轮内交错，奇数轮逆序。
- 逐包：每条数据报一次 sendto + 一次 recvfrom（libc P/Invoke）。批量：每 B 条数据报一次 sendmmsg + 一次 recvmmsg（批量大小 16, 32, 64, 128）；启动时校验 Linux x64 结构体布局。
- 计数：消息为完成的数据报；字节为每个方向的 UDP 负载字节；syscall 数为 libc P/Invoke 调用次数，包含 EINTR 重试与短返回的续传。每样本消息数按预热吞吐自适应，目标时长 500 ms，见 result.json 的 messagesPerSample。
- 校验：每个 workload 计时前用不同槽位内容自检；消息数或字节不匹配即中止。请求 socket 缓冲 = 1048576 B；发送 socket 有效 SO_SNDBUF = 2097152 B，接收 socket 有效 SO_RCVBUF = 2097152 B。
- 限制：回环微基准（单线程、串行收发）仅测 syscall 批量，不代表 NIC、多流、加密或一般网络栈容量；宿主其他活动未受控。

## 复现

在仓库根目录、Windows 主机上运行（PowerShell 7、git、Windows OpenSSH、.NET SDK 11；使用本机默认 IdentityFile）：

~~~powershell
pwsh -NoProfile -File scripts/bench/run-m0-udp-io.ps1 -OutDir 'docs/dev/benchmarks/udp-io/2026-12-24-batch-pps-diagnosis/roundtrip-phase' -Samples 3 -WarmupMs 300 -SampleMs 500 -Payloads '64,1200' -BatchSizes '16,32,64,128' -BufferBytes 1048576 -Mode roundtrip -Label 'batch-diagnosis-roundtrip-phase' -Cpu 0 -PhaseTiming -SkipPublish
~~~

脚本把项目发布为 linux-x64 self-contained，只暂存 /tmp/tsubasa-udpio 到 E1，用 timeout 运行，从 stdout 取回 JSON，删除目录并确认目录不存在且没有残留基准进程。详细说明与结论见 docs/dev/benchmarks/udp-io/ 和 docs/dev/evidence/udp-io-*.md。
