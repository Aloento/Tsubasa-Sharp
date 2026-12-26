# 协议

**简体中文** | [English](../en/protocol.md) · [项目 README](../../README.zh-CN.md)

本页描述 Tsubasa-Sharp 实际发布数据路径中的协议与已知边界。协议面向与固定版本上游 tsubasa 的基础 v2 UDP 会话互通，但**不**提供完整的上游功能对等。

## 分层

| 层 | 发布实现 |
| --- | --- |
| 载体 | UDP；中继路径另支持 fake-TCP（Linux x64/arm64）。直连 `client`/`server` 只使用 UDP |
| v2 会话 | 加密 UDP 数据报会话：X25519、Argon2id 预共享密钥派生、HKDF-SHA256 密钥分离、AES-256-GCM 认证加密 |
| 混淆 | 可选的 PSK 混淆外层：5 字节随机前缀，或 TLS 记录风格前缀 |
| 丢包恢复与重排 | 可选的代际 FEC、HARQ 与接收端重排；自适应探测可切换参数。仅用于直连 UDP 隧道与对应会话，不用于 TSMS/1 流负载 |
| 流与应用层 | TSMS/1：认证会话内的流（能力位 `0x8`）承载中继 TCP、本地 SOCKS5/HTTP 代理与 TUN TCP；经认证的 UDP 数据报扩展（能力位 `0x100`）承载 TUN UDP |
| 本地数据面 | `tun`：gVisor netstack（默认）或显式受管 netstack 终结本地 TCP，UDP 映射到数据报扩展，DNS 由主进程拦截并以 fake-IP 区分代理与直连 |

## UDP 会话握手与能力

- 双方以共享密码派生 PSK：Argon2id，salt 为字符串 `tsubasa-psk-v1`，`t = 3`、`m = 64 MiB`、`p = 4`，输出 32 字节密钥。
- 握手使用临时 X25519 密钥交换，经 HKDF-SHA256 派生方向密钥；记录层为 AES-256-GCM（12 字节 nonce、16 字节标签）与 TLV 握手消息。时间戳允许 ±120 秒偏差，防止陈旧握手重放。
- 握手重试从 250 毫秒开始逐次翻倍，最多 5 秒；临时密钥缓存在约 4 分钟内有效。
- 服务端在 `serve` 中根据密码与配置打开监听；会话（无论来自 UDP 还是 fake-TCP 载体）协商能力位：`0x8` 表示 TSMS/1 流，`0x100` 表示经认证的 UDP 数据报扩展。`0x100` 是私有扩展，不属于上游协议。
- 仓库包含 ML-KEM-768 原语，但发布数据路径从不声明后量子能力位（bit 0），也不进行 KEM 交换或阶段切换。客户端与服务端都不会协商 PQ。

## 数据、FRAG、FEC、HARQ 与重排

基础会话承载 `DATA`、分片 `FRAG` 与 `KEEPALIVE` 等数据报类型；分片重组由接收端完成。可选的可靠性与抗丢包机制如下：

- **外层 FEC**：按代生成修复块，代大小（`fecGeneration`，1–256，默认 16）与修复数（`fecRepairs`，0–256）可配置；不完整的代会在 20 毫秒后刷新发送。`fecRepairs=0` 关闭 FEC 与自适应。
- **HARQ**：NACK 驱动的选择性修复，要求 `fecRepairs > 0`。
- **接收端重排**：可选的缺口等待；默认深度 256、保持 40 毫秒、接受迟到数据 1000 毫秒。
- **自适应探测**：直连 `client`/`server` 在未显式指定 FEC 且未加 `--basic` 时默认启用。若某一方向连续两轮结论明确的探测中，应答送达率均不超过 50%，该方向的接收端会通知该方向的发送端，由后者改用 generation 16、repairs 8，并为其出站流量启用 HARQ。零应答或旧版对端不提供到达反馈的轮次不参与判定。该选择基于实测送达率，不测量审查环境，也不是延迟或吞吐的最优调参。
- **服务端基线**：`serve` 只接受 `fecGeneration=16`、`fecRepairs=0`、`harq=false`、`reorder=false`，其它值以 `E_SERVE_PROFILE_UNSUPPORTED` 拒绝。上游默认开启 HARQ 与重排，本项目默认关闭；上游的 `Rest`/`Wide` 自适应 FEC 声明在此未实现。
- 这些是会话的**外层**机制，只作用于直接 UDP 客户端/服务端的 UDP 数据报。`relay`/`socks5` 的 TSMS/1 流与 `tun` 不应用外层 FEC、HARQ 或重排；`socks5 --profile` 会忽略配置档案中的这些字段并打印警告。

## 混淆

`--obfs` 与 `obfsPrefix`（服务端 `obfsPrefix` 字段）需要两端一致。启用后每个数据报前添加与 PSK 相关的混淆外层：AES-256-CTR 与 17 字节外层头；前缀样式为 `none`/`random`（5 字节随机）或 `tls`（以 `17 03 03` 加长度的 TLS 记录风格前缀）。它是一个共享密钥的流密码外层，不是 TLS，也不提供协议伪装保证。

## TSMS/1 流（relay、SOCKS、TUN 使用）

`relay`、`socks5` 与 `tun` 在认证的 v2 会话内（UDP 或 fake-TCP 载体）使用 TSMS/1：能力位 `0x8` 表示支持流，客户端在流上发送 STREAM 帧，中继解码后为目标主机打开 TCP 连接并转发。目标域名只在运行中继的机器上解析。`socks5` 在同一本地 TCP 端口接受无认证的 SOCKS5 `CONNECT`（IPv4、IPv6、域名）与 HTTP 绝对形式请求/`CONNECT`，每条客户端连接处理一个请求，去除逐跳代理头；`BIND` 与 `UDP ASSOCIATE` 被拒绝。

UDP 负载使用经认证的数据报扩展（能力位 `0x100`）。`tun` 把代理规则的 UDP 流映射到该扩展，未协商或被拒绝时该流故障关闭，绝不回退为直连。直连规则依赖平台套接字保护器。

TSMS/1 是本项目自有协议，不是上游流协议。仓库中存在 `UpstreamStreams` 编解码器与部分 `StreamConnection`，但只在测试中使用：没有 REPAIR/FEC、没有发送节奏与拥塞控制、没有数据报投递，不进入发布路径。

## 载体指纹（fake-TCP）

fake-TCP 是中继路径的一等载体：它用原始 TCP 套接字承载同一个 v2 认证会话，之后仍是 TSMS/1 流与 `0x100` 数据报扩展。它不是 TCP/TLS 回退，也不承诺伪装或绕过特定网络。

- **平台**：只支持 Linux x64/arm64；需要 raw socket 与 RST 抑制规则（iptables/nftables），通常要求 root 或相应的 `CAP_NET_RAW`/`CAP_NET_ADMIN`。其它平台与 IPv6 端点（自动选择时）保持 UDP。显式要求 fake-TCP 而平台不支持时抛出明确的 `PlatformNotSupportedException`，CLI 返回 `E_TRANSPORT_UNSUPPORTED`。
- **服务端**：`serve` 的 `transport` 可选 `udp`、`fake-tcp` 或 `auto`。`auto` 在 IPv4 监听且运行时能力探测成功时，在同一端口同时绑定 UDP 与 fake-TCP；否则记录原因并只保留 UDP。显式绑定失败为 `E_TRANSPORT_BIND_FAILED`。
- **客户端**：`client` 配置档案的 `carrier`（默认 `auto`）与 `relay`/`socks5 --carrier auto|udp|fake-tcp` 控制选择。`auto` 在能力可用时：先尝试 UDP，`UdpFallbackDelay` 为 2 秒；若中继无响应，再用 fake-TCP，最长 `FakeTcpConnectTimeout` 5 秒或剩余握手期限；之后回到 UDP 用完剩余时间。能力不可用（Windows、macOS、其它系统）或端点为 IPv6 时，只用 UDP 并给予完整 `HandshakeTimeout`（30 秒）。
- **约束**：直连 `client`/`server` 仅 UDP，并拒绝 `--carrier`。会话建立后不会在载体之间在线迁移。`tun` 使用 fake-TCP 时需要把中继地址加入绕过列表（`RelayBypassAddresses`），否则原始数据包会回环进 TUN 路由；该组合未做运行时验证。
- **分享与探测**：分享 URI 与导出格式 `schemaVersion` 2 增加 `carrier`（`auto` 时在 URI 中省略），旧版 1 仍可读取并按 `auto` 处理。`doctor` 报告载体与 fake-TCP 能力细节；探测结果按运行环境缓存，并解释不可用的原因。

## IPv6

- **监听与地址语法**：通配监听 `*` 绑定 `IPv6Any` 并使用双模式（同时接受 IPv4 与 IPv6）。默认 `--listen *:PORT`，`setup server` 默认 `*:443`。配置、命令行与 URI 接受 IPv6 字面量，端点使用 `[addr]:port` 方括号语法。
- **代理与规则**：`relay`、`socks5` 的 SOCKS5 `CONNECT` 接受 IPv6 目标，规则库支持 IPv6 与 `IP-CIDR6`。但 `tun` 仍拒绝 `IP-CIDR`、`IP-CIDR6`、`DST-PORT`、`GEOIP`、`PROCESS-NAME` 等规则类型，只接受域名规则与 `MATCH`。
- **TUN IPv6**：`tun --ipv6` 打开 `TunnelHostOptions.EnableIpv6`，默认 IPv6 隧道地址 `fd00:111:222::1`、前缀长度 126。Windows 与 Linux 的捕获、应用与恢复包括 IPv6 地址、路由与 DNS；gVisor 处理 IPv6 TCP，UDP NAT 与 DNS 也支持 IPv6。`EnableIpv6` 与 `EnableFakeIp` 同时为真时校验失败并故障关闭；CLI `tun` 在 `--ipv6` 下自动关闭 TUN fake-IP，并为直接与代理 DNS 层都配置真实地址解析。`--ipv6` 下拒绝非 MATCH 的 `PROXY` 规则，非 MATCH 的 `REJECT` 仅在 DNS 层生效。恢复日志 schema 2 保存 IPv6 设置，读取 schema 1 时视为关闭。
- **DNS**：独立 `DnsResolver` 支持 fake-IP 与 IPv6。fake-IP 合成 `A`；`AAAA` 等非 A 查询交给配置的代理传输（绝不直连），代理池为空时返回空 NODATA。启用 fake-IP 时，代理层应答中任何区段的真实 A/AAAA 记录以及 SVCB/HTTPS 中的 IPv4/IPv6 地址提示都会在缓存和返回之前被剥离。
- **移动端**：Android 与 iOS 隧道引擎保持 IPv4 故障关闭，不提供 IPv6 隧道；iOS 扩展虽请求 `NEIPv6` 路由，但 `AllowIpv6=false` / `Ipv6Enabled=false`。macOS 没有 TUN 宿主实现。
- **验证范围**：真实操作系统的路由/DNS 变更与完整 TUN 路径仅在 Windows/Linux 上做过单元测试与模拟验证；没有完成提权后的端到端运行验证。

<a id="upstream-compatibility"></a>

## 上游兼容性矩阵与差距

对照固定版本：上游 `tsubasa` 提交 `808c8d6`，`yamabiko` 提交 `ea74a17`。可以成立的兼容性声明只有一条：**两端使用相同设置时，基础 v2 UDP 数据报会话可以互通**（X25519 + Argon2id PSK、AES-256-GCM、TLV 握手，以及已实现的 DATA/FRAG/FEC/HARQ/重排与混淆）。这不是完整功能对等。

| 能力 | 状态 | 说明 |
| --- | --- | --- |
| 基础 v2 UDP 数据报会话 | 可互通（设置一致时） | 握手、加密记录与已实现的数据报类型 |
| 后量子 ML-KEM | 未实现 | 仅含原语；不声明 bit 0，无 KEM 交换或阶段切换 |
| 自适应 FEC 声明（Rest/Wide） | 未实现 | 本项目的自适应探测是本地应答率探测，不解析上游声明 |
| 上游流协议 | 未用于发布路径 | `relay`/`socks5`/`tun` 使用 TSMS/1；`UpstreamStreams` 仅测试，缺 REPAIR/FEC、节奏与拥塞控制、数据报投递 |
| 中继 UDP 扩展 | 私有能力 `0x100` | 上游没有对应的可互操作扩展 |
| 多路径、路径选择、端口范围、漫游、报告、hop/carry | 不存在 | 仅 path 0 |
| `Look` 合成填充/整形研究 | 未接入 | 不进入发布数据路径 |
| QUIC/TLS 回退 | 不存在 | 只有 PSK 混淆外层，且不是 TLS |
| 上游 VPN/网关/多客户端 TUN | 未实现 | 本项目 TUN 是自己的本地 TCP 栈经 TSMS/1 中继，不采用上游 VPN/网关语义 |
| CLI 与配置兼容 | 否 | 参数与配置文件格式自成一套，不兼容上游命令行 |

上游仓库中的测试/互通脚本存在，但不在本仓库 CI 中运行。上游 `tsubasa` 与 `yamabiko` 以 PolyForm Noncommercial 1.0.0 许可；本项目**没有复制任何上游代码**，只把它们作为测试与基准的参考；相关实现是独立完成的。详见 [THIRD-PARTY-NOTICES.md](../../THIRD-PARTY-NOTICES.md)。请勿根据本页推断本项目与上游功能完全对等。
