# ADR：fake-TCP 的 TLS look、LinuxLook 与诱饵 TCP 栈

| 项 | 内容 |
| --- | --- |
| 状态 | **设计提案；FakeTcp 基础首片（`88cfd13`，62 项）与 v14 独立可靠状态机加固（`3cb0cd3`，FakeTcp 总计 83 项；当前本地全量 638 项、v19 全量 CI run `51678599292`（`eef41c1`）success）已落地；但本 ADR 的 TLS look、`synGate`、诱饵 TCP 栈、TCP look-site、M5 接线 A–F 均未实现**；2026-12-24（v19：无新增 M5 功能，AWS-LC 仅共享后端、基础 UDP fast path 与自动包长回滚不改变本边界）；不改变 [QUIC 首飞 ADR](quic-look-first-flight.md) 的边界。 |
| 上游 | 只读 `C:/CaChe/tsubasa-ref` @ `808c8d6b231d4e1fc29f75843717d72ce63227ff`；以下行号相对该快照。 |
| 本地 | `TsubasaSharp.Look` 仅 QUIC 首飞（117 tests，未接 CLI/relay/doctor）；`TsubasaSharp.FakeTcp` 基础首片与 v14 `ReliableTcpEndpoint` 已落地，E1 真实 raw 自环、上游 framed 单向 echo 与 harness 丢包恢复通过（[M5 报告](../m5-report.md)、[加固证据](../evidence/m5-faketcp-hardening/README.md)），但可靠性实现未接生产 `FakeTcpConnection`/CLI，不含本文 TLS look/门/诱饵，也无真实拥塞控制/跨主机/性能/AOT。 |

## 决策摘要

1. **两层，不是完整 TLS。** 只沿用 TLS 1.3 record/ClientHello/ServerHello 形状与自有 hybrid 认证；无证书、CertificateVerify 或真实 Finished。
2. **按载体选 look。** 上游 fake-TCP + 非空 look 总是 TLS；`-look quic` 在 fake-TCP 上也不是 QUIC。M5 必须同一语义。
3. **先门后栈。** 新 SYN 先过 `synGate`；拒绝者自首包进诱饵 TCP 栈并连 look-site，只有认证流进 FakeTcp。门不是认证。
4. **两个栈。** FakeTcp 原生合成头；`LinuxLook` 只修诱饵出口；统一序列化器不套两遍。
5. **校准更严。** 首次失败不 ready；ready 后失败保留 last-good + degraded；不沿用上游未校准即用随机 flight。

## 1. 上游 fake-TCP 的 look

### 1.1 记录、首飞与真实/合成边界

- **记录。** 5B 头=type（20/22/23=CCS/Handshake/ApplicationData）+version+16 位长度；读侧要求 major=3、1..16384B（收上限 16640）。ClientHello 是一个完整 Handshake 消息，其首记录 0x0301，服务端记录多为 0x0303。`AcceptTLS` 要首记录恰为一个 ClientHello、SID=32B，并从 key share 的 X25519 尾及 ECH 的 nonce+sealed init 取 hybrid 材料（`internal/mimic/tlslook.go:47-70,165-191,295-322,445-464`）。
- **ClientHello。** 模板来自 Chrome 158 抓包（`chrome.go:14-16,32-45`）；每次填新 random、SID 32B、SNI、X25519MLKEM768 share/X25519 key，ECH 放真实 nonce+sealed init（`tlsseg.go:149-186`；`tlslook.go:324-359`）。
- **首飞形状。** 服务端回 ServerHello → CCS({1}) → 若干 ApplicationData。site 校准的 `TLSFlight{Suite,Records}` 决定套件与 app 长度；首条装得下 `nonce+sealed reply` 的 app 记录承载真实回复，其前可随机填充，其后是流/填充、不是证书（`tlslook.go:81-100,382-407,465-531`；`tlsseg.go:205-228`）。未校准只用一条随机 2400..4400B（`tlslook.go:62-69`）。
- **fake-TCP 分段。** ClientHello 记录按 1400B 切成 TCP 段，每段装一条 fake-TCP datagram；服务端 flight 也切段，但首段已有 ServerHello+CCS+回复记录开头，客户端靠首段完成认证。之后每数据 datagram 一条 app 记录；`RecordShaper` 加 5B 头并用已密封正文的 16B 样本 AES-ECB 掩码内层前 12B。不是 TLS AEAD，记录头明文（`tlsseg.go:24-51,300-399,419-480`）。
- **真实/合成。** 真实的是 hybrid 密钥交换、sealed reply 认证、ServerHello 一致性检查与 TLS 语法解析；合成的是无证书/EncryptedExtensions/CertificateVerify、无 TLS key schedule/真实 Finished（Finished 为随机长度字节，服务端不验）。流式 AES-CTR 不是 TLS 记录保护（`tlslook.go:38-45,106-124,412-422,516-531`；`tlsseg.go:125-135`）。**只能称“TLS 开场形状 + 自有 hybrid 认证”。**

### 1.2 `-look quic` 与 fake-TCP 的关系

`lookQUIC()` 排除 fake-TCP；`lookSegments()` 对所有非空 look + fake-TCP 为真；`lookTLS()` 只看 look 非空（`relay/look.go:51-62`）。配置接受 `look=quic` 配 fake-TCP（`relay/config.go:49-67`）。故 fake-TCP 走 `handshakeSegments`（`ChromeTLS`+分段），非 `handshakeQUIC`；认证后数据走 `RecordShaper`（`relay/relay.go:2862-2870`；`relay/obfswire.go:109-125`）。

## 2. synGate、诱饵栈与 look-site

### 2.1 SYN 门与 raw listener

- **token。** look 开启时，客户端 fake-TCP ISN = 高 16 位随机 nonce + 低 16 位截断 `HMAC-SHA256(HKDF(psk,"tsubasa fake-TCP SYN"), minute||nonce)`。服务端查 ±2 分钟窗口、所有有效口令；命中记 `(ISN,来源)`，有效期内另一来源重放被拒，同来源 SYN 重传仍过（`relay/syntoken.go:16-56,89-115`）。每口令实查 5 个分钟窗，1/65536 非精确上界；误中仍须 hybrid 认证。
- **分流。** raw listener 的 `Admit(admit,stranger)` 只对新流首个 SYN 调门；拒绝则不建 FakeTcp Endpoint，记入独立 `strangers` 表（上限 4096、空闲 5 分钟清），把原始 IPv4 包交 stranger 回调；该来源后续所有包也直接走回调、不再过门。只有新 SYN 能新建认证 peer（同限 4096），新来源非 SYN 包丢弃（`internal/faketcp/raw_linux.go:141-158,173-266`）。
- **接线。** `NewServer` 仅在 `faketcpServerConn` 且 `lookSegments()` 时装门；有 `LookTarget` 才用 `s.toSite(ft)` 作回调（`relay/relay.go:780-788`；`relay/faketcp_wire.go:125-149,170-183`）。`toSite` 懒建唯一的 `sitestack.Stack`，出口 `ft.sendRaw(face.Out(pkt))`；失败只记一次、后续 stranger 无应答（`faketcp_wire.go:128-148`）。
- **三类回落。** ① UDP/QUIC：未知长头 flight、已跟踪 prober 的其他包由 `ProbeRelay.Forward` 按来源转给真实 UDP site（`relay/look.go:262-326`）。② TCP stream：`AcceptTLS` 对非本协议包返回已读 `seen`，`toSite` 连 TCP site 后 `SpliceTCP` 透传（`relay/stream.go:939-989`；`tlslook.go:534-574`）。③ fake-TCP：陌生 SYN 经 raw listener 进 sitestack，由其真实 TCP 状态机回 SYN-ACK、拨号 site 透传，不经 FakeTcp/协议握手（`faketcp_wire.go:125-149`；`internal/sitestack/sitestack.go:1-6,53-100,129-182`）。**过门后 TLS 认证失败不转站**：`lookSegment` 对非本协议 hello 不发字节（`relay/look.go:487-529`；`tlsseg.go:42-46`）。

上游诱饵栈用 gVisor；本仓库 PLAN 禁止引入 gVisor/Go（`docs/PLAN.md:225,314`），须自研用户态 TCP，且不得与 FakeTcp 共用序号/重传状态。

### 2.2 TCP look-site 探测、刷新与失败回退

`StreamServer.Run` 在 look 非空且有 `LookTarget` 时启动 `watchSite`（`relay/stream.go:261-266`）。每轮最多 4 次探测、每次读等 700ms、每 6h 重做；`siteAddress()` 首次解析并缓存 IP，探测与 stranger 都去同一地址。探测用 `ChromeTLS` 发含随机 dummy hybrid/ECH 占位的 ClientHello，经真实 TCP 读 ServerHello/HRR 及最多 16 个 ApplicationData 长度；只在选中 X25519MLKEM768 时收样本（`stream.go:1014-1098`；`internal/mimic/sitecheck.go:16-100`）。`SetTLSFlights` 安装后每握手随机选一，仅在客户端提供该 TLS1.3 套件时采用（`tlslook.go:81-100,465-474`）。

**上游事实：** 失败只记日志，不调 `SetTLSFlights`，旧样本仍旧；从未成功则仍用内置 2400..4400B 单记录；启动不等校准，IP 字面量跳过校准（`stream.go:1025-1066`；`look.go:353-358`）。**本仓库决定：** 首次无有效 TCP TLS 样本则 fake-TCP look 不 ready；ready 后失败保留 last-good、degraded、5 分钟起指数退避至 6h，`doctor` 暴露原因（沿用 [QUIC ADR](quic-look-first-flight.md) D1/D4）。探测未完成证书/Finished，仅证明形状源可用。

## 3. LinuxLook 与 M5 FakeTcp

### 3.1 包头修饰规则

| 项 | 上游行为 | M5 对接 |
| --- | --- | --- |
| DF/重写 | `buildPacket` 固定写 20B IPv4 头、置 DF（0x40）、重算校验和；`LinuxLook.Out` 重建后出口均 DF，不保留 flags/分片（`internal/faketcp/faketcp.go:69-102`；`stack.go:188-229`）。 | 统一序列化器负责 DF/校验和；IPv4-only、无分片，超 MTU 上层避免。 |
| SYN/SYN-ACK | 带 SYN 的出口包 ID=0；window=64240，若该包 options 有 timestamp 则为 65160；不改 options/MSS/TTL（`stack.go:164-223`）。FakeTcp 的 SYN-ACK 含 MSS 1460，按 offer 带 SACK permitted、WS=7，不主动加 TS（`stack.go:29-41,77-143`）。 | 认证流按 Linux 服务器模型；`LinuxLook` 式修整仅用于诱饵出口；按已有 options 选 64240/65160，不凭空补 MSS/TS，保留 seq/ack/payload。 |
| 后续 IP ID | 按 `(对端 IP,本地端口,对端端口)` 的 map；SYN 清零，首个非 SYN 随机初值、之后每包 +1；5 分钟未用清理（`stack.go:146-155,169-229`）。 | per-flow 独立状态，有容量/TTL 上限，不是全局计数器；关闭/超时清理。 |
| 可靠性 | FakeTcp 只做形状：不重传，ACK 只报最高已见字节（有洞也一样），丢包由内层 FEC/隧道负责（`stack.go:21-27`；`faketcp.go:3-11`）。 | 不与诱饵/内层可靠流共用重传/ACK 状态，不称其为可靠 TCP 载体。 |

DF 来自重建器；验收断言字节，不按注释。修整只放诱饵出口；认证热路径直接编码，避免重复解析。

### 3.2 raw listener 最小接口（提案，未实现）

| 接口 | 语义/不变量 |
| --- | --- |
| `IAdmissionGate.TryAdmit(isn, peer, now)` | 仅未知流首个 SYN；验 token/重放返回 admit/refuse；时钟、键环可注入并原子换。门非认证替代品。 |
| listener `ConfigureAdmission(gate, sink)` | 收发前装一次；认证 peer 与 stranger 分表、限额/TTL；陌生表满不得拒绝合法流。 |
| `IStrangerRawSink.Inject(ReadOnlySpan<byte> ipv4)` | 完整 IPv4 包：拒绝流首 SYN 及以后全部包；不再查门、不建 FakeTcp peer。异步有界入队，不占 listener 锁；无 sink 则丢。 |
| `IRawPacketSender.TrySendRaw(ReadOnlySpan<byte> ipv4)` | 诱饵栈产出的完整 IPv4 包原样发出（源为 listener 公共端点）；绕过 FakeTcp seq/ack/密封，只用于诱饵。 |
| 认证 peer 路径 | 类似 `WirePacketConn` 的按地址 datagram 接口；只收门放行且 SYN-ACK 建链后的包，后续不得被门改判。 |

注入 raw sender/sink 与时钟可确定性测试；Linux raw socket 适配另做。

## 4. 本仓库差距与最小切片

核对时 `src/TsubasaSharp.Look` 仅 QUIC 首飞：形状/JSON/目录、3× 账本、Server flight 规划/构造、客户端 Initial/cover、UDP 探针/校准/比较器（[切片规范](../specs/m4-look-slice-zh.md)；[PLAN](../../PLAN.md) 27 行记 117 tests）。缺通用 TLS record codec、TCP TLS ClientHello 模板/解析、分段握手、TLS 会话合成、`synGate`、诱饵栈、TCP look-site 探测/缓存。Config 仅 quic/obfs look；Padding 只是长度规划，没有线格式/默认档。`QuicHybridClientHello` 的 legacy_session_id 为空（`src/TsubasaSharp.Look/Client/QuicHybridClientHello.cs:46-49`），TCP TLS look 需 32B（`tlslook.go:338-343,462`），不能原样复用。`TsubasaSharp.FakeTcp` 基础首片（`88cfd13`）已落地：Endpoint/FakeTcpListener/FakeTcpConnection/RawTcpSocket 等 62 项测试，E1 raw self-echo 8/8、C# client→上游 fake-TCP server→UDP echo framed 4/4 单向通过；但它不含 TLS record/ClientHello、`synGate`、stranger 分流、诱饵探针、TCP look-site 或 M5 接线，下列 A–F 仍是**待实现验收**，不因 FakeTcp 首片而通过。

| 序 | 可独立合入的最小切片 | 验收（待实现，本文不称已通过） |
| --- | --- | --- |
| A | **TLS record codec + TLS-over-TCP ClientHello**：通用记录读写；自有 Chrome-like TLS1.3 ClientHello（32B SID、SNI、ALPN、X25519MLKEM768、ECH-like hybrid init；无 QUIC TP），按 1400B 切段。 | 头/类型/版本/长度边界，截断/0 长/超限/非 TLS1.3 拒绝；自产解析往返一致，SID=32、hybrid share=1184+32；模板有来源/版本清单，不复制上游 hex。 |
| B | **分段握手与会话合成**：收段拼 ClientHello、验 hybrid；按 `TlsFlightPlan` 发 ServerHello+CCS+appdata，回复只落首条容量够的记录；客户端验 ServerHello/reply；Finished 形状与重发。 | 缺段/乱序/非本协议不发给陌生端；错/拒口令无 session；槽位/长度逐项相等；填充不被当 reply；不出 >16384B 记录；每数据包一条 app 记录、前 12B 已掩码。 |
| C | **synGate + raw admission seam**：token/重放表与可注入 listener 门/stranger/发送回调；先不做 raw socket。 | ±2 分钟窗口、错键/过期拒绝；同来源重传过、同 ISN 新来源拒；坏 token 首 SYN 到 sink、后续绕过门且无 FakeTcp peer；合法流不进 sink；容量/TTL 边界。 |
| D | **TCP look-site 探测/缓存**：拨已解析地址，发 dummy ClientHello，读 ServerHello/app 长度验 hybrid；4 样本/6h/700ms；首次 fail-closed、成功后失败留 last-good、5→10→…→360 分钟退避。 | 本地假 TCP 服务固定记录序列时 suite/长度精确；截断/非 hybrid/HRR/无响应丢样本；首次失败不 ready；失败留样本且 degraded/退避正确；套件被提供且容量足才用 shape。 |
| E | **诱饵 TCP 栈 + Linux-like 修整**：自研（无 gVisor/Go）有限 TCP：SYN/SYN-ACK、窗口/ACK、重传/RTO、乱序、FIN/RST、拨号透传；出口统一修头。 | 字节断言：DF、SYN-ACK ID=0、无 TS 窗 64240/有 TS 65160、各流独立随机初值递增、校验和正确、seq/ack/payload 不变；丢包/乱序/重传/超时/上限；Linux 真实客户端取回测试站点字节；stranger 不进 FakeTcp。 |
| F | **M5 接线/端到端**：认证流原生头，数据加 5B TLS 头；调 `MaxWire`/MTU；接 C+E、D；QUIC 3× 只留 QUIC。 | 切换后 MTU 不溢；有效 token+hybrid 成功，错口令/随机 SYN/重放走真实站点；包头无明文 session id/counter；记录类型/大小/数量合计划；上游互通/G7/吞吐另验。 |

建议按 A→F 推进；A/B 纯计算，C/E 内存 seam，D 独立；每片单独合入并留失败用例。

## 5. 威胁边界与门禁

- **不是 TLS，不可承诺不可检测。** 无证书/真实 Finished/TLS 记录加密；状态机 DPI、时序、包长仍可能识别（[PLAN](../../PLAN.md) 84-90 行）。本文只补开场形状与诱饵路径。
- **G6 未通过。** 默认 profile 还须抓包无明文 session id/counter、无裸配置。117 tests 只覆盖 QUIC 首飞/探针；fake-TCP TLS look 仍无代码/无默认接线，5B 记录头仍公开明文；数据前 12B 掩码须实现并验证；FakeTcp 基础首片与 M5 首片不改变 G6。
- **G7 未通过。** 随机 SYN、错口令、重放、随机 TLS/QUIC 须到真实 site 且不泄本协议响应。`synGate` 非零命中率，最终靠 hybrid；诱饵/认证 peer 分离。相关组件（`synGate`、诱饵栈、TCP 站探测、LinuxLook、raw listener）均未实现/未测；上游源码与 QUIC loopback mock 不是 G7 证据。
- **G11 未通过且须单独记账。** fake-TCP 仅头比 IP+UDP 多 12B/包，TLS look 每数据记录再加 5B；上游分别计入 `fakeTCPWireOverhead` 与 `wireOverhead`（`relay/faketcp_wire.go:25-35`；`relay/obfswire.go:128-160`；`tlsseg.go:419-446`）。M5 须计入 MTU/吞吐/预算。Padding 只做长度计划，没有线格式/实测，不能据此称 G11 达成。
- **证据边界。** FakeTcp 基础首片有 62 项 portable 测试与 E1 raw 自环/上游 framed 单向功能互通，见 [M5 报告](../m5-report.md)；A–F（TLS look、`synGate`、诱饵栈、TCP look-site 与接线）均无代码、未运行，未新增上游实测，本文引用固定 commit 源码、规范与已有文档。
