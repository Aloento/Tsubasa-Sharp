# 快速开始与预览范围

> 最后更新：2026-12-25 · 基线 `c2a23b1` · 状态：开发预览；源码运行与有限的 Linux 安装包/rollout 切片；没有公开发布安装器、已验收的特权 TUN 或可用的 Android VPN

**简体中文** · [English](../en/quick-start.md)

## 这个快速开始能带你走到哪里

你可以从源码构建、运行诊断与测试、生成本地服务端配置、以前台方式运行 UDP relay、尝试有限的本地混合代理与桌面预览，并检查 share/QR 辅助命令。Linux 上已有一个已提交的打包切片，加入服务端安装器/systemd 单元和签名 rollout 命令，但只经过静态/辅助函数检查，未做真实安装或升级。Windows/Linux 已有前台 `tun` 命令，需要管理员/root 权限，但本检出从未对真实 TUN 实跑；不要在主要网络上尝试，也不要把它当作可依赖的 VPN。见[功能状态](index.md)与[已知限制](limitations-roadmap.md)。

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

已提交的 help 列出网络/UDP 命令 `client`、`server`、`relay`、`socks5`，前台 `tun`，诊断 `version`/`--version`、`doctor`、`status`，服务端辅助 `setup server`、`serve`，分享命令 `share inspect|export|qr`，以及 rollout 命令 `upgrade`、`rollback`、`rollout status|recover|bootstrap`。其中部分命令需要运维提供的签名 manifest、受信任公钥或 OS 权限；出现在 help 里不代表验收通过。

- `version [--json]`：构建版本、提交、运行时形态/版本和 RID；不检查更新。
- `doctor`：仅离线预检（运行时/平台、可执行文件可读性、内嵌密码学自检；可选 profile 校验与临时本地绑定）。退出 0 表示所有已执行检查通过，1 表示某项已执行检查失败，2 表示用法错误。`complete` 恒为 false；服务、look-site、握手、监听健康、TUN、路由/DNS/代理残留与安装权限列在 `notRun`。
- `status`：读取 `serve` 写出的 `tsubasa-sharp.service-state` v1 文件。Linux 默认路径 `/run/tsubasa-sharp/status.json`；缺失文件得到 `stopped`/`state_file_missing`。确认 `running` 需要 30 秒内的新心跳加活跃 PID 且启动时间匹配。它不查询 systemd、不探测监听端口，也不证明可达性。前台源码运行时传 `--state-file PATH`。

当前证据记录本地 Release **25 个测试项目共 2951 通过、4 跳过（全部为显式 opt-in 的实机/E2E）、0 失败**；见[2026-12-25 进度证据](../dev/evidence/plan-progress-2026-12-25-zh.md)与[验证状态](verification.md)。这些结果没有关闭任何 v1.0 门槛。

## 3. 生成本地服务端配置（不安装、不启动）

使用一个临时目录。`example.com` 与 `198.51.100.0/24` 是保留文档值；监听 `127.0.0.1` 仅本地可达并会给出警告：

```bash
dotnet run --project src/TsubasaSharp.Cli -c Release -- setup server --port 8443 --host example.com --listen 127.0.0.1:8443 --config ./server.json --uri-file ./share.uri
dotnet run --project src/TsubasaSharp.Cli -c Release -- share inspect --file ./share.uri --json
```

`setup server` 生成 32 字节随机分享密码，写入严格 `tsubasa-sharp.server.config` v1 文件和一个仅属主可读的 URI 文件，并报告 `started=false`、`serviceManaged=false`、`lookSiteChecked=false`。不传 `--uri-file` 时，文本模式打印秘密 URI 和终端 QR；`--qr-png PATH` 写入仅属主可读的秘密 PNG；`--json` 绝不包含 URI/密码/payload。已有文件除非 `--force` 否则拒绝覆盖。把 URI/PNG/配置当作凭据，别写入日志或提交。

以前台方式运行该配置的 UDP relay（Ctrl+C 停止）：

```bash
dotnet run --project src/TsubasaSharp.Cli -c Release -- serve --config ./server.json --state-file ./service-state.json
# 另一个终端：
dotnet run --project src/TsubasaSharp.Cli -c Release -- status --state-file ./service-state.json --json
```

`serve` 只在 UDP 监听绑定后才写 running 状态，每 5 秒刷新一次，在干净 Ctrl+C 时写 stopped。它不安装系统服务、不探测 look-site，也不管理 TUN。它只接受 relay 基线 `fecGeneration=16`、`fecRepairs=0`、`harq=false`、`reorder=false`；其他调优以 `E_SERVE_PROFILE_UNSUPPORTED` 拒绝，而不是静默忽略。打包后的 Linux 布局见 `packaging/linux/INSTALL.txt` 的独立“安装后手动 rollout bootstrap”流程；这些脚本未在本环境实机验证。

## 4. 可选项：桌面预览与本地代理

```bash
dotnet src/TsubasaSharp.App.Avalonia/bin/Release/net11.0/TsubasaSharp.App.Avalonia.dll
```

Avalonia 12 外壳默认简体中文和 Light，共五个页面。第一次没有活动 profile 时提供分享导入 CTA。**Share** 弹窗接受粘贴的 URI 或 UTF-8 文件；解码后的 profile 经严格校验并保存，ID 已存在时要求确认覆盖。密码只留在该进程内存中。密码仍在内存时，Dashboard 可把完整分享 URI 复制到剪贴板；UI 不显示/扫描 QR，也不保存分享文件。

启动会话会运行本地 `socks5 --profile ... --control`，在一个回环端口提供 SOCKS5 与有限 HTTP。`EngineReady` 只表示本地引擎就绪。`Running` 需要显式系统代理捕获、覆盖 HTTP 与 HTTPS 角色以及新鲜的引擎健康证据（报告 relay 活性时用其活性，否则用新鲜的 stats 回退）。Windows 后端只编程 HTTP/HTTPS；显式启用的 Windows 回环 HTTP 测试通过，但没有浏览器/HTTPS 端到端、Linux/macOS 实机验证或无泄漏保证。桌面 UI 没有 TUN 捕获。见[客户端 UI](client-ui.md)。

若想不用 UI 尝试本地 CLI 代理，使用 [CLI 示例](cli.md)里保留测试密码的两进程示例。只在回环地址监听：该监听器不认证客户端。

## 5. 预览范围概览

| 领域 | 已提交 `c2a23b1` 可用内容 | 不可用或未验收 |
|---|---|---|
| CLI | [CLI 参考](cli.md)列出的全部命令：UDP 转发、混合 relay/代理、`tun`、诊断、setup/serve/share、签名 `upgrade`/`rollback`/`rollout` | 没有顶层安装/setup 流程、`bench`、look-site 探测、自动改防火墙或自动更新 |
| 服务端 | 严格服务端配置、带心跳的前台 UDP relay、Linux 归档/安装/systemd/卸载脚本、签名 manifest rollout CLI | 没有真实 Linux/systemd 安装升级回滚证据、已发布签名归档，也没有由 `setup` 管理的守护进程 |
| 桌面/本地代理 | 五页 UI、分享导入/条件复制、混合 SOCKS5 + 有限 HTTP、显式系统代理捕获 | 没有 UI TUN/DNS/规则、扫码、浏览器/HTTPS/Linux/macOS 实际代理验收、认证、SOCKS5 UDP 或完整 HTTP 代理 |
| TUN/DNS/规则 | 提权前端 `tun --profile`；IPv4 TUN + OS 路由/DNS 所有权 + 恢复日志；只转发 TCP（经 relay）；受限 PROXY/REJECT 规则子集与 fake-IP 策略 | 本环境无真实特权 TUN 实跑；没有代理 UDP、DoH/DoT、完整规则类型/数据集、IPv6、崩溃恢复守护、UI 集成或泄漏测试 |
| Android | VpnService 主机与引擎接缝 | 没有注册的生产引擎、UI 集成、真机验收或签名 APK；按源码设计绝不报告 Running |

## 下一步

- [安装](installation.md)：源码运行、Linux 安装包预览、签名 rollout 边界。
- [CLI 命令参考](cli.md)：语法、JSON、退出/错误码、TUN、rollout。
- [故障排查](troubleshooting.md)、[安全与隐私](security-privacy.md)、[卸载与恢复](uninstall-recovery.md)。
- [验证状态](verification.md)：计数、显式测试、门槛与复现。

---

[简体中文](quick-start.md) · [English](../en/quick-start.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [2026-12-25 进度证据](../dev/evidence/plan-progress-2026-12-25-zh.md)
