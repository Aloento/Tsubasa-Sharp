# 快速开始与预览范围

> 最后更新：2026-12-25 · 基线 `ae7c4c0` · 状态：开发预览；源码运行、有限的 Linux 安装包切片与 Release 工作流成功产出的 GitHub Actions 工件；已有一次隔离 Linux 真实 TUN 正常生命周期证据，但没有公开安装包或可用的 Android VPN

**简体中文** · [English](../en/quick-start.md)

## 这个快速开始能带你走到哪里

你可以从源码构建、运行诊断与测试、生成本地服务端配置、以前台方式运行 UDP relay、尝试有限的本地混合代理与桌面预览，并检查 share/QR 辅助命令。Windows/Linux 都有前台 `tun` 命令；Linux 在隔离 netns 中已有一次正常生命周期实跑（见 [TUN/DNS/规则](tun-dns-rules.md)），但这不等于可依赖的 VPN，也没有 UI TUN、Android 引擎、泄漏或崩溃恢复验收。**不要在主要网络上冒险测试 TUN**。Release 工作流在 `ae7c4c0` 已成功运行并产出 GitHub Actions 工件（见[安装](installation.md)），但 Windows/macOS 安装脚本未实跑，也没有 GitHub Release、公开下载或正式安装器；见[功能状态](index.md)与[已知限制](limitations-roadmap.md)。

## 1. 准备

- 使用 [global.json](../../global.json) 选定的 .NET SDK：**11.0.101**，允许在功能带内前滚。若 `dotnet` 不在 `PATH`，换成实际路径（例如 `~/.dotnet/dotnet.exe` 或 `%USERPROFILE%\.dotnet\dotnet.exe`）。
- 从仓库根目录开始。Python 3（仅标准库）用于文档与打包检查器。Go、Node.js、Android SDK、clang 与 zlib 头文件只在特定 harness、Android 或 Linux NativeAOT 打包时需要。

## 2. 构建并运行只读检查

在 bash 或 PowerShell 中，从仓库根目录执行：

```bash
dotnet build TsubasaSharp.slnx -c Release
dotnet test TsubasaSharp.slnx -c Release --no-build
python scripts/ci/check-docs.py
dotnet run --project src/TsubasaSharp.Cli -c Release -- --help
dotnet run --project src/TsubasaSharp.Cli -c Release -- version --json
dotnet run --project src/TsubasaSharp.Cli -c Release -- doctor
dotnet run --project src/TsubasaSharp.Cli -c Release -- status --json
```

当前 help 列出 UDP 转发 `client`/`server`、认证 relay 与本地混合 `socks5`、前台提权 `tun`，诊断 `version`/`--version`、`doctor`、`status`，服务端辅助 `setup server`、`serve`，分享命令 `share inspect|export|qr`，以及 rollout 命令 `upgrade`、`rollback`、`rollout status|recover|bootstrap`。其中部分需要运维提供的签名 manifest、受信任公钥或 OS 权限；出现在 help 里不代表验收通过。

- `version [--json]`：构建版本、提交、运行时形态/版本和 RID；不检查更新。
- `doctor`：仅离线预检（运行时/平台、可执行文件可读性、内嵌密码学自检；可选 profile 校验与临时本地绑定）。`complete` 恒为 false；服务、look-site、握手、监听健康、TUN、路由/DNS/代理残留与安装权限列在 `notRun`。它不是自动修复。
- `status`：读取 `serve` 写出的 `tsubasa-sharp.service-state` v1 文件。Linux 默认路径 `/run/tsubasa-sharp/status.json`；缺失文件得到 `stopped`/`state_file_missing`。确认 `running` 需要 30 秒内的新心跳加活跃 PID 且启动时间匹配。它不查询 systemd、不探测监听端口，也不证明可达性。前台源码运行时传 `--state-file PATH`。

当前记录（本地 Release，`5f1f659` 测试快照）为 **26 个测试项目、3124 通过、4 跳过（全部为显式 opt-in 的实机/E2E）、0 失败**；见[2026-12-25 进度证据](../dev/evidence/plan-progress-2026-12-25-zh.md)与[验证状态](verification.md)。这些结果没有关闭任何 v1.0 门槛；本次文档同步未重新运行 .NET 测试。

## 3. 生成本地服务端配置（不安装、不启动）

使用一个临时目录。`example.com` 与 `198.51.100.0/24` 是保留文档值；监听 `127.0.0.1` 仅本地可达并会给出警告：

```bash
dotnet run --project src/TsubasaSharp.Cli -c Release -- setup server --port 8443 --host example.com --listen 127.0.0.1:8443 --config ./server.json --uri-file ./share.uri
dotnet run --project src/TsubasaSharp.Cli -c Release -- share inspect --file ./share.uri --json
```

`setup server` 生成 32 字节随机分享密码，写入严格 `tsubasa-sharp.server.config` v1 文件和一个仅属主可读的 URI 文件，并报告 `started=false`、`serviceManaged=false`、`lookSiteChecked=false`。不传 `--uri-file` 时文本模式打印秘密 URI 和终端 QR；`--qr-png PATH` 写仅属主可读的秘密 PNG；`--json` 绝不包含 URI/密码/payload。已有文件除非 `--force` 否则拒绝覆盖。把 URI/PNG/配置当作凭据，别写入日志或提交。

以前台方式运行该配置的 UDP relay（Ctrl+C 停止）：

```bash
dotnet run --project src/TsubasaSharp.Cli -c Release -- serve --config ./server.json --state-file ./service-state.json
# 另一个终端：
dotnet run --project src/TsubasaSharp.Cli -c Release -- status --state-file ./service-state.json --json
```

`serve` 只在 UDP 监听绑定后才写 running 状态，每 5 秒刷新一次，在干净 Ctrl+C 时写 stopped。它不安装系统服务、不探测 look-site，也不管理 TUN。它只接受 relay 基线 `fecGeneration=16`、`fecRepairs=0`、`harq=false`、`reorder=false`；其他调优以 `E_SERVE_PROFILE_UNSUPPORTED` 拒绝。打包后的 Linux 布局见 `packaging/linux/INSTALL.txt` 的手动 `rollout bootstrap` 流程；这些脚本未在真实 Linux/systemd 实机验证。

## 4. 可选项：桌面预览与本地代理

```bash
dotnet src/TsubasaSharp.App.Avalonia/bin/Release/net11.0/TsubasaSharp.App.Avalonia.dll
```

Avalonia 12 外壳默认简体中文和 Light，共五个页面。没有活动 profile 时提供分享导入 CTA。**Share** 弹窗接受粘贴的 URI 或 UTF-8 文件；解码后的 profile 经严格校验并保存，ID 已存在时要求确认覆盖。密码只留在该进程内存中。密码仍在内存时，Dashboard 可把完整分享 URI 复制到剪贴板；UI 不显示/扫描 QR，也不保存分享文件。

启动会话会运行本地 `socks5 --profile ... --control`，在同一回环端口提供 SOCKS5 CONNECT 与有限 HTTP 代理。`EngineReady` 只表示本地引擎就绪。`Running` 需要显式系统代理捕获、覆盖 HTTP 与 HTTPS 角色以及新鲜的健康证据。Windows 后端只编程 HTTP/HTTPS；选择性 Windows 回环 HTTP 测试通过，但没有浏览器/HTTPS 端到端、Linux/macOS 实机验证或无泄漏保证。桌面 UI 没有 TUN 捕获，也不能配置 TUN/DNS/规则或执行更新；见[客户端 UI](client-ui.md)。

若想不用 UI 尝试本地 CLI 代理，使用 [CLI 示例](cli.md)里保留测试密码的两进程示例。只在回环地址监听：该监听器不认证客户端。

## 5. 预览范围概览

| 领域 | `ae7c4c0` 可用内容 | 不可用或未验收 |
|---|---|---|
| CLI | [CLI 参考](cli.md)列出的命令：UDP 转发、认证 relay/混合代理、`tun`、诊断、setup/serve/share、签名 `upgrade`/`rollback`/`rollout` | 没有顶层安装/setup 流程、`bench`、look-site 探测、自动改防火墙或自动更新 |
| 服务端 | 严格服务端配置、带心跳的前台 UDP relay、Linux 归档/安装/systemd/卸载脚本、签名 manifest rollout CLI | 没有真实 Linux/systemd 安装升级回滚证据、已发布签名归档，也没有由 `setup` 管理的守护进程 |
| 桌面/本地代理 | 五页 UI、分享导入/条件复制、混合 SOCKS5 + 有限 HTTP、显式系统代理捕获 | 没有 UI TUN/DNS/规则、扫码、浏览器/HTTPS/Linux/macOS 实际代理验收、认证、SOCKS5 UDP ASSOCIATE 或完整 HTTP 代理 |
| TUN/DNS/规则 | 提权前端 `tun --profile`；IPv4 TUN + OS 路由/DNS 所有权 + 恢复日志；经隔离 Linux netns 一次正常生命周期实跑；代理 UDP（能力 `0x108`）与末尾 `MATCH,DIRECT`（需平台 socket 保护） | 没有泄漏抓包、崩溃恢复、长稳、Windows Wintun/macOS/Android 实跑、性能验收、IPv6、ICMP、UI 集成；CLI 规则仍窄，DoH/DoT 与更广规则桥未接线 |
| Android | VpnService 主机与引擎接缝；Release 工作流已产出演示/自签 APK 工件 | 没有注册的生产引擎、UI 集成、真机验收或正式签名/商店包；按源码设计绝不报告 Running，APK 不是可工作的手机 VPN |
| 发布/更新 | Release 工作流在 `ae7c4c0` 成功运行，产出的 GitHub Actions 工件包括三平台 CLI/桌面包与 Android 签名演示 APK 等；工作流还定义 Windows/macOS 脚本与签名 manifest/update feed；更新库可校验签名 feed 并 HTTPS 暂存 | 没有 GitHub Release 或公开下载；Android 本次用临时自签演示密钥，无正式签名/公证/商店；更新未接 CLI/UI/Android，也不执行/解包/替换 |

## 下一步

- [安装](installation.md)：源码运行、各平台脚本/Release 工作流边界、Linux 安装包预览。
- [CLI 命令参考](cli.md)：语法、JSON、退出/错误码、TUN、rollout。
- [TUN、DNS 与规则](tun-dns-rules.md)：实跑证据、规则子集、代理 UDP 与 DNS 边界。
- [故障排查](troubleshooting.md)、[安全与隐私](security-privacy.md)、[卸载与恢复](uninstall-recovery.md)。
- [验证状态](verification.md)：计数、显式测试、门槛与复现。

---

[简体中文](quick-start.md) · [English](../en/quick-start.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [2026-12-25 进度证据](../dev/evidence/plan-progress-2026-12-25-zh.md) · [真实 TUN 实跑证据](../dev/evidence/live-tun-relay-2026-12-25-zh.md)
