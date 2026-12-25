# 快速开始与预览范围

> 最后更新：2026-12-25 · 状态：开发预览（不是可发布产品，也没有正式安装器；部分功能仍在开发中）

**简体中文** · [English](../en/quick-start.md)

## 这份快速开始能带你到哪里

你可以从源码构建解决方案、运行本地测试、查看 CLI 帮助，并用 `version`/`doctor`/`status` 做有限的只读检查，然后尝试启动一个部分冒烟过的桌面外壳或本地混合代理。你不能从本文得到“安装正式客户端并接管全部流量”的结果：当前没有发布包、没有已验收的 TUN 产品或手机 VPN，也没有可用的 `upgrade` 或回滚流程。已提交面只有有限的离线/只读诊断；工作树中未提交的 CLI 预览不属于本文的可用命令。`doctor` 只是离线预检，`status` 只读状态文件；它们都不做自动修复。要理解原因，请看[当前状态一览](index.md#当前状态一览)和[已知限制](limitations-roadmap.md)。

## 1. 准备环境

- 安装 [global.json](../../global.json) 指定的 .NET SDK **11.0.101**（允许向上滚动到最新特性带）；本文命令使用 .NET 11 SDK。若 `dotnet` 不在 `PATH`，把命令里的 `dotnet` 换成你的 SDK 实际路径。
- 获取本仓库源码并进入仓库根目录。本文不要求先安装 Go、Node.js、Visual Studio 或 Android SDK；只有构建对应实验或后续平台目标时才需要额外工具链（见[安装](installation.md)）。
- 运行文档检查器需要 Python 3（仅标准库）。

## 2. 先构建并检查

在仓库根目录执行（PowerShell、bash 均可）：

```bash
dotnet build TsubasaSharp.slnx -c Release
dotnet test TsubasaSharp.slnx -c Release --no-build
dotnet run --project src/TsubasaSharp.Cli -c Release -- --help
dotnet run --project src/TsubasaSharp.Cli -c Release -- version
dotnet run --project src/TsubasaSharp.Cli -c Release -- doctor
dotnet run --project src/TsubasaSharp.Cli -c Release -- status
```

前两条对应解决方案级构建和测试；其余命令是可用的已提交帮助和只读基线，不会启动长期网络服务。已提交帮助列出 `client`、`server`、`relay`、`socks5`、`version`、`doctor`、`status`。若你的工作树包含未提交改动，帮助里可能出现其他在研命令，不要把出现即当作验收。若 SDK 版本不匹配，先按 [global.json](../../global.json) 修复环境，不要用旧 SDK 的结果代替。

- `version`：打印构建版本、提交、运行时与 RID；可加 `--json`。
- `doctor`：只做离线预检（运行时、可执行文件可读性、内嵌密码学自检）。可选 `--profile PATH` 只校验档案、`--listen HOST:PORT` 只做当时绑定预检。退出码 0 表示已执行检查通过，1 表示有检查失败，2 是用法错误；即使 `ok: true`，`complete` 仍为 `false`，未运行的服务、时钟、握手、监听器健康、TUN、路由/DNS/代理残留和安装权限列在 `notRun`，不能当作通过。详细含义见 [CLI 的 doctor](cli.md#doctor离线预检) 与[故障排查](troubleshooting.md)。
- `status`：只读服务状态文件；已提交基线没有服务写入该文件，所以通常得到 `stopped`（`state_file_missing`）而不是真实运行状态。它不查询 systemd、不探测端口；详见 [CLI 的 status](cli.md#status只读状态文件)。工作树中未提交的 `serve` 预览自称会写这份状态文件，但尚未验收，不属于已交付服务。

当前证据口径：M6/M7 切片记录（基线 `315c431`）的全量本地 Release 结果为 **1906 通过、1 跳过、0 失败**（16 个测试项目），见[证据](../dev/evidence/m6-m7-slices-zh.md)。此后提交了 HTTP 桥与混合监听（`caf2e57`、CLI `2956168`）、`version`/`doctor`/`status`（`a1e69ed`）、分享库（`6aa92d5`）、FakeTcp 可靠通道重构（`fa9739a`）、Carrier 协调器（`0b76dc1`）、Android VpnService 宿主与引擎接缝（`5fa8d0a`）、会话生命周期/系统代理协调（`6c93eb5`、`48d7033`）二维码渲染库（`068704c`）以及 Linux/Windows TUN 设备适配器库（`c2801e4`）。这些提交有各自的库/单元测试，但**没有计入** 1906，也没有完成真实网络、真实 OS 或真机验收；详见[验证状态](verification.md)。工作树中未提交的 CLI 改动更不是已交付面。你在自己的机器上运行时，测试数可能因工作树进展而变化；以实际输出为准，并且测试仍不等于端到端产品验证。

## 3. 可选：启动桌面预览

先构建过 CLI 与 Avalonia 应用后，可执行：

```bash
dotnet src/TsubasaSharp.App.Avalonia/bin/Release/net11.0/TsubasaSharp.App.Avalonia.dll
```

这是 Avalonia 12 预览外壳，默认简体中文和浅色主题。Windows 上做过部分启动与页面冒烟；macOS/Linux 桌面未验收。它没有 TUN 接管，也没有完整的引擎/连接明细。界面连接会话依赖本地 `socks5` CLI，启动前请在“节点与档案”创建或选择活动档案，并在仪表盘输入本机内存口令，或预先设置档案指定的环境变量口令。当前已提交协调器会在本地引擎就绪后按用户设置应用系统代理，并把捕获覆盖 HTTP/HTTPS 且有近期健康证据的状态才标为 `Running`；真实 OS 系统代理未实测，不能把该状态当成端到端保护证明。细节见[客户端界面](client-ui.md)与[配置](configuration.md)。

## 4. 今天的预览范围

| 项目 | 现在 | 现在不能做什么 |
|---|---|---|
| 解决方案构建与测试 | 可重复的 Release 构建与切片测试；已有证据数字是早于部分新提交的快照 | 不能据此声称完整 M6/M7、G12/G13/G14 或 v1.0 通过 |
| CLI 命令 | 已提交可用：`client`/`server`/`relay`/`socks5` 与只读的 `version`/`doctor`/`status` | 没有安装器、系统服务、已交付的 `setup`、升级或回滚；`doctor` 只在离线预检范围内有效，基线的 `status` 没有服务生产者；工作树中未提交的 setup/serve/share 预览未验收、不属可用命令；不是全局代理 |
| 共享客户端内核 | 严格 v1 本地档案、内存口令、有界日志；`6c93eb5` 的协调生命周期区分引擎就绪与受保护，`48d7033` 修正代理角色报告 | 没有真实 TUN、DNS 或规则接线，也没有完整逐连接视图；协调器只在假后端/ViewModel 测试中验证，真实 OS 捕获与恢复未实测 |
| 本地代理预览 | `socks5` 连到 `relay` 的临时 TSMS/1 流复用会话，提供一个无认证混合端口：SOCKS5 CONNECT 以及 HTTP CONNECT/absolute-form 明文 HTTP | HTTP 桥无真实浏览器或系统代理端到端验收；不是上游 streams 的线兼容实现；不支持 BIND/UDP ASSOCIATE、普通 HTTP keep-alive/升级；不能当作全局安全代理 |
| 分享与二维码库 | `TsubasaSharp.Share` 有版本化 URI/密码生成/去密导入导出；`TsubasaSharp.Qr`（`068704c`）有终端与 PNG 渲染库 | 已提交基线没有 UI/CLI 接线、扫码或自动保存；URI 含明文密码，去密导出不是加密备份；工作树中未提交的 `share` CLI 只是在研预览 |
| 系统代理 | 设置页/会话协调器有启用、停用、恢复接线与恢复账本；`48d7033` 源码报告混合引擎服务的全部角色，`6c93eb5` 在引擎就绪后应用并在停止/失败时恢复 | 真实操作系统行为未实测，只有假后端与 ViewModel 测试；不覆盖所有应用与 DNS |
| 移动端 | 源码中的 Android 外壳有 CI 模拟器冒烟记录；`5fa8d0a` 提交 VpnService 宿主、同意/前台通知与引擎接缝 | 未注册数据面引擎，源码设计为报告 `Blocked`/`EngineUnavailable` 且永不 `Running`；尚无已验收手机 VPN、真实设备、签名发布或可安装 APK |

## 5. 下一步

- 只想知道现在能安装什么：读[安装（当前仅从源码构建）](installation.md)。
- 要运行命令或排错：读 [CLI 命令参考](cli.md)与[故障排查](troubleshooting.md)。
- 关心隐私、流量能否真正被接管：读[安全与隐私](security-privacy.md)与 [TUN、DNS 与规则](tun-dns-rules.md)。
- 想核对测试或性能数字、文档检查结果：读[验证状态与证据阅读](verification.md)。

---

[简体中文](index.md) · [English](../en/index.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 切片证据](../dev/evidence/m6-m7-slices-zh.md)
