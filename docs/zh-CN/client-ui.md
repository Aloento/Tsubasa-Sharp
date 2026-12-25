# 客户端界面与当前可用操作

> 最后更新：2026-12-25 · 基线 `ae7c4c0` · 状态：共享 UI 预览；仅部分 Windows 冒烟与选择性 Windows live 代理检查；没有浏览器/HTTPS E2E、Linux/macOS 实机检查或设备验收

**简体中文** · [English](../en/client-ui.md)

## 范围

Avalonia 12 壳是共享桌面客户端预览。默认简体中文（`zh-Hans`）与 Light 主题，可选英文（`en-US`）、Dark、System。五个页面：**Dashboard、节点与档案、连接、日志、设置**。在当前 `ae7c4c0` 快照，UI 不扫码、不渲染 QR，没有 TUN/DNS/规则 UI，也不启动 CLI `tun`；更新库与 Release 工作流没有增加 UI 更新入口。本页描述已提交控件与边界，不把 [PLAN](../PLAN.md) 的完整客户端当作已交付行为。

构建与启动见[安装](installation.md)。启动会话需要 UI 能找到本地构建的 CLI（见[配置：界面如何找到 CLI](configuration.md#界面如何找到-cli)）。UI 启动 `socks5 --profile … --control`，其监听器在同一端口提供 SOCKS5 与 HTTP。它没有 TUN 开关或路由接管。share URI 导入与分享链接复制（`07c7488`）现在是已提交的 UI 功能，见下文。

## 五个页面

| 页面 | 当前可用操作 | 重要限制 |
|---|---|---|
| Dashboard | 用活动档案启动/停止；查看生命周期状态、捕获状态、本地代理端点、活动/总连接数、收发计数、已连接时间；输入内存密码；显示错误；导入分享的档案；在条件下复制 share URI | `EngineReady` 只表示本地引擎准备好，尚未捕获流量。`Running` 要求覆盖 HTTP/HTTPS 的显式系统代理捕获和新的 `stats` 健康证据；这是控制面状态，不是互联网可达性 |
| 节点与档案 | 列出有效档案并显示无效文件；新建/编辑/删除（需确认）；设为活动档案、重新载入；测量到节点端口的延迟；打开分享导入 | 导入只接受严格的 Tsubasa share URI 文本/文件（不支持 Clash/订阅/YAML/二维码扫描）；不能从 QR 图片导入；档案修改和活动切换在下次启动会话时生效 |
| 连接 | 显示当前会话总量、生命周期/捕获状态和最后更新时间 | **无单连接明细**；混合监听器的 control 事件只有总量 |
| 日志 | 按级别/文本筛选、自动滚动、清空；查看当前会话控制器产生的受限日志 | 最多 **500 条**，每条最多 **1024 字符**；这是控制面事件日志，不是抓包或完整调试日志 |
| 设置 | 切换并保存语言/主题；桌面可查看/启用/禁用/刷新系统代理与恢复通知；查看 app/运行时/UI 框架/OS 信息 | 系统代理开关是显式捕获选项；已有假后端/ViewModel 测试与选择性真实 WinINet 设置/恢复、回环 HTTP GET 检查，但无浏览器/HTTPS E2E 或 Linux/macOS 实机验证；无 TUN、DNS 或规则设置 |

### Dashboard、密码与生命周期

- 启动需要有效活动档案和可用密码。没有密码时 UI 打开**掩码输入**并阻止启动。密码只保存在本次 UI 进程内存中，不写入档案、设置或日志。档案的 `passwordEnvironmentVariable` 是后备；内存值优先。导入 share 得到的密码也只存在这个内存存储中。
- 连接中/正在连接时改密码不会自动生效。先**停止**，再输入/修改并启动。清除/删除会立即去掉内存值。
- 生命周期状态来自 `ClientSessionCoordinator`：`Stopped`、`Starting`、`EngineReady`、`Running`、`Degraded`、`Blocked`、`SwitchingCarrier`（预留）、`Stopping`、`Error`。捕获状态：`Inactive`、`Applying`、`Active`、`Failed`、`Restoring`。`EngineReady` 不是保护。`Running` 要求捕获 `Active`、覆盖 HTTP 与 HTTPS 角色，以及就绪后新的 `stats` 健康证据。`Degraded`/`Blocked` 对应捕获角色不完整或 stats 陈旧/不健康，不是网络可达性测试。
- UI 显示本地端点、总量和生命周期/捕获状态；不会编造 carrier 切换、TUN 已授权或单连接行。单连接明细并不存在。

### 分享导入与导出

- **打开导入：** Dashboard/节点与档案/档案空状态上的分享按钮打开模态框。没有活动档案时 Dashboard 显示首次运行引导入口。模态框接受粘贴的 `tsubasa-sharp://v1/share?...` 文本，或只含一个 URI 的 UTF-8 文本文件（最大 64 KiB；文本 trim 后上限 8192 字符）。解码在本地进行，不上传。
- **导入做什么：** 通过 `ShareImport` 校验；派生 slug 风格档案 ID；若该 ID 已存在，要求显式确认覆盖；通过普通档案目录保存；仅在成功保存后把密码放入内存存储；若没有活动档案则自动设为活动档案。显示成功并清除输入。保存/刷新失败会显示，不会静默吞掉；错误不回显机密。
- **复制 share URI：** 仅当存在活动档案、其密码在本次运行的内存存储中，且档案/密码可编码（密码 32–1024 UTF-8 字节）时可用。按钮把包含明文密码的完整 URI 写入 OS 剪贴板，并报告复制成功/失败。不记录也不保存该 URI。
- **限制：** UI 不渲染二维码、不扫描 QR/图片、不保存 share 文件；没有加密链接/备份、订阅/Clash 导入或云同步。`share qr` 与脱敏的 `share inspect/export` 是 CLI 功能；复制的 URI 本身就是凭据，只能通过可信渠道分享。密码不持久化，关闭 app 即丢失，需要重新导入 share URI 才能恢复。

### 节点与档案上的延迟探测

“测量延迟”测量从本机到档案 `serverHost:serverPort` 的**直接 TCP 握手**，默认超时 3 秒。不是隧道内往返延迟，也不能证明有可用的 Tsubasa 服务。超时显示为超时，而不是 0 ms。见[配置与本地数据](configuration.md)。

### 无效档案与错误

档案目录里的损坏文件、未知版本或无效字段会被列出并跳过，不阻塞其他有效档案；UI 不会静默覆盖它们。导入只有在确认后才可能有意覆盖已有档案。见[配置](configuration.md)与[故障排查](troubleshooting.md)。

### 语言与主题

切换语言立即更新 UI 文本，不影响运行中会话。主题：Light（默认）、Dark、System。偏好写入本地数据目录；写入失败不会令 app 崩溃，UI 会说明内存中的修改仍对本次运行有效。对比度、字体缩放、屏幕阅读器与键盘无障碍没有通过的验收（G14 未通过）。

## 桌面系统代理捕获

设置提供系统代理状态、启用/禁用、刷新、已应用端点、后端名称和恢复通知。已提交协调器（`6c93eb5`、`48d7033`）把系统代理当作**显式捕获模式**，不是默认，也不由 `EngineReady` 隐含：

- 停止状态下启用只会为下次会话**预置**；本地引擎就绪后启用会立即尝试应用系统代理；禁用会尝试恢复。协调器在停止、失败和 dispose 时恢复捕获。默认初始捕获模式是 None。
- 桌面只报告平台代理栈能编程的角色：Windows WinINet 后端支持 HTTP 与 HTTPS，不支持 SOCKS5；macOS 与 GNOME 后端报告 All。`SystemProxyRoleSet.RequiredForProtection` 为 HTTP+HTTPS，覆盖检查针对两者。这修正了早先审计中只报告 SOCKS、未覆盖 OS proxy 所需 HTTP 的不匹配。
- 修改 OS 代理前，管理器把原值记入本地恢复账本，并在之后读状态或禁用时尝试恢复。若其他程序已改过原设置，会保留用户较新的设置。崩溃或手动恢复规则见[卸载、清理与恢复](uninstall-recovery.md)。
- **live 验证仅限选择性 Windows 检查**：证据记录两个真实 WinINet 设置/恢复测试，以及一个经 WinINet → 真实 CLI relay + 混合监听的回环 HTTP GET，之后均已恢复。没有浏览器/HTTPS E2E、Linux/macOS 实机测试或泄漏证明。系统代理只影响遵循它的应用，不是所有应用或 DNS。不要把它当成已验收的生产行为或防泄漏保护。恢复失败不会在下次 Start 静默重新武装系统代理（`d5e11ab`）。

## 会话与退出

- UI 通过选定本地 CLI 以混合模式启动 `socks5`，读取 stdout 的 `ready`/`stats`/`stopped` NDJSON；日志和错误来自 stderr。字段见 [CLI control 事件](cli.md#control-事件)。
- 会话启动有 10 秒就绪超时；失败或提前退出会显示错误。正常停止尝试结束子进程并释放本地端口。协调器在停止/失败/退出时尝试恢复已应用的系统代理设置，并有本地单元测试与上面的 Windows 回环检查。若 app 被杀、后端失败或真实 OS 行为与测试替身不同，仍按[恢复指南](uninstall-recovery.md)手工检查；这不是崩溃恢复或一般真实 OS 验收。
- 没有托盘图标、启动项、自动更新、规则/DNS 页、节点组、已交付的自动 carrier 切换、QR 扫描或 TUN 捕获。Android 已提交 VpnService 宿主，但没有注册引擎（按源码报告 `Blocked`/`EngineUnavailable`，永不 `Running`），没有 UI 集成或真机验收；Release 工作流已产出演示/自签 APK 工件，但没有可用生产引擎，不是可工作的手机 VPN。见[已知限制](limitations-roadmap.md)。

## 尚未验收

只有部分 Windows 桌面启动/页面冒烟与选择性 Windows 代理回环检查；最终密码输入改动后的每次交互尚未全部复测。未运行 macOS/Linux 桌面。Android 宿主没有引擎工厂、UI 接线、真机 TUN 验证或可安装 APK。无障碍、缩放、对比度、焦点与性能仍未验收。最新进度证据记录 190 个 Presentation 测试；这些是单元/ViewModel 测试，不是实机 UI 验收。见[验证状态](verification.md)。

---

[简体中文](client-ui.md) · [English](../en/client-ui.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 切片证据](../dev/evidence/m6-m7-slices-zh.md)
