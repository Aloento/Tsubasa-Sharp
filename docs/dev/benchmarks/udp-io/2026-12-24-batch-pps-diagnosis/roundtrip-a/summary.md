# UDP 批量 I/O 基准 — E1 回环（schema/2）

生成时间 2026-12-24 14:59:19 UTC，执行主机 E1（<ssh-target>），脚本 scripts/bench/run-m0-udp-io.ps1。
原始数据：[result.json](./result.json)；远端控制台：`run.log`。

## 结果

每条消息是一个 UDP 数据报，在 127.0.0.1 发送一次并由回环接收一次；pps = 接收消息数 / 墙钟秒。每个 workload 预热后取 5 个样本（轮次内各 workload 交错，奇数轮逆序），表中为中位数。

| 负载 (B) | 批量大小 | 逐包中位 pps | 批量中位 pps | 中位 pps 比 | 配对倍速中位（范围） | syscalls/msg（逐包 → 批量） | CPU ms/msg（逐包 → 批量） |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 64 | 16 | 60,066 | 54,342 | 0.90× | 0.90×（0.85–1.04×） | 2.0000 → 0.1250 | 0.01664 → 0.01840 |
| 64 | 32 | 60,066 | 57,759 | 0.96× | 0.99×（0.93–1.05×） | 2.0000 → 0.0625 | 0.01664 → 0.01731 |
| 64 | 64 | 60,066 | 58,649 | 0.98× | 0.97×（0.94–1.14×） | 2.0000 → 0.0313 | 0.01664 → 0.01705 |
| 64 | 128 | 60,066 | 55,783 | 0.93× | 0.92×（0.88–1.00×） | 2.0000 → 0.0156 | 0.01664 → 0.01794 |
| 1200 | 16 | 55,333 | 54,510 | 0.99× | 1.03×（0.96–1.24×） | 2.0000 → 0.1250 | 0.01807 → 0.01834 |
| 1200 | 32 | 55,333 | 55,504 | 1.00× | 1.01×（0.94–1.19×） | 2.0000 → 0.0625 | 0.01807 → 0.01802 |
| 1200 | 64 | 55,333 | 52,602 | 0.95× | 0.97×（0.84–1.11×） | 2.0000 → 0.0313 | 0.01807 → 0.01901 |
| 1200 | 128 | 55,333 | 54,621 | 0.99× | 1.00×（0.96–1.14×） | 2.0000 → 0.0156 | 0.01807 → 0.01831 |

按中位 pps：1 / 8 个批量用例高于逐包；配对倍速中位数范围 0.90×–1.03×（配对倍速 = 同一轮样本中批量 pps / 逐包 pps，再取中位数）。
是否“明显高于逐包”需结合配对范围与中位数判断；若中位倍速接近 1、配对范围跨过 1，或逐包与批量的样本分布明显重叠，则本次数据不支持该结论。

完整性：10 个 workload 的 self-test 全部通过；50 个计时样本均满足发送数 = 接收数、发送字节 = 接收字节 = 消息数 × 负载字节、总 syscall 数 = send + recv 计数。

## 逐 workload 中位数

| 负载 (B) | 批量 | 每样本消息数 | 发送 syscall | 接收 syscall | 总 syscall | syscalls/msg | CPU ms/msg | user ms | system ms | 主动切换 | 被动切换 | send 阶段 ms | recv 阶段 ms | 流控窗口 |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 64 | 1 | 32,438 | 32,438 | 32,438 | 64,876 | 2.0000 | 0.01664 | 25.7 | 518.6 | 1 | 4 | — | — | — |
| 64 | 16 | 35,392 | 2,212 | 2,212 | 4,424 | 0.1250 | 0.01840 | 3.3 | 648.0 | 0 | 6 | — | — | — |
| 64 | 32 | 34,048 | 1,064 | 1,064 | 2,128 | 0.0625 | 0.01731 | 0.0 | 589.4 | 0 | 6 | — | — | — |
| 64 | 64 | 34,880 | 545 | 545 | 1,090 | 0.0313 | 0.01705 | 0.0 | 594.7 | 0 | 6 | — | — | — |
| 64 | 128 | 32,256 | 252 | 252 | 504 | 0.0156 | 0.01794 | 0.2 | 575.0 | 0 | 5 | — | — | — |
| 1200 | 1 | 33,130 | 33,130 | 33,130 | 66,260 | 2.0000 | 0.01807 | 38.4 | 567.8 | 1 | 7 | — | — | — |
| 1200 | 16 | 32,384 | 2,024 | 2,024 | 4,048 | 0.1250 | 0.01834 | 0.0 | 592.6 | 0 | 8 | — | — | — |
| 1200 | 32 | 34,240 | 1,070 | 1,070 | 2,140 | 0.0625 | 0.01802 | 0.0 | 616.9 | 0 | 4 | — | — | — |
| 1200 | 64 | 31,808 | 497 | 497 | 994 | 0.0313 | 0.01901 | 6.0 | 602.9 | 1 | 7 | — | — | — |
| 1200 | 128 | 28,032 | 219 | 219 | 438 | 0.0156 | 0.01831 | 2.1 | 512.3 | 1 | 9 | — | — | — |

CPU 口径：每样本前后各读一次 getrusage(RUSAGE_SELF)，取 user+system 的毫秒差，覆盖进程内全部线程（包含接收线程，若为 stream）；CPU ms/msg = CPU 毫秒差 / 该样本接收消息数。缓存与后台线程的影响使这些值略高于纯内联成本，只用于同轮相对比较。
syscall 探针：libc getpid 经 P/Invoke 在绑定的主线程紧循环调用；每轮 100000 次 × 5 轮，中位 233.5 ns/call。它只给 syscall 进入/退出成本量级作下界参考，不等于 sendto/recvmmsg 的完整成本。
阶段计时：未启用（默认；避免每迭代 3 次 Stopwatch.GetTimestamp 给逐包路径带来更大的相对开销）。

## 环境

| 项目 | 值 |
| --- | --- |
| CPU | AMD EPYC 7551 32-Core Processor; 2 logical CPUs (0-1 online); cgroup cpuset 0-1; cgroup cpu.max unavailable |
| CPU 拓扑 | physicalCoresUsed=1; threadSiblings=cpu0:0-1,cpu1:0-1 |
| CPU 亲和性 | requested 0; observed CPU 0→0; allowed 0-1 → 0 → 0 |
| 系统 | Ubuntu 24.04.5 LTS (version 24.04); kernel 7.0.0-1013-oracle; X64 |
| 内存 | 952 MiB total; available 374 MiB at start, 368 MiB at end |
| 负载均值 | 0.58 0.43 0.37 1/205 394214 at start; 0.82 0.51 0.40 1/206 394219 at end |
| 运行时 | .NET 11.0.1; Environment.Version 11.0.1; RID linux-x64; X64/X64; 64-bit=true |
| 提交 | f55c9aea4b008119077850bc2a24690e9bd709fd (commitDirty=true); label batch-diagnosis-roundtrip-a |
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
pwsh -NoProfile -File scripts/bench/run-m0-udp-io.ps1 -OutDir 'docs/dev/benchmarks/udp-io/2026-12-24-batch-pps-diagnosis/roundtrip-a' -Samples 5 -WarmupMs 300 -SampleMs 600 -Payloads '64,1200' -BatchSizes '16,32,64,128' -BufferBytes 1048576 -Mode roundtrip -Label 'batch-diagnosis-roundtrip-a' -Cpu 0 -SkipPublish
~~~

脚本把项目发布为 linux-x64 self-contained，只暂存 /tmp/tsubasa-udpio 到 E1，用 timeout 运行，从 stdout 取回 JSON，删除目录并确认目录不存在且没有残留基准进程。详细说明与结论见 docs/dev/benchmarks/udp-io/ 和 docs/dev/evidence/udp-io-*.md。
