# ADR：M4 QUIC look 首飞校准、客户端掩护包与 look-site 约束

| 项 | 内容 |
| --- | --- |
| 状态 | **已接受为 M4 首个切片的设计基线；首片已落地（`TsubasaSharp.Look` + 独立 LookTool，117 项测试）。未接入产品 CLI/relay/doctor，不是完整 QUIC/TLS，G6、G7、G11 均未通过。** |
| 日期 | 2026-12-24 |
| 关联 | [上游 issue #36](https://github.com/AFK-in-RL/tsubasa/issues/36)、[维护者回复](https://github.com/AFK-in-RL/tsubasa/issues/36#issuecomment-8034012262)；[PLAN](../../PLAN.md) §4.1、§4.4、§10.3 |
| 上游核对 | [AFK-in-RL/tsubasa main](https://github.com/AFK-in-RL/tsubasa/tree/d6cf4c093d4a83f612ddde01053c2f8f82f99070) `d6cf4c093d4a83f612ddde01053c2f8f82f99070`（2026-12-24T13:10:32Z，`version/version.go:28` 为 `310-dev`）；最新发布 `v310.34`（tag commit `433632ed64f58ce201035d7445dec2baaca8c0c4`，2026-12-23，`tools/release/LAST:1` 为 `310.34`）。只读核对，未复制上游源码或抓包模板。 |
| 本地状态 | v10（代码至 `c47c1b5`）：在 [TsubasaSharp.Obfs](../../../src/TsubasaSharp.Obfs/) 之外，已新增 [TsubasaSharp.Look](../../../src/TsubasaSharp.Look/) 首片（首飞形状/3× 账本规划、look-site UDP 探针与校准、客户端首飞/掩护飞形状、离线比较/回放）与独立 [LookTool](../../../scripts/interop/m4-look/README-zh.md)。实现与证据见 [look 切片规范](../specs/m4-look-slice-zh.md) 和 [首片证据](../evidence/m4-look-first-flight/README.md)；未接产品 CLI/relay/doctor，无完整 QUIC/TLS 握手、真实 Finished/证书验证/ACK 或 pcap 抓包重放，G6/G7/G11 未通过。v12 无新增 M4 Look 代码；v14 M5 FakeTcp 可靠状态机加固（FakeTcp 83 项）仍不含 TLS look、QUIC 首飞产品接线或真实抓包；v19 未新增 M4 功能，共享 AWS-LC 库级矩阵、基础 UDP fast path 与自动包长实验回滚不改变本边界。当前本地 638 项、v19 全量 CI run `51678599292`（`eef41c1`）success；G6/G7/G11 未通过。“§8 命令与核对时输出”是当时只读快照。 |

## 1. 背景与威胁模型

### 1.1 issue #36 指出的缺口

被动观察者若把同一对外地址、同一 UDP 端口、同一 SNI/站点上的两种连接并排看，会发现：未认证的陌生人被接到真实站点，看到完整的、含证书规模 Handshake 包的 QUIC 首应答；而 `look=quic` 的 tsubasa 客户端此前只得到很短的服务端应答，客户端自己也没有在首飞后发送浏览器会发的 Handshake 形状包。结果不是“服务端像不像 QUIC”，而是**陌生人与已认证客户端的第一轮交换形状不同**，数数据报和字节长度就能区分。

issue #36 的建议是：(1) 服务端启动时向 `-look-site` 实测首飞，并定期刷新，按真实站点的数据报数量、长度和包类型回包；(2) 客户端发送合理的 Handshake 形状包（ACK/Finished 大小）；(3) 全程遵守 3 倍反放大限制。维护者在 issue 中确认：两项主要建议已在发布中；他称旧文档段落早于 1.0.0-rc.3，`main` 已改正。

### 1.2 本 ADR 的范围（只讨论被动首轮形状）

**范围内。** 同一观察点上的被动观察者，比较以下两条在**相同服务器 IP:端口和相同站点名**上的首轮交换：

1. 真实浏览器/未认证陌生人对真实 HTTP/3 站点（或对服务端 `look-site` 回落路径）的首飞；
2. Tsubasa-Sharp 使用 `look=quic` 时的客户端首飞、服务端首应答，以及客户端收到应答后的掩护包。

观察量限定为 UDP 载荷的**数据报个数、逐个长度及顺序、QUIC 包类别序列**（Initial / Handshake / 短头 / 零填充），以及时间戳记录。本文所有“字节长度”均指 UDP 载荷长度（socket 读写的 `len(datagram)`），不含 IP/UDP 头。

**范围外；不作承诺。** 本文的设计不能也不声称：

- 击败主动探测、定向重放或状态机 DPI；这些属于 G7 和后续 slice，**尚未通过**。
- 对抗流量分析、时序指纹、连接持续时间/总量分析，或握手后的浏览器行为；上游自己也在 `THREAT-MODEL.md:126-132`、`docs/how-it-works.md:1310-1319` 记录了握手后短包交换和隧道时序，本文不解决。
- 实现完整 QUIC/TLS、真实证书语义、浏览器连接复用或空闲重连。首飞与掩护包只是形状包，不是完整协议模仿。
- 宣称 G6（默认隐私）、G7（主动探测/重放）、G11（padding 开销）通过。G6/G7/G11 都还在 PLAN §10.3 的未通过清单里；本 ADR 不改变门槛。

## 2. 上游当前状态：实现、文档与“下一版”分开看

### 2.1 已核实：实现已在发布中，文档与 unit 修复只在 main

核对方式：用 GitHub 新建只读临时快照到 `%TEMP%/tsubasa-issue36-d6cf4c0`，检出 `d6cf4c0`；另取 `v310.34` tag commit `433632e`。以下都是**上游已观察事实**，不是我们的实现或实测抓包：

| 结论 | 上游路径与行号（`d6cf4c0`） |
| --- | --- |
| 启动即校准，之后每 6 小时；一次周期最多询问 4 次、每次读等待 700 ms | `relay/look.go:207-236`（`startLook` 在 `LookTarget` 非空时启动 `watchSiteQUIC`）、`relay/look.go:350-403`（`watchSiteQUIC` 的启动探测与 `lookSiteRecheck` 循环）、`relay/stream.go:1017-1019`（`lookSiteWait=700ms`、`lookSiteRecheck=6*time.Hour`、`lookSiteAsks=4`） |
| 站点解析后只问该地址；`LookTarget` 必须是主机名，IP 字面量不会做形状校准 | `relay/look.go:354-358`；`relay/look.go:233-235` 注释说明为何问陌生人实际会到达的地址 |
| 站点需回答 QUIC、选择混合 X25519MLKEM768、非 Retry、服务端 CID ≥8；否则日志要求换站 | `relay/look.go:364-385`；`internal/mimic/sitecheck.go:214-265`（`ProbeSiteQUIC`）；`relay/look.go:121-125` 等 |
| 一次站点首飞截到首个超过 100 ms 的静默间隔；记录每个数据报及其包类别（`i` Initial、`h` Handshake、`s` 短头、`z` 零字节、`?` 未知）、ACK 与 Initial 的 CRYPTO 区间 | `internal/mimic/sitecheck.go:103-143`、`internal/mimic/sitecheck.go:174-211` |
| 服务端保存站点首飞计划，随后每个应答随机选一个计划，**按数据报逐个数、逐个尺寸、逐个包类别**生成 | `internal/mimic/carrier.go:760-780`（`flightPlan`）；`internal/mimic/carrier.go:782-858`（`SetQUICFlights`，最多 16 个数据报，要求有 ServerHello 与可承载 reply 的 Handshake；不满足就不采用）；`internal/mimic/carrier.go:654-713`（逐数据报/逐包生成应答） |
| 只有第一个合适大小的 Handshake 包承载真实加密 reply/ServerHello；其余 Handshake 填充随机字节，短头/零填充按计划长度放入不可读内容 | `internal/mimic/carrier.go:650-657`、`internal/mimic/carrier.go:688-706`；`internal/mimic/carrier.go:590-601` 选择承载 reply 的槽位 |
| 没有可用 `-look-site` 或站点形状无法跟随时，回退为服务端自己的 **2 个数据报**：一个 Initial（1250）和一个 Handshake（1250）；不会伪装成真实站点的六包首飞 | `internal/mimic/carrier.go:45-60`（`Shape{Datagram:1250}`、`Filler:0`）；`internal/mimic/carrier.go:775-779`；`THREAT-MODEL.md:102-105`；`docs/how-it-works.md:1310-1314` |
| 3 倍反放大在握手应答与陌生人转发两条路径都实现；按源地址累计**字节**，不是包数；预算不足就按顺序截断应答 | `internal/mimic/acceptor.go:21-23`、`internal/mimic/acceptor.go:148`、`internal/mimic/acceptor.go:204-215`；`internal/mimic/probe.go:39-40`（`const amplificationFactor = 3`）、`internal/mimic/probe.go:71-93`（`room`/`sendTo`）；`PROTOCOL.md:667-676`、`PROTOCOL.md:718-724` |
| 客户端首飞是两个 1250 字节的 Initial 数据报，8 字节 DCID、无 SCID，ClientHello 来自 Chrome 模板并切成 CRYPTO 帧；每个数据报填充到固定长度 | `PROTOCOL.md:620-625`；`docs/how-it-works.md:682-685`；`internal/mimic/quicassemble.go:11-16`、`internal/mimic/quicassemble.go:24-35`、`internal/mimic/quicassemble.go:55-131` |
| 客户端成功认证服务端应答后，发送一次“掩护”第二飞：一个 1250 字节数据报（Initial ACK + Handshake ACK 形状包），随后一个 **77 字节** Handshake 包（Finished 形状）；服务端不需要也不依赖它们 | `relay/look.go:185-191`（仅在 `sess != nil` 后调用 `hs.SecondFlight()`，错误忽略）；`internal/mimic/carrier.go:883-930`（`SecondFlight`） |
| `77` 是默认 AES-128-GCM/SHA256 路径的算术结果：21 字节 Handshake 头 + 56 字节 Finished body（`ChooseSuite` 优先 AES-128-GCM，`tlsFinishedLen` 给 53 字节消息）；若走 AES-256-GCM/SHA384 则该公式会得到 93，并非恒定 77 | `internal/mimic/serverhello.go:196-205`；`internal/mimic/tlslook.go:72-79`；`internal/mimic/carrier.go:897-930` |
| 上游允许 Initial 因 ACK 帧变长而在规划尺寸不足时增长到所需大小；所以“尺寸一致”是正常站点首飞下的目标，不是 `carrier.go` 对所有输入的无条件保证 | `internal/mimic/carrier.go:682-686` |

**发布与 main 的差别。** `v310.34`（`433632e`）与 `d6cf4c0` 的以下三个实现文件 blob 完全相同：

- `internal/mimic/carrier.go`：`ae835bcdef666a642b0c71b55f0d64ddf78e3bed`
- `relay/look.go`：`7758081c2ea9883ac0f2547e2edb5856b0ca5f36`
- `relay/stream.go`：`de9dc5a53c68f289b3d15a79318d0c9e1c0dfa6d`

所以“两项主要建议已在发布中”有源码依据，不是仅存在于 main 的未发布改动。相反，`d6cf4c0`（2026-12-24，主题为 “docs, deploy: the look follows a handshake to its end; the tunnel's unit may listen on low ports”）把 `THREAT-MODEL.md:99-110` 和 `docs/how-it-works.md:682-692` 改成现在的说法；**`v310.34` 的旧 `THREAT-MODEL.md:99-103` 仍写着客户端不发送、服务端只发一个 Handshake 包**。main 的 `deploy/systemd/tsubasa-tun.service:25-26` 才含 `CAP_NET_BIND_SERVICE`；tag 版本第 24-25 行只有 `CAP_NET_ADMIN CAP_NET_RAW`。也就是说：**握手实现已在 310.34，威胁模型更正与低端口 unit 权限修复目前只在 main，尚未进入该 tag。**

### 2.2 仍是“下一版”而不是 main 现有实现

维护者回复还说了下一版本的四件事；本轮只核对 tsubasa main，绝不能把它们写进当前能力：

1. **客户端单边设置 look、服务端从 SNI 学站点**：main 中客户端仍要求 `LookName`（`relay/relay.go:2230-2231`，只有存在名称才握手），服务端仍只在显式 `LookTarget` 非空时启动探测/转发（`relay/look.go:210-236`）；`PROTOCOL.md:571-572` 仍说两端配置相同。main 未发现从 ClientHello SNI 自动建立 `LookTarget` 的路径；未配置时仍是 2 个数据报回退。
2. **yamabiko 空闲结束/像浏览器一样返回**：这是 yamabiko 仓库与下一版的行为，不在 tsubasa main；本轮未验证 yamabiko，不能当作已有实现。
3. **quick start 改用 `look quic` 与 443 端口**：main `README.md:192` 仍是 `-obfs`，不是 `-look quic`；仅 `README.md:171-175` 描述了 look。此项按维护者回复属于下一版。
4. **unit 的低端口能力**：已在 tsubasa main `deploy/systemd/tsubasa-tun.service:25-26` 修复；但如上所述不在 `v310.34` tag 中。

### 2.3 issue 评论中的数字（仅引用，不是我们实测）

维护者称用 `310.34` 捕获了 `www.google.com` 的一个例子。下表只是**一次 issue 评论中的观察**，我们没有独立重跑上游二进制、没有抓包，不应把它固化为 golden vector 或普遍保证：

| 交换 | 来源 | UDP 载荷长度（字节） | 说明 |
| --- | --- | --- | --- |
| 客户端首飞 | `PROTOCOL.md:620-625`、`docs/how-it-works.md:682-685` | `1250, 1250` | 两个 Initial；合计 2500 字节 |
| 客户端收到应答后的掩护飞 | issue 维护者回复；`internal/mimic/carrier.go:883-930` | `1250, 77` | 第一包是 Initial ACK + Handshake 形状；第二包是 Finished 形状 Handshake；不要求服务端读取 |
| 真实站点（Google）对一次首飞的应答 | issue 维护者回复，据称为 310.34 的一次捕获 | `40, 1250, 1250, 1250, 1250, 1118` | 回复没有给出包类别序列；合计 6158 字节 |
| 上游服务端对同一首飞的自有应答 | 同上 | `40, 1250, 1250, 1250, 1250, 1127` | 合计 6167 字节；最后一包差 9 字节，评论称站点自身每次也会变化 |

一个可复算的示例账本（基于上述评论数字）：客户端首飞 2500 字节，3 倍上限为 7500 字节；6167 ≤ 7500，尾部剩 1333 字节预算。**这是算术示意，不是我们的抓包证据。** 真实站点和网络会变化，尤其最后一包；我们的测试应以自己捕获的 4 个样本和实际包类别为准。

## 3. 决策：M4 首个切片怎么做

### D1. 从真实站点首飞校准，不用硬编码 Google 向量

- 配置要求显式 `look-site`（`host:port`，host 为 DNS 名；默认端口 443），并校验站点能提供与 QUIC look 兼容的 HTTP/3 应答：使用我们自己的握手组（目标为 X25519MLKEM768）、无 Retry、服务端 CID 至少 8 字节，且首飞可解析为仅含受支持的包类别。不合格就给出可操作错误并拒绝把该站当校准源。
- 启动（或 `doctor`/`setup`）在开始服务前完成首次校准；失败则不进入 ready。进入服务后每 6 小时刷新，一次周期最多 4 个样本，每次读等待 700 ms，首个 >100 ms 静默间隔前的数据报为该次首飞；这些数值与上游观察一致，便于对拍。
- 保留最多 4 个有效样本，每个握手随机选一个；这样站点自身最后几字节的差异也会被复现。若某样本容量或包类别无法匹配，丢弃该样本，不悄悄修补形状。
- 首次校准失败时：默认 `look=quic` 不启动/不就绪，不回退到 2 数据报；已有成功校准后在刷新中暂时失败，则保留 last-known-good 样本并将状态标为 `degraded`，按 5 分钟起指数退避、封顶 6 小时重试，绝不自动换成短应答。`doctor --json` 必须暴露最后成功时间、下一次刷新、样本尺寸与失败原因。
- 模板治理按 PLAN §4.4：Chrome-like QUIC Initial 模板由我们用真实 Chrome 抓包生成并记录版本/日期/生成器，**不复制**上游 `internal/mimic/chrome/quic_clienthello_158.hex` 的数据；本 ADR 只引用上游行为。

### D2. 服务端应答必须匹配数量/长度/包类别，并以 3 倍字节账本为硬上限

对每个有效样本保存一个不可变 `FirstFlightShape`：按顺序列出每个数据报的长度和其内按顺序排列的包类别与长度，Initial 还保留 ACK 标记与 CRYPTO 区间，用于决定 ServerHello 分成几段放在哪个 Initial。生成应答时：

1. **顺序和数量不变**：输出数据报数等于所选样本；每个数据报内包类别顺序匹配。未知包类别/无法解析的样本不进入样本集。
2. **尺寸先验证容量再采用**：Initial 必须装得下 ACK 与计划内的 ServerHello 片段；第一个大小足够的 Handshake 包承载真实加密 reply/ServerHello。若容量不足，丢弃该样本，不在生成时偷偷增大数据报。这是相对上游 `carrier.go:682-686` 容量不足时增长策略的、更严格的本地选择；验收要求输出与计划完全相等。
3. **只复制外形状，不复制站点密文**：真实 reply 放入一个 Handshake 包；其余 Handshake 用随机字节填满；站点尾部的短头/零填充只复现长度和首位形状（随机或零），绝不转发站点密文或证书冒充内容。
4. **反放大硬账本**：按未验证源地址维护 `received` 与 `sent` 的 UDP 载荷字节累计。每发一个数据报前必须满足 `sent + len(d) ≤ 3 * received`；不满足就停止发这个及后续数据报，绝不为了凑数量超预算。预算不足导致核心 reply 未发时，本次不发该包，让客户端重试；新收到的数据报继续增加 received。不得把不同地址的预算合并。握手会话就绪/地址被视为已验证后按协议转入正常发送，但首轮回包始终受此约束。
5. **回退显式化**：没有校准样本时绝不以 2 数据报回退作为默认客户体验；只有配置明确选择 obfs 时才走 obfs。无 `look-site` 的服务端若硬要启动 look，唯一的非发布测试入口是注入的测试 shape source，不暴露为用户级“忽略校准”开关。

形式化地，若 `C_i` 是客户端送达的每个 UDP 载荷字节数、`D_j` 是服务端发出的每个 UDP 载荷字节数，则首轮始终要求 `Σ D_j ≤ 3 × Σ C_i`，并且 `Σ D_j ≤` 与站点同首飞校准计划的总字节数。这个字节预算是**线性**的，不因包数量、重试次数或形状匹配而放宽。

测试辅助指标与安全预算分开记录：二次方尺寸偏差（quadratic size deviation，`Q`）定义为 `Q = (N_our − N_site)^2 + Σ_{i=0}^{min(N_our,N_site)-1} (S_our[i] − S_site[i])^2`，其中 `N` 是数据报数、`S[i]` 是**按顺序**的第 i 个 UDP 载荷长度（顺序或包类别不同直接 fail）。`Q` 的单位是 byte²，只用于报告和回归诊断，**不是协议账号，也不是可以换额外放大额度的预算**；包类别不符不经由 `Q` 掩盖。对固定计划单测要求 `Q=0` 且类别逐项相等；对活站点的多采样先记录分布，不预设武断阈值。

### D3. 客户端发送浏览器形状的首飞和收到应答后的掩护飞

- 客户端首飞：用自有的 Chrome QUIC 模板构建 ClientHello，放入两个各 1250 字节的 Initial 数据报；8 字节随机 DCID，无 SCID，ClientHello 的 CRYPTO 帧与 PADDING 按模板/抓包形状铺排。按协议做 QUIC 式首飞重试（300 ms 起倍增），不得依赖上游模板。
- 成功认证服务端首应答并建立会话后，best-effort 发送一次掩护飞：第一数据报 1250 字节，承载 Initial ACK 与一个 Handshake ACK 形状包；第二数据报 77 字节，承载 Finished 形状的 Handshake 包（默认协商 AES-128-GCM/SHA256 时按上游公式为 77；若协商到 AES-256-GCM/SHA384 则按套件计算并记录，而不是假装 77）。服务端不读取、不要求收到这些包；发送失败不破坏已建立会话。
- 这解决的是“客户端在首飞后没有 Handshake 包”的可见形状，不宣称实现了真实 QUIC Finished、证书验证或浏览器状态机。首飞模板更新/版本化见 PLAN §4.4。

### D4. 配置校验、显式回退与无 look-site 的风险

新增配置/CLI 语义（配置键名在实现时对齐项目命名，语义不得变）：

- `look=quic` **必须**有有效 `look-site`，且 `look-name`/SNI 必须与站点主机名一致；缺站点、站点为 IP 字面量或格式非法，配置校验失败。
- 互斥：`look` 与 `obfs` 不能同时开；`look-site` 在没有 `look` 时非法。若没有合格站点/校准失败，用户可显式选择**关闭 look 并启用 obfs**；加载器绝不自动把 look 降级为 obfs，也不在没有配置时静默裸跑。
- 启动/`doctor` 失败给出稳定错误码（建议 `E_LOOK_SITE_REQUIRED`、`E_LOOK_SITE_UNSUITABLE`、`E_LOOK_CALIBRATION_FAILED`、`E_LOOK_EXPLICIT_FALLBACK_REQUIRED`）与具体原因（非 HTTP/3、Retry、无混合组、CID 太短、包类别不可解析、读超时）。
- **无 look-site 的实测风险**：上游源码在没有可跟随形状时发送 2 个数据报（`Initial+Handshake`）；这与 issue 中真实站点一次 6 个数据报（包含多个 1250 字节及约 1.1 KB 尾部）的首应答在数量、长度和 Handshake 包数量上不同，且无法向陌生人展示真实站点。被动计数即可看出差距。因此本设计把“缺站点仍裸启动 look”视为配置错误，而不是可接受的默认回退。

### D5. 本切片的明确边界

**包含**：QUIC 首飞样本获取/校验/刷新与状态、形状模型和比较器、服务端首应答规划与 3 倍账本、客户端首飞模板接入和握手后掩护飞、配置 fail-closed/显式 obfs 回退、单元测试与捕获比较工具。

**不包含（留给后续 slice）**：未知 QUIC 流逐数据报转发到真实站点的完整 relay/地址验证、主动探测与重放对抗（G7）、fake-TCP 的 TLS look/诱饵栈、握手上层 padding 策略与 G11、流量时序/空闲/浏览器回访行为（yamabiko 的下一版方向）、完整 QUIC/TLS/HTTP3。**G6、G7、G11 仍未通过。首个切片即使单测全过，也不能据此宣称完整 QUIC look 或抗审查完成。**

## 4. 下一切片接口（提议；尚未创建代码）

落点建议为 `src/TsubasaSharp.Obfuscation`（PLAN §5.4 的规划目录，目前不存在）；以下为契约形状而非现存 API，命名在实现时可对齐现有 `Protocol`/`Cli` 风格：

```csharp
namespace TsubasaSharp.Obfuscation.QuicLook;

public enum QuicPacketClass { Initial, Handshake, ShortHeader, ZeroPadding }

public readonly record struct CryptoRange(int Offset, int Length);

public sealed record LookPacketShape(
    QuicPacketClass Class, int Size, bool Acknowledges, IReadOnlyList<CryptoRange> Crypto);

public sealed record LookDatagramShape(int Size, IReadOnlyList<LookPacketShape> Packets);

public sealed record LookFirstFlightShape(IReadOnlyList<LookDatagramShape> Datagrams)
{
    public int TotalBytes { get; }
}

public sealed record LookCalibration(
    string SiteHost, int SitePort, string Sni,
    IReadOnlyList<LookFirstFlightShape> Samples, DateTimeOffset ObservedAt);

public interface ISiteFirstFlightProbe
{
    Task<LookCalibration> ProbeAsync(string siteHost, int sitePort, string sni, CancellationToken ct);
}

public interface ILookShapeSource
{
    bool TryGetReady(out IReadOnlyList<LookFirstFlightShape> samples);
    ValueTask<bool> RefreshAsync(CancellationToken ct);
}

public interface IAmplificationLedger
{
    void AccountReceived(int datagramBytes);
    bool TryAccountSend(int datagramBytes);
}

public interface IServerFirstFlightBuilder
{
    IReadOnlyList<byte[]> Build(
        LookFirstFlightShape shape, ServerHandshakeMaterial material, IAmplificationLedger ledger);
}

public interface IClientCoverFlightSender
{
    ValueTask SendAfterHandshakeAsync(QuicLookSessionContext context, CancellationToken ct);
}
```

`ServerHandshakeMaterial` 必须把 ServerHello、sealed reply、ACK 与包头保护所需密钥封装起来，builder 不依赖网络或 UI。校准、规划和账本必须可在没有真实 socket 的情况下做确定性单测；随机选择用可注入 RNG。

以下为原先拟定的产品 CLI/JSON 契约（**产品 `tsubasa-sharp look ...` 仍未接线；首片实际提供独立 LookTool 的 `mock-e2e`/`probe`/`validate`/`compare`/`replay`，见 [LookTool 说明](../../../scripts/interop/m4-look/README-zh.md)**）：

```text
tsubasa-sharp look capture-site --site www.google.com:443 --samples 4 --out site.json
tsubasa-sharp look capture-server --server 127.0.0.1:443 --sni www.google.com --password-env TSUBASA_PASSWORD --out our.json
tsubasa-sharp look compare --site site.json --our our.json --json
```

- `look capture-site`：复用 `ISiteFirstFlightProbe`，发送浏览器形状首飞，记录原始 UDP 载荷长度和解析出的包类别/区间（不是只看总字节）。输出至少包含 `site`、`observedAt`、`samples[].datagrams[].{bytes,packets[].class}`。
- `look capture-server`：通过真实客户端握手走一次本机/指定服务端，记录客户端首飞、服务端首应答和客户端掩护飞；也应对同一端口发普通陌生人首飞并记录真实回落结果，供后续 relay slice 使用。
- `look compare`：报告 `datagramCountMatch`、逐包 `bytes` 与 `packetClasses` 是否匹配、`serverBytes`/`clientBytes`/`threeTimesBudget`/`withinThreeTimes`、`Q` 以及不匹配的第一处位置。**不要为工具写死 40/1250/… 这些数字。**

## 5. 验收与测试

### 5.1 单元/本地集成测试（设计验收项；首片实际覆盖见 [首片证据](../evidence/m4-look-first-flight/README.md)）

| 测试 | 断言 |
| --- | --- |
| 固定形状规划 | 输入不依赖外网的 `LookFirstFlightShape`（如 `[40] + 4×[1250] + [尾长]`，包类别为合成测试类别），输出的数据报数、每包长度、每包类别序列逐项相等；`Q=0`；不允许额外数据报 |
| 容量/失败样本 | 站点首飞中包类别未知、无足够大的 Handshake 承载本协议 reply、Initial 放不下 ACK+ServerHello，或超过 16 个数据报：样本被拒绝；全部拒绝则校准失败，不回退为短形状 |
| reply 放置 | 只有被选中的 Handshake 包包含真实加密 reply/ServerHello；其他 Handshake 为随机、非站点密文；解析器能恢复本协议握手；原始 payload 扫描不到明文 session id/counter（默认 look 路径） |
| 3 倍字节账本 | `received=0` 时不可发送；`received=2500` 时最多 7500 字节；边界处恰好放满可发，超过 1 字节不可发；截断保留前缀；核心 reply 放进预算才发；重试新收到的字节正确增加额度；不同源地址不共享额度 |
| 客户端首飞/掩护飞 | 首飞为两个 1250 字节 Initial；握手成功后生成 `[1250,77]` 掩护飞，第一数据报含 Initial ACK+Handshake ACK 形状，第二为 77 字节 Handshake；AES-128 路径实测 77，若换套件尺寸按公式算并断言；发送失败不影响会话 |
| 配置与状态 | `look=quic` 无 site、site 与 SNI 不一致、IP 字面量、look+obfs 同开均拒绝；显式 `look=obfs` 通过；首次校准失败不就绪；首次成功后刷新失败保留 last-good 并标 `degraded`，不自动短回包；`doctor --json` 字段完整 |
| 比较器 | 已知样本的 count/size/class 完全匹配通过；缺/多 1 个数据报、长度差 1 字节、包类别互换、尾包变化分别给出准确诊断和 `Q`；不是只比总和 |

写作时仓库没有上述项目/测试；v10 首片现由 `tests/TsubasaSharp.Look.Tests` 的 117 项测试覆盖形状规划、账本、探针解析、比较和离线回放。上表的 relay 首应答对拍、产品 `doctor --json`/配置状态与真实抓包等项仍未实现或未通过，不能把 117 项单测当作这些验收项已通过。

### 5.2 抓包/探测验收（未通过，且部分依赖后续 relay slice）

1. **站点观测基线**：在用于服务的真实网络路径上运行未来的 `look capture-site`，至少对同一站点采样 4 次，保存原始包长、包类别与抓包文件；记录日期、站点解析 IP、观察点、执行 commit。该 JSON 是后续回归的输入，不手工抄 issue 数字。
2. **服务端首应答对拍**：对同一首飞发送到我们的 `look=quic` 服务端，抓取其首应答，与站点样本集合比对：数据报数相等、逐数据报长度在所选样本允许范围内、包类别逐项相等；同时检查 `Σsent ≤ 3×Σreceived` 且 `Σsent ≤` 站点同首飞总字节。若用的是固定测试 shape，应逐项完全相等。
3. **同 IP:端口/同站点被动对比**：从同一观察点，分别触发 (a) 浏览器或陌生人到该 IP:端口、SNI 为 look-site 的连接（若此 slice 尚无 relay，则此步骤标为 **blocked/not passed**，由 relay slice 补齐）和 (b) Tsubasa-Sharp `look=quic` 客户端连接；对比首飞/首应答的数量、长度和包类别。被动查看 `tcpdump`/`tshark` 抓包只能验证“像”，不能据此宣称击败主动探测。
4. **随机与重放**：重复连接观察样本是否在有效站点样本间合理变化，不出现固定站点无关的尾包；重放/错误口令/随机 QUIC 等属于 G7 的检查，未实现 relay 前不得标通过。
5. **明确结果口径**：录下通过/失败、未运行原因。**G6、G7、G11 在本文状态下均未通过；** 本切片通过只能说明首飞形状子项有证据，不能替换整个 M4 门槛。

### 5.3 首片实际可运行的验证命令与产品接口（产品 look CLI 仍只是设计）

首片可由独立 LookTool 执行 loopback mock、单站点短探测、离线 compare/replay；命令与字段以 [LookTool 说明](../../../scripts/interop/m4-look/README-zh.md) 和 [look 切片规范](../specs/m4-look-slice-zh.md) 为准，下例只读/回环：

```powershell
dotnet build scripts/interop/m4-look/LookTool/LookTool.csproj -c Release
dotnet scripts/interop/m4-look/LookTool/bin/Release/net11.0/TsubasaSharp.Look.Tool.dll mock-e2e --out-dir artifacts/m4-look
dotnet test tests/TsubasaSharp.Look.Tests/TsubasaSharp.Look.Tests.csproj -c Release
```

`probe --site ... --out ...` 会向真实站点发送 UDP，需自行确认授权；它只观测首飞形状，不完成真实 QUIC 握手/证书验证，也不是 pcap 重放。原先拟定的产品组合命令 `tsubasa-sharp look capture-site|capture-server|compare` **仍未接线、目前不可用**。

外部抓包（对真实路径；循环网卡/本机测试不算真实路径验收）：

```powershell
tshark -i <iface> -f "udp and host <server-ip>" -w look-first-flight.pcapng
tshark -r look-first-flight.pcapng -Y "ip.addr == <server-ip> and udp.port == <server-port>" `
  -T fields -e frame.time_epoch -e ip.src -e ip.dst -e udp.length
```

逐数据报的 UDP 载荷长度是 `udp.length - 8`（`udp.length` 含 8 字节 UDP 头）；不要把 `frame.len`（含 IP/UDP 头）直接和本文的 socket 字节数比较。时间列只用于记录，不作为本 ADR 的时序同等性通过依据。

## 6. 复现上游核对（本轮实际做过的只读步骤）

以下命令在本机仓库外/只读快照进行，不修改 `C:/CaChe/tsubasa-ref`，不写本仓库其他文件。所需工具：`gh`、`git`、PowerShell 7。

```powershell
gh issue view 36 --repo AFK-in-RL/tsubasa --json number,title,state,body,comments,url
$d = Join-Path $env:TEMP 'tsubasa-issue36-d6cf4c0'
git clone --depth 1 https://github.com/AFK-in-RL/tsubasa.git $d
git -C $d fetch --depth 1 origin d6cf4c093d4a83f612ddde01053c2f8f82f99070
git -C $d checkout FETCH_HEAD
git -C $d rev-parse HEAD          # d6cf4c093d4a83f612ddde01053c2f8f82f99070
git -C $d show HEAD:version/version.go   # var Version = "310-dev"（第 28 行）
git -C $d show HEAD:tools/release/LAST   # 310.34
git -C $d grep -n -E 'watchSiteQUIC|SecondFlight|SetQUICFlights|amplificationFactor|lookSiteRecheck|lookSiteAsks' -- '*.go'
git -C $d grep -n -E 'look-site|lookSite|six hours|as many datagrams' -- THREAT-MODEL.md docs/how-it-works.md PROTOCOL.md
```

发布对照（`v310.34`）：

```powershell
git -C $d fetch --depth 1 origin refs/tags/v310.34
git -C $d log -1 --format='%H %s' FETCH_HEAD    # 433632e 310.34: ...
git -C $d rev-parse '433632ed64f58ce201035d7445dec2baaca8c0c4:internal/mimic/carrier.go'
git -C $d rev-parse 'd6cf4c093d4a83f612ddde01053c2f8f82f99070:internal/mimic/carrier.go'
# 两个哈希相同：ae835bcdef666a642b0c71b55f0d64ddf78e3bed；看 docs/THREAT-MODEL.md 与 unit 则不同
```

本轮本地核对：

```powershell
Get-ChildItem src -Recurse -File -Include *.cs,*.csproj |
  Select-String -Pattern 'LookSite|LookName|QuicLook|Obfs|look-site|obfs' -CaseSensitive:$false
# 核对时输出：无匹配；src 核对时只有 App.Avalonia、Benchmarks、Cli、Crypto、Protocol、Socks5、Streams、UdpIoBench
# （历史快照：M4 obfs 首片在该次核对之后新增 src/TsubasaSharp.Obfs；v10 又新增 src/TsubasaSharp.Look 与 LookTool，见上方实施状态）
```

关键预期（本轮实际看到）：main `relay/look.go:353` 的 `watchSiteQUIC`、`internal/mimic/carrier.go:790` 的 `SetQUICFlights` 与 `:889` 的 `SecondFlight`；`internal/mimic/probe.go:40` 的 `const amplificationFactor = 3`；main `THREAT-MODEL.md:99-110` 已改为“跟随到握手结束、按站点首飞回包”；main `README.md:192` 仍以 `-obfs` 作 quick start。

## 7. 后果、风险与后续顺序

- **收益**：在默认 `look=quic` 路径上，服务端首应答不再固定为 2 包，而能从真实 look-site 学到的样本中按数量/长度/包类别回放；客户端在首飞后补上浏览器会发的 Handshake 形状包；3 倍字节预算仍是硬安全边界。这正面回应 issue #36，并给出可测试、可抓包对拍的切片。
- **代价/风险**：启动依赖站点可达性与 DNS；失败会阻止服务启动（默认 fail-closed），必须给用户清楚的显式 obfs 回退与诊断。站点样本会随时间、CDN 节点和证书大小变化；6 小时刷新、最多 4 样本与 last-good 只能降低风险，不是完整浏览器模仿。`look-site` 本身仍需选 HTTP/3、混合组、无 Retry、CID 足够的站点。
- **不可误报**：这是首飞形状子项，不是完整 QUIC look；握手后的短包交换、流量时序和主动探测仍未解决（G6/G7/G11 未过）。不得把 issue 评论的数字写成我们的实测；不得把 `look=quic` 写成“不可检测”。
- **建议顺序**：先实现本文的 shape 模型/校准/账本/客户端掩护飞与配置 fail-closed、单元测试和 compare 工具 → 在自己的真实路径抓包对拍 → 补 unknown QUIC relay 与主动探测/重放验证（G7）→ 再做握手上层 padding（G11）、fake-TCP TLS look 等。每一步都保留失败证据和未通过状态。

## 8. 参考（固定到本轮核对快照）

- [issue #36](https://github.com/AFK-in-RL/tsubasa/issues/36) 与 [AFK-in-RL 的回复](https://github.com/AFK-in-RL/tsubasa/issues/36#issuecomment-8034012262)（2026-12-24；回复时间为 13:11:11Z）。
- [tsubasa main @ d6cf4c0](https://github.com/AFK-in-RL/tsubasa/tree/d6cf4c093d4a83f612ddde01053c2f8f82f99070)：`relay/look.go`、`internal/mimic/carrier.go`、`internal/mimic/sitecheck.go`、`internal/mimic/acceptor.go`、`internal/mimic/probe.go`、`internal/mimic/quicassemble.go`、`internal/mimic/serverhello.go`、`internal/mimic/tlslook.go`、`relay/stream.go`、`relay/config.go`、`relay/relay.go`、`cmd/tsubasa-tun/main.go`、`deploy/systemd/tsubasa-tun.service`、`README.md`、`THREAT-MODEL.md`、`PROTOCOL.md`、`docs/how-it-works.md`。
- `v310.34` tag commit `433632ed64f58ce201035d7445dec2baaca8c0c4`：仅用于确认上述实现文件与 main 一致、旧文档/unit 尚未更新。
- 本仓库 [PLAN](../../PLAN.md) §4.4（look/威胁模型/模板治理）、§10.3（G6/G7/G11）与 [runtime-form.md](runtime-form.md) 的文档格式约定。
