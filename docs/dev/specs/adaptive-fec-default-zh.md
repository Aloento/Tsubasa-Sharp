# 自适应默认策略（分批 PROBE → 单向锁存 FEC/HARQ → 对端跟随）— M2 切片

> 状态：已实现并进入 CLI 默认路径；公开链路实测结果另见 `docs/dev/benchmarks/adaptive-default-v22-zh.md`。本切片只针对 plain v2 UDP（无 `--obfs`、无 `--reorder`、未显式指定固定 FEC/HARQ）；**不等于 M2/G1/G4/G5 通过**，也不代表上游 streams 协议。

## 1. 背景与决策

2026-12-24 的 v19 公开实测显示没有单一静态 FEC 配置能同时照顾三种中国高丢包路径与无损路径：静态 FEC/HARQ 在 E1–E2 无损链路上增加 50% 线速开销导致明显回退；CN–NL 受益于静态 FEC8 无 HARQ，而 CN–HK/CN–E1 在不同轮次的最佳 repairs 与 HARQ 选择不同。因此 2026-12-25 起产品默认改为“先基础后按需保护”：默认不改变线格式；用本地周期的小型探针判定丢包；只有在连续会话首次触发阈值后才启用现有 outer FEC（generation=16、repairs=8、HARQ on）。

用户进一步要求不能来回抖动：**一旦切到 FEC/HARQ，即单向上锁并停止本端自适应检测**，不自动退回 basic。这是本实现的明确约束，不是未来才考虑的事项。

## 2. 模式选择与兼容性

| CLI 参数 | 行为 |
|---|---|
| 无 FEC 参数（`client` / `server`） | 默认自适应：先 basic，必要时一次性切到 FEC/HARQ |
| `--basic` | 固定基础模式，不发自适应探测，不切换；用于确定性旧互通/故障测试 |
| `--fec` / `--fec=N` / `--fec-repairs N` / `--fec-gen N` / `--harq` | 固定模式，由显式参数决定，自适应关闭（包括 `--fec-repairs 0` 表示不保护） |
| `relay` / `socks5` | 非 `client`/`server`，不受此默认影响 |

能力位仍为 `0x0`（纯 v2 baseline）。控制帧是 v2 既有 `PROBEREQ(0x04)` / `PROBE(0x05)` 与 `SIZES(0x11)` 字段的发送/统计子集；只用于探测路径交付，不启用 PMTU 二分、不发送 `SIZES`、不声称与上游自适应探测状态机完全等价。上游 peer 可以回答或忽略这些 authenticated 帧，显式固定模式互通脚本不受默认变化影响。

## 3. 探针与判定

- 每个方向独立运行；client 与 server 的 egress sender 各有一个监控器。
- 初始等待 1 秒；每轮发 1 个 `PROBEREQ(gen, [(128, 16)])`，本端记 expected=16，响应超时 1000 ms（跨洋往返数百毫秒时留出余量）。探针是 128 字节线上长度的加密 PROBE（含 tunnel DATA overhead 与 padding）。
- 对端收到请求后以最多 64 个响应帧合作回答；**响应分 4 帧一批、每 50 ms 一批**发送，而不是瞬间发 16 帧。早期实现一次性发完，实测在干净路径上也出现 4/16 回复的微突发丢包并误触发。现按 16 个回复分 4 个 Tick 发完（约 150 ms），本端只接收与本轮 generation 相符的 PROBE 计数。
- 超时后：
  - `replies == 0`：无法判定是请求丢失还是回程全丢，视为不结论；200 ms 后可再测，不触发切换。
  - `1..16`：若 `replies * 100 < 16 * 80`（即少于 12/16，交付率 <80%）则触发；否则保持 basic，下一次间隔 1 秒。
- 12/16=75% 触发；13/16=81.25% 保持；0 不触发；测试覆盖三项。
- 触发调用 `TunnelDatagramSender.EnableAdaptiveFec()`：在 sender 锁内建立 gen=16、repairs=8、HARQ on 的 `OuterFecSender`，FEC 字段配置在触发前/后按现行 FEC 字段语义随帧携带；首次触发是每会话每方向一次。
- 对端已保护时跟随：若认证后的接收路径见到任何 outer FEC 帧（`ReceivedFec` 置位，例如本端探测触发后开始发送 FEC，对端在下一 Tick 读到），且本端 sender 尚未切换，则立即用同一参数启用本端 sender（日志 `peer=on`），**不再等待自己的下一轮探针**。这使回声/反向业务也得到保护，而不是只保护检测到丢包的单向。
- 触发后：`_enabled=true`，`Triggers` 不再增加；`Tick` 对已锁存的监控器只继续排空/丢弃探测回复并配合回答对端仍发来的 `PROBEREQ`，**不再发起本端新 probe 轮次**；`CurrentGeneration` 固定。不会调用任何关闭 FEC/HARQ 的路径。
- 仅影响之后发送的应用数据；触发前已经发送的 basic 帧无需重写；FEC sender 与 receiver 使用现有 session/重放/认证，未新增握手或能力协商。

## 4. 触发后的数据面与并发

- 未触发：保持 M0/M1 的零分配 DATA/FRAG 快路（`SendDirect` / `AcceptFast`），不增加堆分配或每包加密层。
- 触发后：sender `Send` 走既有 `OuterFecSender` 包装（固定 repairs=8、gen=16，不改变应用包有效载荷上限），再由 `FlushLoopAsync` 每 20 ms 输出修复；receiver 使用支持 outer FEC 的既有路径解码并恢复。
- 曾试验把触发后的受保护帧缩小到 1056 字节（commit `90ed400`）以避开大包丢包；它把 1100B 应用数据切成两个源符号，使每代只容纳 8 个应用包却仍发 8 个修复（约 3 倍线速），公开实测 CN–HK 降到 0.3168 Mbit/s、丢包 90.46%。该试验已由 `f6671e5` 回滚，不属于最终策略。
- HARQ/NACK 路径随 `--adaptive` 常驻：NACK 回复在快路分支也会被取出、交给 `AnswerNack`，不会因初始 basic 路径丢弃。
- 无 `--basic` 且无显式 FEC 时，即使当前尚未触发，flush 循环也保持到取消，以便首次切换后接管。
- 监控器 Tick 与 flush 独立异步周期；会话生命周期仍由既有的 sender/flusher/receiver/probing 任务集合管理。

## 5. 手测与自动化证据

- 回归测试：`tests/TsubasaSharp.Protocol.Tests/CliAdaptiveFecTests.cs` 9 个执行案例（7 个 Fact + 1 个两行 Theory），覆盖默认/`--basic`/显式 FEC/非法参数、阈值边界、回答对端探针、无回复不误触发、flush 生命周期、探针响应按 4 帧/50 ms 分批、对端 FEC 触发本端 sender、以及单向上锁：模拟 144,000 个 50 ms Tick（两小时）并注入旧 generation 的健康回复，断言 FEC/HARQ 保持开、Triggers=1、CompletedRounds 不增、ProbeReplies 不增、无新探测 wire，之后 1100B 仍输出 FECDATA+FECREPAIR。
- 完整 Release 构建/测试计数与日志见 [自适应证据](../evidence/adaptive-default-v22/summary.md) 与最终报告；任何最终计数以该证据为准。
- 真实回环脚本 `scripts/bench/adaptive-loopback-smoke.py`：无损时双方 16/16 保持 basic、Triggers=0；30% 注入丢包下两方向各 10/16 触发，输出 `fec=gen=16,repairs=8 harq=on`，应用回显继续成功。
- 公开六链路三轮交替实测：见 `docs/dev/benchmarks/adaptive-default-v22-zh.md`（最终汇总与未过门槛如实写在该报告）。

## 6. 限制与未通过门槛

- 触发阈值是固定 80%、16 个 128B 小探针；不测量可用带宽/MTU 窗口，样本小且无 EWMA。虽然响应已分批以降低微突发，仍可能受真实时变路径影响；触发后一次性上锁意味着路径恢复后不会退回基础模式，这是用户要求的防抖动行为，不是最优带宽策略。
- FEC8/HARQ 会增加线速和 CPU；一个方向触发后通过对端跟随使两方向都保护，可能在单向丢包且回程干净时给回程增加不必要开销。CPU 秒数不因本策略下降；公开延迟/CPU 与通过的 goodput 门槛分别列在报告中。
- 这些额外测试与验证只针对 plain v2 UDP 自适应默认；未达到“六条全部不低于上游”时 G1 仍未通过，也不能据此宣称 G4/G5/G6 通过。
- 本策略不改变 M0–M5 其余未完成项：UDP 批量 pps、产品服务/TUN NativeAOT 集成、上游 streams、Look/padding、FakeTcp 生产接入等仍未过各自门槛。
- `TsubasaSharp.Client.Core` 的 M6 profile 持久化/设置页只是早期配置壳层，未控制 CLI 运行默认；其 `china-lossy-v1` 是历史静态候选，不能当作本自适应默认已通过实测的证据。
