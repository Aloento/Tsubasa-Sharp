# UDP 批量 I/O pps 诊断 — E1 回环（2026-12-24，schema/2）

**结论：G0 的“批量 I/O 每秒包数明显高于逐包 syscall 版本”在 E1 上仍不成立，建议保留 G0“未全部通过”的结论并把它列为精确的外部条件缺口。**

本次在原有 roundtrip/stream 基准上增加了每样本 `getrusage` CPU 时间、上下文切换、getpid syscall 探针、可选阶段计时和 stream 流控参数，做了两轮 5×600ms 的 roundtrip 重复、两轮 5×600ms 的 stream 重复（修复流控后），以及 3 样本的阶段计时和旧式 spin 对照。原始 JSON、每轮中文摘要和远端控制台都在本目录各子目录中；旧 `docs/dev/benchmarks/udp-io/summary.md` 及旧证据未被改写。

## 结论摘要

- **单线程 roundtrip（send→recv 串行）批量没有增益。** 两轮各 5 个交错样本、10 个配对的合并结果为中位倍速 **0.961×–1.038×**（单配对 0.84–1.24×）。批量确实把 syscalls/msg 从 2.000 降到 2/B（B=16:0.125，B=32:0.0625，B=64:0.03125，B=128:0.015625），但 pps 没有随之提高。旧 canonical 的 1.03–1.06× 落在这次重复的波动范围内。
- **修复 stream 流控后出现约 +10% 的温和批量优势，但不足以称为“明显高于”。** 两轮 stream 重复的合并配对中位为：64B 的 B=32/64/128 是 1.121×/1.134×/1.124×（各 10 个配对中 9 个 >1），1200B 的 B=16/32/64 是 1.114×/1.082×/1.096×；B=128 只有 1.017×；配对范围 0.92–1.42×。两轮 stream 的逐包中位为 22,927–24,500 pps，批量最好中位 27,756 pps；仍只有同机 roundtrip 逐包中位（54,646–60,066 pps）的约 **46–51%**。而且 stream 批量并不是把 syscalls/msg 降到 1/B：`MSG_WAITFORONE` 使 `recvmmsg` 在队列只有少量包时短返回，实测 stream syscalls/msg 只降到 0.58–0.80（见下文）。
- **主要成本是回环内核协议栈每数据报的固定路径，不是 syscall 入口。** `getpid` 探针的每轮中位为 233.5–736.8 ns/call；而 roundtrip 每消息的 CPU 时间为 16.6–20.2 µs。阶段计时中 send 占 14.50–17.41 µs/msg、recv 占 1.46–3.79 µs/msg。就算 sendmmsg/recvmmsg 把 syscall 入口全部消掉（2×0.2–0.7 µs），理论上限也只有约 3–8%；`sendmmsg` 仍要逐数据报走 `udp_sendmsg`/skb/回环路径。
- **E1 只有 1 个物理核（2 个 SMT 兄弟逻辑 CPU，同在 core 0）。** stream 的两个线程合计 CPU 时间约 0.049–0.064 ms/msg（是 roundtrip 的约 2.5–3.5 倍），绝对 pps 只有 roundtrip 的约 40%。stream 批量比同拓扑逐包多约 10% 主要对应主动上下文切换减半（如 64B 逐包 13,641 / 11,861→批量约 5,968–7,013 样本内切换），属于唤醒/调度开销改善，不是系统调用开销“降到可忽略”。
- **因此 G0 字面门槛未满足。** 在 E1 上最多只能说：“两线程共享一个物理核的 stream 拓扑、使用 block 流控 + `MSG_WAITFORONE`、负载 64B/1200B、B=32/64（64B 也含 16/128）时，批量 pps 相对同拓扑逐包高约 8–13%。”这不能支撑 G0 的“明显更高”；绝对吞吐仍低于单线程逐包。需要独立物理核（非 SMT）或真实 NIC/GSO 等外部条件才能进一步回答。

## 修改内容（本任务新增能力，均为 schema/2）

- `src/TsubasaSharp.UdpIoBench/LinuxUdp.cs`：`getrusage(RUSAGE_SELF)` 读取每样本 user+system CPU ms、voluntary/involuntary context switches；`getpid` syscall 探针；roundtrip 可选 send/recv 阶段计时；可选 stream 窗口（自动按有效 SO_RCVBUF 计算，带上限 8192）、流控检查间隔和等待方式（`block`=`Monitor.Wait/PulseAll`，`spin`=`SpinWait`）；`recvmmsg` 使用 `MSG_WAITFORONE` 和 5s 超时（超时抛错而不是挂死）。
- `src/TsubasaSharp.UdpIoBench/{Program.cs,BenchmarkRunner.cs,Models.cs,HostInfo.cs}`：新增 CLI 开关 `--stream-window`、`--flow-check`、`--flow-wait`、`--phase-timing`、`--syscall-probe-iterations`；报告增加 CPU/上下文切换/阶段/探针字段与成对倍速（按样本 index 配对后取中位、最小、最大）；host 信息增加 cgroup cpu.max（v1 回退）、thread siblings 和 physicalCoresUsed；schema 升为 `tsubasa-udp-io-bench/2`。
- `scripts/bench/run-m0-udp-io.ps1`：透传上述参数；schema 校验改为 2；生成中文 summary（成对倍速/CPU/阶段/拓扑/复现命令）；SSH 增加 ServerAlive 选项；未改旧证据生成器。
- 未改 `docs/PLAN.md`、`README.md`、`docs/dev/*report*.md`、解决方案/构建配置或任何其它 agent 的文件；未 git commit/push。

## 环境与可复现性

| 项 | 值 |
| --- | --- |
| 主机 | E1（`<ssh-target>`），machine `Aloento-AMD-SJ-1`，KVM；Ubuntu 24.04.5 LTS，kernel `7.0.0-1013-oracle` x86_64 |
| CPU | AMD EPYC 7551 32-Core Processor；online CPUs 0-1；cgroup cpuset 0-1；`threadSiblings=cpu0:0-1,cpu1:0-1`，`physicalCoresUsed=1`（lscpu 两个 CPU 都是 core 0）；cgroup `cpu.max=unavailable` |
| 内存 / 负载 | ~952 MiB（可用 ~330–392 MiB）；各轮 `/proc/loadavg` 起点 0.26–0.87、终点 0.43–1.72（2 vCPU，宿主机存在其它活动） |
| .NET | 本机 SDK 11.0.101（`dotnet publish -c Release -r linux-x64 --self-contained true`）；远端 `.NET 11.0.1`，RID linux-x64 |
| 拓扑 | 127.0.0.1 IPv4 UDP loopback；roundtrip：单线程 pinned CPU 0，每批 send 后 recv 同批；stream：sender CPU 0 + receiver CPU 1（同一物理核的 SMT 兄弟），窗口由有效 SO_RCVBUF 自动算得 963（64B）/471（1200B），flow-check=64，block 等待 |
| 采样 | 每 workload 预热 300ms，5 个样本 × 目标 600ms（阶段计时为 3×500ms，旧式 spin 对照为 3×400ms）；轮内 workload 交错，奇数轮逆序；每样本自适应消息数；自检和计数守恒校验全通过 |
| 运行时间 | 2026-12-24 14:58–15:10 UTC；各 JSON 的 `commit` 为 f55c9ae / e430cdf / 160c06c（变化来自其它 agent 的并行提交），`commitDirty=true`，因为本次改动与并行工作当时未提交；可复现性以各 JSON 的 `commandLine`、`parameters`、`runtime` 以及下面列出的源文件 sha256 为准 |
| 源文件 sha256 | `LinuxUdp.cs` 8d711703…bd91；`Models.cs` b0216159…969a；`Program.cs` 16d36421…d399；`BenchmarkRunner.cs` 0232f7d1…9695；`HostInfo.cs` e9fa9fbd…6eb5；`run-m0-udp-io.ps1` bd6f03f6…66c8（完整值见 evidence 文档） |

## 实验矩阵

| 子目录 | 模式与关键参数 | 用途 | 完整参数 |
| --- | --- | --- | --- |
| `roundtrip-a` / `roundtrip-b` | roundtrip，5×600ms，payload 64/1200，B=16/32/64/128，buffer 1 MiB，CPU 0 | 主结论、重复性 | `result.json` 的 parameters/commandLine |
| `stream-a` / `stream-b` | stream，5×600ms，同 payload/B，自动窗口 963/471，block，flow-check 64 | 主结论、重复性 | 同上 |
| `roundtrip-phase` | roundtrip，3×500ms，`--phase-timing` | 诊断 send/recv 阶段占比（含计时开销，不作主 pps 口径） | 同上 |
| `stream-legacy-spin` | stream，3×400ms，`--stream-window 320 --flow-wait spin`，其余同 stream | 旧式 spin 流控对照（仍用新的 `MSG_WAITFORONE` 接收路径，不是旧二进制逐位复现；3 样本仅探索性） | 同上 |

## 结果（数字由 `result.json` 聚合）

下面两张“两次重复”表的“中位倍速”是每轮 5 个样本的交错中位；合并列是把两轮共 10 个同条件成对倍速合在一起取中位和范围（不是把两个中位简单平均）。每轮原始 pps/CPU/syscall 见各子目录 `summary.md` 与 `result.json`。

#### roundtrip 两次重复
| 负载 (B) | 批量 | roundtrip-a 中位倍速（配对范围） | roundtrip-b 中位倍速（配对范围） | 合并 10 配对中位 [最小–最大] | CPU ms/msg 逐包→批量（a / b） |
| ---: | ---: | ---: | ---: | ---: | ---: |
| 64 | 16 | 0.905×（0.85–1.04） | 1.020×（0.93–1.10） | 0.961× [0.85–1.10]，>1 4/10 | 0.0166→0.0184 / 0.0182→0.0179 |
| 64 | 32 | 0.962×（0.93–1.05） | 1.082×（1.00–1.12） | 1.038× [0.93–1.12]，>1 6/10 | 0.0166→0.0173 / 0.0182→0.0169 |
| 64 | 64 | 0.976×（0.94–1.14） | 1.018×（0.92–1.05） | 1.013× [0.92–1.14]，>1 5/10 | 0.0166→0.0170 / 0.0182→0.0179 |
| 64 | 128 | 0.929×（0.88–1.00） | 1.046×（1.01–1.15） | 1.005× [0.88–1.15]，>1 5/10 | 0.0166→0.0179 / 0.0182→0.0174 |
| 1200 | 16 | 0.985×（0.96–1.24） | 1.001×（0.96–1.12） | 1.007× [0.96–1.24]，>1 5/10 | 0.0181→0.0183 / 0.0183→0.0183 |
| 1200 | 32 | 1.003×（0.94–1.19） | 1.021×（0.98–1.15） | 1.017× [0.94–1.19]，>1 7/10 | 0.0181→0.0180 / 0.0183→0.0179 |
| 1200 | 64 | 0.951×（0.84–1.11） | 0.956×（0.89–1.14） | 0.963× [0.84–1.14]，>1 4/10 | 0.0181→0.0190 / 0.0183→0.0192 |
| 1200 | 128 | 0.987×（0.96–1.14） | 0.977×（0.94–1.08） | 0.992× [0.94–1.14]，>1 5/10 | 0.0181→0.0183 / 0.0183→0.0187 |

#### stream 两次重复
| 负载 (B) | 批量 | stream-a 中位倍速（配对范围） | stream-b 中位倍速（配对范围） | 合并 10 配对中位 [最小–最大] | CPU ms/msg 逐包→批量（a / b） |
| ---: | ---: | ---: | ---: | ---: | ---: |
| 64 | 16 | 1.125×（1.02–1.18） | 1.038×（1.03–1.18） | 1.048× [1.02–1.18]，>1 10/10 | 0.0489→0.0493 / 0.0539→0.0515 |
| 64 | 32 | 1.143×（1.02–1.21） | 1.116×（0.97–1.12） | 1.121× [0.97–1.21]，>1 9/10 | 0.0489→0.0563 / 0.0539→0.0569 |
| 64 | 64 | 1.134×（0.98–1.17） | 1.116×（1.01–1.33） | 1.134× [0.98–1.33]，>1 9/10 | 0.0489→0.0519 / 0.0539→0.0481 |
| 64 | 128 | 1.126×（0.98–1.31） | 1.142×（1.03–1.18） | 1.124× [0.98–1.31]，>1 9/10 | 0.0489→0.0519 / 0.0539→0.0557 |
| 1200 | 16 | 1.133×（1.06–1.42） | 1.061×（1.06–1.20） | 1.114× [1.06–1.42]，>1 10/10 | 0.0635→0.0460 / 0.0593→0.0517 |
| 1200 | 32 | 0.965×（0.94–1.09） | 1.172×（1.04–1.37） | 1.082× [0.94–1.37]，>1 8/10 | 0.0635→0.0533 / 0.0593→0.0479 |
| 1200 | 64 | 1.099×（0.92–1.25） | 1.188×（1.04–1.37） | 1.096× [0.92–1.37]，>1 8/10 | 0.0635→0.0476 / 0.0593→0.0534 |
| 1200 | 128 | 1.003×（0.96–1.12） | 1.024×（1.01–1.30） | 1.017× [0.96–1.30]，>1 7/10 | 0.0635→0.0545 / 0.0593→0.0541 |

#### 绝对 pps 与切换（两次重复的中位 pps；每样本 5 次取中位）
| 模式 | 负载 (B) | 逐包 pps（a / b） | 批量 pps 16 / 32 / 64 / 128（a / b） |
| --- | ---: | ---: | --- |
| roundtrip | 64 | 60066 / 54837 | 54342 / 55923；57759 / 59334；58649 / 55832；55783 / 57334 |
| roundtrip | 1200 | 55333 / 54646 | 54510 / 54708；55504 / 55811；52602 / 52217；54621 / 53372 |
| stream | 64 | 23554 / 23917 | 26494 / 24830；26927 / 26693；26714 / 26694；26519 / 27310 |
| stream | 1200 | 24500 / 22927 | 27756 / 24320；23639 / 26865；26919 / 27240；24575 / 23483 |

#### 流控切换（每样本内切换次数，stream 两次重复）
| 负载 (B) | 批量 | stream-a 逐包→批量 vcs | stream-b 逐包→批量 vcs |
| ---: | ---: | ---: | ---: |
| 64 | 16 | 13641→5968 | 11861→6466 |
| 64 | 32 | 13641→6726 | 11861→6849 |
| 64 | 64 | 13641→6822 | 11861→7013 |
| 1200 | 16 | 7118→7171 | 10587→7311 |
| 1200 | 32 | 7118→7219 | 10587→7367 |
| 1200 | 64 | 7118→6174 | 10587→6046 |

#### roundtrip 阶段计时（roundtrip-phase，3×500ms，含计时开销，仅诊断）
| 负载 (B) | 批量 | 中位 pps | send µs/msg | recv µs/msg | send+recv µs/msg | CPU ms/msg |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 64 | 1 | 56621 | 15.93 | 1.62 | 17.55 | 0.0177 |
| 64 | 16 | 58363 | 15.28 | 1.53 | 16.81 | 0.0171 |
| 64 | 32 | 55217 | 14.81 | 3.18 | 17.99 | 0.0181 |
| 64 | 64 | 55219 | 15.48 | 1.80 | 17.28 | 0.0181 |
| 64 | 128 | 54885 | 14.50 | 1.46 | 15.96 | 0.0182 |
| 1200 | 1 | 49626 | 17.41 | 1.82 | 19.24 | 0.0202 |
| 1200 | 16 | 56420 | 15.10 | 2.14 | 17.25 | 0.0177 |
| 1200 | 32 | 55206 | 16.42 | 1.72 | 18.14 | 0.0181 |
| 1200 | 64 | 53048 | 15.38 | 3.42 | 18.80 | 0.0190 |
| 1200 | 128 | 52800 | 15.15 | 3.79 | 18.94 | 0.0189 |

#### 旧式 spin 流控对照（stream-legacy-spin，窗口 320，spin，3×400ms）
| 负载 (B) | 批量 | 中位倍速 | 配对中位 [范围] | 中位 pps（逐包→批量） |
| ---: | ---: | ---: | ---: | ---: |
| 64 | 16 | 1.130× | 1.140 [1.11–1.15] | 23807→26905 |
| 64 | 32 | 1.278× | 1.254 [1.03–1.32] | 23807→30433 |
| 64 | 64 | 1.126× | 1.136 [0.93–1.43] | 23807→26810 |
| 64 | 128 | 1.135× | 1.145 [1.11–1.16] | 23807→27019 |
| 1200 | 16 | 0.858× | 0.980 [0.86–1.06] | 26336→22596 |
| 1200 | 32 | 1.023× | 1.023 [0.98–1.27] | 26336→26942 |
| 1200 | 64 | 1.032× | 0.996 [0.97–1.59] | 26336→27186 |
| 1200 | 128 | 1.013× | 1.013 [0.94–1.28] | 26336→26670 |

### 关键观察

- roundtrip 的 16 组（轮次×负载×批量）里只有 7 组的中位倍速 >1，合并中位最高 1.038×；CPU ms/msg 在逐包与批量之间没有随 B 增大的系统下降。
- stream 的 64B 四种批量在两轮中都高于 1（b16 合并 1.048×，b32–128 合并 1.121–1.134×）；1200B 的 b16–64 为 1.082–1.114×，但单轮有 0.965× 和 0.92–1.06× 的配对反例，b128 仅 1.017×。这不是“随批量单调变快”，更像减少阻塞唤醒次数带来的有限收益。
- stream 的 `syscalls/msg` 在 `MSG_WAITFORONE` 下是 2.0→约 0.58–0.80（B=16..128，且因负载/轮次不同），不是期望的 1/B。例如 stream-a 64B B=32：send syscalls 中位 507、recv syscalls 9,196、总 9,703，对应每样本约 16,224 条消息，`recvmmsg` 平均约 1.8 条/调用；原因是接收线程每次被唤醒只排空当时已入队的少量包就返回。相比之下 roundtrip 是严格的 2/B。任何“批量把 syscall 减少 32×/64×”的结论只对 roundtrip（或接收端能积累满批的旧路径）成立，不能套到本次 stream 路径。
- 旧式 spin 对照的 64B 也看到 1.13–1.28×，但 1200B 为 0.858–1.032×，且只有 3 个样本、配对范围 0.86–1.59×；它不能作为稳定通过的证据，也不能单独证明是 block 还是 `MSG_WAITFORONE` 的作用。旧 canonical 与新两轮之间的流控/实现差异意味着跨批次比较只能定性。

## 诊断（为什么批量 syscall 没有转化为明显更高的 pps）

1. **每消息 CPU 成本与 syscall 入口量级对比。** roundtrip 主运行每消息 CPU 中位为 0.0166–0.0192 ms（≈16.6–19.2 µs）；阶段计时给出 send 阶段 14.5–17.4 µs/msg、recv 阶段 1.46–3.79 µs/msg；`getpid` 探针 233.5–736.8 ns/call。即使 syscall 入口开销完全消失，最多也只能解释 17 µs 中的个位数百分比，且实测探针自身也有较大波动。roundtrip 的批量优势没有超过 ±4% 的噪声包络，与这个量级相符。
2. **`sendmmsg` 没省掉每数据报的内核路径。** 批次只省去用户/内核切换和参数拷贝；每个 datagram 仍各走一次 UDP 发送、路由/回环、skb 分配/入队以及接收拷贝。E1 的阶段计时显示 send 阶段占绝大部分，且随 B 从 1 到 128 没有趋势性下降（如 64B：15.93→14.50 µs/msg；1200B：17.41→15.15 µs/msg）。
3. **SMT 单物理核 + 两线程同步。** stream 的 send 和 recv 线程虽然分到 CPU 0/1，但 `thread_siblings=0-1`、`physicalCoresUsed=1`，共享一条物理核的取指/执行资源；两个线程的 CPU 时间合计 0.046–0.064 ms/msg，远高于单线程 roundtrip 的 ~0.017 ms/msg。绝对 stream pps 只有 roundtrip 的约 38–51%。本次数据不能把 SMT 争用与“stream 本身更慢”拆开；需要在两个独立物理核（或 NIC 中断分核）上重测。
4. **stream 的 +10% 来自唤醒/切换减少。** 例如 64B：逐包主动切换 13,641/11,861 → 批量（b16–128）约 5,968–7,013；批量用 `recvmmsg` 一次唤醒排空一小批、发送端窗口 block 等待减少空转。CPU ms/msg 并没有随批量一致下降，syscalls/msg 也只降到约 0.6。它远不足以把系统调用开销变为“可忽略”。
5. **测量口径。** 主结果用同轮交错、配对倍速与两轮重复，避免把单次排序波动当成提升；阶段计时会额外增加每迭代时间戳（观察到对逐包路径有约数 µs 级影响），只用于归因，不用于通过判定。E1 的 `/proc/loadavg` 0.26–1.72 与共享宿主机负载、SMT 调度都会增加方差；两次 stream 重复都保留了完整样本数组可见。

## 失败/未测与限制

- **E1 外部条件限制**：只有 1 个物理核的 2 个 SMT 逻辑 CPU，没有第二个物理核；无可用 NIC（只有 loopback）、无 RSS/多队列、本任务也未实现 GSO/UDP_SEGMENT 批量合并。无法在本机检验“2 物理核或真实 NIC 下批量 I/O 是否明显更高”。
- **未做**：send-only/receive-only 新 workload、两个独立进程各占一 CPU 的并发 roundtrip、UDP_SEGMENT/GSO。原因是现有数据已表明 sendmmsg 的 syscall 收益受每包内核成本封顶，且 E1 没有独立物理核；这些是下一步条件而非隐藏的通过项。
- **传输不稳定**：本机 CloudflareWARP（192.0.2.1）到 E1 的 SSH/SCP 中途多次报 `Connection to 192.0.2.2 closed by remote host` 或 `connect to host 192.0.2.2 port 22: Connection timed out`。主 pilot 1 次、roundtrip-b 2 次、stream-a 1 次、stream-b 1 次尝试在产生结果前失败；失败轮不写 result.json，脚本 finally 均执行清理并验证 `REMOTE_ROOT_ABSENT`/`NO_BENCH_PROCESS`，随后重试才得到上面六轮正式 JSON。原始失败仅留在各轮 `artifacts/udp-io` 临时日志被后续覆盖，未伪造 JSON。
- **未测**：Windows 本地 loopback（本机无可用 WSL 发行版，未找到其它 Linux 环境）；长期稳定性/多小时压测；NIC/真实网络 RTT。
- E1 `/proc/loadavg` 在 stream-b 末达 1.72（2 vCPU），说明宿主还有其他活动；本轮只声称在这一受控脚本、该时段的测量范围内有效。

## 复现

在仓库根目录（PowerShell 7；默认 IdentityFile 为 `<ssh-key-path>`）：

```powershell
# 1) publish（或直接运行脚本不加 -SkipPublish）
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'; $env:DOTNET_NOLOGO = '1'
& '%USERPROFILE%/.dotnet/dotnet.exe' publish src/TsubasaSharp.UdpIoBench/TsubasaSharp.UdpIoBench.csproj -c Release -r linux-x64 --self-contained true --nologo -v minimal -o artifacts/udp-io/publish-linux-x64

# 2) 主结论两轮（换 OutDir 后缀即可重复；不要加 -Force 覆盖已有目录）
pwsh -NoProfile -File scripts/bench/run-m0-udp-io.ps1 -OutDir 'docs/dev/benchmarks/udp-io/2026-12-24-batch-pps-diagnosis/roundtrip-a' -Samples 5 -WarmupMs 300 -SampleMs 600 -Payloads '64,1200' -BatchSizes '16,32,64,128' -Mode roundtrip -Cpu 0 -Label 'batch-diagnosis-roundtrip-a' -SkipPublish
pwsh -NoProfile -File scripts/bench/run-m0-udp-io.ps1 -OutDir 'docs/dev/benchmarks/udp-io/2026-12-24-batch-pps-diagnosis/stream-a' -Samples 5 -WarmupMs 300 -SampleMs 600 -Payloads '64,1200' -BatchSizes '16,32,64,128' -Mode stream -Cpu 0 -FlowWait block -Label 'batch-diagnosis-stream-a' -SkipPublish

# 3) 诊断轮
pwsh -NoProfile -File scripts/bench/run-m0-udp-io.ps1 -OutDir 'docs/dev/benchmarks/udp-io/2026-12-24-batch-pps-diagnosis/roundtrip-phase' -Samples 3 -WarmupMs 300 -SampleMs 500 -Payloads '64,1200' -BatchSizes '16,32,64,128' -Mode roundtrip -Cpu 0 -PhaseTiming -Label 'batch-diagnosis-roundtrip-phase' -SkipPublish
pwsh -NoProfile -File scripts/bench/run-m0-udp-io.ps1 -OutDir 'docs/dev/benchmarks/udp-io/2026-12-24-batch-pps-diagnosis/stream-legacy-spin' -Samples 3 -WarmupMs 300 -SampleMs 400 -Payloads '64,1200' -BatchSizes '16,32,64,128' -Mode stream -Cpu 0 -StreamWindow 320 -FlowWait spin -Label 'batch-diagnosis-stream-legacy-spin' -SkipPublish
```

脚本只允许在 E1 `/tmp/tsubasa-udpio` 暂存；每轮结束打印 `REMOTE_ROOT_ABSENT` 和 `NO_BENCH_PROCESS`。远端原始 JSON 位于各子目录 `result.json`，完整输出在各自 `run.log`；如需重跑，请在无上一次残留时运行（脚本自身的 preflight 会拒绝已有 `/tmp/tsubasa-udpio`）。

## 本目录文件

| 路径 | 说明 |
| --- | --- |
| `roundtrip-a/`、`roundtrip-b/` | roundtrip 两轮：`result.json`（含 48+ 样本数组）、中文 `summary.md`、`run.log` |
| `stream-a/`、`stream-b/` | stream 两轮（block，自动窗口）：同上 |
| `roundtrip-phase/` | 阶段计时诊断轮 |
| `stream-legacy-spin/` | 旧式 spin + 窗口 320 对照轮 |
| `../../../evidence/udp-io-batch-pps-diagnosis.md` | 新证据说明（中文） |

## 源文件指纹

```text
0232f7d1e55bd3477c36bf6f3b5aea3e93e53b04c32b425e2f62ec6212fa9695  src/TsubasaSharp.UdpIoBench/BenchmarkRunner.cs
e9fa9fbdfb1e93c30ef163a8528fb160a82e58d8f074179a1b7ecfbad1b36eb5  src/TsubasaSharp.UdpIoBench/HostInfo.cs
8d711703631701ec0850818b7dbf82ea6bbfcc59a7ebca5d57265fd38b65bd91  src/TsubasaSharp.UdpIoBench/LinuxUdp.cs
b02161594698768e61e3ab4ee066994735aaf6d57eab54c21f896da1769e669a  src/TsubasaSharp.UdpIoBench/Models.cs
16d364218d1563633ad8b5088c65e2e39798500b682f4435e15ca9507e56d399  src/TsubasaSharp.UdpIoBench/Program.cs
9fa4407af8277d3fae0a5004b59e47c072fbcfb1af85c06ed960ba843b1bf950  src/TsubasaSharp.UdpIoBench/TsubasaSharp.UdpIoBench.csproj
bd6f03f627e944590eb122ea2e2580a9937675799e53eb2bd5ec76213d3e66c8  scripts/bench/run-m0-udp-io.ps1
```
