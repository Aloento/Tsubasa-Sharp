# 运维与故障排查

**简体中文** | [English](../en/operations.md) · [项目 README](../../README.zh-CN.md)

Tsubasa-Sharp 把操作系统服务管理、防火墙规则、DNS 与发布签名留给您和您的平台。本页涵盖日常检查、升级与回滚、卸载、网络更改被中断后的恢复，以及常见问题。完整选项与退出码见 [CLI 参考](cli.md)；架构与路径见[配置](configuration.md)。

## 首先检查

1. **进程是否新近启动且健康？** `tsubasa-sharp version` 报告二进制版本与构建信息。`tsubasa-sharp status --json` 读取 `serve` 写入的状态文件：`running` 要求心跳新鲜（约每五秒一次；数据超过约 30 秒为 `unknown`）、pid/启动时间一致，且架构有效。只要生成了报告，它总是退出 0，包括 `unknown`；请使用操作系统服务管理器查看实际进程状态。Linux 上运行 `systemctl status tsubasa-sharp.service` 与 `journalctl -u tsubasa-sharp.service`。Windows 上使用 `Get-ScheduledTask -TaskName 'Tsubasa-Sharp Server'` 与任务计划程序，而不是 `Get-Service`：Windows 服务端是带 AtLogOn 触发器的按用户后台计划任务，不是 Windows 服务。
2. **运行离线预检。** `tsubasa-sharp doctor [--json]` 检查运行时、可执行文件占用空间与密码学自检。添加 `--profile PATH` 可校验配置档案架构，或添加 `--listen HOST:PORT` 做本地绑定预检。它是离线且只读的：不检查远程服务器、防火墙、时钟偏差、系统代理、路由或 DNS；`notRun`/`skipped` 条目不算通过。退出 1 表示已执行的检查失败；退出 2 是用法错误。
3. **区分各层。** 客户端启动错误（配置档案、密码变量、本地端口）不同于路径故障（服务器地址错误、UDP 不通、密码或混淆设置不匹配）与应用故障（目的地拒绝、DNS 失败、经本地代理不支持的协议）。

## 常见症状

| 症状 | 检查内容 |
| --- | --- |
| `serve` 立即退出或状态为 `unknown` | 在前台查看标准错误。检查 JSON 语法与严格字段、`serve` 是否接受该调优（要求 `fecGeneration 16`、`fecRepairs 0`、`harq false`、`reorder false`，否则为 `E_SERVE_PROFILE_UNSUPPORTED`）、端口权限/冲突，以及对状态与运行时目录的写权限 |
| Windows 任务存在但服务端不可达 | 任务在其所属用户登录时启动，此前可能尚未运行；用 `Start-ScheduledTask` 启动它。确认操作、配置路径、工作目录，以及可执行文件存在。检查 UDP 防火墙规则 |
| Linux 单元已停止或被禁用 | `systemctl status tsubasa-sharp.service`；查看 `systemctl cat` 与 journal。Linux 一键安装脚本会启用并启动单元。手动 `install.sh` 不会改动它；请按[服务端](server.md)的说明引导/启用 |
| 客户端启动但没有流量 | 两端使用相同的密码与 obfs 设置。从外部验证对外公布的主机与端口，放行 UDP 与端口 443（或你选择的端口），并检查中继是否绑定到预期地址。`doctor` 无法测试这些 |
| 浏览器或应用忽略隧道 | 检查捕获模式。桌面 GUI 不提供 TUN；其系统代理只影响遵守系统代理设置的应用。QUIC/HTTP3 或有自己代理设置的应用可能绕过它。请显式使用 CLI 代理或配置应用 |
| 本地连接被拒绝或端口被占用 | 本地监听器默认绑定 `127.0.0.1:1080`；可另选 `--listen` 端口。该监听器有意不做身份验证：请保持在回环 |
| 代理能连接但目标超时 | 本地监听器通过中继转发 TCP（外加有限的 HTTP/1.x 请求模式）。需要 UDP 的目标无法通过 SOCKS5 到达；TUN 的 UDP 扩展是独立的。检查中继 DNS 解析与目标本身 |
| TUN 拒绝启动 | 使用所需权限运行（Linux 上为 root 或所需的网络能力；Windows 上为管理员），并为 Windows 安装 Wintun。检查被拒绝的规则类型：只接受窄范围的 IPv4 规则子集；DIRECT 需要套接字保护器。中断后继续使用同一个日志与接口 |
| TUN 崩溃后路由或 DNS 错误 | 不要先删除待恢复日志或手动编辑路由。用相同的日志/接口重新运行 TUN 命令，使 `TunnelHost` 能完成已记录的恢复，然后检查路由与解析器配置。保留带外访问方式。待恢复日志是恢复材料，不是普通日志 |
| 系统代理指向失效的本地端口 | 重新启动 GUI 并打开设置，以便系统代理恢复得以运行；如果应用已应用的设置被其他程序覆盖，它会保持不动。如果恢复无法运行，请在操作系统网络设置中还原原始代理设置。损坏或来源不明的账本会被保留，而不是被覆盖 |
| `missing password` | 客户端只读取配置档案指定的环境变量或显式 `--password`；不会回退到默认变量。请在进程所在的同一终端/配置档案环境中导出它。GUI 只在该会话的内存中保留密码 |
| `update check` 失败 | 没有内置更新源 URL；请传入 `--feed` 或设置 `TSUBASA_UPDATE_FEED`。更新源必须使用 HTTPS。未提供信任选项时，CLI 只使用内置演示密钥；请通过带外渠道核对发布公钥，并用 `--public-key FILE --key-id ID`（或配对的环境变量）同时固定公钥与签名更新源的密钥 ID。`update download` 只暂存已校验的文件；有意不提供安装/执行衔接 |
| Linux `upgrade` 被拒绝 | 在 `/etc/tsubasa-sharp/release-public.pem` 或 `--public-key` 提供受信任公钥以及匹配的密钥 ID。清单必须是更新的 SemVer，且其制品/哈希必须匹配。如果操作被中断，请在删除任何内容之前查看 `rollout status` 并运行 `rollout recover` |

## 日志、状态与隐私

CLI 把人类可读日志与错误写入标准错误；只有带 `--json` 的命令或标准输出上的 `socks5 --control` NDJSON 流会发出结构化 JSON。不要从标准输出解析日志消息。只在诊断故障时设置 `TSUBASA_DEBUG=1`；堆栈跟踪与上游错误可能包含私有地址。切勿未经审阅就发布密码、分享 URI、二维码图片、服务端配置、私钥或逐项日志。

有用的检查点是状态文件（`--state-file`，默认值由安装程序打印）、服务端配置（`--config`）、TUN 日志（`--journal`）以及平台服务日志。服务端状态心跳只能证明某个进程最近写入过数据；不能证明客户端可以访问它或转发正常。TUN 日志与桌面系统代理账本保存恢复数据，只应在相应的网络配置恢复后才删除。服务端从不记录隧道密码。

## 升级、回滚与恢复

### Linux 服务端

受支持的签名流程使用 `upgrade --manifest <manifest> --artifact-dir <directory>`。它用你的公钥校验 ECDSA P-256 清单，并在解压前检查归档哈希；要求更新的 SemVer，保存活动负载与账本，切换发布，重启 systemd，并对单元做健康检查。失败会触发自动回滚。只保留一个上一发布；`rollback` 会消耗它。全新的 `rollout bootstrap` 没有上一发布。`rollout recover` 重试被中断的日志。升级不会迁移或备份配置、运行状态或其他数据，也从不生成、轮换或吊销密钥。请自行备份 `/etc/tsubasa-sharp` 与自定义配置。

### Windows、macOS、桌面、移动端与 CLI

- **Windows 服务端：** 为所属用户安装较新的服务端归档包或脚本。它会替换文件并重新注册按用户计划任务；配置不会自动迁移。只有在你确实想创建新配置与密码时才重新运行 `setup server`。
- **macOS 服务端 CLI：** 用较新归档包替换 CLI 二进制。没有 launchd 服务、后台 rollout 或服务端安装程序。
- **桌面：** 安装较新的桌面归档包/安装程序。没有接入自动更新或安装程序衔接。请先退出应用，并自行备份配置档案；配置档案不包含密码。
- **Android：** 通过常规安装程序安装使用相同发布密钥签名的较新 APK。如果签名密钥已变更，Android 会将其作为更新拒绝；备份所需内容后卸载旧应用（会移除其应用数据），再安装新版本。本仓库的检查未在物理设备上验证 VPN 隧道引擎。
- **iOS：** IPA 是仅界面的构建，没有隧道引擎。需要重新签名并旁加载以替换它。不提供 App Store 或 TestFlight 更新路径。
- **CLI：** 用较新归档包中的可执行文件替换。`update check`/`update download` 只校验并暂存到其暂存目录下的下载；在此发布中从不安装或执行它们。

对于任何手动升级，请校验发布页面上的校验和，并保留一份上一个可用制品的副本。打包签名并不通用：Windows 构建可能未签名，macOS 构建为 ad-hoc 签名，因此 SmartScreen 或 Gatekeeper 可能警告。发布工作流为带标签的构建处理制品组装；参见[开发](development.md)。

## 卸载与清理

### Linux 服务端

运行 `sudo /usr/local/lib/tsubasa-sharp/uninstall.sh`（这是 `install.sh` 安装的路径）。当 systemd 可用时，它会停止并禁用单元，移除单元以及受管理的链接/负载，并默认保留 `/etc/tsubasa-sharp`。传入 `--purge` 可移除默认配置目录；卸载程序绝不会移除 `/var/lib/tsubasa-sharp/rollout` 下的 rollout 状态。`/run/tsubasa-sharp` 下的运行时文件由 systemd 管理。自定义配置路径、防火墙规则、`--uri-file` 输出、`--qr-png` 图片以及复制出的分享 URI 不在卸载程序范围内，必须单独移除。

### Windows 服务端与桌面

从归档包或安装位置运行 `uninstall-server.ps1`（或脚本的卸载入口），以移除按用户计划任务 `Tsubasa-Sharp Server` 与服务端文件。手动删除文件前请先停止任务。请单独移除服务端配置以及导出的 URI/二维码图片；任务卸载脚本不会移除你添加的防火墙规则。桌面应用及其捆绑的 CLI 请使用桌面卸载程序（或“应用和功能”）；它不会移除服务端。桌面与服务端的安装彼此独立。

### 桌面、移动端与 CLI 数据

桌面卸载程序会移除已安装的程序，通常保留本地数据；请确认各归档包的提示。桌面配置档案存储位于平台本地应用数据目录下的 `TsubasaSharp/profiles`（Windows 上为 `%LOCALAPPDATA%\TsubasaSharp`，Linux 上为 `~/.local/share/TsubasaSharp` 或 `$XDG_DATA_HOME/TsubasaSharp`）。删除数据根目录前请先查看并备份配置档案。只有在确认操作系统代理不再指向本应用后才移除 `system-proxy-ledger.json`；待处理的 `tunnel-host.journal.json` 应保留到路由/DNS 恢复之后。Android 应用数据（包括配置档案）与 VPN 权限会在卸载应用时移除。卸载应用不会移除任何服务端数据或规则数据集。

只存在于应用内存中的密码会在退出时消失。`TSUBASA_PASSWORD` 之类的环境变量会单独保留在你的 Shell 或配置文件中。卸载客户端不会吊销嵌入在分享 URI 中的凭据：请更改服务端密码（重新生成配置）、更新所有合法客户端，并丢弃旧的分享材料。没有内置账户系统、会话吊销列表或密钥轮换命令。

## 常见问题

**有 Windows 服务或 Linux 服务吗？** Linux 上打包的单元是 systemd 服务。Windows 上服务端是登录时触发的按用户计划任务，不是 Windows 服务，且在该用户登录之前不会运行。macOS 只有 CLI 归档包。

**桌面 GUI 支持 TUN 吗？** 不支持。GUI 提供无捕获与系统代理捕获。在 Linux 与 Windows 上使用需要特权的 CLI `tun` 进行 IPv4 TUN 捕获；macOS TUN 未实现。

**本地代理可以用于 UDP 吗？** 不能。本地混合监听器支持基于 TCP 的 SOCKS5 CONNECT 与有限的 HTTP 代理模式。代理 UDP 只能通过中继/TUN 的 UDP 扩展使用。

**可以导入 Clash/Mihomo/sing-box 订阅吗？** 不能。Tsubasa-Sharp 使用自己严格的客户端配置档案与分享 URI 格式。它不解析第三方配置文件，并且在 UDP 不可用时也不提供通用 TCP/TLS 回退。

**Android/iOS 是可用的 VPN 客户端吗？** Android 有一个生产级 VpnService 数据面引擎，会请求系统 VPN 同意；在本仓库的设置中尚未于物理硬件上验证。iOS IPA 是仅界面的构建，没有 Network Extension，无法建立 VPN。

**为什么代理会忽略我的 FEC/HARQ/重排设置？** `socks5`、`relay` 与 `tun` 的流路径通过 UDP 使用普通的 v2 流投递。外层 FEC/HARQ/重排只适用于直接 `client`/`server` UDP 路径及其受支持的设置；`serve` 只接受基线中继调优。它们不是通用的延迟修复手段。

**如果我忘了服务端密码怎么办？** 它存储在服务端配置中；作为所有者从 `server.json` 读取。客户端配置档案不含密码，因此请从安全的分享 URI 获取或重新输入。如果它已泄漏，请用 `setup server --force` 重新生成并重新签发客户端配置；服务端以新配置重启后旧密码即停止工作。

**它会记录日志或向外回传吗？** 没有内置遥测或云同步。服务端可以观察目标地址、它解析的 DNS 名称、时序与流量体积，详见[安全与隐私](security.md)。客户端只存储本地配置档案与偏好设置。

**完整兼容性列表在哪里？** 参见[协议](protocol.md)与[客户端](client.md)。Fake-TCP、载体选择、仿形流量整形与填充属于库层工作，未接入发布数据通路。本文档描述今天可用的功能，不会把每个库能力都承诺为产品功能。
