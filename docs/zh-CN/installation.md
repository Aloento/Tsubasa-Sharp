# 安装（当前仅从源码构建）

> 最后更新：2026-12-25 · 状态：开发预览；尚未发布正式安装器或发行包

**简体中文** · [English](../en/installation.md)

## 当前状态

**没有已发布**的 Windows/macOS 安装器、`.deb`、`.dmg`、`.pkg`、签名 APK、发行 zip 或受支持的下载渠道。CI 构建日志只是验证记录，不是下载。 [PLAN](../PLAN.md) 第 8 章的安装用户体验不是能力已可用的声明。

`fac46c2` 提交了两项打包改进：

- `packaging/linux/` 包含 Linux **服务端**打包切片：`build-release.sh`（NativeAOT 发布为 tar 包）、`install.sh`、加固的 `tsubasa-sharp.service`、`uninstall.sh` 与 `INSTALL.txt`。`scripts/ci/check-package.py` 静态检查该包。本环境没有在 Linux 上执行打包脚本或 NativeAOT 发布；未发布归档，校验和不是签名，也没有在真实 systemd 主机上执行服务安装。
- CLI 已有 `setup server`、`serve`、`share inspect/export/qr`、`version`、离线 `doctor` 和基于文件的 `status`；UI 可导入 share URI，并在密码仍在本次内存中时复制它。这些不构成安装器、look-site 探测、防火墙设置或服务管理器集成。见 [CLI 参考](cli.md)与[客户端界面](client-ui.md)。

## 源码前置条件

- **.NET SDK**：[global.json](../../global.json) 选定的版本，当前 **11.0.101**（`rollForward` 允许最新特性带）。
- **源码**：本仓库，命令在仓库根目录运行。
- **PowerShell 7 或 bash** 用来输入命令；**Python 3** 用于文档检查器。
- Go、Node.js、Android SDK、clang 与 zlib 头文件只用于特定实验、Android 目标或 Linux NativeAOT 打包。打包归档需要 .NET SDK、clang 和 zlib 开发头文件。
- **平台验证**：本地 Release 构建/测试在 Windows 上进行；CI 有 Windows/Linux CLI NativeAOT 冒烟记录与 Android 模拟器冒烟记录。这些不代表 Android 真机、真实 TUN 或真实操作系统系统代理已验收。1906 个 M6/M7 切片通过是 `315c431` 快照，不含后续提交；见[验证状态](verification.md)。

## 从源码构建

```bash
dotnet build TsubasaSharp.slnx -c Release
dotnet test TsubasaSharp.slnx -c Release --no-build
dotnet run --project src/TsubasaSharp.Cli -c Release -- --help
```

如果 `dotnet` 不在 `PATH`，使用 SDK 安装路径（例如 Windows 的 `%USERPROFILE%\.dotnet\dotnet.exe` 或 `~/.dotnet/dotnet.exe`）。产物：

| 产物 | 相对仓库根的路径 | 用途 |
|---|---|---|
| CLI | `src/TsubasaSharp.Cli/bin/Release/net11.0/TsubasaSharp.Cli.dll` | `dotnet <dll>`；旁边的 Windows `.exe` 也可用 |
| 桌面预览 | `src/TsubasaSharp.App.Avalonia/bin/Release/net11.0/TsubasaSharp.App.Avalonia.dll` | 用 `dotnet <dll>` 启动 Avalonia UI |
| Android | Android 工具链构建 | 已有宿主 VpnService 代码但未注册引擎工厂；不是可用的手机 VPN，也不是受支持的安装包 |

帮助里的名字是 `tsubasa-sharp`，但源码构建产物是 `TsubasaSharp.Cli`，**没有安装到 PATH**。用 `dotnet run --project src/TsubasaSharp.Cli -c Release -- …` 或上面的 DLL 调用。

## 启动预览

### 命令行

```bash
dotnet run --project src/TsubasaSharp.Cli -c Release -- --help
# 或使用已构建程序集：
dotnet src/TsubasaSharp.Cli/bin/Release/net11.0/TsubasaSharp.Cli.dll --help
```

帮助列出 `client`、`server`、`relay`、`socks5`、`version`、`doctor`、`status`、`setup server`、`serve`、`share inspect`、`share export`、`share qr`。运行网络命令前先读 [CLI 参考](cli.md)。已提交 CLI 没有 `upgrade`、`rollback`、`bench` 或 `tun` 命令，也没有顶层安装命令。`setup server` 示例见[快速开始](quick-start.md)；它创建配置和机密，不启动服务。

### 桌面壳

```bash
dotnet src/TsubasaSharp.App.Avalonia/bin/Release/net11.0/TsubasaSharp.App.Avalonia.dll
```

Avalonia 预览默认简体中文、Light 主题，有五个页面，可以导入 share URI/文件，也可以启动本地混合 SOCKS5+HTTP 的 `socks5 --profile … --control` 会话。它需要能找到的 CLI；必要时设 `TSUBASA_CLI_PATH` 指向构建的 CLI 文件并重启。系统代理是显式捕获选项，不会自动启用；真实操作系统启用/恢复与 Android 真机行为未验收。见[客户端界面](client-ui.md)。

## Linux 服务端打包切片（本环境未做 OS 验证）

`packaging/linux/INSTALL.txt` 说明预期的归档工作流。以下概括自已提交脚本与安装说明，**未经运行验证**：

- `build-release.sh` 为某个 Linux RID 构建自包含 NativeAOT 服务端 CLI 归档，需要带 .NET SDK、clang、zlib 开发头文件的 Linux 构建主机。`install.sh` 默认校验 `SHA256SUMS`，安装 `/usr/local/lib/tsubasa-sharp/tsubasa-sharp` 与 `/usr/local/bin/tsubasa-sharp` 符号链接，复制 `uninstall.sh`，安装 `/etc/systemd/system/tsubasa-sharp.service`，创建 root 所有的 `/etc/tsubasa-sharp`（0700），并运行 `systemctl daemon-reload`。它不启用/启动服务、不改防火墙，也不覆盖已有配置。
- unit 以 root 运行 `serve --config /etc/tsubasa-sharp/server.json --state-file /run/tsubasa-sharp/status.json`，能力集受限（仅 `CAP_NET_BIND_SERVICE`），并启用 `NoNewPrivileges`、`ProtectSystem=strict`、`MemoryDenyWriteExecute`（因此面向 NativeAOT，不适用于 CoreCLR/JIT 开发构建）。失败后每 5 秒重启。安装后由运维者运行 `setup server` 创建配置，再手工启用/启动 unit；见 `INSTALL.txt`。
- 已安装的 `uninstall.sh` 停止/禁用 unit 并移除安装文件，但默认保留 `/etc/tsubasa-sharp`；`--purge` 在服务未激活时移除默认配置目录。`--root DIR` 是测试前缀。没有真实 OS 执行、安装权限验收、look-site 探测、实时健康、升级或回滚。不存在已签名或已发布的归档。

## 移动端与 macOS

- **macOS 桌面**：这里只有源码构建壳；没有签名的 app bundle、Mac 验收或已发布构建。
- **Android**：源码有带同意/通知/TUN 生命周期与引擎接缝的 VpnService 宿主（`5fa8d0a`），并保护前台通知等 API 的 OS 版本分支（`b0dcf22`），但没有注册数据面引擎工厂。按源码设计会报告 `Blocked`/`EngineUnavailable`，永不进入 `Running`。没有可安装的已验收 VPN、真机 TUN 验收或签名发行；不要引导用户侧载 APK 后浏览。
- **iOS**：条件性 v1.1 范围，没有可安装内容。

## 更新与移除

没有自动更新器或 `upgrade`/`rollback` 命令。刷新源码预览需要取得新源码并重建。Linux unit 安装有上述脚本卸载器；源码检出和桌面数据需手工清理。见[卸载、清理与恢复](uninstall-recovery.md)。

## 构建失败

对照 [global.json](../../global.json) 检查 SDK 并阅读完整错误。非 Linux 主机或缺少 clang/zlib 的打包失败是预期情况。见[验证状态](verification.md)与[故障排查](troubleshooting.md)。

---

[简体中文](installation.md) · [English](../en/installation.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 切片证据](../dev/evidence/m6-m7-slices-zh.md)
