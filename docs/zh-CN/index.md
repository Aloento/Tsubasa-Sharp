# Tsubasa-Sharp 文档

**简体中文** | [English](../en/index.md) · [项目 README](../../README.zh-CN.md)

本页是 Tsubasa-Sharp 最终用户与开发者文档的入口，说明产品由哪些组件组成、各平台支持哪些功能，以及它与上游 tsubasa 的兼容边界。

## Tsubasa-Sharp 是什么

Tsubasa-Sharp 是用 C# 15 / .NET 11 编写的跨平台隧道服务端与客户端，桌面与移动界面使用 Avalonia 12.2.2。它提供两种互补的本地入口：

- **本地 TUN**：在系统上创建隧道网络接口，把 IP 流量交给本地数据面。桌面、Android 与 iOS 使用这一入口；桌面命令行默认由 gVisor network stack 辅助程序终止 TCP，流经中继的 TCP 连接使用 TSMS/1 多路复用协议，经中继的 UDP 使用带能力协商的中继数据报扩展。
- **本地代理**：`socks5` 提供混合 SOCKS5/HTTP 端口，`relay` 提供接受 Tsubasa 客户端连接的本地代理入口；它们面向不理解 TUN 或系统代理设置的应用。

服务端是一个中继：它终结经过认证加密的 v2 会话（UDP 或 fake-TCP 载体），解析目标名称，再把连接转发到目标。客户端与中继之间的基础会话使用 X25519 密钥交换、Argon2id 派生的预共享密钥（PSK）、AES-256-GCM 与 TLV 握手；双方协商支持时，还会在握手后执行 ML-KEM-768 交换并切换到后量子阶段密钥。

## 文档地图

| 页面 | 内容 |
| --- | --- |
| [快速开始](getting-started.md) | 安装服务端、连接客户端、验证连通性，以及首次使用 TUN 的注意事项 |
| [服务端](server.md) | 运行方式、`server.json`、载体、Windows 服务与 Linux systemd、状态文件 |
| [客户端](client.md) | 桌面 GUI、Android、iOS、CLI 入口、捕获方式与 TUN 提权 |
| [CLI 参考](cli.md) | 每个命令的参数、JSON 输出模式与退出码 |
| [配置](configuration.md) | 服务端配置、分享 URI、配置档案、捕获首选项、规则、DNS 与恢复日志 |
| [协议](protocol.md) | 握手、能力协商、后量子升级、数据帧、FEC、TSMS/1、载体、look 与上游兼容性矩阵 |
| [安全与隐私](security.md) | 威胁模型、密码学、机密处理、特权操作、签名与漏洞报告 |
| [开发](development.md) | 仓库布局、构建与测试、gVisor 辅助程序、依赖门控 CI、发布与更新源 |
| [运维与故障排查](operations.md) | 服务状态、恢复日志、诊断命令、常见故障与限制 |

## 组件

| 组件 | 作用 |
| --- | --- |
| `src/TsubasaSharp.App.Avalonia` | Avalonia 桌面应用（Windows、Linux、macOS），以及 Android `VpnService` 与 iOS Network Extension 宿主 |
| `src/TsubasaSharp.Cli` | `tsubasa-sharp` 命令行：服务端、中继、代理、TUN、配置档案、服务状态、发布与更新 |
| `src/TsubasaSharp.Share`、`src/TsubasaSharp.Qr` | 分享 URI 的编码与校验、二维码生成 |
| `src/TsubasaSharp.Client.Net`、`src/TsubasaSharp.Protocol`、`src/TsubasaSharp.Crypto` | v2 会话、握手、密码学与重传/FEC/重排机制 |
| `src/TsubasaSharp.Client.Relay`、`src/TsubasaSharp.Streams`、`src/TsubasaSharp.TcpStack` | 中继客户端、TSMS/1 多路复用与内置托管 TCP 栈 |
| `src/TsubasaSharp.Obfs` | PSK 密钥派生的外层混淆（非 TLS，无认证标签） |
| `src/TsubasaSharp.Tun`、`src/TsubasaSharp.Tun.Runtime`、`src/TsubasaSharp.TunnelHost` | 各平台 TUN 设备、数据面、路由/DNS 接管与恢复日志 |
| `src/TsubasaSharp.FakeTcp` | 用户态 TCP 状态机与 Linux 原始套接字 / Windows WinDivert 载体 |
| `native/gvisor-helper`、`native` | Go 编写的 gVisor netstack 辅助程序源码，以及 Wintun、WinDivert、AWS-LC 等原生依赖 |

## 平台与功能矩阵

| 能力 | Windows / Linux / macOS 桌面 | Android | iOS | 命令行 |
| --- | --- | --- | --- | --- |
| 系统级 TUN | GUI 默认 TUN；`--netstack gvisor`（默认）或托管栈 | `VpnService`，内置托管栈 | Network Extension，内置托管栈（需要 Apple 授权与描述文件） | `tun`，默认 gVisor 辅助程序，可选托管栈 |
| IPv6 流量 | GUI 设置项默认关闭；CLI `--ipv6` 开启；默认路由为 IPv4，开启后同时接管 IPv6 | 默认开启（IPv4 与 IPv6 默认路由） | 默认接管 IPv4 与 IPv6 | `--ipv6` 开启；`--l3-vpn` 可指定 IPv6 地址 |
| 系统代理捕获 | GUI 的“系统代理”模式；CLI `socks5 --system-proxy` 或 `system-proxy` 命令 | 不支持 | 不支持 | 支持 |
| 本地 SOCKS5/HTTP 代理 | 支持 `socks5` | 不支持 | 不支持 | 支持 |
| fake-TCP 载体 | Linux x64/arm64 原始套接字；Windows x64 使用 WinDivert；macOS 不支持 | 不支持 | 不支持 | 支持（同左）；`tun` 仅按配置档案的载体字段 |
| 后量子升级 `--pq` | 支持（默认 `auto`） | 遵循配置档案；不提供单独开关 | 遵循配置档案 | `client`/`server`/`relay`/`socks5`/`tun` 均支持 |
| 原始 IP 三层 VPN（`--l3-vpn`） | 仅 CLI，且要求 `--netstack managed` 与服务端 `vpn` 网关配置 | 不支持 | 不支持 | 支持 |
| 更新下载 | 桌面“设置”检查官方更新源并暂存已验证的压缩包；CLI `update check/download` | 无应用内更新器 | 无应用内更新器 | 支持检查与暂存，不自动安装 |
| 配置档案 | GUI 配置档案页与 CLI `profile` 共用同一目录 | 使用活动配置档案 | 使用活动配置档案，密码存入共享钥匙串 | `profile list/show/use/delete/import/export` |

## 兼容性边界

Tsubasa-Sharp 不是上游 tsubasa 或 yamabiko 的完整替代品。可以与上游实现互操作的只有 **基础 v2 UDP 数据报会话**：使用相同的 X25519 + Argon2id PSK 派生、AES-GCM 与 TLV 握手、基础 DATA/FRAG/FEC/HARQ/重排特性，以及参数一致的外层混淆。即使在这个范围内，两边默认值也不一致（例如 HARQ 与重排在 Tsubasa-Sharp 中默认关闭）。以下能力属于 Tsubasa-Sharp 自身的扩展或与上游不互通的部分：

- 后量子升级（ML-KEM-768 交换与阶段切换）是与本产品客户端/服务端配套的协议扩展；上游没有这一交换。
- 分发版本中的流式入口（`relay`、`socks5`、`tun`）使用专有的 TSMS/1 流协议，并不实现上游的流语义；`UpstreamStreams` 模式只是部分兼容的测试用途路径，不是生产级互操作承诺。
- 中继 UDP 扩展使用私有能力位 `0x100`，上游不识别。
- 上游的多路径、路径选择、端口范围、漫游、报告、跳数与携带字段在 Tsubasa-Sharp 中不实现；线协议只使用路径 0。CLI 的 `--paths` 是本产品多 UDP 套接字发送的本地选项，不改变线协议路径语义。
- 自适应 FEC 只实现单向升级到固定 FEC + HARQ；上游的 Rest/Wide 自适应模式未实现。
- `--look quic` 是合成的 QUIC 握手外观，只对支持该能力的对端生效，不提供到真实 QUIC/TLS 回退。
- TUN、Android `VpnService` 与 iOS Network Extension 是本产品自己的本地 TCP 栈（gVisor 辅助程序或托管栈）经 TSMS/1 转发，不是上游的 VPN/网关协议。
- 命令行参数与配置文件格式与上游不兼容。

逐项对照、能力位与协议细节见[协议](protocol.md)页的兼容性矩阵；压缩包内的第三方说明见 [THIRD-PARTY-NOTICES.md](../../THIRD-PARTY-NOTICES.md)。上游 tsubasa 与 yamabiko 采用 PolyForm Noncommercial 许可证，本仓库只在测试与基准测试中把它们作为参考资料。

## 术语

| 术语 | 含义 |
| --- | --- |
| v2 会话 | 客户端与中继之间的基础加密会话：UDP 数据报或 fake-TCP 载体承载的 TLV 握手与数据帧 |
| PSK | 预共享密钥，由密码经 Argon2id 派生；会话双方必须使用相同密码 |
| 载体 | 承载 v2 会话的传输方式：UDP 或 fake-TCP |
| TSMS/1 | 本产品在多路复用会话中承载多条逻辑流（每条逻辑流对应一个本地 TCP 连接或预留的探测流）的协议 |
| 中继数据报扩展 | 能力协商后经中继转发 UDP 的扩展数据报通道；对端不支持时按失败处理，不回退直连 |
| gVisor netstack 辅助程序 | 在独立进程中终止 TUN 流量的 TCP 连接并转发到本地回环桥接的 Go 程序；不打开 TUN 设备，也不修改系统设置 |
| 托管 netstack | 内置在 .NET 进程中的 TCP 栈，可在 CLI/GUI 中用 `--netstack managed` 选择，也是移动端的实现 |
| 配置档案 | 保存服务器、端口、密码环境变量名与协议选项的 JSON 文件；不保存明文密码 |
| 分享 URI | `tsubasa-sharp://v1/share?...` 形式的配置分享链接，包含明文密码 |
| Look | `--look quic` 生成的 QUIC 风格握手外观与 `lookSite` 设置；详见协议页 |
| 恢复日志（journal） | TUN 启动前记录的原路由、DNS、适配器与代理状态，用于退出或崩溃后恢复 |