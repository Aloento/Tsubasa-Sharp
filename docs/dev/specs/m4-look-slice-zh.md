# M4 look 首片规范：首飞形状账本、服务端构造、客户端形状与 look-site 采样（TsubasaSharp.Look）

本切片实现 [quic-look-first-flight ADR](../adr/quic-look-first-flight.md) 的第一落地层：`TsubasaSharp.Look` 库、单元/回环测试与离线验证工具。**未接入 CLI / relay / server / doctor**，没有实际 relay 集成或真实抓包重放；不声明 G6、G7、G11 通过，也不提供隐藏流量分析或完整 QUIC/TLS 握手。文档中的“通过”仅指下列实测命令和对应测试，不改变 ADR 的验收状态。

## 1. 范围、依据与实测环境

- 仓库：`<repo>`（Windows 10 x64，.NET SDK 11.0.101，运行时 11.0.1，C# 15，Release，`net11.0`）。
- 上游只读参考：`C:/CaChe/tsubasa-ref`，commit `808c8d6b231d4e1fc29f75843717d72ce63227ff`（ADR 已核对上游 main `d6cf4c0` 与 v310.34）。上游源码未复制进仓库。
- 写范围：`src/TsubasaSharp.Look/**`、`tests/TsubasaSharp.Look.Tests/**`、`scripts/interop/m4-look/**`、本文件与 `docs/dev/evidence/m4-look-*`。未修改 Cli/Protocol/Obfs、ADR、解决方案、`Directory.*`、PLAN、README、reports 或 `PROJECT-CARDS.md`；未 commit/push。
- 工程约定与仓库一致：`Nullable`/`ImplicitUsings` 由 `Directory.Build.props` 统一，`IsAotCompatible`、`IsTrimmable`，启用分析器；包版本走 Central Package Management，仅新增引用中央已列出的 `BouncyCastle.Cryptography`（2.7.0）。
- 为什么需要 BouncyCastle：本机 `System.Security.Cryptography.MLKem.IsSupported == false`，无法用 BCL 生成 ML-KEM-768 公钥。ML-KEM-768 密钥对用 `Org.BouncyCastle.Crypto.Generators.MLKemKeyPairGenerator` + `MLKemParameters.ml_kem_768`；X25519、HKDF-SHA256、AES-GCM、AES-ECB 与随机数用 BCL。密钥对在每次 `QuicHybridClientHello.Build` 时真实生成，ServerHello 的 hybrid key share 长度按 **1120** 处理（1088B ML-KEM 密文 + 32B X25519 公钥）。

## 2. 形状模型与校准 JSON（schemaVersion = 1）

`LookFirstFlightShape` 是一个有序 datagram 列表；每个 `LookDatagramShape` 含 `Size`、`AfterMs` 与 `Packets`；每个 `LookPacketShape` 含 `Class`、`Size`、`Acknowledges`、`Crypto: CryptoRange[]`。形状只保存长度、类别、时序和 Initial 的 ACK/CRYPTO 元数据，不保存流量内容。类别为 `Initial`、`Handshake`、`ShortHeader`、`ZeroPadding`、`Unknown`。

```json
{
  "schemaVersion": 1,
  "site": "look.example.test:443",
  "siteHost": "look.example.test",
  "sitePort": 443,
  "sni": "look.example.test",
  "observedAt": "2026-12-24T00:00:00Z",
  "source": "synthetic-template",
  "samples": [
    { "datagrams": [
      { "afterMs": 0, "bytes": 40, "packets": [{ "class": "initial", "size": 40, "acknowledges": true, "crypto": [] }] },
      { "afterMs": 1.25, "bytes": 1250, "packets": [{ "class": "initial", "size": 1250, "acknowledges": false,
          "crypto": [{ "offset": 0, "length": 1178 }] }] },
      { "afterMs": 2.5, "bytes": 1250, "packets": [{ "class": "handshake", "size": 1250 }] }
    ] }
  ]
}
```

（上面是 schema 示意，不是完整样本；`packets[].acknowledges`/`crypto` 在非 Initial 上缺省为零/空，和 `crypto` 为空时的规范写法一致。）

- JSON 由 `LookShapeJson.Parse` / `Write(cal, indented = true)` / `WriteUtf8` 手写读写（`System.Text.Json` 的 `Utf8JsonWriter` / `JsonDocument`）。`class` 字符串为 `initial`、`handshake`、`short-header`、`zero-padding`、`unknown`（解析兼容别名）；`schemaVersion` 必须为 1。畸形 JSON、缺失字段、未知类、错误类型抛 `LookFormatException`。
- `LookCalibration`：`SiteHost`、`SitePort`、`Sni`、`Samples`、`ObservedAt`，可带 `Source`（如 `udp-probe`、`synthetic-template`、`capture`）。`LookSiteRules` 定死站点规则：只接受 ASCII DNS 主机名（不是 IP 字面量/IPv6），`host[:port]` 默认端口 443，规范化小写并去尾点；SNI 规范化后必须等于站点 host；不合法抛带 `Code` 的 `LookConfigurationException`。`ParseRequired` 对空站点给 `E_LOOK_SITE_REQUIRED`，不可用站点或 SNI 不匹配给 `E_LOOK_SITE_UNSUITABLE`。`LookErrorCodes` 同时定义 `E_LOOK_CALIBRATION_FAILED`、`E_LOOK_EXPLICIT_FALLBACK_REQUIRED`（本切片只定义稳定常量，未接 CLI）。

### 2.1 校验规则（`LookShapeValidator`）

`Validate(shape)` 按顺序检查：

1. 非空且 datagram 数 1..`LookShapeLimits.MaxDatagrams`（16）；探测可读最多 `MaxProbeDatagrams = 24` 个，但超过 16 的首飞会被 `ValidateSample` 以 `TooManyDatagrams` 拒绝（不截成 16，也不回退短形状）。
2. 每个 datagram 的 `bytes` 在 1..65535；`afterMs` 必须有限且非负；datagram 至少有一个 packet；packet 大小 >0 且不超过所在 datagram；packet 大小之和必须等于 datagram 字节数；不允许 `Unknown`。
3. `acknowledges`、`crypto` 只能出现在 Initial 上；其他类别出现任一即 `UnexpectedMetadata`。
4. CRYPTO range 的 offset/length 必须非负、`offset + length` 不超过 `MaxCryptoStreamBytes`（64 KiB），零长度仅允许 `(0,0)`。

`ValidateSample(shape)` 在结构校验后还要求至少一个 Initial 带 CRYPTO（否则 `MissingServerHelloCrypto`）以及至少一个 Handshake（否则 `MissingHandshake`）。`(0,0)` 是“整个 ServerHello”的哨兵，仅用于 Initial，且**整首飞中只能是唯一的 CRYPTO range**（规划阶段检查）；真实探测和 mock 样本总是写出显式非零 range。

`LookRejectReason` 值包括：`None`、`EmptyFlight`、`TooManyDatagrams`、`InvalidDatagramSize`、`InvalidTiming`、`EmptyDatagram`、`InvalidPacketSize`、`PacketSizesDoNotMatch`、`UnknownPacketClass`、`InvalidCryptoRange`、`UnexpectedMetadata`、`MissingServerHelloCrypto`、`MissingHandshake`、`HelloCryptoNotContiguous`、`HelloCryptoPastEnd`、`HelloCryptoIncomplete`、`InitialCapacityInsufficient`、`HandshakeTooSmall`、`NoHandshakeCarrier`。

### 2.2 校准目录与显式回退

- `LookShapeCatalog.FromCalibration(calibration, maxSamples = 4)` 逐样本调用 `ValidateSample`，把有效样本保留（最多 `maxSamples` 个），无效样本及原因放入 `Rejected`；若**一个有效样本都没有**，抛 `LookCalibrationException`。没有静默回退，也不会自动构造“两个 datagram”的替代形状。
- `LookShapeCatalog.LoadJson(json, maxSamples = 4)` 等价于 Parse 后调用 `FromCalibration`。
- `LookShapeCatalog.CreateExplicitTestFallback()` 是唯一的无样本回退入口，仅供测试显式调用：返回带 `IsExplicitTestFallback == true`、`Source == "explicit-test-fallback"` 的 2-datagram 形状（1250B Initial：ACK + `(0,0)` 哨兵；1250B Handshake）。`LookCalibrationService` / `UdpLookSiteProbe` / CLI 工具均不会自动调用它。

## 3. 反放大账本、规划器与服务端首飞构造

### 3.1 3x 账本（`AmplificationLedger` / `AmplificationLedgerBook`）

- 当前实现 `IAmplificationLedger`：`AccountReceived(int datagramBytes)` 把收到的 UDP 载荷字节累计进 `ReceivedBytes`；`TryAccountSend(int datagramBytes)` 在一个原子操作里检查 `SentBytes + datagramBytes <= 3 * ReceivedBytes`，成功才把 `SentBytes` 加上；非正数抛 `ArgumentOutOfRangeException`。并发发送用 CAS/Interlocked，任何时刻不超过预算。
- `RemainingBudget = max(0, 3*received - sent)`；`AccountReceived` 增加额度，`TryAccountSend` 失败不改状态。`AmplificationLedgerBook.ForSource(IPAddress)` 为每个源 IP 维护独立账本，同一 IP 多线程只得到一个实例。
- 例：received = 0 时预算 0，任何 datagram 被拒；received = 2500 时预算 7500，单包 7500 通过、7501 或再发 1B 被拒；received = 13 时只够 39B，40B 的 datagram 一个也不能发；received = 14 时 42B 预算能发 40B 包（剩余 2B）。这些边界在 `LedgerTests` / `ServerFlightTests` 中都实测。

### 3.2 规划器（`LookServerFlightPlanner.TryCreate`）

规划不修改样本、不把包“撑大”去装内容；任何容量不足或结构不匹配都返回 `false` 和 `LookRejectReason`（Builder 的接收形状重载会抛 `LookShapeRejectedException`）。

1. **材料校验**（`LookServerHandshakeMaterial`）：`ServerHello` 必须是一个完整的 TLS Handshake type 2 消息（`byte[0] == 0x02` 且三字节长度 +4 == 长度）；`ReplyBody` 至少 16B、最多 65535B；`ClientDestinationConnectionId` 8..20B；`ClientSourceConnectionId`、`ServerSourceConnectionId` 至多 20B（可空，client SCID 默认空）；`HandshakeProtectionKey` 恰好 16B。
2. **结构校验**：`LookShapeValidator.Validate(shape)`，失败直接返回结构 reason。
3. **CRYPTO 解析**：收集所有 Initial 的 CRYPTO range：哨兵 `(0,0)` 必须唯一且是整首飞唯一的 range，解析为 `(0, ServerHello.Length)`；显式 range 必须从 offset 0 开始按顺序连续覆盖到 `ServerHello.Length`，否则 `HelloCryptoNotContiguous` / `HelloCryptoPastEnd` / `HelloCryptoIncomplete`。没有 Initial CRYPTO 时（非 sample 形状）不会报缺失，但后续仍需有 Handshake 载体。
4. **Initial 容量**：server 发往 client 的 Initial 头长度为 `11 + len(DCID) + len(SCID)` 字节（DCID = `ClientSourceConnectionId`，SCID = `ServerSourceConnectionId`），另加 16B AEAD tag；payload 房间 `room = size - overhead - 16`，至少 4B。帧总长为 ACK（若 `Acknowledges`：`4 + varint(largestAck)`，固定 0x02、delay=0、rangeCount=0、firstRange=0）加所有 CRYPTO 帧（0x06 + 最短 varint offset + 至少 2 字节 varint length + 数据）；没有帧时放 1 字节 PING（0x01）。帧长超过 room → `InitialCapacityInsufficient`。每个 Initial 还要满足两字节 Length 上限（`1 + room + 16 <= 16383`），且整首飞 Initial 数不超过 128（1 字节 packet number 空间）；否则 `InvalidPacketSize`。
5. **Handshake 容量与回包槽**：Handshake 头长 `13 + len(DCID) + len(SCID)`（flags 1B、version 4B、DCID/SCID 长度与值、2B Length、4B packet number），`body = size - headerLength`；`body >= 16`（header protection 样本要求）且 `4 + body <= 16383`，否则 `HandshakeTooSmall` / `InvalidPacketSize`。按 datagram 顺序、packet 顺序，**第一个** `body >= ReplyBody.Length` 的 Handshake 被选为 `ReplyDatagramIndex/ReplyPacketIndex`；找不到则 `NoHandshakeCarrier`。
6. **结果**：`LookServerFlightPlan` 暴露 `Shape`、`Material`、`ReplyDatagramIndex`、`ReplyPacketIndex`、`ReplyPacketSize`、`TotalBytes`、`DatagramCount`、`PlannedReplyBodyLength`。

### 3.3 构造与账本截断（`LookServerFlightBuilder`）

`Build(plan, ledger, random?)` 逐 datagram 在内存里构造精确大小的字节串，先检查长度等于计划，再调用一次 `ledger.TryAccountSend(datagram.Length)`。若被拒就立即停止（该 datagram 不发出，后续也不尝试），所以实际发送的一定是计划的前缀，按整 datagram 截断，绝不拆包、绝不超 3x；即使后面的 datagram 更小也不会跳过前面的失败包。`Build(shape, material, ledger[, random])` 是先规划再走同一循环。`IServerFirstFlightBuilder.Build(shape, material, ledger)` 显式接口返回 `result.Datagrams`。

`LookServerFlightResult` 字段：`Datagrams`（实际获准发送的前缀）、`PlannedDatagrams`、`SentBytes`、`PlannedBytes`、`FirstUnsentDatagramIndex`、`ReplySent`（回包槽所在 datagram 是否获准发送）、`IsComplete`、`StopReason`（`Complete` 或 `AmplificationBudgetExhausted`）。`ReplySent == false` 时由上层在收到更多客户端字节后重试（本切片没有自动重传逻辑）。

字节布局细则：

- **Initial**：未保护头首字节 `0xc0`（long header、Initial、1-byte PN），version 1，DCID = client SCID、SCID = server SCID，token length 0，Length 强制 2 字节 varint（= 1 + payload 长度 + 16），PN 为单字节，从 0 开始对每个 Initial 递增。payload 是帧 + 零 PADDING 填满 room。随后用从 client 原始 DCID 派生的 **server Initial keys** 做 AES-128-GCM 加密（tag 16B），再对首字节低 4 位与 PN 字节做 AES-ECB header protection。
- **Handshake**：首字节（未保护）`0xe3`（Handshake、4-byte PN），version 1，CID 同上，Length 强制 2 字节（= 4 + body），4 字节 PN。只做 header protection（`HandshakeProtectionKey`，16B；样本取 PN 偏移 +4 起的 16B，AES-ECB mask，flags 用 mask[0]&0x0f、PN 用 mask[1..4]）；**不做 AEAD 加密/认证，不计算 Finished**。回包槽的 body 开头放 `ReplyBody`，其余填随机；所有其他 Handshake 的整个 body 随机，PN 从 1 起递增。回包槽 PN 为 0。
- **ShortHeader**：整包随机，仅把首字节设为 `0x40 | (random & 0x3f)`。`ZeroPadding`：整段全零字节。两者都不参与 Initial 的 ACK/CRYPTO 元数据。
- `ILookRandom.Fill(Span<byte>)` 提供随机填充；`SystemLookRandom.Shared` 用 CSPRNG。测试用确定性 `SequenceRandom`/`PatternRandom` 只改变允许随机的字节，不改变长度/类别。

## 4. 客户端首飞与 cover flight

### 4.1 ClientHello（`QuicHybridClientHello.Build(serverName, random?)`）

这是库**自生成的 Chrome-like 形状**，不是抓包得来的 Chrome 精确指纹模板，也不含 ECH GREASE。TLS 1.3 ClientHello：Type 1 + 3B length；legacy_version `0x0303`；random 32B（由 `ILookRandom` 提供）；**legacy_session_id 为空**（一个 0 字节长度字段，符合 RFC 9001 §8.4；Google 曾对非空值回 CRYPTO_ERROR `UNEXPECTED_COMPATIBILITY_MODE`，见证据 README）；cipher suites 为 `0x1301, 0x1302, 0x1303`；compression null；扩展依次为 SNI、supported_groups `[0x11ec, 0x001d, 0x0017, 0x0018]`、signature_algorithms `[0x0403,0x0503,0x0603,0x0804,0x0805,0x0806,0x0401,0x0501]`、supported_versions `0x0304`、psk_modes `psk_dhe_ke`、key_share、ALPN `h3`、QUIC transport parameters `0x0039`。

key_share 提供 X25519MLKEM768（group `0x11ec`）的真实公钥材料：1184B ML-KEM-768 encapsulation key（BouncyCastle 每次新生成）紧跟 32B X25519 公钥，合计 **1216B**；另带一个 `0x001d` 的 32B X25519 公钥。注意 server 返回的 hybrid key share 是 1088B ML-KEM 密文 + 32B X25519 公钥 = **1120B**（`HybridServerShareLength`），与客户端发送长度不同。QUIC transport parameters 值：`max_idle_timeout=30000`、`max_udp_payload_size=1472`、`initial_max_data=15728640`、三个 stream data limit 各 `6291456`、`initial_max_streams_bidi=100`、`initial_max_streams_uni=16`、`ack_delay_exponent=3`、`max_ack_delay=25`、`disable_active_migration`（空）、`active_connection_id_limit=2`、`initial_source_connection_id`（空）。

### 4.2 客户端首飞（`QuicClientFirstFlight.Build`）

- 默认生成 8B 随机 DCID（`ILookRandom.Fill`）、空 SCID；ClientHello 放进一个或多个 Initial 的 CRYPTO 帧（offset 最短 varint，length 至少 2 字节 varint），其余零 PADDING 填满；默认 `datagramSize = 1250`。测试覆盖的默认调用（常见 SNI、1250B）恰好分成 **两个 1250B Initial**（PN 0 和 1），共 2500B（`Assemble` 按容量拆分，不硬编码两包）；`datagramSize` 至少 1200B，并受 QUIC 两字节 Length 上限约束。未保护头同 Server Initial（`0xc0`、version 1、空 token、Length 强制 2 字节、1-byte PN），用从 DCID 派生的 client Initial keys 做 AES-128-GCM 与 header protection。
- 返回 `LookClientFirstFlight { ClientHello, DestinationConnectionId, SourceConnectionId, Datagrams, TotalBytes }`。SNI 必须是合法 DNS 主机名。`random` 只控制 DCID 与 TLS random/ACK 等随机字段；ML-KEM/X25519 密钥材料由 CSPRNG 每次新生成，因此同 seed 并不等于字节完全确定（测试利用同 seed 断言 DCID 一致、hybrid key share 每次不同）。
- `QuicClientInitial.Assemble` / `SealClientInitial` 是 internal helper：按容量拆 CRYPTO 流、不足时 PADDING，长度不合法抛 `ArgumentException`/`ArgumentOutOfRangeException`/`InvalidOperationException`。

### 4.3 cover flight（`QuicCoverFlight.Build(context, random?, handshakeAckExtraBytes = -1)`）

`LookCoverFlightContext`：`OriginalDestinationConnectionId`（8..20B，用于 client Initial keys）、`ServerSourceConnectionId`（<=20B）、`HandshakeProtectionKey`（16B）、`CipherSuite`（`0x1301/0x1302/0x1303`）、`AcknowledgedServerPacketNumber`，可选 `ClientPacketNumber = 2`、`DatagramSize = 1250`（1200..16384）。返回两个 datagram：

1. **1250B 组合包**（按 `DatagramSize`）：一个 client Initial ACK 包（DCID = server SCID、SCID 空、PN 默认 2、payload 是单个 ACK 帧后补零，AES-128-GCM + HP，client keys 来自原始 DCID），后接一个 Handshake ACK 形状包（DCID = server SCID、SCID 空、PN 0、4B PN、头保护，body 全长随机：`8 + extra + 16` 字节，extra 随机 0..11 或显式传入）。首包的 Initial 大小 = 总长 − Handshake 包大小（默认 extra 0 时，8B server CID 下为 1205B Initial + 45B Handshake；extra 0..11 时 Handshake 45..56B，Initial 1194..1205B）。Handshake 的 body 是随机占位，**不是合法 ACK 帧**。
2. **Finished-like Handshake 包**：一个 Handshake 包，PN 1，整个 body 随机，仅做 header protection；大小 `FinishedLikeSize(suite, serverCidLen, clientCidLen = 0) = HandshakeHeaderLength(clientCidLen, serverCidLen) + 3 + 4 + HashLength(suite) + 1 + 16`。默认 0 client CID、8B server CID：SHA-256 套件（0x1301/0x1303）→ **77B**，SHA-384（0x1302）→ **93B**。`HashLengthForSuite` 仅选择尺寸；不做套件协商、不计算真实 Finished/verify_data、不做 AEAD 加密。

`SocketLookCoverFlightSender`：构造时接收可选 `ILookRandom`；`TrySendAfterHandshakeAsync(QuicLookSessionContext, ct)` 在已连接 UDP socket 上发送两个 datagram。构建异常（参数/不变量）或发送异常（`SocketException`、`ObjectDisposedException`、`OperationCanceledException`）返回 `false`（不向已验证会话抛异常）；成功 true。`SendAfterHandshakeAsync` 包装不抛（返回 `ValueTask`）。调用方必须只在认证服务端回复之后、把 `QuicLookSessionContext{ Socket, Flight, HandshakeAckExtraBytes }` 交给它；本库不认证服务端，也不自动决定调用时机。

## 5. look-site 采样与校准状态机

### 5.1 探测（`UdpLookSiteProbe`）

- **选项**（`LookProbeOptions`）：`Samples = 4`（1..4）、`MaxAttempts = 8`（≥Samples）、`ReadWait = 700ms`（>0，每次 Receive 的等待上限）、`FlightGap = 100ms`（>0，首飞内允许的相邻 datagram 间隔）、`MaxDatagrams = 24`（1..24）、`DatagramSize = 1250`（1200..16384）。CLI 工具为了证据可控把默认值收紧为 `Samples=1`、`MaxAttempts=1`、`timeout=15000ms`。
- **一次探测**：验证 host/SNI → `Dns.GetHostAddressesAsync` → 取第一个 IPv4，否则取第一个地址（不轮询其他地址）→ 每个 attempt 新建一个已 connect 的 UDP socket → 构造并发送客户端首飞（默认两个 1250B）→ 自发送开始用 `Stopwatch` 计时，每次 Receive 用 `ReadWait` 超时，最多收 `MaxDatagrams` 个 → 0 个则 `NoResponse` → 从开头取满足相邻间隔 `<= FlightGap` 的最长前缀（首个间隔 > `FlightGap` 的包及之后丢弃；若间隔始终不大可保留全部，随后仍受 16 个上限校验）→ `LookServerFlightInspector.Inspect(memories, clientDcid, afterMs)`。
- **检查顺序**：拒绝 Retry（`LookProbeError.Retry`；Retry 不跟随）；`ValidateSample`（结构 + ServerHello CRYPTO + Handshake）；server SCID 至少 8B（`ShortServerConnectionId`）；能解析完整非 HRR ServerHello（否则 `MissingServerHello` / `HelloRetryRequest`）；group 必须 `0x11ec` 且 key share 长度必须 **1120B**（否则 `NotHybridGroup`）；suite 必须 0x1301/0x1302/0x1303（`UnsupportedCipherSuite`）；`HelloCryptoBytes == HelloLength`（`HelloCryptoMismatch`）。任一失败该 attempt 无样本（计入 MaxAttempts），若最终一个有效样本也没有则抛 `LookProbeException(NoValidSample)`；只要已有至少一个有效样本且达到 Samples 或尝试耗尽，就返回这些样本（`Source = udp-probe`、ObservedAt 来自注入的 `TimeProvider`）。不把无站点/失败变成显式回退。
- **已知限制**：探测只是首飞观测，不完成握手、不认证站点，也不验证后续数据报；没有整体 3x 检查（这是服务端 builder/ledger 的职责，Google 实测样本就超过 3×client 字节）；每个 attempt 是新 socket、立即重发，没有实现完整 QUIC 300ms 指数退避/状态机；DNS 不遍历全部地址；不产出 pcap。
- **错误类别枚举** `LookProbeError`：`None`、`DnsFailure`、`NoResponse`、`Io`、`Retry`、`MissingServerHello`、`HelloRetryRequest`、`UnsupportedCipherSuite`、`NotHybridGroup`、`ShortServerConnectionId`、`UnsupportedPacketClass`、`TooManyDatagrams`、`HelloCryptoMismatch`、`InvalidSampleShape`、`NoValidSample`。

### 5.2 校准服务（`LookCalibrationService` / `ILookShapeSource`）

`LookCalibrationService(probe, site, sni, policy?, timeProvider?)` 构造时验证站点/SNI 与策略。策略 `LookRefreshPolicy`：`RefreshInterval = 6h`、`RetryBaseDelay = 5min`、`RetryMaxDelay = 6h`、`MaxSamples = 4`。状态：`NotCalibrated`、`Ready`、`Degraded`。初始 `NotCalibrated`，`TryGetReady` 返回 false，`Samples` 为 null。

`RefreshAsync(ct)`：调用 probe，再 `FromCalibration(cal, policy.MaxSamples)`。成功则保存最多 4 个有效样本、`State = Ready`、`LastSuccessAt = calibration.ObservedAt`、`NextRefreshAt = now + RefreshInterval`、`LastError = null`、`ConsecutiveFailures = 0`，返回 true（允许少于 4 个有效样本，只要 ≥1）。探测/校准/配置/IO/socket/超时等可记录异常（见实现类型过滤）→ `RecordFailure`：失败计数 +1，若已有 last-good 样本则 `State = Degraded` 且保留旧样本、`TryGetReady` 仍为 true，否则保持 `NotCalibrated`；`LastError = 异常消息`，`LastErrorCode = E_LOOK_CALIBRATION_FAILED`；`NextRefreshAt = now + min(RetryBaseDelay * 2^(失败次数-1), RetryMaxDelay)`，即 5、10、20、40、80、160、320、360、360… 分钟；返回 false。之后成功会恢复 Ready 并清零失败。调用方 `ct` 取消会重抛且不改变状态/计数。

**没有后台调度器**：库只提供状态、显式 `RefreshAsync` 与 `NextRefreshAt`；6h 定时、调用重试、CLI/relay 生命周期与 `E_LOOK_SITE_REQUIRED`/`E_LOOK_SITE_UNSUITABLE` 接线均留给后续切片（本切片仅实现规则与常量）。`TryGetReady` 在 Degraded 时仍返回 true 是 ADR 的 last-good 要求；是否允许降级运行由上层策略决定。

## 6. 形状比较与 Q 诊断

`LookShapeComparer.Compare(expected, actual, clientBytes?)` 返回 `LookShapeComparison`：`DatagramCountMatch`、`ByteLengthsMatch`、`PacketClassesMatch`、`QuadraticSizeDeviation`、`FirstMismatch`、`ExpectedDatagrams`、`ActualDatagrams`、`SiteBytes`、`OurBytes`、`ClientBytes`、`ThreeTimesBudget`、`WithinThreeTimes`。

- 公式：`Q = (Nour − Nsite)^2 + Σ_i (Sour_i − Ssite_i)^2`（按 datagram 大小、datagram 数；不比较 packet 大小或时序）。Q 只是诊断，**从不作为账本或预算**；预算字段只由 `clientBytes * 3` 计算。
- `FirstMismatch` 记录首个差异（`Field` 为 `bytes`、`packetCount`、`packetClass`、`datagramCount` 之一，带 datagram/packet 索引）。`DatagramCountMatch` 为计数相等；`ByteLengthsMatch` 比较数量与每个 datagram 的大小；`PacketClassesMatch` 比较每个 datagram 的 packet 数及逐 packet 类别。实现中若 datagram 数不等，`ByteLengthsMatch` 与 `PacketClassesMatch` 都置 false（即便公共前缀相同）。`clientBytes` 为 null 时预算/WithinThreeTimes 为 null；否则 `ThreeTimesBudget = clientBytes*3`、`WithinThreeTimes = OurBytes <= budget`。`Describe` 输出便于工具日志的单行摘要。
- 样例：6158B 对 6158B、同 6 包且类别/大小全同 → Q=0、FirstMismatch=null；仅多一字节 → Q=1、FirstMismatch bytes@i:-1；类别交换但大小同 → Q=0 但 PacketClassesMatch=false。

## 7. 公共 API 一览（`namespace TsubasaSharp.Look`）

| 模块 | 主要公共类型/方法 |
|---|---|
| 形状 | `QuicPacketClass`、`CryptoRange`、`LookPacketShape.Of(...)`、`LookDatagramShape`、`LookFirstFlightShape`、`LookCalibration`、`LookShapeLimits`、`LookShapeValidator.Validate/ValidateSample`、`LookRejectReason`、`LookShapeValidationResult` |
| JSON/目录 | `LookShapeJson.Parse/Write/WriteUtf8/ClassName`、`LookFormatException`、`LookShapeCatalog.FromCalibration/LoadJson/CreateExplicitTestFallback`、`ILookRandom`、`SystemLookRandom`、`LookCalibrationException`、`LookErrorCodes`、`LookConfigurationException`、`LookSiteAddress`、`LookSiteRules` |
| 账本 | `IAmplificationLedger`、`AmplificationLedger`（`AccountReceived`、`TryAccountSend`、`ReceivedBytes`、`SentBytes`、`RemainingBudget`、`AmplificationFactor`）、`AmplificationLedgerBook.ForSource` |
| 服务端首飞 | `LookServerHandshakeMaterial`、`LookServerFlightPlan`、`LookShapeRejectedException`、`LookServerFlightPlanner.TryCreate`、`LookFlightStopReason`、`LookServerFlightResult`、`IServerFirstFlightBuilder`、`LookServerFlightBuilder.Build(...)` |
| 客户端首飞 | `QuicInitialKeys.Derive/Seal/TryOpen`、`QuicHybridClientHello.Build` 及长度常量、`LookClientFirstFlight`、`QuicClientFirstFlight.Build`、`LookServerFlightInspector.Inspect`、`LookServerFlightInspection`、`LookServerHelloInfo` |
| Cover | `LookCoverFlightContext`、`QuicCoverFlight.HashLengthForSuite/FinishedLikeSize/Build`、`QuicLookSessionContext`、`IClientCoverFlightSender`、`SocketLookCoverFlightSender.TrySendAfterHandshakeAsync/SendAfterHandshakeAsync` |
| 探测/校准 | `LookProbeOptions`、`LookProbeError`、`LookProbeException`、`ISiteFirstFlightProbe`、`UdpLookSiteProbe.ProbeAsync`、`LookRefreshPolicy`、`LookCalibrationState`、`ILookShapeSource`、`LookCalibrationService`（`RefreshAsync`、`TryGetReady`、`State`、`NextRefreshAt` 等） |
| 比较 | `LookShapeMismatch`、`LookShapeComparison`、`LookShapeComparer.Compare/Describe` |

最小调用形态（示意；服务端材料与加密握手由上层提供）：

```csharp
var ledger = new AmplificationLedger();
ledger.AccountReceived(clientDatagramBytes);
var builder = new LookServerFlightBuilder();
LookServerFlightResult result = builder.Build(shape, material, ledger);
// result.Datagrams 是计划前缀；result.ReplySent / result.StopReason 反映 3x 账本结果。

LookClientFirstFlight first = QuicClientFirstFlight.Build("www.example.com");
// 认证服务端回复后由上层调用：
var sender = new SocketLookCoverFlightSender();
bool sent = await sender.TrySendAfterHandshakeAsync(new QuicLookSessionContext { Socket = socket, Flight = coverContext });
```

## 8. 实测结果与证据（2026-12-24，Release）

- 构建：`dotnet build src/TsubasaSharp.Look/TsubasaSharp.Look.csproj -c Release --nologo` 与 LookTool 构建均为 0 warnings / 0 errors。
- 测试：`dotnet test tests/TsubasaSharp.Look.Tests/TsubasaSharp.Look.Tests.csproj -c Release --nologo -v q` → **通过 117，失败 0，跳过 0**（约 0.8s）。测试文件覆盖 Shape/JSON、比较与站点规则、账本、服务端构造/截断、客户端首飞、cover、探测/校准、Loopback UDP mock。
- Loopback UDP mock e2e（`LookTool mock-e2e`）：客户端发 2×1250B（2500B），真实 UDP 回环上的 `UdpLookSiteProbe` 采样并经 `LookServerFlightInspector` 解析；服务端按 6-datagram 形状发送 `[40,1250,1250,1250,1250,1118]` = 6158B，账本 received=2500、3x=7500、sent=6158、remaining=1342、`ReplySent=true`、`Complete`；重建形状与原计划 Q=0、计数/字节/类别匹配。证据见 [mock-probe-calibration.json](../evidence/m4-look-first-flight/mock-probe-calibration.json)、[mock-byte-evidence.json](../evidence/m4-look-first-flight/mock-byte-evidence.json)、`mock-first-flight.hexdump.txt`。
- 公开站点单次短采样（各 1 样本，修复 legacy_session_id 后）：Cloudflare `6 datagrams / 6548B / [1200,1200,1200,1200,1200,548]`，离线回放与原 shape 一致（Q=0、Complete、sent 6548、remaining 952）；Google `7 datagrams / 7540B / [40,1250,1250,1250,1250,1250,1250]`，超过 `3×2500=7500` 40B，严格账本回放只发前 6 个 datagram（6290B、remaining 1210、`AmplificationBudgetExhausted`、`ReplySent=true`、`within3x=true`，预期形状 7 包、实际 6 包故 Q=1/不匹配），如实体现 ADR 的 datagram 边界截断。原始 JSON 中的 ServerHello 均为 1178B、X25519MLKEM768（0x11ec，1120B server share）、套件 0x1301。
- 离线回放证据：[replay-public-probe-cloudflare.com.json](../evidence/m4-look-first-flight/replay-public-probe-cloudflare.com.json)、[replay-public-probe-www.google.com.json](../evidence/m4-look-first-flight/replay-public-probe-www.google.com.json)；完整命令、时间、日志和限制见 [证据 README](../evidence/m4-look-first-flight/README.md)。
- 两处被测/探测暴露并修复的真实缺陷：① `UdpLookSiteProbe` 曾把合法 1120B server hybrid key share 与 1184B 比较，导致 `NotHybridGroup`；改为 `HybridServerShareLength`。② `QuicHybridClientHello` 初版带非空 32B legacy_session_id，Google 回复 CONNECTION_CLOSE（`CRYPTO_ERROR ... UNEXPECTED_COMPATIBILITY_MODE`）；按 RFC 9001 §8.4 改为空 session id，并同步测试/mock 的 1178B ServerHello 断言。详见证据 README。
- 公开探测只代表一次短时观测，**不是抓包验收，不是 G6/G7/G11 证据，也不证明隐藏流量分析有效**。

## 9. 明确未实现 / 已知限制

- 未接 `Cli`、relay、server、doctor、配置加载、日志或生命周期；未实现真实服务端握手会话、证书验证或 Finished 计算；本库的 cover 回包是长度/类别形状（Handshake body 随机、仅 header protection），不是合法 QUIC/TLS 帧。
- 没有真实 pcap 解析/导出/重放、5-tuple 分类、未知流量处理或按站点路由表。`LookServerFlightInspector` 只解密 server Initial 并分类 Handshake/ShortHeader/ZeroPadding；不解 Handshake（无密钥）、不验证 AEAD 以外的手柄/Finished。
- 没有 Chrome 精确指纹模板（ClientHello 自生成、无 ECH GREASE/padding 模板匹配），公开站点成功率/可用性不保证；没有实现 0-RTT、Retry 跟随、多地址 DNS、IPv6 轮询。
- 校准没有后台 6h 定时器/调度器，也没有完整 QUIC 300ms 起指数重传定时器；只有 `RefreshAsync`、`NextRefreshAt`、attempt 循环与退避公式。
- 公开探测/回放只覆盖 `clientBytes=2500` 的离线场景；Google 样本超出 3x，不能在 2500B 客户端字节下完整复刻 7 个 datagram（这是账本正确截断，不是假通过）；想复刻它需更多客户端入站字节，或接受不同预算/策略——本切片不发明该策略。
- `SHA384 → 93B` 只有 `QuicCoverFlight` 尺寸模型/测试支持，没有协商到 AES-256-GCM/SHA384 的真实路径；公开探测与 mock 的 ServerHello 为 1178B（空 session id）；测试向量 `sample-issue-6158-synthetic.json` 仍用 1210B（32B session id）静态合成 ServerHello，与 mock/live 样本无关。
- 账本截断边界是“整 datagram 前缀”（按 ADR D2），不是“发该 datagram 的前若干字节”；`AmplificationLedger` 只负责字节额度，不管重传、拥塞、pacing 或超时。

## 10. 文件索引

- 库：`src/TsubasaSharp.Look/TsubasaSharp.Look.csproj`、`Shape/LookShape.cs`、`Shape/LookShapeJson.cs`、`Shape/LookShapeCatalog.cs`、`Shape/LookShapeComparer.cs`、`Flight/AmplificationLedger.cs`、`Flight/LookServerFlight.cs`、`State/LookSiteRules.cs`、`State/LookCalibrationService.cs`、`Client/QuicInitialKeys.cs`、`Client/LookServerFlightInspector.cs`、`Client/QuicHybridClientHello.cs`、`Client/QuicClientFirstFlight.cs`、`Client/QuicCoverFlight.cs`、`Probe/UdpLookSiteProbe.cs`、`Internal/QuicWire.cs`。
- 测试：`tests/TsubasaSharp.Look.Tests/`（`TsubasaSharp.Look.Tests.csproj`、`TestSupport.cs`、`ShapeAndJsonTests.cs`、`ComparerAndRulesTests.cs`、`LedgerTests.cs`、`ClientFlightTests.cs`、`CoverFlightTests.cs`、`ServerFlightTests.cs`、`ProbeAndCalibrationTests.cs`、`LocalMockSiteTests.cs`、`Vectors/sample-issue-6158-synthetic.json`）。
- 工具与接口证据：`scripts/interop/m4-look/LookTool/` 与 [README-zh.md](../../../scripts/interop/m4-look/README-zh.md)；证据目录 `docs/dev/evidence/m4-look-first-flight/` 与 [证据 README](../evidence/m4-look-first-flight/README.md)。
- ADR（只读，未改）：[docs/dev/adr/quic-look-first-flight.md](../adr/quic-look-first-flight.md)。
