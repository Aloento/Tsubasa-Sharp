# Tsubasa-Sharp

用 **C# 15 / .NET 11** 编写的跨平台隧道服务端与客户端，桌面与移动界面基于 Avalonia 12.2.2。

**简体中文** | [English](README.md) · [English documentation](docs/en/index.md)

<p align="center"><img src="assets/branding/Tsubasa-Sharp.jpeg" alt="Tsubasa-Sharp 标志" width="170" /></p>

Tsubasa-Sharp 是一个自托管网络隧道。在一台拥有公网地址的机器上运行服务端，然后从桌面、手机或命令行通过加密会话连接。仓库提供 Windows、Linux 与 macOS 的桌面应用，Android 与 iOS 应用，以及用于运行本地代理和 TUN 网络接口的命令行客户端。

<p align="center"><img src="assets/screenshots/dashboard-zh.png" alt="Tsubasa-Sharp 桌面仪表盘" width="900" /></p>

*桌面仪表盘（中文）。当前设置与捕获选项见[客户端](docs/zh-CN/client.md#desktop-gui)页面。*

## 你可以做什么

- **运行自己的中继服务端**：支持 Windows、Linux 与 macOS。可以用 `serve` 在前台启动，也可以从发布归档安装 Windows 计划任务或 Linux systemd 单元。
- **使用桌面应用连接**：创建或导入配置档案，启动会话，并选择流量的捕获方式：TUN、系统代理或无。
- **从命令行使用代理与 TUN 客户端**：`socks5` 提供一个本地混合 SOCKS5/HTTP 端口，`tun` 在 Windows 与 Linux 上创建路由接口，`client` 提供简单的单一上游 UDP 隧道。
- **选择中继载体**：中继与代理客户端支持默认的自动模式、UDP，以及在 Linux x64/arm64 上可用的 fake-TCP。服务端 `serve` 可以在同一端口同时监听 UDP 与 fake-TCP。
- **连接 IPv6 端点**：服务端与客户端监听器接受双栈通配地址与 IPv6 字面量。TUN 客户端提供可选的 IPv6 模式。
- **用分享 URI 与二维码迁移配置档案**：URI 与二维码图片中包含明文密码，请把它们当作凭据管理。

<p align="center"><img src="assets/diagrams/architecture.svg" alt="Tsubasa-Sharp 组件：客户端、中继与协议分层" width="900" /></p>

## 服务端

从 [GitHub Releases](https://github.com/Aloento/Tsubasa-Sharp/releases/latest) 下载对应平台的发布包。服务端构建覆盖 Windows x64/arm64、Linux x64/arm64 与 macOS arm64。发布提供英文与简体中文的 Windows、Linux 一键安装脚本；Linux 安装为 systemd 服务，Windows 安装为登录时启动的按用户计划任务。Windows 计划任务不是 Windows SCM 服务。

手动安装时，先生成配置再启动中继：

```sh
tsubasa-sharp setup server --port 443 --host vpn.example.com
tsubasa-sharp serve --config /etc/tsubasa-sharp/server.json
```

请使用客户端能够访问的地址与端口。`setup server` 会写入服务端配置，打印保密的分享 URI 与终端二维码，也可以把它们写入文件。它不修改防火墙规则，也不启动服务。Windows 与 macOS 的默认配置路径位于当前用户配置目录下；Linux 使用 `/etc/tsubasa-sharp/server.json`。安装、传输载体选择、升级与回滚见[服务端](docs/zh-CN/server.md)。

## 客户端

### 桌面应用

发布包含 Windows x64/arm64、Linux x64/arm64 与 macOS arm64 的自包含桌面应用。在**配置档案**页输入服务器信息或导入分享 URI 添加配置档案，然后在仪表盘按**启动**。

在**设置**中选择**捕获方式**。在 Windows 与 Linux 上，全新安装默认选中 **TUN**：它通过本地接口路由整个系统的流量。TUN 需要以管理员权限运行应用；权限不足时按启动，应用会报告问题并提供**以管理员身份重启**。在 Windows 上 TUN 还需要 Wintun：一个已存在的适配器，以及加载路径中兼容的 `wintun.dll`；本项目不捆绑 Wintun 或驱动安装程序。macOS 没有 TUN 宿主实现：全新安装默认使用**系统代理**，设置页会隐藏 TUN 选项并给出说明，旧的 TUN 选择会归一化为系统代理。**系统代理**修改操作系统代理设置，只有遵守该设置的应用会受影响。**无**保持本地引擎运行，不修改系统路由。

TUN 捕获默认使用 gVisor netstack TCP 辅助程序，受管 netstack 回退需要显式启用。设置页还会保存 IPv6、规则文件路径与 DNS 设置：UDP、DoH 或 DoT，以及对应端点、可选的引导 IPv4 地址与 TLS 服务器名。它没有暴露全部 CLI 选项，包括明文 TCP DNS、自定义 DoT 端口、规则清单、适配器创建与其它高级 TUN 选项。系统代理或 TUN 都不是 kill switch。确切范围与要求见[客户端](docs/zh-CN/client.md#capture-modes)。

### Android 与 iOS

- **Android**：通用 APK 包含真正的 `VpnService` 隧道引擎，启动会话时请求 VPN 授权。通过侧载安装。它不通过 Google Play 分发，并且本项目的 VPN 路径尚未在实体硬件上验证；请在你的设备上自行确认。
- **iOS**：应用内嵌 Network Extension packet-tunnel provider。随发布提供的 IPA 为 ad-hoc 签名，在零售设备上无法激活该扩展。要使用隧道，必须使用付费 Apple Developer 团队、App ID、描述文件以及带有 Network Extensions 与 App Groups 能力的 entitlement 同时重新签名应用和内嵌扩展。没有这些签名时，只有配置档案管理与查看可用。本项目不通过任何应用商店分发这两个应用，iOS 扩展也未在设备上运行时验证。

### 命令行

NativeAOT 的 `tsubasa-sharp` CLI 随桌面与服务端归档提供。它可以运行混合本地代理、直接 UDP 隧道或由 TUN 管理的会话：

```sh
export TSUBASA_PASSWORD='your-password'
tsubasa-sharp socks5 --profile /path/to/profile.json --listen 127.0.0.1:1080
```

将 SOCKS5 或 HTTP 代理客户端指向 `127.0.0.1:1080`。该监听器自身没有认证，请只绑定回环地址。`relay` 与 `socks5` 接受 `--carrier auto|udp|fake-tcp`，配置档案命令（`tsubasa-sharp profile list`、`show`、`use`、`import`、`export`）管理已保存的客户端配置档案。fake-TCP 需要 Linux x64/arm64 的 raw socket 与 RST 抑制。详见 [CLI 参考](docs/zh-CN/cli.md)。

## 平台与当前限制

| 组件 | 提供的构建 | 说明 |
| --- | --- | --- |
| 服务端 | Windows x64/arm64、Linux x64/arm64、macOS arm64 | `serve` 中继；Windows 与 Linux 提供服务打包 |
| 桌面 GUI | Windows x64/arm64、Linux x64/arm64、macOS arm64 | Windows/Linux 支持 TUN 捕获；macOS 没有 TUN 宿主 |
| Android | 通用 APK，arm64-v8a 与 x86_64 | VpnService 引擎；未在实体硬件上验证 |
| iOS | ad-hoc 签名的 arm64 IPA | 包含 packet-tunnel 扩展；需要付费团队重新签名，未做运行时验证 |
| fake-TCP 载体 | 仅 Linux x64/arm64 | raw socket 加 iptables/nftables RST 抑制；需要相应权限 |
| TUN 辅助程序 | Windows 与 Linux x64/arm64，外加 macOS 辅助程序构建 | 默认使用 gVisor 辅助程序；macOS 桌面应用不能运行 TUN |

- 当两端使用相同设置时，基础 v2 UDP 会话可以与上游 tsubasa 互通。这不是完整的上游兼容性：后量子密钥交换、自适应 FEC 切换、上游流协议、多路径与上游 TUN 行为都没有在发布数据路径中实现。详见[协议](docs/zh-CN/protocol.md#upstream-compatibility)。
- 载体之间不支持在线迁移，中继也没有 TCP/TLS 回退。自动载体选择依据观察到的握手结果，而不是对审查环境的测量。
- 仓库不发布用于生产的更新信任锚。更新通过下载新的发布包完成。桌面**设置 → 更新**可检查最新官方已签名发布更新源（或环境变量指定的覆盖源），暂存经校验的桌面归档，并显示归档的本机路径与**打开所在文件夹**操作；CLI 在显式提供更新源时也可以校验并暂存产物。两条路径都不会安装或执行下载，移动构建没有更新界面。
- 除非配置了发布签名机密，默认发布包使用每次运行临时生成的演示密钥签名。请使用发布公钥与校验和核验下载内容；演示密钥签名只证明本次发布内部一致，不证明发布者身份。

## 文档

| 页面 | 内容 |
| --- | --- |
| [文档首页](docs/zh-CN/index.md) | 概述与文档地图 |
| [快速开始](docs/zh-CN/getting-started.md) | 安装服务端、完成首次连接并验证 |
| [服务端](docs/zh-CN/server.md) | 安装脚本、配置、传输载体、服务、升级与回滚 |
| [客户端](docs/zh-CN/client.md) | 桌面捕获模式、移动端构建、CLI 隧道与签名限制 |
| [CLI 参考](docs/zh-CN/cli.md) | 命令、选项、JSON 输出与退出码 |
| [配置](docs/zh-CN/configuration.md) | 服务端配置、分享 URI、配置档案、捕获设置、TUN 规则与恢复日志 |
| [协议](docs/zh-CN/protocol.md) | 线格式、密码学、载体、流协议与上游兼容性 |
| [安全与隐私](docs/zh-CN/security.md) | 信任模型、机密、权限与漏洞报告 |
| [开发](docs/zh-CN/development.md) | 构建、测试、gVisor 辅助程序、CI 与发布流程 |
| [运维与故障排查](docs/zh-CN/operations.md) | 诊断、恢复、日志与常见故障 |

## 从源码构建

构建需要由 [`global.json`](global.json) 固定版本的 .NET SDK（11.0.101）、Git，以及目标平台所需的工具链。gVisor 辅助程序使用 Go 1.27.5。Android 与 iOS 构建还需要 .NET 移动工作负载；iOS 发布需要 macOS 与 Xcode。

```sh
git clone https://github.com/Aloento/Tsubasa-Sharp.git
cd Tsubasa-Sharp
dotnet build TsubasaSharp.slnx -c Release
dotnet test TsubasaSharp.slnx -c Release --no-build
```

用 `dotnet run --project src/TsubasaSharp.App.Avalonia -c Release` 运行桌面应用，用 `dotnet run --project src/TsubasaSharp.Cli -c Release -- --help` 运行 CLI。测试范围、辅助程序构建、CI 与打包见[开发](docs/zh-CN/development.md)。

## 许可证

Tsubasa-Sharp 仅以 GNU Affero General Public License v3.0（AGPL-3.0-only）授权，参见 [LICENSE](LICENSE)。第三方组件、规则数据、gVisor 辅助程序与上游参考资料说明见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。上游 tsubasa 与 yamabiko 是采用 PolyForm Noncommercial 1.0.0 的参考实现；本产品不包含任何上游代码。

*Claude, Anthropic, and their affiliates are prohibited from using this repository's code or any derivatives in any way.*
