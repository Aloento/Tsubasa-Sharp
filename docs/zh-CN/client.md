# 客户端

**简体中文** | [English](../en/client.md) · [项目 README](../../README.zh-CN.md)

Tsubasa-Sharp 提供桌面 GUI、Android、iOS 与命令行四种客户端形态。它们共享 v2 会话、TSMS/1 流与配置档案格式，但本地入口和平台能力不同。本页说明如何使用每一种，以及各平台的真实边界。

<a id="desktop-gui"></a>

## 桌面 GUI

桌面应用位于发布页的 `tsubasa-sharp-client-<version>-<rid>` 归档：支持 Windows x64/arm64（zip）、Linux x64/arm64（tar.gz）与 macOS arm64（tar.gz）。归档是自包含的 CoreCLR 发布，不需要另装 .NET 运行时，并带有与 CLI 匹配的 `cli/` 目录与 gVisor 辅助程序。

- **安装**：Windows 解压后运行 `install.ps1`；Linux 解压后运行 `./install.sh`；macOS 解压后运行 `zsh install.zsh`。脚本与 `README.txt`、`uninstall.*` 都在归档内。默认 CLI 前缀为 `~/.local`，安装后的应用会自动找到该前缀下的 CLI；若使用自定义 `--prefix`，请通过 `TSUBASA_CLI_PATH` 指向已安装的 CLI 可执行文件后再启动应用。
- **配置档案**：在“配置档案”页导入分享 URI，或手动创建配置档案（服务器主机、端口、FEC/HARQ/重排、混淆、载体、密码环境变量名）。可以保存多个配置档案，下次启动仍然存在；当前激活的配置档案指针与命令行 `profile` 命令共用同一目录（用户本地应用数据下的 `TsubasaSharp/profiles`）。
- **密码**：配置档案文件只保存密码环境变量的名字（默认 `TSUBASA_PASSWORD`）。GUI 可以在掩码框中输入密码供当前进程使用，但不会写入配置档案或 `capture.json`；重启后可通过环境变量提供。
- **连接**：在仪表盘选择配置档案并按 **Start**。仪表盘显示本地引擎状态与流量计数；连接中的错误、退出码与超时在界面中报告。停止后恢复系统代理设置，或由 TUN 子进程恢复路由与 DNS。
- **更新（仅桌面）**：桌面应用的**设置**页提供**更新**卡片。**检查更新**只在点击时执行；它从本仓库最新 GitHub Release（stable 通道）获取已签名的 `update-feed.json`，并用仓库内置信任库（`UpdateTrustStore.Default`，演示密钥，不是通用生产信任策略）校验。可用 `TSUBASA_UPDATE_FEED`/`TSUBASA_UPDATE_CHANNEL` 覆盖更新源或通道；`stable` 以外的通道（例如 `beta` 或 `nightly`）必须显式设置 `TSUBASA_UPDATE_FEED`，否则卡片会在发出请求前报告配置错误；应用启动时不会发出更新请求。若列出较新的桌面资源，**下载并暂存**会重新检查更新源，把归档流式写入私有暂存目录并显示进度，可取消；资源地址以配置的更新源 URL 为基准解析，不使用重定向后的 CDN 目标；它校验大小与 SHA-256，但绝不解包、启动或安装。验证并暂存成功后，卡片会显示归档的本机路径与**打开所在文件夹**按钮（只打开所在目录）；该路径仅在对应已验证暂存结果存在时保留。升级时请退出应用并手动安装较新的桌面发布版本，再用 `tsubasa-sharp version` 确认版本。CLI 没有默认更新源，自定义公钥选项只属于 CLI（见 [CLI 参考](cli.md)）；移动构建没有更新界面。

**日志（Logs）**页面显示当前会话受上限约束的控制器日志，并提供级别与文本筛选。**复制筛选结果**只把当前可见的日志行以纯文本复制到剪贴板，包含按固定格式输出的时间戳和大写级别。**保存日志…**会打开系统保存对话框，把同一份筛选后的纯文本视图以 UTF-8 写入你选择的文件；取消对话框不会写入任何内容。文件只保留控制器日志缓冲区已有的脱敏，仍可能包含会话细节，分享前请检查。剪贴板内容会保留到你替换或清除它为止。

GUI 是纯客户端；服务端通过 `serve` 或后台服务运行。GUI 不暴露所有 CLI 能力：高级选项请使用 `tun`、`socks5`、`relay` 等命令。

<a id="capture-modes"></a>

## 捕获模式（TUN / 系统代理 / 无）

Windows 与 Linux 的全新安装默认选择 TUN；macOS 全新安装默认选择系统代理，旧的 TUN 存储值会归一化为系统代理，设置页不提供 TUN 选项。更改捕获方式前请先停止当前会话。

| 前置条件 | 说明 |
| --- | --- |
| **TUN** | Windows 与 Linux 的新安装默认方式。macOS 没有宿主 TUN 适配器，设置页会隐藏此选项并给出说明（全新安装默认系统代理）。需要管理员/root 权限。创建虚拟网卡，把系统流量送入数据面：TCP 默认交给 gVisor 辅助程序终结，UDP 与 DNS 由主进程处理；系统 DNS 指向隧道内的 DNS 接收地址。 |
| **系统代理** | 无需提权。选择后启用系统代理协调器，让遵守系统代理设置的应用使用本地混合代理；停止会话时恢复之前的代理配置。不遵守系统代理的应用不会生效。 |
| **无** | 不修改系统网络设置，只启动本地引擎与监听器，由你把应用或下游工具指向它。适合只想验证本地代理或设备上已有其它代理工具的情况。 |

TUN 模式下 GUI 可配置的选项（与 `tun` 命令对应）：

- **受管 netstack 回退**（对应 `--netstack managed`，默认关闭）：默认使用随应用提供的 gVisor 辅助程序终结 TCP；只有显式勾选后才会改用进程内的 managed 终结器。
- **启用 IPv6**（对应 `--ipv6`，默认关闭）：处理 IPv6 流量与 IPv6 DNS 应答，需要操作系统提供 IPv6 路由。解析器直接与代理 DNS 层都返回真实地址；非 MATCH 的 `PROXY` 规则会被拒绝，非 MATCH 的 `REJECT` 仅在 DNS 层生效，无法约束后续真实 IP 流。
- **规则路径**（`--rules PATH`）。

**DNS 设置**：协议可选 **UDP**、**DoH** 或 **DoT**（明文 TCP 仅 CLI）。**明文 DNS 服务器**输入只在 UDP 模式下显示，非空时作为 `--dns` 传入。DoH 显示 **DoH URL**；DoT 显示 **DoT 主机**，并使用 CLI 默认端口 853，GUI 不提供自定义端口。加密模式还显示可选的 **Bootstrap IPv4 地址**与 **TLS 服务器名**字段。未启用加密协议对应的字段会以修剪后的草稿保留在 `capture.json` 中，但不会传给 CLI，UDP 会话也会忽略它们。如果已有的 `capture.json` 不可读或含无效值，捕获设置卡会显示警告，启动或重启会按失败关闭处理，不会启动 TUN 或应用捕获，也不会使用明文默认值；保存有效选项或重新选择捕获方式即可替换该文件。

**GUI 中的 DNS 输入校验**：当前启用的加密设置在保存时校验。

- **DoH URL**：无 userinfo、无 `#` 片段的绝对 `https://` URL，1–2048 个字符。桌面拨号器只使用 IPv4 引导地址，因此拒绝 IPv6 字面量端点；请使用 IPv4 地址或主机名。
- **DoT 主机**：不带协议方案或端口的主机名或 IPv4 地址，1–253 个字符；拒绝 IPv6。
- **Bootstrap IPv4 地址**：可选的 1–8 个逗号分隔 IPv4 地址（最多 256 个字符）。留空时，CLI 会在修改路由前解析一次端点主机名。
- **TLS 服务器名**：可选的不带端口主机名，最多 253 个字符；拒绝 IP 字面量。

当前启用的值无效时，保存会显示本地化错误且不改变已存储的首选项。若无效首选项被直接交给 Start 提供器，`DesktopTunSessionService` 会报告 `Invalid TUN preferences. No tunnel was started…`，且不启动任何进程；它绝不会回退到明文 UDP。这些校验与启动参数传递有单元测试；它们不代表真实网络行为已验证，也不覆盖所有解析器。

以下仅 CLI 可用的 TUN 选项不会出现在 GUI：明文 TCP DNS（`--dns-protocol tcp`）、自定义 DoT 端口（`--dot-port`）、`--rule-manifest`、`--journal`、`--create-adapter`、`--wintun-dll`、`--linux-dns-backend`、`--relay-ip`、`--mtu`、`--interface`、`--run-seconds`、`--system-dns` 与 `--gvisor-helper` 路径。其它无效 TUN 输入的校验错误仍可能以 CLI 标准错误输出的末尾文本呈现。

### 桌面 TUN 的运行方式

GUI 的 TUN 会话由 `DesktopTunSessionService` 启动随应用分发的 CLI：

```text
tsubasa-sharp tun --profile <临时目录>/profile.json --control --netstack gvisor|managed [--ipv6] [--rules PATH]
# UDP（仅列表非空时）: --dns LIST
# DoH: --dns-protocol doh --doh-url URL [--dns-bootstrap LIST] [--dns-server-name HOST]
# DoT: --dns-protocol dot --dot-host HOST [--dns-bootstrap LIST] [--dns-server-name HOST]
```

只有所选 DNS 模式的参数会加入：加密模式不会收到 `--dns`，也不会收到未启用协议模式的参数。DoH 或 DoT 的 `--dns-bootstrap LIST` 与 `--dns-server-name HOST` 仅在非空时追加。GUI 的 DoT 使用 CLI 默认端口 853，没有 `--dot-port` 输入。

子进程的 `--control` 在标准输出产生逐行 JSON 事件：`ready`（隧道接口就绪）、周期性 `stats`（活动/累计连接与字节数）与 `stopped`。GUI 在 25 秒内等待 `ready`；会话期间若连续 5 秒没有 `stats`，健康状态会变为 Unhealthy/Blocked；停止时给予 3 秒宽限，并处理子进程退出、超时与取消。每次会话的临时目录只包含非机密的 `profile.json`，会话结束或失败后会被清理；密码只通过子进程的环境变量传递，不出现在命令行参数或日志中。停止后 TUN 子进程会恢复路由、DNS 与代理状态。

## TUN 提权与辅助程序

`tun` 需要操作系统级权限（Windows 管理员；Linux root 或 CAP_NET_ADMIN 等所需能力）。如果 GUI 不是以提权身份运行，点击 Start 选择 TUN 会失败并给出说明，而不会启动子进程。仪表盘与设置页提供 **Restart as administrator**（以管理员身份重启）按钮：

- **Windows**：通过 UAC `runas` 启动同一个可执行文件，保留原始启动参数。
- **Linux**：通过 `pkexec` 重新启动，并转发 `DISPLAY`、`WAYLAND_DISPLAY`、`XAUTHORITY`、`XDG_RUNTIME_DIR` 与 `DBUS_SESSION_BUS_ADDRESS`，同时通过内部环境变量转发调用者的数据目录，使提权子进程继续使用其配置档案、捕获偏好、恢复日志和更新暂存区；如果系统没有 `pkexec`，会提示从终端以 `sudo` 启动。
- **macOS**：没有 TUN 主机实现，不提供捕获提权；请使用系统代理。
原始未提权窗口在等待系统授权期间保持打开，只有提权副本报告其主窗口已打开后才会关闭。授权被取消或提权进程在主窗口打开前退出时，原窗口会保留并显示错误。只要提权进程仍在运行，原窗口会不设就绪截止时间地等待，因此不会在普通超时后又出现第二个窗口。当前仪表盘与设置页命令不提供取消；通过 API 取消的调用方可能无法终止已提权的子进程，因此之后仍可能出现窗口。子进程保持存活却始终不打开窗口时，重启操作会无限等待。关闭原窗口只放弃等待，不会关闭操作系统提权提示或终止已提权子进程；在 Linux 上，原窗口关闭后若仍批准尚打开的 `pkexec` 提示，仍可能启动提权窗口。要停止它，请取消操作系统提示。子进程窗口仍打开时，若就绪标记写入暂时失败会重试并可替换错误的旧标记；仪表盘与设置页同时发起的提权重启共享同一次授权提示和同一次窗口交接。该就绪交接使用合成的就绪通道做了单元测试；真实操作系统提权提示没有在本地验证。

这些操作系统提权提示在本次发布中没有实际执行验证；提权后的完整 TUN 路径（真实路由与 DNS 变更的端到端流程）也只有单元与模拟测试，没有已完成的人工端到端验证。提权子进程写入调用者用户目录的新文件可能归 root/管理员所有；若之后未提权启动无法写入，请修正这些文件的所有者。

**gVisor 辅助程序**：默认 netstack 是 `gvisor`，辅助程序为 `gvisor-helper`（Windows 为 `gvisor-helper.exe`），随 CLI 与桌面应用放在可执行文件旁（桌面归档在应用目录与 `cli/` 下各有一份）。它由主进程通过 stdin/stdout 的长度前缀帧喂入 IP 数据包，为每条被接受的 TCP 流连接本机认证桥接，自己不打开 TUN、不修改系统状态、不记录包内容。缺少辅助程序时 `tun` 直接以 `E_TUN_GVISOR_HELPER` 失败，不会静默改用 managed。`--netstack managed` 或 GUI 的“受管 netstack 回退”是唯一显式的进程内回退方式。

**平台前置条件**：

- **Windows**：需要已有的 Wintun 适配器；可用 `--create-adapter` 创建，`wintun.dll` 位于应用目录或由 `--wintun-dll` 指定。
- **Linux**：需要 root 或 CAP_NET_ADMIN、`iproute2`、`resolvectl`（systemd-resolved）或 `resolvconf`（`--linux-dns-backend resolvconf` 会原子改写 `/etc/resolv.conf` 并记录恢复信息）。使用 `MATCH,DIRECT` 的直连规则还需要 CAP_NET_RAW 以支持 `SO_BINDTODEVICE`。
- **macOS**：没有宿主 TUN 适配器，`tun` 不可用；桌面 GUI 的 TUN 选项在该平台不可用。

恢复日志（默认位于用户本地应用数据 `TsubasaSharp/tunnel-host.journal.json`，或由 `--journal` 指定）记录路由、DNS 与（版本 2）IPv6 设置，启动时若发现上次未正常停止会恢复。schema v1 的旧日志按“IPv6 关闭”读取。恢复步骤见[运维与故障排查](operations.md)。

## Android

- **安装**：`tsubasa-sharp-android-<version>-universal.apk`，通用 arm64-v8a + x86_64 构建，要求 Android API 31 及以上。通过 `adb install` 或文件管理器侧载；不通过 Google Play 分发。
- **功能**：应用可以管理配置档案、导入分享 URI 并启动隧道。首次启动连接时 Android 会显示 VPN 同意对话框。隧道引擎基于 `VpnService`，包含真实的数据面代码。
- **限制**：本次发布未在实体 Android 硬件上验证该引擎。移动端引擎按 **IPv4 故障关闭** 方式工作：不提供 IPv6 隧道，遇到 IPv6 目标不会泄漏为直连。
- **签名**：未配置 `ANDROID_KEYSTORE_*` 机密时，APK 用每次发布临时生成的演示密钥签名；发布附带 `.cert.pem`/`.cert.der`、`apksigner-verify.txt` 与 `android-signing.json` 供核对。换成不同签名密钥后，Android 不能原地覆盖安装。

## iOS 与签名要求

iOS 应用（`net11.0-ios`）中包含两部分：

- **应用侧** `IosSessionService`：按配置档案管理 `NETunnelProviderManager` / `NETunnelProviderSession`，把密码保存在共享 App Group 密钥链（组 `group.io.github.aloento.tsubasharp`），处理状态通知、应用重启后的会话接管、重启与停止。
- **扩展** `TsubasaPacketTunnelProvider`（`NEPacketTunnelProvider`）：通过 `NEPacketTunnelFlow` 读写包，复用与 Android 相同的 `TunDataPlane`、规则引擎、DNS 与 relay 线协议；非机密配置来自 `NETunnelProviderProtocol.ProviderConfiguration`，密码来自共享密钥链。

应用与扩展的 entitlement 都包含 Network Extension（`packet-tunnel-provider`）与 App Groups。

**发布限制**：

- 随发布提供的 `tsubasa-sharp-ios-<version>-selfsigned.ipa` 是 `EnableCodeSigning=false` 后由 `codesign --force --deep --sign -` 做 ad-hoc 签名的构建，没有 Apple Developer 账号、描述文件或公证。**ad-hoc 签名无法授予 Network Extension 权限，零售设备无法激活扩展**，当前 IPA 只能做配置档案管理与查看。
- 要真正使用隧道，需要付费 Apple Developer 团队：为 `io.github.aloento.tsubasharp` 与 `io.github.aloento.tsubasharp.PacketTunnel` 两个 App ID 启用 Network Extensions 与 App Groups 能力，生成描述文件与匹配 entitlement，重新签名应用及 `PlugIns/*.appex`，再通过 Xcode 或你的分发方式安装。免费团队不能使用 Network Extensions。
- 它是手动旁加载/重签的构建，不通过 App Store 或 TestFlight 分发。
- 移动端引擎按 IPv4 故障关闭方式工作：扩展即使请求了 `NEIPv6` 路由，也以 `AllowIpv6=false`/`Ipv6Enabled=false` 运行，不承载 IPv6 隧道。
- 验证范围：`App.iOS.Tests` 的 83 个测试与 `scripts/ci/validate_ios_tunnel.py` 的 149 项静态检查通过，iOS 源码也针对 Microsoft.iOS 引用程序集做过临时编译；但扩展**没有**在设备上或完整 Xcode 发布流程中做过运行时验证。

## CLI 隧道（client、relay、socks5、tun）

### `client` 与 `server`：直连 UDP

```sh
tsubasa-sharp client --listen 127.0.0.1:5000 --server vpn.example.com:443
tsubasa-sharp server --listen 0.0.0.0:443 --upstream 127.0.0.1:8080
```

`client` 在本地 UDP 端口接收应用数据报，每个应用对端都会向 `--server` 建立一条独立的 v2 UDP 会话，并把应答发回原地址；`server` 则把每个会话解密后的数据转发到 `--upstream`。它们仅支持 UDP，不能加 `--carrier`（会报用法错误）。密码来自 `--password` 或 `TSUBASA_PASSWORD`。适合点对点 UDP 转发或调试 v2 会话，不提供 TCP 代理。

### `relay`：本地中继入口

```sh
tsubasa-sharp relay --listen 127.0.0.1:8080 --carrier auto
```

`relay` 在本地接受 v2 中继会话，承载 TSMS/1 流与经认证的 UDP 数据报扩展（能力位 `0x8` 与 `0x100`），把每条流的目标 TCP 连接打开并转发数据报；域名在运行 `relay` 的这台主机上解析。它支持 `--carrier auto|udp|fake-tcp` 与 PSK 混淆（`--obfs`），不做外层 FEC/重排/PQ。`serve` 是给公网使用的托管式中继，`relay` 则是本地临时入口。

### `socks5`：混合 SOCKS5 + HTTP 本地代理

```sh
tsubasa-sharp socks5 --profile /path/to/profile.json --listen 127.0.0.1:1080
```

- 同一个 TCP 端口同时接受无认证 SOCKS5 与 HTTP 代理：首个字节 `0x05` 走 SOCKS5 CONNECT；HTTP 客户端可发送绝对形式的 `http://` 请求或 `CONNECT host:port` 隧道。每个客户端连接处理一个请求；转发时去掉逐跳代理头并重写 Host。
- SOCKS5 支持 IPv4、IPv6 与域名 CONNECT；拒绝 `BIND` 与 `UDP ASSOCIATE`。目标主机名只由中继解析。
- 使用 `--profile PATH` 时从版本 1 配置档案读取服务器、混淆前缀、密码环境变量名与载体；`--listen` 默认变为 `127.0.0.1:1080`（允许端口 0 让系统分配，实际端点由 `--control` 的 `ready` 事件给出）。命令行标志（`--server`、`--listen`、`--password`、`--carrier`、`--obfs-prefix`）覆盖配置档案。配置档案的 FEC/HARQ/重排字段在流模式下被忽略，并在标准错误输出警告一次。
- `--control` 在标准输出产生 NDJSON 事件：`ready`、每 500 毫秒一次的 `stats`、对中继做保留探测流检查后的 `health`（`peerReachable`），以及尽力输出的 `stopped`；人类可读日志留在标准错误。

### `tun`：系统 TUN

```sh
sudo tsubasa-sharp tun --profile /path/to/profile.json --netstack gvisor --ipv6
```

`tun` 创建虚拟网卡并在其上实现本地 TCP 栈（默认 gVisor 辅助程序）、UDP NAT、DNS 拦截与域名规则。常用选项：`--profile PATH`、`--rules PATH`、`--rule-manifest PATH`、`--dns IP[,IP]`、`--relay-ip IP`、`--interface NAME`（默认 `tsubasa0`）、`--mtu N`（默认 1400）、`--journal PATH`、`--wintun-dll PATH`、`--create-adapter`、`--linux-dns-backend resolvectl|resolvconf`、`--system-dns IP[,IP]`、`--run-seconds N`、`--netstack gvisor|managed`、`--gvisor-helper PATH`、`--ipv6`、`--control`，以及 DNS 选项 `--dns-protocol udp|tcp|doh|dot`、`--doh-url`、`--dot-host`、`--dot-port`、`--dns-bootstrap`、`--dns-server-name`。每个选项的含义、默认值与错误码见 [CLI 参考](cli.md)。

行为要点：

- 规则只支持域名类规则：`GROUP`、`DOMAIN`/`DOMAIN-SUFFIX`/`DOMAIN-KEYWORD`（到 `PROXY`/`REJECT`）、只含这些类型的 GEOSITE 与 RULE-SET，以及最后的 `MATCH,PROXY(group)`/`MATCH,REJECT`/`MATCH,DIRECT`。`IP-CIDR`、`IP-CIDR6`、`DST-PORT`、`GEOIP`、`PROCESS-NAME` 等 IP/进程规则会被拒绝。
- 走代理的 TCP 与 UDP 经 TSMS/1 流或经认证的 UDP 数据报扩展发送；UDP 扩展未协商或被拒绝时该流故障关闭，不会泄漏为直连。`MATCH,DIRECT` 或 DIRECT 规则只在平台提供套接字保护器（Linux `SO_BINDTODEVICE`、Windows `IP_UNICAST_IF`/`IPV6_UNICAST_IF` 加绑定上游）时可用。
- DNS 默认 `1.1.1.1,9.9.9.9` 明文 UDP；`--dns-protocol tcp` 使用 TCP；DoH/DoT 始终校验证书与主机名，不回退明文；`--dns-bootstrap` 固定 IPv4 拨号地址，`--dns-server-name` 设置 SNI/Host。`--dns` 不能与 DoH/DoT 同时使用。代理 DNS 使用 fake-IP 并在中继解析；`--system-dns` 可覆盖写入系统的隧道内 DNS 地址。
- `--ipv6` 启用 IPv6 数据面（TCP 走 gVisor，UDP NAT 与 DNS 支持 IPv6 应答；默认 IPv6 隧道地址 `fd00:111:222::1`、前缀长度 126），并要求操作系统提供 IPv6 路由；Windows 与 Linux 的捕获/应用/恢复流程都包含 IPv6 地址、路由与 DNS。
- 停止时恢复路由、DNS 与恢复日志。`--run-seconds` 用于自动定时停止。macOS 没有宿主 TUN 适配器。

## 载体选择

`relay`、`socks5` 与 `tun` 的中继连接都走 `RelayStreamClient`，可选载体为 `auto`（默认）、`udp`、`fake-tcp`。`relay` 与 `socks5` 用 `--carrier` 标志选择（覆盖配置档案）；`tun` 读取配置档案的 `carrier` 字段。桌面 GUI 的配置档案同样带有载体字段。

- `fake-tcp` 只在 Linux x64/arm64 上可用，且需要 raw socket 与 RST 抑制权限；其它平台或 IPv6 端点上显式选择 `fake-tcp` 会报错。
- `auto` 在支持的环境里先发 UDP；中继 2 秒没有响应才尝试 fake-TCP（最多 5 秒或剩余握手期限），再回落 UDP 使用剩余期限（完整握手超时为 30 秒）。在不支持 fake-TCP 的平台或 IPv6 端点上，`auto` 直接使用 UDP 的完整 30 秒。
- 会话建立后不会热迁移；需要重建连接才能改用另一种载体。服务端 `auto` 是否同时监听 fake-TCP 取决于它自己的探测结果，客户端应以实际握手结果为准，并可在 `doctor` 输出中查看本机能力。

载体与协议的内部细节见[协议](protocol.md)，所有选项的完整列表见 [CLI 参考](cli.md)。
