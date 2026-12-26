# Tsubasa-Sharp

用 **C# 15 / .NET 11** 编写的跨平台隧道服务端与客户端，桌面与移动界面基于 Avalonia 12.2.2。

**简体中文** | [English](README.md) · [English documentation](docs/en/index.md)

<p align="center"><img src="assets/branding/Tsubasa-Sharp.jpeg" alt="Tsubasa-Sharp 标志" width="170" /></p>

Tsubasa-Sharp 是一个自托管网络隧道。在一台拥有公网地址的机器上运行服务端，然后从桌面、手机或命令行通过加密会话连接。服务端同时支持 UDP 与伪 TCP（fake-TCP）载体；客户端提供 Windows、Linux 与 macOS 桌面应用、Android 与 iOS 应用，以及可运行本地代理、TUN 网络接口与直连隧道的命令行工具。TUN 流量的本地 TCP 栈由 gVisor network stack 辅助程序（或内置的托管栈）提供。

## 安装

复制下面对应平台的命令即可安装。桌面脚本按当前用户安装，不需要管理员权限；服务端脚本会按平台安装服务或当前用户 CLI。发布共 48 个资产，根目录的一键入口解析最新稳定版（非预发布）发布资产，先校验 `SHA256SUMS`，再运行归档中经校验的安装器。Windows 服务端脚本需要已提升权限的 PowerShell；Linux 使用 systemd；macOS 服务端 CLI 按当前用户安装，不注册 launchd 守护进程。

### 桌面应用

Windows（PowerShell）：

```powershell
irm https://github.com/Aloento/Tsubasa-Sharp/releases/latest/download/install.ps1 | iex
```

Linux：

```sh
curl -fsSL https://github.com/Aloento/Tsubasa-Sharp/releases/latest/download/install.sh | bash
```

macOS：

```sh
curl -fsSL https://github.com/Aloento/Tsubasa-Sharp/releases/latest/download/install.zsh | zsh
```

也可以从 [GitHub Releases](https://github.com/Aloento/Tsubasa-Sharp/releases/latest) 手动下载桌面发布包：Windows x64/arm64、Linux x64/arm64 与 macOS arm64。

### 服务端

Windows（已提升权限的 PowerShell）：

```powershell
irm https://github.com/Aloento/Tsubasa-Sharp/releases/latest/download/install-server-en.ps1 | iex
```

Linux：

```sh
curl -fsSL https://github.com/Aloento/Tsubasa-Sharp/releases/latest/download/install-server-en.sh | sudo bash
```

macOS（Apple silicon，当前用户 CLI）：

```sh
curl -fsSL https://github.com/Aloento/Tsubasa-Sharp/releases/latest/download/install-server.zsh | zsh
```

macOS 服务端脚本把 CLI 与配置安装到当前用户目录，打印在前台运行的 `serve` 命令；它不需要 `sudo`。Windows 的本地化 `-zh-CN` 服务端包装脚本应作为下载后的文件运行；直接通过 `irm | iex` 执行时请使用上面的英文包装脚本。Linux 的本地化包装器 `install-server-zh-CN.sh` 仍可作为下载文件运行。

需要固定版本时，在下载命令前设置 `TSUBASA_VERSION`（下面的 `0.4.0` 可换为目标版本）。PowerShell 使用 `$env:TSUBASA_VERSION = '0.4.0'`；bash 或 zsh 使用例如 `curl -fsSL .../install.sh | TSUBASA_VERSION=0.4.0 bash`；`sudo` 场景使用 `curl -fsSL .../install-server-en.sh | sudo env TSUBASA_VERSION=0.4.0 bash`。

## 界面预览

<p align="center"><img src="assets/screenshots/dashboard-zh.png" alt="Tsubasa-Sharp 桌面仪表盘" width="900" /></p>
<p align="center"><em>仪表盘（中文）：查看连接状态并启动或停止隧道。</em></p>

<p align="center"><img src="assets/screenshots/profiles-zh.png" alt="Tsubasa-Sharp 配置档案页面" width="900" /></p>
<p align="center"><em>配置档案（中文）：管理服务器、初始方案与高级连接选项。</em></p>

<p align="center"><img src="assets/screenshots/profiles-new-zh.png" alt="Tsubasa-Sharp 新建配置档案" width="900" /></p>
<p align="center"><em>新建配置档案（中文）：先选择初始方案，再填写常用连接字段。</em></p>

<p align="center"><img src="assets/screenshots/settings-zh.png" alt="Tsubasa-Sharp 设置页面" width="900" /></p>
<p align="center"><em>设置（中文）：选择捕获方式，并按需展开高级 TUN 选项。</em></p>

## 你可以做什么

- **运行自己的中继服务端**：支持 Windows、Linux 与 macOS。`setup server` 默认使用推荐预设，启用 TLS 记录混淆并要求后量子会话；`--preset upstream-compatible`（别名 `basic`）恢复旧版基线。可以在前台或服务中运行 `tsubasa-sharp serve`，也可以用一键脚本或发布包中的安装脚本安装 Windows 服务（SCM）或 Linux systemd 单元。
- **使用桌面应用连接**：在配置档案中填写服务器信息或导入分享 URI，选择捕获方式后启动。新档案的“初始方案”可选“推荐”或“兼容上游版本”；编辑既有档案时不会自动覆盖其设置。TUN 是全新安装的默认捕获方式，Windows、Linux 与 macOS 都通过各自的系统接口创建隧道网络接口。
- **在 Android 与 iOS 上使用系统 VPN**：Android 通过 `VpnService` 建立隧道，iOS 通过 Network Extension 数据包隧道扩展（Packet Tunnel Provider）工作；iOS 扩展需要由 Apple 授权的 Network Extension 能力与 App Groups 描述文件签名后才能启动。
- **从命令行使用代理与 TUN 客户端**：`socks5` 提供一个本地混合 SOCKS5/HTTP 端口；`tun` 创建路由接口并接管系统流量；`client` 与 `server` 提供直连的单一上游 UDP 隧道。`profile create` 可按预设创建档案，其他 `profile` 子命令管理桌面应用使用的同一套配置档案目录。
- **选择中继载体**：中继与代理客户端支持自动、UDP 与 fake-TCP。fake-TCP 在 Linux x64/arm64 上使用原始套接字，在 Windows x64 上使用 WinDivert；自动模式在可用时先尝试 UDP，再在有限时间内尝试 fake-TCP，最后回到 UDP。
- **选择本地 TCP 栈**：`tun` 默认使用 gVisor netstack 辅助程序（`--netstack gvisor`），也可以使用内置托管栈（`--netstack managed`）。辅助程序随发布包提供，必须位于可执行文件旁、对应 RID 的原生目录中或 `PATH` 中；找不到时会直接报错，不会静默回退。
- **使用 IPv6**：服务端与客户端的 UDP 端点支持 IPv4 与 IPv6。TUN 提供 `--ipv6` 选项，Android 与 iOS 的 VPN 默认同时接管 IPv4 与 IPv6。
- **与上游实现互操作**：可重复的干净回环测试已双向验证基础 v2 UDP + ML-KEM 会话，以及 UDP 上的 CapStream 与协商能力 `0x8`/`0x9`。Look/QUIC、fake-TCP、TUN、`0x100` UDP 扩展、TSMS/1、多路径与 yamabiko 仍未实测；详见[协议](docs/zh-CN/protocol.md)。
- **用分享 URI 与二维码迁移配置档案**：分享 URI、终端二维码与二维码图片中包含明文密码，请把它们当作凭据管理。导入与现有档案冲突时，“另存为新档案”会保留两者并分配新 ID 和独立口令，替换则明确标为危险操作。

<p align="center"><img src="assets/diagrams/architecture.svg" alt="Tsubasa-Sharp 组件：客户端、中继与协议分层" width="900" /></p>

## 服务端

也可从 [GitHub Releases](https://github.com/Aloento/Tsubasa-Sharp/releases/latest) 手动下载服务端归档。服务端构建覆盖 Windows x64/arm64、Linux x64/arm64 与 macOS arm64。Windows 与 Linux 发布包附带使用中文或英文的安装脚本：Windows 安装为自动启动的 Windows 服务，Linux 安装为 systemd 单元。服务端归档在可执行文件旁附带 `gvisor-helper`；Linux 安装脚本会校验它并安装到版本目录，供默认 gVisor TUN 使用。

手动使用时，先生成配置，再启动中继：

```sh
tsubasa-sharp setup server --port 443 --host vpn.example.com
tsubasa-sharp serve --config /etc/tsubasa-sharp/server.json
```

`--host` 应填写客户端能够访问的地址或域名，`--port` 应填写客户端能够访问的端口。推荐预设下，客户端档案使用 `carrier=auto`、`obfsPrefix=tls`、FEC 生成数/修复数 16/0、关闭 HARQ 与重排、默认不含 Look 主机名；服务端配置相同，并将 `postQuantum` 写为 `require`。推荐服务端要求混合后量子（PQ）会话；旧版本对端或未启用 TLS 混淆的对端应使用 `--preset upstream-compatible`（别名 `basic`），该预设关闭混淆、保留载体 `auto`，服务端使用 `postQuantum=auto`。显式的 `--transport` 与 `--pq` 覆盖仍会被采用。既有显式配置不受预设变更影响。

推荐预设可选 `--look-site HOST:PORT`：它要求推荐预设、合法的 DNS 主机名以及 UDP 兼容载体，保存 Look 主机名和解析后的端点，并强制关闭混淆。使用 fake-TCP、`upstream-compatible` 预设或同时指定 `--pq off` 会被拒绝。Look 端点会被解析但不会探测，也没有回退。中继流模式不应用档案中的外层 FEC、HARQ 或重排字段。

`setup server` 会写入严格校验的服务端配置，在终端打印保密的分享 URI 与二维码，也可以用 `--uri-file` 或 `--qr-png` 写入仅属主可读的文件。它不会修改防火墙规则、安装或启动服务。Windows 与 macOS 的默认配置路径位于当前用户配置目录下；Linux 使用 `/etc/tsubasa-sharp/server.json`。直接运行 `serve` 是控制台模式，不需要管理员权限；安装为 Windows 服务或 Linux systemd 单元请使用发布包中的安装脚本。详见[服务端](docs/zh-CN/server.md)。

## 客户端

### 桌面应用

发布包包含 Windows x64/arm64、Linux x64/arm64 与 macOS arm64 的自包含桌面应用。在**配置档案**页面输入服务器信息或导入分享 URI 添加配置档案，然后在仪表盘点击**启动**。

新建档案时，“初始方案”选择器提供**推荐**（默认）和**兼容上游版本**。推荐初始方案以 `recommended-v1` 为名、`127.0.0.1:443` 为初始地址，使用自动载体、TLS 记录混淆、FEC 16/0、关闭 HARQ 与重排，默认没有 Look 主机名；填写实际地址、端口和密码环境变量后保存。切换到“兼容上游版本”会清除 Look 主机名并应用旧版基线（关闭混淆，载体自动）。推荐方案配合合法 Look 主机名时，混淆会自动关闭；Look 主机名要求混淆关闭且载体不能为 fake-TCP。编辑器先显示名称、服务器、端口与口令等常用字段，其余字段收在**显示高级连接选项**后；存在非默认高级设置或校验错误时会自动展开。既有档案的编辑页不显示“初始方案”选择器，不会静默改写现有值。`upstreamStreams` 与 `lookName` 均可在此编辑。

导入分享时若 ID 已存在，可主要选择**另存为新档案（保留两者）**：原档案与口令保持不变，新档案使用带后缀的新 ID、显示名与自己的口令。替换现有档案是单独的危险样式操作。活动档案在列表中显示 Active 标记，不再重复显示“设为活动”。

在**设置**中选择**捕获方式**。全新安装默认选中 **TUN**：它在系统上创建一个隧道网络接口并路由 IPv4 流量（启用 IPv6 后也路由 IPv6）。控制器默认收起接口、MTU、DNS、规则与适配器选项，需要时点击**显示高级 TUN 选项**；已保存的首选项无效时会自动展开并显示警告。TUN 需要提升权限：Windows 通过 UAC，Linux 通过 `pkexec`（失败时提示在终端用 `sudo` 启动），macOS 通过系统授权对话框。TUN 还需要 gVisor netstack 辅助程序，发布包已把它放在应用可执行文件旁；用源码构建时需要先运行 `scripts/native/build-gvisor-helper.sh` 生成对应 RID 的辅助程序。辅助程序缺失时启动会失败并给出错误，不会改用其他 TCP 栈。**托管 netstack** 选项可以改用内置托管栈，不依赖辅助程序。

**系统代理**修改操作系统的代理设置，只有遵守该设置的应用会受影响，退出或停止时会恢复原设置。**无**不修改系统路由或代理，只在应用内维持中继会话与配置状态。捕获相关的规则、DNS、MTU、接口与 IPv6 选项在设置页中；选项会根据平台可用性显示。详见[客户端](docs/zh-CN/client.md)。

### 移动应用

Android 应用通过 `VpnService` 建立系统 VPN，启动时由系统显示并确认 VPN 授权，连接期间显示前台通知；它使用当前活动的配置档案，默认同时路由 IPv4 与 IPv6，仅支持 UDP 与自动载体，不支持 fake-TCP。iOS 应用包含 Network Extension 数据包隧道扩展，在扩展进程内运行本地的隧道数据面，默认接管 IPv4 与 IPv6，使用内置的代理规则与经中继的 DNS。iOS 扩展必须由带有 Apple 授权的 Network Extension 数据包隧道能力与 App Groups 的配置描述文件签名；仓库发布的自行签名 IPA 只能用于安装与界面验证，无法启动扩展，需要使用自己的 Apple 开发者签名重新构建。

### 命令行

`socks5 --profile` 与 `tun --profile` 接受的是**配置档案 JSON 文件的路径**，不是配置档案 ID；它们不会读取桌面应用的“活动档案”指针。活动档案指针供桌面/移动界面使用，用 `tsubasa-sharp profile use ID` 设置。`profile create` 可按预设生成一份新档案，不会读取、保存或打印密码；当前没有活动档案时，新档案会成为活动档案。例如：

```sh
# 创建档案（密码只记录环境变量名），列出可用配置档案
tsubasa-sharp profile create --server vpn.example.com:443 --preset recommended --name office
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
| [快速开始](docs/zh-CN/getting-started.md) | 一键安装、连接客户端、验证连通性 |
| [服务端](docs/zh-CN/server.md) | 运行方式、预设、`server.json`、载体、服务安装与状态 |
| [客户端](docs/zh-CN/client.md) | 桌面 GUI、Android、iOS、CLI 入口与 TUN 提权 |
| [CLI 参考](docs/zh-CN/cli.md) | 命令、选项、JSON 输出与退出码 |
| [配置](docs/zh-CN/configuration.md) | 预设、服务端配置、分享 URI、配置档案、捕获设置、TUN 规则与恢复日志 |
| [协议](docs/zh-CN/protocol.md) | 线格式、密码学、载体、流协议与上游兼容性矩阵 |
| [安全与隐私](docs/zh-CN/security.md) | 信任模型、机密、权限、签名与漏洞报告 |
| [开发](docs/zh-CN/development.md) | 构建、测试、上游互操作测试、gVisor 辅助程序、CI 与发布流程 |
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
