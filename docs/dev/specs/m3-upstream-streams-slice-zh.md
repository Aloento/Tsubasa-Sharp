# M3 上游兼容 streams 首段规范（中文）

> 状态：首段切片，真实回显互通已在独立 harness 中跑通，但**不是完整上游 streams，不是 G3 通过**。
> 日期：2026-12-24。上游只读快照：`C:/CaChe/tsubasa-ref`，commit `808c8d6b231d4e1fc29f75843717d72ce63227ff`。
> 新代码范围：`src/TsubasaSharp.UpstreamStreams/**`、`tests/TsubasaSharp.UpstreamStreams.Tests/**`、`benchmarks/oracle-upstream/m3/**`、`scripts/interop/m3-upstream-*`、本文及对应 evidence / benchmarks。未改现有 `TsubasaSharp.Streams`（自研 TSMS/1）或其他项目。

## 1. 结论与范围

- 新增 AOT/trim 友好的类库 `TsubasaSharp.UpstreamStreams`（`net11.0`、无新增包），实现上游 streams 的完整 wire 编解码（基于快照源码）与一个可用的最小 `StreamConnection`/`StreamChannel` 状态机：发起/接受流、OPEN、DATA 分段与重组、FIN、连接/流流量控制、MAXDATA/WINDOWS、TALLY 确认、RESET/GONE、超时重传。
- 独立 harness 用既有 `TsubasaSharp.Protocol` 完成隧道握手与会话封装，再与上游 Go relay（通过 `relay.NewServer` + `Config.Streams=true`）及 TCP echo 做真实回显：4 KiB、128 KiB、1 MiB 均逐字节一致；1 MiB 用时 54 ms（单次 loopback，仅功能性观测）。见 `docs/dev/evidence/m3-upstream-interop-*.log`。
- **不是完整互通**：没有 FEC/REPAIR 生成、丢包修复、DATAGRAM、ACKFREQ、pacing/拥塞控制、批发送、自适应接收窗口；未接 CLI/SOCKS5；未做丢包/时延/切换网络测试。不能把本库或旧 TSMS/1 宣称为 G3 通过。
- 旧 `src/TsubasaSharp.Streams` 的 TSMS/1 未改动，仍然不是上游线协议；本库与它没有共用类型或迁移路径。

## 2. 外层封装与会话前提

上游外层隧道帧 STREAM（`internal/frame/frame.go:218-236`、`crypto/crypto.go:112`）：

| 偏移 | 宽度 | 内容 |
|---|---:|---|
| 0 | 1 | 类型 `0x0F` |
| 1 | 2 | 后续 stream packet 长度，u16 大端 |
| 3 | 4 | `token`，u32 大端；由客户端选择，relay 以 `(serverKey, token)` 归并连接（`relay/streams.go:55-92`） |
| 7 | n | 一个 stream packet（见第 3 节） |

- 能力位 `CapStream = 1 << 3`（`crypto/crypto.go:112`）。调用者必须先完成隧道握手并确认协商包含该位；本库只处理 STREAM 负载，不握手、不加密、不做外层帧解析。harness 用既有 `HandshakeInitiator`（版本 2、caps 仅 `CapStream`），检查 `session.Has(StreamProtocol.CapStream)` 后才构造 `OuterStreamFrame`。
- 隧道 plaintext 可带 flags 与尾部 fields。上游 sender 把 STREAM 帧放在 `frame.Split` 的 flag-cleared body 中；调用本库时传 `TunnelFrameCodec.ParsePlaintext(...).Split.FrameBytes` 给 `OuterStreamFrame.TryDecode`。`OuterStreamFrame` 的 14 字节头不含 tunnel flags。
- **隧道链路层报告字段是真实互通的必要条件**（产品库不代劳）：harness 在每个发出隧道包的 plaintext 后附带 `FieldReport`（tag `0x01`，37 字节值：`path u8 | ctr u64 | packets u64 | bytes u64 | recvAt u64 | hold u32`，全大端；`internal/frame/frame.go:40-61,103-123`，`link/fields.go:122-176`），由 `Session.Open` 已接纳的入站包统计最新计数器、收包数/线字节数与到达时刻。没有它时，上游 relay 的路径估计器 `DeliveredBytes=0`、`Cwnd=46464`、`Inflight=45907` 不再增长：stream 层 TALLY 已被正确处理（上游 `far={largest:32 settled:33 next:33}`、`unacked=0`），但上游仍停在 pn=32 并在 20 s 后读超时。加入该字段后 128 KiB / 1 MiB 立即通过。CLI 若接入本库，必须同时提供隧道链路层报告；详见 `docs/dev/evidence/m3-upstream-interop-notes-zh.md`。
- `OuterStreamFrame.Encode/TryDecode` 只做上述 7 字节头与包体。

## 3. Stream packet 线格式

对应上游 `internal/stream/wire.go:185-330`。所有 `uv` 是 Go `binary.Uvarint` 的无符号 varint：小端 7 位组，末字节高位结束；解码接受非最短编码、最多 10 字节、溢出报错；规范编码总是最短（`Uvarint`）。本库以 `StreamWireException` 抛出上游可观察的三种错误字符串：`stream: frame truncated`、`stream: unknown frame type`、`stream: a frame in the wrong part of its packet`。

一个 packet 为 `[报告部][编号部]`：

1. 报告部可选：首字节 `0x00`，随后 `reportLen uv` 与恰好 `reportLen` 字节的报告帧；报告帧只允许 TALLY(0x0D) 与 GONE(0x0F)。报告部之后若没有剩余字节即为 **report-only packet**（`PacketNumber = 0`、无 below、不参与编号/确认）。
2. 编号部：`pn uv`（不得为 0）| `below uv` | 0 个或多个 own frames；own 部分不得出现 TALLY/GONE。

规范编码器对编号包**省略**全零报告部；解析器接受显式的 `0x00 0x00` 前缀（上游宽松性，已在 KAT 中固定）。`below` 是相对发送端水位的回退量：接收端水位为 `pn - below`；`below > pn` 的上游 `onPacket` 直接丢弃。

| 类型 | 名称 | 负载（按顺序，整数除注明外为 uv） |
|---:|---|---|
| 0x01 | STREAM | `flags u8`（仅 bit0=FIN，其余位忽略）| `id` | `offset` | `len` | `data[len]` |
| 0x03 | MAXDATA | `id` | `max`（id=0 为连接级额度） |
| 0x04 | RESET | `id` | `code u8` |
| 0x05 | OPEN | `id` | `alen u8` | UTF-8 `addr[alen]` |
| 0x06 | PING | 无负载 |
| 0x07 | REPAIR | `first` | `span` | `k` | `seed u32 BE` | `len` | `coded` |
| 0x09 | ACKFREQ | `seq` | `every` | `delayMicroseconds` |
| 0x0A | DATAGRAM | `id` | `len` | `data[len]` |
| 0x0B | MEMBER | `index` | `offset` |
| 0x0D | TALLY | 见第 4 节 |
| 0x0E | WINDOWS | `streamWindow` | `connectionWindow` |
| 0x0F | GONE | 无负载（仅报告部） |

没有 `0x0C`/SEEN 帧，遇到即 `stream: unknown frame type`。解析怪癖：REPAIR 的 `coded` 只读取 `min(声明 len, 65536)` 字节且不额外要求声明 len 不超过剩余；本库按上游实际行为实现，相关 KAT 覆盖 65536 截断与规范重编码。

## 4. TALLY 与确认语义

TALLY 是报告部中的完整快照，wire：`0x0D | largest uv | (largest+1-settled) uv | (largest+1-next) uv | (2*stripeCount+more) uv | stripes...`（`tally.go:70-180` 与 `conn.go` 的 report 组装）。`largest` 是收到的最大包号；`settled` 以下不再等待；`next` 以下从水位起全部到达/重建。stripe 项先写 gap uv（首项 `largest-first`，后续 `first-prev`，必须非零合法），再写状态：0 表示 whole；否则 `packets+1 uv | repairs uv`。限制：至多 32 个 stripe，packets ≤ 256，repairs ≤ 1024，packet number ≥ 1；bounds 违反按 errShort 处理（本库编码时抛 `ArgumentOutOfRangeException`，解码抛 `StreamWireException`）。

本切片的确认策略：

- 接收端对每个有效编号包（含重复包）立即发一个 report-only TALLY：`Largest=已收最大 pn`、`Settled=Next=min(recvNext, Largest+1)`、`Stripes=[]`、`More=false`。自己发出的编号包不携带 TALLY。
- report-only 包不会引发新的 TALLY；`GONE` 触发连接关闭；`Tally.Largest > 已发最大 pn` 时按上游发 GONE 并关闭（`tally.go:322-334`）。
- 发送端按单调不减原则采用 TALLY，并把所有 `pn < Next` 的未确认包退役（比上游的 `Settled` 更保守，适配本切片无 FEC 的 ARQ；已实现测试 `TallyRetiresOnlyPacketsBelowItsNextWatermark`）。
- 发送时 `below = pn - watermark`，watermark 取最早未确认发送包号（没有则取当前 pn）。收到包的水位 `pn-below` 推进 `recvNext`；`pn < recvNext` 或已在乱序集合中的视为重复，不重复交付但仍确认。

## 5. 连接与流状态机（本库实际实现）

### 5.1 选项与默认值

`StreamConnectionOptions`（与上游 `conn.go:110-126,176-177` 对齐）：`IsClient=true`、`StreamWindow=8 MiB`、`ConnectionWindow=32 MiB`、`SendBuffer=8 MiB`、`MaxPacketSize=1200`、`MaxStreams=1024`、`RetransmitMilliseconds=200`、`NowMilliseconds`（默认 `Environment.TickCount64`）。校验：两个窗口 >0，`MaxPacketSize` 128..65535，`MaxStreams>=1`，`SendBuffer>=1`，重传间隔>=1。

### 5.2 流标识、OPEN 与接受

- 客户端本地流号为 1,3,5,...，服务端为 2,4,6,...；对端流号必须奇偶相反且非 0，受 `MaxStreams` 限制。
- `StreamConnection.Open(string address)` 要求 UTF-8 字节长度 ≤255、连接未关闭；创建本地流并排队 OPEN；`Address` 初始即目标地址串。
- 收到对端 OPEN：已有未知对端流先按对端奇偶自动创建（STREAM 先到也会自动创建）；若地址为空且未接受则设地址并把流放入接受队列（容量 64，溢出则 reset code 1 即 DialFailed）；`AcceptAsync` 返回队首。`Accepted` 表示已入队/已可接受；本库没有显式 accept 动作，`AcceptAsync` 取到即视为接受。
- 对端 RESET: 已有流被置重置并唤醒阻塞的读写；未知流的 RESET/MAXDATA 忽略。

### 5.3 发送、分段与流量控制

- `WriteAsync` 把数据拷贝进每流 SendBuffer 队列；`FlushPendingLocked` 在连接锁内组包：可发额度受每流 `peerMax - sendOffset` 与连接 `connPeerMax - connSent` 限制。STREAM 数据按 `MaxPacketSize` 扣掉 33 字节最坏帧头（`StreamFrameOverhead`）及当前包头后分块；空闲时先补 OPEN，再补控制帧（MAXDATA/RESET），然后按轮转顺序发各流数据。
- `CompleteWrites()` 记录 FIN 偏移；FIN 随最后一段数据或单独零长度 STREAM 发出；之后不能继续 Write。
- 默认窗口下不发 WINDOWS；构造时若配置非默认窗口，首个包带 `WINDOWS(StreamWindow, ConnectionWindow)`。收到 MAXDATA：id=0 时置 `connTold` 并在更大时抬升连接额度；流级在 `max >= peerMax` 或尚未告知过时更新 `peerMax`（不会回发 MAXDATA）。收到 WINDOWS：若尚未被 MAXDATA 告知连接额度则采用其中的连接额度；流默认额度设为 `StreamWindow` 并应用到尚未单独告知额度的流。
- 接收端在 `ReadAsync` 消费字节后更新额度：流级当 `consumed+window >= recvMax + window/8` 或 `consumed >= said + max(window/8,1)` 时 `recvMax=max(recvMax, consumed+window)` 并入队 `MAXDATA(id, recvMax)`；连接级以 `consumed+ConnWindow >= connRecvMax + max(free()/8,1)` 更新并入队 `MAXDATA(0, next)`（按上游 `conn.go:1714-1759` 的固定窗口近似）。
- 接收端收到 DATA：`end=off+len`；若已发/已收 RESET 仍按上游把 `end>recvHigh` 的增量计入连接接收量但不交付；若 `end > recvMax + max(8 MiB, StreamWindow) - StreamWindow` 则发 RESET code 2（FlowControlViolation）。窗口内推进 `recvHigh`，FIN 记录 `recvFinOffset=end`；若 `end>recvNext && len>0` 且 `off>recvNext` 则把段存乱序 `SortedDictionary`，否则裁掉已收部分立即入读队列并吸收相邻居段。
- `ReadAsync` 先返回缓冲数据，FIN 后返回 0（EOF）；空缓冲返回 0；收到 RESET 抛出带 `Code` 的 `StreamResetException`；本地或 GONE 关闭抛出 `StreamConnectionClosedException`。

### 5.4 发送确认与重传

- 每个编号发送包以完整字节数组存入 `_unacked`，首次发送时记录时间。`Tick()` 由调用者周期驱动（interop harness 每 50 ms），对 `now-lastSent >= RetransmitMilliseconds` 的未确认包按原字节重发并刷新时间/次数；由于包内 `pn/below` 保持原值且水位策略保留最早未确认包，接收端能接受重传。
- 收到单调 TALLY 后退役 `pn < Next` 的包；`UnacknowledgedPacketCount`、`LastSentPacketNumber` 暴露内部状态供测试/诊断。未实现 RTT 估计、指数退避、按丢失间隙立即重传、FEC 修复或拥塞控制。
- `Reset(code)` 排队一个 RESET 控制帧并清空待发数据，读/写阻塞者被唤醒并以重置异常失败；本地 `Close()` 关闭连接、唤醒所有等待并令后续操作失败。收到 `GONE` 调用内部关闭。

## 6. 公共 API 概览

- `StreamProtocol` / `StreamFrameType` / `StreamResetCodes`：常量与枚举（`CapStream=1<<3`、默认窗口 8/32 MiB、`FlagFin=0x01`、`StreamFrameOverhead=33`、reset code 1..4 等）。
- `Uvarint`（TryRead/Write/EncodedLength/Encode）、`OuterStreamFrame`（Encode/TryDecode）、`StreamFrameCodec.Decode`、`StreamFrame` records（`StreamDataFrame`、`MaxDataFrame`、`ResetFrame`、`OpenFrame`、`PingFrame`、`RepairFrame`、`AckFrequencyFrame`、`DatagramFrame`、`MemberFrame`、`WindowsFrame`、`GoneFrame`、`TallyFrame`/`TallyStripe`）与 `StreamPacket`（Create/CreateReport/ReportOnly/Parse/Encode）。
- `StreamConnectionOptions`、`StreamConnection(StreamConnectionOptions, Action<ReadOnlyMemory<byte>> send)`：`Open`、`AcceptAsync`、`ReceivePacket(ReadOnlySpan<byte>)`、`Tick`、`Close`，属性 `IsClient`、`IsClosed`、`LastSentPacketNumber`、`UnacknowledgedPacketCount`。`send` 在状态锁外同步调用（允许重入），不拥有/不加密数据报；`ReceivePacket` 对格式错误静默丢弃，不抛 `StreamWireException`。
- `StreamChannel`：`Id`、`IsLocal`、`Address`、`Accepted`、`WritesCompleted`、`IsReset`、`ResetCode`，`WriteAsync`、`ReadAsync`、`CompleteWrites`、`Reset`。
- `StreamWireException`、`StreamResetException(Code)`、`StreamConnectionClosedException`。

## 7. 与上游的已知差异 / 未实现项

1. **无 FEC/ARQ 增强**：不生成 MEMBER 或 REPAIR、不读取并利用 REPAIR 数据、不维护 stripe、不按丢包调节冗余。REPAIR 仅解析；MEMBER、DATAGRAM、ACKFREQ、PING 收到后忽略。发送端 `below` 使用最早未确认包而非上游 stripe 水位。
2. **无链路层职责**：隧道握手、会话加解密、外层报文字段、`FieldReport` 链路确认、pacing/拥塞控制、路径估计、分片/重组、FEC 均不在本库；真实互通时报告字段必须由调用者实现（harness 已演示）。本库自身产生的 STREAM 包会进入调用者注入的隧道发送回调，但库不知道 tunnel ACK 或 RTT。
3. **简化 ACK**：每个收到编号包立即发 report-only TALLY，未使用上游的 8 包/5 ms 阈值、ACKFREQ 协商、批量确认、stripe 报告；不发送编号 TALLY。上游自己的 TALLY 中 `Stripes=[]` 报告可被本库解析/采用，但本库不利用 stripe 修复。
4. **简化重传**：固定 200 ms `Tick` 重传；无 RTT/变困难退避、无早期重复确认重传、无丢失检测/拥塞控制；`Tick` 需要调用者驱动，不是后台线程。
5. **简化窗口**：接收窗口固定为配置值（上游 `stream.go:336` 的 reader pacing/adaptive window 未实现）；连接窗口更新用固定阈值近似；控制帧与数据发送顺序为最小实现，不保证与上游逐字节相同（仅在独立实现内自洽并满足上游线格式）。
6. **无流级 API 完整覆盖**：未提供半关闭读、上游 `Stream` 统计、datagram 收发、UDP 目标 (`udp:`) 处理、dial/转发逻辑、DNS/SOCKS5；没有 CLI/现有 SOCKS5 接入，也未改现有项目。
7. **角色覆盖**：库支持 `IsClient=false` 的偶数流/对端奇数流路径并有单测；真实上游互通只验证了 **C# 客户端 → 上游 Go relay 服务端** 方向，未验证上游客户端连接本库作为服务端。
8. **测试边界**：全部在本机 loopback、无丢包/乱序/延迟、默认 1200 包大小；未跑 netem、跨机、Windows 防火墙、AOT 发布后的真实二进制；未做压力或长稳测试。
9. **G3**：本切片提供上游兼容 wire 与最小端到端闭环证据，可报告“上游 streams relay 回显互通（限上述范围）”，但**不能**宣称完整 streams 兼容、G3 通过或可替换 TSMS/1。

## 8. 验证与复现

- Release 测试：`dotnet test tests/TsubasaSharp.UpstreamStreams.Tests/TsubasaSharp.UpstreamStreams.Tests.csproj -c Release --nologo -v minimal` → **22 通过 / 0 失败 / 0 跳过**（12 个状态机测试 + 10 个 KAT 测试）；日志 `docs/dev/evidence/m3-upstream-dotnet-test-release.log`。
- KAT：`tests/TsubasaSharp.UpstreamStreams.Tests/Vectors/m3-streams-kat.json` 来自上游 `internal/stream` 的只读 overlay 测试生成器 `benchmarks/oracle-upstream/m3/m3_streams_kat_generator_test.go`（未复制上游源码进产品仓库）。复跑：在 `C:/CaChe/tsubasa-ref` 用 overlay 把生成器映射到 `internal/stream/m3_streams_kat_generator_test.go`，设置 `M3_STREAM_KAT_OUT`，`go test -overlay <overlay.json> ./internal/stream -run TestGenerateM3StreamKAT -count=1 -v`。本次重生成结果与仓库向量 JSON（忽略 `generatedAtUtc`）**逐内容相等**：18 uvarints、19 frames、9 packets、2 quirks、18 rejects；日志 `docs/dev/evidence/m3-upstream-kat-generator-regen.log`。
- 真实上游 relay 回显：`scripts/interop/m3-upstream-run.ps1 -PayloadBytes N`（从 `C:/CaChe/tsubasa-ref` 以 Go overlay 不介入的普通构建生成 relay harness，然后构建/运行 C# harness）。4 KiB、128 KiB、1 MiB 全部 `equal=True`、`EXIT=0`，日志 `docs/dev/evidence/m3-upstream-interop-{4096,131072,1048576}.log`，测量摘要见 `docs/dev/benchmarks/m3-upstream/README.md`。
- harness 位置：`scripts/interop/m3-upstream-relay/main.go`（Go 测试程序：PSK 为字节 1..32、启动 TCP echo 与上游 `relay.NewServer(..., Config{Streams:true, Dial:...})`，打印 `READY udp=... echo=...`）；`scripts/interop/m3-upstream-client/Program.cs` + `.csproj`（C# 测试客户端：既有 Protocol 握手/会话 + 新库 + `FieldReport` 字段；`--relay-exe`、`--size`）。这些是测试 harness，不是产品代码，不进入解决方案/CLI；运行脚本重新生成的 relay `.exe` 由 `scripts/interop/m3-upstream-relay/.gitignore` 忽略，不进入仓库；临时诊断日志已清理。
- 失败/边界：修复前 128 KiB 超时（见 evidence notes，20 s `TaskCanceledException`，无数据丢失环境）；没有做丢包/接收窗口极限之外的负面互操作测试；上述未测项不得记为通过。
