# M2 E2 netem 额外丢包诊断（2026-12-24）：定位记录、被否决的调优候选与保留修复

> 状态：诊断基于 `c507b8d`，其保留的队列回压修复、harness 诊断字段和全部原始证据已提交为 `e4373f3` 并推送到 origin/main（见 §5「提交范围」）。4 MiB socket buffer 与关闭分层编译的候选已回退，不在最终产品代码中。
> 历史正式基线（`docs/dev/benchmarks/m2-netem-baseline/README.md`、`docs/dev/evidence/m2-netem-baseline/**`）未被覆盖。本文与 `diag-20261224*/`、`docs/dev/evidence/m2-netem-diag-*/` 是新增的诊断记录。

## 0. 最终状态（先看这里）

1. **没有找到可使 C# 在正式 10 s、1200 B、2000 pps 下与 Go 或理论丢包（≈18.55%）一致的直接正向修复。问题未收口，G0/G1/G4/G5 均不得据此宣称通过。**
2. **保留的唯一产品改动**：`src/TsubasaSharp.Cli/ClientRuntime.cs` 把有界 512 队列从 `DropOldest` 改为 `FullMode.Wait` + 异步 `WriteAsync` 背压（`TunnelOutboundQueue`）；新增 `tests/TsubasaSharp.Protocol.Tests/CliOutboundQueueTests.cs` 3 个确定性回归测试。它修复了一个真实但次要的隐藏丢包缺陷；**并不能降低本基线的丢包**。
3. **已全部回退、被正式复测否决的调优候选**（lead m00469 决定；最终产品默认与基线相同）：
   - 4 MiB UDP SO_RCVBUF/SO_SNDBUF 默认值（`UdpSupport.cs` 已 `git checkout` 回 HEAD，无 `SocketBufferBytes`、无 socket buffer 日志）；
   - CLI 产品级 `<TieredCompilation>false</TieredCompilation>`（`TsubasaSharp.Cli.csproj` 已回 HEAD，runtimeconfig 无 `TieredCompilation` 覆盖）；
   - 每秒诊断计数/日志（`ClientRuntime.cs` 中已随回退移除；不留在产品默认路径）。
4. **剩余阻塞 = C# 的每包处理 CPU 成本/调度在 2 vCPU（1 物理核×2 SMT）主机上不足以持续承受 1200 B 的 8000 wire-frames/s。**
   - 候选默认（4 MiB + TieredCompilation=false）的正式 3 轮（175050）：C# loss **0.3682 / 0.53935 / 0.2079**（中位 0.3682），goodput **12.131 / 8.843 / 15.082 Mbit/s**（中位 12.131），p50 RTT **1819 / 3812 / 602 ms**，总 CPU **13.54 / 11.22 / 17.14 s**，CPU s/GB **892.95 / 1014.87 / 901.61**（中位 901.61）；Go 同轮 loss 0.18495/0.1872/0.18595（中位 0.18595），goodput 15.555/15.531/15.542（中位 15.542），CPU s/GB 254.07/272.72/337.31（中位 272.72）。
   - 该组合短期（5 s）样本 174215 曾得 loss 0.1806 / goodput 15.473 / p50 286.6 ms，**未能在 10 s 正式复测重现**；各 C# 轮次随时长发散（20.79%–53.94%），p50 达数秒，且出现 RcvbufErrors（client 810/4048/0，server 1888/2838/0）与 SndbufErrors（client 2267/1488/0，server 2192/1112/1122）。
   - per-thread 快照：`.NET Tiered JIT` 线程 CPU 增量 **0.000 s**（TieredCompilation=false 生效）；CPU 分散在 4–6 个 `.NET TP Worker`（client+server 两进程合计 11.22–17.14 s），schedstat 累计 wait 15.8–26.6 s/进程方向 → 进程可运行线程在等 CPU、整体已争抢饱和。
   - 1100 B secondary（1 轮，175050）：C# loss **0.09805** / goodput **15.873** / CPU 6.37 s / CPU s/GB **321.0** / p50 203.2 ms / p95 918.1 ms；Go 0.0966 / 15.901 / 3.65 s / 183.65 / 185.1 ms / 204.0 ms。1100 B 是 2 帧/echo（4000 frames/s），丢包与 Go/理论（≈9.75%）同量级；1200 B 是 4 帧/echo（8000 frames/s），同一 CPU 预算下持续 10 s 便积压、排队、溢出。这指向**单帧处理效率/调度**这一剩余 blocker，而非协议 5% 丢包逻辑或单一队列缺陷。
5. **最终回退后的产品默认代码未在 E2 重跑**（lead 指示 No more remote experiments）。E2 最后的正式数据 175050 用的是候选默认（tiering off + 4 MiB + Wait）；回退前的对照 174603 是 tiering off + Wait + OS 默认 buffer：loss 0.69835/0.7032/0.69915，goodput 5.792/5.664/5.777，CPU s/GB 640/681/673，server RcvbufErrors 18.9k/18.9k/18.7k → 仅关 tiering 而 buffer 回默认仍 ≈70% 丢包。历史基线（tiering on + OS 默认 buffer + DropOldest）为 73.20% / 5.145 / 1614.1。**最终回退态（tiering on + 默认 buffer + Wait 队列）的 E2 丢包数字只能引用历史基线 ≈70–73%，不能宣称已改善或已修好。**

## 1. E2 环境与不变条件

- E2 `<ssh-target>`：Ubuntu 26.04.1，kernel 7.0.0-1015-oracle，AMD EPYC 7551 2 vCPU（1 物理核×2 SMT），951 MiB RAM；load、echo、client、server 全部同主机共享 CPU。
- 两 netns（`tsubasa-client`/`tsubasa-server`）veth 对；双向 egress netem：`delay 60ms loss 5% rate 100mbit limit 1000`（每方向 5% 独立丢包）。
- 负载：1200 B、2000 pps、warmup 2 s / settle 1 s / measure 10 s / drain 2 s；1100 B secondary 同参数仅 1 轮；C# CLI 默认参数（caps 0x0）；合法 stock Go CLI（上游提交 `808c8d6b231d4e1fc29f75843717d72ce63227ff`，未 patch，协商 CapPQ）。Goodput = 唯一有效 echo 负载（1200×8 bit）/测量时长（decimal Mbit/s）。
- 所有时间 2026-12-24 UTC（本机 Paris，UTC+1）。

## 2. 诊断矩阵：每一步排除了什么

短 run 均为 n=1、warmup1.5 / settle0.5 / measure5 / drain1.5 s，只用于隔离变量，不替代正式复测。

| run (UTC) | C# 候选配置 | loss | goodput Mbit/s | p50 ms | 总 CPU s | CPU s/GB | qdisc drops | RcvbufErrors c/s | SndbufErrors c/s | 说明 |
|---|---|---|---|---|---|---|---|---|---|---|
| 172758 | 基线代码 + 计数日志（默认 buffer、DropOldest、tiering on） | .8281 | 3.298 | 303.7 | 10.12 | 4905.95 | 882 | 4328 / 7148 | — | client log `channel_dropped_oldest=221`（10000 offered 的 2.2%，早期到顶）；丢包主角是内核 UDP 缓冲溢出；无 per-TID 快照 |
| 173436 | 4 MiB buffer，其余基线（DropOldest、tiering on） | .7440 | 4.898 | 2519.8 | 9.03 | 2939.45 | 1085 | 0 / 0 | — | channel_dropped_oldest=5827（换大 buffer 只是把内核丢包搬到应用队列+延迟）；`.NET Tiered JIT` client 1.379 s + server 1.949 s = 3.33 s（36.9% CPU） |
| 173940 | +Wait 队列（4 MiB，tiering on） | .7461 | 4.875 | 4697.4 | 13.20 | 4332.4 | 3246 | 138 / 7871 | — | per-socket：丢包在 wire socket（server:17300 7871、client 临时口→17300 138）；app/upstream socket drops=0；Tiered JIT 2.519+2.877=5.40 s（40.9% CPU）；client log 记录 `socket buffers requested=4194304 receive=8388608 send=8388608` |
| 174215 | +`DOTNET_TieredCompilation=0`（仅 C# client/server 环境变量），4 MiB，Wait | .1806 | 15.473 | 286.6 | 7.40 | 752.58 | 1893 | 0 / 0 | 0 / 0 | Tiered JIT 线程 CPU 增量 0；loss≈理论；backpressure_waits=537（首行起保持）；**仅 5 s 短期样本，10 s 未重现** |
| 174603 | 产品 TieredCompilation=false + Wait，**OS 默认 buffer**（正式 3 轮） | .69835/.7032/.69915 | 5.792/5.664/5.777 | 203/204/203 | 4.63/4.85/4.86 | 640/681/673 | 2646/2609/2554 | c 3162–3456 / s 18667–18893 | 0 / 0 | 反证：只关 tiering、buffer 回默认仍 ~70%；server wire socket 溢出；CPU 低是因为吞吐被丢包钉死 |
| 175050 | TieredCompilation=false（产品 runtimeconfig）+ Wait + **4 MiB**（正式 3 轮） | .3682/.53935/.2079 | 12.131/8.843/15.082 | 1819/3812/602 | 13.54/11.22/17.14 | 892.95/1014.87/901.61 | 7962/5594/5071 | c 810/4048/0 / s 1888/2838/0 | c 2267/1488/0 / s 2192/1112/1122 | 两候选合用仍不稳定；详细见 §3 |

- 短 run 的 stock Go 对照：172758 loss .1822 / goodput 15.520 / CPU s/GB 389.26；173436 .1842 / 15.526 / 222.69；173940 .1889 / 15.572 / 226.03；174215 .1868 / 15.591 / 285.91；RcvbufErrors 全 0/0，qdisc drops 1865–1932。
- 174603（默认 buffer，tiering off）1100 B secondary：C# loss .53335 / goodput 8.214 / CPU s/GB 480.21 / RcvbufErrors 2509+6672；Go .0967 / 15.899 / 212.86。→ 默认 buffer 在 1100 B 同样不足；不是 1200 B 特有。
- 175050（4 MiB，tiering off）各 C# 轮 per-thread（snapshots begin/end，合计 CPU 与 schedstat）：r01 client 7.12 s / wait Σ 25.55 s，server 6.42 s / wait Σ 22.72 s；r03 client 5.03 s / 26.60 s，server 6.19 s / 23.70 s；r05 client 7.97 s / 15.96 s，server 9.17 s / 15.77 s。无 Tiered JIT 线程；CPU 最高的都是 `.NET TP Worker`（r05：client 2.79/1.95/1.49/1.10 s，server 2.54/1.98/1.42/1.32/0.88 s）与 `.NET Sockets`（0.58/0.94 s）。r01–r05 begin→end 窗口 13.04/13.50/12.32 s，两进程合计 CPU 13.54/11.22/17.14 s（平均仅 1.04/0.83/1.39 核，但 schedstat wait 巨大 → 就绪线程抢不到 vCPU；同期还有 Go load/echo 与 qdisc 软中断）。
- 175050 client 诊断行（1 s PeriodicTimer，日志有延迟/丢行，仅作趋势）：r01 末行 `enqueued=24000 channel_backpressure_waits=499 send_loop_processed=24000 wire_rx=30694 app_delivered=14594`；r03 末行 `enqueued=19952 ... backpressure_waits=334 ... send_loop_processed=19952 wire_rx=27973 app_delivered=13272`；r05 末行 `enqueued=24000 ... backpressure_waits=564 ... send_loop_processed=24000 wire_rx=38319 app_delivered=18232`。→ 应用入口已接收全部 24000（warmup 4000+measure 20000），等待并未长期堵在 512 通道（waits 仅 499–564 次），但 receive→app_delivered 在 10 s 窗口内从落后 2–4 s 扩大到 5–9 s；积压最终以接收/发送 socket 错（上表 Rcvbuf/SndbufErrors）和数秒 RTT 体现。
- 每轮 p95/p99 亦恶化：r01 p95 3897 ms / p99 4107 ms；r03 p95 5895 / p99 6211；r05 p95 897 / p99 1006。唯一 C# 轮 r05 loss 20.79% 时也无 RcvbufErrors（SNMP 0/0），仅 server SndbufErrors 1122，p50 已 602 ms —— 即使不溢出 kernel 接收队列也已在 CPU/延迟边界。

## 3. 175050 正式复测原始值（候选默认：TieredCompilation=false + 4 MiB + Wait）

工作目录 `artifacts/m2-netem/runs/20261224-175050`，controller 2026-12-24T16:50:56Z build，16:55:29Z cleanup verified。`config.csharp_runtime_env=""`（无 env 覆盖）；bundle `bin/cli/TsubasaSharp.Cli.runtimeconfig.json` 含 `"System.Runtime.TieredCompilation": false`；client.log 有 `socket buffers requested=4194304 receive=8388608 send=8388608`。

| round | loss | unique/sent | goodput Mbit/s | p50 / p95 ms | client+server CPU s | CPU s/GB | qdisc drops (c/s) | RcvbufErrors c/s | SndbufErrors c/s | RSS c/s MiB | threads c/s |
|---|---|---|---|---|---|---|---|---|---|---|---|
| r01-csharp | .3682 | 12636/20000 | 12.131 | 1819.0 / 3897.2 | 7.12+6.42=13.54 | 892.95 | 7962 (4247/3715) | 810 / 1888 | 2267 / 2192 | 120.3 / 111.2 | 13 / 11 |
| r02-go | .18495 | 16301/20000 | 15.555 | 202.0 / 319.6 | 2.50+2.47=4.97 | 254.07 | 3787 | 0 / 0 | 0 / 0 | 11.2 / 9.7 | 10 / 9 |
| r03-csharp | .53935 | 9213/20000 | 8.843 | 3812.2 / 5895.4 | 5.03+6.19=11.22 | 1014.87 | 5594 (3122/2472) | 4048 / 2838 | 1488 / 1112 | 109.8 / 112.0 | 14 / 12 |
| r04-go | .1872 | 16256/20000 | 15.531 | 203.9 / 302.4 | 2.38+2.94=5.32 | 272.72 | 3844 | 0 / 0 | 0 / 0 | 11.6 / 9.8 | 9 / 9 |
| r05-csharp | .2079 | 15842/20000 | 15.082 | 601.6 / 896.9 | 7.97+9.17=17.14 | 901.61 | 5071 (2107/2964) | 0 / 0 | 0 / 1122 | 129.5 / 130.2 | 13 / 13 |
| r06-go | .18595 | 16281/20000 | 15.542 | 212.3 / 707.3 | 2.73+3.86=6.59 | 337.31 | 3809 | 0 / 0 | 0 / 0 | 11.5 / 10.1 | 9 / 10 |

- 聚合（summary.json aggregates.medians）：C# n=3 loss 0.3682，goodput 12.1315，CPU s/GB 901.61，qdisc drops 5594，p50 1819.02；Go n=3 loss 0.18595，goodput 15.5423，CPU s/GB 272.72，qdisc drops 3809。
- 1100 B secondary（s01 C# / s02 Go）：loss .09805 / .0966；goodput 15.873 / 15.9005；unique 18039 / 18068；p50 203.2 / 185.1 ms；p95 918.1 / 204.0 ms；CPU 4.19+2.18=6.37 / 1.83+1.82=3.65 s；CPU s/GB 321.02 / 183.65；qdisc drops 2119 / 1933；RcvbufErrors 0/0 与 0/0；SndbufErrors 0/0 与 0/0；RSS 123.8+63.2 / 10.2+9.8 MiB。
- end snapshot `/proc/net/udp` per-socket drops：r01 client wire 810；server wire 66 + upstream→echo 1822（合计 = server RcvbufErrors 1888）。r03 client app:17301 4048（= client RcvbufErrors），server wire 2368 + upstream 470（= 2838）。r05 server wire socket drop 列 1470，但同快照 SNMP RcvbufErrors=0/0（两种口径不一致，未再归因；该轮 server SndbufErrors=1122 由 SNMP 记录）。**注意**：`SndbufErrors` 是本次诊断新增的 SNMP 字段，此前历史 run 未采集，无法与基线直接对比。
- 为什么 175050 比 174603 更差却不是“回归”：174603 平均每轮 CPU 仅 4.7 s（吞吐被丢包限制在 5.7 Mbit/s），175050 CPU 11.2–17.1 s 干更多活、但仍追不上 2000 pps × 4 帧；两种状态是同一 CPU 饱和问题的低吞吐/高延迟两面。

## 4. 保留的修复：DropOldest → Wait backpressure（不降低丢包，但是真实缺陷）

- 旧：`TunnelPeer` 用 `Channel.CreateBounded<byte[]>(512, FullMode=DropOldest)`，`Enqueue` 只返回 `TryWrite`；满时返回 true 同时丢弃最老应用数据报，`ClientRuntime` 连 `dropped datagram` 错误都不会打。172758 实测 `channel_dropped_oldest=221/10000`（2.2%），旧代码在高 buffer 配置下 173436 涨到 5827/13000 —— 在 Sndbuf/RcvbufErrors 之外确有应用层静默丢包。
- 新：`TunnelOutboundQueue` 512 容量、`FullMode=Wait`；`WriteAsync` 快路径 `TryWrite`，满时 `Interlocked.Increment(BackpressureWaits)` 后 `await Writer.WriteAsync(datagram, ct)`；`ClientRuntime.RunAsync` `await peer.EnqueueAsync(datagram, ct)`，取消时干净退出；`finally _outbound.Complete()`；`SendLoopAsync` 仍 `ReadAllAsync`。不丢旧项、保序；`BackpressureWaits` 只做诊断计数（产品默认不再打印每秒日志）。取消时仅取消等待者，不丢已入队数据报。
- **效果**：173940/175050 证明改掉后应用入口不再有 channel drop（`enqueued` 全部 24000 成功写入），但丢包由内核接收/发送 socket 错误和数秒排队接管，loss 未下降。故它是正确性修复，不是性能修复。

## 5. 提交范围（已提交 `e4373f3`；下表 M/?? 是提交前的状态标记）

| 文件/目录 | 状态 | 内容 |
|---|---|---|
| `src/TsubasaSharp.Cli/ClientRuntime.cs` | M（仅队列修复） | `TunnelOutboundQueue` + `EnqueueAsync` 调用 + `Complete()`；无日志/计数输出残留 |
| `tests/TsubasaSharp.Protocol.Tests/CliOutboundQueueTests.cs` | ?? 新增 | 3 个 [Fact]：满队列等待且 FIFO 保序不丢旧项；等待中取消不丢已排队项；Complete 后返回 false |
| `scripts/bench/m2-netem/netem_bench.py` | M（harness） | snapshot 增加 `/proc/<pid>/net/snmp`(Udp,Ip)/netstat(IpExt) 与 per-socket `/proc/net/udp{,6}`（rx/tx queue、drops）；`read_proc_group` 增 per-TID CPU/schedstat；flat/AGG metrics 增 `udp_rcvbuf_errors_*`/`udp_sndbuf_errors_*`/`udp_in_*`/`ip_in_discards_*`；新增 `--csharp-env`（仅 C# client/server 子进程的 `DOTNET_*` 诊断覆盖，默认空，summary 记录） |
| `scripts/bench/m2-netem/run-e2.ps1` | M（harness） | `-CsharpRuntimeEnv`（默认空）→ `--csharp-env`；build-info 记 `csharp_runtime_env` |
| `docs/dev/benchmarks/m2-netem-baseline/diag-20261224/README.md` | ?? 新增 | 本文 |
| `docs/dev/benchmarks/m2-netem-baseline/diag-20261224/{summary,build-info,environment}.json` | ?? 新增 | 174603（tiering off + 默认 buffer 反证）摘要副本 |
| `docs/dev/benchmarks/m2-netem-baseline/diag-20261224-final/{summary,build-info,environment}.json` | ?? 新增 | 175050（tiering off + 4 MiB + Wait 正式 3 轮）摘要副本 |
| `docs/dev/evidence/m2-netem-diag-20261224-short/**` | ?? 新增 | 172758/173436/173940/174215 原始 results（summary-<stamp>.json + 各 run 快照/日志/清理） |
| `docs/dev/evidence/m2-netem-diag-20261224/**` | ?? 新增 | 174603 全量原始证据（controller、rounds、snapshots、cleanup） |
| `docs/dev/evidence/m2-netem-diag-20261224-final/**` | ?? 新增 | 175050 全量原始证据（controller、rounds、snapshots、cleanup） |

**已回退、不在 diff 中**：`src/TsubasaSharp.Cli/UdpSupport.cs`、`src/TsubasaSharp.Cli/TsubasaSharp.Cli.csproj`（`git diff --stat` 不含二者；对 runtimeconfig grep `TieredCompilation` 无匹配、对 `UdpSupport.cs` grep `SocketBufferBytes|socket buffers` 无匹配）。历史证据里的 build-info 记录了生成当时的 dirty 文件（含这两项），它们对应 §0–§3 的被否决候选；现产品默认已还原。

### 测试 / 构建（回退之后重新跑，最终源码）

- `/c/Users/Aloento/.dotnet/dotnet.exe build src/TsubasaSharp.Cli/TsubasaSharp.Cli.csproj -c Release -v minimal` → **0 warnings / 0 errors**；`src/TsubasaSharp.Cli/bin/Release/net11.0/TsubasaSharp.Cli.runtimeconfig.json` 无 `TieredCompilation` 覆盖。
- `/c/Users/Aloento/.dotnet/dotnet.exe test tests/TsubasaSharp.Protocol.Tests -c Release -v minimal`（重编译，非 --no-build）→ **124 通过 / 0 失败 / 0 跳过**，1 s。含新增 3 个 `CliOutboundQueueTests`。

## 6. 限制

- **不宣称 G0/G1/G4/G5 pass**；这是 M2 普通 v2 UDP echo 路径（caps0 C# vs stock Go，未做 caps0 patch 的 Go secondary，未测流/重传/HARQ/FEC/obfs/pacing）。
- 回退后的最终默认 CLI 未在 E2 重跑（lead 指示停止远端实验）；最终 loss 只能引用 ≈70–73% 历史/回退前观测。没有证据表明 Wait 队列单独能降低丢包，也没有证据表明最终回退态比历史基线更差/更好。
- 候选默认 175050 的 CPU s/GB（中位 901.61）仍为 Go（272.72）的 **3.3×**；1100 B 为 321 vs 184（1.75×）。这证明即使两候选生效，也达不到 G4 的性能门槛；问题从“丢包异常”回到“C# 热路径每帧成本高”。本轮未继续做协议/分配器优化（超出诊断时间盒与范围）。
- 4 MiB 请求在 Linux getsockopt 回报 8 MiB（内核 doubling），且每 socket 最多 ~16 MiB 内核内存（rcv+snd，未计入 VmRSS）；多 peer/内存紧张场景未测。回退后无此成本。
- `TieredCompilation=false` 的冷启动/长期 PGO 代价未评估（短进程测量期内只看到 40% CPU 的编译线程开销）；已回退。
- 175050 每轮 C# 波动大（loss 20.8–53.9%）且为 n=3，中位数只描述本组样本；E2 是单主机 1 物理核×2 SMT 共享 CPU，不能外推到生产多核/隔离部署。
- 客户端 log 仍周期性出现“handshake attempt 1 ... no usable response within 250 ms; retrying with a fresh init”（服务端留下陈旧 session，无数据），与历史基线相同；本轮未改握手，不是本轮丢包证据。
- 诊断用 `--csharp-env` / `-CsharpRuntimeEnv` 默认空，保留作为 harness 工具；最终产品 CLI 不读取这些变量，也不依赖本 harness。

## 7. 复现命令

```powershell
# 短诊断示例（4MiB + 关 tiering，临时覆盖；最终产品默认无此 env，且 4MiB 已回退）
pwsh -NoProfile -File scripts/bench/m2-netem/run-e2.ps1 -Rounds 1 -Pps 2000 -PayloadBytes 1200 `
  -WarmupSeconds 1.5 -SettleSeconds 0.5 -DurationSeconds 5 -DrainSeconds 1.5 -ShortRounds 0 `
  -CsharpRuntimeEnv 'DOTNET_TieredCompilation=0'

# 正式复测（候选默认；证据目录必须不存在）
pwsh -NoProfile -File scripts/bench/m2-netem/run-e2.ps1 -Rounds 3 -Pps 2000 -PayloadBytes 1200 `
  -WarmupSeconds 2 -SettleSeconds 1 -DurationSeconds 10 -DrainSeconds 2 -ShortRounds 1 -ShortPayloadBytes 1100 `
  -EvidenceDir docs/dev/evidence/m2-netem-diag-20261224-final `
  -BenchmarkDir docs/dev/benchmarks/m2-netem-baseline/diag-20261224-final
```

## 8. 证据索引与清理

- 原始指标、config、build-info、commit/dirty 状态、每轮快照（begin/end proc、tasks、netns UDP SNMP、per-socket、qdisc）：`docs/dev/evidence/m2-netem-diag-20261224-final/`（175050）、`docs/dev/evidence/m2-netem-diag-20261224/`（174603）、`docs/dev/evidence/m2-netem-diag-20261224-short/`（172758/173436/173940/174215）。
- 摘要副本：`docs/dev/benchmarks/m2-netem-baseline/diag-20261224/summary.json`（174603）、`.../diag-20261224-final/summary.json`（175050）。短 run 摘要在 `docs/dev/evidence/m2-netem-diag-20261224-short/summary-*.json`。
- **E2 cleanup（最后一次 = 175050）**：控制器 16:55:15Z 检查 cleanup `verified=True`，16:55:20Z 再次 cleanup-only `verified=True`，16:55:29Z 最终 verify：`NETNS_BEGIN/END` 空、`LINKS_BEGIN/END` 空、`PROCS_BEGIN/END` 空、`QDISC_BEGIN/END` 空、`TMPDIR_STATE=ABSENT`、`NETNS_DIR_STATE=ABSENT`。证据：`docs/dev/evidence/m2-netem-diag-20261224-final/controller/cleanup-verify.txt` 与 `cleanup.json`。此前每次短/正式 run 也都 verified=True（见各自 cleanup 文件）。E2 开始前为空闲；原有 socat 从未触碰；E1 未使用。
- 诊断交付时未改 PLAN/README/报告/ADR/slnx；未改 M5/FakeTcp/Carrier/其它库。最终由 lead 汇总提交 `e4373f3`（含队列修复、harness 与原始证据）并推送；本文件保留上述测量时点口径。
