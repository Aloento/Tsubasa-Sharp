# M3 本地可靠流切片规范（TSMS/1，中文）

> **PROVISIONAL / 临时草案：本实现不是上游 streams 的兼容实现，也未通过 G3。**
> 本切片定义并实现了一个名为 **TSMS/1** 的本地试验性多路复用可靠字节流协议（`src/TsubasaSharp.Streams`）。
> 它与 `docs/dev/specs/streams-zh.md` 所描述的 Go/上游 streams 线格式、状态机、FEC/ACK 与拥塞控制**不兼容**，
> 不能接入上游 stream 端点做互操作。本文只描述当前代码实际实现，不代表稳定协议，也不构成 G3 验收声明。
> 日期：2026-12-24。范围：仅 `src/TsubasaSharp.Streams/**`、`tests/TsubasaSharp.Streams.Tests/**` 与本文件。

## 1. 范围

`TsubasaSharp.Streams` 是一个只依赖 BCL、启用 AOT/trim 分析器的类库（`net11.0`），提供：

- 在调用者注入的**不可靠数据报回调** `Action<ReadOnlyMemory<byte>> send` 之上的多路复用可靠双向字节流 `MuxStream : Stream`；
- 客户端/服务器角色（`StreamMuxRole`）；客户端使用奇数流 ID，服务器使用偶数流 ID，各自递增 2，不复用；
- `OpenAsync`、`AcceptStreamAsync`、可接受/拒绝远端 OPEN、半关闭、RESET、单流与整个 mux 的释放；
- 每流独立的分块序号空间、累计 ACK + 已释放序号 + SACK 范围、按块窗口与字节发送缓冲的背压、定时器重传与指数退避；
- 不负责加密、认证、FEC、拥塞控制、pacing、DNS、TCP dial、UDP datagram、CLI 接线或外层隧道帧封装。

调用者必须先通过 `AcceptStreamAsync` 取得远端 OPEN 的 `TargetHost`/`TargetPort`，由**上层**自行完成目标拨号与安全策略，再调用 `AcceptOpen()` 或 `RejectOpen(reason)`。库本身不拨号、不解析域名。

## 2. 公共 API 概览

- `StreamMux(Action<ReadOnlyMemory<byte>> send, StreamMuxOptions? options = null)`：构造时启动一个后台维护定时器；`send` 同步逐包调用并串行化，且不在 mux 状态锁内调用（允许同步重入）。
- `ValueTask<MuxStream> OpenAsync(string host, int port, CancellationToken ct = default)`：发出 OPEN，等待对端 `AcceptOpen()` 的 OPEN_ACK；拒绝、超时、取消或发送回调故障时失败。
- `ValueTask<MuxStream> AcceptStreamAsync(CancellationToken ct = default)`：按到达顺序返回一个待决策的远端流；重复 OPEN 只排队一次。
- `void ReceivePacket(ReadOnlySpan<byte> packet)`：喂入一个接收到的 TSMS 包；格式错误的输入不抛异常（设计契约）。可并发调用。
- `ValueTask DisposeAsync()`：停止定时器，使所有流/等待者失败，尽力发送 RESET(Disposed)，可重复调用。
- `MuxStream`：`Id`、`TargetHost`、`TargetPort`、`IsCompleted`、`Statistics`；`AcceptOpen()`、`RejectOpen(reason)`、`CompleteWritesAsync()`、`ResetAsync(reason)`、`ReadAsync`、`WriteAsync`、`DisposeAsync`/`Dispose`。同步 `Read`/`Write`/`Seek`/`SetLength`/`Length`/`Position` 不支持。
- 异常：`StreamMuxException`（发送回调故障时包装并置 mux 为致命）、`StreamLimitException`（流数量或序号空间耗尽）、`StreamOpenRejectedException`（携带 `StreamId/TargetHost/TargetPort/Reason`）、`StreamOpenTimeoutException`、`StreamResetException`（携带 `Reason`）。
- 统计 `StreamStatistics`：`BytesSent` 为至少发送过一次的唯一应用载荷字节数，`BytesReceived` 为按窗口接受并缓存的唯一载荷字节数，`PacketsSent` 含重传，`PacketsReceived` 为该流上观察到的有效 DATA/FIN（含重复），`Retransmits` 为 DATA/FIN 重传次数。

## 3. 线格式（TSMS/1）

除特别注明外所有多字节整数为**大端**。一个 UDP/隧道数据报恰承载一个 TSMS 包；实际数据报中不额外附带填充或 TSMS 头以外的封装。

### 3.1 固定 14 字节头

| 偏移 | 长度 | 字段 | 规则 |
|---:|---:|---|---|
| 0 | 4 | magic | ASCII `TSMS` |
| 4 | 1 | version | `1` |
| 5 | 1 | type | 1 OPEN / 2 OPEN_ACK / 3 OPEN_REJECT / 4 DATA / 5 ACK / 6 RESET；其他值忽略 |
| 6 | 1 | flags | 仅 DATA 的 bit0 表示 FIN；其他包与未知位必须为 0，否则忽略该包 |
| 7 | 1 | reserved | 必须为 `0` |
| 8 | 4 | streamId | u32 BE，0 非法；客户端开奇 ID，服务器开偶 ID |
| 12 | 2 | bodyLength | u16 BE，必须等于 `packet.Length - 14` |

包总长必须满足 `14 <= packet.Length <= options.MaxPacketBytes`。违反 magic/version/reserved/flags/streamId=0/长度任一规则即整包忽略（不更新状态、不回复）。

### 3.2 包体布局

| type | 名称 | body | 说明 |
|---|---|---|---|
| 1 | OPEN | `port u16 BE | hostLen u8 | host[hostLen] UTF-8` | `port` 必须 1..65535（收到 0 时整包忽略）；`hostLen` 1..255；host 必须是合法 UTF-8，解码后长度 1..255 字节，不含控制字符或空白字符。body 长度必须等于 `3 + hostLen`。 |
| 2 | OPEN_ACK | 空（bodyLength=0） | flags=0。 |
| 3 | OPEN_REJECT | `reason u8` | 非 0。未知 wire 值解码为 `StreamRejectReason.Other`。 |
| 4 | DATA | `seq u64 BE | payload[...]` | flags=0：payload 必须非空；flags=1 (FIN)：payload 必须为空。总长即 seq+payload 后不得超过 `MaxPacketBytes`，所以单块 payload 上限为 `MaxPacketBytes - 22`。 |
| 5 | ACK | `ackSeq u64 BE | releasedSeq u64 BE | rangeCount u8 | rangeCount × {start u64 BE, end u64 BE}` | 固定部分 17 字节，每个范围 16 字节；`releasedSeq <= ackSeq <= SequenceLimit + 1`；`rangeCount <= MaxWireAckRanges = 69`；每个范围满足 `start >= ackSeq`、`start >= 前一个 end`、`start < end <= SequenceLimit + 1`（半开区间 `[start, end)`），否则忽略该 ACK。 |
| 6 | RESET | `reason u8` | 非 0。未知值解码为 `StreamResetReason.Other`。 |

`StreamRejectReason` wire 值：1 Refused、2 HostUnreachable、3 ServerBusy、4 TooManyStreams、5 InvalidTarget、254 UnknownStream、255 Other。
`StreamResetReason` wire 值：1 Cancelled、2 Disposed、3 ProtocolError、4 UnknownStream、5 ReceiveWindowExceeded、6 InternalError、255 Other。

### 3.3 常量与配置边界

| 项 | 值 / 范围 | 默认 |
|---|---|---|
| `ProtocolVersion` | 1 | — |
| `HeaderSize` | 14 | — |
| `DataHeaderSize` | 22（14+8） | — |
| `MaxPacketBytes`（wire 上限） | 1143 | 选项默认 1000 |
| `MinPacketBytes`（选项下限） | 272（14+3+255，保证能容纳最长 host 的 OPEN） | — |
| `ChunkPayloadBytes` | `MaxPacketBytes - 22` | 978 |
| `MaxTargetHostBytes` | 255（UTF-8 字节） | — |
| `MaxAckRanges` | 32 | — |
| 出站 ACK 范围上限 `AckRangeLimit` | `min(32, (MaxPacketBytes - 14 - 17) / 16)` | 32 |
| `SequenceLimit` | `ulong.MaxValue - 1024` | — |
| `HistoryLimit` | 256（最近完成流 / 最近远端 OPEN 各一份记忆） | — |
| 选项 `Role` | `Client` 或 `Server` | Client |
| 选项 `MaxPacketBytes` | 272..1143 | 1000 |
| 选项 `WindowChunks` | 1..256 | 64 |
| 选项 `MaxSendBufferBytes` | `[ChunkPayloadBytes, 64 MiB]` | 256 KiB |
| 选项 `MaxStreams` | 1..1024 | 64 |
| 选项 `MaxPendingAccepts` | 1..`MaxStreams` | 16 |
| 选项 `RetransmitTimeout` | > 0 | 200 ms |
| 选项 `MaxRetransmitTimeout` | >= `RetransmitTimeout` | 2 s |
| 选项 `TickInterval` | > 0 | 20 ms |
| 选项 `OpenTimeout` | > 0 或 `Timeout.InfiniteTimeSpan` | 15 s |
| 选项 `TimeProvider` | 非 null | `TimeProvider.System` |

两端应使用相同的 `MaxPacketBytes`（或至少接收端的上限不小于发送端可能发出的最大 DATA/ACK 包）；接收端会忽略超过自身 `MaxPacketBytes` 的包。

### 3.4 序号与 ACK 语义（已实现方案）

每个流、每个方向各自维护从 0 开始的 **chunk 序号**（不是字节偏移）。每个 DATA 载荷块占一个序号；**FIN 也占一个序号且无载荷**（FIN 的 seq 是下一个待分配序号）。同一 streamId 的双向数据共享 ID，但两端的发送/接收序号状态彼此独立。

接收端维护：

- `_receiveNextSeq`：尚未连续收到的第一个序号（累计 ACK 边界；包含已连续收到但应用尚未读取的块与 FIN）；
- `_deliverNextSeq`：应用尚未完整读取的第一个序号（释放边界；`ReadAsync` 读完一个块或消费掉 FIN 后才前进）；
- `_received`：按序号排序的已接收未交付块（载荷+已读偏移，或 FIN）。

每个 ACK 携带：

- `ackSeq = _receiveNextSeq`：已按序收到的最高连续序号 + 1（**可以包含已收到但应用尚未读走的块/FIN**）；
- `releasedSeq = _deliverNextSeq`：应用已读走的边界 + 1；发送端回收序号 `< releasedSeq` 的块并释放其发送缓冲；
- 至多 `AckRangeLimit` 个 `[start, end)` **SACK 范围**：`_received` 中从 `_receiveNextSeq` 起连续序号段（按升序、合并相邻段），用于告知对端乱序已收到的块；超出 32 段的尾部不在该 ACK 中报告。

发送端对 ACK 的处理：校验失败或流状态不是 Accepted/Closing 时忽略；`ackSeq > _startedEndSeq` 或 `releasedSeq > _startedEndSeq` 时忽略；对已发送（started）块中 `seq < ackSeq` 或落在任一 SACK 范围的块标记 `PeerReceived = true`；从队首移除 `seq < releasedSeq` 的块，扣减 `_bufferedSendBytes`，必要时置 `_localFinAcked`；若有移除则唤醒阻塞的写者，并继续发送新块、尝试完成流。

## 4. 流状态机与生命周期

内部状态：`Opening`、`AwaitingAccept`、`AwaitingDecision`、`Accepted`、`Closing`、`Completed`、`Reset`。

| 当前状态 | 事件 | 结果 / 动作 |
|---|---|---|
| （无/本地发起） | `OpenAsync` 分配本地奇/偶 ID | 新建 `Opening`，立即发 OPEN，启动 Open 重传/超时跟踪 |
| `Opening` | 收到匹配的 OPEN_ACK | `Accepted`，唤醒 `OpenAsync` |
| `Opening` | 收到 OPEN_REJECT(reason) | `Reset`，`OpenAsync` 抛 `StreamOpenRejectedException`（带 reason/目标/ID），脱离 mux |
| `Opening` | `OpenTimeout` 到期 | `Reset`，抛 `StreamOpenTimeoutException`，发送 RESET(Cancelled)，脱离 mux |
| `Opening` | `OpenAsync` 的取消令牌触发 | `Reset`，任务以取消结束，发送 RESET(Cancelled)，脱离 mux；若恰好已完成则返回流 |
| （收到远端 OPEN） | 奇偶校验正确且未达限制 | 新建 `AwaitingAccept`，按序入 accept 队列并唤醒 `AcceptStreamAsync` |
| `AwaitingAccept` | `AcceptStreamAsync` 取走 | `AwaitingDecision`（交给应用，待其决定） |
| `AwaitingDecision` | `AcceptOpen()` | `Accepted`，发送 OPEN_ACK，唤醒对端 `OpenAsync` |
| `AwaitingDecision` | `RejectOpen(reason)` | `Reset`，发送 OPEN_REJECT(reason)，脱离 mux，记住拒绝原因 |
| `AwaitingDecision` | 单流 `ResetAsync` 或 `DisposeAsync/Dispose` | 对端仍按拒绝处理：发送 OPEN_REJECT(Refused)，脱离 mux；本地终态异常分别为 `StreamResetException(reason)` / `ObjectDisposedException` |
| `Accepted` | `CompleteWritesAsync()` | `Closing`；把 FIN 作为下一序号块入队并尝试发送；之后 `WriteAsync` 抛 `InvalidOperationException`；再次调用 `CompleteWritesAsync()` 直接完成 |
| `Accepted` / `Closing` | 收到对端 DATA/FIN | 按第 5 节处理并回 ACK |
| `Accepted` / `Closing` | 收到对端 RESET | `Reset`，待处理/后续读写抛 `StreamResetException(reason)`，脱离 mux |
| `Accepted` / `Closing` | 本地 `ResetAsync(reason)` | `Reset`，发送 RESET(reason)，本地待处理/后续操作抛 `StreamResetException(reason)`，脱离 mux |
| `Accepted` / `Closing` | 本地流 `DisposeAsync()` / `Dispose()` | `Reset`（本地终态异常 `ObjectDisposedException`），发送 RESET(Disposed)，脱离 mux（对端看到 `StreamResetException(Disposed)`） |
| `Accepted` / `Closing` | `_localFinAcked && _remoteFinReleased` | `Completed`，脱离 `_streams`，记录最近完成 ACK 记忆；读取返回 0，写入抛 `InvalidOperationException` |
| `Opening`/`AwaitingAccept`/`AwaitingDecision`/`Accepted`/`Closing` | mux `DisposeAsync()` 或发送回调抛异常 | 全部失败并清理（mux 释放：本地 `ObjectDisposedException`，并尽力发送 RESET(Disposed)；发送回调故障：`StreamMuxException` 包装原因），mux 进入不可用状态 |

### 4.1 OPEN 的可靠性与去重

- 本地 OPEN 在 `OpenAsync` 时发送一次；维护定时器在 `OpenRto` 到期时重发并加倍退避，直到收到 OPEN_ACK/OPEN_REJECT 或超过 `OpenTimeout`。
- 对端收到 OPEN 时按 `(streamId & 1) == 对端奇偶` 校验；非法奇偶/格式/port 0 静默忽略。
- 已存在流处于 `AwaitingAccept`/`AwaitingDecision`：**重复 OPEN 被合并**（不重复入队、不回复）；处于 `Accepted`/`Closing`：回复 OPEN_ACK（应对丢失的 OPEN_ACK）；其他状态忽略。
- 查不到流时先查 `_recentRemoteOpens`（最多 256 条）：若此前被拒绝则回复相同 `OPEN_REJECT(reason)`；若此前正常关闭/被本地 reset 则回复 `OPEN_REJECT(UnknownStream)`。
- 流数量达到 `MaxStreams`：`OPEN_REJECT(TooManyStreams)`；accept 队列数量达到 `MaxPendingAccepts`：`OPEN_REJECT(ServerBusy)`；两者都会写入最近远端 OPEN 记忆，使重复 OPEN 得到相同拒绝。
- `AcceptStreamAsync` 只把流从 `AwaitingAccept` 移入 `AwaitingDecision`；应用未调用 AcceptOpen/RejectOpen 之前，对端不会认为流已建立。

### 4.2 半关闭与完成（最终 ACK 语义）

- `CompleteWritesAsync()` 关闭写方向但保留读方向：FIN 排在全部已入队数据之后，占一个序号；此后本地仍可读。
- 对端只有在其应用 `ReadAsync` 连续消费完 FIN 之前的所有字节、到达 FIN 时，才把 `_remoteFinReleased` 置真；该次读取返回剩余字节（若有），后续读取返回 0。
- 本地 `_localFinAcked` 在收到覆盖 FIN 序号的 ACK（`ackSeq > finSeq`，或 FIN 随 `releasedSeq` 被释放且 `finSeq + 1 <= ackSeq`）后为真。
- 仅当 `_localFinAcked && _remoteFinReleased` 同时成立，流才进入 `Completed` 并从 `_streams` 移除；`IsCompleted` 由此变真。两端完成时刻可以不同，**对端最后一份 ACK 的实际送达是完成所必需的**。
- 收到 FIN 后，若此前有数据尚未连续到达/读取，FIN 存在 `_received` 中；发送端通过 SACK 可停止重传 FIN，但应用读到的顺序不变。
- 最近完成的 256 个流记录最终 `ackSeq/releasedSeq`：若丢失最终 ACK 导致对端重传 FIN/旧 DATA，已完成的接收端直接回复该最终 ACK 而不是 RESET(UnknownStream)。发送端若尚未得到 FIN 的 ACK，会按 RTO 重传 FIN，从而触发该最终 ACK；测试覆盖了首次最终 ACK 被丢弃后的恢复。

### 4.3 RESET、Dispose 与故障

- `ResetAsync(reason)`：`reason` 必须是合法 `StreamResetReason`，否则同步抛 `ArgumentOutOfRangeException`。对 `Completed`/`Reset`/`Opening` 为空操作；其他状态置 `Reset`、记录 `TerminalException = StreamResetException(id, reason)`、脱离 mux（清空收发队列、移除 accept 节点、唤醒读写等待者），发送 RESET(reason)。被唤醒的读写重新检查状态后抛出该异常。
- 未决策的远端流（`AwaitingDecision`）上调用 `ResetAsync`/`DisposeAsync` 会改用 OPEN_REJECT(Refused) 拒绝对端 OPEN（本地终态异常分别为 StreamResetException(reason)/ObjectDisposedException）。
- 流 `DisposeAsync()`/`Dispose()` 对已完成/已重置流幂等；否则（Accepted/Closing 等）发送 RESET(Disposed)，本地后续操作抛 `ObjectDisposedException`；对端收到 RESET 后抛 `StreamResetException(Disposed)`。
- 收到未知流的 DATA：回复 `RESET(UnknownStream)`（最近完成流则回最终 ACK）；收到未知流的 RESET/ACK：忽略。
- mux `DisposeAsync()`：置 `_disposed`；对 `_streams` 中每个流（包括尚未完成的 `Opening` 与 `Closing`）发送 RESET(Disposed) 并在本地以 `ObjectDisposedException` 失败；清空 `_streams`/accept 队列/历史表；唤醒 `AcceptStreamAsync` 等待者（其重新进入后抛 `ObjectDisposedException`）；停止并释放定时器；之后 `OpenAsync`/`AcceptStreamAsync` 抛 `ObjectDisposedException`，`ReceivePacket` 直接返回；再次调用 `DisposeAsync` 幂等。
- 发送回调抛异常：mux 置致命状态 `StreamMuxException`（包装原因），停止发送，所有流失败（包括等待中的 OPEN），accept 等待者唤醒并收到该致命异常，定时器释放；之后 `OpenAsync`/`AcceptStreamAsync` 抛该异常。

## 5. 接收、发送、窗口、背压与重传

### 5.1 接收与 ACK 生成

接收 DATA 仅在流状态为 `Accepted` 或 `Closing` 时进入数据路径（其他已知状态静默忽略），否则按第 4 节处理未知流。`HandleIncomingDataLocked(seq, isFin, payload)` 规则依次为：

1. `_remoteFinReceived` 已为真：忽略载荷并回当前 ACK。
2. `seq < _deliverNextSeq`：旧块/已释放块，回 ACK。
3. `seq > _receiveNextSeq && seq - _receiveNextSeq >= WindowChunks`：**窗口外**丢弃，回 ACK（ACK 会报告当前接收状态，不缓存该块）。
4. `seq > SequenceLimit`：不接受，无 ACK。
5. `seq` 已在 `_received` 中：重复块，回 ACK。
6. 否则缓存载荷副本或 FIN（`BytesReceived` 只对非 FIN 新块累加），若 `seq == _receiveNextSeq` 则连续推进 `_receiveNextSeq` 越过所有已在 `_received` 中的连续序号；再调用 `AdvanceDeliveryLocked()`：若 `_deliverNextSeq` 处是 FIN，则移除 FIN、`_deliverNextSeq++`，置 `_remoteFinReceived=true` 与 `_remoteFinReleased=true`，尝试干净完成；随后唤醒等待中的单个读者，并返回 `BuildAckLocked()`。

`ReadAsync` 从 `_deliverNextSeq` 处读取当前块的部分/全部载荷；读完整块后移除、`_deliverNextSeq++` 并再次调用 `AdvanceDeliveryLocked()`；每次读取到数据后都会发一个 ACK（即使块尚未读完，`releasedSeq` 只会停留在该块处）。若流已 `Completed` 或 `_remoteFinReleased`，读取返回 0。

因此：ACK 在**每收到一个可处理的 DATA/FIN（含重复/窗口外）**以及**每次 ReadAsync 消费数据后**发送；没有单独的延迟 ACK 定时器或 ACK 合并。窗口外/重复块虽然不改数据状态，也会得到 ACK（测试中的畸形/越界 DATA 因此可能产生 ACK 回复）。

### 5.2 发送队列、窗口与背压

- 发送端 `_sendChunks` 是待确认/待释放的数据块与 FIN 的有序列表；`_startedCount` 是已首次发送但尚未被 `releasedSeq` 释放的块数；`_startedEndSeq` 是已发送最高序号 + 1。
- 每次 `PumpSendLocked` 在状态为 `Accepted`/`Closing` 时，从 `_startedCount` 起发送新块，直到 `startedCount == _windowChunks` 或没有待发块。**窗口单位是块（chunk），包括 FIN**；默认 64 块，可配 1..256。
- 接收端窗口判断使用 `WindowChunks` 作为从 `_receiveNextSeq` 起的块数上限。发送端只启动未释放块数不超过 `WindowChunks`，而释放依赖接收端 `releasedSeq`；本端窗口相对 `_receiveNextSeq` 的接受范围与发送端窗口相容（基于同一序号/chunk 大小约定），但线格式中**没有显式通告窗口字段**。
- `WriteAsync` 把输入切成 `ChunkPayloadBytes` 的块，逐块尝试入队；`_bufferedSendBytes` 统计所有已入队且尚未被 `releasedSeq` 释放的非 FIN 载荷字节。若加入下一块会超过 `MaxSendBufferBytes`，写者挂起在单一 `_writeWaiter` 上，直到 ACK 释放块后由 `WakeWriteWaitersLocked` 唤醒再检查空间（可能继续等待）。因此 `WriteAsync` 的背压既受块窗口也受字节缓冲上限约束。
- `WriteAsync` 的取消令牌会在入队循环边界/等待缓冲空间时抛出 `OperationCanceledException`；取消只清除等待者引用并退出当前写调用，**之前已入队/已发送的块仍会继续传输**（流语义允许部分写），流不会因此被破坏，后续新的 `WriteAsync` 会在已有块之后继续追加。
- `ReadAsync` 的取消令牌在等待数据时清除等待者并抛出 `OperationCanceledException`，不影响后续读取；空缓冲读取直接返回 0。

### 5.3 重传、退避与释放进度探测

- 每个已发送块记录 `PeerReceived`、`TransmitCount`、`LastSentAt`、`Rto`。首次发送设置 `Rto = RetransmitTimeout`；维护定时器每 `TickInterval` 运行一次：先 `PumpSendLocked`，再 `RetransmitDueLocked`。
- 对每个已启动且 `!PeerReceived` 的块：若距 `LastSentAt` 经过时间 >= 其 `Rto`，重发该块（递增 `Retransmits`、`PacketsSent`，并刷新 `LastSentAt`），同时 `Rto = NextRto(Rto)`：`min(2 * Rto, MaxRetransmitTimeout)`（且不低于初始值）。收到 ACK 使块 `PeerReceived` 后停止常规重传，直到被 `releasedSeq` 释放。
- **释放进度探测（本次测试发现并修复的真实活性缺陷）**：ACK 可能用累计 `ackSeq`/SACK 把窗口内所有块标记为 `PeerReceived`，但随后携带更晚 `releasedSeq` 的 ACK 丢失，导致发送缓冲/窗口一直无法释放；由于这些块已 `PeerReceived`，常规重传不会再发送它们。修复后：若所有已启动块都 `PeerReceived`，且出现进度等待（`startedCount >= WindowChunks` 且还有未启动块，或存在阻塞在发送缓冲上的 `_writeWaiter`），则在最老已启动块的 `Rto` 到期时**重发该最老块作为探测**（并加倍其 Rto）。对端收到重复块会回复携带最新 `ackSeq/releasedSeq/SACK` 的 ACK，从而释放缓冲、恢复进度。`LostReleaseAckWithFullWindowRecoversByProbe` 确定性覆盖此路径。
- OPEN 重传与 DATA/FIN 重传相互独立：OPEN 用 `OpenStartedAt/OpenLastSentAt/OpenRto` 与 `OpenTimeout`；DATA/FIN 没有重传次数上限、没有空闲超时/对端存活检测；流会一直重试直到被 reset/dispose/完成。
- 发送回调在每 mux 的 `_sendGate` 下同步串行调用；状态锁（`_syncRoot`）不会在调用 `send` 时持有，故回调可同步重入对端或本端。`OnMaintenanceTimer` 在维护锁内构造包，锁外发送。

### 5.4 历史记忆与资源

- 每个 mux 保留最多 256 条 `_recentCompleted`（最终 ackSeq/releasedSeq）与 256 条 `_recentRemoteOpens`（Rejected(reason) 或 Closed），超出按 FIFO 淘汰。
- 已完成/已重置的流从 `_streams` 移除并清空收发缓冲、移除 accept 节点、唤醒等待者，释放 `MaxStreams` 名额；接收窗口限制/发送窗口+字节缓冲上限约束每流内存。
- `MaxStreams` 覆盖所有尚未从 `_streams` 移除的流（含 Opening、AwaitingAccept/Decision、Accepted、Closing）；达到上限时本地 `OpenAsync` 抛 `StreamLimitException`（不发 OPEN）。
- 流 ID 从 1（Client）/2（Server）起按 2 增长；超过 `uint.MaxValue` 时 `OpenAsync` 抛 `StreamLimitException`。序号空间上限为 `SequenceLimit`，耗尽时追加数据块/FIN 抛 `StreamLimitException`。

## 6. 安全说明（隧道 AEAD 是强制前提）

**TSMS/1 本身不提供任何机密性、完整性、认证、重放保护或密钥管理。** 流层信任 `ReceivePacket` 的输入，攻击者若能注入/修改/重放数据报，就可以：伪造 OPEN 让应用去拨号任意目标、伪造或丢弃 ACK/OPEN_ACK/FIN 导致流挂起/重置、伪造 RESET/OPEN_REJECT 打断合法流、篡改载荷。

- 本库必须只部署在**已通过认证的 AEAD 隧道**（例如外层会话 AES-GCM 等，带每数据报唯一 nonce 与重放窗口）之内；未通过认证/解密的 UDP 数据报必须在进入 `ReceivePacket` 之前丢弃，绝不能直接暴露给不可信网络。
- `TargetHost`/`TargetPort` 来自对端 OPEN，是**不可信输入**。库只做格式校验（1..255 字节严格 UTF-8、无控制/空白字符；端口 1..65535；port 0 的入站 OPEN 忽略），不做 DNS 解析、不做目标白名单、不拨号。上层必须实施目标策略（主机/端口 allowlist、DNS/SSRF 防护、出站 ACL），再决定 `AcceptOpen` 或 `RejectOpen`。
- 畸形包会被静默忽略，不会因解析崩溃；但这不构成对资源 DoS 的防护：未认证的 DATA 会让本端回 RESET(UnknownStream) 或 ACK（轻微放大），并消耗 CPU；未认证的 OPEN 会占用 `MaxPendingAccepts`/`MaxStreams` 直到被拒绝/释放。认证边界必须先拦截未认证包。
- 历史记忆、窗口、发送缓冲等都有上限（见 3.3/5.4），避免普通输入下无限增长；没有速率限制、没有连接级/流级 idle timeout、没有 SYN cookie 类机制。
- 本实现与 G3 无关，也没有通过任何上游互操作或安全审计；在接入正式产品前应进行独立安全评审与模糊测试扩展。

## 7. 与上游 streams 的差异

以下对照基于只读草案 `docs/dev/specs/streams-zh.md`（上游 Go 实现观察，非互操作验证）。本实现的 TSMS/1 是**另起炉灶的简化协议**，差异是系统性的：

| 维度 | 上游 streams（见 streams-zh.md） | 本切片 TSMS/1（已实现） |
|---|---|---|
| 端点模型 | 一条 stream connection 由 `token u32` 命名，可跨同一服务器的多次 session 重握手存活；流 ID 为 **64 位**（客户端奇/服务器偶） | 没有 connection token/session 概念；流 ID 为 **u32**，同一 mux 内奇偶分配、不复用；mux 生命周期内有效，不跨 session |
| 外层承载 | 外层隧道 STREAM 帧（type 0x0F）：`token u32 | packet`，并受外层 AEAD/FEC/MTU 预算约束；bit3/bit4/bit5 能力协商；UDP datagram 可由 bit4 承载 | 无外层帧封装约定；直接通过构造回调每次发送一个独立 TSMS 包；无 token、无 bit3/4/5 协商；**不支持 UDP/datagram** |
| 包/帧格式 | 变长 varint packet：可选 reportPart（reportLen + TALLY/GONE）、`pn`（从 1 起）、`below`、frame+（STREAM/MAXDATA/WINDOWS/OPEN/RESET/REPAIR/PING/DATAGRAM 等）；seed u32 大端 | 固定 14 字节头（magic/version/type/flags/reserved/u32 streamId/u16 bodyLength），仅 6 种包：OPEN、OPEN_ACK、OPEN_REJECT、DATA、ACK、RESET；无 pn/below/reportPart/TALLY/GONE/frame 概念 |
| 序号空间 | 每方向 64 位**字节偏移**；STREAM(off,len) 可重叠；FIN 是带偏移的 STREAM 帧，可与数据同帧或带外表示 | 每方向 64 位 **chunk 序号**（从 0 起逐块 +1）；FIN 单独占一个序号且无载荷；不支持重叠区间/任意字节偏移 |
| 可靠性与 FEC | 基于 stripe 的擦除码 FEC，REPAIR 是不同 seed 的线性组合，不是逐包字节重传；tail repair、PTO probe、TALLY 驱动 settle/repair；依赖报告重复（reportRepeat/reportGap） | **无 FEC**；逐块缓存并原样重传，按块独立 RTO 指数退避；ACK 每次收到 DATA/读取后立即发送；新增“全 PeerReceived 且等待释放时重发最老块探测” |
| ACK/窗口反馈 | 全量 TALLY/GONE 报告、MAXDATA/WINDOWS 绝对累计信用、连接级+流级窗口、自适应接收窗口、信用更新步长；报告有频率/重复/PTO 算法 | 每 ACK 显式 `ackSeq`（累计连续接收）、`releasedSeq`（应用已读释放）、至多 32 个 `[start,end)` SACK 范围；**没有显式窗口/信用字段**，只有每 mux 固定的 `WindowChunks` 与 `MaxSendBufferBytes` |
| 拥塞控制/pacing | 自带逐包拥塞控制（BBR 风格带宽/最小 RTT/丢包估计）、pacing、短突发优化、PTO；与隧道报告/estimator 交互 | **没有拥塞控制、RTT 估计、pacing、慢启动、自适应窗口或探测预算**；单一周期定时器 + 简单 RTO 加倍 |
| 生命周期/关闭 | OPEN 地址 <=255；对端 accept 队列满会 RESET(code=1)；半关闭/Close/RESET 有具体 code 和 forgotten 高水位记忆；连接/流有 idle/keepalive 超时 | OPEN 目标（host/port）；accept 队列满回 `OPEN_REJECT(ServerBusy)`、流上限回 `TooManyStreams`；FIN 半关闭、RESET 1 字节 reason、最近完成/最近 OPEN 256 条记忆；**无 idle/keepalive 超时**，仅 OPEN 有 `OpenTimeout` |
| 错误语义 | Go 侧 RESET code 语义由 relay/核心约定（如 1=连接目标失败、2=忽略流控、3=目标 reset、4=已关闭流又收数据等） | 独立枚举 `StreamRejectReason` / `StreamResetReason`（见 3.2），与上游数值/语义不一一对应；未知值解码为 Other |

结论：两者**不能互操作**，本实现不是上游 streams 的移植或兼容层；不能声称 G3 已通过。

## 8. 测试证据（2026-12-24，Windows 本机，Release）

环境：Windows；.NET SDK `11.0.101`；测试运行时 `.NET 11.0.1`；xUnit `2.9.3`；xunit.runner.visualstudio `3.1.5`；Microsoft.NET.Test.Sdk `18.13.0`；`TreatWarningsAsErrors=true`（`Directory.Build.props`）。测试只含内存数据报模拟器（手动队列与带种子故障网络），无真实 socket/UDP/上游进程。

命令与结果（`DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1`）：

```text
dotnet build src/TsubasaSharp.Streams/TsubasaSharp.Streams.csproj -c Release
  -> 已成功生成；0 个警告，0 个错误

dotnet test tests/TsubasaSharp.Streams.Tests/TsubasaSharp.Streams.Tests.csproj -c Release
  -> 连续 3 次：已通过! - 失败: 0，通过: 26，已跳过: 0，总计: 26，持续时间: 1 s（每次）
```

26 个测试全部通过；之前一次调试运行的总耗时约 1.9 s。测试文件：`tests/TsubasaSharp.Streams.Tests/TestSupport.cs`（内存故障网络、手动 outbox、raw packet 构造器、超时辅助）、`StreamMuxTests.cs`（13 个）、`StreamReliabilityTests.cs`（13 个）。

| 要求/关注点 | 测试（类.方法） | 关键证据 |
|---|---|---|
| OPEN/ACCEPT 目标暴露与基本回显 | `StreamMuxTests.OpenAcceptExposesTargetsAndEchoes` | 客户端/服务端流 ID 相同且为奇数，双方 `TargetHost/TargetPort` 与请求一致，DATA 双向回显 |
| UTF-8 host 边界 | `StreamMuxTests.MaxLengthUtf8HostRoundTrips` | 127×`é` + `a` = 255 UTF-8 字节、端口 65535 往返成功 |
| 无丢包 ≥1 MiB 双向逐字节 | `StreamReliabilityTests.LargeBidirectionalTransferIsByteExact` | 两方向各 `1,048,576 + 123` / `+ 77` 字节，双向并行，逐字节相等，两端 `IsCompleted`，统计计数匹配，网络 0 丢/0 重复 |
| 种子丢包/重排/重复/延迟 | `StreamReliabilityTests.LossyReorderedDuplicatedDelayedTransferCompletes` | seed 20261224，10% 丢包、5% 重复、每包 0..20 ms 随机延迟；两方向 96 KiB/80 KiB 精确交付并完成；断言实际 `Dropped>0`、`Duplicated>0`、`ReorderedDataPackets>0`、`Retransmits>0` |
| 多流并发交错 | `StreamReliabilityTests.MultipleConcurrentStreamsInterleaveAndComplete` | 24 条并发流（16–50 区间），每条目标/载荷不同，回显精确、ID 唯一、奇偶与目标映射正确、两端完成 |
| 远端 OPEN 拒绝及原因 | `StreamMuxTests.RemoteRejectSurfacesExceptionWithReasonAndFreesSlot` | `HostUnreachable` 通过 `StreamOpenRejectedException.Reason/TargetHost/TargetPort/StreamId` 暴露，槽位释放后可再开流 |
| 未接受远端流被释放 | `StreamMuxTests.DisposingUnacceptedRemoteStreamRejectsOpen` | 服务端 `DisposeAsync` 未 Accept 的流 → 客户端 `StreamOpenRejectedException(Refused)`，槽位释放 |
| 半关闭 + 对端 EOF + 回复 + 完成 | `StreamMuxTests.HalfCloseThenPeerReplyAndCleanCompletion` | 客户端 `CompleteWritesAsync` 后写抛 `InvalidOperationException`，服务端读到 0，再写回复并完成；客户端读到全部回复；两端最终 `IsCompleted`，读到 EOF，统计正确 |
| 最终 ACK 丢失恢复 | `StreamMuxTests.FinalAckLossRecoversViaFinRetransmission` | 过滤器丢弃首个服务端 ACK；FIN 重传触发最近完成流的最终 ACK；两端完成，统计重传≥1 |
| 重复 OPEN 合并 | `StreamMuxTests.DuplicateOpenIsCoalesced` | 接受前喂入同一 OPEN 两次只产生一个流；再次 `AcceptStreamAsync` 超时取消；接受后重复 OPEN 回复 OPEN_ACK 且不入队 |
| 非法目标拒绝 | `StreamMuxTests.InvalidTargetsAreRejectedBeforeAnyPacketIsSent` | null/空/空白/控制字符/超 255 字节/非法 UTF-16 代理 host，端口 0/-1/65536 全部 `ArgumentException` 族，未发出任何包 |
| reason 枚举/未知值校验 | `StreamMuxTests.InvalidReasonEnumValuesAreRejected`、`UnknownRejectReasonDecodesToOtherAndMalformedRejectsAreIgnored` | 非法枚举同步抛 `ArgumentOutOfRangeException`；畸形 OPEN_REJECT（空/0/多字节/错误 flags）被忽略；wire=99 解码为 `Other` |
| 流上限与释放 | `StreamMuxTests.LocalStreamLimitFreesSlotOnStreamDispose`、`ServerStreamLimitRejectsWithTooManyStreams`、`PendingAcceptLimitRejectsWithServerBusy` | 客户端 `MaxStreams=1` 时第 2 个 `OpenAsync` 抛 `StreamLimitException`，释放后复用；服务端上限回 `TooManyStreams`；accept 队列满回 `ServerBusy` |
| 窗口上限与背压恢复 | `StreamReliabilityTests.WindowLimitsInFlightAndBackpressureReleasesOnRead` | `WindowChunks=4`、单次写 10 块：起初只发 4 个 DATA（序号 0..3），应用不读时 ACK 不释放且不再发；逐次读取后持续放行，最终 10 块精确送达、写任务完成 |
| 丢失释放 ACK 的窗口探测 | `StreamReliabilityTests.LostReleaseAckWithFullWindowRecoversByProbe` | 窗口/缓冲均 2 块，服务端两次读取产生的释放 ACK 未送达；2 次 RTO 后客户端重发 seq=0 探测；交付探测触发 ACK 释放，第 3 块发出并完成；断言 `Retransmits>=1` |
| 写背压取消后流可用 | `StreamReliabilityTests.BackpressuredWriteCancellationLeavesStreamUsable` | 2 块缓冲写 4 块，取消令牌使 `WriteAsync` 抛 `OperationCanceledException`；已入队 2 块仍可读；随后新写 `tail-after-cancel` 按 seq=2 成功交付 |
| 读等待取消后流可用 | `StreamReliabilityTests.PendingReadCancellationLeavesStreamUsable` | 待读取消抛 `OperationCanceledException`，之后客户端写入的 `hello` 可正常读取 |
| OPEN 取消释放与远端清理 | `StreamReliabilityTests.OpenCancellationFreesLocalSlotAndResetsRemotePendingOpen` | 取消后本地槽位释放，发送 RESET(Cancelled)，服务端待接受流被清除（后续 `AcceptStreamAsync` 取消），新 OPEN 成功 |
| RESET 使待处理操作失败并释放槽位 | `StreamReliabilityTests.ResetFailsPendingReadAndWriteAndFreesSlots` | 服务端挂起读与被缓冲背压阻塞的写；客户端 `ResetAsync(Cancelled)` 后双方待处理读写快速抛 `StreamResetException(Cancelled)`，本地后续读/写/CompleteWrites 同失败；`MaxStreams=1` 下新流可建立 |
| 流 Dispose 对端失败与释放 | `StreamReliabilityTests.DisposeStreamFailsPeerPendingReadAndFreesSlots` | 客户端 `DisposeAsync` 发 RESET(Disposed)，服务端挂起读抛 `StreamResetException(Disposed)`；本地后续读/写抛 `ObjectDisposedException`；槽位释放 |
| mux Dispose 使全部待处理失败 | `StreamReliabilityTests.DisposeMuxFailsPendingOperations` | 客户端挂起读、挂起 Open 及打开中第二条流在 mux 释放后抛 `ObjectDisposedException`；对端挂起读收到 RESET(Disposed) 抛 `StreamResetException(Disposed)`；服务端挂起 Accept/Open 同样失败；两次 Dispose 幂等 |
| 畸形/截断/未知/超长/fuzz | `StreamReliabilityTests.MalformedPacketsAreIgnoredAndMuxRemainsUsable` | 400 轮种子 fuzz（随机字节 + 变异非 OPEN 模板，保持类型字节）+ 定向畸形包：空/短头/错 magic/错版本/保留位/非法 flags/未知 type/错 bodyLength/流 ID 0/非法 host/port 0/奇偶不符/重复或空洞 ACK/SACK/坏范围/FIN 带载荷/非 FIN 空载荷/超长 1001 字节 DATA 等；之后有效回显仍成功 |
| 未知流 DATA 回 RESET(UnknownStream) | `StreamReliabilityTests.UnknownStreamDataProducesResetUnknownStream` | 服务端回复 RESET(UnknownStream)（streamId/原因正确），客户端忽略未知流 RESET，流不受影响 |
| 协议/实现边界值 | 以上掩码与 `TestSupport.Wire` | 默认 1000 字节包上限下 1001 字节的“语法有效” DATA 被忽略；`releasedSeq>ackSeq`、范围重叠/倒置/越界等 ACK 校验路径均有向量 |

### 8.1 测试发现并修复的问题

1. **窗口/背压释放 ACK 丢失导致永久停滞**（真实活性缺陷）：见 5.3 的探测机制；`LostReleaseAckWithFullWindowRecoversByProbe` 先失败（3 s 内无任何重传）后通过。实现仅改 `src/TsubasaSharp.Streams/MuxStream.cs` 的 `RetransmitDueLocked`。
2. **入站 OPEN 端口 0 未拒绝**：`StreamMux.cs` 的 OPEN 解析原先只校验 host，不校验 port；已加入 `if (port == 0) return;`，畸形 OPEN 向量覆盖。
3. 其余调试失败均为**测试侧**问题（选项 `MaxPendingAccepts <= MaxStreams` 约束、ACK 丢弃计数方式、mux 释放也为未决 Opening 流发 RESET、窗口外 DATA 合法回 ACK）已修正测试；不是产品缺陷。

## 9. 明确限制与未决风险

- **不兼容/未验收**：TSMS/1 与上游 streams 不互通，无上游互操作测试、无差分 oracle、未通过 G3；不要把本规范中的任何内容当作上游协议标准。
- **切片作者的接入边界（历史）**：库实现切片本身未修改 `docs/PLAN.md`、README、报告、`Directory.*.props`、`TsubasaSharp.slnx`、`PROJECT-CARDS.md` 或 CLI；随后由 lead 把项目加入解决方案、接入 `socks5`/`relay` CLI，并在真实 v2 UDP 会话上通过代理 harness（见 [m3-proxy-slice.md](../evidence/m3-proxy-slice.md)）。CLI/真实代理 harness 的验证不属于本单元测试套件。
- **无安全机制**：流层无 AEAD/认证/MAC/重放保护；必须依赖外部已认证加密隧道（见第 6 节），且目标拨号策略由上层负责。
- **无拥塞控制/自适应**：无带宽/RTT 估计、无 pacing、无慢启动/拥塞窗口、无自适应接收窗口；固定 `WindowChunks`+`MaxSendBufferBytes` 与逐块 RTO 加倍可能在高丢包/长 RTT/多流下性能差或造成突发；未做公平性/饥饿测试。
- **ACK/SACK 上限**：`AckRangeLimit<=32`（出站），超过的空洞段不报告，发送端会重传未报告块（正确性不受影响，但可能增加重复）；未专门测试 >32 段乱序。
- **历史记忆有限**：`HistoryLimit=256`。若 >256 个流迅速完成/被拒绝后，旧完成流的迟到 DATA/FIN 可能收到 `RESET(UnknownStream)` 而非最终 ACK，进而把仍在对端收尾的流重置；旧 OPEN 重传也可能得到 `UnknownStream` 而非缓存的拒绝原因。未测试淘汰边界。
- **无 DATA/FIN 超时与存活检测**：只有 OPEN 有 `OpenTimeout`；对端死亡后流与发送缓冲会无限重传/挂起，直到本地 reset/dispose 或 mux 释放。无 keepalive/idle timeout，也无重传次数上限。
- **接收端应用不读会无限阻塞**：背压是设计行为；没有应用级读超时；释放进度探测只在发送端等待释放时按 RTO 重发最老块，不替代应用读取。
- **包大小/配置一致性**：`MaxPacketBytes` 是每个 mux 的固定上限，两端不一致时较大包会被静默丢弃（包括合法 DATA/ACK）；最大 1143、最小 272；单个 DATA payload 随配置在 250..1121 字节之间。测试主要使用默认 1000。
- **单定时器**：所有流的 OPEN 重传、DATA/FIN 重传、发送泵共用一个周期定时器（默认 20 ms），时间精度受 TickInterval/系统定时器影响；未做真实时钟压力/长时间运行测试。
- **仅测试客户端发起流**：协议按角色奇偶对称支持服务器 `OpenAsync`，但测试全部由 Client 发起，服务器发起（偶 ID）路径未单独覆盖。
- **测试模型限制**：所有测试为内存手动队列或种子故障网络，无真实 UDP/MTU/NAT/分片、无真实 ECN/队列、无并发压力循环长跑。手动队列测试靠显式同步与 15 s 级超时；种子故障网络/真实定时器测试使用 20–50 ms RTO、5 ms tick 与 15 s 级兜底（探测测试为 3 s 兜底），因此依赖 Windows 调度与进程不被长时间抢占；本次连续 3 次均约 1 s 通过，但极端负载下的时间上限余量有限。
- **API/语义未承诺**：`Flush*` 为空操作；同步 `Read`/`Write` 不支持；并发 `ReadAsync`/`WriteAsync` 分别由 gate 串行化但单次调用的部分写/取消语义是流式的；`CompleteWritesAsync` 与并发写未定义额外排序保证。
- **未测试**：流 ID/序号空间耗尽（`uint.MaxValue`/`SequenceLimit`）、OpenTimeout 实际触发（只有取消/拒绝路径）、发送回调抛异常导致 mux 致命与 `StreamMuxException` 的传播、`HistoryLimit` 淘汰、多 mux 大量并发下的 GC/句柄压力。

## 10. 实现与证据文件索引

- 实现：`src/TsubasaSharp.Streams/StreamProtocol.cs`（14 字节头、包编解码/校验、常量）、`StreamMux.cs`（mux、OPEN/ACK/RESET 处理、维护定时器、历史与释放）、`MuxStream.cs`（流状态、收发窗口、ACK/SACK、重传/探测、半关闭/RESET/Dispose）、`StreamPrimitives.cs`（选项、统计、枚举、状态）、`StreamExceptions.cs`。
- 测试：`tests/TsubasaSharp.Streams.Tests/TestSupport.cs`、`StreamMuxTests.cs`、`StreamReliabilityTests.cs`；项目文件 `TsubasaSharp.Streams.Tests.csproj`。
- 上游对照草案（只读参考，不是本实现规范）：`docs/dev/specs/streams-zh.md`。

**最终声明：TSMS/1 是 PROVISIONAL 本地切片，不是上游 streams 兼容实现，不是 G3；任何互操作、标准合规或安全结论都需要另行验证。**
