# M0 基准方法、口径与复现说明

本文件说明 M0 各项基准与验证测什么、怎么测、哪些结论不能从它推出，并补充 2026-12-24 **v19 当前状态（HEAD `eef41c1`、本地 Release 638 项；v19 全量 CI run `51678599292`（`eef41c1`）success）** 下原生 AEAD、基础 UDP fast path、自动包长否决、M5 可靠性加固及既有 M2–M4 切片的方法、证据与边界。正式历史 CoreCLR 3 轮热循环结果（Intel IPsec MB 路径）与原始 JSON 在 [final/summary.md](final/summary.md)，一键脚本是 [scripts/bench/run-m0-bench.ps1](../../../scripts/bench/run-m0-bench.ps1)；整体结论与闸门证据见 [M0 收尾报告](../m0-report.md)，分切片结论见 [M2](../m2-report.md)、[M3](../m3-report.md)、[M4](../m4-report.md)、[M5](../m5-report.md)。

> **2026-12-24 v19 补充（最新；v12–v14 的 596/617 项等为历史记录）**：v19 以 AWS-LC v5.19.0 取代 Intel IPsec MB（`7d87540`），五 job 运行时矩阵 `51664077736`（`e45d355`）验证四平台原生加载及 win-arm64 BCL 回退，但移动库仅编译未加载；本地全量 **638** 项（Crypto 51、Protocol 132、FakeTcp 83 等）通过、构建 0 警告/0 错误，v19 全量 CI run `51678599292`（`eef41c1`）success，最近已确认 v14 历史 CI `51646942315`（`3cb0cd3`，617 项）。v14 M5 FakeTcp 加固新增 21 项、FakeTcp 83，见 [加固证据](../evidence/m5-faketcp-hardening/README.md)。v19 基础 UDP 零分配 fast path `2fbbc03` 仅受限模式；自动包长实验 `436c626` 经评估有害/无收益并已由 `bc4b0f6` 完整回滚（[优化记录 0005](../optimize/0005-rejected-auto-sizing.md)），不能当作 M2 改善。v13 公网报告（[历史报告](public-links-v13/README.md)）的路径不受控、双方 caps 不同，G2 未通过；v19 正式三轮公网报告已归档（[public-links-v19-zh.md](public-links-v19-zh.md)）：goodput 3/6 中位不低于上游，E1–E2、CN–HK、CN–E1 仍低，G1/G4 未通过。**G0/G1/G2/G3/G4/G5/G6/G7/G8/G11 均未通过，门槛不降低；§4–§5 的 Intel 路径性能/分配/长稳只作历史。**

## 1. 测的是什么

**工作负载**：一代 = 16 个独立源包，每包 1200 字节明文，使用同一 AES-256-GCM key、12 字节 nonce、16 字节 AAD；Seal 后每包为 1200 字节密文 + 16 字节 tag（共 1216 字节），写入 FEC 源符号 `[BE16 sealedLen=1216][1216 字节 sealed frame]`（1218 字节，按 1280 字节对齐并零填充）；随后以该代源符号计算 4 个 FEC 修复符号（GF(256) 0x11D，xorshift baseline 系数）。逻辑吞吐按 `16 × 1200 = 19,200 字节/代` 计；sealed 口径按 `16 × 1216` 计。FEC 修复符号不加入吞吐分子，避免改变冗余口径。

**调用**：C# 的 `--mode hotloop` 每代调用 `Aes256GcmKey.SealBatch(16 items)` → 16 次 `FecStripeEncoder.AddPrefixedSource`（零拷贝）→ `Seal(4)`；Go oracle 的相同代循环每包 `gcm.Seal`（自带上游 VAES512/VPCLMULQDQ 实现，写入预分配 slot 的 `[:0]`）→ `enc.AddSource(sealed)` → `enc.Seal(4)`。两边的 key 生成、明文/输出缓冲都在计时循环外准备；C# 热循环自身不分配托管对象，Go 使用上游原始 `AddSource/Seal` 实现（其每代元数据等内部开销照常计入 Go 自身，不为对照而改写或“优化掉”它）。因此该基准不是托管分配公平性对照；分配结论只来自 C# 的 `alloc` 模式。

**不是**：不是 UDP/TUN 端到端 goodput，不是链路丢包/延迟/CPU 秒/GB/G1–G14 验收，也不覆盖握手、replay、obfs、streams 或批量 I/O。M0 只验证“核心 AEAD+FEC 合成热循环”的相对吞吐（G0 的最低线）。

## 2. 公平性与运行流程

- 同一台机器、同一逻辑 CPU、同一时间段、同一参数；C# 与 Go 是两个独立进程，通过 PowerShell `Start-Process -PassThru` 后立即设 `ProcessorAffinity` 绑定到 `-Cpu` 指定核（本机 CPU 3，掩码 0x8，核 0 基）。运行前记录 CPU/OS/运行时/仓库 commit。注意单机 JSON 的 `commit` 字段是本仓库传入的 commit（`4dd9191`），不是上游源码 commit；Go oracle 源对应只读上游快照 `808c8d6b231d4e1fc29f75843717d72ce63227ff`（由 oracle 构建流程记录）。
- 正式运行默认 `-Runs 3`；每轮 C# 与 Go 各跑一次，顺序逐轮交替（C#→Go、Go→C#、C#→Go），降低顺序偏差。每个进程先预热（默认 1500 ms），再采 5 个样本，每样本测 3000 ms；每 16 代读一次 `Stopwatch`，样本结束后算中位数；进程输出原始 JSON。汇总取每轮每边的中位数，再对 3 轮取中位数，C#/Go 比值基于这些中位数。
- C# 为 `dotnet build ... -c Release` 的 CoreCLR x64 运行（`DOTNET_CLI_TELEMETRY_OPTOUT=1` 等），benchmark 自己记录 `runtimeKind=coreclr`、framework、OS、RID、SIMD 特性、AEAD 后端与 FEC 路径；Go oracle 记录其 Go 版本、传入的本仓库 commit（其 JSON 没有上游源码 commit 字段；上游快照 `808c8d6b...` 由构建记录确认）、VAES 宽度与 FEC kernel。正式 3 轮结果是 CoreCLR + Intel IPsec MB 的历史数据；v19 现用 AWS-LC，未重跑该 hotloop。NativeAOT benchmark app 另有历史 GitHub Actions 单次同作业对照（§4，亦为 Intel IPsec MB），不是固定 CPU 3 轮正式数据。最新 CLI NativeAOT 冒烟（`51671182857` @`b0995b3`）已在 Windows/Linux CI 覆盖基线/FEC 与本地 TSMS/1 `relay`/`socks5`（含 obfs TLS）（§7.1）；仍只是短时无损 loopback，产品服务/TUN 集成或性能的 AOT 尚未验证。
- CPU 3 的选择来自探索性预跑：CPU 0 的短冒烟 C# 1.914 vs Go 2.592 GB/s（明显受频率/噪声或核差异影响），CPU 3 的预跑拿到 115.06%。这是**事后选定固定核**，不是每个结果挑最好一次；正式数据仍有一次完整三轮独立运行、逐轮交替、不删样本。固定核的偏差与噪声限制在原始 5 样本/轮中可见；不要把该结果外推到其他 CPU 或整机吞吐。
- 校验：每轮各边的 digest 必须一致（同一配置下 M0 为 `4c5946ad20ec737b`，对 16 个 sealed frame 与 4 个修复符号做 FNV-1a 64；digest 计算从 generation 0 的独立新 workload 发出一次，热循环本身仍使用递增 generation）。脚本比较 digest；不一致即失败。
- 已知偏差/不保证：Go 路径包含每次 Seal 的上游实现开销（其设计如此），当时 C# 路径用 Windows x64 原生 Intel IPsec MB burst（VAES/VPCLMULQDQ）；两者不是逐行同构代码，只代表各自“释放构建 + 当时优化”的合成结果。v19 已用 AWS-LC 替换 Intel IPsec MB，尚未重跑此对照；旧库是 3.1.0-dev 固定二进制，Go 工具链为 go1.27.3。CPU 频率缩放/共享宿主机噪声未通过性能计数器锁定；因此报告原始样本分布并用中位数比值，结论限于本机本次。

## 3. 其他模式与数据口径

| 模式 | 用途 |
| --- | --- |
| `hotloop` | 正式 C#/Go 对比；输出单核逻辑 GB/s、ns/代、每样本值、digest |
| `components` | 仅 C# 拆出 `aead-only`、`fec-only`（预生成 sealed 帧直接 `AddSource` 到 FEC，不经 AEAD，仍复制到内部 slab）、`combined`，用于定位瓶颈；不是公平对比的正式口径 |
| `alloc` | 预热 2000 代后，用 `GC.GetAllocatedBytesForCurrentThread` 测 5 次 × `--allocation-iterations`（默认 2000，程序下限钳制为 100）的稳态分配；任何一次非 0 则退出码 3。仅同线程托管分配，不代表原生库 malloc/OS 内存 |
| `soak` | 预热 2000 代后固定时长循环（`Program.cs` 的默认值是 3 s；M0 报告与复现命令显式传 `--soak-seconds 600`）、每 `--soak-interval-seconds` 记录 WorkingSet/PrivateMemory/GC 代数等；检查内存有界而非泄漏证明。已提交的 native AEAD+GFNI 10 分钟运行见 `final/soak.json` 与 `final/soak-native.json`（固定 CPU 3、121 个约 5 s 快照），其口径与更早 BCL+GFNI 基线的区别见 [M0 收尾报告](../m0-report.md)。 |

## 4. NativeAOT vs CoreCLR（历史 Intel IPsec MB 的 GitHub Actions 单次对照）

- **历史口径**：以下 run `51473110256` 使用 Intel IPsec MB；v19 已切 AWS-LC（见 §7.15），没有其 AOT 性能对照结果，脚本虽已改为检查 `libtsubasa_awslc.dll`，不得将旧数字当作 AWS-LC 表现。工作流 [.github/workflows/m0-nativeaot.yml](../../../.github/workflows/m0-nativeaot.yml)、脚本 [scripts/bench/run-m0-nativeaot.ps1](../../../scripts/bench/run-m0-nativeaot.ps1)。run `51473110256`（commit `21a766b`，success）在 `windows-latest` 上发布同一 `TsubasaSharp.Benchmarks` 代码的 CoreCLR 与 NativeAOT（win-x64、Release、`-p:IlcInstructionSet=native`），用相同 hotloop 参数（`sources=16 repairs=4 payload=1200 warmupMs=1500 measureMs=3000 samples=5`）各跑一次并比较 digest。
- 结果：AOT **5.441 GB/s** vs CoreCLR **5.602 GB/s**，AOT/CoreCLR = **0.9711×**；两者均 `gfni512` + Intel IPsec MB，digest 均为 `4c5946ad20ec737b`。证据：`summary.txt`、[run.json](nativeaot-ci/run.json)、`nativeaot-ci/raw/`。
- **ISL 警告**：基线 NativeAOT 镜像把托管 `Avx2.IsSupported`/`Gfni.V512.IsSupported` 折为 false，首次 AOT run（commit `c3a2948`）静默走 `scalar-table` FEC，只有 **0.376 GB/s**（CoreCLR 5.536 GB/s；`baseline-attempt-c3a2948.txt`）。加 `-p:IlcInstructionSet=native` 后两者才处于同一条 SIMD 路径。`native` 绑定构建机 CPU 特性，产物不是可移植的基线二进制；向不同 CPU 分发需按目标构建或选保守指令集。脚本在 CoreCLR 报告 `gfni512` 而 AOT FEC 不是时直接失败（[优化记录 0004](../optimize/0004-nativeaot-instruction-set.md)）。
- **口径限制**：这是 GitHub 托管 Windows runner 上的单次同作业前后对照（Intel IPsec MB 历史路径），不是固定 CPU 3 轮的正式基准；只覆盖 benchmark app。CLI NativeAOT 的短时冒烟另见 §7.1（默认指令集、无损 loopback，不覆盖 benchmark 的固定 CPU 3 轮对照，也不是产品 server/TUN 集成或性能结论）；不能外推到其他 CPU、AWS-LC 或其他运行形态。

## 5. UDP 批量 I/O（Linux loopback；否定/部分结果）

- **方法**：E1（`<ssh-target>`；Ubuntu 24.04.5、kernel 7.0.0-1013-oracle、AMD EPYC 7551 2 个逻辑 CPU——同一物理核的 SMT 兄弟；.NET 11.0.1 自包含 linux-x64）上的 `TsubasaSharp.UdpIoBench`。C# P/Invoke libc：`sendto`+`recvfrom`（逐包）对 `sendmmsg`+`recvmmsg`（batch 32/64）。127.0.0.1 IPv4 UDP，载荷 64/1200 B，batch 32/64。roundtrip 为单线程 CPU 0 串行 send→recv，stream 为 sender CPU 0 / receiver CPU 1 重叠，in-flight 上限 320 以抑制接收队列丢包。每个工作负载预热约 300 ms 后采样 5 个交错样本（约 400 ms），交替样本轮次反转顺序；所有工作负载自检通过，30 个计时样本收发数量与字节一致，零丢弃。
- **结果**：syscall/消息从 **2.0** 降到 **0.0625**（batch 32）/ **0.03125**（batch 64）。但 pps 没有清晰、可重复的提升：roundtrip 64 B batch 32 **1.04×**、batch 64 **1.03×**，1200 B batch 32 **1.06×**、batch 64 **0.89×**；stream 64 B batch 32 **0.98×**、batch 64 **0.91×**，1200 B batch 32 **1.12×**、batch 64 **1.20×**。
- **结论**：syscall 降幅已实测证明；G0 的“批量 I/O 的每秒包数明显高于逐包 syscall 版本”作为一般结论**未满足**，这是 G0 未全过的直接原因。结果只属于该 PoC、E1 loopback 与本次主机负载；loopback 内核路径受限/串行化，两种拓扑也不同，不是 NIC 结论，不能证明 batching 在其他内核/硬件上无效。下一步应做更多 kernel/NIC、Ring、Windows RIO 实验，不降低阈值。
- 证据与全表：[udp-io/summary.md](udp-io/summary.md)、[roundtrip/summary.md](udp-io/roundtrip/summary.md)、[stream/summary.md](udp-io/stream/summary.md)、[udp-io-m0.md](../evidence/udp-io-m0.md)。复现脚本 [run-m0-udp-io.ps1](../../../scripts/bench/run-m0-udp-io.ps1)。
- **v10 批量 pps 诊断**（commit `51c049d`）：在 E1 同机补充两轮 5×600 ms roundtrip 与两轮 stream（block 流控 + `MSG_WAITFORONE`）、阶段计时和 getpid 探针。roundtrip 10 配对合并中位 **0.961×–1.038×**，批量无增益；stream 64 B b32/b64/b128 **1.121×/1.134×/1.124×**，1200 B b16/b32/b64/b128 **1.114×/1.082×/1.096×/1.017×**（配对范围 0.92–1.42×），绝对 pps 22,927–27,756，仍只有同机 roundtrip 逐包的约 46–51%；`MSG_WAITFORONE` 使 stream syscalls/msg 仅约 0.58–0.80，而非 1/B。roundtrip CPU/阶段与 getpid 探针（233.5–736.8 ns/call，roundtrip CPU 16.6–20.2 µs/msg）指向回环每包内核路径占主导；stream 的约 +8–13% 主要对应主动上下文切换减少（如 64 B 逐包 13,641/11,861→批量约 5,968–7,013），不足以称“明显更高”；E1 两个逻辑 CPU 实为同一物理核 SMT 兄弟，两轮拓扑不同。**G0 门槛仍不满足**，下一步需独立物理核或真实 NIC/GSO/Ring、Windows RIO 实验，不降低阈值。证据：[诊断 summary](udp-io/2026-12-24-batch-pps-diagnosis/summary.md)、[诊断证据笔记](../evidence/udp-io-batch-pps-diagnosis.md)；旧 canonical [udp-io/summary.md](udp-io/summary.md) 保留未改。

## 6. 真实 TUN 链路（E2 Linux x64）

- E2（`<ssh-target>`；Ubuntu 26.04.1、kernel 7.0.0-1015-oracle x86_64、.NET 11.0.1 裁剪自包含 linux-x64）上，真实 `/dev/net/tun`（`tsubasa-m0tun`，`IFF_TUN|IFF_NO_PI`，MTU 1500）→ 原始 IPv4/TCP 包 → `VpnHood.Net.TcpStack 9.1.908` → `ITcpListener.AcceptAllAsync` → `ITcpClient.Stream` 回显 → TUN 写回内核。客户端是 Python 真实内核 socket（本地 `/30` 路由），不是伪造包。
- 载荷 8192/65536/131072/524288 B 共 **4/4 PASS**；TUN 读/写包分别为 23/18、86/78、149/146、547/607；`accepted=4`、`completed=4`、`streamBytesRead=streamBytesEchoed=729,088`；`inBadChecksums=outBadChecksums=0`，`readErrors=writeErrors=echoErrors=0`；每次客户端 SHA-256 与回显一致、exit 0、`interfaceRemoved=True`。取证后接口、`10.253.0.0/30` 路由、`/tmp/tsubasa-tun` 与相关进程均确认移除（最终清理）。
- **口径**：这是 Linux x64、单一本地 IPv4 `/30`、本地有序单连接、最大载荷 524,288 B 的功能验证，没有丢包/乱序注入；不是生产采用批准，不是性能/长稳证据。Windows/macOS/Android 真实 TUN 与 AOT 未验证；DNS/fake-IP/NAT/规则、生产 `ITcpTerminator` 适配不在本次范围。
- 证据：[tun-real/README.md](../tun-real/README.md)、[TUN 栈 ADR §4.2](../adr/tun-stack.md)、`../evidence/tun-real-*`（例：8192 B harness）。复现：[run-on-e2.ps1](../../../scripts/tun-real-example/run-on-e2.ps1)。

## 7. M1 v2 UDP L1 互通与 CI 测试

- **互操作**：[run-m1-interop.ps1](../../../scripts/interop/run-m1-interop.ps1) 构建 M1 CLI Release 与所需的上游 Go 二进制，在 Windows IPv4 loopback 运行两个场景：我方 client ↔ 上游 Go server、上游 Go client ↔ 我方 server，经 UDP echo fixture 回显。载荷 1/64/1100/1300/3000/9000 B 全部 PASS 且 `attempts=1`（commit `909ec68`；证据 [m1-protocol-core.md](../evidence/m1-protocol-core.md)、`m1-interop-run.log`）。CLI 为框架依赖的 CoreCLR，`capabilities=0`，不含 PQ/streams/FEC/carry/paths；仅本地链路。
- **端到端负向回归**：[run-m1-negative.ps1](../../../scripts/interop/run-m1-negative.ps1) 通过本地 loopback 故障代理（仅转发/丢弃/重放原始 UDP，不解密）运行 4 个场景：两个方向握手丢首个 init 与首个 response 后用新 init 重试恢复、消费过的加密 DATA 向客户端/服务端原样回放被静默拒绝且会话仍可用、两个方向错误口令未建立会话。退出码 0，`M1_NEGATIVE_RESULT PASS scenarios=4 checks=41`，`M1_NEGATIVE_CLEANUP_OK`（[证据](../evidence/m1-negative-evidence.md)，日志）。只验证握手丢包与已消费 DATA 回放，不验证 DATA 可靠性/重排/拥塞/长稳；依赖上游二进制，不在 CI 单元测试中运行。
- **CI 测试命令**（[ci.yml](../../../.github/workflows/ci.yml)，`windows-latest` 与 `ubuntu-latest`）：`dotnet restore TsubasaSharp.slnx` → `dotnet build TsubasaSharp.slnx -c Release --no-restore --nologo` → `dotnet test TsubasaSharp.slnx -c Release --no-build --no-restore --nologo --logger "console;verbosity=normal"`。**v19 当前本地 Release 全量 638 passed / 0 failed / 0 skipped**（**51 Crypto + 132 Protocol + 44 Socks5 + 26 Streams + 24 Obfs + 94 Config + 117 Look + 22 UpstreamStreams + 45 Carrier + 83 FakeTcp**），0 警告/0 错误；**v19 全量 CI run `51678599292`（`eef41c1`）success**。最近已确认全量 CI run **[`51646942315`](https://github.com/Aloento/Tsubasa-Sharp/actions/runs/51646942315)**（`3cb0cd3`，617 项）Windows+Ubuntu success（[记录](../evidence/v13-ci-root-3cb0cd3.json)）。历史 v12 run `51631027395`（`88cfd13`，596 项）、v10 `51616294806`（`c47c1b5`，486 项）、`51599216589`（`c0b02dd`，197 项）和 `51485260867`（`456f2fc`，93 项）均为当时快照。历史 Ubuntu SOCKS5 abortive Dispose 测试的 `ECONNRESET`/EOF 预期差异由 `c0b02dd` 仅修测试；Config 的 Windows CRLF/LF 差异由 `5e9398a` 仅做测试行尾规范化，样本解析未改。

### 7.1 M2 外层 FEC、HARQ 与 CLI NativeAOT 冒烟（可行性/正确性，不是 G1/G4/G5）

- **无丢包 FEC 互通**（[run-m2-fec-interop.ps1](../../../scripts/interop/run-m2-fec-interop.ps1)）：普通 v2 UDP、`capabilities=0`；我方 CLI `--fec-gen 4 --fec-repairs 1`，上游 `-fec -fec-gen 16 -fec-min 1 -harq=false -window none`。两个方向（我方 client↔上游 server、上游 client↔我方 server）各回显 1/64/1100/1300/3000/9000 B，均 `attempts=1` PASS；最终代码 `456f2fc` 上重跑，日志 `m2-fec-interop-run.log` 与 `m2-fec-logs/`。本地回环通常不丢包，此实验只证明线格式兼容、代关闭/Flush 与收发路径；**不是**吞吐或丢包恢复。
- **单丢包恢复注入**（[run-m2-fec-loss.ps1](../../../scripts/interop/run-m2-fec-loss.ps1)）：本地故障代理只按 UDP 方向/精确线长丢弃或转发，不解密；在握手响应转发给 initiator 之前 arm，仅精确丢弃一个握手后的源数据报，其余（含修复帧）转发。四个独立路径各运行一次：我方 client→上游 server（丢 1192 B，转发 1200 B 修复）、上游 server→我方 client（丢 1444 B，转发 1452 B）、上游 client→我方 server（丢 1444 B，转发 1452 B）、我方 server→上游 client（丢 616 B，转发 1200 B）；每次应用层 4000 B 回显精确一次。累计 4 场景 / 23 条检查 PASS，退出时清理全部跟踪进程。证据 [m2-fec-loss-evidence.md](../evidence/m2-fec-loss-evidence.md) 与逐场景原始日志；记录于最终代码 `456f2fc` 的默认复跑（`-SkipBuild` 使用同一 Release 源码构建的 CLI）。见证方法：我方 client/server 的 `fec recovered symbols=1` 计数；上游 client 的 Prometheus 指标 `tsubasa_recovered_total 1`；上游 server 无 metrics 端点，故场景 1 以掉包后只出现一次精确回显并转发修复为证。限制：每次只丢一个源、仅回环、HARQ/重传和上游窗口探测均关闭；不覆盖多丢包、修复丢失、乱序、自适应冗余或性能，不能据此声称 G1/G4/G5。
- **CLI NativeAOT 冒烟**（[.github/workflows/m1-cli-nativeaot.yml](../../../.github/workflows/m1-cli-nativeaot.yml)、[run-m1-cli-aot-smoke.ps1](../../../scripts/interop/run-m1-cli-aot-smoke.ps1)、[m3-cli-aot-smoke.py](../../../scripts/interop/m3-cli-aot-smoke.py)）：在 `windows-latest`（win-x64）与 `ubuntu-latest`（linux-x64）执行 `dotnet publish ... -c Release -r <rid> -p:PublishAot=true -p:SelfContained=true`（默认指令集，非 benchmark 的 `IlcInstructionSet=native`）。**v19 最新成功 run [`51671182857`](https://github.com/Aloento/Tsubasa-Sharp/actions/runs/51671182857)**（commit `b0995b3`；run.json 记录 Windows/Linux x64 两 job success，以下细项与二进制来自[归档 Linux 摘要](../evidence/aot-m3m4-b0995b3/summary.md)）**：Linux 原生 CLI 执行 `--help`、1024 B loopback UDP 基线、outer-FEC gen=4/repairs=2 的 5120 B echo，以及本地 TSMS/1 `relay`+`socks5` 纯模式与 `--obfs --obfs-prefix tls` 各 4 档（1/1024/65536/131072 B）无损回环，摘要记录 2/2 stage、8/8 check、395,266 B、`allStopped=true`；ELF 3,759,272 B、SHA-256 `e9b686322937f38a36b6406d26c7678e1da25bb8323f0ab508f4136ae35ba070`。历史 run `51631027362`（`88cfd13`，[记录](../evidence/v12-ci-51631027362-aot.json)）、`51607268171`（`28ef5f1`）、`51598277640`（`5c67d47`，仅 `--help`/1024 B/FEC 5120 B）保留为当时记录；`51591601424`（`5a70c6f`）首次加入 FEC 冒烟。**边界**：短时无损 loopback，不测丢包/重排/HARQ/NACK/FEC 恢复、吞吐/分配/长稳；不覆盖上游 streams、Look/Config/Padding、M5 FakeTcp、产品服务/TUN；不是性能证据，单测仍在 CoreCLR。v19 原生库矩阵只证明库级加载/回退，不替代 CLI AOT 专项。

### 7.2 M2 HARQ/NACK 双丢包恢复（本地故障代理）

- **方法**：[scripts/interop/m2-harq-run.py](../../../scripts/interop/m2-harq-run.py)（可加 `--skip-build`；另有 `--evidence-dir` 等参数）构建 Release CLI 与本地故障代理，在 Windows IPv4 loopback 上做 6000 B echo。FEC generation=4、静态 repairs=1，双方 HARQ 开启（我方 `--harq`，上游 `-harq=true`）；上游 `window=none`、`calibrate=false`、`pmtu=false`，每次运行 20 s 超时。代理为不透明 UDP 故障注入：握手后按方向与精确线长（我方源 1192 B / repair 1200 B，上游源 1444 B / repair 1452 B）丢弃前两个完整源数据报，其余（含修复）转发。两个源丢失超出单静态修复的秩，需要新 NACK 触发的 repair。
- **结果**：**4 场景 / 27 条检查 PASS，cleanupFailures=0**。h1 我方 client→上游 server（c2s，丢 1192 B×2）：我方 sender 应答 1 entry，上游精确回显；h2 上游 server→我方 client（s2c，丢 1444 B×2）：我方 client `NACK g0/h3/t0`，`recovered symbols=2`；h3 上游 client→我方 server（c2s，丢 1444 B×2）：我方 server 同样 NACK 并 `recovered symbols=2`；h4 我方 server→上游 client（s2c，丢 1192 B×2）：我方 server 应答，上游 `recovered_total=1`、`delivered_total=1`、`app_bytes_down=6000` 并精确回显。实现参数：保留 64 代 / 4 MiB / 800 ms，请求者 50 ms settle、两份间隔 20 ms、100 ms 重试、最多 3 次、截止 400 ms；重复 NACK 去重、k+8 上限；FEC 字段 tag `0x10` 11 B 保留在 MTU 1200 内；capabilities 仍为 0，`--harq` 为 opt-in 且需 FEC。证据：[m2-harq-evidence.md](../evidence/m2-harq-evidence.md)、`m2-harq-run.log` 与 h1–h4 原始日志。
- **边界**：仅本地 loopback 四个丢包场景的正确性，不是 M2 goodput/CPU 秒每 GB/稳态分配测量；重排缓冲首片与包长发现库/模型随后加入（§7.5），但自适应冗余、数据面批量 I/O/缓冲池仍未实现，超过 FEC 修复能力或 HARQ 重试窗口/3 次上限仍没有应用层重传兜底。G1/G4/G5 均未通过，M2 未完成；结果对应提交 `00c1f0d`/`5c67d47`，上述结果为 v10 历史快照（当时代码 `c47c1b5`，CI `51616294806` success）；v12 的 596 项/CI `51631027395` @`88cfd13` 也是历史；v19 当前 638 项、v19 全量 CI run `51678599292`（`eef41c1`）success。

### 7.3 M3 首个可运行切片：SOCKS5 → TSMS/1 → v2 UDP 回环

- **方法**：[scripts/interop/run-m3-proxy.ps1](../../../scripts/interop/run-m3-proxy.ps1)（可 `-SkipBuild`；`-Obfs -ObfsPrefix tls|random|none` 可叠加 M4 obfs；另有 `-LogDirectory`/`-Output`）构建 Release CLI 后，在本机执行 Python Socks5 代理回环 harness。链路为 SOCKS5 无认证 CONNECT（RFC 1928 TCP）→ `StreamMux(Client)` 临时 TSMS/1 STREAM（Wire 帧型 `0x0F`）→ 现有 v2 UDP Session（`CapStream 0x8`）→ relay → TCP 回显目标；域名由 relay（出口侧）解析。范围为 IPv4/IPv6/域名目标、半关闭、RST、并发与错误映射；SOCKS5 仅无认证 CONNECT，无 USERPASS/BIND/UDP ASSOCIATE。
- **结果**：**12/12 PASS**。echo 1 B/1 KiB/64 KiB/1 MiB、域名 `localhost` 8 KiB、半关闭 128 KiB、8 并发各 128 KiB、拒绝端口 REP 0x01 后 2 KiB 恢复、RST 后 4 KiB 恢复、结束时两个进程存活；17 个连接、harness 统计双向各 2,325,505 B（**不是吞吐**）。证据：[m3-proxy-slice.md](../evidence/m3-proxy-slice.md)、[result.json](../benchmarks/m3-proxy/result.json)、日志目录、[TSMS/1 规范](../specs/m3-local-streams-slice-zh.md)。
- **边界**：这是自研临时 TSMS/1 切片，本身不是上游 streams 线协议，也没有 TSMS 与上游 streams 的互通；上游 streams 首片另有独立库与临时 Go harness（§7.7），是不同路径。TSMS 无 branch/stripe/mixed FEC/tail repair/reports/pacing/上游自适应窗口/BWE，无 HTTP 代理/系统代理/连接池；核心 harness 只在 Windows x64 CoreCLR loopback 验证，M3/M4 CLI AOT 冒烟见 §7.1；G3 未通过，不能据此宣称 M3、G4/G5 或性能/丢包/弱网验证完成。结果对应提交 `00c1f0d`/`5c67d47`，上述结果为 v10 历史快照（当时代码 `c47c1b5`，CI `51616294806` success）；v12 的 596 项/CI `51631027395` @`88cfd13` 也是历史；v19 当前 638 项、v19 全量 CI run `51678599292`（`eef41c1`）success。

### 7.4 M4 首个切片：上游兼容 obfs 互通与代理回环

- **方法**：obfs 是会话 AEAD 之前的兼容层：`prefix[5] | nonce[12] | AES-256-CTR(body)`；key=`SHA256("tsubasa-obfs-v1\0" || PSK)`，counter=`nonce || 0^32` BE；prefix 为 Random 或 TLS record（`17 03 03 + u16be(12+payloadLen)`）；固定 +17 B，无认证（由会话 AEAD 认证）、无 padding。CLI 通过 `--obfs`/`--obfs-prefix none|random|tls` 在 client/server/relay/socks5 四个命令启用。[run-m4-obfs-interop.ps1](../../../scripts/interop/run-m4-obfs-interop.ps1)（可 `-SkipBuild`，另有 `-UpstreamDir`/`-LogDirectory`/`-Output`）在 Windows IPv4 loopback 与上游 Go 客户端/服务端按 our/upstream × random/TLS 四个交叉 prefix 方向互通，载荷 1/64/1100/1300/3000/9000 B 逐字节回显；并做两项 plain-vs-obfs 负向测试（对端不应答回显、进程仍存活）。obfs（TLS prefix）下再跑 §7.3 的代理回环。
- **结果**：与上游互通 **34/34 PASS**；obfs（TLS prefix）下 SOCKS5/TSMS 代理 **12/12 PASS**。实现有 24 项测试（28 个固定上游 KAT + 密钥派生 + live vectors）。证据：[m4-obfs-slice-zh.md](../specs/m4-obfs-slice-zh.md)、[interop-result.json](../benchmarks/m4-obfs/interop-result.json)、[proxy-result.json](../benchmarks/m4-obfs/proxy-result.json)、interop 日志、proxy 日志。
- **边界**：本地 loopback、功能互通，不是性能/丢包验证；obfs 只是混淆层，没有 QUIC 外观/fake-TCP/padding。Look 库+LookTool 与 Config/Padding 设计切片见 §7.8、§7.9，但 Look 未接产品 CLI、Config/Padding 未接运行时；上游 streams 另有首片（§7.7），与 obfs 无关。G6/G7/G11 未通过；Issue #36 的 [首飞 ADR](../adr/quic-look-first-flight.md) 已补记 Look 首片落地，但上游核对/产品接线/真实抓包仍未完成。结果对应提交 `00c1f0d`/`5c67d47`，上述结果为 v10 历史快照（当时代码 `c47c1b5`，CI `51616294806` success）；v12 的 596 项/CI `51631027395` @`88cfd13` 也是历史；v19 当前 638 项、v19 全量 CI run `51678599292`（`eef41c1`）success。

### 7.5 M2 重排缓冲与包长发现首片（v10，`e9d6c11`）

- **重排缓冲方法与结果**：`python scripts/interop/m2-reorder-run.py`（或 `pwsh -NoProfile -File scripts/interop/run-m2-reorder.ps1 -Timeout 20`；可选 `--skip-build`）。本地不透明 UDP 代理在显式 arm 后，按到达序缓存同一方向的 3 个 160 B 应用数据报，再按 `1,2,0` 释放；小于 80 B 的 ACK/控制立即转发。双方 FEC gen=4/静态修复=1 + HARQ 开启；我方接收端 `--reorder` 默认 depth=256/hold=40 ms/late=1000 ms（基线为 off），上游相应方向设 `-reorder=true|false`、`-window none -calibrate=false -pmtu=false`。**5 场景/30 条检查 PASS，cleanupFailures=0**：r1 我方 client→我方 server、on：[0,1,2]；r2 同拓扑 off 基线：[1,2,0]（证明代理注入生效）；r3 上游 client→我方 server、我方 server on：[0,1,2]；r4 我方 client→上游 server、我方 client on：[0,1,2]；r5 同 r4 off 基线：[1,2,0]。每场景 echo 3×160 B，hold/release 字节多重集一致。证据：[m2-reorder-evidence.md](../evidence/m2-reorder-evidence.md)、互操作日志。
- **包长发现/规划模型**：`PacketSizing`、`SizeProbeCodec`（PROBEREQ/PROBE，SIZES 字段 tag `0x11` 与 10 B 编码）与 `SizeDiscoveryTracker` 为产品库/状态模型，**27 项定向测试通过**（PacketSizing 13、SizeProbeCodec 7、SizeDiscovery 7）；另有 Go KAT 对照向量/拆分规则。**尚未接入 CLI 或数据面**：没有发送 PROBEREQ/PROBE、没有解析 SIZES/驱动 MTU 调整，不是完整上游 `calib`/PMTU；仅本地无丢包 3 包功能场景，CLI AOT 未覆盖重排/发现，`Reset` 仅单测而 CLI 无重握手调用。证据：[m2-reorder-sizing-slice-zh.md](../specs/m2-reorder-sizing-slice-zh.md)、[m2-sizing-evidence.md](../evidence/m2-sizing-evidence.md)、`m2-sizing-tests.log`。
- **边界**：不是 M2 goodput/吞吐/CPU/分配测量；自适应冗余、数据面批量 I/O/缓冲池仍未实现，G1/G4/G5 未通过。

### 7.6 M2 E2 受控 netem 基线（普通 v2 UDP，仅基线）

- **方法**：E2 上两个 network namespace 经 veth 连接，双侧 egress 各加 `delay 60ms loss 5% rate 100mbit limit 1000`（jitter/correlation=0）；正式运行 `20261224-161908`，代码 HEAD `51c049d`、上游 `808c8d6`。主基线：1200 B 应用载荷、**2000 pps offered**、10 s 窗口、每后端 3 轮交替，C# 与未修改 Go CLI 普通 v2 UDP echo；副对照：1100 B 单帧（不触发 FRAG），其余相同；各轮均算入中位数/范围，未剔除离群。预检（raw/tunnel/netem smoke）通过。
- **主基线中位数（括号为 3 轮范围）**：C# 应用 echo 丢包 **73.20%**（71.47–78.79）、goodput **5.145 Mbit/s**（4.072–5.479）、RTT p50 **203.0 ms**、双端 CPU **1614.1 s/GB**（1502.5–2054.8）、qdisc drops 2279（1812–2369）、结束 RSS 130.4/131.5 MiB；Go 丢包 **18.72%**（18.30–21.45）、goodput **15.604 Mbit/s**（14.972–15.686）、RTT p50 **202.0 ms**（r04 离群 1099 ms，未剔除）、CPU **250.2 s/GB**（214.2–428.0）、qdisc drops 3851（3735–4927）、RSS 11.1/10.1 MiB。1100 B 副对照：C# 丢包 55.33%、goodput 7.863 Mbit/s、CPU 895.4 s/GB、drops 1318；Go 丢包 9.88%、goodput 15.863 Mbit/s、CPU 187.6 s/GB、drops 1977。1200 B 四片往返的随机丢包算术预期约 18.55%，1100 B 单帧约 9.75%；Go 接近预期，C# 明显额外丢失，qdisc drops 低于其应用层丢失（假设指向 Channel512 DropOldest，仅线索，未证明）。
- **配置差异与边界**：我方 C# 普通 UDP 固定 `caps=0x0`；stock Go client/server 公告 `0x19`/`0x1`，协商出 `CapPQ=0x1`（其余 fec/harq/cc/obfs/calibrate/pmtu/autotune/reorder/keepalive 均关闭）。因此不是相同协议配置的严格 A/B，未做强制 Go `caps=0` 的二次对照。8000 pps 仅探索性校准（Go 也饱和：RTT p50≈3905 ms、丢包 68.37%），不纳入正式结果。**这只是普通 v2 UDP echo 基线**：无 TUN/streams/FEC/HARQ，不证明 G1/G3/G4/G5 或 M3 性能；E2 已清理。证据：[m2-netem-baseline/README.md](m2-netem-baseline/README.md)、[summary.json](m2-netem-baseline/summary.json)、`环境/构建`、证据目录、脚本 [run-e2.ps1](../../../scripts/bench/m2-netem/run-e2.ps1)。

### 7.7 M3 上游 streams 首片（v10，`c47c1b5`；临时 Go harness）

- **方法与结果**：新增 `TsubasaSharp.UpstreamStreams`（uvarint、STREAM 外层/tunnel 帧、STREAM/MAXDATA/RESET/OPEN/PING/REPAIR/ACKFREQ/DATAGRAM/MEMBER/TALLY/WINDOWS/GONE 编解码、最小 `StreamConnection`/`StreamChannel` ARQ/流控）。**22 项测试通过**（10 Go-oracle 字节 KAT + 12 状态机）；KAT 重生成忽略 `generatedAtUtc` 后一致（18 uvarints、19 frames、9 packets、2 quirks、18 rejects）。`scripts/interop/m3-upstream-run.ps1 -PayloadBytes {4096,131072,1048576}`：既有 Protocol 握手/Session + `UpstreamStreams` ↔ 临时 Go harness `relay.NewServer(Config.Streams=true)`（loopback Dial 允许）↔ TCP echo；三次均 `equal=True`、退出 0，记录耗时 15/21/54 ms **只是单次功能计时，不是性能基准**。日志 4096、131072、1048576。
- **关键依赖（FieldReport）**：上游链路路径估计器需要隧道明文字段 tag `0x01`（37 B 值，大端 `path u8 | ctr u64 | packets u64 | bytes u64 | recvAt u64 | hold u32`）。缺它时上游收到 stream TALLY（`far.settled=33`、`unacked=0`）但 `DeliveredBytes=0`、`Cwnd=46464`、`Inflight≈45907`，约一个 CWND（~44 KiB）后停滞；128 KiB 必须在 20 s 超时。修复**只在测试 harness** 的 `LinkReports` 中按入站 datagram 统计并通过 `TunnelFrameCodec.JoinFields` 附加，**未进入 `UpstreamStreams` 产品库或 CLI**，是后续产品接线必需条件。详见 [interop 说明](../evidence/m3-upstream-interop-notes-zh.md)、[规范](../specs/m3-upstream-streams-slice-zh.md)。
- **边界**：仅 codec/最小单流功能互通，不是完整 M3：FEC/REPAIR 无生成/恢复（仅解析）、MEMBER/DATAGRAM/ACKFREQ/PING 仅解析、无 pacing/CC/自适应接收窗口/统计/半关闭读取、固定 200 ms Tick 无 RTT 退避、逐包 TALLY 只报告；未接 CLI/SOCKS5/TUN，未测上游 server 角色、丢包/乱序/时延/跨主机/长稳/AOT；G3 未通过，无 M3 性能数字。

### 7.8 M4 look 首片与 issue #36（v10，`af5e431`）

- **方法与结果**：`TsubasaSharp.Look` + 独立 `LookTool`（`scripts/interop/m4-look/LookTool/`）；**117 项单测/回环测试通过**，工具 Release 构建 0 警告/错误。`mock-e2e` 用真实 UDP 回环和合成站点字节/ServerHello：客户端首飞 2×1250 B=2500 B，服务端按 6 datagram 形状 `[40,1250,1250,1250,1250,1118]`=6158 B 构造，3× 账本预算 7500、sent 6158、remaining 1342，`ReplySent=true`、`Complete`，重建形状与原形状 Q=0；证据 [mock-byte-evidence.json](../evidence/m4-look-first-flight/mock-byte-evidence.json)、hexdump。公开站点各一次短采样（1 样本，非稳定性证明）：Cloudflare 6 datagram/6548 B、Google 7 datagram/7540 B；`replay --client-bytes 2500` 离线回放时 Cloudflare 完整 Q=0/remaining 952，Google 按 3× 预算只发前 6 个 datagram=6290 B（`AmplificationBudgetExhausted`、remaining 1210、Q=1、within3x=true，不拆包）。见 [公开探测与回放证据](../evidence/m4-look-first-flight/README.md)。探测过程暴露并修复了 server hybrid share 长度（1120 B 而非 1184 B）与非空 `legacy_session_id` 导致 Google `UNEXPECTED_COMPATIBILITY_MODE` 两处缺陷。
- **边界**：未接 CLI/relay/server/doctor；不是真实 pcap 抓包/5-tuple/多站点路由，也未实现真实服务端握手、证书验证、Finished、真实 ACK、完整 QUIC 300 ms 重试定时器或后台 6 h 调度（只有 `RefreshAsync`/`NextRefreshAt`）；ClientHello 是自生成 Chrome-like 形状而非精确指纹，无 ECH GREASE；cover 的 Handshake body 是随机占位且仅 header protection，不是合法 QUIC/TLS 帧；公开探测样本很少。**G6/G7/G11 未通过**。issue #36 的上游历史核对/ADR 见 [quic-look-first-flight.md](../adr/quic-look-first-flight.md)，本次只补记 Look 首片进展，不声称解决 issue；完整局限见 [look 首片规范](../specs/m4-look-slice-zh.md)。

### 7.9 M4 setup 配置与 padding 设计切片（v10，`7ba9109`）

- **方法与结果**：`TsubasaSharp.Config` 与只读 `TsubasaSharp.Config.Tool` 生成/校验 `tsubasa-sharp.setup` schemaVersion 1（`china` profile）；**Config.Tests 94/94**（生成器/严格 JSON/校验/工具/Padding 规划），`sample` stdout 1696 B 与 [china-default.json](../../../src/TsubasaSharp.Config/samples/china-default.json) 逐字节一致（SHA-256 `a0040098…a88c`），合法文件/stdin validate 退出 0，非法夹具退出 2 并输出 `E_TELEMETRY_FORBIDDEN`、`E_LOOK_SNI_MISMATCH`、`E_STREAMS_WINDOW_RANGE`。证据：[setup 证据笔记](../evidence/m4-setup-spec-zh.md)、`m4-setup-tests.log`、`m4-setup-tool-run.log`、[规范](../specs/m4-setup-padding-slice-zh.md)。
- **Padding 仅为独立设计核心**：`PaddingPolicy`/`PaddingSession` 做长度/预算规划，调用者必须显式给阈值/MTU/buckets/预算，无默认档、无 wire/KAT/上游兼容、不触碰载荷/AEAD；未接 CLI/运行时，未实现服务端下发/摘要/更新/吞吐回归或长短流测量，**G11 未测**。
- **边界**：Config 是 setup 格式，不是完整运行时 Profile；未接 CLI/运行时，只做静态校验，不解析 DNS、不探测 HTTP/3/look-site/证书/端口，不生成/读取真实口令或设置文件权限。94 项测试不等于默认 CLI 集成或 M4 完成。

### 7.10 Android 壳层真实 CI（v10，run 51611425589）

- **方法/结果**：工作流 [.github/workflows/m0-android.yml](../../../.github/workflows/m0-android.yml) 在 `ubuntu-latest` 用 .NET SDK 11.0.101、android workload 37.2.65、JDK 21 构建 `net11.0-android37.0` Release APK，并在 API 36（Android 16）x86_64 KVM 模拟器上 `adb install`、`am start -W`、8 s 后检查进程/前台/logcat 并截图。run **[`51611425589`](https://github.com/Aloento/Tsubasa-Sharp/actions/runs/51611425589)**（commit `160c06c`）build-apk 与 emulator-smoke 均 success：唯一 APK **28,601,668 B**（SHA-256 `2e8b30a8…1f37`；CI **调试签名**，非发布签名），同时含 arm64-v8a/x86_64 `libcoreclr.so`；COLD `TotalTime 7914 ms`/`WaitTime 7960 ms`（**单次样本，不是 CI 启动时间统计**）；8 s 后 pid 2147 存活、`topResumedActivity`、无本包 FATAL、实际渲染仪表盘截图。证据：[android-shell-160c06c/summary.md](../evidence/android-shell-160c06c/summary.md)、[run.json](../evidence/android-shell-160c06c/run.json)、[screenshot.png](../evidence/android-shell-160c06c/emulator/screenshot.png)。
- **边界**：只验证 CI 调试签名 Release APK 的模拟器冷启动/存活/前台/截图；未测实体 arm64 设备、正式签名/AAB、交互导航/主题/性能/后台恢复，也没有数据面/TUN smoke；8 s 存活不等于完整 UI 自动化或生产就绪。该 Android 缺口填补不改变 G0 仍因 UDP 批量 pps、产品服务和跨平台 TUN/AOT 等未全部通过。


### 7.11 M2 E2 消融：默认基线、候选与回滚（v12，`e4373f3`）

- **目的**：v10 普通 v2 UDP 基线中 C# 1200 B 丢包 73.20% 远高于 Go 18.72%；本轮在不改门槛的前提下检验 socket buffer、JIT tiering 与出站队列回压的影响。脚本 `scripts/bench/m2-netem/netem_bench.py` 与 `run-e2.ps1` 增补诊断字段（RcvbufErrors、qdisc drops、dropped_oldest、Tiered JIT CPU 等），`csharp-env` 默认为空，通过显式环境变量做消融。
- **过程与判定标准**：同 E2、同 netns/veth、双向 `delay 60ms loss 5% rate 100mbit limit 1000`；短跑仅用于筛选，以正式 10 s ×3 轮交替结果为准，不剔除坏轮次。结果：默认基线历史正式值仍为 C# 丢包 73.20%/goodput 5.145 Mbit/s/CPU s/GB 1614.1；仅关 tiering（`174603`）仍约 70% 丢包；4 MiB buffers+关 tiering（`175050`）三轮丢包 36.82/53.935/20.79%、中位 goodput 12.1315 Mbit/s、CPU s/GB 中位 901.61，对应 Go 18.595%/15.5423 Mbit/s/272.72 s/GB；短 5 s 的 `174215` 看似 18.06% 却被正式轮次推翻，是假阳性。完整数据与早期消融见 [专项报告](../benchmarks/m2-netem-baseline/diag-20261224/README.md)。
- **结论与边界**：1200 B 回显≈每侧 4 分片/8000 wire frames/s，受单物理核（2 SMT）CPU 饱和/调度限制；1100 B 单帧对照与 Go 接近亦支持该解释。两个候选因无可重复收益且增加延迟被**否决并从产品回滚**；产品只保留 `ClientRuntime` 有界 512 `Wait` 队列回压修复（3 项 `CliOutboundQueueTests`），它修复静默淘汰缺陷但不改善 E2 丢包。**最终回滚后的默认态未在 E2 重跑**，故只能报告“候选被否决”，不能报告“C# 丢包已降至 36.82%/18.06%”或任何 G1/G4/G5 改善。

### 7.12 M5 Carrier 自动选择决策表（`c507b8d`）

- **方法与结果**：`TsubasaSharp.Carrier` 实现纯确定性选择函数 `f(span, better, worse, took, carrying, lossy, silent, probeUp)`，语义对齐只读上游 `relay/autowire.go`。`Carrier.Tests` **45 项 Release 通过**，上游 oracle 生成器在 `benchmarks/oracle-upstream/m5-auto/`；向量 `tests/TsubasaSharp.Carrier.Tests/Vectors/autowire-upstream-vectors.json` 对照 **23 场景 / 973 操作**，重生成一致性检查通过；另有 41 条数学性质向量。证据：[规范](../specs/m5-auto-slice-zh.md)、[证据目录](../evidence/m5-auto-slice/README.md)、测试日志。
- **边界**：只验证决策表函数与 oracle 一致；**未接 CLI、网络、指标或时钟采样，未测量真实切换/回退、迟滞/恢复时延**，不证明 G8 或真实多载体路径。这里没有性能数字，也不构成 M5 完成。

### 7.13 M5 FakeTcp 首片：可移植 codec/KAT 与 E1 raw 功能验证（`88cfd13`）

- **实现与单测**：`TsubasaSharp.FakeTcp` 共 18 个 C# 源文件、无新增 NuGet，启用 AOT/trim 分析器；包含 IPv4/TCP 包 codec+校验和、SYN/SYN-ACK/ACK/PSH|ACK/RST 的最小端点状态机（窗口字/选项，无重传）、Linux x64 raw socket+cBPF、Listener/Dial/Connection、PeerTable 与 `RstDropRule`（仅删除本地 sport 的指定 RST OUTPUT 规则；nft 回退只经 fake runner 测，不代表在无 iptables 的真机验证）。**62 项 portable Release 测试通过**：PacketCodecTests 13、EndpointTests 27、KatTests 7、LinuxSupportTests 15；KAT 对照上游 `808c8d6`（34 internet/8 TCP/8 UDP 校验和、6 包往返、8 场景 69 步、2 窗口向量×3 相位），向量 SHA-256 `3440d93f…05b6`。见 [规范](../specs/m5-faketcp-slice-zh.md)、[摘要](../benchmarks/m5-faketcp/summary.md)、portable 日志。
- **E1 真实 raw self-echo（8/8）**：Linux x64 E1 上真实 `FakeTcpListener`+`FakeTcpConnection`，环回单进程单流，载荷 **1/37/137/1200/1400/1460/8192/65495 B** 全部逐字节回显；`SELF-ECHO PASS payload_count=8 listener_echoed=8 cleanup=ok`（日志）。自环通过的是最终清理前发布包（42,933,518 B，sha256 `fa0156b7…d155e6`），之后仅移除临时调试 trace/加错误暴露与 ABI 常量测试，逻辑相同；最终 62 项 portable 测试通过。运行发现并修复**产品缺陷**：`Libc.IP_HDRINCL` 原写成 2（Windows 值，Linux 上是 IP_TTL），Linux 正确值为 **3**，并加 ABI 回归测试（[E1 证据说明](../evidence/m5-faketcp-linux-raw/README.md)）。
- **E1 与上游 Go fake-TCP CLI 的 framed 互通（4/4，单向）**：临时 harness 只允许 C# client → 上游 fake-TCP server → UDP echo，E1 loopback 单流；通过 `TunnelFrameCodec.BuildData` 封装 DATA 并解析回包（旧失败尝试把原始应用字节直接 `Session.Send`，root cause 只在 harness，历史失败日志）。最终 framed 尝试：`dial state=Established`、`handshake-ok attempts=1 version=2 negotiated=0x0`；载荷 8/17/300/1150 B，inner frame 15/24/307/1157 B、session wire 43/52/335/1185 B，所有 `equal=true/frame_error=None/status=Ok`；`UPSTREAM INTEROP PASS payload_count=4`、`HARNESS_EXIT=0`，upstream `session up`；退出清理后 `/tmp/tsubasa-m5-framed` 不存在、iptables OUTPUT 回基线、无相关进程（日志、[脚本](../../../scripts/interop/m5-faketcp/run-e1-framed-interop.ps1)、清理核验）。
- **边界**：只证 Linux x64 raw loopback 的合成包/KAT、自环与上述单向上游功能互通；**无丢包/重传/乱序可靠交付、无 FIN、无真实拥塞控制、无多流/跨主机/E2/吞吐/长稳/AOT/性能数据**；重复或乱序 payload 会重交付而 ACK 只前进，接收队列 `DropWrite`，SIGKILL 可遗留规则。其它 OS 上 raw API 为 PlatformNotSupported（portable codec 仍可测）；nft 回退只经 fake runner 测试。TLS look、`synGate`、诱饵 TCP 栈与 TCP look-site 均未实现，**G2/L4/G7/G8 未通过**；不是上游 streams、G3 或 G6/G7/G11 证据。详见 [M5 报告](../m5-report.md)、[fake-TCP look ADR](../adr/faketcp-look.md)。v14 在此基础之上新增独立可靠状态机（FakeTcp 83 项），见 §7.14。

### 7.14 M5 v14 FakeTcp 可靠性加固：独立 `ReliableTcpEndpoint`（`3cb0cd3`）

- **方法与结果**：新增独立可选 `ReliableTcpEndpoint`/`ReliableTcpOptions`：有界发送/接收/交付/发件队列、逐段 RTO 指数退避、累计 ACK、有界乱序重组/去重、SYN 重试、双向 FIN 与 RST；旧 `Endpoint`/KAT/raw API 未改。新增 21 项（含 `ReliableTcpTests`、`ReliableTcpConcurrencyTests`），FakeTcp **83/83**，当时全量 Release 617 项通过；16 流并发丢包仿真全部完成（重传 427）。E1 Linux x64 真实 raw socket loopback：4 并发流×8 datagram（32 个/17,099 B），harness 在 `OnPacket` 前注入 12 个 SYN-ACK/第三握手 ACK/首数据丢失，全部逐字节恢复并 FIN 关闭、缓冲清空，客户端重传 8，RTO 100→400 ms；运行后 iptables/nft/临时目录/进程恢复。见 [加固方法](../benchmarks/m5-faketcp/hardening.md)、[证据](../evidence/m5-faketcp-hardening/README.md)、[加固规范](../specs/m5-faketcp-hardening-zh.md)。
- **边界**：独立状态机未接入生产 `FakeTcpConnection`/Listener/CLI/上游互通；仅 portable 与 harness 级丢包，未用内核 netem，无跨主机、真实拥塞控制、吞吐/CPU/分配/长稳或 NativeAOT。v19 未新增 M5 功能，AWS-LC/fast path/自动包长回滚不改变该边界；G2/L4/G7/G8 未通过。

### 7.15 v19 原生 AEAD：AWS-LC 库级运行时矩阵与移动端边界（`7d87540`、`e45d355`）

- **方法与替换**：提交 `7d87540` 用 AWS-LC v5.19.0（commit `99ba05918ab9a80159d7404f8aefc2c21fb668ed`）的 `EVP_AEAD_aes_256_gcm` 取代 Intel IPsec MB；删除旧代码、专用测试、脚本、DLL、许可证。动态加载失败、AES 硬件不支持、版本/自检失败时回退 BCL；`TSUBASA_AEAD_BACKEND=bcl|builtin` 强制 BCL，`TSUBASA_AEAD_LIBRARY_PATH` 指定库；`TSUBASA_AEAD_REQUIRE_NATIVE=1` 禁止回退，`TSUBASA_AEAD_EXPECT_BACKEND=awslc|bcl` 断言后端。来源/哈希/许可见 [原生 AEAD 矩阵 ADR](../adr/native-aead-matrix.md) 与 [native/PROVENANCE.md](../../../native/PROVENANCE.md)。
- **当前结果**：原生构建 run `51656560628`（`a3b3f39`）产出 linux-x64/linux-arm64/osx-arm64/android-arm64/android-x64 库；win-x64 由本地 MinGW 构建，CI MSVC 产物不宣称逐字节复现。运行时矩阵 run **[`51664077736`](https://github.com/Aloento/Tsubasa-Sharp/actions/runs/51664077736)**（`e45d355`，[记录](../evidence/awslc-runtime-51664077736/run.json)）五 job 全 success：linux-x64、linux-arm64、macos-arm64、windows-x64 各 **Crypto 51/51**，`REQUIRE_NATIVE=1` 且 `EXPECT=awslc`；windows-arm64 因无原生库（`LNK1112`）**51/51 按预期 `EXPECT=bcl`**。Android 两库只编译、未打包/加载；iOS 未测、无 CryptoKit/CommonCrypto 接入；win-arm64 未证明 AWS-LC 加速。当前本地 638 项、v19 全量 CI run `51678599292`（`eef41c1`）success。
- **边界**：矩阵只验证库加载/回退与 51 项 Crypto 测试，不是 CLI/服务 NativeAOT、Android APK、iOS App 或端到端验收；v19 未重跑 hotloop/alloc/soak/AOT 性能。§4–§5 的 Intel 数字仅历史，不能写成 AWS-LC 结果；G0 未通过，门槛不降低。

### 7.16 v19 基础 UDP 零分配 fast path 与自动包长否决（`2fbbc03`、`436c626`→`bc4b0f6`）

- **基础 fast path**：`CliFastPathTests` 新增 8 项（Protocol 132），验证 fast/generic 线字节一致、接收 fast path、回退队列。启用受限：client 仅 `obfs is null && !harq && reorder is null && fecRepairs == 0`，server 仅 `!harq && reorder is null`；发送直达还要求 sender ready 且出站队列空，遇 `SocketException` 回退。它不是所有模式/FEC/HARQ/streams/fake-TCP/TUN 的零分配保证，也不是 G5 的真实数据面测量。
- **自动包长实验否决**：`436c626` 由 `bc4b0f6` 完整回滚，不保留运行时自动切换；[优化记录 0005](../optimize/0005-rejected-auto-sizing.md)记录 204 次探测、17 尺寸×12 次、每轮 2500 ms、阈值 ≥11/12。CN–E1 的 1100 B 被拆为 960+222 B，goodput 0.5735 vs 上游 3.1064 Mbit/s；CN–HK 仍约 50.38% 丢包。结论无收益/有害，不降低门槛。
- **公开链路与口径**：`fc8c402` 起修正 benchmark 发送端 pacing；`eef41c1` 固定发送预算 3000、固定 6 秒分母并补发接收阻塞后到期时隙。正式三轮实测见 [v19 公网报告](public-links-v19-zh.md)：goodput 3/6 条中位不低于上游，G1/G4 未通过，不能以探索性单轮代替最终结论。M2 仍缺自适应冗余、数据面批量 I/O/缓冲池与完整包长发现；G0 的批量 pps 仍有负结果，需非 SMT 物理核、真实 NIC/GSO/Ring/Windows RIO 继续实验，G0 仍未全部通过。

## 8. 复现命令（PowerShell 7 / Windows host）

```powershell
# 全量构建与测试（v19 当前本地 Release 638 项；v19 全量 CI run `51678599292`（`eef41c1`）success，最近已确认 v14 历史 CI 51646942315 @3cb0cd3）
dotnet build TsubasaSharp.slnx -c Release
dotnet test TsubasaSharp.slnx -c Release --no-build

# 当前原生 AEAD：要求 AWS-LC（Windows x64；可用 TSUBASA_AEAD_BACKEND=bcl 测强制回退，详见原生 AEAD 矩阵 ADR）
$env:TSUBASA_AEAD_REQUIRE_NATIVE = '1'; $env:TSUBASA_AEAD_EXPECT_BACKEND = 'awslc'
dotnet test tests/TsubasaSharp.Crypto.Tests/TsubasaSharp.Crypto.Tests.csproj -c Release --no-build
Remove-Item Env:TSUBASA_AEAD_REQUIRE_NATIVE, Env:TSUBASA_AEAD_EXPECT_BACKEND

# 仅基础 UDP fast path 定向测试（Protocol 132 中的 8 项；不代表真实数据面 G5）
dotnet test tests/TsubasaSharp.Protocol.Tests/TsubasaSharp.Protocol.Tests.csproj -c Release --no-build --filter "FullyQualifiedName~CliFastPathTests"

# 3 轮 CoreCLR C#/Go 同核对（需要 Go oracle 可执行文件或上游副本）
# 当前脚本/代码使用 AWS-LC，输出是当前后端的复跑，不是历史 Intel 结果；历史结果不可由当前代码直接复现
# 复现到新目录（不改动已提交的正式结果）：
pwsh -File scripts/bench/run-m0-bench.ps1 -OutDir artifacts/m0/reproduce -Cpu 3 -Runs 3 -WarmupMs 1500 -MeasureMs 3000 -Samples 5 -GoOracleExe artifacts/m0/go-m0hot.exe -Commit fc8c402
# 完整参数（-CpuNote 等）与原地 -Force 用法见 final/summary.md

# 或由只读上游副本重建 Go oracle（不会自动下载 Go/上游，也不校验上游 commit）
pwsh -File scripts/bench/run-m0-bench.ps1 -OutDir artifacts/m0/rebuild -GoSourceDir C:/CaChe/tsubasa-ref

# NativeAOT vs CoreCLR（本机需 MSVC + Windows SDK；CI 同款脚本）
pwsh -File scripts/bench/run-m0-nativeaot.ps1 -Commit (git rev-parse HEAD)

# UDP 批量 I/O（E1；完整参数与证据路径见 udp-io/summary.md）
pwsh -NoProfile -File scripts/bench/run-m0-udp-io.ps1 -OutDir artifacts/udp-io/reproduce -Mode roundtrip -Samples 5 -Payloads '64,1200' -BatchSizes '32,64' -Cpu 0

# 真实 TUN（E2 Linux x64）
pwsh -NoProfile -File scripts/tun-real-example/run-on-e2.ps1 -PayloadBytes 65536 -RunLabel 65536

# M1 L1 互通（Windows loopback）
pwsh -NoProfile -File scripts/interop/run-m1-interop.ps1

# M1 端到端负向回归（需要上游二进制或 gitignored 上游源码副本；不会下载依赖）
pwsh -NoProfile -File scripts/interop/run-m1-negative.ps1

# M2 FEC 互通与单丢包恢复（本地 loopback；上游二进制或 gitignored 上游源码副本）
pwsh -NoProfile -File scripts/interop/run-m2-fec-interop.ps1
pwsh -NoProfile -File scripts/interop/run-m2-fec-loss.ps1

# M2 HARQ 双丢包（本地 loopback；已构建后可加 --skip-build）
python scripts/interop/m2-harq-run.py

# M2 重排缓冲与包长规划首片（本地 loopback；已构建后可加 --skip-build）
python scripts/interop/m2-reorder-run.py
# 或旧式 harness 入口：pwsh -NoProfile -File scripts/interop/run-m2-reorder.ps1 -Timeout 20

# M2 E2 受控 netem 普通 v2 UDP 基线/消融（需要 E2 SSH/上游副本；默认 csharp-env 为空，参数见基准/消融 README）
pwsh -NoProfile -File scripts/bench/m2-netem/run-e2.ps1

# M3 SOCKS5/TSMS 本地回环（第二条为 obfs 版本）
pwsh -NoProfile -File scripts/interop/run-m3-proxy.ps1 -SkipBuild
pwsh -NoProfile -File scripts/interop/run-m3-proxy.ps1 -SkipBuild -Obfs -ObfsPrefix tls

# M3 上游 streams 首片：临时 Go harness（需要 go、上游只读副本）
pwsh -NoProfile -File scripts/interop/m3-upstream-run.ps1 -PayloadBytes 131072

# M4 obfs 与上游互通（本地 loopback；需要上游二进制或 gitignored 上游源码副本）
pwsh -NoProfile -File scripts/interop/run-m4-obfs-interop.ps1 -SkipBuild

# M4 Look 首片：构建/单测/回环 mock 与离线回放（LookTool 参考 docs/dev/evidence/m4-look-first-flight/README.md）
dotnet build scripts/interop/m4-look/LookTool/LookTool.csproj -c Release --nologo
dotnet test tests/TsubasaSharp.Look.Tests/TsubasaSharp.Look.Tests.csproj -c Release --nologo -v q
dotnet scripts/interop/m4-look/LookTool/bin/Release/net11.0/TsubasaSharp.Look.Tool.dll mock-e2e --out-dir docs/dev/evidence/m4-look-first-flight

# M5 Carrier：45 项决策表/oracle 测试
%USERPROFILE%/.dotnet/dotnet.exe test tests/TsubasaSharp.Carrier.Tests/TsubasaSharp.Carrier.Tests.csproj -c Release --no-build --nologo

# M5 FakeTcp：83 项 portable 测试（旧基础 62 + v14 可靠状态机 21）；E1 raw 脚本需要远端 SSH/root 权限与已发布 harness
%USERPROFILE%/.dotnet/dotnet.exe test tests/TsubasaSharp.FakeTcp.Tests/TsubasaSharp.FakeTcp.Tests.csproj -c Release --no-build --nologo
pwsh -NoProfile -File scripts/interop/m5-faketcp/run-e1-framed-interop.ps1

# M4 setup 配置：94 项测试与只读工具证据脚本（需已构建工具）
dotnet test tests/TsubasaSharp.Config.Tests/TsubasaSharp.Config.Tests.csproj -c Release --nologo --logger 'console;verbosity=minimal'
pwsh -NoProfile -File docs/dev/evidence/m4-setup-verify-tool.ps1

# Android 壳层真实 CI（Android 构建 + API 36 x86_64 模拟器启动；运行 51611425589 的记录见证据）
gh workflow run m0-android.yml --ref main -f emulator_smoke=true

# CLI NativeAOT 冒烟由 GitHub Actions 执行（Windows/Linux 两个 RID，短时；最新成功 run 51671182857 @b0995b3，覆盖 M3 TSMS/1 relay/socks5 与 M4 obfs；不含 M5 FakeTcp）
gh workflow run m1-cli-nativeaot.yml --ref main -R Aloento/Tsubasa-Sharp

# AWS-LC 原生库构建与运行时矩阵（手动触发；v19 已记录构建 51656560628、运行时 51664077736；当前代码尚无 v19 最终全量 CI）
gh workflow run m0-awslc-native.yml --ref main -R Aloento/Tsubasa-Sharp
gh workflow run m0-aead-runtime.yml --ref main -R Aloento/Tsubasa-Sharp

# 单 C# 快速诊断（Release，从仓库根运行）
dotnet run --project src/TsubasaSharp.Benchmarks -c Release -- --mode hotloop --sources 16 --repairs 4 --payload 1200 --samples 5
dotnet run --project src/TsubasaSharp.Benchmarks -c Release -- --mode components
dotnet run --project src/TsubasaSharp.Benchmarks -c Release -- --mode alloc --allocation-iterations 2000
dotnet run --project src/TsubasaSharp.Benchmarks -c Release -- --mode soak --soak-seconds 600 --soak-interval-seconds 5
```

`run-m0-bench.ps1` 需要显式指定 `-GoOracleExe` 或 `-GoSourceDir`，不会自动下载 Go/上游，也不会校验 `-GoSourceDir` 的 git 提交（复现前应自行 `git -C <upstream> rev-parse HEAD` 确认是 `808c8d6b...`）。oracle 源文件位于 `benchmarks/oracle-upstream/m0hot/main.go` 与同级的 `benchmarks/oracle-upstream/vaes_width.go`（脚本复制到上游临时副本的 `cmd/m0hot/main.go` 与 `internal/vaes/vaes_width.go`；仅基准，不属于业务运行时）。正式原始 JSON/日志保存于 `docs/dev/benchmarks/final/raw/`；分配与 10 分钟内存运行输出分别保存于 `docs/dev/benchmarks/final/alloc.json`、`soak.json` 与 `soak-native.json`（前者 commit `4dd9191`，后者 commit `996383f`；两份长稳均固定 CPU 3，`Start-Process` 后设 `ProcessorAffinity`；口径见 [M0 收尾报告](../m0-report.md)），`alloc` 的单线程计数运行未绑核。`soak.json` / `soak-native.json` 在各自长稳结束后生成。
