# tsubasa streams 层中文规范草案：线格式与行为

> 状态：M0 规范补充草案，非已完成互操作验证声明。
> 上游依据：只读快照 `C:/CaChe/tsubasa-ref`，HEAD `808c8d6b231d4e1fc29f75843717d72ce63227ff`（2026-12-24 核对）。引用路径与行号相对上游根目录。
> 重要边界：`PROTOCOL.md` L126 明确说 stream layer 尚未在协议文档中规范。因此除外层能力与 STREAM 帧的少数**协议明文**外，本文件绝大部分是**Go 参考实现观察**，并非稳定标准；固定快照、做逐字节向量与互测后才能当作我等实现目标。

## 0. 证据等级与范围

| 标签 | 含义 |
|---|---|
| **【协议明文】** | `PROTOCOL.md` 明确规定的外层承载/能力，例如 bit3、bit4、bit5、外层 `0x0F STREAM` 帧。 |
| **【Go 参考】** | 从 `internal/stream/*.go`（以及相关 `internal/fec`、`relay/streams.go`、测试）读出的当前确定性行为。线格式兼容必跟它对齐，但上游未把它提升为稳定的协议规范。 |
| **【推断】** | 由加密/承载边界或代码结构得出的实现推论，需要互测或安全审查确认。 |
| **【未决/待验证】** | 文档/注释与实现相矛盾、规范没写、或我方尚未确认/未实现的事项。 |

本文所述是 **streams 层自己**的 packet/frame/ACK/FEC/流控/拥塞算法；不是隧道会话层的 `sid`、`counter`、`NACK`、报告字段或外层 FEC。外层协议见 [v2-wire-zh.md](v2-wire-zh.md)。

【协议明文】**外层承载**：客户端协商 capability bit3（streams）后，可在隧道 `STREAM` 帧里携带流层 packet；bit4 允许在流上传 UDP 数据报；bit5 表示只转交 `packet` 而**不修复、不排序**（`PROTOCOL.md` L126–128、L247）。bit5 的转发者不是流层端点。

## 1. 角色、会话与标识

- **一条 stream connection** 是客户端与同一服务器之间的一对逻辑双向通道集合，由客户端抽取的 `token u32` 命名；它可跨越该服务器的多次 session 重握手存活（换握手后客户端发流层 PING，服务器随之更新回复用 session）。换服务器、或新 session 不再支持 streams 时丢弃该 stream connection（`relay/streams.go:12-14,439-449,668-687`）。
- 每个 **stream** 有 64 位 `id`，客户端开奇数（1,3,5,…），服务器开偶数（2,4,6,…），0 非法；每端维护自己的 `nextID`，增量为 2（`conn.go:384-388`；`Open` L604–618）。接收方自动按奇偶校验对端发来的 id，超过 `MaxStreams`（默认 1024）的流不建。同一连接内 id 不复用。
- 一个逻辑 stream 是**双向**的：每个方向各自维护 64 位字节偏移空间、发送序列和流量控制；`OPEN` 由发起方带目标地址（TCP 为地址字符串，UDP 为 `udp:host:port` 前缀），`STREAM` 帧带目标 `off` 与数据。上层 TCP 应用连接由 relay 客户端每个连接打开一个 stream，服务器接受后连接目标并双向 splice（`relay/streams.go:5-14,248-270,395-420`）。
- 流层不重新加密也不加独立 MAC：加密/整包认证由外层会话 AES-GCM 提供。FEC 是擦除码，不做独立认证；重建出的包最终仍应经帧解析校验，不能把“能在 GF(256) 解方程”当成真实性证明。【推断】
- 本文所有“发送/收到”都以一个 `Conn` 端点为视角；两端的 packet number、TALLY、重放/去重状态、窗口和估计器相互独立。

## 2. 外层承载、字节预算与 MTU

### 2.1 外层 STREAM 帧

【协议明文】隧道 `frame type=0x0F`：`length u16 | token u32 | packet[length]`（`PROTOCOL.md` L247；文中数值字段大端）。`length` 只计 `packet`，不含 `token` 与外层填充；外层 `frame header` 最少 7 字节（type 1 + length 2 + token 4）。

【Go 参考】一个流层 packet 装入一个外层 `STREAM` 帧，由外层 `link.AppendStream` 发送；外层不把流层数据再切成 `FRAG`、不交给隧道的外层 FEC、也不因丢掉一个数据报而在隧道层重排。对端 `EventStream(token,data)` 把 `packet` 交给对应 `Conn.Receive`，由流层自己处理去重/FEC/重排（`internal/frame/frame.go:200-236,456-475`；`relay/streams.go:654-665`）。外层 `padTo` 的零填充位于 `length` 之外，**不属于流层 packet、不参与流层 FEC**。

### 2.2 `MaxPacket` 与可用 payload

【Go 参考】`link.MaxStreamPayload()` 是动态函数，不是固定 1200：relay 每包组包时读取当前 session 的链路（`relay/streams.go:123-138,584-605`）。其计算（`link` 中 `MaxStreamPayload` / `AppendStream` 预检，L681–733）可写成：

```
top         = 当前允许的最大外层 UDP payload（部署 -mtu，参考默认 1452；被 sizes 窗口限制时可降为 Win.Lo - 1）
outer_oh    = 28（会话 AEAD）+ 当前 look/obfs 的外层开销（无=0；obfs=17；QUIC look: 发送方向 client=9/server=1；TLS-record 外层=5 等）
stream_hdr  = 7                       # 外层 STREAM 帧 type+length+token
tunnel_rsv  = 41 若当前必须附带一个隧道 report 字段，否则 0
MaxPacket   = top - outer_oh - stream_hdr - tunnel_rsv
```

- `tunnel_rsv=41` 来自外层字段布局：`report` value 37 字节 + field tag/len 2 + fields 总长 u16 2 = 41；它是**隧道报告字段**的预算，不是流层 `TALLY`。
- 常用例子（未落入 sizes 丢包窗且不需要顺带报告）：默认 1452 裸 tunnel → `1452-28-7 = 1417`；加 17 字节 obfs → `1400`；无 obfs 但欠隧道报告 → `1376`；obfs + 报告 → `1359`。QUIC look 客户端（+9）与服务器（+1）各自算出不同值，不能统一用某个固定数。
- C# 应把 `MaxPacket` 作为每包的回调/动态参数，并按**该包实际发送方向**的外层开销计算；不能把 1452/1417/1400 写成协议常量。离线单测/无 relay 的裸 `stream.Config` 默认 `MaxPacket()` 为 **1200**（`conn.go:125-127`），与部署 relay 不同。
- 【Go 参考】`MaxDatagram() = MaxPacket() - 64`（`datagram.go:30-44`）。64 预留 pn、缺省 `DATAGRAM` 帧头与夹带短报告的空间。

### 2.3 外层 bit4 datagrams（摘要）

【Go 参考】stream 打开到 `udp:host:port` 时，服务器保持 UDP socket，流上使用 `DATAGRAM` 帧传单个数据报，语义类似 RFC 9221/9298。它**只发一次、不重传、不乱序恢复**；应用自己处理丢失。但它与流数据共享同一路径的拥塞窗口/ pacing，丢失计入路径估计；突发尾部可被 tail repair 在一个 RTT 内重建。待发队列满（全体 64 个）或排队超过 `datagramMaxAge=50ms` 时丢最旧；每流最多缓 64 个已到未读（`datagram.go:13-34`）。无 bit4 时这不是可用行为。

## 3. 流层 packet 线格式

### 3.1 总体布局

```
streamPacket = [ reportPart ] [ ownPart ]
reportPart   = 0x00 | reportLen(uv) | reportFrame{reportLen 字节}
ownPart      = pn(uv) | below(uv) | frame+
reportFrame  = TALLY | GONE                 ; 仅这两类可出现在 reportPart
```

来源：`internal/stream/wire.go:10-35` 的格式说明与 `parsePacketInto` L185–210、`parseFrames` L238–304。

- `uv` 是 Go `binary.Uvarint` 的无符号 varint（LEB128，最多 10 字节按 64 位值），编码时用最短形式。`seed u32` 是全文中明确的定宽**大端**值；`length`、`pn`、`off` 等均为 uv。
- `pn` 从 **1** 起，由每个端点对其发送的 numbered packets 独立递增；因此 ownPart 首字节绝不为 0。首字节 `0x00` 专用于引出 reportPart：先读 `reportLen`，再读恰好那么多字节的报告帧，剩余才是 ownPart。
- reportPart 可有可无；可以只有 reportPart（report-only packet）；也可以 reportPart 后跟 ownPart。**若长度到最后只剩 reportPart，就没有 pn/below**，不占 packet number，不要求被 ACK，不属于任何 stripe。
- ownPart 必须有 `pn>=1`、`below<=pn`。正常发送至少包含一个普通 frame；但 Go 的 `parsePacketInto` 并未显式拒绝“只含 pn/below、frames 为空”的空壳（会返回 pn、below、空列表）。合法发送不应生成这种包，接收端是否拒绝需互测或加固（未决）。`below = pn - watermark`；watermark 是发送端“最老的尚未确认整条的 stripe 的首包号”，没有未完成 stripe 时取当前 `pn`（`stripe.go:337-350,372-387`）。因此 `below` 不是累计 ACK 号，也不能大于 pn；接收方用它打开/推进保留窗口，至少满足 `pn-below` 前的内容已无需保留。
- 报告部分只能出现报告帧（TALLY/GONE），ownPart 不能出现报告帧；放错部分、未知 frame type、截断、字段越界都会令**整包解析失败**（`wire.go:240-297`；`conn.go:805-810`）。实现不应部分应用一个失败包的帧。

### 3.2 帧类型与字段

下表全部是 `ownPart` 的普通 frame（TALLY/GONE 见 §3.3）；除特别标明外，字段均为 uv：

| type | 名称 | frame 内容（紧随 type） |
|---:|---|---|
| 0x01 | STREAM | `flags u8 \| id uv \| off uv \| len uv \| data[len]`；`flags & 0x01` 为 FIN，其余位当前发送置 0、接收只测试 bit0（未规定拒绝其他位，见未决）。 |
| 0x03 | MAXDATA | `id uv \| max uv`；id=0 表示整条连接的绝对信用上限，非 0 表示该 stream 的绝对上限。 |
| 0x04 | RESET | `id uv \| code u8`。 |
| 0x05 | OPEN | `id uv \| alen u8 \| addr[alen]`；addr 为不含 NUL 的字节串（relay 用目标字符串，UDP 目标带 `udp:` 前缀）；Go `Open` 拒绝 >255 字节地址。 |
| 0x06 | PING | 无 body；请求对方报告当前 TALLY，并让带它的 numbered packet 可推进 watermark。 |
| 0x07 | REPAIR | `first uv \| span uv \| k uv \| seed u32(大端) \| len uv \| coded[len]`。 |
| 0x09 | ACKFREQ | `seq uv \| every uv \| delayUs uv`；告诉对端应多久/多迟 ACK 本端所发 packet。 |
| 0x0A | DATAGRAM | `stream uv \| len uv \| data[len]`；一次性不可靠数据报。 |
| 0x0B | MEMBER | `index uv \| off uv`；index 是该 packet 在 stripe 成员内的序号，off=`pn-first`。 |
| 0x0D | TALLY | 只可出现在 reportPart；布局见 §3.3。 |
| 0x0E | WINDOWS | `streamWindow uv \| connWindow uv`；发送方的初始流/连接接收窗口（两端初始未声明时按默认 8 MiB / 32 MiB 猜）。 |
| 0x0F | GONE | 只可出现在 reportPart，无 body；告知“你报告的最大 pn 大于我实际发过的，你面对的是旧连接状态”。 |

来源：`wire.go:36-50`、`parseFrames` L246–297、`append*` L112–176。注意 `wire.go` 顶部注释 L22–35 列出“SEEN 0x0C”和旧 TALLY 项，但当前**没有 fSeen 常量、没有解析 SEEN 的分支**，`parseFrames` 的 default 会拒绝 0x0C；不要把注释里的 SEEN 上线。

**MEMBER 的放置**：当前发送端在 `sendPacket` 最后才追加 `MEMBER`（`conn.go:1534-1543`），接收 `memberOf` 扫描 frames 中首个满足 `off < pn` 且 `index < 256` 的 MEMBER（`conn.go:899-906`）。因此互操作发送应始终“每条属于 stripe 的包恰有一个 MEMBER，且放最后”；不要利用接收器较宽松的扫描位置。无 MEMBER 的 packet 不属于 stripe（见 §4.2）。

**未知 frame/flags**：当前 Go parser 对任何未列出的 type 都返回 `unknown frame type`（整包失败），并不具备隧道层那种“忽略未知帧”的语义。STREAM 的未定义 flags 位被忽略而非拒绝（`_ = flags&1` 后的行为）；新实现不应发明已知码的额外语义。

### 3.3 TALLY / GONE / 报告帧线格式

`TALLY` 是**全量快照**，不是增量 ACK 表。顶层固定开头：

```
TALLY    = 0x0D
           largest uv                ; 已收到的最大 numbered pn
           largest+1-settled uv      ; settled = 该 pn 以下不再等待迟到的 pn
           largest+1-next uv         ; next = watermark 起连续已到达/已重建的下一 pn
           nAndMore uv               ; (n << 1) | more，more 为最低位
           stripeEntry[n]
stripeEntry = gap uv | 0                         ; whole=true 的已整条 stripe
            | gap uv | packetsPlus1 uv | repairs uv ; whole=false
            第一个 gap = largest - first；其后 gap = first - 前一个 stripe.first
```

来源：`internal/stream/tally.go:41-69,70-92`（`tally` 结构、`appendTally`）。**注意** L63–64 的旧注释仍写有 `missing/bytes/ahead` 等字段，但实际 writer/reader 并不包含它们；应以 `appendTally`/`readTally` L70–130 为准。

- 值校验：`settled <= largest+1`、`next <= largest+1`、`n>>1 <= maxStripesNamed=32`；否则报告丢弃。`settled`/`next` 可低于 watermark 时由实际接收状态夹取。
- stripe 条目按 `first` 递增排列；第一个用 `largest-gap`，后续用 `prev+gap`。`whole=1` 只编码一个 uv `0`；否则 `packetsPlus1-1` 是该条已持 original packets 数，`repairs` 是已持 repair 符号数；校验 `packets<=256`、`repairs<=1024`，first 非 0。`more=1` 表示还有超过本次列出的 32 个 stripe，收到方不能把未列出的都当作不存在。
- `GONE` 无 body；接收方一旦读到 peer 的 `largest > 自己实际发过的最大 pn` 会关闭连接（`conn.go:927-929`; `tally.go:322-326`）。典型用途是重连后 old report 来到新连接。
- report-only packet 不递增 pn、不进入 FEC；TALLY/GONE 都只在报告部分。

### 3.4 TALLY 语义与接收状态

【Go 参考】`arrivals`（`tally.go:133-265`）维护：`top` 最大到达 pn、`settled` 不再等待的界、`next` 从 watermark 起连续到达或重建的界、`here` 记录等待窗口中的缺口，以及历史上被 settle 越过的 `passed/gone` 计数。

- 乱序上界测量：`arrivalSpan=4096` 个到达 top 标记，`lateSpan=512` 次乱序到达。接收方按近期实测最大乱序时延 `lateness`，把低于 `now-lateness` 的 top 标记之前的编号 **settle**，而不是拍脑袋固定等 N 个 RTT。`settled` 一旦越过缺口，该编号就不再等，计入 `gone`；`next` 则只在编号真正到齐或重建整条后开辟。
- `largest`、`next`、`settled` 是接收方的接收事实 + 等待策略；发送方用它们决定哪些包已到达、哪些被宣告丢失、哪些 stripe 已整条（§4）。`TALLY` 是尽力而为、不编号、不确认的报告；下一次全量快照覆盖丢失的一份。
- 发送方处理（`tally.go:320-336`）：若报告三元组相对已记录状态任一倒退则忽略（迟到的旧报告）；否则更新并处理。`largest` 增大时把该 pn 对应的发送记录标为“对端已听”并推进 watermark 已知。`settled` 以后的 unacked 发送记录释放；`stripesHeld` 按 `next/whole/packets/repairs/more` 推演每条 stripe 的对端持有数量。

## 4. 可靠交付：重排、FEC、ACK 与重传语义

### 4.1 流水线编号、去重与重排

1. 每个 numbered packet 在发送前获得单调 pn，至少装一个 frame；只含报告时不消耗 pn（`conn.go:1555-1560`）。ownPart 可以同时包含多个 `STREAM` 帧（多个小写可合包）及控制帧；一个大的应用写会被切为多个 offset 连续的 `STREAM` 帧分布到多个 packet。
2. packet 层：接收器 `recvStore` 在 `recvHigh` 以上的 pn 范围保留到达标志和（若属于 stripe）原始 bytes；同一 pn 第二次到只看报告/计数、不再执行其普通帧（`onPacket` L838-894），不能重复交付应用字节。当前保留范围最多 `maxRecvSpan=1<<18` 个 pn，内存软上限 `recvCap=2*ConnWindow+4MiB`；超出或不能建立接收集合的 packet 被当作路径丢失（不确认），让发送方后续修复（`stripe.go:966-969`; `onPacket` L842-853）。
3. 字节层：每个 stream 在接收端按 `off` 重组。若 `off > recvNext`，数据放 `segs`（有序、按 offset 最长保留，重叠的短副本不覆盖长的）；若 `off <= recvNext`，只交付超过 `recvNext` 的尾段，并依次吸收已到达的后续段。`recvNext` 推进到连续字节末尾，才把顺序数据放入 applicaton readQ；重复/重传改变切分而产生的重叠字节被裁掉（`conn.go:1043-1105`；`stream.go:363-403`）。
4. 各种 frame 在包内按解析顺序应用到状态；`STREAM` 仅在接收应用 offset 重叠处理时去重。丢包缺的编号由 `settled` 宣告，不必等每个编号都“按序”到齐。

### 4.2 Stripe/FEC：线格式与生成规则

【Go 参考】`PROTOCOL.md` 未规范本层；以下是 `internal/stream/stripe.go` 与 `internal/fec` 的实际算法。重点：**没有按 pn 逐包重传**。丢的是 packet，修的是整条 stripes 中任意符号，接收方攒够任意 k 个 packet 等价符号（原包或 repairs）即可解出缺包。

#### 4.2.1 成员与分组

- 一个 numbered packet 的 ownPart 若含任意非 PING 普通 frame，就成为新/当前 stripe 的**成员**；`DATAGRAM` 只使包成为 member 但 `must=false`（允许不恢复）；其他非 PING 内容帧（STREAM、控制、...）是 `must=true`。纯 PING 包不是成员（`stripe.go:389-397`; `memberOf` 要求 MEMBER frame）。接收方根据包中 MEMBER 而不是推测确定它属于哪个 stripe。
- 一条 stripe 记录 `first pn`、`span`（末成员 pn−first，含中间 repair packet 的空隙）、`k` 成员数。打开条带中穿插的 REPAIR 不加入 `members`。
- 正常条大小在 `stripeSize()` 由 BDP/MSS 算得并夹在 **[64,256]** 个成员之间；若下一 pn 将令 span 达到 **maxStripeSpan=1024**（或更大）则强制关闭当前 stripe，以保证任意包/修复头能容纳且接收窗口有界（`stripe.go:76-119,424-437`）。
- 触发关闭的情况：达到大小上限、span 将超限、发送端停发/被窗口挡住超过 `stripeQuiet=2ms`、或从报告得知有 `must` 成员缺失需要开始生成 repair（`stripeClose` L448–464；`quietTimer` L740–763；`stripeReview` L574–606）。关闭后不再向该条追加新成员。关闭时若 `Config.TailRepair` 启用可预先发 tail repairs（§4.3）。

#### 4.2.2 编码：两块 symbol、混合系数

- 每个成员 packet 参与编码的是其 **ownPart 的完整实际字节**（从 `pn` 的第一个 varint 起，含 `below`、全部帧及末尾 `MEMBER`；不含 reportPart，不含外层 STREAM padding，不含 tunnel padTo）。接收方 `ownPart()` 把 reportPart 剥掉证实这一点（`wire.go:221-233`; `stripeRepair` 用 `p.b[p.own:]`）。
- 一个 pn 是两层/两个 source：`b=ownPart`，`half_len=(len(b)+1)/2`，`src = [ b[:half_len], b[half_len:] ]`。所以一条 k 成员 stripe 对一个 FEC Block 提供 **2k 个 sources**。丢一个 packet 丢它两个 source，因此最少需要 **2 × 缺失包数** 个独立 repair symbols；不是 k−已到包数个。源码 `stripeRepair` L689–703；`setTry` L1052–1057 做同样拆分。
- GF(256) 不可约多项式与隧道 FEC 相同：`x^8+x^4+x^3+x^2+1`（0x11D）。每个 source 独立加长度前缀 `u16 大端` 后补零到 `e = max_source(2+len(source))`；repair 的 `coded[e]` 是 `Σ_{i=0}^{2k-1} c[i] * source_symbol[i]`，逐字节 GF(256) 乘加（`internal/fec/fec.go:227-250`; `internal/fec/block.go:43-63`; `gf.go`）。
- **关键区别**：streams 用 `fillCoeffsMixed`（splitmix64），不是隧道外层/当前 C# `FecStripeEncoder` 的 xorshift64 系数流。`fec.Block.Repairs` 对第 r 个 repair（r 从 0 计数）先算 `seed = repairSeed(gen=0, r)`，再调用 mixed 生成 2k 个非零系数（`block.go:98-122`; `gf.go:211-238`; `fec.go:244-250`）：

```
repair seed:  z = uint64(uint32(r))                                  ; 高 32 位 generation=0
              z = (z ^ z>>33) * 0xff51afd7ed558ccd
              z = (z ^ z>>33) * 0xc4ceb9fe1a85ec53
              z ^= z >> 33; seed = uint32(z)                      ; seed 随 REPAIR 传输

coeffs mixed: x = uint64(seed) * 0x9e3779b97f4a7c15
              for each 8-byte output group:
                x += 0x9e3779b97f4a7c15
                z = x; z = (z ^ z>>30) * 0xbf58476d1ce4e5b9
                z = (z ^ z>>27) * 0x94d049bb133111eb; z ^= z>>31
                把 z 的每个为 0 的字节替换为 0x01（源码用 bit trick），
                否则保留该字节；按 little-endian 输出，末组只取所需字节。
```

源码精确位运算：`zero := ^((z&0x7f7f7f7f7f7f7f7f + 0x7f7f7f7f7f7f7f7) | z | 0x7f7f7f7f7f7f7f7f)`，`v := z | zero>>7`；因此是每个字节单独判断为 0 后置 1，并非整字为 0 才替换。需要逐字节互测，不能使用 xorshift 版本替代（`internal/fec/gf.go:214-238`）。

【我方现状】**不能复用** 当前的 `src/TsubasaSharp.Crypto/Fec/FecStripeEncoder.cs` 编码体来发 stream REPAIR：它实现的是 `internal/fec` 的 baseline xorshift（类注释 L8–16 自己声明 seeded/'mixed' 非 M0 baseline），没有 mixed 系数和 streams 的“半包拆分 + 接收解码器”。现有 `GaloisField256` 可作为域乘基础；需新增 streams 专用混合系数、Block 编码/解码与上游向量（例如 2k>8 的 interchange 向量必须覆盖）。

#### 4.2.3 修复头与接收重建

- `REPAIR(first, span, k, seed, coded)` 标识它属于 `first` 开头的条；`span`=末成员 pn−first、`k`=成员数（不是 source 数）、`seed`=上式；`coded` 长度就是 `e`（2 + 最大 source 长度），不是包数。头的最坏大小 `repairHeader=1+10+2+2+4+3=22` 字节（`stripe.go:107-109`）。
- 接收 `onRepair`（`stripe.go:975-1000`）仅接受 `1<=k<=256`、`span<1024`、`k<=span+1`、`coded` 非空、`first>=store.base` 且非 0；同一 first 的后续 repair 必须保持相同 `(span,k,e)`，最多保存 `2*k+8` 个，否则忽略。`first` 已在水印下/已整条时，过去符号通常丢弃并向发送方再报告 whole；迟到修复不得使早已交付数据重复。
- 接收 set 以 first 聚合：按各 pn 的 `MEMBER.index` 收集成员原始 ownPart（未到的为 nil）；当持有 repairs 数 >= 2×实际缺失成员数时，用 `fec.Rebuild(halves, repairs, e)` 解 GF(256) 方程。只有源/修复系数构成满秩、足以确定全部缺 source 时才返回；不独立时继续等下一 repair 或下一成员包触发重试（`setTry` L1032–1078）。修复的原始 members 到达也会触发重试（`setsOnData` L1019–1030）。
- 解出缺失 pn 的两个 source 后按顺序拼回整包，再送正常解析/帧处理（`onRebuilt` L908–918）。**重建包不算作路径新到达**：不增加 `onPacket` 的 path-arrival 统计、不以“原包到达”重复 ACK，只由 TALLY 的整条 whole 进度报告；其不可靠 `DATAGRAM` 不强制恢复（`must=false`）。
- 若某 pn 已到达但属于 `DATAGRAM` 且原来未保留 bytes（members 中 `must=false` 的，可被回收），集齐也无法重建该包，这是允许的。若某集永远解不出，需要发送方依据 TALLY 的 `missing/repairs` 补新 seed 的 repair；没有另一套 NACK。

### 4.3 何时发 repair / tail / probe（算法层）

发送器为每个 stripe 维护已收到/在途/对端持有估计与一个 `aim` 概率。每次要发时按**当下**的实测丢包率估算“当前未确认成员若丢， presently on-way repairs 够不够”，不够则发下一条新 seed repair。没有按 pn 的“重发第 7 包”机制；重传的观测等价物就是多补 independent repairs。

- **TailRepair 开启时**（relay 默认 `!NoTailRepair` 启用，`relay/streams.go:133,601`）：stripe 关闭即可预先补到一定成功概率。若发送端受应用限制（`c.limited`，没有比路径能发出的更多数据）则 aim=`sure=0.97`；若还有比路径能承载的更多待发数据则 aim=`bulk=0.5`。当发端随后静默、没有更多数据要发（2ms）或从 TALLY 得知缺失时，`size<=small=512` 字节的条纹（小请求/按键）提升到 `certain=0.999`，使小请求尽可能不被丢包拖一个 PTO。`TailRepair` 关闭时只有发现缺失才补（`stripe.go:35-59,88-105,438-488,466-474`）。
- **静默关闭**：连续 stop 2ms 关闭当前打开条；如果因**窗口挡住**关闭，仅给刚关闭条按普通 ahead chance 补并标 tail（之后允许这些 tail repairs 使用 cwnd 的 2 倍，ProbeRTT 期间除外，`windowOpen` L1313–1328）；如果是**没有更多要发**，对每条尚未 whole 的 closed stripe 都补到其 `sure()`（小条 0.999），并把 `tail=true`，防止响应尾部等待一个 RTT（`quietTimer` L726–763）。
- **从 TALLY 得知缺失**：若 `must` 缺失（`missing()>0`）且还没关条，立即关闭；按当前丢包估计给已缺的补到 `sure()`（当在途覆盖已低于 `doubt=1-sure` 时再 aim；小条仍 to certain）。若解方程已有足够修复但还没被报告 whole，且没有在途会再触发报告，会 poke 1 个 repair 以催报告（`stripeReview` L574–606；`need()` L327–335）。
- **PTO 无回音**：存在未 settled 的 numbered 数据且一个 PTO 到期，取最老 `must` stripe，令 `poke` 至少 4 个 repairs、并按当前 loss 直到使单包恢复概率达 sure 或至多 16 个（`stripeProbe` L657–686）；这些 probe 绕过 cwnd 和 pacing 发。PTO 两次重复等规则见 §4.4。
- 在途 repair 数上限 `4*len(members)+8`（`stripeGrants` L517–543）；每批连续发多少由 `stripeDue` 调用 `fec.Together()` 决定（SIMD 路最多一次多条）。首个修复偏 oldest stripe；不会把旧条压在最新条后。
- 收到一个已经 whole 的条的新 repair 或 sender watermark 滞后时，接收方会立即再发报告/whole 标记以纠正发送端认知（`stripe.go:984-990,1091-1096,401-410`）。
- `maxLoss=0.8` 仅表示修复概率计算采用的丢包率估计上限；`TailRepair` 关闭、超出接收缓冲、DATAGRAM 的不可恢复都属于设计内失败，不是协议违例。

### 4.4 ACK 频率、报告重复与 PTO

#### 4.4.1 何时 ACK

- 初始 `ackThresh=8`、`ackDelay=MaxAckDelay`（默认 5ms）。`fAckFreq` 由发送方计算并通告：`seq` 递增（接收只接受 `seq > 已见`），`every` 夹在 `[1,8]`，`delayUs` 夹到 `MaxAckDelay`（`onFrames` L939–944）。发送方按 `qwnd/(4*MaxPacket)` 夹 `[1,8]` 设置 every，按 `clamp(SRTT/4,1ms,MaxAckDelay)` 设置 delay；变化不大时不重发（`queueAckFrequency` L1193–1212）。
- 一个 numbered packet 带来新的 eliciting frame（非纯 MEMBER/TALLY，包括 PING/REPAIR/STREAM 等）就增加待确认计数；达到阈值立即 `ackNow`，否则在 `now+ackDelay` 定时发。`new top`/首次到达也会启动延迟报告；`settle` 越过缺口（按时间宣告丢包）或迟到包低于已 settled 的 eliciting 行为会立刻要求报告（`onPacket` L860–886；`onTimers` L1246–1251）。report-only packet 不触发 ACK 请求，也不增加待确认计数。
- 报告必须最终送达才让发送方释放状态，但协议**不逐条 ACK 报告**；它靠下一份全量 TALLY 覆盖。报告存在 `news` 时重发策略：`reportTimes(loss)` 为在测得丢包率下使一份报告到达概率≥sure 的份数、上限 `reportMost=16`；每条 stripe 首次 whole 时另保留 `reportRepeat=3` 次立即重发，间隔 `reportGap=clamp(RTT/16,2ms,20ms)`（`stripe.go:1098-1142`）。有新数据到来时停止空闲重复，随数据正常发；重复是状态重复，不会影响数据顺序/幂等性。
- 报告优先放在同一 packet 的 ownPart 前面；若立即报告 + 一个 repair/不可拆 DATAGRAM 装不下 MaxPacket，立即报告先单独发（无 pn），数据顺延；定时报告可只搭车，不硬占单独包（`sendPacket` 1501–1518）。报告与普通 packet 一样受路径拥塞计费；纯 report-only 在 pacing/拥塞窗口不允许发送数据时仍可发。

#### 4.4.2 Probe Timeout（PTO）

- `pto() = (SRTT + 4*RTTVar + MaxAckDelay) << ptoCount`；初始按 `InitialRTT=300ms`、`RTTVar=150ms`，方差下限 1ms/4，`ptoCount` 每次超时加 1、上限 10（`conn.go:1214–1245`；`internal/cc/view.go:45-47`）。
- 当有发送记录尚未被报告 settle（`listed>0`）且距最近 eliciting 发送 ≥PTO，设置 `probesDue=maxPTOProbes=2`，下一次发送循环允许 ignore cwnd/pacing 去发两条（优先补最老 must stripe repairs；无 must 时才是 PING 等），并继续等双倍时长。收到新的**对端回报并推进路径视图**时 `ptoCount` 归零（`conn.go:1128-1133` 附近 `look`）；因此 PTO 不是丢包的唯一检测，settled 报告中的失配也能驱动修复。

### 4.5 重新考虑“重传”

在本层，可靠流的丢包恢复有三类：① 从 TALLY 得知某条不完整→补发**新 seed 的修复符号**；② tail repairs（未丢先补）降低尾包延迟；③ PTO 无回音→probe repairs。**没有 TCP 式每包重传队列，也不对同一 packet bytes 无条件重发**。所以应用看到的 ordinal 字节是唯一、按序的；网络上的 REPAIR 不是旧字节，而是所有成员符号的线性组合。

## 5. 流控、流生命周期和关闭

### 5.1 窗口与信用模型（绝对累计值）

- 默认接收窗口：`ConnWindow=32 MiB`、`StreamWindow=8 MiB`（`conn.go:172-177`；若 Config 只填 ConnWindow，StreamWindow 缺省为 ConnWindow/4，最大流默认1024）。对端在收到 `WINDOWS` 前按默认值假设；本地 configured 与默认不同才在连接建立时发送一次 `WINDOWS(streamWindow, connWindow)`。
- `MAXDATA(id=0,max)` 是整连接允许接收到的**最高累计流字节偏移**；`MAXDATA(id=s,max)` 是流 s 的绝对上限；`WINDOWS` 是初始默认。它们都不是“再给 N 字节”的增量。接收方必须只增不减、忽略较旧值（`onFrames` L966–996）。
- 发送方 `connPeerMax` 初始 32MiB、各流 `peerMax` 初始流默认窗口；实际发流字节须同时满足连接未用信用与流 `sendLimit`。`creditLeft=connPeerMax-min(connSent,connPeerMax)`，`connSent` 只计 STREAM 应用字节，不是包数或 datagram。`sendLimit(left)`（`stream.go:263-273`）：

```
sendLimit(left) = min(peerMax, sendNext + left,
                      heardAt + (left + sendNext - heardAt) / 4)
```

`left` 是当前连接未用信用；`heardAt` 是最近一次收到本流 `MAXDATA` 时的 `sendNext`。含义：一个流在未从对端听到新窗口时，最多可用剩余连接信用的 **1/4**；即便很多流被应用暂停读取，也不能把连接窗口全部占住，其他流仍能前进。此前已放行的字节不能收回。
- 接收端 `recvLimit = consumed + window() + (recvHigh - recvNext)`（`stream.go:300-314`）：应用实际读走的 `consumed` 给信用；重排洞之前已经占住的乱序 tail bytes 不计入应用窗口，而由连接窗口兜底；`recvHigh - recvNext` 是洞后的已缓存量。收到比本端 `recvMax` 超过容忍量的数据会 `RESET(code=2)`，视为忽略流控；对端未收到本端 `WINDOWS` 前可能按默认窗口多发的容忍边界实现于 `onStreamData` L1057–1064。
- 应用读导致 `recvLimit >= recvMax + window()/8` 或 `consumed >= said + step` 时，在下一次 `queueWindowUpdates` 发新的 `MAXDATA(stream)`；`windowStep=8`，`step=max(ConnWindow/8,1)`。连接级 `connConsumed + ConnWindow >= connRecvMax + max(free()/8,1)` 时更新 `MAXDATA(id=0)`（`conn.go:1704–1758`）。所以对端可能必须等一个 RTT 的窗口更新，算法允许多发的一部分不等于额外信用；同步依赖依赖 `MAXDATA` 与ACK报告，不是只看发送缓冲。

### 5.2 自适应接收窗口

【Go 参考】`Stream.window()`（`stream.go:316-361`）：

- 在尚未观测到任何 RTT/应用读取前，窗口 = 配置的 `StreamWindow`（默认 8MiB），允许首飞一次填满。
- 随后按应用**读取速度**设窗口，而不是固定大窗口：`pace` 是每个 RTT 读取字节数的平滑值（时长为 RTT 的 trip 数；新样本取平均，读速下降时按 2^-trips 缓慢收缩）；`w = 4*pace + w/7`（即约 4.57×每 RTT 读数），下限 `FirstWindow * MaxPacket`（32 个包，`initCwndPackets=32` 来自 `internal/cc/rate.go:138-143`），上限仍是配置 StreamWindow。
- 因此暂停读取的流最多拿到一个较小窗口，不会永久占满全局连接窗口；应用恢复读取后，窗口至少一个首飞，能再被发送。已经许可发送的数据不回收。此机制纯本地接收端计算，`MAXDATA` 绝对值把变化带给发送方。

### 5.3 流生命周期与帧语义

| 动作 | 线行为/对端观察 | 来源 |
|---|---|---|
| Open | 本端分配 id（客户端奇数/服务器偶数）、地址队列；发送时若 `!openSent` 先发 `OPEN(id,addr)`（可与第一个 STREAM 同包，若空间够），随后数据。对端 `peerStream` 校验奇偶/上限，`OPEN` 首次被接受入 Accept 队列；Accept 队列满则 RESET code1。 | `conn.go:604-618,951-965,1015-1041,1827-1841`; `Open` L604–607 限制 addr<=255。 |
| Write/stream data | STREAM 帧的 `off` 是该数据在流中的绝对起始字节，`len` 是帧长度；发端 `sendNext` 前进，帧 overlapped 允许；接收按 off 重组。零长度数据的 STREAM 可仅用于带 FIN。 | `stream.go:98-128`; `conn.go:1043-1105,1842-1875`。 |
| CloseWrite / FIN | 标记写关闭，把 FIN 排在全部已写字节后：最后一个数据帧可同时带 FIN；无数据时也可单独 `STREAM(off=end,len=0,flags=1)`。FIN 属于 numbered member，走 FEC/ACK；应用 Read 在收到 FIN 且连续交付到 `recvFinOff` 后返回 EOF。再次 Write 得 closed。 | `stream.go:130-168`; `conn.go:1849-1875`; `stream.go:405-412`。 |
| Close | 本地标两向关闭：入站剩余 readQ 归入已消费、不再向应用交付；仍要发送已排队 FIN。对端收到 FIN 是半关闭，不自动发 RESET；双端 FIN 都确认、数据都交付才 reap。 | `stream.go:171-185`; `finished()` L405–412。 |
| Reset | `RESET(id,code)` 中止双向；发送/接收均报 `ErrReset`，未完成的读写立即失败。接收方将已收到/未来发送该流的连接信用按高水位回收，避免泄漏。code 由上层给；relay 使用 1=连接目标失败、3=目标连接失败/被 reset，核心 `resetStopped=4` 用于本地已关闭流还收数据，2=对端忽略流控。 | `stream.go:187-199`; `conn.go:997-1005,1047-1076,1878-1888`; `relay/streams.go:40-47,254-266,395-420`。 |

- **reap**：当 `resetRecv` 或 `resetSent&&resetAck` 已真，或者（写向 FIN 被 Ack 且无未发/未确认字节）且（收到 FIN、连续数据已到 FIN 偏移且应用已读尽/关闭读向）就释放 stream；进入 `forgotten` 以记住高水位一段时间，让迟到包回收连接信用而非误开新流。`forgotten` 超过 1024 时清超过 1 分钟的记录（`conn.go:1890-1925`）。
- **半关闭与迟到大包细节**：本地读向已 `Close` 后，若又收到超过当前 `recvNext` 的非空 STREAM，Go 实现会发 `RESET(code=4)`（`onStreamData` L1069–1076），这与上方 `Close` 注释“仍到达的确认并丢弃”并不完全一致；复刻时以测试对齐，不要只根据注释实现宽语义。漏收控制帧时没有独立的重传；repaired 成员/后续报告推进状态。
- **连接空闲/跨 session**：relay 服务器设 `IdleTimeout=2min`，客户端还设 `Keepalive=20s`；只要本端还有流且无未完成发送，空闲满 20s 会发流层 PING（带编号、要报告）以维持/探测。服务器不设 client-style keepalive，只负责看门狗超时关连接（`relay/streams.go:40-43,123-138,584-608`; `conn.go:1302-1309`）。新 session 对同一服务器/streams 可用时，客户端保持 Conn/token 并在握手后 `Ping()`；换服务器/不支持则 Close 旧 Conn。
- `MaxStreams=1024` 是当前对端可拥有的流上限；OPEN 没有被 Accept 且 accept channel 缓冲（64）满会被 reset code1。控制/数据在不可靠路径丢失均由外层会话保护或 FEC 恢复，流层没有额外重放会话。

## 6. 拥塞控制、pacing 与路径选择

### 6.1 估算器与预算

【Go 参考】stream 层自带逐包拥塞控制和 pacing，不是把可靠流直接压在应用 TCP 的拥塞控制上（`relay/streams.go:5-10` 明说）。`Conn` 持有来自 `internal/cc` 的路径 `Estimator`；relay 通过 `Config.Path` 返回当前会话 link 对应的 estimator，并把 tunnel 报告/V 观测喂回。实现是 BBR 风格 rate/pacing × cwnd 状态机（`internal/cc/rate.go`、`view.go`、`cc.go`）：估算带宽、min RTT、丢包/排队；此草案不展开 `cc` 内部参数，互通只需线协议，但性能/行为测试需与它对齐。

- `PV.Window` 是拥塞窗口（字节）。`windowOpen(size)` 条件为 `InFlight + size + Config.Overhead <= Window`；tail repairs 在非 ProbeRTT 时允许窗口变为 **2×Window**，普通 repair 不享受。`Overhead` 由 relay 给当前外层额外开销（stream layer 记账用；会话 AEAD/帧头等每个 packet 的固定外层开销），`emit` 把 `wire=len(packet)+Overhead` 加到 `InFlight`（`conn.go:1313-1328,1591-1620`）。
- `InFlight` 在 TALLY `settled` 推进或经流层 probe 释放时减少。`FirstWindow=32*MSS` 的初始窗口；拥塞/流控暂停区分 application-limited（流控挡住不被误报为应用限制）由 `cc` 的 Offer/Dry/Gap 接口处理（`sendAll` L1382–1462）。

### 6.2 Pacing 细节

- 发送后按下式推后 `nextSend`：`gap = (packet_len + Overhead) / PV.Pacing` 秒（Pacing 是字节/秒）；`nextSend += gap`。若 `nextSend` 落后于 `now` 超过 **2ms**，先把它抬到 `now-2ms`，所以长时间静默最多获得约 2ms 的欠账突发，不是无限额度。`Config.Reserve` 可再把 `nextSend` 推后（relay 用于 ACK/保留预算）（`conn.go:1591-1621`）。
- 循环允许包在到期前 `2*pacingQuantum=2ms` 内发；唤醒在到期前 `1ms`。所以每次唤醒发约一个 quantum 的份额，批量系统调用；`pacingQuantum=1ms`（`conn.go:153-162,1670-1676`）。
- 静默后短突发优化：当 `listed==0`（无在途要等的 numbered bytes）、backlog <= `maxShortBurst=256 KiB` 且 burst 额度用尽时，设置 `burstRate=backlog/(RTT/4)`，该突发（及其 tail repairs）的 pacing 至少用这个速率，使 ≤整条 RTT/4 的响应/请求不被低估计拖慢（`sendAll` L1398–1401；`emit` L1598–1609；测试 `TestResumeStartsNearTheRememberedRate` 等）。
- 发送优先级：`stripesReview` 先补 owed repairs（oldest stripe），再控制帧/新数据；owed repairs 先于新数据。真正发送时 reports 先写；如果立即报告和修复/不可拆 datagram 必须二选一，报告先单独发；纯报告不受窗口/pacing；PTO probe 绕过窗口/pacing；流数据通过 round-robin (`c.turn/list`) 保证多流轮转。

### 6.3 丢包/ACK 与估算器的关系

- TALLY 告诉**流层重传/修复**哪些 pn 已到、哪些要等、每条持有多少 symbols；`settle` 之后标记丢失，触发 repair。它不含时间戳、RTT、带宽；这些由 relay 的 `Config.Reporting` 把 tunnel path report 随流层报告发出，再由 `internal/cc` 的 estimator 观测（`tally.go:17-20`; `relay/streams.go:130-130,593-597`）。不要把 `TALLY` 当 RTT 样本。
- 接收方按收到的 packets（并非 repair symbol）把路径到达率计入 cc；重建包不计入 path arrival（`stripe.go:61-64`; `onRebuilt` L908–918）。`InFlight` 计入 wire bytes；丢的/迟到数据通过 settled/cc 丢失估计反馈，不由流层直接通知 socket 拥塞。

## 7. 小请求、尾包与短突发（行为汇总）

1. 小请求/响应通常一至数个 numbered packets；FIN 可与数据同包。小条总 own bytes <=512 时 tail aim=0.999，并把第 2 个 PTO probe 的 probability 也算进去，减少一个丢包要等 PTO 的尾延迟。
2. 发送端停止发业务达 2ms 会关闭打开条并补 tail repairs；若因窗口被挡住，只给刚关条普通 ahead 概率并标 tail（允许 cwnd 2×）；若无更多数据，所有未 whole 条补到 sure/certain。因此**不丢包时也会看到额外 REPAIR 包**，这是设计预期，不是错误重复。
3. 静默后 <=256KiB 的短 backlog 在约 RTT/4 内发完，而不是按旧 pacing 慢慢发；其 tail repair 同速率。
4. 丢包时不是仅在真实丢后恢复：tail 先补、估算器报告后补、PTO probes 最后兜底。对可靠性有保证的是最终补齐 `must` 成员+重排；时延不是协议承诺。

## 8. 关键参数速查

| 项目 | 值 | 来源 |
|---|---|---|
| default StreamWindow / ConnWindow | 8 MiB / 32 MiB | `conn.go:172-177` |
| stripe 大小 / span 上限 / 关闭静默 | [64,256] 成员 / 1024 pn / 2 ms | `stripe.go:76-94` |
| tail 概率 sure / certain / small / bulk | 0.97 / 0.999 / 512 bytes / 0.5 | `stripe.go:95-105,129` |
| small subtleties | maxLoss=0.8; reportRepeat=3; reportMost=16 | `stripe.go:106-118` |
| 接收重排记忆 | arrivalSpan=4096, lateSpan=512, maxStripesNamed=32 | `tally.go:30-39` |
| 接收保护 | maxRecvSpan=262144, maxRecvSets=4096, recvCap=2*ConnWindow+4MiB | `stripe.go:117-118,966-969` |
| PTO / probes | initial RTT=300ms+150ms; 2 probes; ptoCount≤10; MaxAckDelay=5ms | `cc/view.go:45-47`, `conn.go:147-152,1214-1245` |
| pacing | quantum=1ms; idle cap 2ms; maxShortBurst=256 KiB; windowStep=8 | `conn.go:146-171` |
| stream packet 保护/帧 | max frame overhead 32 bytes; MEMBER max 6 bytes; datagramOverhead=64 | `wire.go:109-110,138-140`; `datagram.go:30-34` |
| datagrams | 待发全连接64、每流未读64、排队50ms、只发一次 | `datagram.go:13-44` |
| idle/keepalive | server idle 2min；client keepalive 20s；forgotten 1min/1024 | `relay/streams.go:40-43`; `conn.go:1890-1912` |
| ackEvery / maxPTOProbes | 8 / 2 | `conn.go:146-150` |

## 9. 我方现状与未决问题

【我方现状】按 2026-12-24 本仓库静态清点，`src/` 下只有 `TsubasaSharp.Crypto`（以及其 tests/构建产物）；**没有** `internal/stream` 对应 C# 实现、STREAM 外层编解码、TALLY/FEC 修复、流控或拥塞。已存在的是通用 AES-GCM、X25519/HKDF、Argon2、ML-KEM 与基础 FEC 编码器；基础 FEC 的用途是隧道外层 baseline，并非本文件的 streams 混合系数 Block（详见 §4.2.2）。本轮未跑 `dotnet test`，也没有与 Go 参考做过线上互测。

未决/需要主代理与后续实现确认：

1. **稳定性**：streams 内部格式未进 `PROTOCOL.md`；只能以固定快照 `808c8d6...` 和 Go 测试为 oracle。任何上游升级都可能改变二进制的 coefficients、报告帧字段或定时器；实现前固定向量版本。
2. **C# 混合 FEC 缺失**：`FecStripeEncoder` 的 xorshift baseline 不能当 streams repair。需实现 `fillCoeffsMixed`、Block 任意 2k 源编码/解码、2×missing 符号逻辑、Gauss/GF 求解及上游向量；特别是 `seed` 生成与 zero-byte→1 位运算需逐字节比对。
3. **注释≠实现**：（a）`tally.go:63-64` 旧注释列了不存在的递增字段；（b）`wire.go:14,29` 的 `SEEN 0x0C` 在当前 parser 无实现且会被拒绝；（c）`relay/streams.go:8-10` 泛称 “retransmission” 但实际主恢复是擦除码 repairs，不是 TCP 式重传；（d）`Close` 注释说仍到达数据丢弃，但 `onStreamData` 会 RESET code4。这些应写测试定行为，不要直接照注释。
4. **严格性/扩展**：未知 stream frame type 目前整包拒绝（不是忽略）；STREAM flags 保留位目前忽略；MEMBER 的发送位置（最后）与接收扫描宽松（可先）不对称；TALLY 截断征求意见 `more` 语义复杂。C# 解码需按参考输入校验，不要随意发非最短 varint 或额外 flags。
5. **性能实现范围**：BBR 风格估算器、pacing quantum、burstRate、PTO、reports 多重复制是行为级要求，不是仅 wire 结构；需时间/丢包测试（Go `conn_test.go` 的 `TestBulkTransferUnderLossKeepsTheRate`、`TestHeavyLossStillDelivers`、`TestAcknowledgementsAreSparse`、`TestSmallWindowsAskForFrequentAcks`、`TestResumeStartsNearTheRememberedRate`、`TestRepairsRebuildAHeavilyDamagedResponse` 等可作行为用例）。
6. **安全与边界**：流层无独立 MAC；FEC 无可检测校验，损坏/伪造 repair（若会话端恶意或别处漏洞绕过 AEAD）可能变成解析失败/内存消耗。实现需限制 `span/k/repairs`、流数、接收缓冲与最大包长，设置拒绝而非崩溃。
7. **集成**：bit5 carried sessions 只转发 passive payload；跨 session token 保留依相同 server；session 重建时 `Ping()`；MTU/窗口/外层 overhead 必须由当前 session/link 回调而非常量。此部分尚未做任何我方实现。

## 10. 主要来源索引

- 外层：`PROTOCOL.md` §3.3（L120–129）、§5 表（L235–247）、§5.1 L253–264；`internal/frame/frame.go:200-236,456-475`；`link` 的 `MaxStreamPayload/AppendStream`（L681–733）。
- 核心：`internal/stream/wire.go`（packet/frame/格式）、`conn.go`（接收/发送/ACK/PTO/窗口/重传调度）、`stream.go`（API、偏移/重排、窗口、生命周期）、`stripe.go`（stripe/FEC 调度、接收重建、tail）、`tally.go`（TALLY/到达账本）、`datagram.go`（不可靠数据报）。
- FEC 数学：`internal/fec/block.go`（Block、Repair、Rebuild）、`gf.go:181-238`（baseline xor 与 mixed splitmix 系数）、`fec.go:227-250`（symbolSize/repairSeed）。
- 集成：`relay/streams.go`（token、config、idle/keepalive、splice/reset、session 切换）；`internal/cc/{cc,rate,view,pacer}.go`（估算器、窗口、pacing 输入）；`internal/stream/conn_test.go` 与 `stripe` 相关测试。
