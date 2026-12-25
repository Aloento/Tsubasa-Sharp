# Tsubasa-Sharp 用户文档（简体中文）

> 最后更新：2026-12-25 · 状态：开发预览（pre-product，非可发布产品）

**简体中文** · [English](../en/index.md)

## 先读这一句

Tsubasa-Sharp 是使用 C# 15 / .NET 11 编写的规划中跨平台隧道服务端与原生客户端，目标是兼容上游 tsubasa v2 协议并实现 UDP 与 fake-TCP 两条载体。本套文档以 **2026-12-25、提交 `c2801e4`（含）之前的已提交状态**为基线，并在涉及处单独标注这次快照之外的预览。（更晚的提交 `fe7104a` 提交了 `setup server`/`serve`/`share inspect/export` CLI 命令，不在本次文档更新和验证范围内。）已提交的切片包括 CLI 诊断与混合监听、分享 URI 与二维码渲染库、VpnService 宿主与引擎接缝、FakeTcp 可靠通道/Carrier 协调器库、Linux/Windows TUN 设备适配器库，以及会话生命周期与系统代理角色协调；这些大多只有库或单元测试，不等于产品验收，也仍需与 [PLAN](../PLAN.md) 中**尚未实现的完整目标**区分。1906 项 M6/M7 测试来自 `315c431` 快照，不包含较新提交。当前没有正式安装器、发布包或已验收的手机 VPN，[README](../../README.md)、[计划缺口审计](../dev/evidence/plan-gap-audit-zh.md) 与 [M6/M7 切片证据](../dev/evidence/m6-m7-slices-zh.md) 也保持了“部分完成、非产品”的口径。

跳至[页面索引](#页面索引)。

## 当前状态一览

| 范围 | 今天能做什么 | 不能据此推断什么 |
|---|---|---|
| 源码构建与单元测试 | 用固定版本的 .NET SDK 构建整个解决方案并运行本地测试；M6/M7 证据记录 16 个测试项目共 **1906 通过、1 跳过、0 失败** | 单元测试、假后端或临时文件测试不等于真实网络、TUN、系统代理或移动端验收 |
| CLI 开发预览命令 | `client`、`server`、`relay`、`socks5` 四个实验命令，以及只读的 `version`、`doctor`、`status`；覆盖 UDP 转发、临时流复用、混合 SOCKS5/HTTP 监听、FEC/HARQ/重排、混淆和 JSON 控制事件 | 已提交面没有 `setup`、`upgrade`、`rollback` 或 `bench`；`doctor` 只是离线预检，基线 `status` 只读一个尚无服务生产者的状态文件；没有已安装到 PATH 的发行版命令或全局代理。工作树还有未提交的 CLI 预览（见下文），不属已交付命令 |
| Avalonia 桌面外壳 | 可从源码启动五页预览：仪表盘、节点与档案、连接、日志、设置；Windows 上做过部分冒烟，可经 CLI 启动本地代理会话。`6c93eb5` 的协调器区分 `EngineReady`/`Running`/`Degraded`/`Blocked`，`48d7033` 修正混合监听的代理角色报告 | 没有真实 TUN、路由、DNS 接管或完整连接明细；“Running”只表示引擎就绪、系统代理覆盖 HTTP/HTTPS 角色且有近期健康证据，不是端到端验收；真实系统代理启用/恢复未实测，macOS/Linux、可访问性与 Android UI 未验收 |
| 系统代理 | 管理器、恢复账本与设置页接线存在，含 Windows 注册表/WinINet、Linux gsettings、macOS networksetup 代码路径；`6c93eb5` 在会话就绪后应用并在停用/失败时协调恢复，`48d7033` 报告混合引擎实际服务的全部代理角色 | 真实操作系统上的启用/停用/恢复**未实测**，桌面联动只有假后端和 ViewModel 测试；旧审计的“只报 SOCKS 角色”已在源码修正，但不能当作真实系统代理验收；只影响遵守代理的应用，不覆盖全部流量或 DNS |
| TUN、DNS、规则 | 只有库、抽象接缝与离线测试：IPv4 包管线、UDP NAT、DNS 缓存/fake-IP、规则编译器、可重载引擎等 | 未接入产品、未接管系统路由或 53 端口，G12/G13/G14 未通过；Linux/Windows TUN 设备适配器库已提交（`c2801e4`）但只有单元测试，未接入会话或产品；详见[专页](tun-dns-rules.md) |
| Android | 源码有 Android 外壳和 CI 模拟器冒烟；`5fa8d0a` 提交了 VpnService 宿主、用户同意/前台通知/TUN 生命周期与引擎接缝 | 未注册数据面引擎：源码设计为没有引擎时报告 `Blocked`/`EngineUnavailable`、永不 `Running`；没有已验收手机 VPN、真机验证、签名发布或可侧载版本 |
| 分享与二维码库 | `TsubasaSharp.Share` 提供版本化分享 URI、密码生成、严格导入与去密导出；`TsubasaSharp.Qr`（`068704c`）提供终端与 PNG 渲染库 | 已提交基线未接入 UI/CLI；没有扫码、自动保存档案或加密备份；URI 含明文密码。工作树中未提交的 `share inspect/export` CLI 仅是在研预览 |
| 安装、升级与卸载 | 当前只能从源码构建；本地状态可在手工确认后清理 | 正式安装器、服务/Helper、自动升级、回滚命令与卸载程序**尚未发布** |
| 发布门槛 | 文档如实记录未通过项，原门槛不降低；见[计划缺口审计](../dev/evidence/plan-gap-audit-zh.md) | 没有任何 v1.0 发布门禁被整体声明通过；性能/安全目标仍只是目标 |

## 页面索引

| 页面 | 内容 |
|---|---|
| [快速开始与预览范围](quick-start.md) | 先构建、运行 `version`/`doctor` 等只读检查，并确认当前能做什么 |
| [安装（当前仅从源码构建）](installation.md) | SDK 与平台前提、构建产物、没有安装器的含义 |
| [客户端界面与当前可用操作](client-ui.md) | 五个页面、密码输入、状态与已知 UI 边界 |
| [配置与本地数据](configuration.md) | v1 档案 JSON、存储路径、严格校验与未实现的配置能力 |
| [代理模式与限制](proxy-modes.md) | 本地混合 SOCKS5/HTTP、UDP 转发、系统代理、TUN 的现状和缺失 |
| [TUN、DNS 与分流规则：当前仅库/未接入](tun-dns-rules.md) | 库切片、离线测试与 PLAN 中尚未落地的目标行为 |
| [CLI 命令参考](cli.md) | 已提交的七个命令、现有选项、范围/默认值、`version`/`doctor`/`status` 的 JSON、`--control` 与示例；另标明未提交预览的边界 |
| [故障排查](troubleshooting.md) | 如何看帮助、退出码、离线 `doctor`、只读 `status`、日志、档案和系统代理问题 |
| [卸载、清理与恢复](uninstall-recovery.md) | 停止进程、系统代理恢复账本、本地数据清理与回退边界 |
| [安全与隐私](security-privacy.md) | 威胁模型、不做的承诺、密码与日志处理、本地数据 |
| [协议概览：已实现切片与边界](protocol-preview.md) | v2 基础、自有 TSMS/1、混淆、FEC/HARQ/重排与未接线的实验库 |
| [验证状态与证据阅读](verification.md) | 测试数字、证据能/不能证明什么、基线性能与文档检查器 |
| [常见问题](faq.md) | 安装、TUN、`doctor`/`status`、分享库、移动端与性能等高频问题 |
| [已知限制与路线说明](limitations-roadmap.md) | 未实现与在研清单、路线阶段与“为什么不做低速兜底” |

## 文档约定

- 示例只使用保留文档地址（`example.com`、`198.51.100.0/24`）、本机回环 `127.0.0.1` 与明示的测试口令 `doc-test-password`；它们不能用于真实部署。
- 每页顶部有最后更新日期和状态，底部链接到 [README](../../README.md)、[PLAN](../PLAN.md) 与证据文档；英文页位于 [`docs/en`](../en/index.md)，与本目录逐文件镜像。
- 文档中的“未实现”“未验证”“仅库”“在研”“目标”不是措辞保守，而是使用边界。不要把上游 tsubasa、PLAN 目标、M0–M5 报告里的实验能力、较新提交中尚未端到端验收的库，或工作树中尚未提交的预览当作已交付功能。测试与 CI 数字只对应所指的提交和场景；请到[验证状态](verification.md)核对快照日期。
- 文档不声称“不可检测”或“任何网络都能用”；关于抗检测与移动端限制详见[安全与隐私](security-privacy.md)和[已知限制](limitations-roadmap.md)。

---

[简体中文](index.md) · [English](../en/index.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 切片证据](../dev/evidence/m6-m7-slices-zh.md)
