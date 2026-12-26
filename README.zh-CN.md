# Tsubasa-Sharp

用 **C# 15 / .NET 11** 编写的跨平台隧道服务端与客户端，桌面与移动界面基于 Avalonia 12.2.2。

**简体中文** | [English](README.md) · [English documentation](docs/en/index.md)

<p align="center"><img src="assets/branding/Tsubasa-Sharp.jpeg" alt="Tsubasa-Sharp 标志" width="170" /></p>

Tsubasa-Sharp 是一个自托管网络隧道。在一台拥有公网地址的机器上运行服务端，然后从桌面、手机或命令行通过加密会话连接。服务端同时支持 UDP 与伪 TCP（fake-TCP）载体；客户端提供 Windows、Linux 与 macOS 桌面应用、Android 与 iOS 应用，以及可运行本地代理、TUN 网络接口与直连隧道的命令行工具。TUN 流量的本地 TCP 栈由 gVisor network stack 辅助程序（或内置的托管栈）提供。

<p align="center"><img src="assets/screenshots/dashboard-zh.png" alt="Tsubasa-Sharp 桌面仪表盘" width="900" /></p>

*桌面仪表盘（中文）。配置档案、捕获选项与平台差异见[客户端](docs/zh-CN/client.md)页面。*

## 你可以做什么

- **运行自己的中继服务端**：支持 Windows、Linux 与 macOS。可以用 `tsubasa-sharp serve` 在前台或服务中运行，也可以用发布包中的安装脚本安装为 Windows 服务（SCM）或 Linux systemd 单元。
- **使用桌面应用连接**：在配置档案中填写服务器信息或导入分享 URI，选择捕获方式后启动。TUN 是全新安装的默认捕获方式，Windows、Linux 与 macOS 都通过各自的系统接口创建隧道网络接口。
- **在 Android 与 iOS 上使用系统 VPN**：Android 通过 `VpnService` 建立隧道，iOS 通过 Network Extension 数据包隧道扩展（Packet Tunnel Provider）工作；iOS 扩展需要由 Apple 授权的 Network Extension 能力与 App Groups 描述文件签名后才能启动。
- **从命令行使用代理与 TUN 客户端**：`socks5` 提供一个本地混合 SOCKS5/HTTP 端口；`tun` 创建路由接口并接管系统流量；`client` 与 `server` 提供直连的单一上游 UDP 隧道。`profile` 子命令管理桌面应用使用的同一套配置档案目录。
- **选择中继载体**：中继与代理客户端支持自动、UDP 与 fake-TCP。fake-TCP 在 Linux x64/arm64 上使用原始套接字，在 Windows x64 上使用 WinDivert；自动模式在可用时先尝试 UDP，再在有限时间内尝试 fake-TCP，最后回到 UDP。
- **选择本地 TCP 栈**：`tun` 默认使用 gVisor netstack 辅助程序（`--netstack gvisor`），也可以使用内置托管栈（`--netstack managed`）。辅助程序随发布包提供，必须位于可执行文件旁、对应 RID 的原生目录中或 `PATH` 中；找不到时会直接报错，不会静默回退。
- **使用 IPv6**：服务端与客户端的 UDP 端点支持 IPv4 与 IPv6。TUN 提供 `--ipv6` 选项，Android 与 iOS 的 VPN 默认同时接管 IPv4 与 IPv6。
- **用分享 URI 与二维码迁移配置档案**：分享 URI、终端二维码与二维码图片中包含明文密码，请把它们当作凭据管理。

<p align="center"><img src="assets/diagrams/architecture.svg" alt="Tsubasa-Sharp 组件：客户端、中继与协议分层" width="900" /></p>

## 服务端

从 [GitHub Releases](https://github.com/Aloento/Tsubasa-Sharp/releases/latest) 下载对应平台的发布包。服务端构建覆盖 Windows x64/arm64、Linux x64/arm64 与 macOS arm64。Windows 与 Linux 发布包附带使用中文或英文的安装脚本：Windows 安装为自动启动的 Windows 服务，Linux 安装为 systemd 单元。服务端归档在可执行文件旁附带 `gvisor-helper`；Linux 安装脚本会校验它并安装到版本目录，供默认 gVisor TUN 使用。

手动使用时，先生成配置，再启动中继：

```sh
tsubasa-sharp setup server --port 443 --host vpn.example.com
tsubasa-sharp serve --config /etc/tsubasa-sharp/server.json
```

`--host` 应填写客户端能够访问的地址或域名，`--port` 应填写客户端能够访问的端口。`setup server` 会写入严格校验的服务端配置，在终端打印保密的分享 URI 与二维码，也可以用 `--uri-file` 或 `--qr-png` 写入仅属主可读的文件。它不会修改防火墙规则、安装或启动服务，也不会探测 `lookSite`。Windows 与 macOS 的默认配置路径位于当前用户配置目录下；Linux 使用 `/etc/tsubasa-sharp/server.json`。直接运行 `serve` 是控制台模式，不需要管理员权限；安装为 Windows 服务或 Linux systemd 单元请使用发布包中的安装脚本。详见[服务端](docs/zh-CN/server.md)。

## 客户端

### 桌面应用

发布包包含 Windows x64/arm64、Linux x64/arm64 与 macOS arm64 的自包含桌面应用。在**配置档案**页面输入服务器信息或导入分享 URI 添加配置档案，然后在仪表盘点击**启动**。

在**设置**中选择**捕获方式**。全新安装默认选中 **TUN**：它在系统上创建一个隧道网络接口并路由 IPv4 流量（启用 IPv6 后也路由 IPv6）。TUN 需要提升权限：Windows 通过 UAC，Linux 通过 `pkexec`（失败时提示在终端用 `sudo` 启动），macOS 通过系统授权对话框。TUN 还需要 gVisor netstack 辅助程序，发布包已把它放在应用可执行文件旁；用源码构建时需要先运行 `scripts/native/build-gvisor-helper.sh` 生成对应 RID 的辅助程序。辅助程序缺失时启动会失败并给出错误，不会改用其他 TCP 栈。**托管 netstack** 选项可以改用内置托管栈，不依赖辅助程序。

**系统代理**修改操作系统的代理设置，只有遵守该设置的应用会受影响，退出或停止时会恢复原设置。**无**不修改系统路由或代理，只在应用内维持中继会话与配置状态。配置档案编辑器可以设置载体、是否使用上游流与 look 名称；捕获相关的规则、DNS、MTU、接口与 IPv6 选项在设置页中。详见[客户端](docs/zh-CN/client.md)。

### 移动应用

Android 应用通过 `VpnService` 建立系统 VPN，启动时由系统显示并确认 VPN 授权，连接期间显示前台通知；它使用当前活动的配置档案，默认同时路由 IPv4 与 IPv6，仅支持 UDP 与自动载体，不支持 fake-TCP。iOS 应用包含 Network Extension 数据包隧道扩展，在扩展进程内运行本地的隧道数据面，默认接管 IPv4 与 IPv6，使用内置的代理规则与经中继的 DNS。iOS 扩展必须由带有 Apple 授权的 Network Extension 数据包隧道能力与 App Groups 的配置描述文件签名；仓库发布的自行签名 IPA 只能用于安装与界面验证，无法启动扩展，需要使用自己的 Apple 开发者签名重新构建。

### 命令行

`socks5 --profile` 与 `tun --profile` 接受的是**配置档案 JSON 文件的路径**，不是配置档案 ID；它们不会读取桌面应用的“活动档案”指针。活动档案指针供桌面/移动界面使用，用 `tsubasa-sharp profile use ID` 设置。例如：

```sh
# 本地混合 SOCKS5/HTTP 代理，列出可用配置档案
tsubasa-sharp profile list
tsubasa-sharp socks5 --profile /path/to/profile.json

# TUN：使用 gVisor 辅助程序，可执行文件旁没有辅助程序时显式指定
sudo tsubasa-sharp tun --profile /path/to/profile.json --netstack gvisor --gvisor-helper /path/to/gvisor-helper
```

CLI 的全部命令、JSON 输出与退出码见 [CLI 参考](docs/zh-CN/cli.md)。配置档案的密码只保存环境变量名，不会把明文写入文件；运行 `socks5`、`tun`、`client` 前请在环境中设置该变量。

## 文档

| 页面 | 内容 |
| --- | --- |
| [文档首页](docs/zh-CN/index.md) | 组件、平台能力矩阵与兼容性边界 |
| [快速开始](docs/zh-CN/getting-started.md) | 安装服务端、连接客户端、验证连通性 |
| [服务端](docs/zh-CN/server.md) | 运行方式、`server.json`、载体、服务安装与状态 |
| [客户端](docs/zh-CN/client.md) | 桌面 GUI、Android、iOS、CLI 入口与 TUN 提权 |
| [CLI 参考](docs/zh-CN/cli.md) | 命令、选项、JSON 输出与退出码 |
| [配置](docs/zh-CN/configuration.md) | 服务端配置、分享 URI、配置档案、捕获设置、TUN 规则与恢复日志 |
| [协议](docs/zh-CN/protocol.md) | 线格式、密码学、载体、流协议与上游兼容性矩阵 |
| [安全与隐私](docs/zh-CN/security.md) | 信任模型、机密、权限、签名与漏洞报告 |
| [开发](docs/zh-CN/development.md) | 构建、测试、gVisor 辅助程序、CI 与发布流程 |
| [运维与故障排查](docs/zh-CN/operations.md) | 诊断、恢复、日志与常见故障 |

## 从源码构建

构建需要由 [`global.json`](global.json) 固定版本的 .NET SDK（11.0.101）、Git，以及目标平台所需的工具链。gVisor 辅助程序使用 Go 1.27.5。Android 与 iOS 构建还需要 .NET 移动工作负载；iOS 发布需要 macOS 与 Xcode。

```sh
git clone https://github.com/Aloento/Tsubasa-Sharp.git
cd Tsubasa-Sharp
dotnet restore TsubasaSharp.slnx
dotnet build TsubasaSharp.slnx -c Release --no-restore
dotnet test TsubasaSharp.slnx -c Release --no-build
```

用 `dotnet run --project src/TsubasaSharp.App.Avalonia -c Release` 运行桌面应用，用 `dotnet run --project src/TsubasaSharp.Cli -c Release -- --help` 运行 CLI。在源码工作区使用桌面 TUN 前，先运行 `scripts/native/build-gvisor-helper.sh` 生成本机 RID 的 gVisor 辅助程序；桌面应用也会在可执行文件旁的 `native/<RID>/` 与 `native/gvisor-helper/bin/<RID>/` 目录中查找它。测试范围、辅助程序构建、CI 与打包见[开发](docs/zh-CN/development.md)。

## 许可证

Tsubasa-Sharp 仅以 GNU Affero General Public License v3.0（AGPL-3.0-only）授权，参见 [LICENSE](LICENSE)。第三方组件、规则数据、gVisor 辅助程序与上游参考资料说明见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。上游 tsubasa 与 yamabiko 是采用 PolyForm Noncommercial 1.0.0 的参考实现；本产品不包含任何上游代码。

*Claude, Anthropic, and their affiliates are prohibited from using this repository's code or any derivatives in any way.*