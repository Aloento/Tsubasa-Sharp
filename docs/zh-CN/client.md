# 客户端

**简体中文** | [English](../en/client.md) · [项目 README](../../README.zh-CN.md)

Tsubasa-Sharp 提供桌面 GUI、Android、iOS 与命令行四种客户端形态。它们共享 v2 会话、TSMS/1 流与配置档案格式，但平台入口、可用捕获方式和权限要求不同。本页说明每种客户端如何使用，以及各平台的真实边界；精确参数见 [CLI 参考](cli.md)。

## 桌面 GUI

桌面应用覆盖 Windows x64/arm64、Linux x64/arm64 与 macOS arm64，是自包含的 Avalonia 应用。

<p align="center"><img src="../../assets/screenshots/profiles-zh.png" alt="配置档案页面" width="900" /></p>
<p align="center">配置档案列表与活动档案</p>

<p align="center"><img src="../../assets/screenshots/profiles-new-zh.png" alt="新建配置档案" width="900" /></p>
<p align="center">新建配置档案：初始方案与常用字段</p>

<p align="center"><img src="../../assets/screenshots/settings-zh.png" alt="设置页面" width="900" /></p>
<p align="center">设置：捕获方式与高级 TUN 选项</p>

### 配置档案

应用与 `tsubasa-sharp profile` 共用同一套配置档案目录（默认位于当前用户的 `TsubasaSharp/profiles` 下）。配置档案保存名称、服务器地址与端口、密码**环境变量名**、FEC 生成与修复数、HARQ、重排、混淆前缀、载体（`carrier`）、是否使用上游流（`upstreamStreams`）与 `lookName`。文件里没有明文密码：应用从你指定的环境变量读取密码。

- **配置档案页面**负责新建、编辑、导入分享 URI/二维码、删除配置档案，并切换活动档案。`carrier`、`upstreamStreams` 与 `lookName` 在这里设置，不在设置页。活动档案带有**活动**标记，不再重复显示“设为活动”。
- 新建档案从**初始方案**的**推荐**（默认）开始：名称 `recommended-v1`、地址 `127.0.0.1:443`、载体 `auto`、`obfsPrefix=tls`、FEC 16/0、HARQ 与重排关闭、无 Look 主机名。**初始方案**选择器（推荐 / 兼容上游版本）只对新档案显示；切到兼容上游版本会关闭混淆、清除 Look 主机名并恢复上游基线，编辑既有档案时选择器隐藏，不会静默覆盖已保存的字段。名称、服务器地址、端口和口令始终直接显示；“显示高级连接选项”后还有档案 ID、密码环境变量名、FEC、混淆、HARQ/重排、载体、`upstreamStreams` 与 `lookName`。已有非默认连接选项或出现校验错误时，高级区域会自动展开。
- 在推荐初始方案下填写合法 `lookName` 会自动把 TLS 混淆设为 `off`；Look 要求混淆为 `off`、载体为 UDP（`udp` 或 `auto`），且不能与 fake-TCP 组合。使用它时连接先走 QUIC 风格外观握手，该路径具备混合后量子保护。
- `upstreamStreams=true` 为 `socks5` 与普通 TUN 选择 `CapStream` 上游风格流层（包含 REPAIR 流级 FEC、pacing、拥塞控制、流控与 DATAGRAM）而不是 `CapTsm`/TSMS/1；默认中继同时提供两种流。真实二进制回环互操作已实测两个方向的 CapStream（本仓库 `UpstreamStreams` 测试入口到上游 `relay.NewServer`，以及上游 `relay.Client` 到本仓库 CLI 中继），上游中继需启用 `Streams:true`，客户端请求 `CapStream`，UDP 即可；详见[协议](protocol.md)。`tun --l3-vpn` 要求 TSMS/1，会在创建隧道前拒绝启用 `upstreamStreams` 的配置档案。
- 导入的分享与已有档案 ID 相同时，界面把**另存为新档案（保留两者）**作为主要操作：保留原档案，为新副本分配带后缀的新 ID 和独立口令；**替换**是标为危险的操作，会更新现有档案及其本次运行口令。
- `profile use` 只切换活动指针，不启动、停止或重启会话。桌面应用的“启动”按钮会在当前活动档案上建立会话。

导入与导出只处理分享信息，不会把密码写入配置档案或秘密无关的导出结果；需要含密码的分享 URI 时请显式使用 `profile export --share-uri` 并保护输出。详见[配置](configuration.md)。

### 捕获方式

在**设置**页选择捕获方式，捕获相关选项都保存在这里。全新安装默认选择 **TUN**（在支持的平台可用）。TUN 的接口、MTU、DNS、规则与适配器选项收在**显示高级 TUN 选项**后，并按平台能力显示；已保存的高级首选项无效时该区域会自动展开并显示警告。


| 方式 | 行为 |
| --- | --- |
| **TUN**（默认） | 启动管理员权限的 `tsubasa-sharp tun` 子进程，创建系统隧道接口，把 IPv4（开启 IPv6 后还有 IPv6）流量交给本地数据面。默认使用 gVisor netstack；可选择托管 netstack |
| **系统代理** | 修改操作系统的代理设置指向本地代理入口，只有遵守系统代理设置的应用会使用它；会话退出或失败时恢复原设置 |
| **无** | 不修改系统路由或系统代理设置；只维持中继会话与状态显示，不提供本地透明代理 |

设置页还提供：IPv6 开关（默认关闭）、是否使用托管 netstack、规则文件路径与规则清单路径、上游 DNS 服务器列表、DNS 传输方式（UDP、TCP、DoH、DoT）、DoH URL、DoT 主机与端口（默认 853）、DNS bootstrap 地址、TLS 服务器名称、中继 IP、MTU（默认 1400）、接口名、系统 DNS 覆盖、Linux DNS 后端、恢复日志路径、Windows 的 Wintun 适配器创建选项与 DLL 路径。输入的校验失败（例如地址列表非法或 URL 不是 HTTPS）会在启动前报错。首选项保存在应用数据目录下的 `capture.json`，其中没有凭据。文件完全不存在时使用该平台的默认捕获设置；现有文件为空、过大、不可读、格式错误、是目录或含非法值时会被报告为无效：设置页显示警告，启动或重启直接失败，不会回退到明文 UDP、系统代理或其他默认捕获。保存有效选项或重新选择捕获模式会重写有效文件并清除警告。捕获模式的切换是串行的：启动期间切换模式、在启动被无效首选项阻止期间更新首选项，或就绪超时后重试，都不会留下孤立的后台进程或重叠的辅助程序；重试会等待上一个辅助程序退出并清理。

TUN 子进程使用与 GUI 相同的捕获设置。GUI 会把 `--netstack gvisor|managed`、`--ipv6`、规则与 DNS 选项等传给 `tun`。GUI **不提供** `--gvisor-helper`、`--l3-vpn`、`--pq`、`--run-seconds` 或明文密码参数：辅助程序按可执行文件位置自动定位；配置档案不保存 `--pq`，连接时按服务端要求与会话默认策略协商。原始 IP 三层 VPN 仅通过 CLI 使用。TUN 子进程同样不接受通过 `--password` 覆盖密码。应用不提供切断系统网络的“断开开关（kill switch）”。

GUI 还会传入 `--control` 与 `--stop-on-stdin-eof`。停止捕获时应用关闭辅助程序的 stdin 请求清理；只有辅助程序以退出码 0 结束时才显示已停止并宣称路由与 DNS 已恢复。非零或未知退出码，或者停止超时，会显示“错误”并明确说明恢复未获确认，不再宣称已清理；若恢复日志仍保留，必须先按运维流程恢复，才能假设流量已绕开隧道。

### TUN 的运行方式与权限

`tun` 创建隧道接口、配置路由与 DNS，然后启动数据面。桌面 GUI 缺少提升权限时不会静默降级：

- **Windows**：通过 UAC `runas` 启动提升的 TUN 子进程。隧道接口由 Wintun 提供，`wintun.dll` 随发布包放在可执行文件旁，也可以设置 DLL 路径。默认创建自己的 Wintun 适配器并在退出时移除；关闭“创建适配器”后会附着到已有适配器。直接访问目标需要 Windows 的套接字保护（`IP_UNICAST_IF`/`IPV6_UNICAST_IF` 与上游绑定）。
- **Linux**：优先通过 `pkexec` 提权并保留经过清理的环境变量；`pkexec` 不可用时提示在终端用 `sudo` 启动应用。需要 root 或 `CAP_NET_ADMIN`、`iproute2` 以及 `resolvectl`（或改用 `resolvconf` 后端）。规则中的直连或 `MATCH,DIRECT` 需要 `CAP_NET_RAW` 以使用 `SO_BINDTODEVICE` 保护上游套接字；没有该能力时会在启动 TUN 前拒绝相应规则。
- **macOS**：需要 root 或系统网络权限。应用通过 utun 控制套接字创建接口，用 `ifconfig`、`route` 与 `networksetup` 接管接口、路由与所有启用的网络服务的 DNS，并在退出时恢复。默认接口名是 `utun`，由内核选择 `utunN`；也可以指定显式规范的 `utunN`（`utun0` 到 `utun65534`，不能有前导零），`auto` 也可接受。读取 macOS 首选项时会把旧版默认值 `tsubasa0` 迁移为 `utun`；其他非法接口名会在保存或启动校验时于提权前被拒绝。
- **提权后的数据目录**：提升权限的子进程通过环境变量与交接信息继续使用发起用户的数据目录，避免以 root 或管理员身份运行时读写另一个用户的配置档案、恢复日志与更新暂存。

进入 TUN 前，应用记录恢复日志（原路由、DNS 与平台状态），在正常退出、异常退出或再次启动时恢复或续做恢复。只有辅助程序干净退出（退出码 0）时界面才报告已停止并恢复；其他退出或超时会明确显示恢复未获确认。具体恢复流程见[运维与故障排查](operations.md)。

### gVisor netstack 辅助程序与托管栈

TUN 子进程有两种本地 TCP 栈实现：

- **gVisor（默认，`--netstack gvisor`）**：由独立的 Go 辅助程序终止 IPv4 与 IPv6 TCP 连接。辅助程序通过标准输入/输出长度前缀帧接收原始 IP 包，经带令牌认证的本地回环桥接把 TCP 流交给 .NET 宿主；它不打开 TUN 设备、不修改路由或 DNS，也不处理 UDP、DNS 或策略。UDP、DNS、TUN 设备、路由、规则与恢复仍由 .NET 进程负责。辅助程序对应六个 RID：`win-x64`、`win-arm64`、`linux-x64`、`linux-arm64`、`osx-x64`、`osx-arm64`，随发布包按 RID 提供。
- **托管栈（`--netstack managed`）**：使用 .NET 进程内置的 TCP 栈，不需要辅助程序；Android 与 iOS 数据面也使用这一实现。GUI 的“托管 netstack”开关对应此选项。

辅助程序的定位顺序是：`--gvisor-helper PATH`（显式指定时只使用该路径）→ 环境变量 `TSUBASA_GVISOR_HELPER` → 可执行文件同目录 → 可执行文件旁的 `native/<RID>/` → 向上最多 8 层祖先目录的 `native/<RID>/` 与 `native/gvisor-helper/bin/<RID>/` → `PATH`。默认名称是 `gvisor-helper`（Windows 为 `gvisor-helper.exe`）。**找不到辅助程序是硬错误**，错误信息会提示安装当前 RID 的辅助程序、设置环境变量或传入选项，不会悄悄改走托管栈。从源码工作区运行时，先运行 `scripts/native/build-gvisor-helper.sh` 构建（传 RID 只构建一个平台）。辅助程序的固定 Go 源码与构建说明见[开发](development.md)。

### DNS 与规则

- 默认上游 DNS 是 `1.1.1.1` 与 `9.9.9.9`，以明文 UDP 查询。可以改用 TCP（端口 53）、DoH（`--doh-url https://...`）或 DoT（`--dot-host HOST`，端口默认 853）。DoH/DoT 始终校验证书与主机名，不回退明文；`--dns-bootstrap` 可固定用于拨号的 IPv4 地址，`--dns-server-name` 可覆盖 TLS/HTTP 服务器名称。DNS 拨号地址会加入系统绕过路由，不经过隧道；`--dns` 不能与 DoH/DoT 参数同时使用。
- 代理流量的 DNS 走 fake-IP，由中继解析域名；规则中的 `MATCH,DIRECT` 会让解析器改用真实 IP 的直连解析。系统 DNS 默认指向隧道内的接收地址，`--system-dns` 可以覆盖，但必须是隧道子网内可用的地址。
- 开启 IPv6 且不使用 fake-IP 时，CLI 会同时为直连与代理两个 DNS 层解析真实的 A/AAAA 记录；此时非末尾的 `PROXY` 域名规则会被拒绝（真实 IP 连接无法再映射回域名），非末尾的 `REJECT` 只在 DNS 应答阶段生效，不能拦截之后直接发往原始 IP 的连接。
- 规则文件接受 `GROUP`、`DOMAIN`、`DOMAIN-SUFFIX`、`DOMAIN-KEYWORD`、仅含这三类域名条目的 `GEOSITE` 与 `RULE-SET`，以及域名规则的 `PROXY`/`REJECT`；结尾 `MATCH` 可指向代理组、`REJECT` 或 `DIRECT`。不存在默认规则文件时，所有流量走内置的中继代理组。完整语法、限制与规则清单见[配置](configuration.md)。

## Android

Android 应用把隧道实现为 `VpnService`：

- 从应用启动连接时，Android 会显示 VPN 连接授权对话框；授权后服务在前台运行并显示通知，连接的是应用当前的活动配置档案。断开连接会移除隧道。数据面引擎严格按配置档案 ID 从目录解析密码，不会回退到另一个同显示名称的档案；切换选择或配置档案后，旧的密码提示失效，避免把口令输入给错误档案。
- 默认同时接管 IPv4 与 IPv6：IPv4 使用默认路由 `0.0.0.0/0`，IPv6 使用 `::/1` 与 `8000::/1` 两条路由。默认的上游 DNS 是 `1.1.1.1`、`9.9.9.9`、`2606:4700:4700::1111` 与 `2620:fe::fe`；设置保存于应用的本机偏好中。
- 默认规则与桌面 TUN 相同：全部流量走本机的中继代理组。数据面使用**内置托管 TCP 栈**，没有 gVisor 辅助程序，也没有桌面那个命令行 `tun` 子进程。
- Android 只使用 UDP 或自动中的 UDP 路径，不支持 fake-TCP；配置档案若固定为 fake-TCP 会在连接前被拒绝。需要中继出站的套接字通过 Android 的套接字保护绕过本机 VPN，避免回环；保护失败会报错而不是直连。
- Android 客户端没有系统代理捕获模式、桌面设置页或更新器。应用停止或系统回收服务时隧道销毁并释放资源。

## iOS 与签名要求

iOS 应用是一个容器应用加一个 Network Extension 数据包隧道扩展。扩展进程读取非机密的配置与配置 ID，从共享 App Group 钥匙串读取密码，建立到中继的会话，并在扩展内部运行与桌面相同的 `TunDataPlane`：

- 设置 IPv4 与 IPv6 两条默认路由（IPv6 使用唯一本地地址与默认路由），一次接管两种地址族。内置规则是全部流量走中继代理组，不支持自定义规则文件。
- 不使用 fake-IP：代理策略的 DNS 问题通过中继的 TCP 连接发给配置的解析器，再以真实 IP 打开 TCP/UDP 流。中继地址可以是 IPv4 或 IPv6 字面量；主机名会在安装隧道设置前解析到可用地址。
- 扩展不是独立命令行进程，不启动 gVisor 辅助程序，使用进程内的托管 TCP 栈。系统的 VPN 状态由 `NETunnelProviderManager`/`NETunnelProviderSession` 驱动；应用重新回到前台时通过单一串行入口接管已经在运行的隧道，不会因重复启动而重复接管。删除配置档案会从共享 App Groups 钥匙串删除对应密码。
- **签名是实际使用的前提**：启动数据包隧道扩展要求应用与扩展两个目标都带有 Apple 授予的 `Network Extension`（`packet-tunnel-provider`）能力以及 App Groups，并用包含这些能力的配置描述文件签名。自行签名（ad-hoc）或自签名的 IPA **无法启动扩展**，即使代码路径完整；此时只能安装并查看界面。仓库发布的 IPA 默认是自签名产物，需要用自己的 Apple 开发者团队重新签名构建后才能连接。密钥派生与签名相关的发布说明见[安全与隐私](security.md)与[开发](development.md)。

## CLI 隧道

命令行提供五种入口，详细参数与 JSON 模式见 [CLI 参考](cli.md)：

| 入口 | 用途 |
| --- | --- |
| `client` / `server` | 点对点直连 UDP 隧道，中转一个固定上游地址；不包含 TSMS/1 流、DNS 或 TUN。支持 `--paths`（1..16，本产品多 UDP 套接字发送）、`--fec`、`--harq`、`--reorder` 与自适应 FEC |
| `relay` | 在本地监听并终结 Tsubasa 客户端会话的代理服务，提供上游流或 TSMS/1 流入口；与中继服务端共享同一套 v2 会话与会话协商代码 |
| `socks5` | 无需特权即可使用的本地混合 SOCKS5/HTTP 代理，默认监听 `127.0.0.1:1080`，可从 `--profile PATH` 或命令行直接提供配置 |
| `tun` | 创建系统隧道接口，支持 Windows/Linux/macOS；默认 gVisor 辅助程序，可选托管栈；支持规则、DNS、IPv6 与原始 IP 三层 VPN 模式 |
| `profile` | 管理共享配置档案目录：创建、列出、查看、设为活动、删除、导入与导出，不启动流量 |

### 配置档案参数与活动指针

`socks5 --profile PATH`、`tun --profile PATH` 以及桌面应用接受的是配置档案文件或共享目录中的文件，不是配置档案 ID。`profile use ID` 只写活动指针供桌面与移动界面使用；命令行入口不会因为活动指针改变而改用另一个配置档案。`profile create` 按预设新建档案，必须提供 `--server HOST:PORT`，可选 `--preset recommended|upstream-compatible|basic`、`--name`、`--look-name`、`--carrier auto|udp|fake-tcp`、`--env`、`--id`、`--overwrite` 与 `--json`；它只保存密码环境变量名，不读取或保存密码。当前没有活动档案时，新创建或导入的档案会成为活动档案。`profile import` 接受分享 URI 或 UTF-8 文件，`--id` 可指定配置档案 ID（没有 `--name` 选项），已存在相同 ID 的配置档案时需 `--overwrite`。

### 载体选择

`socks5` 与 `relay` 可用 `--carrier auto|udp|fake-tcp` 覆盖；`tun` 使用配置档案的 `carrier`；`client` 与 `server` 只支持 UDP。

- **auto（默认）**：客户端先探测本机是否能使用 fake-TCP。若可用且中继是 IPv4，先尝试 UDP 2 秒；失败则尝试 fake-TCP 最多 5 秒；仍失败或超时再回到 UDP，使用剩余的最长 30 秒握手时间。若 fake-TCP 不可用（平台不支持、缺少权限或驱动、或中继为 IPv6），则全程使用 UDP。自动模式不会仅因 fake-TCP 不可用而失败。
- **udp**：只使用 UDP。
- **fake-tcp**：要求本机支持 fake-TCP，且中继是 IPv4 地址；不支持时失败，不回退。Linux x64/arm64 使用原始套接字与针对端口的 RST 抑制规则；Windows x64 使用 WinDivert；macOS、Windows arm64 与其他平台不支持。会话建立后不会在载体之间迁移。

使用 `--look quic --look-name NAME`（或配置档案的 `lookName`）时，连接先经过 QUIC 风格外观握手，该阶段总是 UDP；外观与混淆、fake-TCP 的组合限制见[协议](protocol.md)。

## 平台限制速查

- 桌面 GUI 的 TUN 使用 gVisor 或托管栈；原始 IP 三层 VPN（`--l3-vpn`）、显式 `--pq`、`--gvisor-helper` 与 `--run-seconds` 仅 CLI 提供。原始 IP 三层 VPN 要求托管 netstack，并拒绝 `upstreamStreams=true` 的配置档案。
- Android 不支持 fake-TCP、系统代理捕获或自定义规则文件；iOS 不支持 fake-TCP、系统代理、自定义规则文件或 gVisor 辅助程序，并且扩展启动依赖 Apple 签名授权。
- 任何平台都不提供内核级断网开关；系统代理捕获只影响遵守系统代理设置的应用；不提供真实 QUIC/TLS 回退。与上游 Tsubasa 的互操作范围以[协议](protocol.md)的实测矩阵为准：基础 v2 与 CapStream 已有干净回环实测，Look/QUIC、fake-TCP、TUN 与其他扩展仍未实测。
