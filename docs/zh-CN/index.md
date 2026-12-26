# Tsubasa-Sharp 文档

**简体中文** | [English](../en/index.md) · [项目 README](../../README.zh-CN.md)

本页是 Tsubasa-Sharp 最终用户与开发者文档的入口，说明产品由哪些组件组成、各平台可用哪些功能，以及它与上游 tsubasa 的兼容边界。

## Tsubasa-Sharp 是什么

Tsubasa-Sharp 是用 C# 15 / .NET 11 编写的跨平台隧道服务端与客户端，桌面与移动界面使用 Avalonia 12.2.2。它的核心是一条经过认证加密的 UDP 会话（协议 v2）：客户端与中继服务端用预共享密码完成握手，随后通过 TSMS/1 流协议承载 TCP 连接，或用经认证的 UDP 数据报扩展承载 UDP 流量。

一次连接通常由三个部分组成：

- **中继服务端**（`serve`）：监听 UDP，并在支持时于同一端口监听 fake-TCP；校验客户端握手，为中继流打开到目标地址的 TCP 连接，并转发经认证的 UDP 数据报。
- **本地入口**：桌面或移动应用的捕获层（TUN 或系统代理）、`socks5` 混合代理端口、`relay` 命令，或仅供 UDP 的直连 `client`/`server` 隧道。
- **客户端配置档案**：包含服务器地址、端口、FEC/HARQ/重排与混淆设置，以及密码所在的环境变量名和载体选择；自身不保存密码。

## 文档地图

| 页面 | 内容 |
| --- | --- |
| [快速开始](getting-started.md) | 从安装到第一次成功连接的完整步骤 |
| [服务端](server.md) | 生成配置、运行 `serve`、传输载体、服务安装、状态与分享 |
| [客户端](client.md) | 桌面 GUI、捕获模式、TUN 提权、Android/iOS、CLI 隧道与载体选择 |
| [CLI 参考](cli.md) | 每个命令的语法、选项、JSON 输出与退出码 |
| [配置](configuration.md) | 文件位置、`server.json`、分享 URI、配置档案、捕获偏好、TUN 规则与 DNS |
| [协议](protocol.md) | 协议分层、握手与能力、FEC/HARQ、混淆、TSMS/1、fake-TCP、IPv6、上游差距 |
| [安全与隐私](security.md) | 威胁模型、密码学、机密存放、提权 TUN、日志、移动端签名与许可 |
| [开发](development.md) | 仓库布局、工具链、构建与测试、打包、CI 与发布 |
| [运维与故障排查](operations.md) | 服务端运维、诊断、TUN 恢复、常见故障与限制 |

## 组件

| 组件 | 说明 |
| --- | --- |
| 服务端与 CLI（`src/TsubasaSharp.Cli`） | 单个 NativeAOT 可执行文件 `tsubasa-sharp`。同一次发布包含 `serve`、`setup server`、`share`、`profile`、`client`/`server`、`relay`、`socks5`、`tun`、`upgrade`/`rollback`/`rollout`、`update check`/`update download`、`doctor`、`status`、`version`。 |
| 桌面应用（`src/TsubasaSharp.App.Avalonia`、`TsubasaSharp.Presentation`） | Windows、Linux、macOS 的 Avalonia GUI。管理配置档案，启动本地引擎，提供 TUN、系统代理与无捕获三种方式。发布归档内含匹配的 `cli/` 与 gVisor 辅助程序。 |
| Android 应用 | 通用 APK（arm64-v8a + x86_64），基于 `VpnService` 的隧道引擎，按 IPv4 故障关闭方式工作。 |
| iOS 应用与扩展 | 应用内嵌 Network Extension packet-tunnel provider（`TsubasaPacketTunnelProvider`），与应用侧配置档案管理、App Group 密钥链配合。需要自行用付费开发者团队重新签名才能激活扩展。 |
| gVisor 辅助程序（`native/gvisor-helper`） | 默认的 TUN TCP 终结器，Go 编写，随 CLI 与桌面应用分发；主进程仍负责 TUN 设备、路由、DNS 与规则。 |
| 共享库 | 协议、密码学、分享与二维码、客户端核心、SOCKS5/HTTP 代理、TUN 与 TunnelHost、规则与 DNS、系统代理、Rollout 与更新。 |
| 研究性库 | `TsubasaSharp.Look` 与 `TsubasaSharp.UpstreamStreams` 等只有库与测试，不接入正式发布的数据通路。 |

## 平台与功能矩阵

| 能力 | Windows x64/arm64 | Linux x64/arm64 | macOS arm64 |
| --- | --- | --- | --- |
| 服务端 `serve`、`setup server`、`share` | 是 | 是 | 是（仅 CLI 归档，无服务管理） |
| 桌面 GUI | 是 | 是 | 是 |
| 系统代理捕获 | 是 | 是 | 是 |
| TUN 捕获（GUI 或 `tun`） | 是（Wintun） | 是（iproute2 + resolvectl/resolvconf） | 否（无宿主 TUN 适配器） |
| TUN IPv6（`--ipv6`） | 是 | 是 | 否 |
| `relay`、`socks5` 本地代理 | 是 | 是 | 是 |
| 载体 `fake-tcp` | 否（仅 UDP） | 是（x64/arm64，需要 raw socket 与 RST 抑制权限） | 否（仅 UDP） |
| 直连 `client`/`server` | UDP | UDP | UDP |

**移动端**：

- **Android**：发布的是带 VpnService 隧道引擎的通用 APK。引擎按 IPv4 故障关闭方式实现，没有在实体硬件上验证，不通过 Google Play 分发。
- **iOS**：应用和扩展源码包含 packet-tunnel 数据面与配置档案/密钥链桥接；发布 IPA 是 ad-hoc 签名，没有 Apple Developer 账号或描述文件，在零售设备上不能启动扩展，只能管理配置档案。扩展未在设备上运行时验证。
- **fake-TCP**：只在 Linux x64/arm64 上可用，需要 raw socket 与 RST 抑制权限（root 或相应 capability）。Windows、macOS、其它 OS 及 IPv6 端点上的显式 `fake-tcp` 会明确报错。
- **提权 TUN**：操作系统提权提示与完整 TUN 端到端流程只在单元测试或模拟环境中验证；Linux 的 `pkexec` 路径没有实际测试；macOS 没有 TUN 主机实现，不提供捕获提权。

## 兼容性边界

与上游 tsubasa 的兼容仅限于**基础 v2 UDP 数据报会话**：在两端设置一致时，X25519 + Argon2id 预共享密钥 / AES-GCM / TLV 握手，以及基础 DATA/FRAG/FEC/HARQ/重排与混淆可以互通。这不是完整功能对等：

- 不支持上游的 PQ（ML-KEM-768 原语存在但发布能力位从不声明，也没有 KEM 交换与阶段切换）。
- 不支持上游的自适应 FEC 声明（Rest/Wide），默认 HARQ 与重排关闭，与上游默认不同。
- 正式发布的 relay、SOCKS 与 TUN 使用自有 TSMS/1 流协议，不是上游流协议；上游流编解码器只在测试中使用，且缺少 REPAIR/FEC、拥塞控制与数据报投递。
- 中继的 UDP 数据报使用私有能力位 `0x100`；多路径、路径/端口范围、漫游、报告、hop、carry 等均未实现（只有路径 0）。
- `Look` 的流量整形与填充属于未接入的研究代码；没有真正的 QUIC/TLS 回退。
- TUN 是自有本地 TCP 栈加 TSMS/1，不是上游的 VPN/网关/多客户端语义；CLI 与配置也不与上游参数兼容。

详细矩阵与实现位置见[协议](protocol.md)。

## 术语

| 术语 | 含义 |
| --- | --- |
| 配置档案（profile） | 客户端连接参数文件。GUI 与 `profile` 命令共用同一个目录格式（最多 64 个），只保存密码环境变量名，不保存密码。 |
| 分享 URI | `tsubasa-sharp://v1/share?...` 形式的链接，包含除密码外的连接参数与明文 `secret=`；schemaVersion 2 增加 `carrier`（`auto` 时省略）。 |
| 载体（carrier） | 承载 v2 会话的外层：`udp`、`fake-tcp` 或 `auto`。`fake-tcp` 在原始 TCP 包上实现自有握手与重传。 |
| 中继（relay） | 服务端 `serve`，或在本地运行并使用同一协议连接远端中继的 `relay`/`socks5`/`tun` 命令。 |
| TSMS/1 | 本项目自有的流复用协议，承载 TCP 流（能力位 `0x8`）；UDP 数据报走独立能力位 `0x100` 的经认证扩展。 |
| TUN | 操作系统虚拟网卡模式，把应用流量交给本地数据面；需要提权。GUI 与 `tun` 命令使用它。 |
| 系统代理 | 修改操作系统代理设置指向本地混合代理的捕获方式；无需提权，只影响遵守系统代理的应用。 |
| gVisor 辅助程序 | `gvisor-helper[.exe]`，默认 TUN TCP 终结器，由主进程通过 stdin/stdout 喂包，不自行打开 TUN 或修改系统状态。 |
| 规则 / 规则清单 | TUN 使用的域名规则与本地哈希校验的规则数据包（`--rule-manifest`）；运行时不下载数据。 |
| App Group | iOS 应用与扩展共享密钥链的组 `group.io.github.aloento.tsubasharp`（需要匹配的 entitlement）。 |
| ad-hoc 签名 | `codesign --sign -` 的本地签名，不包含开发者身份或描述文件，不能授予 Network Extension 权限。 |

下一步：[快速开始](getting-started.md)完成首次连接，或阅读[协议](protocol.md)了解兼容边界。