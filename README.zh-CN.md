# Tsubasa-Sharp

**简体中文** | [English](README.md) · [英文文档](docs/en/index.md)

<p align="center"><img src="assets/branding/Tsubasa-Sharp.jpeg" alt="Tsubasa-Sharp 标志" width="170" /></p>

Tsubasa-Sharp 是一个用 **C# 15 / .NET 11** 编写的跨平台隧道服务端与客户端。它使用紧凑的 UDP 线协议、认证加密、可选的丢包恢复机制，以及把普通应用接入隧道的本地代理层。同一个仓库包含服务端、桌面 GUI、命令行工具与移动端构建。

<p align="center"><img src="assets/screenshots/dashboard-zh.png" alt="Tsubasa-Sharp 桌面仪表盘" width="900" /></p>

## 当前功能

- **隧道服务端**：支持 Linux x64/arm64 与 Windows x64/arm64，提供一键安装脚本、前台 `serve` 模式、状态报告，以及 Linux systemd 服务布局下的签名升级与回滚。
- **桌面客户端**：支持 Windows x64/arm64、Linux x64/arm64 与 macOS arm64。可以创建配置档案、导入或导出分享 URI、启动或停止本地引擎，也可以选择是否应用系统代理。
- **Android 客户端**：通用 APK，带真实的 VPN 服务隧道引擎；另有一个 **iOS 界面构建**，以自签名 IPA 形式提供，用于手动旁加载（尚无 iOS 隧道引擎）。
- **命令行客户端**：提供 SOCKS5 与 HTTP 代理监听、Linux/Windows TUN 模式、诊断、分享 URI 工具以及发布校验工具。
- **分享 URI 与二维码**：用于把配置档案迁移到另一台设备。URI 与二维码以明文包含配置档案密码，请把它们当作凭据保管。
- **UDP 上的隧道协议 v2**：Argon2id 派生的预共享密钥、X25519 密钥交换、HKDF-SHA256、AES-256-GCM、可选的外层 FEC 与 HARQ、可选的数据包重排以及可选混淆。
- **命令行上的路由感知 TUN**：经过哈希校验的本地规则数据包、fake-IP DNS、DoH/DoT 解析器、域名规则，以及尽力而为的代理 UDP。

<p align="center"><img src="assets/diagrams/architecture.svg" alt="Tsubasa-Sharp 组件架构" width="900" /></p>

## 下载

请从 [GitHub Releases](https://github.com/Aloento/Tsubasa-Sharp/releases) 获取构建产物。每次发布都包含校验和与各平台的归档包或安装脚本。下载按平台分组，请选择与你的操作系统和 CPU 匹配的版本。

### 服务端

- **Windows x64 与 arm64：** 下载服务端归档包或 Windows 服务端安装脚本（英文或简体中文）。安装脚本会把服务端配置为登录时启动的按用户后台计划任务；归档包还支持手动安装与前台运行。
- **Linux x64 与 arm64：** 下载服务端归档包或 Linux 服务端安装脚本（英文或简体中文）。脚本会安装服务端，启用并启动其 systemd 单元，并包含辅助命令。归档包中还包含更低层的 `install.sh`。
- **手动与基础设施部署：** 服务端归档包是自包含的，并包含 CLI 二进制。macOS arm64 只提供仅 CLI 的归档包，没有 systemd 或 launchd 后台设置。有关服务与计划任务设置、配置、升级与回滚，请参见[服务端](docs/zh-CN/server.md)。

### 客户端

- **Windows x64/arm64、Linux x64/arm64、macOS arm64：** 桌面 GUI 归档包与安装程序。桌面版本自包含，不需要单独安装 .NET 运行时。
- **Android：** 带可用 VPN 服务隧道客户端的通用 APK，可通过旁加载安装。首次启动时 Android 会请求 VPN 同意。此构建在本仓库的测试环境中尚未于真实硬件上验证；请在你的设备上验证。
- **iOS：** 仅包含共享界面的 ad-hoc 签名 IPA，用于手动旁加载与重新签名。它尚无 Network Extension 或隧道引擎，不是可用的 VPN 客户端，也不通过 App Store 分发。
- **CLI：** NativeAOT 命令行工具包含在 Windows 与 Linux 服务端归档包中，而 macOS arm64 仅以独立的 CLI 归档包分发。桌面应用、Android APK 与 CLI 是当前受支持的、可建立隧道的使用方式。

并非所有构建都使用商业证书签名：Windows 可能显示 SmartScreen 警告，macOS 构建为 ad-hoc 签名并可能被 Gatekeeper 拦截，Android/iOS 的签名密钥可能每次发布不同。安装前请校验校验和并阅读发布说明中的签名信息。没有自动的安装程序衔接；升级时请安装较新的发布版本。

## 快速开始

### 服务端

1. 在 [GitHub Releases](https://github.com/Aloento/Tsubasa-Sharp/releases) 中，选择适用于 Windows 或 Linux 的服务端安装脚本并按其提示操作（Linux 上使用 `sudo`）。它会安装服务端，并在 Linux 上配置 systemd 服务，在 Windows 上配置登录时启动的按用户后台计划任务；Windows 路径不会注册 Windows 服务。
2. 创建服务端配置与客户端分享材料。在手动 Linux 布局中，等效步骤如下：

   ```sh
   sudo tsubasa-sharp setup server --port 443 --host vpn.example.com
   sudo tsubasa-sharp rollout bootstrap --version <VERSION> --release-dir /usr/local/lib/tsubasa-sharp/releases/<VERSION>
   ```

   `setup server` 会写入仅所有者可读的配置，打印一个保密的分享 URI，也可以将其写入二维码图片。`rollout bootstrap` 会启动已安装的服务并等待其状态文件。安装脚本会替你完成这些后台配置。
3. 在客户端中导入分享 URI，或复制生成的配置并自行选择客户端设置。使用 `tsubasa-sharp status --json` 确认服务端报告了新鲜的心跳，并在 Linux 上检查 systemd 单元、在 Windows 上检查任务计划程序。

用于本地测试的最小前台服务端：

```sh
tsubasa-sharp setup server --port 443 --host 127.0.0.1 --config server.json
tsubasa-sharp serve --config server.json
```

`serve` 响应客户端握手并转发中继流与 UDP；它本身不是通用的 SOCKS 服务器。

### 客户端

1. 安装桌面客户端，或打开提供的归档包，并启动 `TsubasaSharp.App.Avalonia`。
2. 在 Profiles（配置档案）页面中导入分享 URI，或输入服务器地址、端口与密码。密码也可以通过环境变量提供，而不必保存到配置档案文件；配置档案本身不包含机密。
3. 如果提示，请先设置连接口令，然后在仪表盘按下 **Start（启动）**。默认情况下引擎只在本地监听。如果希望遵守系统代理设置的应用通过本地混合代理发送 HTTP/HTTPS 流量，请先在**设置**中点击**启用系统代理**（也可以在会话运行期间启用）。桌面 GUI 不提供 TUN 捕获；TUN 数据通路目前只能通过 CLI 使用。
4. 使用 `tsubasa-sharp version` 与 `tsubasa-sharp doctor` 诊断本地安装。`doctor` 是离线预检，不会测试远程服务器。

通过本地代理建立 CLI 隧道：

```sh
export TSUBASA_PASSWORD='your-password'
tsubasa-sharp socks5 --profile ~/.config/tsubasa-sharp/my.profile.json --listen 127.0.0.1:1080
```

然后把 SOCKS5/HTTP 客户端指向 `127.0.0.1:1080`。该监听器仅面向本机回环使用，本身没有身份验证。

## 从源码构建

依赖项：[`global.json`](global.json) 所固定的 .NET SDK（11.0.101）、Git，以及目标平台所需的工具链。在 Linux 上发布 NativeAOT 需要 C 编译器。Android/iOS 发布还需要 .NET Android/iOS 工作负载。

```sh
git clone https://github.com/Aloento/Tsubasa-Sharp.git
cd Tsubasa-Sharp
dotnet build TsubasaSharp.slnx -c Release
dotnet test TsubasaSharp.slnx -c Release --no-build
```

使用 `dotnet run --project src/TsubasaSharp.App.Avalonia -c Release` 从源码运行桌面应用。使用 `dotnet run --project src/TsubasaSharp.Cli -c Release -- --help` 运行 CLI。测试、打包与发布的详细信息请参见[开发](docs/zh-CN/development.md)。

## 文档

| 页面 | 内容 |
| --- | --- |
| [文档首页](docs/zh-CN/index.md) | 文档地图与平台支持 |
| [快速开始](docs/zh-CN/getting-started.md) | 安装、首次连接与验证 |
| [服务端](docs/zh-CN/server.md) | 服务端安装脚本、手动设置、服务、升级与回滚 |
| [客户端](docs/zh-CN/client.md) | 桌面、Android、iOS 与 CLI 客户端操作 |
| [CLI 参考](docs/zh-CN/cli.md) | 命令、选项、退出码 |
| [配置](docs/zh-CN/configuration.md) | 服务端配置、客户端配置档案、分享 URI、TUN 规则 |
| [协议](docs/zh-CN/protocol.md) | 线协议、密码学、FEC/HARQ、流与载体 |
| [安全与隐私](docs/zh-CN/security.md) | 威胁模型、机密处理、限制 |
| [开发](docs/zh-CN/development.md) | 构建、测试、检查、发布流程 |
| [运维与故障排查](docs/zh-CN/operations.md) | 诊断、服务恢复、卸载、常见问题 |

## 贡献与安全

欢迎通过聚焦具体问题的 issue 与 pull request 参与贡献。协议改动请保持与已记录的 v2 行为兼容，并为可观察的协议或 CLI 行为补充测试。请不要提交机密、生成的密钥或发布签名材料。安全问题请私下联系维护者；信任模型与报告方式请参见[安全与隐私](docs/zh-CN/security.md)。

### 项目范围

Tsubasa-Sharp 仍在积极开发中。UDP 中继、CLI 代理、TUN 命令、桌面版本与安装脚本均可使用，但并非每个库能力都已接入每个前端。具体而言，Android 客户端有 VPN 服务引擎，但尚未在此于真实硬件上验证；iOS IPA 则仅包含共享界面，尚无隧道引擎。Fake-TCP 与自动载体选择并不在正式 CLI 数据通路中；仿形流量整形与填充属于库层研究，而非运行时功能；桌面设置不提供 TUN 捕获；`serve` 会拒绝中继基线之外的服务端配置；更新检查器只做校验与暂存下载。有关这些边界的详细说明，请参见[协议](docs/zh-CN/protocol.md)与[客户端](docs/zh-CN/client.md)页面。

## 许可证

Tsubasa-Sharp 以 GNU Affero General Public License v3.0 only（AGPL-3.0-only）授权。请参见 [LICENSE](LICENSE)。第三方组件、规则数据与参考资料列于 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。

*Claude, Anthropic, and their affiliates are prohibited from using this repository's code or any derivatives in any way.*
