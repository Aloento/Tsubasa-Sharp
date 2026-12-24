# UDP 批量 I/O 基准 — E1 回环（schema/2）

生成时间 2026-12-24 15:03:52 UTC，执行主机 E1（<ssh-target>），脚本 scripts/bench/run-m0-udp-io.ps1。
原始数据：[result.json](./result.json)；远端控制台：`run.log`。

## 结果

每条消息是一个 UDP 数据报，在 127.0.0.1 发送一次并由回环接收一次；pps = 接收消息数 / 墙钟秒。每个 workload 预热后取 5 个样本（轮次内各 workload 交错，奇数轮逆序），表中为中位数。

| 负载 (B) | 批量大小 | 逐包中位 pps | 批量中位 pps | 中位 pps 比 | 配对倍速中位（范围） | syscalls/msg（逐包 → 批量） | CPU ms/msg（逐包 → 批量） |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 64 | 16 | 54,837 | 55,923 | 1.02× | 1.05×（0.93–1.10×） | 2.0000 → 0.1250 | 0.01823 → 0.01788 |
| 64 | 32 | 54,837 | 59,334 | 1.08× | 1.08×（1.00–1.12×） | 2.0000 → 0.0625 | 0.01823 → 0.01685 |
| 64 | 64 | 54,837 | 55,832 | 1.02× | 1.03×（0.92–1.05×） | 2.0000 → 0.0313 | 0.01823 → 0.01791 |
| 64 | 128 | 54,837 | 57,334 | 1.05× | 1.02×（1.01–1.15×） | 2.0000 → 0.0156 | 0.01823 → 0.01744 |
| 1200 | 16 | 54,646 | 54,708 | 1.00× | 0.98×（0.96–1.12×） | 2.0000 → 0.1250 | 0.01829 → 0.01831 |
| 1200 | 32 | 54,646 | 55,811 | 1.02× | 1.02×（0.98–1.15×） | 2.0000 → 0.0625 | 0.01829 → 0.01792 |
| 1200 | 64 | 54,646 | 52,217 | 0.96× | 0.96×（0.89–1.14×） | 2.0000 → 0.0313 | 0.01829 → 0.01915 |
| 1200 | 128 | 54,646 | 53,372 | 0.98× | 0.98×（0.94–1.08×） | 2.0000 → 0.0156 | 0.01829 → 0.01873 |

按中位 pps：6 / 8 个批量用例高于逐包；配对倍速中位数范围 0.96×–1.08×（配对倍速 = 同一轮样本中批量 pps / 逐包 pps，再取中位数）。
是否“明显高于逐包”需结合配对范围与中位数判断；若中位倍速接近 1、配对范围跨过 1，或逐包与批量的样本分布明显重叠，则本次数据不支持该结论。

完整性：10 个 workload 的 self-test 全部通过；50 个计时样本均满足发送数 = 接收数、发送字节 = 接收字节 = 消息数 × 负载字节、总 syscall 数 = send + recv 计数。

## 逐 workload 中位数

| 负载 (B) | 批量 | 每样本消息数 | 发送 syscall | 接收 syscall | 总 syscall | syscalls/msg | CPU ms/msg | user ms | system ms | 主动切换 | 被动切换 | send 阶段 ms | recv 阶段 ms | 流控窗口 |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 64 | 1 | 32,264 | 32,264 | 32,264 | 64,528 | 2.0000 | 0.01823 | 30.9 | 557.4 | 1 | 8 | — | — | — |
| 64 | 16 | 32,320 | 2,020 | 2,020 | 4,040 | 0.1250 | 0.01788 | 0.0 | 575.3 | 0 | 6 | — | — | — |
| 64 | 32 | 36,416 | 1,138 | 1,138 | 2,276 | 0.0625 | 0.01685 | 0.0 | 612.9 | 0 | 8 | — | — | — |
| 64 | 64 | 32,640 | 510 | 510 | 1,020 | 0.0313 | 0.01791 | 1.9 | 582.6 | 0 | 6 | — | — | — |
| 64 | 128 | 32,896 | 257 | 257 | 514 | 0.0156 | 0.01744 | 0.0 | 573.6 | 0 | 5 | — | — | — |
| 1200 | 1 | 32,765 | 32,765 | 32,765 | 65,530 | 2.0000 | 0.01829 | 32.5 | 574.5 | 0 | 6 | — | — | — |
| 1200 | 16 | 32,448 | 2,028 | 2,028 | 4,056 | 0.1250 | 0.01831 | 2.7 | 590.3 | 0 | 7 | — | — | — |
| 1200 | 32 | 27,968 | 874 | 874 | 1,748 | 0.0625 | 0.01792 | 0.1 | 501.1 | 0 | 4 | — | — | — |
| 1200 | 64 | 34,752 | 543 | 543 | 1,086 | 0.0313 | 0.01915 | 3.9 | 662.9 | 1 | 6 | — | — | — |
| 1200 | 128 | 26,496 | 207 | 207 | 414 | 0.0156 | 0.01873 | 0.0 | 496.3 | 1 | 5 | — | — | — |

CPU 口径：每样本前后各读一次 getrusage(RUSAGE_SELF)，取 user+system 的毫秒差，覆盖进程内全部线程（包含接收线程，若为 stream）；CPU ms/msg = CPU 毫秒差 / 该样本接收消息数。缓存与后台线程的影响使这些值略高于纯内联成本，只用于同轮相对比较。
syscall 探针：libc getpid 经 P/Invoke 在绑定的主线程紧循环调用；每轮 100000 次 × 5 轮，中位 710.0 ns/call。它只给 syscall 进入/退出成本量级作下界参考，不等于 sendto/recvmmsg 的完整成本。
阶段计时：未启用（默认；避免每迭代 3 次 Stopwatch.GetTimestamp 给逐包路径带来更大的相对开销）。

## 环境

| 项目 | 值 |
| --- | --- |
| CPU | AMD EPYC 7551 32-Core Processor; 2 logical CPUs (0-1 online); cgroup cpuset 0-1; cgroup cpu.max unavailable |
| CPU 拓扑 | physicalCoresUsed=1; threadSiblings=cpu0:0-1,cpu1:0-1 |
| CPU 亲和性 | requested 0; observed CPU 0→0; allowed 0-1 → 0 → 0 |
| 系统 | Ubuntu 24.04.5 LTS (version 24.04); kernel 7.0.0-1013-oracle; X64 |
| 内存 | 952 MiB total; available 346 MiB at start, 351 MiB at end |
| 负载均值 | 0.82 0.69 0.50 1/205 394654 at start; 0.95 0.74 0.52 1/206 394659 at end |
| 运行时 | .NET 11.0.1; Environment.Version 11.0.1; RID linux-x64; X64/X64; 64-bit=true |
| 提交 | e430cdfd560eed817fd7d727599d6289a685c8e5 (commitDirty=true); label batch-diagnosis-roundtrip-b |
| 发布工具链 | self-contained linux-x64 publish using .NET SDK 11.0.101 on the Windows host |
| 远端暂存 | /tmp/tsubasa-udpio only; cleanup verified=true |

## 方法

- 范围：单进程、单基准线程、127.0.0.1 IPv4 UDP 回环。每个迭代先发送 B 个数据报，再接收同样 B 个（收发不重叠）；预热后每 workload 5 个样本，轮内交错，奇数轮逆序。
- 逐包：每条数据报一次 sendto + 一次 recvfrom（libc P/Invoke）。批量：每 B 条数据报一次 sendmmsg + 一次 recvmmsg（批量大小 16, 32, 64, 128）；启动时校验 Linux x64 结构体布局。
- 计数：消息为完成的数据报；字节为每个方向的 UDP 负载字节；syscall 数为 libc P/Invoke 调用次数，包含 EINTR 重试与短返回的续传。每样本消息数按预热吞吐自适应，目标时长 600 ms，见 result.json 的 messagesPerSample。
- 校验：每个 workload 计时前用不同槽位内容自检；消息数或字节不匹配即中止。请求 socket 缓冲 = 1048576 B；发送 socket 有效 SO_SNDBUF = 2097152 B，接收 socket 有效 SO_RCVBUF = 2097152 B。
- 限制：回环微基准（单线程、串行收发）仅测 syscall 批量，不代表 NIC、多流、加密或一般网络栈容量；宿主其他活动未受控。

## 复现

在仓库根目录、Windows 主机上运行（PowerShell 7、git、Windows OpenSSH、.NET SDK 11；使用本机默认 IdentityFile）：

~~~powershell
pwsh -NoProfile -File scripts/bench/run-m0-udp-io.ps1 -OutDir 'docs/dev/benchmarks/udp-io/2026-12-24-batch-pps-diagnosis/roundtrip-b' -Samples 5 -WarmupMs 300 -SampleMs 600 -Payloads '64,1200' -BatchSizes '16,32,64,128' -BufferBytes 1048576 -Mode roundtrip -Label 'batch-diagnosis-roundtrip-b' -Cpu 0 -SkipPublish
~~~

脚本把项目发布为 linux-x64 self-contained，只暂存 /tmp/tsubasa-udpio 到 E1，用 timeout 运行，从 stdout 取回 JSON，删除目录并确认目录不存在且没有残留基准进程。详细说明与结论见 docs/dev/benchmarks/udp-io/ 和 docs/dev/evidence/udp-io-*.md。
