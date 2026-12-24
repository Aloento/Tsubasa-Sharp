# M4 look 首片证据：首飞模板、3x 账本、客户端首飞与 look-site 采样

本目录是 [M4 look 首片规范](../../specs/m4-look-slice-zh.md) 的 2026-12-24 实测证据。实测环境为 Windows 10 x64、.NET SDK 11.0.101 / 运行时 11.0.1、C# 15、Release、`net11.0`；工作目录 `<repo>`。

**证据边界（先说明）**：

- 这里证明了库的 117 个单元/回环测试通过，以及 LookTool 的本地回环 UDP mock、两次公开站点单次短探测和两次离线形状回放的真实输出。
- **不是**真实 pcap 抓包验收，**没有**接入 CLI / relay / server / doctor，**没有**真实 relay 集成或隐藏流量分析，**不声明 G6、G7、G11 通过**。
- `public-probe-*.json` 是各 1 个短样本的被动首飞观测；只描述站点回复的 datagram 大小、包类别与时序，不是原站抓包，也不证明该站点可长期/稳定使用。
- 本地 mock 的服务器字节是库按合成形状和合成 ServerHello 生成的，不是从公开站点复制的流量；`replay-*` 是离线用同一 builder 构造的字节并回检，不发包、不复用公开站点的原始字节。

## 1. 实测命令与实际结果

所有命令退出码为 0（`test` 另外在 `-v q` 汇总为通过 117；`compare` 对 6158B mock 形状返回 0）。

```powershell
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$dotnet = '%USERPROFILE%/.dotnet/dotnet.exe'

# 1) LookTool（连带构建 TsubasaSharp.Look）：0 warnings / 0 errors
& $dotnet build scripts/interop/m4-look/LookTool/LookTool.csproj -c Release --nologo

# 2) 本地回环 UDP mock 的完整闭环（写下面的 mock-* 文件）
& $dotnet scripts/interop/m4-look/LookTool/bin/Release/net11.0/TsubasaSharp.Look.Tool.dll mock-e2e --out-dir docs/dev/evidence/m4-look-first-flight

# 3) 单元/回环测试（最近实测：通过 117 / 失败 0 / 跳过 0）
& $dotnet test tests/TsubasaSharp.Look.Tests/TsubasaSharp.Look.Tests.csproj -c Release --nologo -v q

# 4) CLI 冒烟：validate 与 compare（见 cli-smoke.log）
& $dotnet scripts/interop/m4-look/LookTool/bin/Release/net11.0/TsubasaSharp.Look.Tool.dll validate --file docs/dev/evidence/m4-look-first-flight/mock-probe-calibration.json
& $dotnet scripts/interop/m4-look/LookTool/bin/Release/net11.0/TsubasaSharp.Look.Tool.dll compare --expected docs/dev/evidence/m4-look-first-flight/mock-probe-calibration.json --actual docs/dev/evidence/m4-look-first-flight/mock-probe-calibration.json --client-bytes 2500

# 5) 公开站点各一次短采样（站名与结果见 §3；不要把占位符原样执行）
& $dotnet scripts/interop/m4-look/LookTool/bin/Release/net11.0/TsubasaSharp.Look.Tool.dll probe --site <host> --samples 1 --max-attempts 1 --read-wait-ms 700 --flight-gap-ms 100 --timeout-ms 15000 --out docs/dev/evidence/m4-look-first-flight/public-probe-<host>.json

# 6) 离线形状回放（不发包；写 replay-public-probe-*.json）
& $dotnet scripts/interop/m4-look/LookTool/bin/Release/net11.0/TsubasaSharp.Look.Tool.dll replay --input docs/dev/evidence/m4-look-first-flight/public-probe-cloudflare.com.json --out-dir docs/dev/evidence/m4-look-first-flight --client-bytes 2500
& $dotnet scripts/interop/m4-look/LookTool/bin/Release/net11.0/TsubasaSharp.Look.Tool.dll replay --input docs/dev/evidence/m4-look-first-flight/public-probe-www.google.com.json --out-dir docs/dev/evidence/m4-look-first-flight --client-bytes 2500
```

`looktool-build.log` 的末尾为 `0 个警告 / 0 个错误`。`test-run.log` 先保存 `dotnet test -v n` 的逐条“已通过”行，再追加 `-v q` 汇总：`已通过! - 失败: 0，通过: 117，已跳过: 0，总计: 117`，并记有 `test-summary exit=0`。

## 2. 文件清单

| 文件 | 内容 |
|---|---|
| `mock-probe-calibration.json` | 回环 UDP 探测产生的 schemaVersion 1 校准：source `udp-probe`，1 样本，6 datagram / 6158B。 |
| `mock-byte-evidence.json` | 回环 mock 的字节级 JSON：客户端 2 个 datagram 与服务器 6 个 datagram 的长度、类别、时序、ACK/CRYPTO 元数据、sha256 与小写 hex；含 ledger、比较结果、ServerHello 元数据、shapeValidation 与限制 notes。 |
| `mock-first-flight.hexdump.txt` | 上述客户/服务器 datagram 的 16 字节一行 hexdump + ASCII 与头部注释。 |
| `mock-e2e.log` | mock e2e 的 stdout 摘要。 |
| `public-probe-cloudflare.com.json` / `.log` | Cloudflare 单次短采样的校准 JSON 与命令日志。 |
| `public-probe-www.google.com.json` / `.log` | Google 单次短采样的校准 JSON 与命令日志。 |
| `replay-public-probe-cloudflare.com.json` / `replay-cloudflare.com.log` | 对 Cloudflare 公开 shape 的离线构造/回检证据与日志：完整匹配、Q=0。 |
| `replay-public-probe-www.google.com.json` / `replay-www.google.com.log` | 对 Google 公开 shape 的离线构造/回检证据与日志：3x 账本下截为 6 包。 |
| `cli-smoke.log` | `validate` 与 `compare` 的 stdout 和退出码。 |
| `looktool-build.log` | LookTool Release 构建日志（0 warning / 0 error）。 |
| `test-run.log` | `dotnet test -c Release` 的完整逐条通过记录与末尾 `-v q` 汇总。 |

## 3. 本地回环 UDP mock e2e（`mock-e2e`）

- 过程：`LocalMockSite` 绑定 `127.0.0.1:0`（生成时临时端口 50769，重跑端口会变）；`UdpLookSiteProbe` 用生产代码发客户端首飞（2×1250B，共 2500B）到该回环 UDP socket；mock site 收到后在同一个真实 UDP 回环上构造并回发 6 个 datagram；probe 再用 `LookServerFlightInspector` 解析回复、生成 `udp-probe` 校准；工具自检形状/大小/ServerHello 后写证据文件。它不是“打印假 JSON”，但输入形状与 ServerHello 是合成的，provenance 明确为 loopback mock。
- 服务端形状：`[40, 1250, 1250, 1250, 1250, 1118]`，6 个 datagram，共 **6158B**；依次为 `Initial(40, ACK)`、`Initial(1250, CRYPTO 0+1178)`、`Handshake(1250)`、`Handshake(1250)`、`ShortHeader(1250)`、`Handshake(1118)`。d1 覆盖完整 1178B ServerHello（不拆 ServerHello）；首个可容纳 64B `ReplyBody` 的 Handshake（d2）是回包槽，见字节证据的 `serverHello`/`serverDatagrams`。
- 账本：`received = 2500`，`factor = 3`，`threeTimesBudget = 7500`，`sent = 6158`，`remaining = 1342`；`ReplySent = true`，`IsComplete = true`，`StopReason = Complete`。
- 比较：期望/实际均 6 个 datagram、6158B，`datagramCountMatch = byteLengthsMatch = packetClassesMatch = true`，`Q = 0`，`withinThreeTimes = true`。
- ServerHello：`helloBytes = 1178`、`helloCryptoBytes = 1178`、`suite = 0x1301`、`group = 0x11ec`、`keyShareBytes = 1120`、`isHelloRetryRequest = false`、server SCID = `a1a2a3a4a5a6a7a8`。
- 生成时的 `observedAt` 是 `2026-12-24T15:21:11.4580986+00:00`（回环上的单次样本；以 JSON 为准）。`mock-byte-evidence.json` 记录证据来源为 loopback mock、不是 public capture、也不是 relay integration；其 `notes` 声明仅用于本切片验证，不是 G6/G7/G11 或隐藏流量证据。
- 具体字节：客户端两个 1250B Initial 和服务器六个 datagram 的完整 hex、长度、类别、ACK/CRYPTO 与 sha256 都在 byte evidence 和 hexdump 里；这里不重复粘贴大段 hex。

## 4. 测试结果

最近一次 Release 测试：**通过 117、失败 0、跳过 0**（`-v q` 汇总持续时间 866 ms）。测试文件与覆盖点：

- `ShapeAndJsonTests`：schema、顺序/类别/6158 合成向量、JSON roundtrip、畸形 JSON、非法结构 reason、样本必要性、目录过滤/上限 4/全无效抛错/显式测试回退。
- `ComparerAndRulesTests`：Q 与 firstMismatch、类别交换/大小差、预算字段仅诊断、站点/SNI/错误码规则。
- `LedgerTests`：3x 边界、拒绝不改状态、增加 received/按 IP 分账/并发不超预算。
- `ServerFlightTests`：6158 完整形状、两 Initial 的 CRYPTO 拆合、coalesced 包、首个合适 Handshake 作回包槽、容量不足与无载体拒绝、3x 下整 datagram 截断的所有边界、随机填充不影响 shape。
- `ClientFlightTests`：两个 1250B Initial、8B DCID/空 SCID、真实 X25519MLKEM768 与 X25519 share（1216 = 1184 + 32）、ALPN/QUIC TP、空 legacy_session_id、PN 0/1、构造失败。
- `CoverFlightTests`：默认 `[1250, 77]`、SHA384 → 93、extra 0..11、ACK 形状、Finished-like 随机 body、loopback 发送与 best-effort 失败返回 false。
- `ProbeAndCalibrationTests`：初始未就绪、首次失败不 ready、成功后 6h 刷新、持续失败保留 last-good 并 Degraded、退避 5→10→20→40→80→160→320→360 分钟、恢复、取消不改状态、无响应重试、无有效样本不回退。
- `LocalMockSiteTests`：真实 UDP 回环完整采样（`udp-probe`、Q=0）；拒绝 Retry / 非 hybrid group / 不支持套件 / 短 server SCID，均 `NoValidSample` 且不回退。

## 5. 公开站点单次短采样（真实 UDP，各 1 样本）

命令形式见 §1 第 5 条（`--site` 分别为 `cloudflare.com`、`www.google.com`；`--sni` 省略即等于 host）。两文件 `source` 均为 `udp-probe`，`site` 与 `sni` 为对应 host:443，样本数 1。

| 站点 | observedAt（原 JSON 值） | datagrams | 总字节 | 长度序列 | 首飞结果 |
|---|---|---:|---:|---|---|
| `cloudflare.com:443` | `2026-12-24T15:18:55.7301132+00:00` | 6 | 6548 | `1200,1200,1200,1200,1200,548` | 按 3x 账本可完整发 6 包；Q=0，Complete |
| `www.google.com:443` | `2026-12-24T15:18:41.6821201+00:00` | 7 | 7540 | `40,1250,1250,1250,1250,1250,1250` | 7540 > 3×2500=7500；离线回放截到 6 包 6290B |

**Cloudflare 观测细节**（`public-probe-cloudflare.com.json`）：

- d0 1200B：Initial 52B（ACK）+ ZeroPadding 1148B，afterMs 10.717。
- d1 1200B：Initial 1200B（ACK；CRYPTO 0+1143），afterMs 11.250。
- d2 1200B：Initial 87B（CRYPTO 1143+35）+ ZeroPadding 1113B，afterMs 11.259。
- d3 1200B Handshake（11.261）；d4 1200B Handshake（11.270）；d5 548B Handshake（11.272）。
- CRYPTO 两段合起来 1143+35=1178B；离线解析 ServerHello：1178B、suite 0x1301、group 0x11ec、key share 1120B。

**Google 观测细节**（`public-probe-www.google.com.json`）：

- d0 40B：Initial（ACK），afterMs 17.171。
- d1 1250B：Initial（ACK；无 CRYPTO），afterMs 17.725。
- d2 1250B：Initial（无 ACK；CRYPTO 0+1171），afterMs 17.753。
- d3 1250B：Initial（无 ACK；CRYPTO 1171+7），afterMs 17.755。
- d4 1250B Handshake（31.044）；d5 1250B Handshake（31.087）；d6 1250B Handshake（31.089）。
- 两段 CRYPTO 合起来 1171+7=1178B；解析得到的 ServerHello 同为 1178B、suite 0x1301、group 0x11ec、key share 1120B。
- 7 个 datagram 共 7540B，而 client 首飞只有 2500B，严格 3x 预算是 7500B——站点自身这个样本就超过 3x 40B。probe 只负责记录/校验站点形状；**服务端必须**依靠账本限制自己的发送（见 §6）。

两次成功采样都是在修复 `legacy_session_id` 缺陷（见 §7）之后各运行一次；仅代表当时当地网络和 DNS 首个地址的观测，不保证可重复或适用于其他时间/站点。

## 6. 离线回放真实 shape（`replay`，`--client-bytes 2500`，不发包）

`replay` 读取公开校准 JSON → `LookShapeCatalog.LoadJson` → 用合成的 `ToolTls.ServerHello`（1178B、suite 0x1301、group 0x11ec、1120B share）、64B `ReplyBody`、固定 DCID/SCID/HP key、`PatternRandom(0x42)` 和 `AmplificationLedger.AccountReceived(2500)` → `LookServerFlightBuilder.Build` → `LookServerFlightInspector` → `LookShapeComparer`。因此回放里的服务器字节是新构造的本地字节；公开输入提供的是期望 shape。

| 输入 shape | 实际构造 | 账本 sent / remaining | Build 结果 | 比较 |
|---|---|---|---|---|
| Cloudflare 6 包 6548B | 6 包 6548B `[1200,1200,1200,1200,1200,548]`；类别 `initial+zero-padding|initial|initial+zero-padding|handshake|handshake|handshake` | 6548 / 952 | Complete，ReplySent=true，firstUnsent=6 | count/bytes/classes 全 true，Q=0，within3x=true，firstMismatch=none |
| Google 7 包 7540B | 6 包 6290B `[40,1250,1250,1250,1250,1250]`；类别 `initial|initial|initial|initial|handshake|handshake` | 6290 / 1210 | AmplificationBudgetExhausted，ReplySent=true，firstUnsent=6，sent/planned=6290/7540 | count/bytes/classes 全 false（计数不同），Q=1，within3x=true，firstMismatch=`datagramCount@6:-1` |

- Cloudflare 回放与真实观测形状完全一致（`Q=0`、三匹配 true），`serverHello`：1178B / crypto 1178B / suite 0x1301 / group 0x11ec / key share 1120B。
- Google 回放：发到第 5 个 datagram（索引 4，首个 Handshake）时回包已发出；剩余字节 7500−6290=1210，不够第 6 个 datagram 的 1250B，于是 **在第 6 个 datagram（索引 6）之前停止**，一个字节也没有超预算，也没有把该 datagram 切成半包。`replySent=true`；`firstUnsent=6`。这是 ADR D2 第 4 条的预期行为，不是失败。
- 因为期望 7 包、实际 6 包，比较器的 `packetClassesMatch` 按实现规则为 false（即使前 6 包的类别逐项相同）；`Q=1` 只是诊断，不参与预算。

## 7. 过程中发现并修复的真实缺陷

**（a）server hybrid key share 长度校验错误（单元测试 mock e2e 发现）**

- 现象：回环 mock 一开始总以 `NotHybridGroup` 被 probe 拒绝。
- 原因：`UdpLookSiteProbe` 曾把 ServerHello 的 key share 长度和 `HybridClientShareLength − 32`（=1184）比较；X25519MLKEM768 **server** share 是 ML-KEM-768 密文 1088B + X25519 公钥 32B = **1120B**（`HybridServerShareLength`）。
- 修复：在 `QuicHybridClientHello` 加入 `MlKem768CiphertextLength = 1088` 与 `HybridServerShareLength = MlKem768CiphertextLength + X25519PublicKeyLength`（1120），probe 改用后者；测试与回环样本对应改为 1120B server share。

**（b）ClientHello 误带 TLS middlebox compatibility 的 legacy_session_id（公开探测发现）**

- 现象：修复（a）后初版公开 probe 对 Google/Cloudflare 都失败：`look-site calibration failed after 1 attempt(s); no valid sample (InvalidSampleShape: MissingServerHelloCrypto: ...)`（原因是站点的回复不含可解析 ServerHello CRYPTO；没有保留修复前的 error JSON，随后成功采样覆盖了它）。
- 诊断：用临时工具（已删除）以公开的 `QuicInitialKeys.Derive(...).Server.TryOpen` 解密站点 Initial，得到 220B CONNECTION_CLOSE，payload 开头 `1c412f0640b3...`，reason 文本：`28:TLS handshake failure (ENCRYPTION_INITIAL) 47: illegal parameter. SSLErrorStack:[tls13_server.cc:385] error:10000132:SSL routines:OPENSSL_internal:UNEXPECTED_COMPATIBILITY_MODE`。
- 原因：初版 `QuicHybridClientHello.Build` 生成了非空 32B `legacy_session_id`（TLS middlebox compatibility mode）；QUIC 按 RFC 9001 §8.4 不使用它。
- 修复：去掉随机 session ID 并写一个 0 长度字节（空 legacy_session_id，附 RFC 9001 §8.4 注释）；同步更新 `ClientFlightTests`（`hello[38] == 0`、字段偏移）与回环 mock/工具里的 `ToolTls.ServerHello`（`sessionIdLength = 0` → **1178B**，原测试夹具的 32B sid 为 1210B）；修复后 117 测试全过，Google 与 Cloudflare 的一次公开探测成功。
- 证据对照：合成向量 `tests/TsubasaSharp.Look.Tests/Vectors/sample-issue-6158-synthetic.json` 仍使用 1210B ServerHello 与 `crypto(0,1210)`，这是独立的静态测试向量；本目录 mock/公开回放里的 ServerHello 是 **1178B**。

## 8. 已知限制与未完成项

- 只接入库与独立验证工具；未接 `Cli` / relay / server / doctor，未实现真实握手会话、真实 relay 回复材料、证书验证、Finished 计算或 `E_LOOK_SITE_*` CLI 错误接线。
- 无真实 pcap 解析/生成/重放、无 5-tuple/未知流处理、无多站点路由；不能把本目录称为抓包验收。
- ClientHello 是自生成的 Chrome-like 形状（真实 X25519MLKEM768 keyshare、ALPN h3、QUIC TP），无 ECH GREASE，不是 Chrome 精确指纹模板；cover 的 Handshake ACK 和 Finished-like body 是随机占位（仅 header protection），不是合法 QUIC/TLS 帧；SHA384→93 仅有尺寸模型/测试。
- probe 每次 attempt 新建 socket 并立即重发；没有完整 QUIC 300ms 起指数退避定时器、不轮询非首选 DNS 地址、不跟随 Retry/HRR、不完成握手；只取首飞。
- `LookCalibrationService` 实现状态/退避/NextRefreshAt，但没有后台 6h 定时调度；上层需要自己驱动 `RefreshAsync`。
- 账本按 ADR 只在 datagram 边界发前缀；不拆包、不重传、不管拥塞/pacing；Google 7500B 预算下不能完整复刻其 7540B shape，这正是预算生效的实测例子。
- G6/G7/G11 未通过；不代表隐藏流量分析有效；公开探测样本很少，仅作形状/账本证据。

## 9. 相关文档

- [M4 look 首片规范](../../specs/m4-look-slice-zh.md)
- [LookTool 中文说明（scripts/interop/m4-look）](../../../../scripts/interop/m4-look/README-zh.md)
- [ADR：quic-look-first-flight](../../adr/quic-look-first-flight.md)（只读，未改）
