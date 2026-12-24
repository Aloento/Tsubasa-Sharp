
> **2026-12-24 v19 更新（最新；下文 v12–v14 的测试/CI 数字为历史）**：v19 未新增 M5 功能；共享 Crypto 改为 AWS-LC（`7d87540`，库级矩阵 run `51664077736`，[ADR](adr/native-aead-matrix.md)），基础 UDP fast path `2fbbc03` 仅受限模式，自动包长实验已回滚。当前 HEAD `eef41c1`，本地 Release **638 passed**（其中 FakeTcp 83），构建 0 警告/错误；v19 全量 CI run `51678599292`（`eef41c1`）success，最近已确认 v14 历史 CI **`51646942315`**（`3cb0cd3`，617 项）Windows/Ubuntu success（[记录](evidence/v13-ci-root-3cb0cd3.json)）。CLI NativeAOT 最新 run `51671182857`（`b0995b3`）覆盖基线/FEC 与 TSMS/1/obfs 短时无损回环（[摘要](evidence/aot-m3m4-b0995b3/summary.md)），**不含 M5 FakeTcp**。M5 的 Carrier/FakeTcp 仍为切片，可靠状态机未接生产；**G2/L4/G7/G8 未通过，G0/G1/G3/G4/G5/G6/G11 仍未通过**。v19 公开链路正式报告待归档。
# Tsubasa-Sharp M5 报告：Carrier 自动选择决策表、FakeTcp 首片与 v14 加固

> **v14 加固更新（历史快照）**：新增独立可选 `ReliableTcpEndpoint`/`ReliableTcpOptions`（有界缓存、逐段 RTO 重传、累计 ACK、有界乱序重组与去重、SYN 重试、双向 FIN 优雅关闭、RST），旧 `Endpoint`/KAT/raw API 未改。新增 21 项测试后 FakeTcp **83/83**、全量本地 Release **617/617** 通过（0 警告/0 错误）；16 流并发丢包仿真全部完成。E1 Linux x64 真实 raw socket loopback：4 并发流×8 datagram（32 个/17,099 B），harness 在 `OnPacket` 前注入 12 个 SYN-ACK/第三握手 ACK/首数据丢失，全部逐字节恢复、FIN 关闭且缓冲清空（客户端重传 8、服务端重复/乱序受控），运行后 iptables/nft/临时目录/进程恢复。规范见 [m5-faketcp-hardening-zh.md](specs/m5-faketcp-hardening-zh.md)，方法/清理见 [hardening.md](benchmarks/m5-faketcp/hardening.md)，原始日志与 E1 复核见 [加固证据](evidence/m5-faketcp-hardening/README.md)。**限制：独立状态机未接入生产 `FakeTcpConnection`/Listener/CLI；只测 loopback + harness 级丢包，无内核 netem、跨主机、上游互通、拥塞控制、吞吐、长稳或 NativeAOT；M5/G2/L4/G7/G8 仍未通过。** 干净单根提交 `3cb0cd3` 的 CI run `51646942315` 已在 Windows/Ubuntu 成功；证据 [CI 记录](evidence/v13-ci-root-3cb0cd3.json)。另见 v13 [公网链路实测报告](benchmarks/public-links-v13/README.md)（六条公网链路，G2 未通过）与 [隐私清理](privacy-cleanup-zh.md)。

| 项 | 内容 |
| --- | --- |
| 日期 | 2026-12-24（Europe/Paris；v19 更新） |
| 状态 | **v19 当前：Carrier 纯决策表 45 测试；FakeTcp 基础首片 62 测试（`88cfd13`）与 v14 独立可靠状态机增至 83（`3cb0cd3`），E1 raw 自环 8/8、framed 单向互通 4/4 与加固丢包恢复证据已保存；可靠实现未接生产 `FakeTcpConnection`/CLI，Carrier 未接运行时，无拥塞控制/性能/AOT。TLS look/synGate/诱饵/TCP look-site 未实现；G2/L4/G7/G8 未通过，G0/G1/G3/G4/G5/G6/G11 仍未通过** |
| 设计基线 | [docs/PLAN.md](../PLAN.md) v0.4 + §0.1 实施进度；门槛未降低 |
| 代码提交 | `c507b8d`（Carrier）、`88cfd13`（FakeTcp 基础首片）、`3cb0cd3`（v14 ReliableTcpEndpoint 加固）；v19 共享运行时 `2fbbc03`、`7d87540`、`e45d355`，AOT 证据 `b0995b3`，当前 HEAD `eef41c1`；v19 全量 CI run `51678599292`（`eef41c1`）success |
| 最终 CI | **v19 全量 CI run `51678599292`（`eef41c1`）success**；最近已确认全量 CI run **`51646942315`**（`3cb0cd3`，Windows+Ubuntu success，617 项；[记录](evidence/v13-ci-root-3cb0cd3.json)）。历史 v12 `51631027395` @`88cfd13`（596 项）与其 AOT `51631027362` 为当时记录。最新 CLI AOT run **`51671182857`**（`b0995b3`，Windows+Linux x64，[摘要](evidence/aot-m3m4-b0995b3/summary.md)）仍不含 M5 FakeTcp。 |
| 上游参考（只读） | `C:/CaChe/tsubasa-ref` @ `808c8d6b231d4e1fc29f75843717d72ce63227ff`；oracle/KAT 源与上游行为对照，不在产品运行时 |
| 关联 | [Carrier 规范](specs/m5-auto-slice-zh.md) · [FakeTcp 规范](specs/m5-faketcp-slice-zh.md) · [Carrier 证据](evidence/m5-auto-slice/README.md) · [FakeTcp E1 证据](evidence/m5-faketcp-linux-raw/README.md) · [FakeTcp 基准摘要](benchmarks/m5-faketcp/summary.md) · [fake-TCP look ADR](adr/faketcp-look.md) · [QUIC 首飞 ADR](adr/quic-look-first-flight.md) · [M2 报告](m2-report.md) · [M3 报告](m3-report.md) · [M4 报告](m4-report.md) · [M0 报告](m0-report.md) · [基准方法](benchmarks/methodology.md) |

## 1. 结论

**已完成的首片：**

- **Carrier 自动载体选择决策表**（`TsubasaSharp.Carrier`，`c507b8d`）：按上游 `relay/autowire.go` 语义实现纯确定性函数 `f(span, better, worse, took, carrying, lossy, silent, probeUp)`；**45/45 Release 测试通过**，其中上游 oracle **23 场景 / 973 操作**、41 条数学性质向量，KAT/oracle 重生成核对通过。证据：[规范](specs/m5-auto-slice-zh.md)、[证据说明](evidence/m5-auto-slice/README.md)、测试日志、重生成检查。
- **FakeTcp 首片（历史，`88cfd13`）**（`TsubasaSharp.FakeTcp`，`88cfd13`）：18 个 C# 文件、无新增 NuGet、AOT/trim 分析器；含 IPv4/TCP 包 codec+校验和、SYN/SYN-ACK/ACK/PSH|ACK/RST 最小端点状态机（窗口字/选项，无重传）、Linux x64 raw socket+cBPF、Listener/Dial/Connection、PeerTable 与仅清理自有规则的 `RstDropRule`。**62/62 portable Release 测试通过**（PacketCodecTests 13 + EndpointTests 27 + KatTests 7 + LinuxSupportTests 15）。KAT 对照上游 `808c8d6`（34 internet/8 TCP/8 UDP 校验和、6 包往返、8 场景/69 步、2 窗口向量×3 相位），向量文件 SHA-256 `3440d93f96a8e1396b2e884667c414d4b11b0f071392073051ffae4feaac05b6`。证据：[规范](specs/m5-faketcp-slice-zh.md)、[基准摘要](benchmarks/m5-faketcp/summary.md)、portable 测试日志。
- **v14 可靠性加固（`3cb0cd3`，独立状态机）**：新增 `ReliableTcpEndpoint`/`ReliableTcpOptions`（有界发送/接收/交付/发件队列、逐段 RTO 指数退避、累计 ACK、有界乱序重组/去重、SYN 重试、双向 FIN 关闭、RST），旧 `Endpoint`/KAT/raw API 未改。新增 21 项测试，FakeTcp **83/83**、全量当时 617 项通过；16 流并发丢包仿真全部完成（重传 427）。E1 Linux x64 raw loopback 4 并发流×8 datagram（32 个/17,099 B），harness 在 `OnPacket` 前注入 12 次 SYN-ACK/第三握手 ACK/首数据丢失，全部逐字节恢复并 FIN 关闭、缓冲清空，RTO 100→400 ms；运行后规则/目录/进程恢复。证据：[加固规范](specs/m5-faketcp-hardening-zh.md)、[方法](benchmarks/m5-faketcp/hardening.md)、[加固证据](evidence/m5-faketcp-hardening/README.md)。
- **E1 真实 raw 自环（8/8）**：Linux x64 上真实 `FakeTcpListener`+`FakeTcpConnection` 环回单进程单流；载荷 **1/37/137/1200/1400/1460/8192/65495 B** 全部逐字节回显，`SELF-ECHO PASS payload_count=8 listener_echoed=8 cleanup=ok`。见 `self-echo-pass.log`。
- **E1 上游 Go fake-TCP CLI framed 互通（4/4，单向）**：C# client → 上游 fake-TCP server → UDP echo，E1 loopback 单流；载荷 **8/17/300/1150 B**，inner frame 15/24/307/1157 B、session wire 43/52/335/1185 B，全部 `equal=true`、`frame_error=None`、`status=Ok`；`dial state=Established`、`handshake-ok attempts=1 version=2 negotiated=0x0`、`UPSTREAM INTEROP PASS payload_count=4`、`HARNESS_EXIT=0`。退出清理后 `/tmp/tsubasa-m5-framed` 不存在、iptables OUTPUT 回基线、无相关进程（见 framed 日志末尾的 cleanup verification）。另见早期自环的 清理核验。
- **当前构建、测试与 CI（v19，`fc8c402`）**：Release 全解构建 **0 警告 / 0 错误**；本地 **638 passed / 0 failed / 0 skipped**（Crypto 51 + Protocol 132 + Socks5 44 + Streams 26 + Obfs 24 + Config 94 + Look 117 + UpstreamStreams 22 + Carrier 45 + FakeTcp 83）。v19 全量 CI run `51678599292`（`eef41c1`）success；最近已确认全量 CI run **`51646942315`**（`3cb0cd3`，617 项）在 Windows+Ubuntu 成功；最新 CLI AOT run **`51671182857`**（`b0995b3`，[摘要](evidence/aot-m3m4-b0995b3/summary.md)）覆盖基线/FEC、TSMS/1 relay/socks5、obfs，仍不包含 M5 FakeTcp。本地/CI 单测不运行 E1 harness；E1 功能证据独立记录。

**明确不能声称：**

- **M5 只是首片，不是完整 M5**：没有完整 TCP 语义、可靠性或流式数据面；没有真实载体切换、网络采样、指标接线或性能/长稳验证。**G8（自动选快）未通过；G2/L4/G7 均未通过。**
- **Carrier 只有纯函数决策表**：未接 CLI、网络、指标或时钟，没有实测切换/回退/迟滞耗时；45 测试只证明决策与上游 oracle 一致，不证明部署后选得更快。
- **FakeTcp 仍只是切片**：旧 `FakeTcpConnection`/Listener 仍是 Linux x64 最小 raw 路径（无重传/乱序重组/FIN/拥塞控制/多流性能），v14 的 `ReliableTcpEndpoint` 虽在独立类中实现有界队列、RTO 重传、累计 ACK、乱序重组/去重、SYN 重试、FIN、RST，但**未接入生产 `FakeTcpConnection`/Listener/CLI/上游互通**；仅 portable 仿真与 harness 级丢包，无内核 netem、跨主机/E2、真实拥塞控制、吞吐/CPU/分配/长稳/AOT，也没有 TLS look/抗探测验证。`RstDropRule` 仅 IPv4 OUTPUT 特定源端口，SIGKILL 可遗留规则，nft 回退仅经 fake runner 测试。
- **上游互通范围窄**：仅 C# client → 上游 fake-TCP server → UDP echo 的**单向** loopback 单流，无丢包/重传/FEC/HARQ/streams；未测上游 client 反向、我方 server 与上游 client、多流、E2 或吞吐。E1 原有失败日志保留为历史对照；未修改服务器配置，E1 临时目录已删除。
- **TLS look/诱饵均未实现**：M5 的 A–F（TLS record/ClientHello、分段握手/会话合成、`synGate`、TCP look-site、诱饵 TCP 栈、M5 接线）只在 [ADR](adr/faketcp-look.md) 中作为待实现设计；当前 FakeTcp 包本身是显式 fake-TCP 首片，不等于 TLS 外观或抗探测。**G6/G7/G11 仍未通过**，见 [M4 报告](m4-report.md)。
- **M0 G0 仍未全部通过**：UDP 批量 pps 一般性目标仍是负结果（[诊断](evidence/udp-io-batch-pps-diagnosis.md)），产品服务/TUN 集成 NativeAOT 与跨平台验证仍缺；Android 只有 CI 模拟器 debug-signed APK 壳层（[证据](evidence/android-shell-160c06c/summary.md)）。最新 CLI AOT `51671182857` 只覆盖基线/FEC/M3 TSMS+M4 obfs，不含 M5 FakeTcp 或上游 streams。v19 AWS-LC 仅库级矩阵，Android 库未打包；M2 的 G1/G4/G5 与 M3 G3 等仍未通过。

## 2. 实现范围

### 2.1 Carrier 自动选择决策表

- 模块：`src/TsubasaSharp.Carrier`，公开纯确定性选择器；无 I/O、无随机数、无内部可变状态。输入显式传入候选更快/更慢、探测时间、当前载体、lossy/silent/probeUp 等状态。
- 测试与 oracle：`Carrier.Tests` 45 项；oracle 在 `benchmarks/oracle-upstream/m5-auto/`，向量仓 `tests/TsubasaSharp.Carrier.Tests/Vectors/autowire-upstream-vectors.json`；与上游 `808c8d6` 行为对照 23 场景/973 操作，重生成一致性 PASS。未做 NativeAOT 发布/运行。
- 边界：未接入 CLI/网络采样/指标/时钟；没有实际切换、回退、测量或性能数字。**G8 未通过**。

### 2.2 FakeTcp 库与 Linux x64 raw 接入

| 组成部分 | 已实现 | 边界 |
| --- | --- | --- |
| 包与校验 | IPv4/TCP codec、TCP/UDP/internet checksum、与上游 34/8/8 校验和及 6 包往返 KAT | 仅 IPv4/TCP；无 IPv6/扩展选项 |
| 端点状态机 | SYN、SYN-ACK、ACK、PSH\|ACK、RST；窗口字/选项；对端表与端口复用约束 | 无重传、无乱序重组、无 FIN、无真实拥塞控制；重复/乱序会重交付、ACK 只前进 |
| Linux raw | E1 `IPPROTO_RAW`/raw socket + cBPF 过滤；`FakeTcpListener`/`FakeTcpConnection`；`ReceiveError` 与 Dial 快失败 | 仅 Linux x64（其他 OS 的 raw API 抛 PlatformNotSupported，portable codec 仍可测）；无多 peer/性能/长稳 |
| Listener/Dial/接收 | 单流 SYN/SYN-ACK/ACK 后数据回显；接收队列 `DropWrite`；PeerTable | 无 TCP 流控自适应/零窗口持续探测/多并发吞吐保证 |
| RstDropRule | iptables OUTPUT 仅本地源端口+RST+comment `tsubasa-faketcp-rst-drop`；nft 回退表 `tsubasa_faketcp_<port>`；退出清理自有规则 | SIGKILL 可能遗留；nft 分支仅 fake runner 单测，未在无 iptables 主机实测；不触碰无关规则 |
| AOT/trim | 分析器启用并通过编译 | FakeTcp 未做 NativeAOT publish/run；portable 测试运行在 CoreCLR |

### 2.3 关键实现修复（真实缺陷与 harness 问题分开）

1. **产品缺陷 `Libc.IP_HDRINCL`**：E1 首次 raw 运行定位到常量原写成 2（Windows 上 `IP_HDRINCL` 的值，在 Linux 是 `IP_TTL`），Linux 正确值应为 **3**。已修产品常量，并添加 ABI 常量回归测试；修复后自环 8/8。相关源/测试以 [E1 证据说明](evidence/m5-faketcp-linux-raw/README.md) 与 portable 日志 为准。
2. **仅 harness 的 framed 问题**：早先与上游尝试握手成功但不回显，根因是临时 harness 将原始应用字节直接交给 `Session.Send`，而上游 `link.DecodeOn` 期望 tunnel frame；保留的 旧失败日志 是历史对照。随后只在 `scripts/interop/m5-faketcp/Program.cs` 改用 `TunnelFrameCodec.BuildData` 封装 DATA 并解析回包，新增 [run-e1-framed-interop.ps1](../../scripts/interop/m5-faketcp/run-e1-framed-interop.ps1) 与 [remote-run-framed.sh](../../scripts/interop/m5-faketcp/remote-run-framed.sh)；**该修复不改变产品库，也不是产品缺陷修复**。最终 framed 运行 4/4 PASS，见 framed 日志。

### 2.4 证据定位与哈希

- 自环通过使用清理前发布包 `M5FakeTcpHarness` **42,933,518 B**，SHA-256 `fa0156b73b2e7fe6ef526d1819b57f9582ed5a6e22bb359ae7bc24ef59d155e6`；其后只移除临时 trace、补错误暴露与 ABI 测试，逻辑不变，最终源码 62/62 portable 测试通过。
- framed 互通使用最终源码重新发布包 **42,934,026 B**，SHA-256 `EE66127A3279BF0F73548A3D00F4720BAA673ABB81E1317909A87B436F4C954B`；上游 server 二进制来自只读 `808c8d6`，哈希与运行清理详见 [证据说明](evidence/m5-faketcp-linux-raw/README.md)。
- FakeTcp E1 验证只使用 `/tmp/tsubasa-m5-*` 临时文件，未触碰 E2；最终清理确认临时目录不存在、iptables/nft 回到基线、无相关进程（清理核验）。调试 trace/NO_BPF 日志未提交。

### 2.5 v14 可靠性加固：独立 `ReliableTcpEndpoint`（`3cb0cd3`）

- **实现**：新增独立可选 `ReliableTcpEndpoint`/`ReliableTcpOptions`，不改旧 `Endpoint`、KAT 与 raw API。包括有界发送/接收/交付/发件队列、逐段 RTO 指数退避、累计 ACK、有界乱序重组与去重、SYN 重试、双向 FIN 优雅关闭、RST；无新 NuGet，AOT/trim 分析器仍通过编译。详见 [加固规范](specs/m5-faketcp-hardening-zh.md)。
- **验证**：新增 21 项（含 `ReliableTcpTests`、`ReliableTcpConcurrencyTests`），FakeTcp **83/83**、当时全量 Release **617** 通过；16 流并发丢包仿真全部完成，重传计数 427。E1 Linux x64 真实 raw socket loopback：4 并发流×8 datagram（32 个/17,099 B），harness 在 `OnPacket` 前注入 12 次 SYN-ACK/第三握手 ACK/首数据丢失，全部逐字节恢复并 FIN 关闭、缓冲清空，客户端重传 8、服务端重复/乱序受控，RTO 100→400 ms；运行后 iptables/nft/临时目录/进程恢复。见 [加固方法](benchmarks/m5-faketcp/hardening.md)、[E1 证据](evidence/m5-faketcp-hardening/README.md)。
- **边界**：独立状态机**未接入生产 `FakeTcpConnection`/Listener/CLI/上游互通**；只是 portable 与 harness 级丢包，未用内核 netem，无跨主机、真实拥塞控制、吞吐/CPU/分配/长稳或 NativeAOT。TLS look、`synGate`、诱饵、TCP look-site 仍未实现，G2/L4/G7/G8 未通过。v19 没有新增 M5 代码；共享后端 AWS-LC、基础 UDP fast path 与自动包长回滚不改变此边界。

## 3. 门禁状态（诚实记账）

| 门禁/项目 | 状态 | 说明 |
| --- | --- | --- |
| 当前全量测试与 CI（v19，`fc8c402`） | 本地通过（638 项；FakeTcp 83） | Release 0 警告/错误；v19 全量 CI run `51678599292`（`eef41c1`）success，最近已确认全量 `51646942315` @`3cb0cd3` 617 项成功（[记录](evidence/v13-ci-root-3cb0cd3.json)）；`51631027395` @`88cfd13` 596 项为历史；CLI AOT `51671182857` @`b0995b3` 不含 M5 FakeTcp |
| M0 G0 | 未全部通过 | UDP batch pps 负结果、产品服务/TUN AOT 未验证、Android 壳层仍部分；v19 AWS-LC 为库级矩阵、Android 库未打包，基础 UDP fast path 不等于真实数据面 G5；M5 不改变 |
| G1/G4/G5 | 未通过 | M2 E2 正式基线仍为 1200 B 2000 pps 10 s：C# 73.20% 丢包/5.145 Mbit/s，Go 18.72%/15.604 Mbit/s；v12 候选否决/回滚，回滚默认态未重跑；v19 自动包长实验已完整回滚，无新的达标数据；[M2 报告](m2-report.md) §3.10–3.11 |
| G2/L4/G7/G8 | 未通过 | FakeTcp 有有限可靠状态机但未接生产；Carrier 未运行时接线；无性能/抗探测/切换实测；v19 公开链路正式报告待归档；[M2 报告](m2-report.md) §3.11 |
| G6/G7/G11 | 未通过 | TLS look/诱饵/padding 未实现；见 [M4 报告](m4-report.md)、[faketcp-look ADR](adr/faketcp-look.md) |
| 上游 fake-TCP 互通 | 仅限已声明单向场景 | C# client→上游 server→UDP echo 4/4；不代表反向、server 角色、跨主机或完整 M5 |

## 4. v12 同期 M2 收口摘要（不计入 M5）

- `e4373f3` 只保留产品队列回压修复：有界 512 `Wait`、接收等 `EnqueueAsync`、取消安全、完成返回 false，增加 `CliOutboundQueueTests` 3 项；修复静默淘汰数据缺陷，不修 E2 丢包。
- E2 专项诊断在 1200 B 回显（约每侧 4 分片/8000 wire frames/s）下观察到单物理核（2 SMT）CPU 饱和；4 MiB socket buffers 与 `TieredCompilation=false` 的候选因无稳定收益且增加延迟被否决并回滚，回滚后的最终默认态未重跑 E2，因此**不能引用候选或短 5 s 假阳性作为最终改善**。原始正式基线仍是 C# 丢包 73.20%/goodput 5.145 Mbit/s/CPU s/GB 1614.1；G1/G4/G5 不通过。详见 [M2 报告](m2-report.md) §3.10 与 [消融报告](benchmarks/m2-netem-baseline/diag-20261224/README.md)。

## 5. 下一步（不降门槛）

1. **M5 FakeTcp**：v14 已有独立 `ReliableTcpEndpoint` 的 RTO/累计 ACK/乱序去重/FIN/RST 与 harness 验证；仍需把它接入生产 `FakeTcpConnection`/Listener/CLI 与上游互通，补真实拥塞控制/流控、多流多 peer、跨主机/E2、内核 netem、吞吐/CPU/分配、长稳与 AOT；审慎处理遗留 RST 规则与其它 OS 的支持。
2. **M5 look/诱饵与接线**：按 [faketcp-look ADR](adr/faketcp-look.md) A–F 逐片实现 TLS record/ClientHello、分段握手/会话合成、`synGate`、TCP look-site、诱饵栈及 M5 接线；没有实现与验证前继续标记未通过。
3. **Carrier**：只有决策表测试通过；先接真实网络采样/指标/时钟，做实测切换/回退/恢复与边界测量，才能讨论 G8；不得把当前 45 项测试写成自动选快通过。v19 未改 Carrier。
4. **继承缺口**：M0 G0 的 UDP batch pps、产品服务/TUN AOT、桌面/Android CI 启动耗时与数据面 smoke、Android 真机/正式签名仍缺；M2 自适应冗余、数据面批量 I/O/缓冲池、完整包长发现与重排全接线未完成（v19 自动包长已否决回滚）；M3/M4 仍按各自报告限定；v19 原生 AEAD 仅库级矩阵，未重跑 AOT/性能/长稳。

## 6. 复现

```powershell
$env:DOTNET_CLI_TELEMETRY_OPTOUT='1'; $env:DOTNET_NOLOGO='1'
# 全解 Release 构建与测试（v19 本地 638 项；v19 全量 CI run `51678599292`（`eef41c1`）success，最近已确认历史 CI 为 51646942315 @3cb0cd3 617 项）
dotnet build TsubasaSharp.slnx -c Release --nologo
dotnet test TsubasaSharp.slnx -c Release --no-build --nologo

# Carrier：45 项决策表/oracle 测试
dotnet test tests/TsubasaSharp.Carrier.Tests/TsubasaSharp.Carrier.Tests.csproj -c Release --no-build --nologo

# FakeTcp：83 项 portable 测试（CoreCLR；旧基础 62 + v14 可靠状态机 21）
dotnet test tests/TsubasaSharp.FakeTcp.Tests/TsubasaSharp.FakeTcp.Tests.csproj -c Release --no-build --nologo

# E1 真实 raw framed 上游互通（需要 E1 SSH/root、Linux 发布工具与只读上游副本；脚本负责发布/上传/运行/清理）
pwsh -NoProfile -File scripts/interop/m5-faketcp/run-e1-framed-interop.ps1
```

脚本用法、E1 环境与自环详细命令以 [scripts/interop/m5-faketcp/README.md](../../scripts/interop/m5-faketcp/README.md)、[E1 证据说明](evidence/m5-faketcp-linux-raw/README.md) 与 [v14 加固证据](evidence/m5-faketcp-hardening/README.md) 为准；E1 执行需要授权，自环与 framed 运行不在 CI 中自动执行。当前 v19 本地测试 638 项、v19 全量 CI run `51678599292`（`eef41c1`）success；历史 v12 测试日志为 `v12-final-build.log`、`v12-final-tests.log`。上游只读源码与临时二进制不放入仓库。