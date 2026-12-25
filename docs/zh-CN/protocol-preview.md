# 协议概览：已实现切片与边界

> 最后更新：2026-12-25 · 状态：协议切片，不是完整上游兼容或产品级协议栈

**简体中文** · [English](../en/protocol-preview.md)

## 高层概览

Tsubasa-Sharp 用 C# 15 / .NET 11 重写上游 tsubasa 的线协议目标与网络功能。当前 CLI 的普通路径是 v2 **UDP** 会话（`client`/`server` 协商能力位 `0`）。本地代理实验换成能力位 `0x8`，把 TCP 流放进自有临时 TSMS/1 复用到 `relay`；本地监听本身还提供有限的 SOCKS5 + HTTP 混合代理。上游 streams、fake-TCP 生产载体、自动载体选择、Look/QUIC 等目前是库、harness 或目标设计，未全部接入产品；FakeTcp 可靠通道与 Carrier 协调器库、Android VpnService 宿主虽已提交，但没有产品数据面接线或验收；会话生命周期/系统代理协调已提交并有本地单元测试。TUN 设备适配器库（`c2801e4`）已提交并有单元测试，但未接入产品。工作树中未提交的 CLI 改动只是在研预览，不是已交付命令。

协议不是 Clash/Mihomo/sing-box 配置兼容层，也没有完整通用 HTTP 转发器；`socks5` 命令的本地监听仅提供 HTTP `CONNECT` 与单请求 absolute-form 明文 HTTP 的有限桥接（`caf2e57`、CLI `2956168`）。权威的长期目标是 [PLAN](../PLAN.md)；当前切片边界以 [M6/M7 切片证据](../dev/evidence/m6-m7-slices-zh.md) 和各 M0–M5 证据/规范为准；证据快照之后的新提交须单独看[验证状态](verification.md)。

## CLI 路径中已接入的内容

| 部分 | 当前实现 | 边界 |
|---|---|---|
| v2 基础会话 | 口令经 Argon2id 派生 PSK，X25519 握手，TLV 能力协商，DATA/FRAG/KEEPALIVE/none 帧、重组、重放窗口与握手重试 | 基础 v2 切片；没有完整上游 streams 数据面、PQ、carry/hops 或 look |
| outer FEC、HARQ、重排 | `client`/`server` 可显式配置 FEC/HARQ/DATA/FRAG 内部序号重排；默认自适应探测在响应不足 80% 时启用 FEC + HARQ；能力位仍为 `0` | 固定配置不是全局最优或已证明的性能提升；`socks5` 的本地代理流模式不应用档案中的这些字段 |
| 混淆 | `--obfs`：PSK 外层 AES-256-CTR，17 字节外层头；前缀 `none`/`random`（5 字节）或 `tls` 样式；用于所有命令的 UDP 线上数据报 | 不是 TLS/QUIC 握手或完整伪装；不隐藏流量分析元数据 |
| 本地流代理 | 同一无认证本地端口提供 RFC 1928 SOCKS5 CONNECT 与有限 HTTP 代理：`CONNECT` 以及单请求 absolute-form 明文 HTTP/1.x，共用自有临时 TSMS/1（STREAM `0x0f`，能力位 `0x8`）与 `relay` 的 TCP 出口 | **不是上游 streams 线兼容**；没有 BIND、UDP ASSOCIATE、客户端认证、HTTP keep-alive/升级、pacing/拥塞控制或产品级防泄漏；HTTP 桥无真实浏览器/系统代理端到端验收 |
| 转发与出口 | `client`/`server` 转发 UDP 到单一 `--upstream`；`relay` 为接受流解析域名并发起目标 TCP 连接 | 服务端角色仅为测试出口；没有系统服务、Helper、配置生成或运维命令 |

更细的 v2 基线见 [v2 线格式规范](../dev/specs/v2-wire-zh.md) 与 [M1 协议核心证据](../dev/evidence/m1-protocol-core.md)；代理 harness 见 [M3 本地代理证据](../dev/evidence/m3-proxy-slice.md)；混淆切片见 [M4 obfs 规范](../dev/specs/m4-obfs-slice-zh.md)。

## 只有库/harness、尚未接入产品的内容

| 库/实验 | 已有内容或证据 | 还没有 |
|---|---|---|
| 上游 streams 兼容库 (`UpstreamStreams`) | 上游 streams 线编解码与最小连接状态机（22 项测试）；配合 harness 曾回显 4096/131072/1048576 B | 未接 CLI/SOCKS5；需要 harness 专用 `FieldReport`；无 FEC/REPAIR 生成、pacing/CC、自适应窗口、丢包或 AOT 产品验证；不能替代 TSMS/1 |
| FakeTcp 与可靠端点 | Linux x64 raw-socket 自回显/分帧互操作、可移植 IPv4/TCP 编解码、可靠端点测试；`fa9739a` 让生产连接经 `ReliableTcpEndpoint`（库/测试） | 未接产品 CLI/UI；没有完成生产载体、拥塞控制、跨主机、真实 TUN 或性能；可被状态机 DPI 识别 |
| Carrier 自动选择 | 确定性兼容选择器；`0b76dc1` 新增有状态 UDP/fake-TCP 协调器，阻塞时 fail-closed，并有确定性假实现测试 | 未接 CLI/UI 或真实网络适配器；没有实测的产品级载体切换、跨主机验证或 G8 通过 |
| Look、Config、Padding | Look 首包形状/采样研究和 mock（非完整 QUIC/TLS）；setup v1 配置校验/生成与 padding 长度模型测试 | 未接运行时或产品；没有完整 Finished/证书/ACK、抓包调度、真实 setup 默认配置或 wire padding KAT |
| `Client.Net`、`Dns`、`Rules` | IPv4 包管线/UDP NAT、DNS 缓存/fake-IP/策略接口、规则编译器与引擎测试 | 未接真实 TUN、系统路由、53 端口或会话分流；详见 [TUN/DNS/规则页](tun-dns-rules.md) |
| `Tun`、Android VpnService 宿主 | `c2801e4` Linux TUN/Windows Wintun 设备适配器库与测试；`5fa8d0a` 带同意/通知/TUN 生命周期和引擎接缝的 VpnService 宿主 | 没有已接线数据面引擎或路由；按源码设计无引擎时报告 Blocked/EngineUnavailable 且永不 Running；无真机/APK 验收。Windows 需外部提供 wintun.dll |
| 系统代理管理器与生命周期 | 可逆管理器、恢复账本、三种 OS 后端代码与设置页接线；`48d7033` 角色报告、`6c93eb5` 捕获/生命周期协调，均有本地测试 | 真实 OS 启用/恢复未实测，只有假后端/ViewModel 测试；Running 要求捕获激活、覆盖 HTTP/HTTPS 且收到近期 stats 健康证据；见[代理模式](proxy-modes.md) |
| Share 与 QR 库 (`6aa92d5`、`068704c`) | 版本化 `tsubasa-sharp://v1/share?...` URI、密码生成、严格导入、脱敏导出；终端/PNG 二维码渲染（载荷上限 2331 字节）；URI 含明文密码，导出只有无密钥校验和 | 仅库；未接已提交 UI/CLI、扫码或自动档案写入；未提交的 `share` CLI 预览不是已交付；详见[配置页的 Share 说明](configuration.md#分享-uri-与去密导出仅库尚无-uicli) |

## 明确不做或不承诺的事

- 没有真正的 TCP/TLS 低速载体，没有自动“先慢后快”的慢速兜底；UDP 不可用时可能失败。
- 不实现 AnyTLS、VLESS、REALITY、TUIC、Hysteria、KCP、WebSocket、HTTP/2、gRPC 等其它协议/载体，也不内嵌 sing-box/Mihomo Go 内核或兼容 Clash 配置/订阅。
- 不承诺不可检测、不会封锁、完整浏览器行为、流量时序匿名化或多路径/负载均衡。
- fake-TCP 尚未接入产品，移动端目标也明确不提供 fake-TCP；已提交的 Android VpnService 宿主没有已注册数据面引擎，按源码设计报告 Blocked/EngineUnavailable 且永不 Running，不能当作可用的手机 VPN；iOS 属于 v1.1 条件交付。
- 已实现的混淆、FEC 与协议切片不能代替完整 M6/M7，也不代表性能或安全闸门（G0–G14）通过。

## 接下来要看的证据

看测试与性能时，请以[验证状态](verification.md)为准：切片通过数只证明对应的单元/本地场景，不证明协议端到端、跨平台、真实网络、Android 或安全验收。已提交 UI/CLI 没有分享 URI 导入、二维码或扫码流程；`TsubasaSharp.Share` 与 `TsubasaSharp.Qr` 库提供分享 URI/脱敏导出与渲染，但不是加密传输、加密备份或通用订阅格式，见[配置页](configuration.md#分享-uri-与去密导出仅库尚无-uicli)。

---

[简体中文](index.md) · [English](../en/index.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 切片证据](../dev/evidence/m6-m7-slices-zh.md)
