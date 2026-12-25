# 常见问题

> 最后更新：2026-12-25 · 状态：源码预览 FAQ，回答以当前代码与证据为限

**简体中文** · [English](../en/faq.md)

## 安装和可用功能

### 有正式安装器、应用商店包或一键脚本吗？

没有已发布的安装器或签名发布归档；验证当前预览的路径仍是[从源码构建](installation.md)。提交 `fac46c2` 新增 Linux 服务器打包切片（`packaging/linux`：构建脚本、校验 SHA256SUMS 的 `install.sh`、加固 systemd 单元、`uninstall.sh`）；这里只做了静态检查，未在真实 OS 上执行，也不包含客户端安装器。CLI 的已提交代码提供 `setup server` 与 `serve`：`setup server` 写入仅所有者可读的严格服务器配置并输出分享 URI/QR（或 `--uri-file`/`--qr-png`），`serve` 按该配置在前台运行转发并写服务状态文件。它们都不安装、启用、启动或管理系统服务，不改防火墙，也不检查公网可达性。没有顶层 `setup`、`upgrade` 或产品回滚流程（见 [CLI 命令参考](cli.md)）。

### 我能直接导入 Clash/Mihomo/sing-box 配置或订阅吗？

不能导入 Clash/Mihomo/sing-box、订阅、YAML 或二维码。已提交的客户端档案格式只有严格的 Tsubasa 客户端档案（`tsubasa-sharp.client-profile` v1，见[配置页](configuration.md)）。Tsubasa 分享 URI 是另一种带明文密码的版本化格式：UI 的分享对话框可导入粘贴的 URI 或 UTF-8 文件，CLI 可校验并查看描述（见[配置页的 Share](configuration.md#分享-uri导入导出与二维码)）。没有 QR 扫描器、订阅转换器或加密备份。

### 如何分享档案或服务器配置？能扫二维码吗？

Tsubasa 的分享 URI 含连接设置和明文密码。UI 的分享对话框可把粘贴的 URI 或 UTF-8 URI 文件导入成严格的客户端档案；仅当活动档案的密码在本次运行的进程内存中时，仪表盘才能复制分享 URI。CLI 的 `setup server` 写入仅所有者可读的服务器配置，并打印 URI 和终端 QR（也可写 `--uri-file`/`--qr-png`）；`share inspect`、`share export` 校验并输出不含密码的描述；`share qr` 把完整 URI 输出到终端或 PNG。目前没有 QR 扫描器、UI 二维码渲染或 UI 文件导出，这些文件也不加密。见[配置中的 Share](configuration.md#分享-uri导入导出与二维码)和[安全与隐私](security-privacy.md)。

### 现在能开启 TUN 或接管系统 DNS 吗？

不能。TUN 数据包管线、DNS 库和规则引擎是可测试的库，尚未接入会话，也没有 `tun` CLI 命令（见 [TUN/DNS/规则页](tun-dns-rules.md)）。`c2801e4` 已提交 Linux TUN 与 Windows Wintun 设备适配器，`9b6dff8` 提交 VpnHoodTcpTerminator 适配器，`294c6c0` 提交 Routing 桥；它们仍是带测试的库，不是产品 TUN、系统路由或 DNS 接管。`5fa8d0a` 已提交 Android VpnService 宿主，但没有注册引擎：按源码报告 Blocked/EngineUnavailable 且永不 Running，不能当作可用手机 VPN。iOS 未实现。

### 系统代理设置页能用吗？

接线存在，但真实 OS 的系统代理启用/关闭/恢复**尚未验证**。旧审计发现代理角色不匹配；`48d7033` 改为报告混合监听实际提供的 HTTP/HTTPS/SOCKS 角色，`6c93eb5` 新增协调捕获：停止时开启只是武装，只有显式启用捕获且引擎就绪后才应用，停止/失败/释放时尝试恢复。`Running` 需捕获激活、覆盖 HTTP/HTTPS 且收到近期 stats 健康证据；这些是本地/假后端/ViewModel 测试，不是真实 OS 验收。可以按[代理模式页](proxy-modes.md)手工配置本地 SOCKS5/HTTP 代理；若软件已手工改过系统设置，恢复账本不会强行覆盖。不要把它当成稳定的系统级 VPN。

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

不能。`version` 只报告程序自身版本，不查询更新；`doctor` 是离线预检，只覆盖已执行的运行时/可执行文件/密码学自测与显式请求的档案、监听地址等检查，默认不读取密码环境变量。`status` 现在读取 `serve` 写入的 `tsubasa-sharp.service-state` v1 文件；缺失时为 `stopped` 和 `state_file_missing`。要显示 `running` 需要新鲜心跳及匹配的存活 PID/启动时间；`health` 保持 `unknown`，不探测监听服务、系统服务管理器或用户流量。`setup server` 只创建文件，从不启动 `serve`。它们不能证明系统代理、TUN、网络可达性或安装完整，详见 [CLI 命令参考](cli.md)。

### UI 为什么看不到每条连接或真实隧道延迟？

混合监听的控制事件目前只提供 SOCKS5 与 HTTP 的总量统计，没有逐连接明细，因此连接页明确显示不可用。仪表盘延迟探测是直接 TCP 握手，不经过隧道，也不是 SOCKS5/HTTP 流成功的测量。

### 如何卸载并清理？

如果用过 Linux 打包切片，先停止服务再运行 `uninstall.sh`；它默认保留 `/etc/tsubasa-sharp`，`--purge` 会在服务不活跃时删除默认配置。源码构建则停止程序，仅删除自己构建的产物、本地数据目录中创建的档案与偏好即可；如果曾实验性启用系统代理，先恢复代理。完整步骤见[卸载、清理与恢复](uninstall-recovery.md)。不要把别人的配置或系统代理设置一并删除。

### 有隐私问题或严重连接失败时，应该附什么信息？

提供操作系统、命令/界面操作、预期与实际结果、错误文本和时间；先移除真实服务器地址、密码、环境变量值、订阅或私人域名。日志/快照可能含目标主机信息，见[安全与隐私](security-privacy.md)。当前没有承诺支持 SLA 或安全审计，不要公开粘贴凭据。

## 文档与证据

### 文档检查通过就代表功能通过验收吗？

不代表。`scripts/ci/check-docs.py` 只检查中英镜像、标题、相对文件链接与锚点；它不运行代码、不抓取外部链接，也不验证安全或性能。代码验证据见[验证状态](verification.md)，总体路线见[已知限制与路线](limitations-roadmap.md)。

---

[简体中文](faq.md) · [English](../en/faq.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 切片证据](../dev/evidence/m6-m7-slices-zh.md)
