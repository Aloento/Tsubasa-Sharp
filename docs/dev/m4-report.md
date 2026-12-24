# Tsubasa-Sharp M4 报告：obfs、look 首片、setup 配置与 padding 设计切片

> **2026-12-24 v19 更新（最新；下文 v10–v14 的测试/CI 数字为历史）**：v19 未新增 M4 功能；共享后端切至 AWS-LC（`7d87540`，库级矩阵 run `51664077736`，[ADR](adr/native-aead-matrix.md)），基础 UDP 路径加入受限零分配 fast path（`2fbbc03`），自动包长实验已回滚。当前 HEAD `eef41c1`，本地 Release **638 passed**（Crypto 51 + Protocol 132 等，见 §3），构建 0 警告/错误；v19 全量 CI run `51678599292`（`eef41c1`）success，最近已确认 v14 历史 CI `51646942315`（`3cb0cd3`，617 项）成功。CLI NativeAOT 最新 run `51671182857`（`b0995b3`，Windows/Linux x64）覆盖 obfs TLS 与 TSMS/1 回环（[摘要](evidence/aot-m3m4-b0995b3/summary.md)）。**Look/Config/Padding 未接运行时，G6/G7/G11 未通过；G0 仍未全部通过**。v19 公开链路报告待归档，详见 [PLAN §0.1](../PLAN.md)。

| 项 | 内容 |
| --- | --- |
| 日期 | 2026-12-24（Europe/Paris） |
| 状态 | **v19 当前：obfs、look 首片、setup 配置/校验库与只读工具已落地并验证；padding 仅有预算/长度规划库；v19 未新增 M4 功能，仅共享 Crypto/测试变更。Look 未接 CLI/relay，Config/Padding 未接运行时；G6/G7/G11 未通过，M0 G0 仍未全部通过** |
| 设计基线 | [docs/PLAN.md](../PLAN.md) v0.4 + §0.1 实施进度；门槛未降低 |
| 代码提交 | `00c1f0d`（Obfs 库/KAT）、`5c67d47`（CLI `--obfs`）、`c0b02dd`（测试兼容修复）、`af5e431`（Look 库/Tool）、`7ba9109`（Config/Padding 库/工具/样本）、`5e9398a`（CRLF 测试规范化）；v12 `88cfd13`；v14 `3cb0cd3`；v19 共享运行时 `2fbbc03`、`7d87540`、`e45d355`，AOT 证据 `b0995b3`，当前 HEAD `eef41c1`；v19 全量 CI run `51678599292`（`eef41c1`）success（最近已确认 `51646942315` @`3cb0cd3`，617 项） |
| 上游参考（只读） | 线协议/obfs：`808c8d6b231d4e1fc29f75843717d72ce63227ff`（v310.34）；issue #36 核对：上游 `main` `d6cf4c093d4a83f612ddde01053c2f8f82f99070` 与最新 tag `v310.34` `433632ed64f58ce201035d7445dec2baaca8c0c4` |
| 关联 | [obfs 规范](specs/m4-obfs-slice-zh.md) · [look 首片规范](specs/m4-look-slice-zh.md) · [setup/padding 规范](specs/m4-setup-padding-slice-zh.md) · [look 证据](evidence/m4-look-first-flight/README.md) · [setup 证据](evidence/m4-setup-spec-zh.md) · [首飞 ADR](adr/quic-look-first-flight.md) · [原生 AEAD 矩阵](adr/native-aead-matrix.md) · [CLI AOT 当前证据](evidence/aot-m3m4-b0995b3/summary.md) · [M5 报告](m5-report.md) · [v14 CI 记录](evidence/v13-ci-root-3cb0cd3.json) · [M3 报告](m3-report.md) · [M2 报告](m2-report.md) · [M0 报告](m0-report.md) |

## 1. 结论

**已交付并可运行验证：**

- `TsubasaSharp.Obfs`：上游兼容的发送前混淆层（`prefix[5] || nonce[12] || AES-256-CTR(body)`，密钥 `SHA-256("tsubasa-obfs-v1" || 0x00 || PSK)`），支持 `Random` 与 `TlsRecord` 前缀；无状态、每条 +17 B、无认证、无 padding，接收端忽略前缀。
- CLI 四个子命令 `client`、`server`、`relay`、`socks5` 均支持 `--obfs` 与 `--obfs-prefix none|random|tls`（默认 `random`；只给 `--obfs-prefix` 不给 `--obfs` 报参数错误）。握手与数据报都先 wrap/unwrap；CLI 的 `caps` 未因 obfs 改变。
- **Obfs.Tests 24/24**（含上游 KAT）；与上游 Go CLI 双向互通的 cross-prefix 场景 **34/34 检查通过**；obfs 与 M3 本地 SOCKS5/relay 叠加 **12/12 检查通过**。
- **Look 首片**（`TsubasaSharp.Look` + 独立验证工具 `LookTool`，`af5e431`）：首飞形状 JSON/校验、3× 反放大账本、服务端首飞规划/构造与整 datagram 截断、真实 X25519MLKEM768 客户端首飞、cover 形状、look-site 探测/校准状态与比较器；**Look.Tests 117/117**，UDP 回环 mock 与两次公开站点单次短探测+离线回放有原始证据。**不是完整 QUIC/TLS 握手，也未接产品 CLI/relay。**
- **setup 配置**（`TsubasaSharp.Config` + 只读 `TsubasaSharp.Config.Tool`，`7ba9109`）：自有的 `tsubasa-sharp.setup` schemaVersion 1、`china` profile 的默认文档生成、严格 JSON 解析、静态校验与稳定错误码；**Config.Tests 94/94**。同提交含独立的 `PaddingPolicy`/`PaddingSession` 预算/长度规划核心，仅设计切片。
- 对上游 issue #36 形成 [ADR](adr/quic-look-first-flight.md)：历史核对区分上游 `main`/v310.34 已实现、仅文档滞后、下一版本尚未验证的部分；v10 已落地 Look 第一层库与工具，但产品接线、真实抓包与完整握手验收仍缺。v12 无新增 M4 代码；v14 的 M5 FakeTcp 加固只是独立 raw 库，不含 TLS look/诱饵；v19 未新增 M4 功能，共享后端改为 AWS-LC（库级验证）且基础 UDP fast path 仅受限模式。G6/G7/G11 仍未通过，测试/CI 数字以 §3 与 [PLAN §0.1](../PLAN.md) 为准。

**明确不能声称：**

- **M4 未完成**：Look 首片没有接入 `Cli`、relay、server 或 doctor；没有真实 pcap 抓包/5-tuple/多站点路由、真实 relay 集成或完整 QUIC/TLS 状态机（无真实 Finished/证书验证/ACK 处理）。ClientHello 是自生成 Chrome-like 形状（真实 ML-KEM/X25519 keyshare），不是 Chrome 精确指纹；cover 的 Handshake body 仅随机占位并做 header protection；没有后台 6 h 调度器或完整 300 ms 重试定时器。
- **Config/Padding 未接入运行时**：配置文档是 setup 生成/校验格式，不是 PLAN §6.2 的完整运行时 Profile，现有 CLI 不加载；只做离线静态校验，不解析 DNS、不探测 HTTP/3/look-site/证书/端口、不生成或读取口令。Padding 只有预算/长度规划库：**没有线协议、默认档数值、KAT、服务端下发/摘要/更新或真实吞吐回归**，不等于 G11。
- **obfs 只是混淆层**：不认证、不提供语义机密性、无重放保护、不填充、不支持 QUIC 外观/fake-TCP/padding；安全性依赖内层 v2 Session AEAD。QUIC look 的形状/采样能力本身也不提供隐藏流量分析或不可检测性。
- **G6 未通过**（无默认配置抓包检查）；**G7 未通过**（无主动探测/重放抗性验证）；**G11 未通过**（无默认低开销 padding 档与吞吐/字节开销验收）。公开站点各一次短采样不等于抓包验收、稳定性或抗探测证明。
- issue #36 的 ADR 只做代码/文档核对与设计；本切片未解决上游 issue，不声称上游已被修复。M3 的 TSMS 是本地临时流复用、上游 streams 仅是首片；v19 M0 G0 仍因 UDP 批量 pps、产品服务/TUN AOT 等未全部通过，详见 [M0 报告](m0-report.md)。v19 的 AWS-LC 仅是 Crypto 库级矩阵，不改变 M4 Look/Config 的未接入状态。

## 2. 实现范围

### 2.1 obfs 线格式与库

| 项 | 实现 |
| --- | --- |
| 布局 | 偏移 0..4 `prefix[5]`；5..16 `nonce[12]`；17.. `body = payload XOR AES-256-CTR keystream` |
| 密钥 | `SHA-256(ASCII "tsubasa-obfs-v1") || 0x00 || PSK`（32 B），与数据面 HKDF 密钥独立；PSK 长度任意（空也接受，与上游一致） |
| 计数器 | 16 字节初始计数器块 `nonce[12] || 00 00 00 00`，按整个 16 字节大端递增；AES-256-CTR |
| Prefix 风格 | `Random`（上游 `ModePlain`）：5 随机字节 + 12 随机 nonce；`TlsRecord`（`ModeTLS`）：`17 03 03 || u16be(12 + payloadLen)`；接收端忽略前缀，TLS 长度字段被改不影响解密 |
| 开销/上限 | 固定 +17 B，无 padding；默认 max datagram 65535（payload ≤ 65518）；空 payload 封装后 17 B |
| API/行为 | `ObfsCodec(...).Wrap`、`TryUnwrap`、`Unwrap`、`TryPeekSessionId`；`ObfsPrefixStyle { Random=0, TlsRecord=1 }`。`<17` B 输入 `TryUnwrap=false`/`Unwrap` 抛 `FormatException`；无认证的 CTR 篡改不会报错，只会输出翻转后的明文（上游一致） |
| KAT 来源 | `benchmarks/oracle-upstream/m4/obfs_kat_generator_test.go` 在 gitignored 临时上游副本生成 `tests/TsubasaSharp.Obfs.Tests/Vectors/obfs-upstream-kat.json`（195,078 B；4 组 keyDerivation、28 固定向量、12 liveWrap）；默认 VAES 与 `-tags purego` 一致；临时副本已删除 |

细节见 [m4-obfs-slice-zh.md](specs/m4-obfs-slice-zh.md)。

### 2.2 CLI 接线

- `CommandLine.RunOptions` 新增 `ObfsPrefixStyle? Obfs`；`--obfs` 无值启用，`--obfs-prefix none|random|tls` 选择前缀；四个命令共享解析。`Program` 在 PSK 派生后创建 `ObfsCodec`，日志标注 `obfs=off|Random|TlsRecord`。
- `ClientRuntime`/`ServerRuntime`：握手请求/响应与已建立会话的所有数据报都经 `Wrap`/`TryUnwrap`；握手失败、短包、损坏包丢弃并继续。`StreamRelayRuntime`（M3 的 `socks5`/`relay`，TSMS/1 + v2 UDP）：握手与后续 STREAM/控制帧同样经可选 obfs。
- CLI 能力协商未变：普通 client/server `caps=0x0`，仅本地 stream relay/socks5 `caps=0x8`；不涉及上游 streams、QUIC look 或伪装。

### 2.3 与上游 obfs 的互操作

上游参数：`-obfs=true -obfs-prefix none|tls`（库内部 none→ModePlain，tls→ModeTLS）；本机上游二进制位于 gitignored `artifacts/m1/upstream`（`tsubasa-server.exe` SHA-256 `9e619e58…`、`tsubasa-client.exe` `4f81ed49…`），不签入仓库。

| 场景 | 我方 | 上游 | 结果 |
| --- | --- | --- | --- |
| A | client `--obfs --obfs-prefix tls` | server `-obfs=true -obfs-prefix none` | 6 个尺寸（1/64/1100/1300/3000/9000 B）逐字节一次回显 PASS |
| B | client `--obfs --obfs-prefix random`（或 none） | server `-obfs-prefix tls` | 6 个尺寸 PASS |
| C | server `--obfs --obfs-prefix random` | client `-obfs=true -obfs-prefix tls` | 6 个尺寸 PASS |
| D | server `--obfs --obfs-prefix tls` | client `-obfs=true -obfs-prefix none` | 6 个尺寸 PASS |
| N1 | 明文 client | `-obfs=true` server | 2 s 内无回显，双方进程仍存活 |
| N2 | 明文 upstream client | `--obfs --obfs-prefix tls` 我方 server | 2 s 内无回显，双方存活 |

结果 [interop-result.json](benchmarks/m4-obfs/interop-result.json)：`pass=true checks=34 passed=34`；脚本 [run-m4-obfs-interop.ps1](../../scripts/interop/run-m4-obfs-interop.ps1) 调用 [m4-obfs-interop.py](../../scripts/interop/m4-obfs-interop.py)，日志 `m4-obfs-interop-logs/`。

### 2.4 obfs + SOCKS5 代理 harness

`run-m3-proxy.ps1 -SkipBuild -Obfs -ObfsPrefix tls` 的同一 M3 场景（1 B–1 MiB、域名、半关闭、8 并发、拒绝恢复、RST 恢复）在 CLI 两端 TLS 前缀 obfs 下 **12/12 检查通过**；结果 [proxy-result.json](benchmarks/m4-obfs/proxy-result.json)，日志 `m4-obfs-proxy-logs/`。这是本地 TSMS/1 回环功能验证，不是性能或上游 streams 互通。

### 2.5 Look 首片（`af5e431`）

- 新增 `TsubasaSharp.Look`：首飞形状模型与 JSON（`schemaVersion=1`，datagram 长度/类别/时序/Initial ACK 与 CRYPTO 元数据）、校验/比较器（Q 仅诊断）、3× 反放大账本（按源 IP、并发原子记账、整 datagram 截断）、服务端首飞规划/构造、真实 X25519MLKEM768 客户端首飞、握手后的 cover shaped 包、`UdpLookSiteProbe` 与 `LookCalibrationService`（Ready/Degraded/last-good、6 h 刷新策略、5 min 起指数退避到 6 h）。
- **回环 UDP mock e2e**：客户端发 2×1250 B=2500 B；mock 回 6 datagram `[40,1250,1250,1250,1250,1118]`=6158 B；账本 budget 7500、sent 6158、remaining 1342，`ReplySent=true`、`Complete`，重建形状与原形状 Q=0。约 1178 B ServerHello、suite `0x1301`、group `0x11ec`、1120 B hybrid server share。见 [mock byte evidence](evidence/m4-look-first-flight/mock-byte-evidence.json)、hexdump、[证据 README §3](evidence/m4-look-first-flight/README.md)。
- **公开站点单次短探测**（各 1 样本，不是稳定性证明）：Cloudflare `6 datagram / 6548 B / [1200×5,548]`，离线回放完整 Q=0、remaining 952；Google `7 datagram / 7540 B / [40,1250×6]`，`--client-bytes 2500` 严格 3× 预算 7500 B 下只构造前 6 个 datagram=6290 B，`AmplificationBudgetExhausted`、remaining 1210、Q=1、`within3x=true`（按整包前缀截断，不超预算、不拆包）。见 [public-probe-cloudflare](evidence/m4-look-first-flight/public-probe-cloudflare.com.json)、[public-probe-google](evidence/m4-look-first-flight/public-probe-www.google.com.json)、[replay Cloudflare](evidence/m4-look-first-flight/replay-public-probe-cloudflare.com.json)、[replay Google](evidence/m4-look-first-flight/replay-public-probe-www.google.com.json)。
- **过程中发现并修复的真实缺陷**：server hybrid key share 应为 1120 B（1088 B ML-KEM 密文+32 B X25519），初版 probe 与 1184 比较导致 `NotHybridGroup`；ClientHello 曾带非空 32 B `legacy_session_id`，Google 返回 `CONNECTION_CLOSE`（`UNEXPECTED_COMPATIBILITY_MODE`），按 RFC 9001 §8.4 改为空 session id 后采样成功，ServerHello 同时改为 1178 B。详见 [证据 README §7](evidence/m4-look-first-flight/README.md)。
- **边界**：只接入库与独立 `LookTool`（`scripts/interop/m4-look/LookTool/`，说明 [README-zh.md](../../scripts/interop/m4-look/README-zh.md)），**未接 CLI/relay/server/doctor**；未实现真实服务端握手会话、Finished 计算、证书验证、真实 ACK、pcap 解析/导出/重放、5-tuple 分类、多站点路由、ECH GREASE 或 Chrome 精确指纹。probe 每次 attempt 新 socket 并立即重发，不跟随 Retry/HRR、不完成握手；校准库没有后台 6 h 定时器，只有显式 `RefreshAsync` 与 `NextRefreshAt`；cover 仅为长度/类别形状（Handshake body 随机，仅 header protection，不是合法 QUIC/TLS 帧）。详见 [look 首片规范](specs/m4-look-slice-zh.md)。

### 2.6 setup 配置与 Padding 设计切片（`7ba9109`）

- 新增 `TsubasaSharp.Config` 库与只读 `TsubasaSharp.Config.Tool`：生成 `tsubasa-sharp.setup` schemaVersion 1 的 `china` profile 默认 setup 文档（[china-default.json](../../src/TsubasaSharp.Config/samples/china-default.json)），严格 JSON 解析（未知/重复/错型字段拒绝）、静态校验、稳定错误码及路径；固定 LF、无时间戳时字节确定。
- 生成器默认值包括：FEC sources=16/repairs=1、HARQ 关、streams enabled、连接窗口 32 MiB、reorder 开启（256/40 ms/1000 ms）、sizeDiscovery=true、默认 `auto` 载体/TUN/QUIC look；这些是生成器默认，不表示已经过产品 owner 重新定版或运行时采用。quic 必须有 look-site 且 SNI 与 site host 一致，obfs 需显式前缀且与 look-site 互斥；没有自动静默回退。
- **Config.Tests 94/94**（含生成器/校验/工具/严格解析/Padding 规划测试）。只读工具实测：`sample` stdout 1696 B 与仓库样本逐字节一致（SHA-256 `a004009891393775be7184659db60ede0e4971148df7883957f6636c87c2a88c`）；`validate` 合法文件/stdin 退出 0 并输出 `OK: tsubasa-sharp.setup schemaVersion=1 profile=china`；非法样本退出 2 并给出 `E_TELEMETRY_FORBIDDEN`、`E_LOOK_SNI_MISMATCH`、`E_STREAMS_WINDOW_RANGE` 三条带路径诊断。见 [setup 证据](evidence/m4-setup-spec-zh.md)、测试日志、工具运行日志。
- **Padding 仅有独立设计核心** `PaddingPolicy`/`PaddingSession`：调用者显式给出 MTU 或 buckets、小写阈值、写入窗口、总预算、空闲心跳/提前结束策略，确定性返回长度计划/预算/停止状态；无默认档、无 wire/KAT、不接触载荷或 AEAD、不修改帧。没有 capability/摘要/更新、服务端下发/关闭信号、自动吞吐回归检测、CLI 接入或吞吐/开销测量，**G11 未测**。
- **边界**：Config 是 setup 格式，不是 PLAN §6.2 的完整运行时 Profile；现有 CLI/运行时未加载。仅 JSON、china profile；不解析 DNS/不探测 HTTP/3/look-site/证书/端口占用，不读取/生成/保存口令，不设置文件权限，不检查真实熵。没有接默认 CLI 集成或 G11；规范见 [setup/padding 规范](specs/m4-setup-padding-slice-zh.md)。

### 2.7 上游 issue #36：核对、ADR 与当前落地状态

详细证据/行号/设计见 [adr/quic-look-first-flight.md](adr/quic-look-first-flight.md)。历史核对事实不变：

- **上游 v310.34（tag）与 main 已实现**：`-look-site` 启动时与每 6 小时（`relay/stream.go:1017-1019`、`relay/look.go:353-403` 的 700 ms 等待/4 次询问/6 h）采样并缓存站点 QUIC 首飞，随后按站点首飞**数据报数量、尺寸、包类型**回放；无 `-look-site` 回退 2 个数据报；有 3× 反放大账本；客户端首飞与回覆后的 cover 形状（1250 B Initial、1250 B ACK+Handshake、Finished-like 包等）。
- **文档滞后**：上游 main `d6cf4c0` 已修正部分 THREAT-MODEL/how-it-works/unit 描述，而 tag v310.34 仍旧（如 `CAP_NET_BIND_SERVICE`、README `-obfs`）；维护者回复“已在 release、文档在 main 修正”基本与代码相符。
- **下一版本/未在 main 验证**：客户端单独 look（按 SNI 学习站点首飞）、yamabiko 空闲/浏览器回返、quick start 改 look/443 等未在本次核对的 main 中确认，不能当作已验证能力。
- **Tsubasa-Sharp 当前**：已有 obfs 与 **Look 首片**（库+LookTool，`af5e431`）：形状/账本/服务端与客户端构造/probe/校准/离线回放均有首片实现和测试，但**没有接入产品 CLI/relay/doctor，也没有真实 relay 集成、完整 QUIC/TLS 握手、pcap 抓包或校验收敛**。ADR 中计划的 `tsubasa-sharp look capture-site|capture-server|compare` 产品 CLI 仍**未实现**（独立 LookTool 的 validate/probe/replay 不等同于此）；真实抓包/测试矩阵仍未执行。
- 结论：issue #36 中“缺首飞形状”的主张对旧发布/旧文档部分成立，对当前 main/v310.34 已大部分实现；我们不把上游已实现或文档滞后当作自己的通过项，也不声称解决该 issue。G6/G7/G11 仍未通过，Look 后续接线、真实抓包与完整握手验收是剩余工作。

## 3. 验证记录

- **最新全解构建/测试（v19，`fc8c402`）**：Release 构建 0 警告/0 错误；`dotnet test TsubasaSharp.slnx -c Release --no-build` **638 passed / 0 failed / 0 skipped**（Crypto 51、Protocol 132、Socks5 44、Obfs 24、Streams 26、Config 94、Look 117、UpstreamStreams 22、Carrier 45、FakeTcp 83）。**v19 全量 CI run `51678599292`（`eef41c1`）success**；最近已确认全量 CI **[`51646942315`](https://github.com/Aloento/Tsubasa-Sharp/actions/runs/51646942315)**（`3cb0cd3`，617 项）Windows+Ubuntu success（[记录](evidence/v13-ci-root-3cb0cd3.json)）；`51631027395`（`88cfd13`，596 项）为更早历史。Config 的 Windows CRLF 差异由 `5e9398a` 仅修测试行尾规范化，样本生成/解析未改。历史 197 项快照见 `m2-m3-m4-tests.log`（CI `51599216589` @`c0b02dd`）。
- **M4 切片证据**：Obfs.Tests 24/24（[obfs 规范](specs/m4-obfs-slice-zh.md)）；LookTool 构建 0 warning/0 error、Look.Tests 117/117（`looktool-build.log`、`test-run.log`）；Config.Tests 94/94（`m4-setup-tests.log`）。测试数量不能替代各切片明确标注的功能边界。
- **CLI NativeAOT 冒烟（最新 run `51671182857`，`b0995b3`；run.json 记录 Windows/Linux x64 两 job success，细项与二进制来自[归档 Linux 摘要](evidence/aot-m3m4-b0995b3/summary.md)）**：Linux 原生 CLI 成功执行 `--help`、基线 1024 B、outer FEC 5120 B，以及 M3/M4 `relay`+`socks5` 本地 TSMS/1 回环：obfs off 与 `--obfs --obfs-prefix tls` 各 4 档（1/1024/65536/131072 B），摘要记录 2/2 stage、8/8 检查、395,266 B、`allStopped=true`；ELF 3,759,272 B。更早已记录的 `51631027362` @`88cfd13`（[记录](evidence/v12-ci-51631027362-aot.json)）为历史。**边界**：默认指令集（非 `IlcInstructionSet=native`），仅短时无损 loopback；不覆盖 Look/Config/Padding、上游 streams、丢包/乱序/HARQ、性能或产品服务；Crypto 的 AWS-LC 运行时矩阵仅库级，不等于 CLI 服务 AOT 或 Android APK 加载。
- **历史 harness 复跑**（代码 `5c67d47`，记录见 `c0b02dd`）：HARQ 4 场景/27 检查、M3 本地代理 12/12、obfs 代理 12/12、上游 obfs 互通 34/34；记录在 [m2-harq-evidence.md](evidence/m2-harq-evidence.md)、[m3-proxy-slice.md](evidence/m3-proxy-slice.md)、`m4-obfs-interop-logs/` 等。后续 `c0b02dd` 仅改 SOCKS5 测试预期，不改产品实现。
- **CI 状态**：run `51598277652`（`5c67d47`）仅 Ubuntu 上 SOCKS5 abortive Dispose 测试因 `ECONNRESET` vs EOF 预期失败；`c0b02dd` 仅让测试接受两者，随后 CI `51599216589` 通过（详见 [M3 报告](m3-report.md)）。`51646942315`（`3cb0cd3`，617 项）是最近已确认的历史全量成功；v19 全量 CI run `51678599292`（`eef41c1`）success，不将历史结果当作 v19 CI。

## 4. 仍缺少的 M4 工作（不包装成通过）

1. **Look 产品化**：接入 CLI/relay/server/doctor 与真实握手会话（证书验证、Finished、真实 ACK）；将 cover 占位包替换为合法握手形态；look-site 的后台 6 h 调度、300 ms 起重试/退避、失败回退策略、多站点、SNI 与路由；真实 pcap 采集/解析/回放、5-tuple 分类与未知流量；Chrome 精确指纹/ECH GREASE；现无真实 relay 集成验收。
2. **Config/Padding**：将 setup 配置接入运行时/CLI/Profile 并完成真实口令引用与文件权限；DNS/HTTP3/look-site/证书/端口检查；padding 的 wire 格式、默认低开销档、capability/摘要/版本更新/服务端关闭、自动吞吐回归与真实对称/不对称路径长短流测量（G11）；当前无 KAT/上游兼容承诺。
3. **M5 后续内容**：`TsubasaSharp.FakeTcp` 基础首片为 Linux x64 raw socket、最小端点状态机与 framed 单向互通；v14 独立 `ReliableTcpEndpoint` 增加有界队列、RTO、累计 ACK、乱序重组/FIN 等，FakeTcp 83 项，但未接生产 `FakeTcpConnection`/CLI；TLS look、`synGate`、诱饵 TCP 栈、TCP look-site、Carrier 产品接线、拥塞/跨主机/性能/AOT 仍未完成。见 [M5 报告](m5-report.md)、[加固证据](evidence/m5-faketcp-hardening/README.md) 与 [fake-TCP look ADR](adr/faketcp-look.md)。
4. **验收**：G6（默认配置抓包无明文 session id/counter）、G7（UDP look 主动探测/重放抗性）、G11（padding 开销）均未通过；v19 M0 G0 仍未全部通过（UDP batch pps 负结果、产品服务/TUN AOT 未证、Android UI 仅壳层）；M1/M2/M3 的 G1/G3/G4/G5 与 G2 等也未通过，全部保持原门槛。自动包长实验已回滚，不视作任何 gate 改善。
5. **平台/性能**：obfs 的 NativeAOT 冒烟只覆盖 Windows/Linux x64 的短时无损 TSMS/1 回环；Look/Config/Padding 未做 NativeAOT/AOT 冒烟，未在 macOS/Android 验证；无真实跨主机、丢包、弱网、吞吐、CPU、内存或长稳数据。Look 的公开站点仅各一次短采样，不能外推稳定性。v19 AWS-LC 库级矩阵仅证明库的加载/回退，Android 库未打包、iOS 未测；v19 未重跑 M4 性能，亦无 v19 公开链路正式归档。

## 5. 复现

```powershell
$env:DOTNET_CLI_TELEMETRY_OPTOUT='1'; $env:DOTNET_NOLOGO='1'
%USERPROFILE%/.dotnet/dotnet.exe build TsubasaSharp.slnx -c Release --nologo
%USERPROFILE%/.dotnet/dotnet.exe test TsubasaSharp.slnx -c Release --no-build
# v19 当前本地 638 项；v19 全量 CI run `51678599292`（`eef41c1`）success；AWS-LC 原生库验证见原生 AEAD 矩阵 ADR

# obfs 单测 + 上游 Go CLI 回环互通 + obfs(TLS) + SOCKS5（需要预构建上游二进制/已构建 CLI）
%USERPROFILE%/.dotnet/dotnet.exe test tests/TsubasaSharp.Obfs.Tests/TsubasaSharp.Obfs.Tests.csproj -c Release --nologo
pwsh -NoProfile -File scripts/interop/run-m4-obfs-interop.ps1 -SkipBuild
pwsh -NoProfile -File scripts/interop/run-m3-proxy.ps1 -SkipBuild -Obfs -ObfsPrefix tls `
  -LogDirectory docs/dev/evidence/m4-obfs-proxy-logs -Output docs/dev/benchmarks/m4-obfs/proxy-result.json

# Look 首片：构建 LookTool、单测、UDP 回环 mock 与离线回放
%USERPROFILE%/.dotnet/dotnet.exe build scripts/interop/m4-look/LookTool/LookTool.csproj -c Release --nologo
%USERPROFILE%/.dotnet/dotnet.exe test tests/TsubasaSharp.Look.Tests/TsubasaSharp.Look.Tests.csproj -c Release --nologo -v q
%USERPROFILE%/.dotnet/dotnet.exe scripts/interop/m4-look/LookTool/bin/Release/net11.0/TsubasaSharp.Look.Tool.dll mock-e2e --out-dir docs/dev/evidence/m4-look-first-flight
%USERPROFILE%/.dotnet/dotnet.exe scripts/interop/m4-look/LookTool/bin/Release/net11.0/TsubasaSharp.Look.Tool.dll replay --input docs/dev/evidence/m4-look-first-flight/public-probe-www.google.com.json --out-dir docs/dev/evidence/m4-look-first-flight --client-bytes 2500

# Config 生成/校验与工具证据（94 项测试；工具先经 dotnet test 构建或单独 build）
%USERPROFILE%/.dotnet/dotnet.exe test tests/TsubasaSharp.Config.Tests/TsubasaSharp.Config.Tests.csproj -c Release --nologo --logger 'console;verbosity=minimal'
pwsh -NoProfile -File docs/dev/evidence/m4-setup-verify-tool.ps1
```

公开 probe 命令模板、KAT 生成器、Look 边界与精确证据见 [look 证据 README](evidence/m4-look-first-flight/README.md)、[m4-obfs-slice-zh.md](specs/m4-obfs-slice-zh.md)、[m4-setup-padding-slice-zh.md](specs/m4-setup-padding-slice-zh.md) 和 [quic-look-first-flight.md](adr/quic-look-first-flight.md)。上游只读参考源码不签入仓库。
