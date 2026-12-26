# 协议

**简体中文** | [English](../en/protocol.md) · [项目 README](../../README.zh-CN.md)

Tsubasa-Sharp 在受支持的平台上通过 UDP 或 fake-TCP 载体承载版本 2 线协议会话。中继路径另行提供多路复用流与经过认证的 UDP 数据报扩展；可选的后量子协商会升级会话，可选的 Look 封装会改变 UDP 握手外观。本页说明实际分发路径使用什么、各项独立能力在哪里与上游不再互通，并区分已验证的干净回环互操作、只有本地测试的能力与尚未实测的路径。

<p align="center"><img src="../../assets/diagrams/architecture.svg" alt="Tsubasa-Sharp 分层数据路径" width="900" /></p>

## 分层数据路径

1. **本地入口。** `socks5` 接受本地混合 SOCKS5/HTTP 连接。普通 `tun` 捕获 TCP、按策略选择的 UDP 与 DNS，TCP 由 gVisor 辅助进程或托管栈终结；`tun --l3-vpn` 是独立的原始 IP 路径。移动应用使用进程内托管栈与平台原生的数据包流接口。
2. **中继会话。** 客户端先完成经过认证的 v2 会话，再打开流层：默认 TSMS/1，配置档案选择时使用上游风格 CapStream。TCP 目标与经中继的 UDP 流都经该流层承载；中继解析域名并连接或转发到允许的目标。
3. **内层帧。** 加密的 DATA 与 FRAG 帧承载负载和分片元数据；KEEPALIVE 与探测帧维护活性并提供本地丢包反馈。直接数据报会话更简单地使用同一套内层帧。
4. **可选丢包恢复。** 直接 UDP 会话可以使用外层 FECDATA/FECREPAIR、NACK 驱动的 HARQ 与可选重排缓冲。中继流会话不应用外层 FEC/HARQ/重排；CapStream 有自己的流级 REPAIR 与 pacing。
5. **载体与封装。** 会话使用 UDP 或 fake-TCP；外层混淆可以包装每个线数据报，Look 则塑造 UDP 握手与报文序列。载体在连接建立后固定。

## 基础 v2 会话

- **预共享密钥。** 口令经 Argon2id v1.3 派生：固定 UTF-8 盐 `tsubasa-psk-v1` 后跟两个 NUL 字节（共 16 字节），三次迭代、65,536 KiB 内存、并行度 4，输出 32 字节。双方必须使用相同口令。
- **握手。** 对等端执行临时 X25519 交换，并用经过 PSK 派生口令密钥保护的握手转录进行认证。时间戳检查接受约 ±120 秒。重复的临时密钥缓存约四分钟。HKDF-SHA256 以 X25519 共享密钥与 PSK 为输入，结合角色与转录上下文派生方向性会话密钥。
- **记录保护。** 会话负载使用 AES-256-GCM，12 字节随机数、16 字节标签。各会话阶段的重放窗口拒绝重复或过旧帧。出站握手重试从 250 ms 开始翻倍退避，上限 5 秒。
- **能力。** TLV 能力协商属于握手的一部分。常量包括 `CapPq = 1 << 0`、`CapStream = 1 << 3`、`CapDatagram = 1 << 4`、`CapCarry = 1 << 5`、`CapHops = 1 << 6`，以及 Tsubasa-Sharp 自定义的 `CapTsm = 1 << 12`。`CapTsm` 标识 TSMS/1 流帧（`0x0F`），不复用 `CapStream` 的含义。中继会话同时声明两种流能力，客户端请求时选择 CapStream；默认客户端要求 `CapTsm`。私有中继 UDP 扩展使用能力位 `0x100`，它不是上游能力。
- **帧。** 内层帧包含 DATA、FRAG、KEEPALIVE 与控制类型；分片负载在有界状态内重组。直接 `client`/`server` 命令使用这种数据报会话，只有一个固定对等端点、没有中继流；`--paths`/`--carry` 可增加本地多路径行为。

## 后量子协商

ML-KEM-768 位于实际分发的数据路径中。符合条件的端点声明 `CapPq`，并使用 KEM 帧（`0x0e`）协商混合会话。阶段 0 期间禁止应用数据；交换成功后派生升级密钥并切换到阶段 1。交换被拒绝或超时时，服务端与中继会清理会话，不会把它留在阶段 0。

`client`、`server`、`relay`、`socks5` 与 `tun` 都接受 `--pq off|auto|require`。直接命令与配置档案的默认策略是机会模式 `auto`：对端支持时声明并尝试混合升级，对端不支持时仍接受未升级的基础会话；`require` 拒绝没有 `CapPq` 的会话。`serve` 接受 `postQuantum` 的 `off`、`auto`、`require`。`setup server` 默认的 `recommended` 预设写入 `postQuantum=require`，`upstream-compatible`（别名 `basic`）写入 `auto`，显式 `--pq` 覆盖预设值。

Look 模式天然使用混合握手：它结合 X25519 与 ML-KEM-768，并拒绝 `--pq off`（以及 Look 名称与关闭策略同时出现的配置档案）。已确认的上游互通结果包括基础 v2 **UDP 数据报会话**（双向 ML-KEM 交换）与 **CapStream over UDP**（两个方向，详见下文矩阵）；不要把该结论扩展到 Look、TUN、fake-TCP、中继 UDP 扩展或多路径。`CapPq` 策略是本实现的本地策略；`require` 也不是对上游对等端每项性质的证明。

## 丢包恢复与重排

外层 FEC 把内层 DATA/FRAG 帧按代分组。发送端发出 FECDATA 源帧以及不超过配置上限的 FECREPAIR 符号。未满的一代在 20 ms 后刷新，或积满时立即发出，因此代大小是最大批处理策略，不提供零延迟缓冲。

- `--fec` 或 `--fec-repairs N` 启用固定外层 FEC。`--fec-gen N` 设置源帧数（`1..256`，默认 `16`）；修复符号为 `0..256`（默认 `0`）。
- `--harq` 要求 `repairs > 0`。它启用经过认证的 NACK、允许发送新的修复符号，并保留刚封存的代以支持重传；重排深度也必须大于零。
- `--reorder` 主动启用接收端重排，发生在外部 FEC 恢复与内层分片重组之后。`--reorder-depth`（默认 256）、`--reorder-hold`（默认 40 ms）与 `--reorder-late`（默认 1000 ms）限制其缓冲和时间行为。
- 自适应 FEC 是直接会话的探测行为。没有显式调优时，`client` 与 `server` 运行加密的 PROBEREQ/PROBE 轮次；某一方向上连续两轮结论明确且应答送达率不高于 **50%**（`TriggerDeliveryPercent = 50`）时，该接收端通知发送端针对该方向启用外层 FEC：代 `16`、修复 `8`，并启用 HARQ。零应答轮次和不回报到达情况的旧式对端属于结论不明确。链路良好时保持普通 DATA/FRAG。`--basic` 关闭探测。这个本地启发式不等于上游自适应声明；上游的 `Rest`/`Wide` 自适应并未实现。

中继流会话（`serve`、`relay`、`socks5` 及普通/三层 TUN）不应用外层 FEC、HARQ 或重排，而是在 UDP 或 fake-TCP 上使用选定的可靠流层。经代理的 UDP 尽力转发，不受外层 FEC 保护。FEC 会引入额外字节，只在部分丢包模式中改善送达；它不会创造带宽，也不保证延迟。

## 载体

### UDP 与 fake-TCP

UDP 是所有网络命令的基础载体。直接 `client`/`server` 只使用 UDP，并拒绝载体选择。中继、SOCKS5 与普通 TUN 可从命令行或配置档案选择载体。两种载体都承载同一套经过认证的会话与选定流层；更换载体不会改变端到端应用加密。

Fake-TCP 用用户态序列号/ACK 状态机构造形似 TCP 的 IPv4 数据报，支持 **Linux x64/arm64** 与 **Windows x64**；Windows arm64 与 macOS 明确以 `E_TRANSPORT_UNSUPPORTED` 失败。它不支持 IPv6 端点，并且需要：

- **Linux：** 原始 IPv4/TCP 套接字、`CAP_NET_RAW` 与 `CAP_NET_ADMIN`（或 root），以及限定范围的 RST 抑制。实现安装 iptables OUTPUT 规则（`--tcp-flags RST RST`，注释 `tsubasa-faketcp-rst-drop`），或回退到专用 nftables 表。打包的 systemd 单元授予这些能力与 `AF_NETLINK`。探测检查原始套接字权限、端口过滤与抑制，按进程缓存结果，并通过 `doctor` 与 `fakeTcpDetail` 报告原因。
- **Windows x64：** 管理员权限，以及放在可执行文件旁的 WinDivert 2.2.2 驱动与 DLL。使用 WinDivert 拦截发往其本地端口的入站与回环数据包，并注入包括 RST 在内的出站数据包。捕获的数据包在解析前会校验并修复校验和；出站流量不被拦截，因此端点可以把自身的 RST 送达对端。`native/win-x64` 与 win-x64 归档携带文件与许可，其他 RID 不携带。

`--carrier auto|udp|fake-tcp` 可用于 `relay` 与 `socks5`；配置档案为 `socks5` 与 TUN 保存 `auto|udp|fake-tcp`（默认 `auto`）。服务端安装程序保存同样的选项（包括 `auto`）。客户端中继自动选择先尝试 UDP 2 秒，再在探测可用时尝试 fake-TCP 至多 5 秒，总耗时受剩余的 30 秒握手期限约束，之后回到 UDP 用完余下时间；fake-TCP 不可用时保持 UDP。`serve` 的自动选择先绑定 UDP；仅当监听地址是 IPv4 且探测成功时，才在同一端口增加 fake-TCP，否则记录原因并继续提供 UDP。显式要求 fake-TCP 但平台或监听地址不支持时会失败，不会改成 UDP；可选 fake-TCP 探测失败不会停止 UDP 中继。

载体在连接建立后固定，不提供在线迁移。自动选择依赖握手探测，并不衡量网络审查。Fake-TCP 不保证绕过：基于特征的中间盒可能识别它，也没有普通 TCP/TLS 或 HTTP upgrade 备用回退。Android/iOS 使用 UDP；不支持时会明确拒绝 fake-TCP，移动端没有桌面辅助程序。

### 混淆与 Look

混淆（`--obfs`、配置档案 `obfsPrefix`）用 PSK 派生的 **AES-256-CTR** 与 17 字节外层头包装每个线数据报。前缀风格为无、随机（五字节）或类 TLS 记录；双方必须使用匹配风格。这一层**没有认证标签**，不是认证加密，也不是 TLS 或 QUIC，且不隐藏流量时序或体积。内层会话仍受 AES-GCM 保护；不得把单独的这一外层包装称为经过认证。混淆不能与 Look 组合。

Look（`socks5` 的 `--look quic`、`--look-name NAME`，原始 `relay` 的 `--look-site HOST:PORT [--look-shape PATH]`，`serve` 的 `lookSite`/`lookShapePath` 配置）只通过 UDP 实现：使用 X25519 + ML-KEM-768 的混合 Look 握手、类 Chrome ClientHello/QUIC 外观的报文序列与流量整形器。配置了真实 Look 站点的中继在目标校验与预算范围内把非 Look 数据报转发给该真实 UDP 站点。`serve` 要求关闭混淆并使用 `udp` 或 `auto`；自动模式遇到 Look 会强制选择 UDP，且与 fake-TCP 冲突。

外观形状文件使用 schema 版本 1。第一段有效样本序列提供包大小、流类别与填充；`afterMs` 会被校验，但**不会**作为发送延迟生效。没有形状文件时，第一组报文为两个 1250 字节 UDP 数据报。不会自动探测站点形状，必须提供形状文件。没有 TLS/TCP 版 Look，也没有退到真实 QUIC/TLS 服务器或真实 QUIC/TLS 备用路径的实现。Look 有已知答案、单元测试与本地集成测试，并与上游捕获的外观对比过合成的 Chrome 风格 ClientHello；但固定上游二进制的 Look 互操作尚未实测（yamabiko harness 也未构建或运行），不计入互通矩阵的通过项。它不同于上游自适应整形，也不同于上文的混淆。

## 流与中继 UDP

### TSMS/1

TSMS/1 是 Tsubasa-Sharp 为 `socks5`、中继与普通 TUN 提供的默认可靠流复用器。中继会话同时声明 `CapTsm` 与 `CapStream`；默认客户端要求 `CapTsm`，而 `upstreamStreams: true` 的配置档案请求 `CapStream`。TSMS/1 使用 `TSMS` 魔数、14 字节头、流帧标签 `0x0F` 与能力位 12（`0x1000`）。中继侧解析目标主机名；域名连接优先 IPv4，并以 250 ms 间隔错开发起 IPv6 尝试。保留的探测流用于中继活性检查。

SOCKS5 在本地无认证监听端口接受 RFC 1928 无认证 CONNECT。受限 HTTP 代理处理 CONNECT 或一条 absolute-form 明文 HTTP/1.x 请求，不支持 keep-alive、WebSocket 升级、SOCKS5 BIND 或本地 UDP ASSOCIATE。混合监听的预期用途是回环地址。目标应用使用 TLS 时，TLS 保持端到端；Tsubasa-Sharp 不提供 TLS 拦截功能。

中继 UDP 扩展（私有能力 `0x100`）在认证会话记录上承载关联 SOCKS5 的 UDP 流与 TUN 代理 UDP 流。这是 Tsubasa-Sharp 自有扩展，不是上游 `CapDatagram`/DATAGRAM 语义，也不是上游 TUN 代理语义。目的绑定与目标校验适用；经代理 UDP 为尽力而为。中继流会话不对外层应用 FEC、HARQ 或重排，TCP 流会话也不会获得直接 UDP 多路径。

### CapStream / UpstreamStreams

`TsubasaSharp.UpstreamStreams` 库独立于 TSMS/1 实现上游流层：能力 `CapStream = 0x8`，包含 REPAIR 的流级 FEC、pacing、拥塞控制、流控与 DATAGRAM。支持它的中继同时声明两种流能力；`upstreamStreams: true` 的配置档案为 `socks5` 与普通 TUN 选择 CapStream，中继的流客户端也会使用它。配置档案编辑器、CLI 配置档案导入/导出与分享 URI 都会保留 `upstreamStreams` 与 `lookName`；没有这些字段的旧分享文档仍可解析。

本仓库的协议测试、已知答案向量与中继集成测试之外，`scripts/interop/upstream/run.py` 已用真实二进制在干净 UDP 回环上双向验证 CapStream：本仓库 `UpstreamStreams` 测试入口（客户端请求 `CapStream`）到上游 `relay.NewServer` 时协商 `0x8`；上游 `relay.Client`（默认同时声明 CapPq 与 CapStream）到本仓库 CLI 中继时协商 `0x9`。两个方向都通过 131072 字节 TCP 回显。上游 relay 需配置 `Streams: true`，客户端需请求 CapStream，UDP 足够，不需要 fake-TCP。

这次实测也修正了本仓库中继的两个兼容点：采用上游客户端选择的 stream token，并回复 FieldReport/定时链路报告请求；修复前上游在约 62KB 后停滞，尽管 TALLY 仍正常。**这些结果只覆盖干净回环与匹配设置，不代表丢包或高延迟网络下的时序等价。** Look、fake-TCP、TUN、中继 UDP 扩展 `0x100`、TSMS/1、多路径与 yamabiko 均未实测。三层 VPN 只使用 TSMS/1，在创建隧道前拒绝 `upstreamStreams: true` 的配置档案；中继 UDP 扩展 `0x100` 仍与 CapStream 的 DATAGRAM 投递分离。

## 多路径与漫游

直接 UDP 命令通过独立 UDP 套接字实现本地多路径：`client --paths 1..16` 为每条路径打开一个套接字/平台端点（默认 1），`--carry 0..16` 允许额外的承载路径，`0` 表示不限。每条路径有独立的调度与状态。库提供路径报告（RTT 与丢包）、死路径避让/选择、经过认证的端点漫游/学习，以及 InPlaceOf 发送放置/替换原语。客户端会学习其对等端的路径端点。

限制：数据包传输只接入应用 UDP 套接字路径，尚未接通完整 FEC/HARQ/队列栈。路径在启动时固定；已分发的 CLI 不提供客户端自动触发端点替换或重新交换密钥。跳数 API 编解码器存在，但没有已分发 CLI 参数或生产调用方使用它。中继、本地代理、TUN 与移动端不协商这套多路径能力；不进行上游路径协商，也不会激活上游 `CapCarry`/`CapHops` 语义。命令行调度为轮转；更细的策略只在库层提供。多路径不是匿名功能，也不会为同一应用流复制出多份冗余密文。

## 三层 VPN

`tun --l3-vpn` 是承载完整 IPv4/IPv6 原始数据包的独立网关模式。它使用 **TSLV/1**（能力 `1 << 9`），通过认证流向保留的 TSMS/1 目标 `l3-vpn.tsubasa.invalid:1` 交换帧。12 字节协议头位于 Hello、HelloAck、Reject、Packet 与 Bye 帧之前；控制负载最多 512 字节，数据包大小为 576 至 65575 字节。配置档案必须使用 TSMS/1；`upstreamStreams: true` 会在启动前被拒绝。

服务端必须配置 `vpn` 网关对象，声明 `forwarder: userspace`、允许的客户端网段、目标网段、本机地址、MTU、数据包/会话上限与网关 ICMP echo。网关检查客户端身份、地址归属与唯一性、目标允许列表、TTL 递减、返回路径归属，并仅对网关本机地址应答 ICMP echo；不会在允许规则之外主动拨号或监听。它执行数据包上限，拒绝不允许的地址与重复的客户端地址。默认隧道 MTU 1400、IPv4 客户端默认地址 `10.111.222.1`；IPv6 需要同时提供 `--ipv6` 与 `--l3-ipv6-address ADDRESS`。

客户端三层 VPN 强制使用托管 netstack，从不启动 gVisor 辅助程序；关闭 fake-IP、规则与进程内 DNS 拦截，系统解析器除非设置 `--system-dns` 否则保持在绕过路径，且只接受 `udp` DNS 传输。转发器承载 TCP、UDP 以及发往网关本机地址的 ICMP echo，丢弃分片与不支持协议。它不是普通代理 TUN，不是上游 VPN/网关线格式，也不在桌面 GUI 中提供。该网关在本仓库中没有经过实机管理/运行时端到端验证；单元与本地集成测试不能替代部署验证。

## 普通 TUN 数据面

普通 TUN 是 Windows、Linux、macOS 的本地捕获引擎，组合 TUN 设备、TCP 终结器、DNS 策略解析器、fake-IP（IPv4 模式）、中继流客户端、认证的 UDP 数据报扩展、操作系统路由/DNS 所有权和恢复日志。它不是上游 VPN 或透明网关。设置与操作见[客户端](client.md)和 [TUN 捕获](client.md)。

- **TCP 终结器。** `--netstack gvisor` 是默认值。固定的 gVisor 源码构建成 Go 辅助程序，经标准输入/输出交换带长度前缀的原始 IP 包，并通过每次会话令牌认证的回环桥接请求每个流的目标。辅助程序不打开 TUN 设备；设备输入输出、路由、DNS 与策略仍由 .NET 主机掌握。找不到辅助程序时以 `E_TUN_GVISOR_HELPER` 失败，绝不会隐式回退到托管栈。`--netstack managed` 显式选择进程内 .NET 栈。辅助程序支持普通 TUN 的 IPv4/IPv6 原始 TCP，并为 win-x64、win-arm64、linux-x64、linux-arm64、osx-x64 与 osx-arm64 构建。
- **地址。** 普通 TUN 默认启用 IPv4 与隧道子网。`--ipv6` 在 Windows/Linux 增加 IPv6，默认地址 `fd00:111:222::1/126`，同时添加 IPv6 路由与 DNS，并关闭 fake-IP、改为返回真实 A/AAAA 应答。直连与代理两个 DNS 层都服务真实的 IPv4/IPv6 答案。此模式下非 `MATCH` 且动作为 `PROXY` 的域名规则会被拒绝，因为真实 IP 流无法映射回域名；非 `MATCH` 的 `REJECT` 只在 DNS 应答阶段执行，不约束之后直接使用真实 IP 的流。三层 VPN 改用托管栈。`--relay-ip` 仍是 IPv4 覆盖地址，在修改路由前解析一次。
- **TCP 路由。** TCP 流进入选定的流层（默认 TSMS/1；配置档案请求时使用 CapStream）。只有[配置](configuration.md)中受限的套接字保护路径才能直连。
- **ICMP。** 普通 TUN 丢弃 ICMP，不代发；三层 VPN 只允许发往网关本机地址的 ICMP echo。
- **DNS。** 明文 UDP/TCP 或经证书校验的 DoH/DoT 通过配置的解析器路径传输。Fake-IP 在本地应答 IPv4 A 查询，把非 A 查询转发给配置的代理 DNS 传输；没有此类传输时返回空 NODATA。fake-IP 启用时，代理应答中的真实 A/AAAA 与 SVCB/HTTPS 地址提示会被剥离。IPv6 模式关闭该映射，为直连与代理两层配置真实 A/AAAA 解析，并适用上面的 DNS-only `REJECT` 规则限制。见 [TUN DNS 与日志](configuration.md)。
- **规则。** 只接受手动中继组、域名规则、选定的仅域名规则集与末尾 `MATCH` 策略。IP/端口/进程/正则规则被拒绝；`MATCH,DIRECT` 需要平台套接字保护器。见 [TUN 规则](configuration.md)。
- **验证边界。** Windows 与 Linux 主机测试用注入的进程运行器和模拟集成覆盖路由/DNS 状态机；完整的提权路由修改路径尚未在此做实机验证。macOS CLI 主机支持、Android `VpnService` 与 iOS Network Extension 使用各自的平台代码，也尚未在本仓库中做设备验证。iOS 运行时激活还需要付费团队签名。Android 与 iOS 托管引擎的默认双栈配置都承载 IPv6；移动端不使用桌面 gVisor 辅助程序。

## 上游兼容性

Tsubasa-Sharp 是独立实现。互操作 harness 固定上游 `tsubasa`（`github.com/AFK-in-RL/tsubasa`）为 `808c8d6b231d4e1fc29f75843717d72ce63227ff`，并在不同的提交或脏检出时拒绝运行；`yamabiko` 只有参考固定项 `ea74a17ad3838795332a9fcb91438e7d83b1118a`，harness 不构建也不运行它。这些上游项目以 PolyForm Noncommercial 1.0.0 提供源代码；没有上游代码被复制进这个 AGPL 产品，参考 harness 不属于 CI，也不表示功能等价。

**已实测的互通结论：** 干净回环、匹配设置下的四个场景全部通过（Windows Release CLI）：基础 v2 **UDP 数据报会话**双向互通并完成 ML-KEM（两个方向都要求并记录混合升级，2048 字节回显经 FRAG 重组）；CapStream over UDP 双向完成 131072 字节 TCP 回显，包含前述 `0x8` 与 `0x9` 两种协商结果。基础场景使用双方一致关闭外层自适应、FEC、HARQ 与重排且关闭混淆的设置。它不是完整等价，也不等于已测量 FEC/HARQ/重排调优、混淆、自适应或丢包网络下的行为。明显差异包括默认值：推荐服务端要求 `obfsPrefix=tls` 与 `postQuantum=require`，上游兼容基线关闭混淆并使用 `postQuantum=auto`；Tsubasa-Sharp 默认关闭 HARQ 与重排，上游默认开启。不匹配的调优参数不会在握手时自动协商成兼容设置。

| 领域 | Tsubasa-Sharp 的行为 | 上游兼容边界 |
| --- | --- | --- |
| 基础 v2 UDP 数据报、ML-KEM 交换 | 直接 `client`/`server` 与协议库；直接命令 `CapPq` 默认 `auto`，可用 `off`/`require`；推荐服务端预设写 `require` | 固定上游 tsubasa 在干净回环上双向通过：双方匹配关闭混淆、自适应、FEC、HARQ、重排，2048 字节 UDP 回显经 FRAG，且都记录 ML-KEM 升级。不宣称覆盖流、中继、Look、TUN 或多路径。 |
| 自适应 FEC | 连续两轮送达率不高于 50% 时为一个方向启用代 16 / 修复 8 + HARQ；`--basic` 关闭探测 | 没有上游自适应声明 `Rest`/`Wide`；本地启发式不是其替代声明。当前上游 harness 只测量全部关闭的匹配基线，未测 FEC/HARQ/重排调优或自适应时序。 |
| 外层 FEC/HARQ/重排 | 只用于直接 UDP；中继流路径不应用 | 本次互操作实测关闭了这些可选机制；不把它当作调优或中继语义的对等证明。 |
| 流 | 默认 TSMS/1（`CapTsm = 0x1000`）；UpstreamStreams 实现 CapStream `0x8`，含 REPAIR/FEC、pacing、拥塞/流控与 DATAGRAM；默认中继同时提供两种流 | 固定上游 tsubasa 的 CapStream over UDP 已双向通过 131072 字节 TCP 回显：本仓库客户端到上游 relay 为 `0x8`，上游客户端到本仓库 relay 为 `0x9`（含 PQ）。上游 relay 需 `Streams:true`；本次只测干净回环、匹配设置，不保证时序一致，TSMS/1 是本项目私有协议。 |
| 中继 UDP 扩展 | 私有能力 `0x100`，在认证会话上承载目标绑定的流 | 不是上游能力，也不是上游 DATAGRAM/TUN 代理语义。 |
| 多路径、路径与携带 | 直接 UDP 路径与携带、路径报告/死路径避让、认证漫游与就地放置；CLI `--paths`/`--carry` | 仅本地行为；不进行上游多路径/路径协商；跳数编解码器没有生产调用方；不覆盖中继/移动端。 |
| Look | 带混合 ML-KEM 的类 QUIC UDP 握手、整形器、形状文件、中继站点转发 | 已实现并有本地测试；只与上游捕获的外观对比过合成的 Chrome 风格 ClientHello，未用上游二进制实测 Look/QUIC，也未构建或运行 yamabiko harness。没有 TLS/TCP 回退或自动形状探测。 |
| TUN、移动端与网关 | 本地 TCP 栈经 TSMS/1 或可选 CapStream，UDP 中继扩展，托管移动栈；三层 TSLV/1 原始 IP 网关 | 不是上游 VPN/网关或移动协议兼容实现。三层不是上游线格式兼容协议，且仅为桌面 CLI 功能。 |
| 载体选择 | UDP + fake-TCP（Linux x64/arm64 与 Windows x64）；`auto`/`udp`/`fake-tcp` 用于中继、SOCKS5、普通 TUN；直接命令仅 UDP | 载体选项是本产品自有设计；不提供迁移、普通 TCP/TLS 回退。 |
| CLI 名称、配置与 schema | `tsubasa-sharp` 命令与文档中的 JSON/分享格式 | 与上游命令行参数或配置格式不兼容。 |

## 运行影响

- **可达端点。** 中继使用一个端口：基础需要允许入站 UDP；fake-TCP 在同一端口上使用原始套接字构造的类 TCP 数据包，并需要相应平台权限。Look 需要配置一个真实可达的 UDP 站点供流量转发。没有通用 TLS/HTTP upgrade 回退。
- **策略必须匹配。** 口令、混淆（推荐预设为 `tls`）、载体、流模式，以及直接会话的外层 FEC/HARQ/重排与 PQ 策略都会影响建立。中继会话忽略配置档案的 FEC/HARQ/重排设置并给出警告。不匹配通常表现为握手失败或静默。
- **可靠性的代价。** FEC 修复符号与代刷新定时增加字节和延迟；HARQ 保留代状态并增加反馈；重排缓冲数据包；CapStream 的 pacing/拥塞控制改变突发行为。直接会话丢包探测对送达比例作反应，不衡量页面延迟或 CPU 开销。
- **有状态的权限。** TUN 路由、DNS 与恢复日志都是本机 OS 状态；三层网关与 fake-TCP 原始套接字同样影响主机网络。应干净停止；TUN 恢复时不要删除日志。不会自动安装防火墙规则。
- **没有通用透明代理。** 普通 TUN 丢弃 ICMP，只支持文档列出的规则子集。不内置第三方代理核心、订阅加载器、按进程匹配或任意协议透明拦截。只有目标本身提供 TLS 时，TLS 才保持端到端。

机密处理、主机可见性与签名见[安全与隐私](security.md)，恢复步骤见[运维与故障排查](operations.md)。
