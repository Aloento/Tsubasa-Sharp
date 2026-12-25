# 已知限制与路线说明

> 最后更新：2026-12-25 · 状态：预览范围与 PLAN 方向；不是发布日期承诺

**简体中文** · [English](../en/limitations-roadmap.md)

## 先理解当前阶段

仓库已经把协议、代理、混淆、配置、UI、TUN 管线、DNS、规则和系统代理的若干**可独立测试切片**建立起来，但还不是可发布的隧道产品。当前适合源码审阅、实验室内的库测试，以及手动配置本地 SOCKS5/HTTP 代理的试验；不适合依赖它保障匿名性、绕过审查或生产远程办公。

目标的权威来源是 [PLAN](../PLAN.md)，实际测试证据见 [验证状态](verification.md)。本页区分“当前限制”与“计划方向”，不把方向写成已经交付。

## 当前已知限制

### 交付、安装与支持

- 没有已发布的正式安装器、签名发布归档或自动更新；验证试验路径仍是[从源码构建](installation.md)。Linux **服务器打包切片**（`packaging/linux`）有构建脚本、校验 SHA256SUMS 的 `install.sh`、加固 systemd 单元、`uninstall.sh` 与静态包检查器；`98a089a` 为该布局加入签名 rollout 命令 `upgrade`、`rollback`、`rollout status|recover|bootstrap`，受信任公钥/manifest 由运维提供。本次环境未在真实 OS 上执行，未生成 NativeAOT 归档；校验和不是签名；没有签名密钥/manifest 生成器、客户端安装器或已发布归档。
- 已提交 CLI 有 `client`、`server`、`relay`、`socks5`、`tun --profile`、`version`/`--version`、`doctor`、`status`、`setup server`、`serve`、`share inspect|export|qr`、`upgrade`、`rollback`、`rollout status|recover|bootstrap`（见 [CLI 命令参考](cli.md)）。没有顶层安装命令、`bench`、look-site 探测、下载 feed 或自动更新。`setup server` 只写仅所有者可读的严格配置和分享 URI/QR 或文件；它不安装或启动服务、不改防火墙、不探测远端可达性。`serve` 只按 relay 基线调优在前台运行 UDP 转发，从成功绑定开始写入/刷新服务状态并在 Ctrl+C 时停止；它不安装或管理服务。`status` 只读该状态文件：新鲜心跳加上匹配的存活 PID/启动时间可显示 `running`，但 `health` 仍为 `unknown`，且不探测服务管理器或监听端口。`doctor` 只做离线预检，`version` 不检查更新。`upgrade`/`rollback`/`rollout` 只操作 Linux 打包服务端 rollout 布局或注入的测试布局。
- 没有桌面平台服务、特权 helper 安装、三桌面壳交付验收、Android 真机验收或 iOS 实现；只做过 Windows 桌面的部分冒烟。已提交的 Linux unit/安装脚本属于打包材料，尚未通过真实安装验证。
- 当前没有承诺正式支持渠道、响应时限或生产可用性保证。

### 隧道、载体与协议

- 普通 UDP 路径不是完整的上游 streams 数据面；`relay`/`socks5` 使用自有临时 TSMS/1，不能假设兼容上游出口。
- 没有真正 TCP/TLS 慢速载体或自动慢速兜底；UDP 不可用或仅允许 TCP/443 的网络可能完全不可用。
- 没有已交付的 FakeTcp 生产载体、自动载体选择、多路径、负载均衡或完整 Look/QUIC 首包行为。`fa9739a` 与 `0b76dc1` 已提交带测试的 FakeTcp 可靠通道与 Carrier 协调器库，`1bd98fd` 新增基于 UDP relay 的已认证 TCP 流客户端（`Client.Relay`）；它们未接入 CLI/UI 或真实数据面，也无 G2/G8 验收。会话生命周期/系统代理协调（`6c93eb5`、`48d7033`、`d5e11ab`）已提交；测试包含假后端/ViewModel 与选择性 Windows live 回环检查，但没有 Linux/macOS 实机或浏览器/HTTPS E2E 验收。FakeTcp 即使未来接入也不应被宣传为不可检测。
- 没有抗量子（PQ）能力，不兼容 Clash/Mihomo/sing-box 内核、YAML/订阅或其他代理协议。
- 混淆只是 PSK UDP 外层封装，不是 TLS/QUIC，也不隐藏流量时序/元数据；不承诺抗 DPI、抗封锁或不可检测。

### 配置、UI 与本地流代理

- 只支持严格的 Tsubasa 档案 v1；没有 Clash/Mihomo/sing-box 或订阅导入，也没有加密档案备份。Tsubasa 分享 URI 是版本化的，携带连接设置与明文密码：UI 分享对话框可导入粘贴的 URI 或 UTF-8 文件，且仅在密码位于进程内存时复制活动 URI；CLI 的 `share inspect/export` 校验并输出去密描述，`share qr` 把完整 URI 渲染到终端/PNG，`setup server` 输出 URI/QR，`serve` 读取独立的严格服务器配置。没有 QR 扫描器、UI 二维码渲染、UI 文件导出、订阅转换器或云同步。去密导出不可用于恢复，无密钥校验和不是签名（见[配置中的 Share](configuration.md#分享-uri导入导出与二维码)）。
- `socks5` 命令在本地引擎监听提供**无认证的 SOCKS5 与 HTTP 混合代理**（`2956168`）：SOCKS5 支持 CONNECT，HTTP 支持 CONNECT 与单请求 absolute-form 明文 HTTP；没有 BIND、UDP ASSOCIATE、keep-alive、协议升级或生产级流控/pacing。忽略档案 FEC/HARQ/reorder，性能未验收；HTTP 桥也还没有真实浏览器或 OS 系统代理的端到端验收。
- UI 的中英切换、主题、五页导航与密码输入是切片功能；部分冒烟不代表完整交互或可访问性通过。密码只在进程内存，重启需重输，连接中改密码需先停止。
- 连接详情不可用（控制事件只报总量）；延迟卡是直接 TCP 握手，不是隧道 RTT。日志视图有界，不是持久化审计系统。

### TUN、DNS、规则和系统代理

- 已提交前台提权 CLI `tun --profile`（`2f41ed0`）**确实**组合 Linux TUN/Windows Wintun 适配器（`c2801e4`；Windows 需外部提供 `wintun.dll`）、终止器边界后的 VpnHood.Net.TcpStack（`9b6dff8`）、Routing/Dns/Client.Net 桥（`294c6c0`）、`TunnelHost` OS 路由/DNS 所有权与恢复日志，以及 `Tun.Runtime`。它只支持 IPv4，**只转发 TCP**，只接受 `GROUP`、带 PROXY/REJECT 动作的 `DOMAIN`/`DOMAIN-SUFFIX` 与末尾 `MATCH,PROXY`/`MATCH,REJECT`；**每条 DIRECT 规则都以 `E_TUN_RULES_UNSUPPORTED` 拒绝**，避免直连旁路回环进 TUN。代理 UDP 未实现。**没有真实特权 TUN 运行、真实 OS 路由/DNS 变更、崩溃恢复证明、DNS 53 端口接管、泄漏测试、桌面 UI TUN 控制或 G12/G13 验收。**
- DoH/DoT 仅离线假传输测试，没有真实 TLS/网络；不能宣称系统 DNS 已加密或已防泄漏。
- 规则引擎尚未接入真实分流，也没有远程 GeoSite/GeoIP/RuleSet 数据集下载。
- 显式系统代理捕获协调器与恢复账本支持 Windows WinINet 仅 HTTP/HTTPS（无 SOCKS5）、macOS 与 GNOME/All 角色。停止时开启是武装，引擎就绪后应用，停止/失败/释放时尝试恢复；恢复失败会使代理捕获保持停用，且下次 Start 不会重新武装（`d5e11ab`）。`Running` 要求捕获激活、覆盖 HTTP+HTTPS 且有近期 stats/健康证据。最新证据记录选择性 Windows live WinINet 设置/恢复与回环 HTTP GET 检查通过；Linux/macOS 只有假后端/ViewModel 测试，没有浏览器/HTTPS E2E 或泄漏证明。不是 kill switch。
- `5fa8d0a` 已提交带同意、前台通知、TUN 生命周期与引擎接缝的 Android VpnService 宿主，但未注册数据面引擎：按源码报告 Blocked/EngineUnavailable 且永不 Running。没有可交付 APK、UI 集成或真机 TUN 验收；iOS 未实现。

### 验证、性能与安全

- 最新已提交进度证据（`c2a23b1` 测试快照，25 项）记录 **2951 通过、4 跳过、0 失败**；更早 M6/M7 `315c431` 的 1906 通过快照是历史。证据另行记录 4 个选择性 live/E2E 测试在 Windows 启用后通过。这些仍是本地切片，不关闭 G0–G14；尤其 G12/G13/G14 未通过，开放 M0–M5 闸门未收尾。没有真实特权 TUN、真实 systemd rollout、真实网络吞吐/丢包/延迟产品验证或浏览器/HTTPS 系统代理验收。
- 公开 v19 基准中 goodput 不低于上游仅 3/6，CPU 与尾延迟并非处处更好；长期目标（例如 goodput ≥110%、CPU s/GB ≤90%）未证明达成。
- 没有安全审计、密码学正式验证、真实对手/审查环境测试或第三方兼容性矩阵；自定义实验协议不应被视为经过同行评审的生产安全方案。

## PLAN 中的后续方向

以下来自 PLAN 和 2026-12-25 证据列出的缺口，**不是按日期作出的交付承诺**，也不表示每个条目已经开工。优先级和验收门槛以 PLAN 的最新修订为准。

1. **补齐真实平台宿主与接入：** 把 TUN 包管线、已提交的 TUN 设备适配器、VpnHoodTcpTerminator/TcpStack 适配器与 Routing 桥接到真实会话及默认路由/拨号器；落实 Windows/macOS/Linux 路由、权限与 helper 设计，并接通 DNS、规则和系统代理的真实运行时组合。完成 Android 引擎工厂与产品端到端接线。
2. **完成端到端与风险验证：** 补齐实际引擎链路、真实 DoH/DoT、系统 53/DNS 泄漏、真实 OS 系统代理启用/恢复、崩溃/重装与假路由测试，检查平台互斥和回环保护。
3. **通过剩余客户端闸门：** 在真机、真实网络与完整交互基础上评估 G12/G13/G14；TUN 性能需要达到 PLAN 规定门槛才可声称通过。
4. **继续协议和性能目标：** 将已有 streams/FakeTcp/Carrier/Look 等切片向 PLAN 要求的生产载体与互操作推进，继续基准与可靠性工作；任何优化都必须以可复现数据验证，不能拿候选配置当全局最优。
5. **产品化和移动端目标：** 在已提交的 CLI `tun`、`setup server`/`serve`/`share`、签名 rollout 命令与 Linux 打包切片基础上，推进经真实系统验证的 OS TUN/服务安装与 rollout、实际发布密钥配置与 manifest、可达性检查、已发布安装器与三桌面交付，以及 Android 引擎工厂、真实 VpnService/TUN 与生命周期目标；iOS 是 v1.1 的条件范围，当前没有实现。

## 路线不会改变的安全与范围边界

- 用户必须能明确看到当前走的是哪种模式，不能用“系统 VPN”字样掩盖未验收的 TUN。
- 不把未做真机/真实 OS/真实链路验证的代码切片写成已可用；发现缺口时保留 UI 不可用/错误提示，而不是伪造成功。
- 实验协议不承诺不可检测；未来工作也不能据此提前宣布任何闸门通过。
- 正式安装器、系统服务、移动端和性能验收只有在相应代码、证据与 PLAN 记录都更新后才能改变说法。

## 用户现在可以做什么

在隔离且已获授权的网络中按[快速开始](quick-start.md)从源码运行、手动设置本地 SOCKS5/HTTP 代理并记录问题；不要提交真实密码或私人地址。结束实验后按[卸载、清理与恢复](uninstall-recovery.md)清理，若启用过实验性系统代理先恢复原设置。

---

[简体中文](limitations-roadmap.md) · [English](../en/limitations-roadmap.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 切片证据](../dev/evidence/m6-m7-slices-zh.md)
