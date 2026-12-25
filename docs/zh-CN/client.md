# 客户端

**简体中文** | [English](../en/client.md) · [项目 README](../../README.zh-CN.md)

在平台允许的范围内，Tsubasa-Sharp 客户端共享同一套 Avalonia 界面与客户端核心。桌面构建面向 Windows x64/arm64、Linux x64/arm64 与 macOS arm64，是自包含的，并能使用配置档案建立隧道。Android 提供 VPN 服务隧道客户端（在此未于物理设备上验证）；iOS 构建仅包含共享界面，尚无隧道引擎，无法建立 VPN。NativeAOT CLI 包含在 Windows 与 Linux 服务端归档包中，macOS arm64 另有独立的 CLI 归档包，它是受支持的无头客户端。

## 桌面 GUI（Windows、Linux、macOS）

### 安装

- **Windows x64/arm64：** 从 [GitHub Releases](https://github.com/Aloento/Tsubasa-Sharp/releases) 下载桌面安装程序或归档包。安装程序把客户端放在 `%LOCALAPPDATA%\Programs\Tsubasa-Sharp`，把 CLI 加入用户 PATH，并创建开始菜单与桌面快捷方式。它不需要管理员权限。Windows 可能警告安装程序未签名；只有在你信任来源时才继续。
- **Linux x64/arm64：** 使用发布中的桌面归档包或安装流程。桌面包是自包含的。服务端的 `install.sh` 不是桌面安装程序，桌面的 `install.ps1` 也不是服务端安装程序。
- **macOS arm64：** 下载安装归档包并运行 `zsh install.zsh`。它默认把应用包安装在 `~/Applications`，并在 `~/.local/bin` 下创建 CLI 链接。应用为 ad-hoc 签名，而非 Developer ID 签名或公证，因此 Gatekeeper 可能阻止它。校验校验和后，你可自行移除隔离属性；安装程序不会绕过 Gatekeeper。

每个安装程序都有自己的帮助文本，用于安装位置、PATH、快捷方式与校验选项。卸载会移除应用与链接，并默认保留你的配置档案数据。

### 首次连接

1. 打开应用。界面会单独记忆主题与语言，与网络配置档案无关。
2. 进入**配置档案（Profiles）**。创建配置档案，或粘贴/导入来自服务端的 `tsubasa-sharp://v1/share?...` URI。
3. 填写服务器主机、端口与协议调优。配置档案引用一个密码环境变量（默认 `TSUBASA_PASSWORD`）。在界面中输入的密码只保存在内存中，不会写入配置档案 JSON。导入的分享 URI 会创建配置档案，并把其密码在当前会话期间保留在内存中。
4. 选择配置档案并按**启动（Start）**。连接控制器启动本地引擎，执行健康检查，并显示运行中、失败或已停止状态。健康检查是本地生命周期信号，不是互联网可达性测试。
5. 如果要让遵守系统代理设置的应用通过本地混合代理发送 HTTP/HTTPS 流量，请打开**设置**并点击**启用系统代理**。这个开关可以在会话启动前启用，也可以在会话运行期间启用；不启用时，引擎只在本地监听。客户端把原始代理设置记录到账本，并在停止时恢复。如果恢复失败，下次启动会禁用代理捕获，以免再次静默覆盖设置。

桌面配置档案是本地文件，不包含密码。只有当密码位于内存中时，仪表盘才能导出分享 URI；导出的 URI 是机密。二维码图片可以通过 CLI 生成，但桌面界面不扫描二维码，也不保存二维码图片。

**日志（Logs）**页面显示当前会话受上限约束的控制器日志，并提供级别与文本筛选。**复制筛选结果**只把当前可见的日志行以纯文本复制到剪贴板，包含按固定格式输出的时间戳和大写级别。剪贴板内容会保留到你替换或清除它为止；此操作不写入日志文件。

### 捕获与系统代理的边界

- **不启用系统代理（默认）：** 引擎运行并在本地监听，但 GUI 自身不改变操作系统流量路由。如果配置档案流程暴露了某个本地端口，你可以让应用指向它，或使用 CLI 代理。
- **系统代理（设置中的开关）：** 为平台后端支持的流量类别写入操作系统代理设置。Windows 仅通过 WinINet 配置 HTTP/HTTPS。macOS 与 GNOME 桌面环境提供所有协议的代理设置。不受支持的环境会报告没有可用后端。
- **TUN：** 桌面 GUI 中不可选择。TUN 数据通路只能通过需要特权的 CLI `tun` 命令使用。
- 系统代理不是 VPN，也不是 kill switch。忽略系统代理设置的应用、Windows 上非 HTTP 协议的流量以及 UDP 都不在覆盖范围内。某些 Windows 应用只在特定协议上使用 WinINet。请验证你需要的应用。

只有 Windows 有需显式启用的代理设置与回环 CLI 引擎实时测试。在你自己的机器上验证之前，请把 macOS 与 Linux 的代理行为视为依平台而定。

### 更新

桌面应用没有接入更新界面。发布工作流可能发布已签名的更新源，CLI 可以校验并暂存资源，但 GUI 中没有任何内容会安装它。要升级，请下载并安装较新的发布版本；然后用 `tsubasa-sharp version` 确认正在运行的版本。如果旧发布不再需要，请通过其卸载程序移除。

## Android

Android 构建是把共享 Avalonia 客户端打包成的通用 APK。请通过旁加载安装，该步骤需允许浏览器或文件管理器安装未知来源应用。没有 Google Play 上架，APK 可能使用每次发布的或自签名证书签名。

发起连接时，应用会向 Android 请求 VPN 同意。应用使用 Android 的 `VpnService` 建立隧道接口并路由流量，通过 `TsubasaVpnAndroidHost` 注册生产引擎。该服务读取活动配置档案与内存中的密码提供程序，准备受保护的中继与直连套接字路径，并从共享仪表盘驱动 `TunDataPlane` 会话。如果同意被拒绝、服务被撤销或准备失败，连接会报告状态并停止。

- Android 特定验证：本仓库的检查尚未在物理设备上实际运行 VPN 服务路径。请把它视为功能可用，但在依赖之前先在自己的设备上验证。
- 卸载应用会移除其私有应用数据，包括配置档案。只在受保护的位置备份分享 URI；它们包含密码。
- 没有 Google Play 上架、应用商店更新或应用内安装程序衔接。请手动安装较新的 APK。
- Android 没有 CLI TUN 命令。请使用 GUI。

## iOS

iOS 以来自 GitHub Releases 的自签名 ad-hoc IPA 分发。当前 iOS 端只有共享 Avalonia UI：尚无 Apple Network Extension 或隧道引擎，因此该构建无法建立 VPN。请把它视为可用于查看界面的仅界面构建，而不是 VPN 客户端。

下载 IPA，并通过兼容的旁加载流程，使用你控制的签名身份安装。本项目不要求 Apple 开发者账户，也没有 App Store 或 TestFlight 上架，且不支持自动更新。由于签名是 ad hoc 或自签名，你可能需要为你的设备重新签名；安装可能依 iOS 版本与设备策略而过期或失败。请只使用校验和与发布匹配的构建。如果你无法为 IPA 重新签名，此发布中没有受支持的 iOS 安装路径。

## CLI 客户端

CLI 直接暴露隧道引擎，适用于桌面、服务器与无头机器。它支持简单的单上游 `client`、用于本地代理的 `relay` 端点、`socks5`（混合 SOCKS5 与有限 HTTP 代理）、需要特权的 IPv4 隧道接口 `tun`，以及 `doctor`、`status`、`version` 与分享工具等诊断命令。

```sh
tsubasa-sharp --help
tsubasa-sharp doctor
tsubasa-sharp socks5 --profile /path/to/profile.json --listen 127.0.0.1:1080
```

`socks5`/`relay` 路径终止 TCP 流，并通过经认证、经能力协商的数据报扩展承载代理 UDP。本地 SOCKS5 监听器本身只处理 TCP CONNECT；HTTP 侧处理 CONNECT 与单次 absolute-form 明文 HTTP 请求。监听器没有本地身份验证，因此请保持在回环上。目标 TCP 主机名由中继解析。`tun` 命令需要提升的操作系统权限与受支持的适配器；选项、过滤规则与限制见 [CLI 参考](cli.md)。TUN 仅支持 IPv4，并支持很窄的规则集；它不支持 IPv6、ICMP 或按进程匹配。

## 配置档案与机密的存放位置

配置档案位于平台本地应用数据目录下的 `TsubasaSharp` 中。配置档案是 JSON 文件，没有密码字段。活动配置档案标记、主题、语言与系统代理恢复账本位于同一目录。服务端配置是独立的，按设计包含明文共享密码。分享 URI 与完整二维码输出包含密码；脱敏的 `share inspect`/`export` 输出省略它。所有字段与路径见[配置](configuration.md)。

## 当前限制

- 没有二维码扫描、订阅导入、云同步或加密分享链接。分享 URI 是明文凭据。
- 没有桌面 TUN 捕获、kill switch、分流界面，也没有 Android 自身 VPN 构建器之外的按应用路由。
- `serve` 只接受中继基线调优；带有 FEC/HARQ/重排字段的客户端配置档案在流代理客户端上会被忽略并给出警告。
- 发布的客户端中没有 fake-TCP 载体，协议没有 IPv6 TUN，本地代理也不内置与上游 streams 的兼容性。
- 更新 check/download 暂存仅属于 CLI 设施；桌面与移动应用不使用它。
- Android 的 VPN 服务隧道引擎较新，尚未在此于物理设备上验证。iOS 尚无法建立 VPN；请使用桌面应用或 CLI。
