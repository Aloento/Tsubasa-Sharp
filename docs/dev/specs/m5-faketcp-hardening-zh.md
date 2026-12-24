# M5 fake-TCP 加固切片规范（可选可靠层）

> 这是 M5 的首个加固切片，不是完整 M5，也不代表完整 L4/G2/G7/G8。旧 `Endpoint`、旧 raw-socket 封装和既有 KAT 行为不变；本轮全部是增量类型。

## 1. 范围

新增 `ReliableTcpEndpoint`，在既有 IPv4/TCP wire 与握手形状之上提供可选的可靠发送/接收状态机：

- 有界发送缓存（按字节数和发送段数）；每段独立 RTO 重传与指数退避；累计 ACK 释放发送缓存；
- 有界乱序接收重组（按字节数和段数）、交付队列有界；精确重复只计一次，交付保持 TrySend 的 datagram 边界；
- 双向 FIN 半关闭与完整关闭状态；RST 沿用旧 `Endpoint` 的 RFC5961 风格处理并提供 `Reset()`；
- SYN / SYN-ACK 超时重传；对端在 Established 收到重传的 SYN-ACK 时重新回 ACK；
- `ReliableTcpStatistics` 可观察发送、重传、ACK、重复/乱序/拒绝等计数；
- 全部时钟由调用方以单调 `TimeSpan` 显式传入；核心类不启动线程、不 sleep、不依赖系统时钟。

本次不包含：RTT 采样/自适应 RTO、快速重传、SACK/时间戳（SYN 选项仍仅做既有握手兼容）、拥塞控制、滑动窗口限速、半段部分 ACK、重叠数据的 TCP 式裁剪重组、完整 TCP 套接口语义、可靠层对 `FakeTcpConnection` / `FakeTcpListener` 的生产接线。

## 2. 公开 API

命名空间 `TsubasaSharp.FakeTcp`。

### 2.1 `ReliableTcpOptions`（sealed record）

| 属性 | 默认值 | 含义 |
|---|---:|---|
| `MaxSegmentPayload` | `1400` | 单次 `TrySend` 的最大字节数；一个 datagram 对应一个 PSH+ACK 段 |
| `MaxSendBufferedBytes` | `65536` | 未确认数据字节上限（FIN 不占数据字节） |
| `MaxSendBufferedSegments` | `64` | 未确认数据段上限；FIN 是额外的一个发送单元 |
| `MaxReceiveBufferedBytes` | `65536` | 乱序重组缓存字节上限 |
| `MaxReceiveBufferedSegments` | `64` | 乱序重组缓存段数上限 |
| `MaxDeliveredDatagrams` | `256` | 已按序、等待 `TryReceive` 的 datagram 队列上限 |
| `MaxOutgoingPackets` | `1024` | 内部待取回复/重传包队列上限；溢出计入 `OutgoingDrops` |
| `InitialRto` | `300ms` | 每个单元首次发送后的 RTO |
| `MaxRto` | `5s` | 指数退避上限，必须 ≥ `InitialRto` |

构造时校验取值；非法配置抛 `ArgumentOutOfRangeException`。

### 2.2 `ReliableTcpEndpoint`

```csharp
public sealed class ReliableTcpEndpoint
{
    public ReliableTcpEndpoint(Ipv4Address localAddress, ushort localPort,
        Ipv4Address remoteAddress, ushort remotePort, uint initialSequenceNumber,
        bool isServer, ReliableTcpOptions? options = null);

    public Ipv4EndPoint LocalEndPoint { get; }
    public Ipv4EndPoint RemoteEndPoint { get; }
    public bool IsServer { get; }
    public uint InitialSequenceNumber { get; }
    public ReliableTcpOptions Options { get; }
    public ReliableTcpState State { get; }              // Init, SynSent, SynRcvd, Established,
                                                       // FinWait1, FinWait2, CloseWait, Closing, LastAck, Closed
    public bool Established { get; }
    public bool RemoteClosed { get; }
    public bool LocalClosed { get; }
    public bool ClosedByReset { get; }
    public int PendingSendBytes { get; }
    public int PendingSendSegments { get; }
    public int ReceiveBufferedBytes { get; }
    public int ReceiveBufferedSegments { get; }
    public int QueuedDatagrams { get; }
    public int OutgoingPackets { get; }
    public ReliableTcpStatistics Statistics { get; }

    public byte[]? Open(TimeSpan now);
    public bool TrySend(ReadOnlySpan<byte> datagram, TimeSpan now, out byte[]? packet);
    public byte[]? Close(TimeSpan now);
    public void OnPacket(ReadOnlySpan<byte> raw, TimeSpan now);
    public byte[] Reset();
    public int OnTick(TimeSpan now);
    public bool TryDequeueOutgoing(out byte[]? packet);
    public bool TryReceive(out byte[]? datagram);
}
```

所有公开实例成员由同一把锁保护，可跨线程调用。`now` 是调用方提供的单调时钟读数（例如 `Stopwatch.GetElapsedTime(start)`），不得回退。

### 2.3 `ReliableTcpStatistics`（sealed record，快照）

`SegmentsSent`、`Retransmissions`、`AcksSent`、`DataSegmentsReceived`、`DuplicateSegments`、`OutOfOrderSegments`、`ReassemblyDrops`、`SendRejections`、`DeliveredDatagrams`、`DeliveredBytes`、`OutgoingDrops`。均为累计 `long`，从 `Statistics` 属性取一致快照。

## 3. 行为契约

### 3.1 握手与 wire

- 客户端/服务端握手的 SYN、SYN-ACK、第三 ACK 与旧 `Endpoint` 字节一致，沿用其 IPv4 ID/TTL/window 增长、SYN 选项（客户端 MSS=1460、WS=8、SACK；服务端 Linux 风格按对端选项回应且不带 TS）、IP/TCP checksum 与分片无关字段。
- 客户端在 `Init` 调用 `Open(now)` 进入 `SynSent`；服务端 `Open` 返回 `null`，首次收到 SYN 后进入 `SynRcvd` 并内部入队 SYN-ACK；`SynSent` 收到合法 SYN+ACK 进入 `Established` 并入队第三 ACK。
- `OnTick(now)` 在 `SynSent`/`SynRcvd` 对 SYN/SYN-ACK 做指数退避重传；服务端在 `SynRcvd` 收到重传 SYN 时重置并重发 SYN-ACK。
- 已 `Established` 的客户端收到重传的 SYN+ACK 会重新入队一个 ACK（修复第三握手 ACK 丢失导致服务端停在 `SynRcvd` 的死锁）；服务端也会在 `SynRcvd` 收到带 ACK 的数据包时进入 `Established` 并继续处理该数据。

### 3.2 发送、ACK、RTO

- `TrySend` 仅在 `Established` 或 `CloseWait` 且发送缓存未超字节/段数上限时成功。空 payload 抛 `ArgumentException`，超过 `MaxSegmentPayload` 抛 `ArgumentOutOfRangeException`；状态不允许或缓存已满时返回 `false`、`packet = null` 并增加 `SendRejections`。
- 成功时返回一个新 PSH+ACK 包（内部也保留发送单元用于重传），序号按 payload 长度前进；连续 datagram 的序号边界与 datagram 边界一一对应。
- 收到 ACK 时，仅当 `ack` 位于 `[sndUna, sndNext]` 才处理；只有完全被累计 ACK 覆盖的发送单元才从队头弹出并释放字节/段数。部分覆盖队头单元的 ACK 不会弹出该单元（本实现的接收端从不发送段内部分 ACK）。无效/过旧/过新 ACK 忽略。
- 每个发送单元记录自己的首传/最近发送时间与发送次数。RTO 为 `InitialRto` 左移 `(Transmissions - 1)`，移位上限 20，且不超过 `MaxRto`。`OnTick(now)` 重发所有到期单元（每单元独立）到内部发件队列；首传不计重传，之后的到期重发计入 `Retransmissions`。
- `OnTick` 返回本轮处理的到期重发数（包括因 `MaxOutgoingPackets` 满而未实际入队的那些；队列溢出单独计入 `OutgoingDrops`）。`OnTick` 不会自动重传尚未到期的单元。
- 调用方必须持续排空 `TryDequeueOutgoing` 并把包交给底层；发送单元只有收到 ACK 才释放，不做无限重试之外的自动放弃。

### 3.3 接收、重组、重复与乱序

- `OnPacket` 先用 `Ipv4Tcp.TryParse` 验证 IPv4/TCP 头与校验和，再校验四元组（本地/远端地址与端口）；畸形、坏校验和、异 flow 包静默忽略。
- 数据通过序号定位：`offset = (int)(seq - rcvNext)`（uint32 环绕安全）。`offset < 0` 的完全旧包作为重复计数并回 ACK；与已缓存单元重叠但非完全相同的段计入 `ReassemblyDrops` 并拒绝；不采用部分重叠裁剪。
- 顺序段直接/尽快按序交付；乱序段进入按序号排序的接收缓存，必须同时满足 `MaxReceiveBufferedBytes` 与 `MaxReceiveBufferedSegments`，否则计入 `ReassemblyDrops` 并回当前累计 ACK。
- 关键接纳规则：起点恰为 `rcvNext` 的段在下游交付队列尚有空位时会立即交付并释放其后的连续缓存，所以即使乱序缓存当前已达上限也须接纳（否则会死锁）；若下游交付队列已满，则该段作为待缓存段必须满足普通重组上限。
- `PumpReceive` 只在连续时按序移出缓存；当 `QueuedDatagrams` 达到 `MaxDeliveredDatagrams` 时停止推进并保留未 ACK 数据，等待应用 `TryReceive` 或后续重传/重复包再次触发。每个有序 datagram 只交付一次，`DeliveredDatagrams`/`DeliveredBytes` 只统计交付。
- 每个数据/FIN 段处理后都会入队一个纯 ACK，ACK 号是当前 `rcvNext`（对端最高连续已见字节+1）；乱序/重复不会使 ACK 后退。`AcksSent` 统计这些纯 ACK（包括握手第三 ACK、重复确认、RST 窗口内探针回复）。
- 接收窗口字段与 `Arrived` 的窗口增长沿用旧 `Endpoint` 的 `WindowField` 逻辑，用于保持握手/窗口行为兼容；它不是本可靠层发送端的流量控制约束。

### 3.4 FIN、半关闭与关闭

- `Close(now)` 仅在 `Established`（→ `FinWait1`）或 `CloseWait`（→ `LastAck`）允许一次；在发送队列尾部追加一个 FIN 单元（消耗 1 个序号），返回 FIN+ACK 包；之后 `TrySend` 返回 `false`。`Close` 在其它状态返回 `null`。
- FIN 单元与数据单元一样按 RTO 重传，并在被累计 ACK 覆盖后弹出；收到对端 FIN 时它作为带序号的数据单元进入接收缓存，只有在缺口填满后才被消费。
- 状态转换：`Established` 收到对端 FIN → `CloseWait`；`FinWait1` 收到对端 FIN → `Closing`（若本地 FIN 已 ACK 则直接 `Closed`）；`FinWait2` 收到对端 FIN → `Closed`；`Closing` 或 `LastAck` 本地 FIN 被 ACK → `Closed`。双方 FIN 都消费/确认后 `ClosedByReset == false`。
- 半关闭：`CloseWait` 仍可 `TrySend`；进入 `FinWait2` 后仍可 `TryReceive` 对端在 FIN 之前/之后按序到达的数据（对端 FIN 之前的序号数据）。
- 已优雅 `Closed` 的对端收到重复数据/FIN 会重新回 ACK，用于恢复丢失的最终 ACK；不重复交付。

### 3.5 RST

- `Reset()` 总是返回一个 RST+ACK 包，不改变本地状态。
- `SynSent` 只有带 ACK 且 `ack == ISN+1` 的 RST 才关闭；`SynRcvd` 只有 `seq == rcvNext` 的 RST 才关闭；握手后 `seq == rcvNext` 关闭，`seq` 在窗口 `(rcvNext, rcvNext+window)` 内的非期望 RST 回一个 ACK 而不关闭（窗口取 `_window`，否则 64240），窗口外忽略。`Init`/`Closed` 的 RST 忽略。
- 被 RST 关闭时：`ClosedByReset = true`，清空发送/重组缓存与待发队列，已交付到 `TryReceive` 队列的 datagram 仍可读出。

### 3.6 测试与证据

- 测试项目 `tests/TsubasaSharp.FakeTcp.Tests`：旧 62 项保持通过；新增 `ReliableTcpTests`（20 项：原 19 项 + 第三握手 ACK 丢失恢复 1 项）与 `ReliableTcpConcurrencyTests`（1 项并发 16 流丢包仿真），FakeTcp 合计 83 项。
- 确定性测试覆盖：与旧 Endpoint 握手字节相等、选项校验、生命周期守卫、发送/ACK/缓存释放、RTO 与退避上限、乱序/重复/丢包恢复、缓存字节/段数边界、交付队列边界、RST 各状态、双向 FIN/半关闭/丢 FIN/先 FIN 后缺数据、序号 32 位回绕、SYN/SYN-ACK 重传、Established 客户端重 ACK。
- `ReliableTcpConcurrencyTests` 用固定 16 个 seed、每流双向 12 个 1–300 字节 datagram、共享服务端端口 45230、虚拟 5ms tick、每个包副本独立 28% 丢失、20% 复制、1–4 tick 随机延迟重排，RTO 20ms→200ms；全部流同时完成并验证数据逐字节一致、状态 `Closed`、发送/接收/交付/待发缓存均清空。
- 通过的日志位于 `docs/dev/evidence/m5-faketcp-hardening/`；测得并发仿真 `flows=16 completed=16 max_rounds=114 total_rounds=778 retransmissions=427 duplicates=295 out_of_order=219`。
- E1 真机 raw-socket 结果（2026-12-24T18:40:32Z 开始，Linux 7.0.0-1013-oracle x86_64，root，loopback `127.0.0.1`）：临时 harness（gitignored，`artifacts/ops/m5-hardening/raw-harness`，非产品 API）通过，见 3.7。

### 3.7 E1 raw-socket 真机结果

- harness 用真实 `RawTcpSocket`（AF_INET/SOCK_RAW/IPPROTO_TCP、IP_HDRINCL、BPF 端口过滤）承载 4 条并发流：服务端 raw socket 端口 46321，客户端端口 46322..46325；每流 8 个 datagram，基准 512 字节（实际长度 512..556 字节，步长 11），共 32 个 datagram / 17,099 字节；RTO 100ms→400ms。
- 丢包注入在 harness 接收回调、调用 `OnPacket` 之前：每流各丢 1 个首 SYN-ACK、1 个纯第三握手 ACK、1 个首数据段（`harness_dropped syn_ack=4 handshake_ack=4 first_data=4`），不是内核 qdisc/netem 丢包。
- 结果 `RAW-RELIABLE PASS`：`verified_datagrams=32 verified_bytes=17099 server_echoed_datagrams=32 server_echoed_bytes=17099 all_closed_with_empty_buffers=True completed=True`；每条流 `sent=8 received=8/8 state=Closed retransmissions=2 duplicates=0 out_of_order=0 sent_segments=10 acks_sent=10`；合计 `client_retransmissions=8 server_retransmissions=0 client_duplicates=0 server_duplicates=0 client_out_of_order=0 server_out_of_order=28`；`cleanup=ok HARNESS_EXIT=0`。
- `all_closed_with_empty_buffers` 对客户端断言 pending send、receive buffer、delivery queue、outgoing queue 均为空；对服务端 peer 的断言覆盖 pending send 与 receive buffer；两端均 `Closed`、非 RST。
- 规则清理：运行前后 `iptables -S OUTPUT` 与 `nft list tables` 完全相同（基线两条 OUTPUT 规则、4 张既有 nft 表）；`TEMP_REMOVE=OK`、tagged iptables count=0、tagged nft count=0，无相关进程；独立 SSH 复核（18:40:49Z）再次确认 `/tmp/tsubasa-m5hardening` 不存在、无 `tsubasa-faketcp-rst-drop` 规则、无 `tsubasa_faketcp_*` 表、无相关进程。日志：`docs/dev/evidence/m5-faketcp-hardening/e1-raw-run.log`、`e1-post-verify.log`。

## 4. 限制与未完成项

1. **生产接线未做**：`ReliableTcpEndpoint` 是纯状态机 API；旧 `FakeTcpConnection`/`FakeTcpListener` 仍驱动旧 `Endpoint`，没有新增 `ReliableTcpConnection`/Listener 公共封装。要用于真实 raw socket，需要调用方（或 harness）自己接入读循环、时钟 tick、发件队列与事件循环。
2. **E1 验证范围有限**：仅有 E1 loopback 上临时 harness 的 4 流 × 8 datagram/流、512–556 字节、共 17,099 字节结果；丢包是 harness 接收路径注入（非内核 qdisc），不含上游互操作、跨主机、其它尺寸、吞吐或长时间稳定性，不能外推为完整 M5/L4/G2/G7/G8 通过。
3. 无自适应 RTT/快速重传/SACK/拥塞控制；RTO 固定初值 + 指数退避。
4. 接收端只接受不相交的乱序段或精确重复；部分重叠段作为 `ReassemblyDrops` 拒绝，依靠重传恢复。
5. ACK 不能推进队头发送单元的一部分；本层自己的接收端按整段累计确认，因此二者配套成立，但对外部任意 fake peer 不承诺分段 ACK。
6. `MaxDeliveredDatagrams` 满时，`TryReceive` 排空本身不会立即触发 ACK；需要后续入站包（通常是 RTO 重传）触发 `PumpReceive` 与 ACK。默认队列 256 很大，边界行为已有测试。
7. 不是完整 TCP，不提供完整 M5/G2/L4/G7/G8 结论。
