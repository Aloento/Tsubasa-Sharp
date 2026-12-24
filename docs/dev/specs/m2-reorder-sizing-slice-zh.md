# M2 重排缓冲与包长窗口切片（实现说明）

- 日期：2026-12-24（Europe/Paris）
- 仓库基线：`e430cdf` 的工作树（本切片未提交；任务起始 HEAD 为 `bbf5198`，期间主线已推进）
- 上游只读参考：`C:/CaChe/tsubasa-ref`，commit `808c8d6`
- 实现与证据：重排缓冲已接入 CLI 接收路径并通过单测/本地回环互通；包长组件是已测试的独立库，尚未接线。

## 1. 交付范围与状态

| 项 | 状态 | 位置 |
|---|---|---|
| 接收侧重排缓冲 | 已实现、已测试 | `src/TsubasaSharp.Protocol/ReorderBuffer.cs` |
| CLI 重排开关与接收/释放集成 | 已实现、已测试、已跑 loopback 互通 | `src/TsubasaSharp.Cli/ReorderConfig.cs`、`CommandLine.cs`、`TunnelDatagram.cs`、`ClientRuntime.cs`、`ServerPeer.cs`、`ServerRuntime.cs`、`Program.cs` |
| 包长计划 `Window/Params/Policy/Chunk` | 已实现、已测试、未接线 | `src/TsubasaSharp.Protocol/PacketSizing.cs` |
| PROBEREQ/PROBE/SIZES 二进制编解码 | 已实现、已测试、未接线 | `src/TsubasaSharp.Protocol/SizeProbeCodec.cs` |
| 粗粒度窗口发现/加宽状态机 | 已实现、已测试、未接线 | `src/TsubasaSharp.Protocol/SizeDiscovery.cs` |
| 自适应冗余、数据面批处理/缓冲池 | **未实现**，未纳入本切片 | — |

本切片不改线格式、不改变未显式开启 `--reorder` 时的旧行为。`capabilities` 仍为 0，重排与包长策略没有协商位。

## 2. 重排缓冲（与上游 `internal/reorder` 对齐）

### 2.1 重排的序列号是 inner datagram stream 的 seq

- 上游 `link.buildInners` 用 `sendSeq.Add(1) - 1` 给**每个应用数据报**分配一个从 0 开始的 32 位 seq；同一数据报拆成多个 FRAG 时，所有分片使用同一个 seq（`frame.BuildFrag(..., seq, ...)`），DATA 帧也带同一个 seq。
- 接收端 `link.routeData`：DATA 直接产生 `EventData{Seq: f.Seq}`；FRAG 先重组成完整消息，完成时使用**完成该消息的最后一个 FRAG 的 `f.Seq`** 产生事件（上游 `link.go` `routeData`）。
- FEC 只包住 inner 帧（`FECDATA/FECREPAIR`）；解出源符号或重建 inner 帧后，帧上原有的 DATA/FRAG `seq` 不变。它不是外层 wire frame counter，不是 FEC generation/source index，也不是分片序号。
- 我方 `TunnelDatagramReceiver.RouteInner` 按同一语义路由：DATA 直接取 `frame.Seq`；FRAG 仅在 `FragmentReassembler.TryPush` 完成后，用完成重组的那一帧 `frame.Seq` 进入重排；外层 FEC 直接交付或恢复的 inner 帧都走这里。

### 2.2 API 与状态

`ReorderBuffer(uint start, int depth, TimeSpan hold)`，默认/CLI 的 `start=0`：

- `int Capacity`：ring 槽数，为不小于 `depth` 的 2 的幂；下限 8。本实现额外把 `depth > 1<<20` 作为参数错误（上游无此上限）；`hold < 1ms` 抬到 1ms。
- `int Pending`：当前被扣住的完整数据报数量（对齐上游 `held`）。
- `TimeSpan Deadline`：`Pending==0` 时为零；否则为 `since + hold`，其中 `since` 是当前被扣住数据报中最早到达时刻。它对应上游 `Deadline()`。
- `Push(uint seq, byte[] payload, TimeSpan now, Action<byte[]> emit)` 或 `List<byte[]> output` 重载。`now` 是调用方时钟的相对时间；调用 `Release(now, ...)` 推进。
- `AcceptLate(TimeSpan window)`、`Reset()`。
- 非线程安全；CLI 在 `_deliveryGate` 锁内调用，测试也串行调用。

内部状态与上游一致：`head`（下一个要交付的 seq）、`ring`/`mask`、`held`、`span`（已填槽位位于 `[head, head+span)`）、`since`、`hold`、`late`、`skipped` 与 `skipOrder`。所有比较都用 32 位无符号差值 `d = seq - head` 与 `(int)d < 0`（等价于 `(int32)(seq-head)<0`），因此跨 `0xFFFFFFFF -> 0` 的比较与“前方/后方”语义按模 2^32 处理；`head+span` 等运算也在 `uint` 上回绕。

### 2.3 Push / Release / skipTo 规则

`Push(seq, payload, now)`：

1. `seq == head`：立即 `emit(payload)`，`head++`，若 `span>0` 则 `span--`，再 `retire`。
2. `seq` 在 head 之后半区且 `d >= Capacity`：调用 `skipTo(seq - Capacity + 1, now)`，然后递归按新 `head` 重新走 `Push`。这使超远跳号时先给中间已到数据让路，不丢当前报文。
3. 其余 `seq` 在 head 前方且能入 ring：若对应槽已满（已扣住的重复包）忽略；否则存入 `(payload, now, full=true)`，`held++`；`held` 原来为 0 时 `since=now`；`span=max(span,d+1)`。
4. `seq` 在 head 后方：只有它正好在 `skipped` 记录中才可能交付——先从 `skipped` 删除（无论是否超时，至多交付一次），若 `now - at <= late` 才 `emit(payload)`；否则（旧包、已交付重复、已过 late 窗口）丢弃。默认 `late=0` 时不会记录被跳过的 seq，所以头后数据全部丢弃。

`Release(now)`：当 `held>0 && now - since >= hold` 时循环——从 `head` 起找第一个 `full` 的槽，调用 `skipTo(first, now)`；直到不满足条件。它不依赖绝对时钟，因此可用任意单调时间参数确定性测试。

`skipTo(to, now)`（`to` 必须在前方）：

- `walk = min(to - head, span)`；只扫描 span 内槽位。对每个 `head+i` 的已填槽，记录从 `gap` 到该槽 seq 的空洞（`noteSkipped`），交付该槽 payload 并清槽、`held--`，`gap=seq+1`；未填槽只累计空洞。
- 扫描后记录剩余空洞 `[gap, to)`；`span -= walk`；`head = to`；调用 `retire`。

`retire`：只要 `span>0` 且 `head` 槽已满就按序交付、清槽、`held--`、`head++`、`span--`。`held==0` 时把 `span` 与 `since` 清零；否则重新遍历 `[head, head+span)` 中已填槽，取最早到达时间作为新的 `since`（让 head 等待从最老被扣报文的到达时刻起算）。

`noteSkipped(from,to,now)` 仅在 `late>0` 时记录：

- 把 `[from,to)` 每个 seq 标记为 `skipped[seq]=now` 并追加到 `skipOrder`；
- 本次记录总长度截到最近 `4*Capacity` 个；
- 从 `skipOrder` 头部删除已不在 `skipped`、超出 `4*Capacity` 或 `now-at > late` 的旧记录；
- 因此 skipped 历史有界，且超出 late 窗口的旧包即使后来到达也不会交付。

`AcceptLate(window)`：设置 `late`；若 `window <= 0` 立即清空 `skipped`/`skipOrder`（默认值即 0）。`Reset()` 回到 `start`，清空 ring、`held/span/since` 与 skipped 历史，保留 start/depth/hold/`late` 设置；用于上层 session 重新握手、seq 空间重新从 0 开始时。CLI 目前每会话只建立一次握手，没有调用 Reset 的重握手路径，Reset 由库单测覆盖。

### 2.4 CLI 开关与数据面接线

所有开口只在 `tunnel`/`client`/`server` 模式可用（relay/socks5 传 `--reorder*` 报 `CommandLineException`）；未给任何 reorder 参数时 `RunOptions.Reorder == null`，接收器仍是旧路径（到达即交付）。

| 参数 | 语义 | 范围/默认 |
|---|---|---|
| `--reorder` | 打开重排 | depth=256, hold=40ms, late=1000ms |
| `--reorder=DEPTH` | 打开并设 ring depth | 1..1048576，按 2 的幂向上取整，最少 8 |
| `--reorder=Nms` | 打开并设 hold | 1..60000ms（末尾 `ms` 视为毫秒） |
| `--reorder-depth N` | 打开并设 depth | 同上 |
| `--reorder-hold MS` | 打开并设 hold；可带 `ms` 后缀 | 1..60000ms |
| `--reorder-late MS` | 打开并设 late 窗口 | 0..600000ms；0 表示不接收迟到数据 |

任一调参参数都会自动开启重排；显式默认组合与 `--reorder` 一致。ready 日志带 `reorder=off` 或 `reorder=on depth=256 hold=40ms late=1000ms`。

接收路径顺序：

1. wire 数据报解密、帧解析后，外层 FEC 源符号/恢复符号先还原成 inner 帧，直接 inner 帧也一起进入 `TunnelDatagramReceiver.Accept`；
2. `RouteInner` 完成 DATA 直取或 FRAG 重组；
3. `RoutePayload` 在重排开启时调用 `ReorderBuffer.Push(seq,payload,now,...)`，随后按当次事件调用 `Release(now,...)`；关闭时直接追加到收到的 payload 列表（原行为）；
4. 到达路径和定时释放共享同一把 `_deliveryGate`：
   - client：`ReceiveLoop` 在锁内执行接收器 `Accept`→向 app socket 发送→取出待答 NACK；`ReleaseLoop` 在锁内 `ReleaseDue`→向 app socket 发送，随后锁外回复 NACK/日志；
   - server：`HandleWireDatagram` 在锁内 `Accept`→`ForwardToUpstream`→取待答 NACK；`ReorderLoopAsync` 在锁内 `ReleaseDue`→转发，随后锁外答 NACK/日志；
5. 定时器周期 `clamp(hold/4, 1ms, 5ms)`；关闭重排时该循环无限等待，不改变旧会话生命周期。`TunnelDatagramReceiver` 还提供 `ReleaseDue(now)` 供测试注入时钟。

时间来源：接收器默认用 `Environment.TickCount64` 毫秒相对时间，构造参数可注入 `Func<TimeSpan>`；CLI 每次事件取同一个 `now`，不依赖墙钟跳变。

## 3. 包长计划（上游 `sizing` 的 C# 独立组件）

上游 `sizing` 是纯计算包，被 link 在构造出站 inner 帧时调用。本切片只移植纯计算与窗口状态跟踪，**没有**在任何 CLI/数据面路径中调用这些类型，也没有发送 PROBE/PROBEREQ 或广播 SIZES。

### 3.1 `PacketSizing.cs`：`Window / Policy / Params / Chunk`

- `SizePolicy`：`Auto=0`、`PadUp=1`、`Split=2`（与上游枚举数值一致）。
- `SizeWindow(int Lo,int Hi)`：`IsActive => Hi >= Lo && Hi > 0`；`Contains(wire) => IsActive && wire in [Lo,Hi]`。无窗口用默认 `(0,0)`。
- `SizingParams(int Overhead,int DataHeader,int FragHeader,int MaxWire,SizeWindow Window,SizePolicy Policy=Auto)`：`Wire(plain) = Overhead + plain`；`Validate()` 拒绝：`MaxWire > 65507`、`MaxWire <= Overhead + FragHeader`、以及活动窗口同时覆盖最低合法值与最高值（`Lo <= Overhead+FragHeader && Hi >= MaxWire`），异常为 `ArgumentException`。
- `SizingChunk(int Off,int Len,bool Frag,int PadTo)`：`Off` 是应用字节起点，`PadTo` 是最终 inner plaintext 长度（含头与零填充）。

`Plan(int appBytes)` 与上游 `Params.Plan` 一致（负数抛 `ArgumentOutOfRangeException`；不自动调用 `Validate`）：

1. `plain=DataHeader+appBytes`，`wire=Overhead+plain`。若 `wire<=MaxWire` 且不在窗口内，返回一个非 FRAG 的 DATA：`(Off=0,Len=appBytes,Frag=false,PadTo=plain)`。
2. 若在窗口内且 `wire<=MaxWire`：
   - `Split`：走 split；
   - `PadUp` 且窗口上方已无空间（`Hi+1>MaxWire`）：抛 `InvalidOperationException("pad-up impossible...")`；
   - 否则（`PadUp`，或 `Auto` 且窗口上方有空间）：一个 DATA，`PadTo=max(Hi+1-Overhead, plain)`，把线长垫到窗口上方；
   - `Auto` 且 `Hi+1>MaxWire`（窗口顶到 MTU）：走 split，保持在窗口下方。
3. `wire>MaxWire`：走 split（按 MTU 分片）。

split 目标线长：窗口活动且 `Hi<MaxWire` 时取 `MaxWire`（大块在窗口上方打包）；窗口触顶时取 `Lo-1`（躲到窗口下方）；无窗口取 `MaxWire`。每片应用容量 `perChunk = target - Overhead - FragHeader`；`<=0` 抛 `InvalidOperationException`。循环产出 FRAG 片，`PadTo=FragPadTo(FragHeader+n)`：若该片自然线长落入窗口且 `Hi+1<=MaxWire`，把 plaintext 垫到 `Hi+1-Overhead`，否则不垫。`appBytes==0` 产出单个空 FRAG（同样按规则垫）。

默认常量：`PacketSizing.MaxUdpPayload=65507`、`DefaultMaxWire=1452`、`DefaultOverhead=28`、`CanonicalWindow=(312,532)`（对应 IP total [340,560] 去 28 B 头，上游 qbreak 用例）。

### 3.2 `SizeProbeCodec.cs`：PROBEREQ / PROBE / SIZES 字段

只处理未封装的 inner plaintext（type 字节 + 字段 + 零填充）；AEAD 封装与帧 flags/trailer 仍由 `TunnelFrameCodec` 负责。整数均为大端。

| 帧/字段 | 布局 | 约束 |
|---|---|---|
| PROBEREQ (type `0x04`) | `type u8 | gen u32 | n u8 | n × (size u16, count u8) | zero pad` | `n<=255`；`BuildProbeRequest` 实际长度 `max(6+3n, padTo)`；解析至少 6 字节且 `6+3n<=len`，保留尾部 padding；`TryParseProbeRequest` 的 type 比较先 `& TunnelFrameCodec.TypeBits` |
| PROBE (type `0x05`) | `type u8 | gen u32 | size u16 | zero pad` | 头 7 字节；`BuildProbe` 实际长度 `max(7,padTo)`；解析至少 7 字节，保留尾部 padding；type 同样按 TypeBits 掩码比较 |
| SIZES 声明字段（对应上游 `frame.FieldShape`） | 完整 10 字节：`tag u8=0x11 | len u8=0x08 | version u16 | winLo u16 | winHi u16 | maxWire u16` | `EncodeShapeField` 把 Lo/Hi 限到 `0..65535`；`TryDecodeShapeField` 要求 tag/len 精确匹配且至少 10 字节，`consumed=10`，失败不产出字段。value 的第 2..7 字节是上游 `decodeFieldShape` 读取的 3 个 u16。 |

`SizeProbeSpec(ushort Size, byte Count)`、`SizeProbeRequest(uint Generation, SizeProbeSpec[] Specs)`、`SizeProbeFrame(uint Generation, ushort Size)`、`SizeShapeField(ushort Version, SizeWindow Window, ushort MaxWire)` 为对应的公开数据模型。

### 3.3 `SizeDiscovery.cs`：粗粒度窗口发现状态机（非完整 calib）

`SizeDiscoveryTracker(maxWire=1452, minWire=48, repeat=3)`：校验 `maxWire∈[1,65507]`、`minWire∈[1,maxWire]`、`repeat∈[1,255]`。常量/默认探测尺寸沿用上游 calib：`DefaultProbeSizes = [64,128,256,320,384,448,512,576,704,896,1152,1400]`，`DefaultRepeat=3`，`DefaultMinWire=48`，`DefaultMaxWire=1452`。

- `BuildRequest(sizes?, repeat?)`：按当前 `MaxWire` 把各尺寸夹到 `[MinWire,MaxWire]`，丢弃 `<=0`，去重并升序；空输入回退一个 `MinWire`；生成 `(ushort Size, byte Count)` 的 PROBEREQ specs。
- `ApplyOutcomes(outcomes)`：每项 `(WireSize, Requested, Arrived)`；校验 `Requested∈[1,255]`、`0<=Arrived<=Requested`，越界抛 `ArgumentOutOfRangeException`；尺寸在 `[MinWire,ConfiguredMaxWire]` 外的结果忽略；相同尺寸合并 arrival。**至少 1 个到达即 pass**（与上游 coarse 一致），不要求全部重复探测到达。
- 若所有被报告尺寸都 pass：`Window` 清为无窗口（加宽）；只有配置上限本身也被探测且 pass 时，才把此前降过的 `MaxWire` 恢复到 `ConfiguredMaxWire`。返回是否改变。
- 否则从低到高找第一个 `pass -> fail` 边：`lo = lastPass+1`；`hi = 连续 fail 段最后一个失败尺寸`，若失败延续到最高探测尺寸则 `hi=ConfiguredMaxWire`；建 `Window(lo,hi)`。没有 `pass->fail` 的轮次视作不确定，不改状态（保守）。
- 若配置上限本次 fail，且存在严格高于新窗口 `Hi` 的 pass 尺寸，则把 `MaxWire` 降为最高的那个 pass 尺寸（夹在 `[MinWire,ConfiguredMaxWire]`，不高于配置上限）；若之后上限探针通过则恢复。`BuildRequest` 后续随之夹紧尺寸。

明确差异：这不是完整 `internal/calib.Calibrator`。没有 RoundTimeout/Interval/随机抖动、`maxAsk=16` 重试预算、canary、二分上下沿、统计 pass/drop 判定或 PMTU 的 `discoverMTU`；只对给定的一轮粗粒度结果做保守收窄/加宽，不能声称与上游校准器的最终窗口逐字节等价。

### 3.4 关于“3x/MTU 限制”

对上游 `sizing/`、`internal/calib`、`internal/frame`、`link/fields.go` 与现有规范检索后，**没有**发现把探测尺寸或窗口放大 3 倍的限制/规则；“3×”只在上游 look 的 QUIC 反放大说明中出现，与本切片无关。实际可对齐的限制是：`Repeat` 默认 3（每尺寸探测次数，1..255）、链路默认 `MaxWire=1452`（PMTU 上限）、UDP payload 硬上限 65507、窗口与奇数/边界尺寸均按 `MaxWire` 约束。本实现没有凭空添加 3× 规则。

## 4. 验证摘要与限制

- 重排及 CLI/编解码/窗口单测：`ReorderBufferTests` 15 条、`CliReorderIntegrationTests` 4 条、`CliReorderOptionTests` 10 条、`PacketSizingTests` 13 条、`SizeProbeCodecTests` 7 条、`SizeDiscoveryTests` 7 条（共 56 条；`Protocol.Tests` 由 65 增至 121）。
- Release CLI 构建 0 warning / 0 error；`TsubasaSharp.slnx` 全量测试 **253 通过、0 失败**（旧 197 + 新增 56）。
- loopback 重排互通（我方 CLI 与上游预构建二进制，FEC/HARQ 同时开启，代理显式注入 1,2,0）：5 个场景、30 条断言全过；开启重排为 [0,1,2]，默认关闭基线为 [1,2,0]。证据与限制见 [m2-reorder-evidence.md](../evidence/m2-reorder-evidence.md)、[m2-sizing-evidence.md](../evidence/m2-sizing-evidence.md)。
- 未覆盖/未交付：sizing 库未接 CLI/数据面（不发送探测、不协商/广播 SIZES、不根据结果改变出站包长）；重排 CLI 默认关闭，无协商且当前没有调用 `Reset()` 的重握手流程；端到端只覆盖 3 包单方向回环，未覆盖 ring 溢出、AcceptLate、hold 释放、modulo 回绕或 Reset（由单测覆盖）；自适应冗余、数据面批处理/缓冲池未实现；未对完整上游 calib 做差分测试。
