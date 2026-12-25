# TUN、DNS 与分流规则：当前仅库/未接入

> 最后更新：2026-12-25 · 状态：仅有库、抽象接缝与离线测试；**不是可用的产品功能**

**简体中文** · [English](../en/tun-dns-rules.md)

## 先看结论

当前 CLI 没有 TUN 开关或 TUN 模式，桌面设置页也没有 TUN/DNS/规则编辑或启用入口，应用不会创建 TUN 接口、修改系统路由或接管 53 端口。`Client.Net`、`Dns` 与 `Rules` 是已提交并有单元测试的**库切片**，尚未接入真实会话/平台宿主，也没有 G12、G13 或 G14 通过证据。下面区分“库中有什么”与 [PLAN](../PLAN.md) 中的目标行为，避免把架构文档当作用户手册里的现有功能。

## 库切片实际包含什么

| 组件 | 已实现并通过切片测试 | 明确没有做/没有验证 |
|---|---|---|
| `TsubasaSharp.Client.Net` | IPv4 头与校验和、UDP/TCP 编解码、TUN 数据包管线抽象、UDP NAT（容量 1024、空闲 60 秒、端口 40000–49999）；139 项测试 | 没有已接线的真实 TUN 或 VpnHood 用户态 TCP 终止栈；无完整 IPv6 产品策略；无系统路由、回环保护、特权 Helper、重装或性能实测 |
| `TsubasaSharp.Tun` | 已提交 Linux TUN 与 Windows Wintun 设备适配器库、选项/校验与背压辅助，带单元测试（`c2801e4`） | 未接入 CLI/UI 或真实会话；Windows 需外部提供 `wintun.dll`，仓库不捆绑驱动。无真实接口/路由/DNS、特权 Helper、恢复或性能验收，不是产品 TUN |
| `TsubasaSharp.Dns` | DNS 线格式、TTL 缓存、fake-IP 分配（`198.18.0.0/16`）、策略路由/解析器，以及 UDP/TCP/DoH/DoT 传输接口；132 项测试 | DoH/DoT 只有离线假传输测试，无真实 TLS 或网络验证；没有绑定物理接口，未接入 TUN 或系统 53 端口，无完整泄漏测试 |
| `TsubasaSharp.Rules` | 规则解析、编译、可重载引擎，Direct/Global/Rule 模式，手动/延迟/回退组，GeoIP/GeoSite/RuleSet 元数据；342 项测试 | 无远程数据集下载；未接入真实会话分流或 CLI/UI 选择；没有运行时可用的规则命中诊断 |
| `TsubasaSharp.FakeTcp`、`Carrier` | `fa9739a` 让生产连接使用可靠端点（库/测试）；`0b76dc1` 新增有状态 UDP/fake-TCP 协调器，阻塞时 fail-closed，并有确定性假实现测试 | 未接入 CLI/UI 或真实数据面；无真实性能、真实适配器集成、跨主机切换或 G2/G8 通过 |
| `TsubasaSharp.Qr` | `068704c` 可把 UTF-8 文本（如分享 URI）渲染为终端/PNG，载荷上限 2331 字节 | 已提交 CLI/UI 未调用，不是扫描器或加密；见[配置](configuration.md) |

这些测试与对方证据的边界详见 [M6/M7 切片证据](../dev/evidence/m6-m7-slices-zh.md) 及 [Client.Net 规范](../dev/specs/m7-client-net-zh.md)、[DNS 规范](../dev/specs/m7-dns-zh.md)、[规则规范](../dev/specs/m7-rules-zh.md)。所有开发规范均为中文。

## PLAN 中设计的目标行为（尚未实现）

以下内容来自 [PLAN](../PLAN.md) 的系统架构章节，是未来实现与验收的目标，**今天无法启用**：

- **TUN 全局接管**：创建平台 TUN，按 IPv4/IPv6 包管线处理连接跟踪、DNS 判定、TCP 用户态终止与 streams、UDP NAT 或直连保护 socket。需要载体、控制通道、bootstrap DNS 等自保护路径，以及平台路由/DNS 恢复与回环保护；当前一概未接入。
- **fake-IP 与 DNS 分流**：TUN 默认对代理域名使用 fake-IP，直连域名用真实解析；国内/直连 DNS 与经隧道加密 DNS 分开，代理 DNS 失败不得回退直连；明文 53 查询由 TUN 内解析器接管。当前只有 fake-IP 分配器和 DNS 库接口，没有 TUN、53 绑定或网络泄漏验收。
- **不保证所有 DNS 都不泄漏**：即使按目标实现，TUN 也只会接管 53 明文查询，不解密/不中间人 DoH/DoT 等加密查询，只能按连接规则路由；当前更没有任何系统级 DNS 保护。
- **规则分流**：Rule 按有序规则匹配域名/IP 等，Global/Direct 为运行模式；默认 China 策略是非国内流量走代理、未知不默认直连，并在代理不可用时阻断而不是悄悄直连。当前没有 CLI/UI 模式切换，也没有产品级规则数据或默认分流。
- **IPv6 默认关闭**：目标是不分配 v6 地址/路由/DNS，丢并记录 v6 包。当前 Client.Net 切片是 IPv4 管线，没有完整 IPv6 产品策略。
- **G12/G13/G14**：要求包含真实路由/DNS/代理残留、回环保护、权限拒绝、崩溃恢复、TUN 性能/CPU/RSS 及 UI/移动生命周期的验收；这些均未通过。

## 不要和 China profile 候选预设混淆

`china-lossy-v1` 只是当前预览档案表单的候选预设（FEC 生成 16、修复 8，不启用 HARQ/重排/混淆），来自 v19 公网 CN–NL 单链路 goodput 结果，不是全局最优，也不包含 TUN、DNS 或规则策略。China profile 的“TUN 默认、Rule 模式、国内直连与加密 DNS”等来自 PLAN 第 7 章的目标设计，当前没有实现。见[配置与本地数据](configuration.md)和 [v19 报告](../dev/benchmarks/public-links-v19-zh.md)。

## 现在能做什么与不能做什么

可以把上述库用于开发、单元测试或研究其规范，也可以按[代理模式与限制](proxy-modes.md)只对显式配置的应用使用本地 SOCKS5/HTTP 混合代理预览。不要尝试通过不存在的 `--tun`/UI 开关启用它们，也不要手工修改系统路由或 DNS 来模拟产品，本仓库没有经过验证的恢复流程。需要全局接管或 DNS 防泄漏的系统目前不应部署此预览来替代成熟代理产品。

---

[简体中文](index.md) · [English](../en/index.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 切片证据](../dev/evidence/m6-m7-slices-zh.md)
