# 常见问题

> 最后更新：2026-12-25 · 状态：源码预览 FAQ，回答以当前代码与证据为限

**简体中文** · [English](../en/faq.md)

## 安装和可用功能

### 有正式安装器、应用商店包或一键脚本吗？

没有。当前只能[从源码构建](installation.md)，没有已发布的正式安装器。CLI 有只读的 `version`、离线 `doctor` 与只读 `status` 基线（见 [CLI 命令参考](cli.md)），但 `doctor` 不做网络探测或自动修复，基线 `status` 只读尚无已提交服务写入的状态文件；仍没有已交付的 `setup`、`upgrade` 或产品级 `rollback`，不能把诊断基线当成安装或修复流程。工作树未提交的 `setup server`/`serve`/`share` 预览未验收，也不安装服务。

### 我能直接导入 Clash/Mihomo/sing-box 配置或订阅吗？

不能导入 Clash/Mihomo/sing-box、订阅、YAML 或二维码。已提交的档案格式只有严格的 Tsubasa 客户端档案（`tsubasa-sharp.client-profile` v1，见[配置页](configuration.md)）。`TsubasaSharp.Share` 库已有带明文密码的版本化分享 URI、严格导入与去密导出；`TsubasaSharp.Qr` 提供终端/PNG 二维码渲染。两者在已提交基线中**仅库**、未接入 UI/CLI，没有粘贴 URI 导入、扫码或自动写入档案的入口（见[配置页的 Share 说明](configuration.md#分享-uri-与去密导出仅库尚无-uicli)）。工作树有未提交的 `share` CLI 预览，但不是已交付导入流程。

### 现在能开启 TUN 或接管系统 DNS 吗？

不能。TUN 数据包管线、DNS 库和规则引擎是可测试的库，尚未接入会话（见 [TUN/DNS/规则页](tun-dns-rules.md)）。`c2801e4` 已提交 Linux TUN 与 Windows Wintun 设备适配器库，但没有产品 TUN、系统路由或 DNS 接管。`5fa8d0a` 已提交 Android VpnService 宿主，但没有注册引擎：按源码报告 Blocked/EngineUnavailable 且永不 Running，不能当作可用手机 VPN。iOS 未实现。

### 系统代理设置页能用吗？

接线存在，但真实 OS 的系统代理启用/关闭/恢复**尚未验证**。旧审计发现代理角色不匹配；`48d7033` 修正源码层角色报告，`6c93eb5` 新增协调捕获：停止时开启只是武装，引擎就绪后应用，停止/失败/释放时尝试恢复。`Running` 需捕获激活、覆盖 HTTP/HTTPS 且收到近期 stats 健康证据；这些是本地/假后端测试，不是真实 OS 验收。可以按[代理模式页](proxy-modes.md)手工配置本地 SOCKS5/HTTP 代理；若软件已手工改过系统设置，恢复账本不会强行覆盖。不要把它当成稳定的系统级 VPN。

## 连接、配置与性能

### 为什么 `socks5` 没有按档案里的 FEC/HARQ/重排参数工作？

`socks5` 读取档案的服务器、端口与密码设置，但 FEC/HARQ/reorder 尚未用于本地 SOCKS5/HTTP 代理流路径；CLI 会给出忽略警告。这些配置只在相应的 `client`/`server` UDP 路径生效，不能据此改善本地代理延迟。

### 默认自适应 FEC 是不是已经证明更快？

不是。`client`/`server` 默认探测可能在响应不足 80% 时启用 FEC + HARQ；这只是启发式策略。已有候选配置在单条公开链路上 goodput 约提升 4.25%，但延迟和 CPU 更差，并非全局最优。基准与限制见[验证状态](verification.md)和[协议概览](protocol-preview.md)。

### 为什么客户端能连接，但网页打不开？

先按[故障排查页](troubleshooting.md)确认 UDP 路径、超时、域名和手动代理设置。当前本地流路径是自有临时 TSMS/1，不是上游 streams 线兼容；上游服务端/第三方出口不保证互通，也没有 TCP/TLS 慢速兜底。不能把“端口监听成功”当作“出口可用”。

### 支持 IPv6 吗？

SOCKS5 CONNECT 的命令行解析接受 IPv4、IPv6 字面量与域名；这不等于全链路 IPv6 支持。HTTP 桥的支持边界以 [CLI 的 HTTP 说明](cli.md)和错误行为为准。Client.Net 的 TUN 管线目前只覆盖 IPv4 及 IPv4 UDP NAT，完整 IPv6 产品策略未实现。

### 密码存在哪里？

档案只保存环境变量**名称**；在 UI 输入的密码只保存在本次进程内存，停止或退出后需要重新输入。环境变量回退只应用于尚未设置 UI 密码的情况。已连接时修改密码，需要先停止再开始。更多细节和边界见[安全与隐私](security-privacy.md)。

## 平台、诊断与恢复

### Android 或 iOS 现在能作为手机 VPN 使用吗？

不能。Android 有构建/模拟器冒烟切片，`5fa8d0a` 已提交带同意、通知、TUN 生命周期与引擎接缝的 VpnService 宿主。没有注册引擎：按源码设计报告 Blocked/EngineUnavailable 且永不 Running。没有已验收手机 VPN、真机验收或可安装 APK；移动端 fake-TCP 不在目标内。iOS 没有实现。Windows 桌面仅有部分冒烟，macOS/Linux 桌面未验收。

### `version`、`doctor`、`status` 能替代安装前检查或系统服务状态吗？

不能。`version` 只报告程序自身版本，不查询更新；`doctor` 是离线预检，只覆盖已执行的运行时/可执行文件/密码学自测与显式请求的档案、监听地址等检查，默认不读取密码环境变量；`status` 只读一个尚无已提交服务写入的状态文件，默认缺失，所以通常是 `stopped`，不探测真实进程或端口。工作树未提交的 `serve` 预览自称会写该文件，但未验收。它们不能证明系统代理、TUN、网络或安装完整，详见 [CLI 命令参考](cli.md)。

### UI 为什么看不到每条连接或真实隧道延迟？

混合监听的控制事件目前只提供 SOCKS5 与 HTTP 的总量统计，没有逐连接明细，因此连接页明确显示不可用。仪表盘延迟探测是直接 TCP 握手，不经过隧道，也不是 SOCKS5/HTTP 流成功的测量。

### 如何卸载并清理？

停止程序后删除自己构建的源码/产物、本地数据目录中创建的档案与偏好即可；如果曾实验性启用系统代理，先恢复代理。完整步骤见[卸载、清理与恢复](uninstall-recovery.md)。不要把别人的配置或系统代理设置一并删除。

### 有隐私问题或严重连接失败时，应该附什么信息？

提供操作系统、命令/界面操作、预期与实际结果、错误文本和时间；先移除真实服务器地址、密码、环境变量值、订阅或私人域名。日志/快照可能含目标主机信息，见[安全与隐私](security-privacy.md)。当前没有承诺支持 SLA 或安全审计，不要公开粘贴凭据。

## 文档与证据

### 文档检查通过就代表功能通过验收吗？

不代表。`scripts/ci/check-docs.py` 只检查中英镜像、标题、相对文件链接与锚点；它不运行代码、不抓取外部链接，也不验证安全或性能。代码验证据见[验证状态](verification.md)，总体路线见[已知限制与路线](limitations-roadmap.md)。

---

[简体中文](index.md) · [English](../en/index.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 切片证据](../dev/evidence/m6-m7-slices-zh.md)
