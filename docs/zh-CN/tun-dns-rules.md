# TUN、DNS 与分流规则：当前仅库/未接入

> 最后更新：2026-12-25 · 状态：仅库、适配器、接缝与离线测试；**不是可用的产品能力**

**简体中文** · [English](../en/tun-dns-rules.md)

## 结论

已提交 CLI 没有 `tun` 命令或 TUN 模式，桌面设置没有 TUN/DNS/规则编辑器或启用开关。桌面 app 不创建 TUN 接口、不改 OS 路由、不接管 53 端口。`Client.Net`、`Dns`、`Rules`、`Routing` 与 `TcpStack` 是已提交的**带单元测试库切片**，未接入真实会话或平台宿主；没有 G12、G13、G14 通过的证据。Android VpnService 宿主已提交（`5fa8d0a`），有同意/通知/TUN 生命周期与引擎接缝，但未注册引擎工厂；它报告 `Blocked`/`EngineUnavailable`，永不 `Running`。这不是可工作的手机 VPN。

表格把库内容与 [PLAN](../PLAN.md) 目标行为分开，避免把架构当能力声明。

## 库切片实际包含什么

| 组件 | 已实现且有切片测试 | 明确未完成/未验证 |
|---|---|---|
| `TsubasaSharp.Client.Net` | IPv4 头/校验和、UDP/TCP 编解码、抽象 TUN 包管线、UDP NAT（容量 1024、空闲 60 秒、端口 40000–49999）、TCP terminator 边界；139 个测试 | 没有接入真实 TUN 或产品 VpnHood terminator；没有完整 IPv6 产品策略；没有 OS 路由、回环保护、特权 helper、重装或性能测量 |
| `TsubasaSharp.Tun` | `c2801e4` 提交 Linux TUN 与 Windows Wintun 设备适配器库、选项/校验、背压辅助及单元测试 | 未接入 CLI/UI 或会话；Windows 需要外部提供 `wintun.dll`，仓库不捆绑驱动。没有真实接口/路由/DNS、特权 helper、恢复或性能验收；不是产品 TUN |
| `TsubasaSharp.TcpStack` | `9b6dff8` 适配 VpnHood.Net.TcpStack 9.1.908：`VpnHoodTcpTerminator` 实现 `Client.Net` TCP terminator 边界、接受 handler 流，并加有界队列/流量限制与测试 | 没有默认路由或 dialer，未接入产品/CLI/会话；没有产品 TCP 终结验收 |
| `TsubasaSharp.Dns` | DNS wire 格式、TTL 缓存、fake-IP 分配器（`198.18.0.0/16`）、策略解析器、UDP/TCP/DoH/DoT 传输接口；132 个测试 | DoH/DoT 只有离线假传输，无真实 TLS/网络验证；无物理接口绑定；未接 TUN 或系统 53 端口；无完整泄漏测试 |
| `TsubasaSharp.Rules` | 规则解析/编译/可重载引擎、Direct/Global/Rule 模式、手动/延迟/fallback 组、GeoIP/GeoSite/RuleSet 元数据；342 个测试 | 无远程数据集下载；未接真实会话路由或 CLI/UI 选择；无可用运行期规则命中诊断 |
| `TsubasaSharp.Routing` | `294c6c0` 增加桥接 Rules/Dns/Client.Net 的产品适配器 `RuleFlowRouter`、`DnsPolicyRoutingBridge`、`ResolverDnsInterceptor` 与 `FakeIpDomainLookup`；代理失败时 fail-closed；56 个离线测试 | 没有 TUN、DNS server、代理、dialer 或运行时会话接线；没有默认策略、系统路由/DNS 修改或 G12/G13 验收 |
| `TsubasaSharp.FakeTcp`、`Carrier` | `fa9739a` 让生产连接经可靠端点（库/测试）；`0b76dc1` 增加有状态 UDP/fake-TCP 协调器，带 fail-closed 阻断态与确定性假测试 | 未接入 CLI/UI 或真实数据面；无真实性能、真实适配器集成、跨主机切换或 G2/G8 通过 |

早先切片的边界见 [M6/M7 切片证据](../dev/evidence/m6-m7-slices-zh.md)与 [Client.Net 规格](../dev/specs/m7-client-net-zh.md)、[DNS 规格](../dev/specs/m7-dns-zh.md)、[规则规格](../dev/specs/m7-rules-zh.md)。后续库 README 位于 `src/TsubasaSharp.Routing`、`src/TsubasaSharp.TcpStack` 与 `src/TsubasaSharp.Client.Relay`。

## PLAN 中设计的目标行为（尚未实现）

以下来自 [PLAN](../PLAN.md) 的系统架构，是未来实现/验收目标，**今天不能启用**：

- **全局 TUN 捕获：** 创建平台 TUN，并通过包管线处理连接跟踪、DNS 决策、用户态 TCP 终结/streams、UDP NAT 或受保护的 direct socket。Carrier、控制通道、bootstrap DNS 与 direct 路径需要自保护，还须有平台路由/DNS 恢复与回环保护。当前都没有接线。
- **fake-IP 与分流 DNS：** TUN 目标上，被代理域名默认 fake-IP，直连域名走真实解析；国内/直连 DNS 与经隧道的加密 DNS 分离，代理 DNS 失败时不回退直连 DNS；明文 53 查询进入内部解析器。今天只有 fake-IP 分配器与 DNS 库接口：没有 TUN、53 端口绑定或网络泄漏验收。
- **不保证所有 DNS 都不泄漏：** 即使目标完成，TUN 也覆盖明文 53，不会解密或 MITM DoH/DoT；加密查询只能按连接规则路由。今天根本没有系统级 DNS 保护。
- **规则路由：** Rule 按有序域名/IP 等规则匹配，Global/Direct 为运行模式。目标默认 China 策略让非国内流量走代理，不默认未知流量直连，并在代理不可用时阻断而不是静默直连。今天没有 CLI/UI 模式切换、产品规则数据或默认路由。
- **IPv6 默认关闭：** 目标不分配 v6 地址/路由/DNS，丢弃/记录 v6 包。当前 Client.Net 切片是 IPv4 管线，没有完整 IPv6 产品策略。
- **G12/G13/G14：** 需要真实路由/DNS/代理残留、回环保护、权限拒绝、崩溃恢复、TUN 性能/CPU/RSS 与 UI/移动生命周期验收。均未通过。

## 不要与 China 档案候选预设混淆

`china-lossy-v1` 只是预览档案表单的候选预设（FEC generation 16、repairs 8、HARQ/reorder/混淆关闭），来自 v19 公网 CN–NL goodput 结果，不是全局最优；它不含 TUN、DNS 或规则策略。PLAN 第 7 章 China profile 的“TUN 默认、Rule 模式、国内直连与加密 DNS”设计没有实现。见[配置与本地数据](configuration.md)与 [v19 报告](../dev/benchmarks/public-links-v19-zh.md)。

## 现在能做什么、不能做什么

可以把库用于开发、单元测试或学习规格；本地混合 SOCKS5/HTTP 预览只用于按[代理模式与限制](proxy-modes.md)显式配置的应用。share 导入/二维码属于配置工具，不是流量路由。不要试图用不存在的 `--tun`/UI 开关启用路由，也不要在系统上手动改路由或 DNS 模仿产品：本仓库没有针对该做法的已验证恢复步骤。需要全局捕获或 DNS 泄漏防护的系统不应以本预览替代成熟代理产品。

---

[简体中文](tun-dns-rules.md) · [English](../en/tun-dns-rules.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 切片证据](../dev/evidence/m6-m7-slices-zh.md)
