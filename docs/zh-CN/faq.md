# 常见问题

> 最后更新：2026-12-25 · 状态：源码预览 FAQ，回答以当前代码与证据为限（基线 `ae7c4c0`）

**简体中文** · [English](../en/faq.md)

## 安装和可用功能

### 有正式安装器、应用商店包或一键脚本吗？

没有公开发布的正式安装器、商店包或已签名的公开下载。验证当前预览的常规路径仍是[从源码构建](installation.md)，或使用 Release 工作流构建出的 GitHub Actions 产物。Linux 服务器打包切片（`packaging/linux`：构建脚本、校验 SHA256SUMS 的 `install.sh`、加固 systemd 单元、`uninstall.sh`）只有静态/辅助检查，未在真实 OS 上执行，也不包含客户端安装器。仓库的 Release 工作流（三平台 CLI/桌面构建、Android 自签演示 APK、Windows/macOS 打包脚本、Linux manifest/更新 feed）在 `ae7c4c0` 的 run `51813733907` 中成功完成，产出名为 `tsubasa-sharp-release-0.1.0-preview.1`（388227234 字节）的 GitHub Actions 工件；本次 Android 使用临时自签演示密钥，不是生产信任。这不构成 GitHub Release、公开发布或下载渠道，安装脚本也仍未实跑（见[安装](installation.md)）。

CLI 提供 `setup server` 与 `serve`：`setup server` 写入仅所有者可读的严格服务器配置并输出分享 URI/QR（或 `--uri-file`/`--qr-png`），`serve` 按该配置在前台运行转发并写服务状态文件。它们都不安装、启用或启动系统服务，不改防火墙，也不检查公网可达性。同一 Linux 打包服务端布局还有签名 `upgrade`、`rollback` 与 `rollout status|recover|bootstrap` 命令（本地 manifest/受信任公钥由运维提供；本环境未做实机 systemd 验证）。没有顶层安装命令、桌面更新器或自动下载/发布签名服务；`TsubasaSharp.Update` 库与更新 feed 步骤不等于已接线的桌面/CLI/Android 更新入口（见 [CLI](cli.md) 与[安装](installation.md)）。

### 我能直接导入 Clash/Mihomo/sing-box 配置或订阅吗？

不能导入 Clash/Mihomo/sing-box、订阅、YAML 或二维码。已提交的客户端档案格式只有严格的 Tsubasa 客户端档案（`tsubasa-sharp.client-profile` v1，见[配置页](configuration.md)）。Tsubasa 分享 URI 是另一种带明文密码的版本化格式：UI 的分享对话框可导入粘贴的 URI 或 UTF-8 文件，CLI 可校验并查看描述（见[配置页的 Share](configuration.md#分享-uri导入导出与二维码)）。没有 QR 扫描器、订阅转换器或加密备份。

### 如何分享档案或服务器配置？能扫二维码吗？

Tsubasa 的分享 URI 含连接设置和明文密码。UI 的分享对话框可把粘贴的 URI 或 UTF-8 URI 文件导入成严格的客户端档案；仅当活动档案的密码在本次运行的进程内存中时，仪表盘才能复制分享 URI。CLI 的 `setup server` 写入仅所有者可读的服务器配置，并打印 URI 和终端 QR（也可写 `--uri-file`/`--qr-png`）；`share inspect`、`share export` 校验并输出不含密码的描述；`share qr` 把完整 URI 输出到终端或 PNG。目前没有 QR 扫描器、UI 二维码渲染或 UI 文件导出，这些文件也不加密。见[配置中的 Share](configuration.md#分享-uri导入导出与二维码)和[安全与隐私](security-privacy.md)。

### 现在能开启 TUN 或接管系统 DNS 吗？

桌面 UI 或手机上不能。但已提交前台提权 CLI `tun --profile PATH`，并有了一次**隔离 Linux 网络命名空间中的真实特权 TUN 正常运行生命周期证据**（见 [TUN/DNS/规则页](tun-dns-rules.md)）：它组合 TUN 设备适配器、TunnelHost 的 OS 路由/DNS 所有权与恢复日志、TCP terminator 适配器、Routing 与 DNS 策略桥，且已接入按流代理 UDP 与条件性 DIRECT。当前仍是 IPv4 范围、窄规则语义；`MATCH,DIRECT` 只在平台 socket protector 可用时接受，否则启动前拒绝。临时 DNS 桥接仍以 fake-IP 与固定上游为先，DoH/DoT、完整 DNS 策略与 `data/rule-data` 规则库目前只在库层，**没有接到 `tun` 或 UI**。那次证据只覆盖隔离 netns 中的正常启动/转发/清理，不是泄漏抓包、崩溃恢复、长时间浸泡、性能、Windows Wintun、macOS 或 Android 验收；所有门禁仍未通过。Android 有 VpnService 宿主但没有注册引擎：按源码报告 Blocked/EngineUnavailable 且永不 Running；Release 工作流虽已产出带签名的 Android 演示 APK 工件，但不能作为可用手机 VPN。iOS 未实现。

### 系统代理设置页能用吗？

它作为**显式**捕获选项已接线，但验收有限。Windows WinINet 后端只支持 HTTP/HTTPS（不支持 SOCKS5）；macOS/GNOME 报告 All。停止时开启只是武装，只有引擎就绪才应用，停止/失败/释放时尝试恢复。`Running` 需要捕获激活、覆盖 HTTP+HTTPS 且有近期 stats/健康证据，不只是 `EngineReady`。最新证据记录选择性 Windows live WinINet 设置/恢复与回环 HTTP GET 检查通过；Linux/macOS 只有假后端/ViewModel 测试，没有浏览器/HTTPS E2E。恢复失败会让捕获保持停用，且不会在下次 Start 自动重新武装（`d5e11ab`）。若其他程序改过 OS 设置，账本不会强行覆盖。见[代理模式](proxy-modes.md)与[安全与隐私](security-privacy.md)；这不是稳定系统级 VPN 或 kill switch。

## 连接、配置与性能

### 为什么 `socks5` 没有按档案里的 FEC/HARQ/重排参数工作？

`socks5` 与 `tun` 读取档案的服务器/端口/密码设置，但 FEC/HARQ/reorder 未用于其 TCP 流路径；CLI 给出忽略警告。这些配置只在相应的 `client`/`server` UDP 路径生效，不能据此改善本地代理延迟。`serve` 只接受 relay 基线 `fecGeneration=16`、`fecRepairs=0`、`harq=false`、`reorder=false`，其他调优以 `E_SERVE_PROFILE_UNSUPPORTED` 拒绝。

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

不能。Android 有构建/模拟器冒烟切片，`5fa8d0a` 已提交带同意、通知、TUN 生命周期与引擎接缝的 VpnService 宿主。没有注册引擎：按源码设计报告 Blocked/EngineUnavailable 且永不 Running。Release 工作流在 `ae7c4c0` 成功产出 Android release 签名 APK 的 GitHub Actions 工件（本次未配置持久 Android 签名密钥，使用临时自签演示密钥，不是生产信任），但仍无可用引擎、真机验收或公开下载；移动端 fake-TCP 也不在目标内。iOS 没有实现。Windows 桌面有部分冒烟及上面的选择性 WinINet 回环检查；macOS/Linux 桌面尚未运行、未验收。

### `version`、`doctor`、`status` 能替代安装前检查或系统服务状态吗？

不能。`version` 只报告程序自身版本，不查询更新；`doctor` 是离线预检，只覆盖已执行的运行时/可执行文件/密码学自测与显式请求的档案、监听地址等检查，默认不读取密码环境变量。`status` 现在读取 `serve` 写入的 `tsubasa-sharp.service-state` v1 文件；缺失时为 `stopped` 和 `state_file_missing`。要显示 `running` 需要新鲜心跳及匹配的存活 PID/启动时间；`health` 保持 `unknown`，不探测监听服务、系统服务管理器或用户流量。`setup server` 只创建文件，从不启动 `serve`。它们不能证明系统代理、TUN、网络可达性或安装完整，详见 [CLI 命令参考](cli.md)。

### UI 为什么看不到每条连接或真实隧道延迟？

混合监听的控制事件目前只提供 SOCKS5 与 HTTP 的总量统计，没有逐连接明细，因此连接页明确显示不可用。仪表盘延迟探测是直接 TCP 握手，不经过隧道，也不是 SOCKS5/HTTP 流成功的测量。

### 如何卸载并清理？

如果用过 Linux 打包切片，先停止服务再运行 `uninstall.sh`；它默认保留 `/etc/tsubasa-sharp`，`--purge` 会在服务不活跃时删除默认配置，但始终保留 rollout 状态与备份。遇 TUN 残留时，用相同日志/接口重跑 `tun --profile`；不要删除 pending 日志。源码构建则停止程序，仅删除自己构建的产物、本地数据目录中创建的档案与偏好即可；如果曾实验性启用系统代理，先恢复代理。完整步骤见[卸载、清理与恢复](uninstall-recovery.md)。不要把别人的配置或系统代理设置一并删除。

### 有隐私问题或严重连接失败时，应该附什么信息？

提供操作系统、命令/界面操作、预期与实际结果、错误文本和时间；先移除真实服务器地址、密码、环境变量值、订阅或私人域名。日志/快照可能含目标主机信息，见[安全与隐私](security-privacy.md)。当前没有承诺支持 SLA 或安全审计，不要公开粘贴凭据。

## 文档与证据

### 文档检查通过就代表功能通过验收吗？

不代表。`scripts/ci/check-docs.py` 只检查中英镜像、标题、相对文件链接与锚点；它不运行代码、不抓取外部链接，也不验证安全或性能。代码验证据见[验证状态](verification.md)，总体路线见[已知限制与路线](limitations-roadmap.md)。

---

[简体中文](faq.md) · [English](../en/faq.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 切片证据](../dev/evidence/m6-m7-slices-zh.md) · [最新进度证据](../dev/evidence/plan-progress-2026-12-25-zh.md)