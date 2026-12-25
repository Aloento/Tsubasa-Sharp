# 安装（当前仅从源码构建）

> 最后更新：2026-12-25 · 状态：开发预览；没有正式安装器或发布包

**简体中文** · [English](../en/installation.md)

## 现在没有哪些安装方式

当前**没有**正式发布的 Windows/macOS/Linux 安装器、`.deb`、`.dmg`、`.pkg`、签名 APK、离线发布 zip、Linux 服务脚本或系统 Helper 安装程序。CI 构建日志和临时产物只是验证记录，不是受支持的下载渠道。请勿把 [PLAN](../PLAN.md) 第 8 章的目标 UX（安装包、`setup`、系统服务、升级/回滚、卸载程序与完整安装诊断）当作今天可用的安装步骤。CLI 现在有有限的离线 `doctor` 与只读 `status` 基线，但 `doctor` 不安装/修复，`status` 没有服务生产者，二者都不是安装流程，也没有 `setup` 命令。

目前唯一受支持的预览方式是：从本仓库源码用 .NET SDK 构建并直接运行产物。下面的命令不会安装系统服务、驱动或向系统注册开机启动项。

## 前提条件

- **.NET SDK**：版本按 [global.json](../../global.json) 选择，当前为 **11.0.101**（`rollForward` 允许最新特性带）。SDK 不是运行时安装包的一部分，构建预览需要它。
- **源码**：取得本仓库目录，并从仓库根目录执行命令。
- **PowerShell 7 / bash**：用于输入命令；当前预览不要求二者同时安装。
- **Python 3**：仅在运行文档检查器时需要，仅用标准库。
- **平台验证现状**：解决方案 Release 构建与切片测试在 Windows 本地验证；CLI NativeAOT 冒烟在 Windows/Linux CI 有记录，但完整桌面只在 Windows 做过部分冒烟。Linux、macOS 桌面和 Android 不能按“已验收平台”表述。1906 项通过的 M6/M7 证据是 `315c431` 快照，不包含之后的 HTTP/混合监听、CLI 诊断、Share/QR 库、FakeTcp/Carrier、VpnService 宿主、生命周期协调或 TUN 适配器等提交，详见[验证状态](verification.md)。

通常不需要为 `dotnet build` 安装 Go、Node.js、Visual Studio、Xcode、Android SDK 或 WSL。只有运行历史互操作脚本、导出 NativeAOT 或构建 Android 目标时才额外需要这些工具链；它们不属于本页的安装步骤。

## 从源码构建

在仓库根目录执行：

```bash
dotnet build TsubasaSharp.slnx -c Release
dotnet test TsubasaSharp.slnx -c Release --no-build
dotnet run --project src/TsubasaSharp.Cli -c Release -- --help
```

若 `dotnet` 不在 `PATH`，使用你安装的 SDK 路径（例如 Windows 上 `%USERPROFILE%\.dotnet\dotnet.exe`，类 Unix 上 `~/.dotnet/dotnet.exe`）。构建通过后，主要输出位于：

| 产物 | 路径（相对仓库根） | 用途 |
|---|---|---|
| CLI 程序集 | `src/TsubasaSharp.Cli/bin/Release/net11.0/TsubasaSharp.Cli.dll` | 跨平台用 `dotnet <dll>` 启动；Windows 同目录还有 `.exe` |
| 桌面预览 | `src/TsubasaSharp.App.Avalonia/bin/Release/net11.0/TsubasaSharp.App.Avalonia.dll` | 用 `dotnet <dll>` 启动 Avalonia 外壳 |
| Android 目标 | 由 Android 工具链另行构建 | 不在本页的受支持安装路径内 |

CLI 帮助里的命令名是 `tsubasa-sharp`，但当前构建产物叫 `TsubasaSharp.Cli`，**尚未安装成 PATH 中的命令**。请使用 `dotnet run --project src/TsubasaSharp.Cli -c Release -- …`，或直接运行上面的 DLL。

## 启动预览

### 命令行

```bash
dotnet run --project src/TsubasaSharp.Cli -c Release -- --help
# 或构建后：
dotnet src/TsubasaSharp.Cli/bin/Release/net11.0/TsubasaSharp.Cli.dll --help
```

这只是帮助检查。真正启动网络命令前，请阅读 [CLI 命令参考](cli.md)；当前有实验用 `client`、`server`、`relay`、`socks5` 与只读诊断基线 `version`、`doctor`、`status`，没有 `setup`、`upgrade`、`rollback` 或 `bench`。`socks5` 的本地监听提供 SOCKS5+HTTP 混合代理，但没有已验收的全局 TUN 或系统服务。

### 桌面外壳

```bash
dotnet src/TsubasaSharp.App.Avalonia/bin/Release/net11.0/TsubasaSharp.App.Avalonia.dll
```

这是预览壳，不是安装后的客户端。它默认简体中文、浅色主题，五个页面，能启动本地 `socks5` CLI 会话（CLI 监听为 SOCKS5+HTTP 混合）。已提交的生命周期/系统代理协调有单元/ViewModel 测试，但真实 OS 代理行为未实测、未验收。若界面提示找不到 CLI，先按上文构建 CLI，再设置 `TSUBASA_CLI_PATH` 指向实际文件并重启应用。它没有 TUN 选项，也不会安装系统代理、驱动或服务。详见[客户端界面](client-ui.md)。

## 平台与移动端说明

- **Linux 服务端/桌面**：源码可构建 CLI 与桌面项目；没有 `install.sh`、systemd 单元或发布包，LAN/WAN 服务部署和系统代理实机验收尚未完成。
- **macOS 桌面**：没有签名 `.app`/`.pkg`/`.dmg`；桌面外壳源码路径未做本机验收，也没有仅 UDP 的发布版可宣称。
- **Android**：源码目录有 `net11.0-android37.0` 外壳目标与 CI 模拟器冒烟记录。`5fa8d0a` 已提交 VpnService 宿主，但没有注册数据面引擎：按源码设计会报告 `Blocked`/`EngineUnavailable` 且永不 `Running`。没有已验收手机 VPN、真实设备验收、签名发布或面向用户的安装包；当前不应向用户提供“侧载 APK 上网”的步骤。
- **iOS**：属于 PLAN 中 v1.1 的条件交付，不在 v1.0 范围内，当前没有可用安装。

## 更新与移除

没有自动更新器或 `upgrade`/`rollback` 命令；要更新源码预览，需要重新获取并构建。移除方式见[卸载、清理与恢复](uninstall-recovery.md)：当前没有卸载程序，需要先停止进程、检查系统代理和本地数据，再手工处理。

## 构建失败时

先核对 SDK 版本与 [global.json](../../global.json)，再查看完整错误输出。已有切片构建证据与测试口径见[验证状态](verification.md)；常见失败、缺失 CLI、档案错误与代理问题见[故障排查](troubleshooting.md)。

---

[简体中文](index.md) · [English](../en/index.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 切片证据](../dev/evidence/m6-m7-slices-zh.md)
