# Tsubasa-Sharp M2 第一片报告：外层 FEC、丢包恢复互通、重排/包长模型与 E2 netem 基线

> **2026-12-24 v19 更新（最新；v12–v14 数字为当时记录）**：当前 HEAD `eef41c1`，本地 Release 全量 **638 passed**（Crypto 51 + Protocol 132 + Socks5 44 + Streams 26 + Obfs 24 + Config 94 + Look 117 + UpstreamStreams 22 + Carrier 45 + FakeTcp 83），构建 0 警告/0 错误；v19 全量 CI run `51678599292`（`eef41c1`）success，最近已确认 v14 历史 CI run `51646942315`（`3cb0cd3`，617 项）Windows/Ubuntu success（[CI 记录](evidence/v13-ci-root-3cb0cd3.json)）。v19 以 AWS-LC v5.19.0 取代 Intel IPsec MB（`7d87540`；库级矩阵 run `51664077736`，[ADR](adr/native-aead-matrix.md)），基础 UDP 路径新增零分配 fast path（`2fbbc03`，`CliFastPathTests` 8 项），自动包长实验已完整回滚（`436c626`→`bc4b0f6`，[优化记录 0005](optimize/0005-rejected-auto-sizing.md)）；M2 尚无新的达标 goodput/CPU/分配证据，**G1/G4/G5 仍未通过**；公开链路 v19 正式报告待归档，不能以探索性观察代替验收。v13 公网报告仍是历史证据（G2 未通过），详见 [PLAN §0.1](../PLAN.md)。

| 项 | 内容 |
| --- | --- |
| 日期 | 2026-12-24（Europe/Paris） |
| 状态 | **v19 当前：M2 有外层 FEC、HARQ/NACK、CLI opt-in 重排、仅库包长模型、基础 UDP 零分配 fast path；AWS-LC 已替换 Intel IPsec MB；自动包长实验否决并完整回滚。仍无自适应冗余、数据面批量 I/O/缓冲池、完整包长发现与 M2 达标吞吐/CPU/分平台分配测量；G1/G4/G5 未通过，G0 仍未全部通过** |
| 设计基线 | [docs/PLAN.md](../PLAN.md) v0.4 + §0.1 实施进度；门槛未降低 |
| 代码提交 | 第一片 `df7965d`、`7947d61`、`ea006cd`、`ab3c0ae`；修复 `9a2ba31`、`456f2fc`；HARQ `00c1f0d`/`5c67d47`/`c0b02dd`；v10 重排/包长 `e9d6c11`、UDP 诊断 `51c049d`、E2 netem `0f97d7c`；v12 回压 `e4373f3`、`c507b8d`、`88cfd13`；v14 FakeTcp 加固 `3cb0cd3`；v19 零分配 fast path `2fbbc03`、AWS-LC `7d87540`、pacing `22485f9`、自动包长 `436c626`→完整回滚 `bc4b0f6`、运行时矩阵 `e45d355`、AOT 证据 `b0995b3`、当前 HEAD `eef41c1`；v19 全量 CI run `51678599292`（`eef41c1`）success（最近已确认 `51646942315` @`3cb0cd3` 617 项） |
| 上游参考（只读） | `C:/CaChe/tsubasa-ref` @ `808c8d6b231d4e1fc29f75843717d72ce63227ff`；oracle 在 gitignored 临时副本构建，不入库 |
| 关联 | [FEC 核心证据](evidence/m2-fec-core.md) · [丢包恢复证据](evidence/m2-fec-loss-evidence.md) · [HARQ/NACK 证据](evidence/m2-harq-evidence.md) · [重排证据](evidence/m2-reorder-evidence.md) · [包长模型证据](evidence/m2-sizing-evidence.md) · [netem 基线](benchmarks/m2-netem-baseline/README.md) · [UDP 批量诊断](evidence/udp-io-batch-pps-diagnosis.md) · [优化记录 0005](optimize/0005-rejected-auto-sizing.md) · [原生 AEAD 矩阵 ADR](adr/native-aead-matrix.md) · [M0 报告](m0-report.md) · [M3 报告](m3-report.md) · [M4 报告](m4-report.md) · [v12 消融报告](benchmarks/m2-netem-baseline/diag-20261224/README.md) · [M5 报告](m5-report.md) · [v14 CI 记录](evidence/v13-ci-root-3cb0cd3.json) · [基准方法](benchmarks/methodology.md) · [运行时 ADR](adr/runtime-form.md) |

## 1. 结论

在普通 v2 UDP、`capabilities=0` 的 M1 基线上，M2 第一片实现了**外层 FEC 的发送端包装、解码器恢复、CLI 接入和与上游 Go 的双向互通**。独立实验证明：对每个方向都精确丢弃一个源数据报后，接收方用修复帧恢复缺失符号，应用层 4000 字节回显成功且只出现一次。CLI 的 NativeAOT 发布与回环冒烟也在 Windows 和 Linux GitHub runner 上补齐，并修复了过程中发现的一个真实会话生命周期回归。

已补齐**可选 HARQ/NACK 闭环**：接收方发现代内缺源时按积极确认前等待窗口发送 NACK，要求新 seed 的修复；发送方在有限窗口内保留源符号与已发修复，回答 NACK 并继续产生修复。与上游 Go CLI 的四条方向实验全部通过（4 场景 / 27 断言）：每条方向精确丢弃两个源数据报、静态修复只有一个（不足以恢复两个擦除），必须依赖 NACK 请求的新修复才能得到应用层 6000 字节精确回显。HARQ 仅在 `--harq` 显式开启且需要 `--fec`；默认行为与 `capabilities=0` 不变。

v10 又补上两个 **M2 模型/运行时切片**：CLI 可选重排缓冲（默认关闭；本地故障代理 5 场景/30 检查 PASS），以及仅库内的包长窗口模型（`PacketSizing`、`SizeProbeCodec`、`SizeDiscovery`，27 测试，尚未接 CLI/数据面）。此外在 E2 完成了普通 v2 UDP 的 **netem 受控基线**：1200 B/2000 pps/10 s ×3 轮交替下，C# 丢包中位 73.20%、goodput 5.145 Mbit/s、CPU s/GB 1614.1，Go 为 18.72%、15.604 Mbit/s、250.2；双方能力配置不同，C# 额外丢包只有通道 `DropOldest` 疑点、未证因，不能据此宣称 G1/G4/G5。

**v12 M2 收口结论**：E2 消融定位到每侧 4 分片/8000 wire frames/s 的单物理核 CPU 饱和；4 MiB socket buffer 与 `TieredCompilation=false` 最终均被否决/回滚，产品只保留有界 512 `Wait` 队列回压修复（3 测试），不解决 E2 丢包。**回滚后默认态未重跑 E2**；不能引用消融候选或短 5 s 假阳性作为最终改善，历史正式默认基线仍是上段数字。详见 §3.10。

**v19 状态**：共享 Crypto 后端切换为 AWS-LC（`7d87540`），Protocol 新增 8 项基础 UDP fast path 测试并达 132；这些是共享运行时/测试变化，不是完整 M2。自动包长探测实验 `436c626` 经评估无收益/有害，已由 `bc4b0f6` 完整回滚，不能作为默认能力或达标依据。M2 仍缺自适应冗余、数据面批量 I/O/缓冲池、完整包长发现/M2 达标测量；**G1/G4/G5 未通过**。当前 638 项本地通过、v19 全量 CI run `51678599292`（`eef41c1`）success，公开链路 v19 正式报告待归档。详见 §3.11。

**不能声称的内容：**

- M2 整项仍未完成：已有 FEC、HARQ/NACK、可选重排缓冲、包长窗口模型与基础 UDP 零分配 fast path（仅受限模式、带回退）；自动包长实验已回滚；重排只做无损 loopback 的 3 包单向验证、未 AOT，包长模型未接 CLI/数据面，不是完整上游探测/MTU 发现；自适应冗余仍未实现，批量 I/O 与缓冲池未接入数据面，没有 M2 达标 goodput/CPU/逐包分配基准。**G1、G4、G5 均未通过。**
- M0 G0 仍不通过：UDP 批量 I/O 的 pps 目标仍是负结果（新诊断见 §3.9）；Android 外壳已由 CI 在模拟器上构建/启动，但仍是部分 UI 证据，桌面/Android 缺数据面 smoke 与 CI 启动耗时，真实 TUN 仍只是 E2 Linux x64 harness、未集成进产品。独立 CLI NativeAOT 冒烟最新 run `51671182857` @`b0995b3`（[证据](evidence/aot-m3m4-b0995b3/summary.md)；历史 `51631027362` @`88cfd13`）仍只是无损短时 loopback，不等于产品服务/TUN 集成、上游 streams、HARQ 丢包或所有 RID 已验证。Android 的 AWS-LC 库仍仅编译，未打包/加载。
- M2 外层 FEC 只覆盖普通 v2 UDP 明文帧的 baseline xorshift 系数，**不是** streams 的 mixed FEC；`capabilities` 仍为 `0x0`，不包含 PQ、carry/hops 或上游兼容 streams。仓库另有 M3 本地 TSMS/1+SOCKS5 切片与上游 streams 首片、M4 obfs/Look/Config 切片（均非完整里程碑，不是生产隧道产品），见 [M3 报告](m3-report.md) 与 [M4 报告](m4-report.md)。

## 2. 实现范围

| 模块 | 内容 | 限制 |
| --- | --- | --- |
| 解码器 `FecStripeDecoder` | 按 generation 缓存源符号与修复方程；与上游一致的 seed→xorshift 系数；高斯消元恢复缺失源；去重、每代 `k+8` 方程上限、FIFO 按打开顺序淘汰 | 无 HARQ 短缺统计/年龄过期/持久化；baseline 系数线性于 seed，全部丢失的 k=256 代不可恢复（k=8 全丢与 k=256 部分丢已验证） |
| 帧编解码 | `FECDATA(0x07)`、`FECREPAIR(0x08)`、`NACK(0x0D)` 与可选字段/report 标志；15 个上游构造向量逐字节比对 | NACK 由 HARQ 运行时（`OuterFecHarq`、CLI `--harq`）实际生成/回答，见 §2.1；仍无重排、包长发现或自适应冗余 |
| `OuterFecSender`/`OuterFecReceiver` | 将 DATA/FRAG 内层帧包装为 FECDATA；满代或 Flush 时产生修复；接收侧把 FECDATA/FECREPAIR 交给 decoder，再把恢复的内层 DATA/FRAG 交给重组与应用路径；HARQ 开启时增加 NACK 收集/回答 | 单接收循环非线程安全；无自适应冗余；HARQ 见 §2.1 |
| CLI 接入 | `client`/`server` 增加 `--fec[=N]`、`--fec-repairs N`、`--fec-gen N`；默认关闭（repairs=0，保持 M1 行为）；开启时数据预算 1150 B、分片载荷 1144 B、最大内层 1157 B；每 20 ms flush 未满代 | `--fec` 仅启用外层 FEC；默认仍 caps=0、IPv4 loopback |
| 空负载语义差异 | 直接收到的空负载源在 C# 作为已到达符号并立即交付；上游 decoder 以 nil 延迟求解 | 已记录并测试；上游 KAT 时序场景避开该差异，丢失空负载仍覆盖 |

## 2.1 HARQ/NACK 运行时（opt-in `--harq`，已交付）

| 组件 | 实现 | 边界 |
| --- | --- | --- |
| 协议库 `src/TsubasaSharp.Protocol/OuterFecHarq.cs`、`FecFieldConfig.cs`（`OuterFec.cs` 接入） | 发送端按代保留源符号、已用修复 seed、字节数与封代时间；`AnswerNack` 根据 NACK 的 `gen/have/try` 产生新 seed 修复；接收端跟踪已知 k 的缺源代、`CollectDueNacks`、`CollectNackFrames`，`BuildNackFrames` 生成 NACK 帧；`FieldFEC` 广播 tag `0x10`（version 1，flags HARQ/Keep，11 B 线内字段） | 仅外层 baseline FEC；默认关闭；`--harq` 不带 FEC 报参数错误；HARQ 开启时 1200 B MTU 内预留 FieldFEC 11 B；`capabilities` 仍 0 |
| 发送端策略 | 默认保留 64 代、4 MiB 原始源字节、800 ms；NACK 回答的新 seed 从静态修复之后继续，Try 去重 `answered[gen]=Try+1`，`n=k-have+(try>0?1:0)`，每代总修复上限 `k+8`；修复令牌预算初值 256，每封代 +0.5×k，上限 256 | 常数固定，不是在线自适应冗余；仅内存保留，无持久化 |
| 接收端策略 | 缺源时等待 Settle 50 ms（或看到更新代）后发送两个相隔 20 ms 的 NACK 副本；每 Try 间隔 100 ms，最多 3 Try，400 ms 截止；CLI 日志输出 `fec harq nack entries=...` / `fec harq answered repairs=...` / `fec recovered symbols=...` | 单线程接收循环驱动；重试与截止计时基于内部时间源，回环实测通过；非跨会话恢复 |
| CLI 接线 | `ClientRuntime`、`ServerRuntime`、`ServerPeer`、`TunnelDatagram`、`HarqDiagnostics` 接入 `--harq`；仅在数据面循环启用时发送/回答 NACK，沿用现有 `--fec-gen`/`--fec-repairs` 流程 | 没有 HTTP/SOCKS/TUN 集成；`socks5`/`relay` 子命令不透传 `--harq` |
| 测试 | `tests/TsubasaSharp.Protocol.Tests/OuterFecHarqTests.cs` 新增 10 项：保留期限/字节/数量上限、NACK 重复 Try 去重、新 seed 继续、k+8 上限、部分缺失恢复、超时/已封代边界、畸形 NACK 忽略等；Protocol.Tests 55→65 | 单元仅内存；端到端由 §3.6 harness 证明 |

## 3. 验证结果（Release / CoreCLR，Windows x64 本地，.NET SDK 11.0.101）

### 3.1 构建、单测与 KAT

- 当前 v19（`fc8c402`）Release 全解构建 **0 警告 / 0 错误**；`dotnet test TsubasaSharp.slnx -c Release --no-build`：**638 passed / 0 failed / 0 skipped**（**Crypto 51 + Protocol 132 + Socks5 44 + Streams 26 + Obfs 24 + Config 94 + Look 117 + UpstreamStreams 22 + Carrier 45 + FakeTcp 83**）。v19 全量 CI run `51678599292`（`eef41c1`）success；最近已确认全量 CI run `51646942315`（`3cb0cd3`，617 项）成功（[记录](evidence/v13-ci-root-3cb0cd3.json)），`51631027395`（`88cfd13`，596 项）是更早历史。本报告第一片写作时的 93 项（Crypto 38 + Protocol 55）与后续 197 项是历史快照；HARQ 新增 10 项 Protocol 测试，v10 重排/包长新增 56 项（重排 29、包长 27），v12 `CliOutboundQueueTests` 3，v19 `CliFastPathTests` 8（Protocol 124→132）；Crypto 38→51 来自 AWS-LC 测试替换/新增，不是 M2 新功能。
- v12 的 `e4373f3` 新增 `CliOutboundQueueTests` 3 项（当时 Protocol 124）；v19 `CliFastPathTests` 8 项（基础 UDP fast path），详见 §3.11。M2 第一片新增 27 项：`FecDecoderTests` 11、`FecFrameTests` 7、`OuterFecTests` 7、`CliSessionLifetimeTests` 2；HARQ 另增 10 项 `OuterFecHarqTests`；v10 重排/包长新增 56 项 Protocol 测试；M1 原有 66 项保持通过。
- 解码器 KAT 覆盖 5 个场景：不同长度与 1/2/3 个丢失、k=8 全丢仅靠修复、混合顺序与重复注入、多代交错、k=256 部分丢失（24 个丢失）。向量 `tests/TsubasaSharp.Crypto.Tests/Vectors/fec-decoder-kat.json` 由上游 encoder/decoder oracle 生成；详见 [m2-fec-core.md](evidence/m2-fec-core.md)。
- 回归重跑：最终代码 `456f2fc` 上重跑 [run-m1-negative.ps1](../../scripts/interop/run-m1-negative.ps1)，**4 场景 / 41 条断言 PASS**，退出码 0；日志 `m2-regression-m1-negative.log`。

### 3.2 与上游 Go CLI 的双向互通

本地回环，普通 v2 UDP，`capabilities=0`，双方启用外层 FEC（我方 `--fec-gen 4 --fec-repairs 1`；上游 `-fec -fec-gen 16 -fec-min 1 -harq=false`），HARQ 关闭，上游 `-window none`。最终代码上重跑：

| 路径 | 回显尺寸（字节） | 结果 |
| --- | --- | --- |
| 我方 client → 上游 server | 1、64、1100、1300、3000、9000 | 6/6 PASS，attempts=1 |
| 上游 client → 我方 server | 1、64、1100、1300、3000、9000 | 6/6 PASS，attempts=1 |

日志：`m2-fec-interop-run.log` 与 `m2-fec-logs/`。回环本身通常不丢包，此表证明启用 FEC 后的线格式兼容、代关闭/Flush 与收发往返；**真正丢源并用修复恢复由下一节的注入实验证明**。

### 3.3 真实丢包后由修复恢复（端到端，四条路径）

本地故障代理只转发/丢弃 UDP，不解密。每次运行**精确丢弃一个握手后的源数据报**、转发包括修复在内的其余数据报；4000 字节应用回显必须成功且只出现一次。上游与我方发送端帧长不同，因此按配置的方向与线长精确匹配。

| 场景 | 方向与被丢源 | 修复转发 | 独立恢复证据 |
| --- | --- | --- | --- |
| 1 | 我方 client → 上游 server；c2s 1192 B | 1200 B | 上游 server 无 metrics 端点；HARQ/重传关闭时一次投递 echo 4000 B 精确匹配 |
| 2 | 上游 server → 我方 client；s2c 1444 B | 1452 B | 我方 client 日志 `fec recovered symbols=1` + 精确回显 |
| 3 | 上游 client → 我方 server；c2s 1444 B | 1452 B | 我方 server 日志 `fec recovered symbols=1` + 精确回显 |
| 4 | 我方 server → 上游 client；s2c 616 B（最后一个源） | 1200 B | 上游 client `/metrics` `tsubasa_recovered_total 1` + 精确回显 |

结果：**4/4 场景、23/23 检查 PASS**，退出码 0，全部跟踪进程退出；脚本 `scripts/interop/run-m2-fec-loss.ps1` 在最终代码 `456f2fc` 上复跑，日志见 `m2-fec-loss-run.log`，逐场景见证与原始对端日志见 [m2-fec-loss-evidence.md](evidence/m2-fec-loss-evidence.md)（证据文件内记录 HEAD `456f2fc`）。限制：每次只丢一个源；仅本地回环；不覆盖多丢包、修复再丢失、NACK/HARQ、乱序或吞吐；场景 1 无上游服务端计数器，恢复见证为掉包后单次精确回显加修复转发。

### 3.4 CLI NativeAOT 收口与 CI

工作流 [.github/workflows/m1-cli-nativeaot.yml](../../.github/workflows/m1-cli-nativeaot.yml) 与脚本 [run-m1-cli-aot-smoke.ps1](../../scripts/interop/run-m1-cli-aot-smoke.ps1)：在 `windows-latest` 和 `ubuntu-latest` 上以 `-r <rid> -p:PublishAot=true -p:SelfContained=true` 发布 CLI，运行 `--help` 并做原生二进制回环 UDP 回声 1024 B。

**该历史切片成功：run `51485260649`（push `456f2fc`，Windows 与 Linux 两 job success；下表的二进制/大小只属于该历史冒烟）**。

| RID | 原生二进制 | 大小（字节） | SHA-256 | 冒烟 |
| --- | --- | ---: | --- | --- |
| `win-x64` | `TsubasaSharp.Cli.exe` (PE) | 3,052,032 | `9f477fc6ddf3e9c9b76a1d8b495316520ea139ce6d9515e32ae14e9f85c7ab4a` | `--help` exit 0；1024/1024 字节逐字节回显 |
| `linux-x64` | `TsubasaSharp.Cli` (ELF) | 3,268,920 | `8cfeaa0b9fc0bc0920a938dde1610e9faf50d42f57bb39b3ff4b5ed125aaf155` | `--help` exit 0；1024/1024 字节逐字节回显 |

- 成功证据：[docs/dev/evidence/m1-cli-aot-456f2fc/](evidence/m1-cli-aot-456f2fc/)（`run.json`、各 RID 的 `summary.md/json`、`publish-files.txt`、logs）。
- 历史扩展：run `51591601424`（`5a70c6f`）首次加入 FEC 5120 B 回环；run `51598277640`（`5c67d47`）在含 HARQ/M3/M4 依赖的 CLI 上再次成功；run `51607268171`（`28ef5f1`）首次覆盖 M3/M4 本地路径；run `51631027362`（`88cfd13`，[记录](evidence/v12-ci-51631027362-aot.json)）继续通过。**v19 最新** run **`51671182857`（`b0995b3`，run.json 记录 Windows/Linux x64 两 job success；细项与二进制来自 [归档 Linux 摘要](evidence/aot-m3m4-b0995b3/summary.md)）**：Linux 原生 CLI 执行 `--help`、1024 B 基线、outer FEC 5120 B（`--fec-gen 4 --fec-repairs 2`），以及 `relay`+`socks5` 纯模式与 `--obfs --obfs-prefix tls` 各 4 档（1/1024/65536/131072 B），摘要记录 2/2 stages、8/8 checks、395,266 B、`allStopped=true`；ELF 3,759,272 B，SHA-256 `e9b686322937f38a36b6406d26c7678e1da25bb8323f0ab508f4136ae35ba070`。仍不覆盖上游 streams、HARQ 丢包、Look/Config/M5 FakeTcp、性能或产品服务/TUN；CLI 使用默认指令集，不是 benchmark 的 `IlcInstructionSet=native`，测试仍运行在 CoreCLR。
- 同一 push 的普通 CI run `51485260867` 在 windows-latest + ubuntu-latest 成功（构建与全量 93 项测试）。
- 这是 **CLI 的独立 NativeAOT 冒烟**（Windows/Linux x64，默认指令集），不是性能基准，也不是产品客户端服务/TUN 集成验证；其他 RID/平台未测。v19 AWS-LC 原生库矩阵只证明库级加载/回退（[ADR](adr/native-aead-matrix.md)），不替代 CLI/服务 AOT。`--harq` 等丢包路径不在该 smoke 中。

### 3.5 发现并修复的缺陷

1. **FEC 空任务提前完成导致会话立即关闭（主因）**：M2 给 sender 增加的 `FlushLoopAsync` 在 FEC 关闭时直接 `return`，调用方的 `Task.WhenAny(sender, flusher, receiver)` 把它当作隧道结束，在 M1 默认无 FEC 的路径上完成握手后立刻拆除会话。首次 Linux AOT 失败证据显示 78 次发送 0/1024 回显、短时间反复 established 新 session。修复：FEC 关闭时等待无限期延迟，仅在取消时结束（`456f2fc`）；新增 2 项 CLISessionLifetime 回归测试。该回归由 `ea006cd` 引入，说明仅靠单测和 91 项全绿不足以发现进程编排缺陷。
2. **Windows UDP `ConnectionReset` 使主循环退出**：首次 Windows AOT 冒烟中，服务器收到 `SocketException(10054)` 被当成致命错误（`9a2ba31`）。在四个主接收循环捕获并记录该瞬态指示后继续；它是上述会话缺陷的次生现象，单独不能修好 Linux 失败。

失败尝试完整保留为证据：[attempt1（Windows，`51484029916`）](evidence/m1-cli-aot-attempt1/summary.md)、[attempt2 Linux（`51484636614`）](evidence/m1-cli-aot-attempt2-linux/summary.md)；成功结果与修复前后的日志对照见上。

## 3.6 HARQ/NACK 闭环验证（Release CoreCLR，loopback）

证据：[m2-harq-evidence.md](evidence/m2-harq-evidence.md)、`m2-harq-run.log`、每个场景的原始 peer/proxy 日志 `m2-harq-h{1..4}-*.log`；脚本 `scripts/interop/m2-harq-run.py`、`m2-harq-proxy.cs/.ps1`。运行在 CLI 提交 `5c67d47` 上复跑：**PASS，4 scenarios / 27 checks / cleanupFailures=0**（6000 B 应用回显，FEC gen=4、静态修复=1，HARQ 两端开启，上游 `-window none -calibrate=false -pmtu=false`）。故障代理仅做 UDP 转发/丢弃，不解密；每次精确丢两个握手后的完整源数据报（长度分别为我方 1192 B 或上游 1444 B），每个场景只做一次应用探针，不重发。

| 场景 | 方向与被丢 | HARQ 见证 | 独立恢复见证 |
| ---: | --- | --- | --- |
| h1 | 我方 client → 上游 server；c2s 1192 B ×2 | 我方 client 日志 `fec harq answered repairs=1 entries=1`（回答上游 NACK） | 上游 server 恢复后转发精确 6000 B 回显一次 |
| h2 | 上游 server → 我方 client；s2c 1444 B ×2 | 我方 client 日志 `fec harq nack entries=1 g0/h3/t0` | 转发到 2 个新修复（1452 B）后我方 client `fec recovered symbols=2` + 精确回显 |
| h3 | 上游 client → 我方 server；c2s 1444 B ×2 | 我方 server 日志 NACK `g0/h3/t0` | 上游新修复后我方 server `fec recovered symbols=2` + 精确回显 |
| h4 | 我方 server → 上游 client；s2c 1192 B ×2 | 我方 server 日志 `answered repairs=1 entries=1` | 上游 client `/metrics`：`tsubasa_recovered_total 1`、`delivered_total 1`、`app_bytes_total{direction="down"} 6000` + 精确回显 |

说明：静态修复只有 1 个方程，无法单独恢复两个丢失源；代理与断言要求每个方向至少 2 次修复长度转发且包含 HARQ 日志，排除“多发了静态修复碰巧恢复”。该实验只证明回环双丢下的 NACK 请求→fresh repair→恢复闭环；未覆盖丢包率 >1 代、NACK 本身丢失/乱序、超时/放弃、自适应冗余或吞吐。

## 3.7 重排缓冲与包长模型（v10，`e9d6c11`）

- **重排（CLI opt-in）**：`ReorderBuffer` 按内层 datagram seq 重排；CLI 参数 `--reorder[=DEPTH|Nms]`、`--reorder-depth`、`--reorder-hold`、`--reorder-late`（默认关闭；默认 depth=256、hold=40 ms、late=1000 ms，仅数据面启用）。`scripts/interop/m2-reorder-run.py` 通过选择性延迟的本地 UDP 代理把 3 个 160 B 应用数据报的到达顺序从 `0,1,2` 改为 `1,2,0`：**5 场景/30 检查 PASS，cleanupFailures=0**。r1 我方 client→我方 server（开启）恢复为 `0,1,2`；r2 同路径关闭保留 `1,2,0`；r3 上游 client→我方 server（我方开启）恢复；r4 我方 client→上游 server（我方开启）恢复；r5 同路径关闭保留 `1,2,0`。每场景三个 160 B 回显均精确；开启 FEC（gen=4、静态 repairs=1）与 HARQ，但链路无损，未触发恢复。
- 证据：[m2-reorder-evidence.md](evidence/m2-reorder-evidence.md)、运行日志、[规范](specs/m2-reorder-sizing-slice-zh.md)。边界：CoreCLR Windows loopback、未 AOT；仅单向 3 包、无损；不端到端覆盖深队列溢出、迟到超时/接受、seq 回绕或 Reset（相应单测存在，Reset 未经 CLI 重新握手触发）；不代表完整上游重排互操作或性能。
- **包长模型（仅库）**：`PacketSizing`、`SizeProbeCodec`（PROBEREQ/PROBE/SIZES tag `0x11`）、`SizeDiscovery` 已实现并有 27 项测试，默认 Overhead=28、DataHeader=3、FragHeader=9、MaxWire=1452、窗口 `[312,532]`。**没有**接入 CLI/数据面：不发 PROBEREQ/PROBE、不解析/应用 SIZES、不改分片/填充、没有 `--sizing`，也缺少完整上游 Calibrator 的定时/采样/金丝雀/统计/重试/二分/`discoverMTU`。证据：[m2-sizing-evidence.md](evidence/m2-sizing-evidence.md)。

## 3.8 E2 netem 受控基线（v10，`0f97d7c`）

- **环境与方法**：E2 双 netns（client/server）+ veth，两个出方向均 `delay 60ms loss 5% rate 100mbit limit 1000`；普通 v2 UDP echo，1200 B offered 2000 pps、10 s，预热 2 s、settle 1 s、drain 2 s，3 轮交替 C#→Go→C#→Go→C#→Go，全部保留；E1 未参与。正式 run `20261224-161908`，HEAD `51c049d`，上游 `808c8d6`，E2 2 vCPU 为 1 个物理核的 2 个 SMT 线程。
- **1200 B 结果（中位，3 轮范围见报告）**：C# 丢包 **73.20%**（71.47–78.79），goodput **5.145 Mbit/s**（4.072–5.479），RTT p50 203.0 ms，CPU s/GB **1614.1**（1502.5–2054.8），qdisc drops 2279，RSS 130.4/131.5 MiB；Go 丢包 **18.72%**（18.30–21.45），goodput **15.604 Mbit/s**（14.972–15.686），RTT p50 202.0 ms（其中 r04 离群 1099 ms），CPU s/GB **250.2**（214.2–428.0），drops 3851，RSS 11.1/10.1 MiB。1100 B 单帧对照（无 FRAG）：C# 丢包 55.33%、goodput 7.863 Mbit/s、CPU s/GB 895.4；Go 9.88%、15.863 Mbit/s、187.6。
- **解读与边界**：理论 4 分片往返丢包约 18.55%、单帧约 9.75%；Go 接近，C# 明显更差。C# 的 qdisc drops 远少于应用层丢包，说明额外丢包发生在端点；唯一线索是 `ClientRuntime.cs` 容量 512 的 `BoundedChannelFullMode.DropOldest` 可能静默丢弃旧项，**未做 A/B，未证因**。双方配置不等价：C# `caps=0x0`；未修改的上游 Go client 广播 `0x19`、server `0x1`，协商 `CapPQ=0x1`；其余 fec/harq/cc/obfs/calibrate/pmtu/autotune/reorder/keepalive 均关闭，且无关闭 PQ 的对照。8000 pps 校准为探索性、非正式（Go 饱和异常）。这是 **普通 v2 UDP 受控基线**，不是 TUN/streams，不是 G1/G4/G5 或 M3 验收；E2 已清理。
- 证据：[基线报告](benchmarks/m2-netem-baseline/README.md)、[summary.json](benchmarks/m2-netem-baseline/summary.json)、`environment.json`、`evidence/m2-netem-baseline/`；脚本 [run-e2.ps1](../../scripts/bench/m2-netem/run-e2.ps1)（说明见 [scripts/bench/m2-netem/README.md](../../scripts/bench/m2-netem/README.md)）。

## 3.9 UDP 批量 I/O 的 pps 诊断（v10，`51c049d`）

- E1 同一主机（AMD EPYC 7551，2 vCPU 为同一物理核 SMT 兄弟）上对原 `TsubasaSharp.UdpIoBench` 做补充诊断：新诊断规模 2 轮 × 5×600 ms，两 vCPU 全用；分别测 roundtrip、stream block 批处理、`MSG_WAITFORONE`、phase timing 与上下文切换。syscall/消息从 2.0 可降至 2/B（B=16/32/64/128 → 0.125/0.0625/0.03125/0.015625）；但 roundtrip 合并配对中位 **0.961–1.038×**，stream 64 B B=16/32/64/128 为 1.048/1.121/1.134/1.124×、1200 B 对应 1.114/1.082/1.096/1.017×（配对范围 0.92–1.42×），绝对批量 22,927–27,756 pps 仍不到 roundtrip 逐包方式的约一半。`MSG_WAITFORONE` 使 recvmmsg 短返回，stream 实际 syscall/消息仅约 0.58–0.80。
- **结论**：精确 syscall 降幅成立，但 **G0 的“批量 pps 明显高于逐包 syscall”作为一般结论仍未满足**；~10% 的 stream 提升主要来自活跃上下文切换减少，loopback 内核路径主导，SMT 共享一物理核。需要非 SMT 物理核、真实 NIC/GSO、Ring、Windows RIO 等继续实验，不降低门槛。证据：[诊断证据](evidence/udp-io-batch-pps-diagnosis.md)、[诊断摘要](benchmarks/udp-io/2026-12-24-batch-pps-diagnosis/summary.md)；原基线结果仍在 [UDP I/O 汇总](benchmarks/udp-io/summary.md)。

### 3.10 v12 M2 收口：队列回压修复与 E2 消融（`e4373f3`）

- **唯一保留的产品变更**：`ClientRuntime` 的有界 512 出站队列由 `DropOldest` 改为 `FullMode.Wait`，接收循环 `await EnqueueAsync` 形成背压，取消安全、完成时返回 false；新增 `CliOutboundQueueTests` 3 项（Protocol 124）。这修复了静默淘汰已入队数据的真实缺陷，但**不修复 E2 基线丢包**。
- **消融过程（不删坏轮次）**：早期短跑 `172758` C# 丢包 82.81%、goodput 3.298 Mbit/s、CPU 10.12 s、p50 303.7 ms、qdisc drops 882、`dropped_oldest` 221/10000=2.2%，Go 18.22%/15.52；4 MiB socket buffers + tiering ON + `DropOldest`（`173436`）为 74.4%/4.898 Mbit/s/p50 2519.8 ms、`dropped_oldest` 5827、RcvbufErrors 0+0，Tiered JIT CPU 1.379+1.949 s=36.9%；加 `Wait` 但 tiering 仍 ON（`173940`）为 74.61%/4.875 Mbit/s/p50 4697 ms，Tiered JIT 2.519+2.877 s=40.9%。短 5 s 的 `174215`（4 MiB+Wait+`TieredCompilation=false`）为 18.06%/15.473 Mbit/s/p50 286.6 ms，是**被后续正式轮次否定的假阳性**。
- **正式 10 s ×3 消融**：`174603`（`TieredCompilation=false`+Wait，OS 默认 buffer）C# 丢包 69.835/70.32/69.915%、goodput 5.792/5.664/5.777 Mbit/s、CPU 4.63/4.85/4.86 s，RcvbufErrors client 3162–3456/server 18667–18893，约 800 CPU s/GB，未改善；`175050`（4 MiB buffer+Wait+`TieredCompilation=false`）C# 丢包 **36.82/53.935/20.79%**、goodput 12.131/8.843/15.082 Mbit/s、CPU s/GB 892.95/1014.87/901.61、p50 1819/3812/601.6 ms、qdisc drops 7962/5594/5071，中位 36.82%/12.1315 Mbit/s/901.61 s/GB；对应 Go 三轮丢包 18.495/18.72/18.595%、goodput 15.555/15.531/15.542 Mbit/s、CPU s/GB 254.07/272.72/337.31，中位 18.595%/15.5423 Mbit/s/272.72 s/GB。1100 B 副对照单轮：C# 丢包 9.805%、goodput 15.873 Mbit/s、CPU s/GB 321.02、p50 203.2/p95 918.1 ms；Go 9.66%、15.9005 Mbit/s、183.65 s/GB、p50 185.1/p95 204.0 ms。
- **结论**：1200 B 回显在每侧约 4 分片、8000 wire frames/s 下受单物理核（2 SMT）CPU 饱和/调度限制，1100 B 单帧（2 帧/回显）随之接近 Go；两候选无稳定收益且增加延迟，均**否决并回滚**。最终产品回到 OS 默认 socket buffer + tiering ON + `Wait`；**该回滚后默认态尚未在 E2 重跑，不能把任何候选数字（尤其 36.82% 或 18.06%）作为最终已改善结果**。历史正式默认基线仍是 §3.8 的 C# 73.20%/5.145 Mbit/s/1614.1 CPU s/GB 与 Go 18.72%/15.604 Mbit/s/250.2；G1/G4/G5 均不通过。E2 清理确认 netns/veth/qdisc/进程无残留、`/tmp/tsubasa-netem` 不存在。证据：[专项报告（含全部表格）](benchmarks/m2-netem-baseline/diag-20261224/README.md)、[消融数据](benchmarks/m2-netem-baseline/diag-20261224/)、[候选数据](benchmarks/m2-netem-baseline/diag-20261224-final/)、`evidence/m2-netem-diag-20261224*/`。

## 3.11 v19：基础 UDP 零分配 fast path 与自动包长否决（`2fbbc03`、`436c626`→`bc4b0f6`）

- **基础 UDP fast path（已交付）**：`CliFastPathTests` 新增 8 项（Protocol 132），覆盖 fast/generic 线字节一致、接收 fast path、发送/接收回退队列。启用条件受限：我方 client 需 `obfs is null && !harq && reorder is null && fecRepairs == 0`，server 需 `!harq && reorder is null`；发送直达还要求 sender ready 且出站队列为空，遇 `SocketException` 回退普通路径。它是基础模式的优化与回退保护，不代表 FEC/HARQ/重排/streams/fake-TCP/TUN 或所有模式，也不是 M2/M0 的 G5 稳态逐包零分配实测通过。
- **自动包长实验（已否决并完整回滚）**：实验提交 `436c626` 由 `bc4b0f6` 完整回退，不保留运行时自动包长切换；[优化记录 0005](optimize/0005-rejected-auto-sizing.md)记录 204 次探测、17 个尺寸×12 次、每轮 2500 ms、判定阈值 ≥11/12。高丢包 CN–E1 上 1100 B 被拆成 960+222 B，goodput **0.5735 vs 上游 3.1064 Mbit/s**；CN–HK 仍约 **50.38%** 丢包。证据支持该方案无收益/有害，保持固定配置、**不降低门槛**。
- **口径与当前缺口**：`fc8c402` 修正 benchmark 发送端 lost-slot 造成的失真；v19 公开链路正式多轮报告尚未归档，已有探索性结果不作 G1/G2/G4/G5 或任何最终性能结论。M2 门禁仍未通过，当前本地 638 项与历史正式基线见 §3.1、§3.8；最终 v19 全量 CI 待补。

## 4. 仍缺少的工作（不包装成通过）

### 4.1 M2 自身

- **已补齐**：HARQ/NACK 接收请求与发送回答闭环、opt-in `--harq`、10 项单元测试与四方向双丢互通（见 §2.1、§3.6）；CLI 重排缓冲（默认关闭，见 §3.7）；包长窗口库内模型（未接 CLI/数据面）；E2 netem 受控基线（见 §3.8）；v12 消融/回压修复（见 §3.10）；v19 基础 UDP 零分配 fast path（受限模式、带回退，见 §3.11）。仍没有 NACK 丢失/乱序/超时放弃的端到端注入测试，也未做 NACK/重排/发现的 AOT。
- **仍缺**：重排深度溢出/超时/Reset 的端到端与 AOT 验证；完整上游包长发现/PMTU（声明/探测/收敛，当前只有模型，v19 自动包长实验已否决回滚）；自适应冗余、丢包/延迟反馈与修复报告；与上游在丢包/乱序/可变包长下的互通；v19 AWS-LC 后端下的 M2 性能/分配测量也未做。
- 单路径 UDP 批量 I/O 与缓冲池接入真实数据面；FEC 解码与 CLI 的端到端内存/吞吐/逐包分配基准；不能把 M0 历史 Intel 路径合成 AEAD+FEC 的 114.31% 当作此数据面或 AWS-LC 结果。
- E2 消融两候选（4 MiB buffer、关闭 tiering）均否决并回滚；回滚默认态未重跑；只保留队列 `Wait` 回压修复，不构成 E2 改善。仍无 G1/G4/G5 通过证据。
- G1（受限 UDP goodput 对上游几何均值 ≥110%，主场景 ≥100%）、G4（CPU 秒/GB ≤90%）、G5（稳态逐包堆分配 0）均无 M2 数据，**不通过/未测**。

### 4.2 沿用 M0 的缺口

- UDP 批量 I/O pps 门槛：E1 loopback 的批量 syscall 降幅已证明，但 pps 未明显/可重复提高；v10 诊断（两 vCPU 为同一物理核 SMT 兄弟）显示 roundtrip 合并配对中位 0.961–1.038×、stream 仅 1.017–1.134× 的温和提升，G0 仍未通过；见 §3.9、[UDP I/O 基线汇总](benchmarks/udp-io/summary.md)。
- Android 外壳已由 CI 在 API 36 x86_64 KVM 模拟器上构建/启动（debug-signed APK，COLD 7914 ms，见 [Android 证据](evidence/android-shell-160c06c/summary.md)），但仅模拟器/调试签名，仍缺真机/正式 AAB/交互/性能/数据面 smoke；桌面 CI 只有 8 s 存活冒烟与 Android 一样缺 CI 启动耗时或数据面 smoke；真实 TUN 仅 E2 Linux x64 harness；产品 TUN/客户端服务、fake-TCP、PQ、上游 streams 产品集成与 M1 剩余项未做。
- 本机 Windows NativeAOT 仍因非管理员且缺 MSVC/Windows SDK 无法发布；CI 已覆盖 CLI 基线/FEC 与 M3/M4 本地路径（最新 run `51671182857` @`b0995b3`，[证据](evidence/aot-m3m4-b0995b3/summary.md)；历史 `51631027362` @`88cfd13`），产品服务/TUN AOT 仍未验证；早期失败日志保留。v19 原生 AEAD 换成 AWS-LC 仅做库级矩阵（[ADR](adr/native-aead-matrix.md)），Android 库未打包加载。

## 5. 复现

```powershell
# 构建与全部单测（v19 当前结果：51+132+44+26+24+94+117+22+45+83 = 638；M2 相关 Crypto+Protocol=183）
%USERPROFILE%/.dotnet/dotnet.exe build TsubasaSharp.slnx -c Release --nologo
%USERPROFILE%/.dotnet/dotnet.exe test TsubasaSharp.slnx -c Release --no-build --nologo

# 仅基础 UDP fast path 的 8 项定向测试（Protocol 132 的一部分）
dotnet test tests/TsubasaSharp.Protocol.Tests/TsubasaSharp.Protocol.Tests.csproj -c Release --no-build --filter "FullyQualifiedName~CliFastPathTests"

# M2 FEC 无丢包双向互通（需要 artifacts/m1/upstream 预构建上游二进制，或 gitignored 上游副本）
pwsh -NoProfile -File scripts/interop/run-m2-fec-interop.ps1

# M2 丢包恢复注入（单源丢失，4 场景，本地 loopback，退出时清理所有跟踪进程）
pwsh -NoProfile -File scripts/interop/run-m2-fec-loss.ps1

# M2 HARQ/NACK 双源丢失+新修复闭环（4 场景 / 27 断言；默认会构建 CLI 到 artifacts/m2-harq/cli）
python scripts/interop/m2-harq-run.py
python scripts/interop/m2-harq-run.py --skip-build   # 复用上次 artifacts/m2-harq/cli

# M2 重排（5 场景 / 30 断言；Windows loopback，需要上游二进制或 gitignored 上游副本）
python scripts/interop/m2-reorder-run.py
python scripts/interop/m2-reorder-run.py --skip-build

# M2 E2 netem 受控基线（需 E2 SSH/sudo；复现请用新的空输出目录，完整参数见 benchmarks/m2-netem-baseline/README.md）
pwsh -NoProfile -File scripts/bench/m2-netem/run-e2.ps1 -Rounds 3 -Pps 2000 -PayloadBytes 1200 -WarmupSeconds 2 -SettleSeconds 1 -DurationSeconds 10 -DrainSeconds 2 -ShortRounds 3 -ShortPayloadBytes 1100 -EvidenceDir docs/dev/evidence/m2-netem-baseline -BenchmarkDir docs/dev/benchmarks/m2-netem-baseline

# M1 负向回归在最终代码上复跑（本地 loopback 故障代理）
pwsh -NoProfile -File scripts/interop/run-m1-negative.ps1 -LogDirectory artifacts/m1/negative-recheck
```

本地 Windows x64 执行环境：.NET SDK 11.0.101 / runtime 11.0.1，CoreCLR Release；v19 当前本地 638 项、v19 全量 CI run `51678599292`（`eef41c1`）success（最近已确认历史全量 CI 为 `51646942315` @`3cb0cd3` 617 项）。上游 oracle 为 go1.27.3 从只读参考快照的临时副本构建，二进制不签入仓库。CLI AOT 由 GitHub Actions 的 `M1 CLI NativeAOT smoke` 工作流派发；最新成功 run 为 `51671182857`（`b0995b3`，Windows/Linux x64 success，[证据](evidence/aot-m3m4-b0995b3/summary.md)；历史 `51631027362` @`88cfd13`、`51607268171` @`28ef5f1`），覆盖 M3/M4 本地路径的短时无损 loopback，不含上游 streams、HARQ 丢包、性能或产品服务。历史 `51485260649`、`51598277640` 不覆盖新增子命令。该工作流不跑长稳或基准。
