# 已知限制与路线说明

> 最后更新：2026-12-25 · 基线 `ae7c4c0` · 状态：预览范围与 PLAN 方向；不是发布日期承诺

**简体中文** · [English](../en/limitations-roadmap.md)

## 先理解当前阶段

仓库已建立协议、代理、混淆、配置、UI、TUN 管线、DNS、规则、系统代理与打包/更新等多个**可独立测试的切片**，并已出现两条更接近真实环境的验证线：隔离 Linux 网络命名空间中的一次特权 TUN 启动/转发/清理，以及经 relay 的代理 UDP 回显。这仍不是可发布的隧道产品：不能据此宣称完整 VPN、抗审查、匿名性或生产远程办公可用。

目标的权威来源是 [PLAN](../PLAN.md)，实际测试证据见[验证状态](verification.md)与[最新进度证据](../dev/evidence/plan-progress-2026-12-25-zh.md)。本页区分“当前限制”与“计划方向”，不把方向写成已经交付。

## 当前已知限制

### 交付、安装与支持

- 没有公开发布的正式安装器、已签名公开下载或自动更新。验证试验路径仍是[从源码构建](installation.md)。仓库的 Release 工作流（三平台 CLI/桌面、Android 自签演示 APK、Windows/macOS 打包脚本、Linux manifest/更新 feed）已在 `ae7c4c0` 成功运行（run `51813733907`），产出 `tsubasa-sharp-release-0.1.0-preview.1` GitHub Actions 工件（388227234 字节），但不是 GitHub Release、公开发布或下载渠道；Windows/macOS 脚本未实跑，Android 本次用临时自签演示密钥；Linux **服务器打包切片**（`packaging/linux`）与签名 rollout 命令仍只有静态/辅助测试，未在真实 Linux/systemd 上验证，校验和不是签名；没有客户端安装器。
- 已提交 CLI 有 `client`、`server`、`relay`、`socks5`、`tun --profile`、`version`/`--version`、`doctor`、`status`、`setup server`、`serve`、`share inspect|export|qr`、`upgrade`、`rollback`、`rollout status|recover|bootstrap`（见 [CLI 命令参考](cli.md)）。没有顶层安装命令、`bench`、look-site 探测或已接线的自动更新入口。`setup server` 只写仅所有者可读的严格配置和分享 URI/QR 或文件；它不安装或启动服务、不改防火墙、不探测远端可达性。`serve` 只按 relay 基线调优在前台运行 UDP 转发；`status` 只读该状态文件，`health` 仍为 `unknown`，且不探测服务管理器或监听端口。`doctor` 只做离线预检，`version` 不检查更新。`upgrade`/`rollback`/`rollout` 只操作 Linux 打包服务端 rollout 布局或注入的测试布局。
- `TsubasaSharp.Update` 库已能验证签名 feed 并在 HTTPS 上暂存；Release 工作流在 `ae7c4c0` 的 run `51813733907` 已产出签名 update feed 的 Actions 工件，但 Update 与 feed **没有**接到 CLI、桌面 UI 或 Android，不执行下载对象的校验后执行、解包或替换，也不是可用更新器。
- 没有桌面平台服务、特权 helper 安装、三桌面壳交付验收、Android 真机验收或 iOS 实现；桌面验证仍限于 Windows 部分冒烟、选择性 WinINet 回环检查以及此次隔离 Linux netns 的 CLI TUN 路径。没有承诺正式支持渠道、响应时限或生产可用性保证。

### 隧道、载体与协议

- 普通 UDP 路径不是完整的上游 streams 数据面；`relay`/`socks5` 使用自有临时 TSMS/1，不能假设兼容上游出口。relay 与本地 `socks5` 已支持按流代理 UDP（握手能力 `0x108`：streams `0x8` + UDP 扩展 `0x100`；命令帮助中的旧 `0x8` 字符串可能滞后），采用 best-effort、容量受限队列、单 relay、无自动重连，每条流绑定经 relay 校验的固定目标；有了一次认证代理 UDP 回显 live 证据。本地 SOCKS5 监听本身仍只提供 TCP CONNECT，不支持 UDP ASSOCIATE；没有可靠重传、拥塞保证或完整 UDP 产品面。
- 没有真正 TCP/TLS 慢速载体或自动慢速兜底；UDP 不可用或仅允许 TCP/443 的网络可能完全不可用。Happy Eyeballs 采用 IPv4 优先、250ms 启动延迟的切片，不等于完整运营商级连接管理。
- 没有已交付的 FakeTcp 生产载体、自动载体选择、多路径、负载均衡或完整 Look/QUIC 首包行为。`fa9739a`、`0b76dc1`、`1bd98fd` 的 FakeTcp/Carrier/`Client.Relay` 库切片未接入 CLI/UI 或真实数据面，无 G2/G8 验收；即使未来接入，也不应宣传为不可检测。
- 没有抗量子（PQ）能力，不兼容 Clash/Mihomo/sing-box 内核、YAML/订阅或其他代理协议。混淆只是 PSK UDP 外层封装，不是 TLS/QUIC，也不隐藏流量时序/元数据；不承诺抗 DPI、抗封锁或不可检测。

### 配置、UI 与本地流代理

- 只支持严格的 Tsubasa 档案 v1 与独立服务器配置；没有 Clash/Mihomo/sing-box 或订阅导入，也没有加密档案备份。Tsubasa 分享 URI 携带连接设置与明文密码：UI 分享对话框可导入粘贴的 URI 或 UTF-8 文件，仅在密码位于进程内存时复制活动 URI；CLI `share inspect/export` 校验并输出去密描述，`share qr` 渲染完整 URI 到终端/PNG。没有 QR 扫描器、UI 二维码渲染、UI 文件导出、订阅转换器或云同步。去密导出不可用于恢复，无密钥校验和不是签名（见[配置中的 Share](configuration.md#分享-uri导入导出与二维码)）。
- `socks5` 在本地引擎监听提供**无认证的 SOCKS5 与 HTTP 混合代理**：SOCKS5 支持 CONNECT，HTTP 支持 CONNECT 与单请求 absolute-form 明文 HTTP；本地监听没有 BIND、UDP ASSOCIATE、keep-alive 或协议升级。忽略档案 FEC/HARQ/reorder，性能未验收；HTTP 桥还没有真实浏览器或 OS 系统代理的端到端验收。
- UI 的中英切换、主题、导航与密码输入是切片功能；部分冒烟不代表完整交互或可访问性通过。密码只在进程内存，重启需重输，连接中改密码需先停止。没有 UI TUN 开关、规则编辑器、更新入口或 Android 引擎。
- 连接详情不可用（控制事件只报总量）；延迟卡是直接 TCP 握手，不是隧道 RTT。日志视图有界，不是持久化审计系统。

### TUN、DNS、规则与系统代理

- 前台提权 CLI `tun --profile` 已组合设备适配器、TunnelHost OS 路由/DNS 所有权与恢复日志、TCP terminator、Routing 与 DNS 策略桥。一次隔离 Linux netns 真实运行验证了正常启停、IPv4 路由与 DNS 写入、fake-IP、按域名 PROXY/REJECT、按流 relay UDP 与正常退出恢复；**这不是完整验收**：没有泄漏抓包、崩溃恢复、长时浸泡、性能、Windows Wintun、macOS 或 Android 真机运行，也没有 UI TUN 控制。G12/G13 等门禁仍未通过。
- `tun` 当前是 IPv4、窄规则（最大 1 MiB，`GROUP` + `DOMAIN`/`DOMAIN-SUFFIX` 的 `PROXY`/`REJECT` + 末尾 `MATCH,PROXY`/`MATCH,REJECT`/`MATCH,DIRECT`；非 MATCH 的 DIRECT 被拒绝）。`MATCH,DIRECT` 只在平台 socket protector 可用时接受，否则启动前拒绝；只有缓存命中名才 fake-IP，未命中名按 DIRECT 走受保护直连 DNS。Linux 需要 root/CAP_NET_ADMIN、`/dev/net/tun`、iproute2 与 `resolvectl` 或 `resolvconf`；Windows 需要外部 `wintun.dll`（仓库不随附）。DNS 默认固定上游，OS sink 可覆盖，`--linux-dns-backend resolvconf` 写到 `/etc/resolv.conf` 并由日志精确恢复；这些临时接线不等于 DoH/DoT 加密。
- DoH/DoT 库已有测试，但未接入 `tun` 或 UI，也没有真实 TLS 上游切换/完整 DNS 策略或系统 53 端口接管/泄漏证明，不能宣称系统 DNS 已加密或防泄漏。
- 仓库随附 `data/rule-data` 规则数据包（v2fly GeoSite、MetaCubeX GeoIP-lite 与 rulesets，含 SHA256 manifest 与衍生数据许可）并能由库加载；**它没有接到 CLI `tun` 或 UI**，没有远程数据集下载、端口/进程/GeoIP 分流或完整规则库界面。
- 显式系统代理捕获协调器支持 Windows WinINet 仅 HTTP/HTTPS（无 SOCKS5）、macOS 与 GNOME/All 角色。停止时开启是武装，引擎就绪后应用，停止/失败/释放时尝试恢复；恢复失败会使捕获保持停用，下次 Start 不自动重新武装（`d5e11ab`）。`Running` 要求捕获激活、覆盖 HTTP+HTTPS 且有近期 stats/健康证据。已有选择性 Windows WinINet 回环检查；Linux/macOS 只有假后端/ViewModel 测试，没有浏览器/HTTPS E2E 或泄漏证明，不是 kill switch。
- Android 有带同意、前台通知、TUN 生命周期与引擎接缝的 VpnService 宿主，但没有注册数据面引擎：按源码报告 Blocked/EngineUnavailable 且永不 Running。Release 工作流已产出 Android 演示 APK 的 GitHub Actions 工件（本次用临时自签演示密钥），但没有注册引擎、真机验收或公开下载；iOS 未实现。

### 验证、性能与安全

- 最新构建/测试快照（`5f1f659`，其后仅测试重试与 rule-data 换行）记录 **26 个项目、3124 通过、4 跳过、0 失败**，构建 0 警告/错误。证据另行记录选择性 live/E2E 测试与隔离 Linux netns 的 TUN 正常运行；这些仍是本地切片，**G0–G14 没有任何一项通过**，M6–M9 仍为部分完成，不能把测试总数当作验收通过。真实 systemd rollout、真实网络吞吐/丢包/延迟产品验证或浏览器/HTTPS 系统代理验收仍缺。
- 公开 v19 基准中 goodput 不低于上游仅 3/6，CPU 与尾延迟并非处处更好；长期目标（例如 goodput ≥110%、CPU s/GB ≤90%）未证明达成。
- 没有安全审计、密码学正式验证、真实对手/审查环境测试或第三方兼容性矩阵；自定义实验协议不应被视为经过同行评审的生产安全方案。

## PLAN 中的后续方向

以下来自 PLAN 和当前证据列出的缺口，**不是按日期作出的交付承诺**，也不表示每个条目已经开工。优先级和验收门槛以 PLAN 的最新修订为准。

1. **补齐真实平台宿主与接入：** 把已验证的 Linux TUN 路径扩展到完整平台生命周期、helper 设计、Windows/macOS 与后续 Android 引擎工厂；将已有 DoH/DoT 策略、规则数据包和更完整 DNS/分流接入真实运行时，并完成桌面/移动端产品端到端接线。
2. **完成端到端与风险验证：** 补齐真实引擎链路、系统 53/泄漏、真实 OS 系统代理启用/恢复、崩溃/重装与假路由测试，检查平台互斥和回环保护；为 UDP 增加可靠性/容量/故障恢复证据后才调整边界。
3. **通过剩余客户端闸门：** 在真机、真实网络与完整交互基础上评估 G12/G13/G14；TUN 性能需要达到 PLAN 规定门槛才可声称通过。
4. **继续协议和性能目标：** 将已有 streams/FakeTcp/Carrier/Look 等切片向 PLAN 要求的生产载体与互操作推进，继续基准与可靠性工作；任何优化都必须以可复现数据验证。
5. **产品化与发布：** 在 Release 工作流已成功产出工件、签名更新库与 Linux 打包切片基础上，完成真实安装与系统服务验证、发布信任（正式签名/notarization/生产密钥）、安装器与更新执行/回滚；在验真前仍不提供公开下载承诺。

## 路线不会改变的安全与范围边界

- 用户必须能明确看到当前走的是哪种模式，不能用“系统 VPN”字样掩盖未验收的 TUN。
- 不把未做真机/真实 OS/真实链路验证的代码切片写成已可用；发现缺口时保留 UI 不可用/错误提示，而不是伪造成功。
- 实验协议不承诺不可检测；未来工作也不能据此提前宣布任何闸门通过。
- 正式安装器、系统服务、移动端和性能验收只有在相应代码、证据与 PLAN 记录都更新后才能改变说法。

## 用户现在可以做什么

在隔离且已获授权的网络中按[快速开始](quick-start.md)从源码运行、手动设置本地 SOCKS5/HTTP 代理并记录问题；Linux 实验者可仅在隔离环境评估 [CLI TUN](tun-dns-rules.md) 的当前边界。不要提交真实密码或私人地址。结束实验后按[卸载、清理与恢复](uninstall-recovery.md)清理，若启用过实验性系统代理先恢复原设置。

---

[简体中文](limitations-roadmap.md) · [English](../en/limitations-roadmap.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 切片证据](../dev/evidence/m6-m7-slices-zh.md) · [最新进度证据](../dev/evidence/plan-progress-2026-12-25-zh.md)