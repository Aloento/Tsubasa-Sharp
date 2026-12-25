# Tsubasa-Sharp 文档

**简体中文** | [English](../en/index.md) · [项目 README](../../README.zh-CN.md)

Tsubasa-Sharp 是一个用 C# 15 / .NET 11 编写的隧道服务端与跨平台客户端。服务端接受经认证的 UDP 隧道会话，并转发 TCP 流与 UDP 数据报。客户端可从 CLI 直接访问服务端，通过本地 SOCKS5/HTTP 代理连接，或在命令行上通过 TUN 设备连接。共享的 Avalonia UI 提供桌面与移动客户端。

![Tsubasa-Sharp 组件架构](../../assets/diagrams/architecture.svg)

## 从这里开始

| 目标 | 阅读 |
| --- | --- |
| 首次安装服务端与客户端 | [快速开始](getting-started.md) |
| 把服务端作为服务运行、升级或回滚 | [服务端](server.md) |
| 使用桌面、Android、iOS 或 CLI 客户端 | [客户端](client.md) |
| 查询命令、参数与退出码 | [CLI 参考](cli.md) |
| 了解服务端配置、客户端配置档案、分享 URI 与规则 | [配置](configuration.md) |
| 了解协议、加密与流的工作方式 | [协议](protocol.md) |
| 审阅信任模型与机密处理 | [安全与隐私](security.md) |
| 构建、测试、打包或参与贡献 | [开发](development.md) |
| 诊断问题、卸载或查找常见问题答案 | [运维与故障排查](operations.md) |

## 包含哪些组件

- **服务端：** 自包含的 NativeAOT 可执行文件，提供 `setup server`、`serve`、状态报告与 Linux rollout 命令。服务端归档包面向 Linux x64/arm64 与 Windows x64/arm64 发布，另有一个没有后台服务的 macOS arm64 仅 CLI 归档包。一键安装脚本配置 Linux systemd 服务或 Windows 按用户后台计划任务。
- **桌面客户端：** 面向 Windows x64/arm64、Linux x64/arm64 与 macOS arm64 的 Avalonia 12 UI。它管理本地配置档案、分享 URI、连接生命周期、语言/主题以及可选的系统代理。
- **Android 客户端：** 带真实 VPN 服务隧道引擎的通用 APK；启动它需要 Android VPN 同意。本仓库的检查尚未在物理硬件上验证它。**iOS 构建：** 仅包含共享 UI 的自签名 IPA，用于手动旁加载，尚无 Network Extension 或隧道引擎。两者都不通过应用商店分发。
- **CLI：** 同一个可执行文件可以运行隧道客户端/服务端、本地混合代理、TUN 会话、诊断、分享工具、发布校验与暂存下载。
- **数据与原生组件：** `data/rule-data` 下固定版本的开源规则数据，以及 `native` 下用于 AES-GCM 后端的预构建 AWS-LC 库，并带托管回退。

## 平台支持一览

| 能力 | Windows | Linux | macOS | Android | iOS |
| --- | --- | --- | --- | --- | --- |
| 服务端 | x64、arm64 归档包；按用户后台计划任务安装脚本 | x64、arm64 归档包；systemd 服务安装脚本与 CLI rollout | 仅 CLI 归档包；无后台服务 | 不适用 | 不适用 |
| 桌面 GUI | x64、arm64 | x64、arm64 | arm64 | 不适用 | 不适用 |
| 移动应用 | 不适用 | 不适用 | 不适用 | 带 VpnService 引擎的 APK | 旁加载的仅界面 IPA；无隧道引擎 |
| CLI 本地代理客户端 | 是 | 是 | 是 | 否 | 否 |
| CLI TUN 模式 | 是，需要 Wintun | 是，需要隧道权限 | 未实现 | 未构建 | 未构建 |
| GUI 中的 TUN 捕获 | 否 | 否 | 否 | VpnService UI | 否 |

平台归档包列在 [Releases](https://github.com/Aloento/Tsubasa-Sharp/releases) 页面。确切的资源名称可能因发布而异；请使用发布说明为你的平台与 CPU 选择归档包。

## 各组件如何协作

1. **应用**连接到本地混合代理监听器；或在 CLI TUN 路径上，其数据包进入一个虚拟网络接口。
2. **客户端**解析目的地，根据可用策略选择代理或直连路由，并通过隧道打开流或数据报流。
3. **协议层**在 UDP 上认证会话，承载加密的流帧（产品代理路径中为 TSMS/1）或经认证的 UDP 数据报扩展。
4. **中继服务端**终止隧道，连接到请求的 TCP 目标，并在同一会话上返回流量。
5. 服务端 **rollout 与更新工具**在切换发布或暂存下载之前校验已签名的元数据。

## 本页术语

- **v2 会话：** 客户端与中继或服务端之间经认证的 UDP 关联。其握手、密钥与帧族见[协议](protocol.md)。
- **PSK：** 用 Argon2id 从共享密码派生的预共享密钥。客户端配置档案存储密码环境变量的名称，而不是密码本身。
- **TSMS/1：** 由 `relay` 与 `socks5` 命令协商的流复用器。它不是上游 streams 编解码器；见[协议](protocol.md#流与本地代理)。
- **经认证的 UDP 数据报扩展：** 能力 `0x100`，由 TUN 数据面用于经中继承载代理 UDP。它是尽力而为的，不由 FEC 修复。
- **外层 FEC 与 HARQ：** 直接 `client`/`server` 命令周围可选的外层修复。完整的中继命令 `serve` 只接受不带外层 FEC、HARQ 或重排的基线调优。
- **混淆（`--obfs`）：** 使用 PSK 认证的 AES-256-CTR 包装线协议数据报，并可选前缀样式。它改变数据包字节，但不是 TLS 实现，也不隐藏流量体积或时序。
- **客户端配置档案：** 经校验的 JSON 描述，包含服务器、调优与路由偏好，存储于本地应用数据目录下。它从不存储密码，每个存储限制为 64 个配置档案。
- **TUN 数据面：** 把路由、DNS、TCP 终止、中继流与数据报扩展连接起来的 IPv4 数据包流水线。特权 CLI `tun` 命令与 Android `VpnService` 使用它；桌面页面不把它作为 TUN 开关提供。
- **分享 URI：** 包含完整配置档案与明文密码的 `tsubasa-sharp://v1/share?...` 值。二维码图片或导出的 URI 是凭据；不带 `--json` 的 inspect 输出仍可能暴露敏感字段。
- **Rule、Global 与 Direct：** UI 或命令暴露时的客户端流路由选择。Rule 查询内置规则数据或提供的 TUN 规则清单；没有订阅或远程规则更新。
- **Rollout：** Linux 服务管理，带签名发布清单、已安装服务单元、健康检查与日志。**更新源：** 由 `update check` 检查的已签名目录；下载经校验后只暂存，从不自动安装。

## 当前边界

本文档描述当前实际发布的内容。若干子系统目前是库，尚未接入产品路径，以下限制贯穿全文：

- 产品数据通路使用 **UDP**。fake-TCP 传输、载体自动选择、仿形首包与线路填充未在 CLI 或 GUI 中启用。
- Android 有 VPN 服务隧道客户端，但尚未在此于物理硬件上验证。iOS 只包含共享 UI，尚无法建立 VPN。
- 桌面 GUI 不提供 TUN 捕获模式。TUN 是前台、需特权的 CLI 命令，其规则语言比 Rules 库更窄；不支持 IPv6、ICMP 与按进程路由。
- `serve` 只接受中继基线的 FEC、HARQ 与重排调优。直接 `server` 命令为测试暴露 UDP 调优选项，但它是简单的单上游转发器，不是完整中继。
- 本地 SOCKS5/HTTP 监听器没有身份验证，应绑定到回环。HTTP 侧仅限 CONNECT 与单次 absolute-form 明文 HTTP 请求。
- 更新检查器校验已签名的更新源并只暂存经校验的下载。它不安装或执行更新，也没有内置更新源 URL。
- iOS 构建为手动签名并旁加载；没有 App Store 上架、TestFlight 流程或自动更新路径。
- 这是一个积极开发的项目，并不声称与上游完全兼容或能抵御所有网络过滤器。在依赖某项边界用于敏感部署之前，请阅读[协议](protocol.md)与[安全与隐私](security.md)。

## 许可证与声明

本项目以 AGPL-3.0-only 许可证发布；见 [LICENSE](../../LICENSE)。第三方库、原生二进制文件、数据与参考资料在 [THIRD-PARTY-NOTICES.md](../../THIRD-PARTY-NOTICES.md) 中列明。
