# 协议概览：已实现切片与边界

> 最后更新：2026-12-25 · 状态：协议切片，不是完整上游兼容，也不是产品协议栈

**简体中文** · [English](../en/protocol-preview.md)

## 高层概览

Tsubasa-Sharp 是 C# 15 / .NET 11 的独立重写，目标是上游 tsubasa 的线协议与网络功能。当前普通 CLI 路径是 v2 **UDP** 会话（`client`/`server` 通告能力位 `0`）。本地代理实验使用能力位 `0x8`，经自有临时 TSMS/1 复用到 `relay` 承载 TCP 流；本地监听器还提供受限的 SOCKS5 + HTTP 混合代理。上游 streams、fake-TCP 产品载体、自动载体选择、Look/QUIC 等目前是库、harness 或目标设计，并非都已接入产品。FakeTcp 可靠通道、Carrier 协调器与 Android VpnService 宿主已提交但没有产品数据面接线或验收；会话生命周期/系统代理协调已提交并有本地单元测试。TUN 设备适配器（`c2801e4`）、VpnHood TCP terminator 适配器（`9b6dff8`）、Rules/Dns/Client.Net 路由桥（`294c6c0`）与认证流客户端库（`1bd98fd`）已提交并有测试，但未接入产品会话。CLI 的 `setup server`、`serve` 与 `share` 已提交并在 [CLI 参考](cli.md)中记录；没有 `tun` 命令。

协议不是 Clash/Mihomo/sing-box 配置兼容层，也没有完整通用 HTTP 转发器；`socks5` 命令的本地监听只提供受限 HTTP 桥，支持 `CONNECT` 与单请求 absolute-form 明文 HTTP（`caf2e57`，CLI `2956168`）。长期目标见 [PLAN](../PLAN.md)；当前切片边界依据 [M6/M7 切片证据](../dev/evidence/m6-m7-slices-zh.md)与 M0–M5 证据/规范；证据快照之后的提交另查[验证状态](verification.md)。

## CLI 路径已接线的部分

| 部分 | 当前实现 | 边界 |
|---|---|---|
| v2 基础会话 | 口令派生 Argon2id PSK、X25519 握手、TLV 能力协商、DATA/FRAG/KEEPALIVE/none 帧、重组、防重放窗口、握手重试 | 基础 v2 切片；没有完整上游 streams 数据面、PQ、carry/hops 或 look |
| 外层 FEC、HARQ、重排 | `client`/`server` 可配 FEC/HARQ 与内层 DATA/FRAG 序号重排；默认自适应探测在回复不足 80% 时启用 FEC+HARQ；能力位仍是 `0` | 固定配置不是全局最优或已验证的性能收益；`socks5` 本地代理流模式不应用档案的 FEC/HARQ/reorder |
| 混淆 | `--obfs`：PSK 外层 AES-256-CTR，17 字节头与 `none`/`random`（5 字节）或 `tls` 风格前缀；包装所有命令的 UDP 线报文 | 不是 TLS/QUIC 握手或完整伪装；不隐藏流量分析元数据 |
| 本地流代理 | 一个无鉴权本地端口提供 RFC 1928 SOCKS5 CONNECT 与受限 HTTP 代理：`CONNECT` 加一个 absolute-form 明文 HTTP/1.x 请求，共用自有临时 TSMS/1（STREAM `0x0f`、能力位 `0x8`）与作为 TCP 出口的 `relay` | **不与上游 streams 线兼容**；无 BIND、UDP ASSOCIATE、客户端鉴权、HTTP keep-alive/升级、pacing/拥塞控制或产品防泄漏；HTTP 桥没有真实浏览器/OS 代理端到端验收 |
| 转发与出口 | `client`/`server` 把 UDP 转发到单一 `--upstream`；`relay` 解析域名并为已接受流建立目标 TCP 连接 | 预览出口；`setup server` 生成严格服务端配置 v1，`serve` 运行前台 UDP relay 并写状态。CLI 不安装服务、不改防火墙、不探测 look-site，没有 upgrade/rollback 或 TUN；Linux 打包脚本是独立且未做 OS 验证的切片 |
| setup/share/QR 工具 | `setup server` 写仅所有者可读的配置及机密 URI/QR（文本、`--uri-file`、`--qr-png`）；`serve` 派生 Argon2id PSK，按需应用 OBFS，并心跳更新 `tsubasa-sharp.service-state` v1；`share inspect/export` 脱敏，`share qr` 把完整 URI 渲染为终端/PNG。UI 可导入 URI 文本/文件，并在密码在内存中时复制 URI | `--json` 省略机密。没有 QR 扫描器、加密链接/备份、CLI 自动配置导入或订阅/Clash 格式。URI/QR/配置含明文密码，需要人工安全管理。状态 `health` 是 `unknown`，不是实时端口/look-site 证明 |

v2 基线见 [v2 wire 规范](../dev/specs/v2-wire-zh.md)与 [M1 协议核心证据](../dev/evidence/m1-protocol-core.md)；代理 harness 见 [M3 本地代理证据](../dev/evidence/m3-proxy-slice.md)；混淆见 [M4 obfs 规范](../dev/specs/m4-obfs-slice-zh.md)。

## 库、harness 与接线现状

| 库/实验 | 已有内容或证据 | 尚缺什么 |
|---|---|---|
| 上游 streams 兼容（`UpstreamStreams`） | 上游 streams 线编解码与最小连接状态机（22 个测试）；harness 回显 4096/131072/1048576 B | 未接入 CLI/SOCKS5；需要仅 harness 的 `FieldReport`；没有 FEC/REPAIR 生成、pacing/CC、自适应窗口、丢包或 AOT 产品验证；不替代 TSMS/1 |
| FakeTcp 与可靠端点 | Linux x64 raw-socket 自回显/分帧互操作、可移植 IPv4/TCP 编解码、可靠端点测试；`fa9739a` 让生产连接经 `ReliableTcpEndpoint`（库/测试） | 未接入产品 CLI/UI；没有生产载体、拥塞控制、跨主机、真实 TUN 或性能完成；状态机 DPI 可识别 |
| Carrier 自动选择 | 确定性兼容选择器；`0b76dc1` 增加有状态 UDP/fake-TCP 协调器、fail-closed 阻断态与确定性假测试 | 未接入 CLI/UI 或真实网络适配器；没有实测产品 carrier 切换、跨主机验证或 G8 通过 |
| Look、Padding 与 Config | Look 首包形状/采样研究与 mock（不是完整 QUIC/TLS）；padding 长度模型测试；setup v1 配置校验/生成 | Look 与 padding 未接运行期；没有完整 Finished/证书/ACK、捕获计划或 wire padding KAT。配置校验/生成切片已接入 CLI `setup server`（只写文件，不是安装器） |
| `Client.Net`、`Dns`、`Rules` | IPv4 包管线/UDP NAT、DNS 缓存/fake-IP/策略接口、规则编译器/引擎测试 | 未接真实 TUN、OS 路由、53 端口或会话路由；见 [TUN/DNS/规则](tun-dns-rules.md) |
| `TcpStack`、`Routing`、`Client.Relay` | `9b6dff8` VpnHoodTcpTerminator 适配 `Client.Net` terminator 边界（有界队列/流量限制、测试）；`294c6c0` RuleFlowRouter/DnsPolicyRoutingBridge/ResolverDnsInterceptor/FakeIpDomainLookup，代理失败 fail-closed，56 个离线测试；`1bd98fd` RelayStreamClient.ConnectAsync/OpenTcpAsync 在经鉴权的 UDP relay 上复用 TSMS/1 | 仅库：没有默认 TUN 路由/dialer、DNS server 或 53 端口接管、产品会话/CLI/UI 接线、真实网络验收或 G12/G13 通过 |
| `Tun`、Android VpnService 宿主 | `c2801e4` Linux TUN/Windows Wintun 设备适配器库及测试；`5fa8d0a` VpnService 宿主含同意/通知/TUN 生命周期与引擎接缝；`b0dcf22` 按 OS 版本保护较新的前台通知 API | 没有接线数据面引擎或路由；按源码 Android 宿主在无引擎时报告 Blocked/EngineUnavailable，永不 Running；没有真机/APK 验收。Windows 需要外部提供的 wintun.dll |
| 系统代理管理器与生命周期 | 可逆管理器、恢复账本、三条 OS 后端代码路径与设置 UI；`48d7033` 角色报告、`6c93eb5` 捕获/生命周期协调，均有本地测试 | 真实 OS 启用/恢复未验证，仅假后端/ViewModel 测试；Running 要求捕获激活、覆盖 HTTP/HTTPS 且有近期 stats 健康；见[代理模式](proxy-modes.md) |
| Share 与 QR（`6aa92d5`、`068704c`、`07c7488`、`c8668f7`、`fac46c2`） | 版本化 `tsubasa-sharp://v1/share?...` URI、密码生成、严格导入、脱敏导出；终端/PNG QR（载荷上限 2331 字节）。已接入 UI share 导入/复制与 CLI `setup server`、`share inspect`、`share export` 与 `share qr` | 没有 QR 扫描、加密链接/备份、订阅导入或云同步；UI 不渲染 QR、不保存 share 文件。URI/QR 含明文密码；导出校验和是无密钥的。见[配置中的 Share](configuration.md#分享-uri导入导出与二维码) |

## 明确的非目标与非承诺

- 没有真正低速 TCP/TLS 载体，也没有自动“先慢后快”兜底；UDP 不可用时预览可能失败。
- 不实现 AnyTLS、VLESS、REALITY、TUIC、Hysteria、KCP、WebSocket、HTTP/2、gRPC 或其他协议/载体，不嵌入 sing-box/Mihomo Go 核心，也不加载 Clash 配置/订阅。
- 不承诺不可检测、不可封锁、完整浏览器行为、流量时序匿名化、多路径或负载均衡。
- Fake-TCP 未接入产品，移动目标明确不提供 fake-TCP。已提交 Android VpnService 宿主没有注册数据面引擎，按源码报告 Blocked/EngineUnavailable 且永不 Running，不能当作可用手机 VPN；iOS 是 v1.1 条件范围。
- 已实现的混淆、FEC 与协议切片不替代完整 M6/M7，也不代表性能/安全门（G0–G14）已通过。

## 接下来查哪些证据

测试与性能以[验证状态](verification.md)为准：切片通过数只证明对应单元/本地场景，不证明协议端到端、跨平台、真实网络、Android 或安全验收。Share 导入/复制、QR 渲染与脱敏导出是工具切片，不是加密传输、加密备份或通用订阅格式，见[配置](configuration.md#分享-uri导入导出与二维码)。

---

[简体中文](protocol-preview.md) · [English](../en/protocol-preview.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 切片证据](../dev/evidence/m6-m7-slices-zh.md)
