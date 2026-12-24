# UDP 批量 I/O pps 诊断证据（E1，2026-12-24，schema/2）

**结论：未满足 G0“批量 I/O 每秒包数明显高于逐包 syscall 版本”的门槛。** 单线程 roundtrip 上 2.0→2/B 的 syscall 降幅没有转化为 pps 提升（两轮 10 配对合并中位 0.961×–1.038×）。stream 在改为 block 流控 + `MSG_WAITFORONE` 后出现约 +8–13% 的温和批量优势（合并配对中位最高 1.134×），但绝对 pps 只有约 23–28k，约为 roundtrip 逐包 55–60k 的 46–51%；且 `MSG_WAITFORONE` 让 stream 的 `recvmmsg` 经常短返回，syscalls/msg 实测仅 2.0→约 0.58–0.80，而不是 1/B。证据不支持“系统调用开销降到可忽略”。

- 完整说明、实验矩阵、方法/限制/复现命令：[summary.md](../benchmarks/udp-io/2026-12-24-batch-pps-diagnosis/summary.md)
- 原始 JSON 与每轮中文摘要（新目录，不改旧证据）：[roundtrip-a](../benchmarks/udp-io/2026-12-24-batch-pps-diagnosis/roundtrip-a/result.json)、[roundtrip-b](../benchmarks/udp-io/2026-12-24-batch-pps-diagnosis/roundtrip-b/result.json)、[stream-a](../benchmarks/udp-io/2026-12-24-batch-pps-diagnosis/stream-a/result.json)、[stream-b](../benchmarks/udp-io/2026-12-24-batch-pps-diagnosis/stream-b/result.json)、[roundtrip-phase](../benchmarks/udp-io/2026-12-24-batch-pps-diagnosis/roundtrip-phase/result.json)、[stream-legacy-spin](../benchmarks/udp-io/2026-12-24-batch-pps-diagnosis/stream-legacy-spin/result.json)。每轮还有 `summary.md` 与 `run.log`。
- 旧结果保留未改：[旧 summary](../benchmarks/udp-io/summary.md)、[旧证据 udp-io-m0.md](./udp-io-m0.md)。

## 改动

- `src/TsubasaSharp.UdpIoBench/`：每样本 `getrusage(RUSAGE_SELF)` CPU ms 和上下文切换；`getpid` syscall 探针；roundtrip 可选 send/recv 阶段计时；stream 可选窗口/检查间隔/`block|spin` 流控等待；`recvmmsg` 使用 `MSG_WAITFORONE` 与 5s 超时；报告 schema 升为 `tsubasa-udp-io-bench/2`，并增加配对倍速、CPU、阶段、host cgroup/拓扑字段。
- `scripts/bench/run-m0-udp-io.ps1`：新增 `-StreamWindow`、`-FlowCheck`、`-FlowWait`、`-PhaseTiming`、`-SyscallProbeIterations`；schema/2 校验；中文摘要生成；SSH ServerAlive 选项。旧目录与本任务范围外文件未改；未 git commit/push。
- 未实现 GSO/UDP_SEGMENT、send-only/receive-only 新 workload、独立物理核或 NIC 测试（外部条件/E1 不允许）；详见 summary 的限制段。

## 关键实测（详细表在 summary.md）

| 检查 | 结果 |
| --- | --- |
| E1 | `Aloento-AMD-SJ-1`，Ubuntu 24.04.5 LTS，kernel 7.0.0-1013-oracle x86_64，KVM，AMD EPYC 7551；online CPUs 0-1，同一物理核 SMT 兄弟（`physicalCoresUsed=1`），cgroup cpuset 0-1，~952 MiB；.NET 11.0.1 / SDK 11.0.101（publish linux-x64 self-contained） |
| roundtrip 主结果（两轮 5×600ms，payload 64/1200，B=16/32/64/128） | 合并 10 配对中位倍速 0.961×–1.038×，单配对 0.84–1.24×；syscalls/msg 2.0→0.125/0.0625/0.03125/0.015625；CPU ms/msg 0.0166–0.0202 |
| stream 主结果（两轮 5×600ms，自动窗口 963/471，block，flow-check 64） | 合并配对中位：64B b16/32/64/128 = 1.048/1.121/1.134/1.124×；1200B b16/32/64/128 = 1.114/1.082/1.096/1.017×；配对范围 0.92–1.42×；绝对 pps 22,927–27,756 |
| stream 实际 syscall 数 | `MSG_WAITFORONE` 下 2.0→约 0.58–0.80 syscalls/msg（例如 stream-a 64B B=32：每样本 ~16,224 msg，send 507 次 + recv 9,196 次；平均 recvmmsg ≈1.8 msg/调用），不是 1/B |
| 归因：CPU/阶段/探针 | roundtrip `getpid` 探针轮中位 233.5–736.8 ns/call；每消息 CPU 16.6–20.2 µs；roundtrip-phase send 14.50–17.41 µs/msg、recv 1.46–3.79 µs/msg；stream 两线程 CPU 合计 0.046–0.064 ms/msg；64B 主动切换 13,641/11,861→批量约 5,968–7,013 |
| 结论 | 每包 UDP/回环内核路径占主导（sendmmsg 仅省入口/拷贝），syscall 入口可解释的理论上限仅个位数 %；stream 的 +10% 主要来自唤醒/切换减少，且 E1 只有 1 个物理核（SMT 争用），绝对 pps 仍低于单线程逐包。**G0 字面门槛未满足，建议保持 G0 未全部通过。** |

## 验证与清理

- 本地构建：`DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 %USERPROFILE%/.dotnet/dotnet.exe build src/TsubasaSharp.UdpIoBench/TsubasaSharp.UdpIoBench.csproj -c Release --nologo` → 成功，0 警告 0 错误。
- 脚本解析：PowerShell `Parser::ParseFile(scripts/bench/run-m0-udp-io.ps1)` → `PARSE_OK`；`git diff --check -- src/TsubasaSharp.UdpIoBench scripts/bench/run-m0-udp-io.ps1` 退出 0。
- 每轮正式运行由脚本在 finally 中验证清理：六轮控制台均打印 `REMOTE_ROOT_ABSENT (ls -d /tmp/tsubasa-udpio exited nonzero)` 与 `NO_BENCH_PROCESS`。
- 最终独立只读核查（2026-12-24T15:14:54Z，E1）：

```text
E1_UTC=2026-12-24T15:14:54Z
REMOTE_ROOT_ABSENT
NO_BENCH_PROCESS
NO_OTHER_TSUBASA_TMP_ENTRY
```

命令：`ssh -i "<ssh-key-path>" -o BatchMode=yes -o ConnectTimeout=15 -o IdentitiesOnly=yes <ssh-target> '...'`，在 E1 只读检查 `/tmp/tsubasa-udpio`、`ps` 中 `TsubasaSharp.UdpIoBench` 进程、`/tmp` 中其它 tsubasa 条目。

- 传输失败记录：本机 CloudflareWARP 到 E1 的 SSH/SCP 有多次瞬时 `Connection closed by remote host` / `connect ... port 22 timeout`（主 pilot 1 次、roundtrip-b 2 次、stream-a 1 次、stream-b 1 次尝试），均未写出结果 JSON；脚本 finally 清理验证通过，重试后得到上面六轮正式 JSON。失败尝试仅在 `artifacts/udp-io` 临时日志中，未纳入结果统计。
- E1 `/proc/loadavg` 在各正式轮为 0.26–1.72（2 vCPU，宿主其它活动未受控）；样本内使用交错与配对比较。

## 源文件指纹（运行发布时的工作树）

```text
0232f7d1e55bd3477c36bf6f3b5aea3e93e53b04c32b425e2f62ec6212fa9695  src/TsubasaSharp.UdpIoBench/BenchmarkRunner.cs
e9fa9fbdfb1e93c30ef163a8528fb160a82e58d8f074179a1b7ecfbad1b36eb5  src/TsubasaSharp.UdpIoBench/HostInfo.cs
8d711703631701ec0850818b7dbf82ea6bbfcc59a7ebca5d57265fd38b65bd91  src/TsubasaSharp.UdpIoBench/LinuxUdp.cs
b02161594698768e61e3ab4ee066994735aaf6d57eab54c21f896da1769e669a  src/TsubasaSharp.UdpIoBench/Models.cs
16d364218d1563633ad8b5088c65e2e39798500b682f4435e15ca9507e56d399  src/TsubasaSharp.UdpIoBench/Program.cs
9fa4407af8277d3fae0a5004b59e47c072fbcfb1af85c06ed960ba843b1bf950  src/TsubasaSharp.UdpIoBench/TsubasaSharp.UdpIoBench.csproj
bd6f03f627e944590eb122ea2e2580a9937675799e53eb2bd5ec76213d3e66c8  scripts/bench/run-m0-udp-io.ps1
```

各原始 JSON 的 `commit` 为 f55c9ae / e430cdf / 160c06c（其它 agent 并行推进 HEAD 所致）且 `commitDirty=true`；上述 sha256、JSON 中 `commandLine`/`parameters`/`runtime` 与 publish 日志共同固定实际运行代码。
