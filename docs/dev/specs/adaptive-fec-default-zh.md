# 自适应默认策略（PROBE 到达计数 → 连续严重丢包 → 对端 sender 启用 FEC/HARQ）— M2 切片

> 状态：已实现并进入 `client`/`server` 的 CLI 默认路径（2026-12-25 按当前代码重新校对）。本切片只针对 plain v2 UDP（无 `--obfs`、无 `--reorder`、未显式指定固定 FEC/HARQ）；**不等于 M2/G1/G4/G5 通过**，也不代表上游 streams 协议。此前文档引用的 `adaptive-default-v22` 基准与证据文件并未归档，本页不再引用不存在的文件，也不能据此声称任何公开链路通过。

## 1. 背景与决策

v19 公开实测显示没有单一静态 FEC 配置能同时照顾高丢包路径与无损路径：静态 FEC/HARQ 在无损链路上增加 50% 线速开销，而不同高丢包路径的最佳 repairs/HARQ 也不同。因此默认策略改为“先基础，按需保护”：初始不改线格式，用带到达计数的成批探针判断单向丢包；连续两轮达到严重阈值后，请求**拥有该丢包方向出口的 peer** 启用 outer FEC（generation=16、repairs=8、HARQ on），并一次性锁存，不自动退回 basic。

防抖动约束：**本端一旦因本地测量严重丢包而发出请求，或收到 peer 请求而启用本端 sender，即停止本端自适应探测**；不会基于后续健康样本关闭 FEC/HARQ。对 peer 请求的探针回应仍会继续，以便对方完成自己的测量。

## 2. 模式选择与兼容性

| CLI 参数 | 行为 |
|---|---|
| 无 FEC 参数（`client` / `server`） | 默认自适应：先 basic，必要时切换；探针是本命令默认路径的一部分 |
| `--basic` | 固定基础模式，不发自适应探测，不切换；用于确定性旧互通/故障测试 |
| `--fec` / `--fec=N` / `--fec-repairs N` / `--fec-gen N` / `--harq` | 固定模式，由显式参数决定，自适应关闭（包括 `--fec-repairs 0` 表示不保护） |
| `relay` / `socks5` | 非 `client`/`server`，不受此默认影响 |

能力位仍为 `0x0`（纯 v2 baseline）。控制帧为 v2 既有 `PROBEREQ(0x04)` / `PROBE(0x05)` 与私有的认证 `AdaptiveFecSignal` 帧；不启用 PMTU 二分、不发送 `SIZES`，不声称与上游自适应探测状态机等价。旧 peer 的 PROBE 无到达计数字段时视为不结论，不会误触发。

## 3. 当前实现语义（与 `AdaptivePathMonitor.cs` 对照）

- 每个方向独立运行：client 与 server 各有 egress sender 的监控器。探针请求由本端 sender 发出，对端 responder 在 `Tick` 中消费并安排回复；**回复由收到请求的一方发出**，因此丢失回复测量的是“对端→本端”方向的交付。
- 初始等待 1 秒。每轮发 1 个携带 `(size=1135, count=16)` 的 `PROBEREQ`；`1135` 是 1100 B 应用帧（28 B outer + 7 B DATA header + 1100 B）的线上长度，响应填充到同一线上尺寸。响应超时 **1500 ms**。
- 对端针对请求最多安排 **64** 个响应帧，按 **1 帧 / 40 ms**（`ResponseBurstSize=1`、`DefaultResponseSpacingMs=40`）的节奏发出；每个 PROBE 携带该 generation 的请求到达计数（`ReceivedRequests`），本端只统计与当前 generation 匹配的回复。
- 超时后：
  - `replies == 0` 或 `peerRequestsReceived == 0`（包括只收到旧式无到达计数的 PROBE 回复）：不结论，清零严重连续计数，200 ms 后再试；不会触发。
  - `expected = peerRequestsReceived * 16`；`replies * 100 <= expected * 50` 即交付率 ≤50% 记为 severe。阈值边界：8/16 触发、9/16 保持 basic。
  - severe 计数达到 **2 个连续完整轮次**才请求保护；第一轮后 200 ms 下一轮，若中间一轮为 clean 则 streak 清零。持续 clean 时保持 basic，每轮间隔 1 秒。
  - 首次触发（本地检测方向）调用 `AdaptiveFecSignal` 认证帧并每 250 ms 重试，直到收到对端 FEC 帧（`ReceivedFec`）确认。**本端测量到回程丢包时不会直接启用本端 sender**；请求是发给 peer 的。
  - peer 收到自适应信号后设置 `PeerRequestedFec`；该侧监控器在自己的下一 Tick 调用本端 `sender.EnableAdaptiveFec()`，启用 gen=16/repairs=8/HARQ on，`Triggers++`，并同样进入锁存（`_probeStopped`）。所以两个方向最终都由各自出口的 sender 保护。
  - 本地启动新轮次前还要求 `!_sender.FecEnabled`；锁存或 sender 已被 FEC 包装后不再发本端新探测。`CompletedRounds` 只在完整超时轮次累加；`Triggers` 在请求发出或对端请求启用本端 sender 时各加一次。
- 触发后 `Tick` 继续排空/回应 peer 的 PROBE，不发起新本地探测；`FecTriggered` 保持 true。不存在基于干净样本的自动回退路径。

## 4. 触发后的数据面与生命周期

- 未触发：保持基础 UDP fast path；探测流量为额外小开销（16 个回复，单帧每 40 ms），不会在探测过程中启用 FEC。
- 触发后：被请求侧的 sender 用既有 `OuterFecSender` 包装（gen=16、repairs=8、HARQ on），在既有 flush 循环中输出修复帧；接收侧走支持 outer FEC 的既有解码/恢复路径。只影响触发后发送的应用数据，不重写已发送帧，不新增握手/能力协商。
- HARQ/NACK 路径随 `--adaptive` 常驻；快路分支也会取出并回答 NACK，不因初始 basic 而丢弃。
- 无 `--basic` 且无显式 FEC 时，即使尚未触发也保持 flush 循环直到取消，以便首次切换后接管。
- 早期 1056 B 小探针/修复试验导致每代约 3 倍线速并经实测变差，已经回滚；当前探针是 1135 B，不再沿用 128 B/80% 阈值设计。

## 5. 自动化测试与证据

- `tests/TsubasaSharp.Protocol.Tests/CliAdaptiveFecTests.cs` 当前为 **9 个 Fact + 1 个两行 InlineData Theory（共 11 个执行案例）**：`CommandLine_DefaultsToAdaptiveForTunnelCommands_AndBasicDisablesIt`、`ZeroRepliesAreInconclusive_ThenTwoSevereRoundsRequestPeerFecAndPeerProtectsItsOwnEgress`、`SevereReplyRatio_MustRepeatConsecutively`（8→触发/9→不触发）、`SingleSevereRoundFollowedByCleanDoesNotRequest`、`AfterRequest_LatchStopsOwnDetection_AndSignalsRetryUntilPeerFecConfirmed`、`PeerDirectionalSignal_EnablesOnlyThatPeersSender`、`LegacyProbeRepliesWithoutArrivalFeedback_AreInconclusive`、`AnswersPeerProbeRequest_WithSizedAuthenticatedRepliesCarryingRequestArrivalCount`、`AdaptiveFlushLoop_StaysPendingUntilCancellation`、`PacesPeerProbeRepliesToAvoidMicroburstLoss`。
- 测试覆盖默认/`--basic`/显式 FEC/非法参数、零回复不结论、连续阈值边界、单轮后 clean、锁存与信号重试确认、对端信号只启用该 peer sender、旧 peer 无到达计数、按尺寸回答并带到达计数、flush 取消，以及响应节奏（1 帧/40 ms）。
- 真实回环脚本 `scripts/bench/adaptive-loopback-smoke.py` 与本地运行记录仍可由维护者重新执行；仓库此前没有落盘的 `adaptive-default-v22` 汇总或公开六链路报告，**不得引用不存在的证据**。如后续完成可复现测量，应新建证据文件并明确门槛是否通过。

## 6. 限制与未通过门槛

- 固定阈值 50%、16 个 1135 B（1100 B 应用）探针、连续两轮且必须有到达计数；不测量可用带宽/MTU 窗口，样本小，没有 EWMA。初始探测本身有额外流量。
- 锁存后不会随路径恢复而退回 basic（防抖动要求），可能为恢复后的路径增加 FEC/HARQ 开销；对端请求与跟随可让两侧 sender 都受保护，单向丢包时可能给干净方向增加开销。
- 探针只针对 plain v2 UDP；未开启 obfs/reorder，非上游 streams，不改变 UDP 批量 pps、产品服务/TUN AOT、G1/G4/G5 或 G6/G7 的未通过状态。
- `TsubasaSharp.Client.Core` 的 `china-lossy-v1` profile 仍是早期静态配置候选；当前 UI 启动的 `socks5` 切片不使用 `client`/`server` 的 adaptive 默认，因此不能把它当作自适应默认已实际运行的证据。
