# 协议概览：已实现切片与边界

> 最后更新：2026-12-25 · 基线 `ae7c4c0` · 状态：协议切片，不是完整上游兼容，也不是产品协议栈

**简体中文** · [English](../en/protocol-preview.md)

## 高层概览

Tsubasa-Sharp 是 C# 15 / .NET 11 的独立重写，目标是上游 tsubasa 的线协议与网络功能。当前普通 `client`/`server` 是 v2 **UDP** 基础会话（通告能力位 `0`）。本地代理 `relay`/`socks5` 握手通告能力位 `0x108`：stream `0x8`（自有临时 TSMS/1 复用，承载 TCP）加 UDP 扩展 `0x100`（认证 UDP 数据报按流代理）。代理与 TUN 数据面已接入按流 UDP：每条 flow 的目标由 relay 校验并固定，best-effort、有界队列、丢弃计数、单 relay、无自动重连；本地 SOCKS5 监听本身仍只支持 TCP CONNECT，不提供 UDP ASSOCIATE。

上游 streams 线兼容、FakeTcp 生产载体、自动载体选择、Look/QUIC 多为库、harness 或目标设计。FakeTcp 可靠通道、Carrier 协调器与 Android VpnService 宿主已提交但没有产品数据面接线或验收。TUN 设备适配器、VpnHood TCP terminator、Routing/DNS 策略桥与认证流客户端已由前台提权 `tun --profile` 组合，并在一次隔离 Linux netns 真实特权运行中验证了正常生命周期与部分数据路径；这不等于 G12/G13 通过，也没有桌面 UI TUN 或 Windows Wintun/macOS/Android 实跑。

协议不是 Clash/Mihomo/sing-box 配置兼容层，也没有完整通用 HTTP 转发器；`socks5` 的本地监听只提供受限 HTTP 桥，支持 `CONNECT` 与单请求 absolute-form 明文 HTTP。长期目标见 [PLAN](../PLAN.md)，当前证据以 [2026-12-25 进度证据](../dev/evidence/plan-progress-2026-12-25-zh.md)、[M6/M7 切片证据](../dev/evidence/m6-m7-slices-zh.md)与[验证状态](verification.md)为限。

## CLI 路径已接线的部分

| 部分 | 当前实现 | 边界 |
|---|---|---|
| v2 基础会话 | 口令派生 Argon2id PSK、X25519 握手、TLV 能力协商、DATA/FRAG/KEEPALIVE/none 帧、重组、防重放窗口、握手重试 | 基础 v2 切片；没有完整上游 streams 数据面、PQ、carry/hops 或 look |
| 外层 FEC、HARQ、重排 | `client`/`server` 可配 FEC/HARQ 与内层 DATA/FRAG 序号重排；默认自适应探测在回复不足 80% 时启用 FEC+HARQ；能力位仍是 `0`；`serve` 只接受 relay 基线 `fecGeneration=16`/`fecRepairs=0`/`harq=false`/`reorder=false` | 固定配置不是全局最优或已验证性能收益；`socks5`/`tun` 流路径不应用档案 FEC/HARQ/reorder。公开 v19 仅 3/6 路径 goodput 不低于上游 |
| 混淆 | `--obfs`：PSK 外层 AES-256-CTR，17 字节头与 `none`/`random`（5 字节）或 `tls` 风格前缀；包装 UDP 线报文 | 不是 TLS/QUIC 握手或完整伪装；不隐藏流量分析元数据 |
| 本地流代理 | 一个无鉴权本地端口提供 RFC 1928 SOCKS5 CONNECT 与受限 HTTP 代理：`CONNECT` 加一个 absolute-form 明文 HTTP/1.x 请求；与 `relay` 的 streams 能力 `0x8` 走临时 TSMS/1（STREAM `0x0f`） | 本地监听**不与上游 streams 线兼容**；无 BIND、UDP ASSOCIATE、客户端鉴权、HTTP keep-alive/升级或产品防泄漏；HTTP 桥无真实浏览器/OS 代理 E2E。UDP 只在 relay 按流扩展，不是本地 SOCKS5 UDP |
| 转发、UDP 与出口 | `client`/`server` 转发 UDP 到单一 `--upstream`；`relay` 解析域名并为已接受流建立目标 TCP，按认证 UDP 扩展转发数据报；`socks5`/`tun` 经同一 relay 代理 UDP。域名连接采用 IPv4 优先、250ms 交错启动的 Happy Eyeballs | 预览出口；UDP 不重传/保序、有界队列丢弃、无自动重连或公网/其他平台验收。`tun`/`socks5` 保护器与规则条件见下 |
| `tun --profile` | 前台提权 CLI 组合 IPv4 TUN 适配器、TunnelHost OS 路由/DNS 所有权/恢复日志、TCP terminator、Routing 与 DNS 策略桥、按流 relay UDP 与条件性 DIRECT；隔离 Linux netns 单次正常生命周期已实跑 | 只 IPv4；窄规则；非 MATCH DIRECT 拒绝，`MATCH,DIRECT` 需平台 socket protector，否则启动前拒绝。没有 UI TUN、Windows/macOS/Android 实跑、泄漏抓包、崩溃恢复、长期稳定性或性能验收。DoH/DoT 与 `data/rule-data` 仅在库层，未接线 |
| setup/serve/share/rollout | `setup server` 写仅所有者可读配置及机密 URI/QR；`serve` 运行前台 UDP relay 并写状态；`share inspect/export` 脱敏、`share qr` 渲染完整 URI；签名 `upgrade`/`rollback`/`rollout` 只针对 Linux 打包服务端布局或测试布局 | 不安装/启动服务、不改防火墙、不探测 look-site；没有已发布安装器。Rollout 无实机 systemd 验证。`status.health` 是 `unknown`，不是实时端口证明。URI/QR/服务端配置含明文密码 |

v2 基线见 [v2 wire 规范](../dev/specs/v2-wire-zh.md)与 [M1 协议核心证据](../dev/evidence/m1-protocol-core.md)；代理 harness 见 [M3 本地代理证据](../dev/evidence/m3-proxy-slice.md)；混淆见 [M4 obfs 规范](../dev/specs/m4-obfs-slice-zh.md)；真实 TUN 步骤与结果见 [Linux TUN 实跑证据](../dev/evidence/live-tun-relay-2026-12-25-zh.md)。

## 库、harness 与接线现状

| 库/实验 | 已有内容或证据 | 尚缺什么 |
|---|---|---|
| 上游 streams 兼容（`UpstreamStreams`） | 上游 streams 线编解码与最小连接状态机（22 个测试）；harness 回显 4096/131072/1048576 B | 未接入 CLI/SOCKS5；需要仅 harness 的 `FieldReport`；没有 FEC/REPAIR 生成、pacing/CC、自适应窗口、丢包或 AOT 产品验证；不替代 TSMS/1 |
| FakeTcp 与可靠端点 | Linux x64 raw-socket 自回显/分帧互操作、可移植 IPv4/TCP 编解码、可靠端点测试；生产连接经 `ReliableTcpEndpoint`（库/测试） | 未接入产品 CLI/UI；没有生产载体、拥塞控制、跨主机、真实 TUN 或性能完成；状态机可被 DPI 识别 |
| Carrier 自动选择 | 确定性兼容选择器；有状态 UDP/fake-TCP 协调器、fail-closed 阻断态与确定性假测试 | 未接入 CLI/UI 或真实网络适配器；没有实测产品 carrier 切换、跨主机验证或 G8 通过 |
| Look、Padding 与 Config | Look 首包形状/采样研究与 mock（不是完整 QUIC/TLS）；padding 长度模型测试；setup v1 配置校验/生成 | Look/padding 未接运行期；没有完整 Finished/证书/ACK、捕获计划或 wire padding KAT。Config 切片用于 CLI `setup server`（只写文件，不是安装器） |
| `Client.Net`、`Dns`、`Rules` 与规则数据 | IPv4 包管线/UDP NAT、DNS 缓存/fake-IP/策略接口、规则编译器/引擎测试；窄规则与 DNS 策略桥已组合到 CLI `tun`；`data/rule-data` 附带 GeoSite/GeoIP-lite/rulesets、SHA256 manifest 与库加载器 | `data/rule-data`、DoH/DoT 与更广 DNS 策略**未接** `tun`/UI；没有远端数据集下载、端口/进程/GeoIP 分流、53 端口接管、IPv6 或完整规则库界面 |
| `TcpStack`、`Routing`、`Client.Relay` 与 UDP 扩展 | VpnHood TCP terminator 适配有界队列/流量限制；RuleFlowRouter/DnsPolicyRoutingBridge/FakeIpDomainLookup 与 fail-closed 测试；RelayStreamClient 复用 TSMS/1；认证 `RelayDatagram*`/`RelayUdpFlow` 经 UdpNat 按流代理 UDP | 已接入 CLI TUN，但桌面 UI/Android 未接，没有公网、其他平台或性能验收；没有可靠 UDP/拥塞控制；本地 SOCKS5 仍无 UDP ASSOCIATE |
| `Tun` CLI、`TunnelHost`、Android VpnService 宿主 | Linux TUN/Windows Wintun 适配器；`tun --profile` 组合 IPv4 路由/DNS/恢复日志/terminator/策略桥；隔离 Linux netns 一次真实正常生命周期；Android VpnService 宿主同意/通知/生命周期/引擎接缝 | 无 Windows/macOS/Android 实跑、泄漏/崩溃/长期可靠性证明、UI TUN、完整 IPv6 或 G12/G13 通过。Android 无引擎工厂，按源码 Blocked/EngineUnavailable 永不 Running；Release 仅为演示 APK，无生产签名/下载。Windows 需外部 wintun.dll |
| 系统代理管理器与生命周期 | 可逆管理器、恢复账本、三条 OS 后端代码路径与设置 UI；捕获/生命周期协调、恢复失败处理；选择性 Windows WinINet 回环检查通过 | 无浏览器/HTTPS E2E 或 Linux/macOS 实机验证；不是 kill switch；见[代理模式](proxy-modes.md) |
| 签名更新库与 Release 工作流 | `Update` 签名 feed 验证与 HTTPS 暂存（78 个测试）；Release 工作流在 `ae7c4c0` 的 run `51813733907` 成功运行（全部作业通过），产出三平台构建与 Android 签名演示 APK 等 GitHub Actions 工件；另定义平台脚本与 Linux 更新 feed | 未接 CLI/桌面 UI/Android；无生产信任钉扎或校验后执行/解包/替换；不是 GitHub Release/公开下载，也不构成真实安装/systemd 验收；不是可用更新器 |
| Share 与 QR | 版本化 `tsubasa-sharp://v1/share?...`、密码生成、严格导入、脱敏导出、终端/PNG QR（上限 2331 字节）；接入 UI 与 CLI | 无 QR 扫描、加密链接/备份、订阅导入或云同步；URI/QR 含明文密码，导出校验和无密钥 |

## 明确的非目标与非承诺

- 没有真正低速 TCP/TLS 载体或自动兜底；UDP 不可用时预览可能失败。代理 UDP 是 best-effort 数据报扩展，不是可靠 UDP 产品或完整 SOCKS5 UDP。
- 不实现 AnyTLS、VLESS、REALITY、TUIC、Hysteria、KCP、WebSocket、HTTP/2、gRPC 或其他协议/载体，不嵌入 sing-box/Mihomo Go 核心，也不加载 Clash 配置/订阅。
- 不承诺不可检测、不可封锁、完整浏览器行为、流量时序匿名化、多路径或负载均衡；FakeTcp 与混淆不改变这些边界。
- Fake-TCP 未接入产品，移动目标不提供 fake-TCP；Android VpnService 宿主无注册引擎，不能当可用手机 VPN；iOS 是 v1.1 条件范围且未实现。
- 已实现的混淆、FEC、UDP 扩展、TUN 实跑与协议切片不替代完整 M6/M7，也不代表性能/安全门（G0–G14）通过。

## 接下来查哪些证据

测试与性能以[验证状态](verification.md)为准：切片通过数只证明对应单元/本地场景，不证明协议端到端、跨平台、真实网络、Android 或安全验收。Share 导入/复制、QR 渲染与脱敏导出是工具切片，不是加密传输、加密备份或通用订阅格式，见[配置](configuration.md#分享-uri导入导出与二维码)。

---

[简体中文](protocol-preview.md) · [English](../en/protocol-preview.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 切片证据](../dev/evidence/m6-m7-slices-zh.md) · [最新进度证据](../dev/evidence/plan-progress-2026-12-25-zh.md)