# 快速开始

**简体中文** | [English](../en/getting-started.md) · [项目 README](../../README.zh-CN.md)

本页带你从零完成一次连接：安装或运行服务端，连接桌面客户端或 CLI，选择捕获方式，最后验证流量与状态。每个步骤都指向对应的详细页面。

## 环境要求

- **服务端**：Windows x64/arm64、Linux x64/arm64，或 macOS arm64 的仅 CLI 归档包。需要至少一个可被客户端访问的 UDP 端口（默认 443）；启用 fake-TCP 时还需要同一端口的 TCP 流量。Linux systemd 服务布局要求 systemd 与 root；Windows 一键脚本注册当前用户的计划任务。
- **桌面客户端**：Windows x64/arm64、Linux x64/arm64 或 macOS arm64。归档包是自包含的，不需要另装 .NET 运行时。TUN 捕获需要管理员（Windows）或 root（Linux）；Windows 需要 Wintun 适配器，Linux 需要 `iproute2` 与 `resolvectl`（或 `resolvconf`）。macOS 没有 TUN 宿主适配器。
- **命令行客户端**：与服务端相同的 `tsubasa-sharp` 可执行文件；Windows 与 Linux 的服务端归档内含该文件，macOS 只提供 CLI 归档。`tun` 需要提权；`--ipv6`、`--rules`、`--netstack managed` 等选项仅在 `tun` 命令中提供。
- **移动端**：Android 通用 APK（API 31 及以上）；iOS IPA（iOS 15 及以上）是 ad-hoc 签名，隧道需要自行用付费 Apple Developer 团队重新签名，详见下文。
- **发布校验**：从 [GitHub Releases](https://github.com/Aloento/Tsubasa-Sharp/releases/latest) 下载，先按 `SHA256SUMS` 或归档旁的 `.sha256` 校验完整性，并阅读 `SIGNING.txt` 了解签名限制。

## 启动服务端

### 一键安装脚本

发布页提供英文与简体中文脚本：`install-server-en.ps1` / `install-server-zh-CN.ps1`（Windows）与 `install-server-en.sh` / `install-server-zh-CN.sh`（Linux）。脚本会验证发布、安装匹配的服务端归档（若归档已放在脚本旁则直接使用）、在缺少配置时创建配置、安装后台服务或计划任务，并打印下一步。

Linux 一键脚本只用于首次安装启动：检测到已有 rollout 状态时，它会在改动文件或服务之前失败退出（非零退出码）。更新已安装的服务器请使用带签名的 `tsubasa-sharp upgrade --manifest <manifest> --artifact-dir <dir>` 流程，不要重复运行一键脚本。

```powershell
powershell -ExecutionPolicy Bypass -File .\install-server-zh-CN.ps1
```

```sh
sudo bash install-server-zh-CN.sh
```

Linux 上脚本通过 systemd 启用并启动 `tsubasa-sharp.service`，配置位于 `/etc/tsubasa-sharp/server.json`。Windows 上脚本注册登录时启动的按用户计划任务 `Tsubasa-Sharp Server`，它**不是** Windows SCM 服务。脚本不会自动修改防火墙。细节见[服务端](server.md)。

### 手动运行

在解压后的服务端归档目录中：

```sh
tsubasa-sharp setup server --port 443 --host vpn.example.com
tsubasa-sharp serve --config /etc/tsubasa-sharp/server.json
```

`setup server` 默认监听 `*:443`（IPv4 与 IPv6 全部接口）、`transport=auto`，写入仅所有者可读的配置，并把**包含密码**的分享 URI 打印到终端。请把 URI 当作凭据保管；`--uri-file PATH` 可写入仅所有者可读的文件并隐藏终端输出，`--qr-png PATH` 可生成包含完整机密的二维码图片。`--json` 输出永不包含 URI、密码或二维码。

只在本机试用时，可以指定回环地址与自定义配置路径：

```sh
tsubasa-sharp setup server --port 443 --host 127.0.0.1 --config server.json
tsubasa-sharp serve --config server.json --state-file state.json
```

`serve` 只接受基线调优（FEC 代大小 16、修复数 0、HARQ 与重排关闭），其它配置会返回 `E_SERVE_PROFILE_UNSUPPORTED`。默认 `transport=auto` 会在 Linux x64/arm64 上探测 raw socket 与 RST 抑制能力，成功时在同一端口同时绑定 UDP 与 fake-TCP，否则留在 UDP 并记录原因；其它平台只能使用 UDP。

## 连接桌面客户端

1. 下载与你的操作系统和 CPU 匹配的桌面客户端归档包，解压后运行安装脚本：Windows 为 `install.ps1`，Linux 为 `./install.sh`，macOS 为 `zsh install.zsh`。然后启动 TsubasaSharp 应用。
2. 打开**配置档案**页。导入服务端给出的分享 URI（`tsubasa-sharp://v1/share?...`），或新建配置档案并填写服务器主机、端口与密码。拓扑与端口必须与 `server.json` 中的 `advertise` 一致。
3. 密码可以直接在掩码框中输入，也可以通过配置档案指定的环境变量提供（默认 `TSUBASA_PASSWORD`）。配置档案文件只保存环境变量名，不保存密码；保存的密码也不会写入磁盘。
4. 在仪表盘选择配置档案并点击 **Start**。Windows 与 Linux 的全新安装默认捕获方式是 TUN；macOS 没有 TUN 宿主，全新安装默认使用系统代理，设置页隐藏 TUN 选项并给出说明。如果你只想先验证本地引擎，可在**设置**中改为**系统代理**或**无**。
5. 如果选择了 TUN 且应用没有管理员/root 权限，仪表盘或设置页会提示失败，并提供 **Restart as administrator**（以管理员身份重启）按钮；确认操作系统提示后应用会以提权身份重启，再次点击 Start 即可。
6. 停止会话后 TUN 会恢复之前的路由、DNS 与恢复日志状态；系统代理模式会恢复之前的代理设置。

捕获方式、TUN 选项与提权细节见[客户端](client.md)。

## 选择捕获模式

| 模式 | 作用 | 权限与平台 |
| --- | --- | --- |
| **TUN**（Windows/Linux 新安装默认） | 创建虚拟网卡，把应用流量送入内置数据面；TCP 默认由 gVisor 辅助程序终结，UDP 与 DNS 由主进程处理。 | 需要管理员/root；仅 Windows 与 Linux。macOS 没有宿主 TUN 适配器，请选其它模式。 |
| **系统代理** | 把操作系统代理设置指向本地混合代理，只影响遵守系统代理的应用。 | 无需提权；Windows、Linux、macOS。停止时恢复原设置。 |
| **无** | 只启动本地引擎与监听器，由你自行把应用指向本地代理或使用 CLI。 | 无需提权；所有桌面平台。 |

在**设置**中保存 TUN 选项：

- **受管 netstack 回退**（默认关闭）：显式启用后，用进程内的 managed 终结器代替 gVisor 辅助程序；不启用时缺少辅助程序会直接失败，不会静默回退。
- **启用 IPv6**：默认关闭；启用后 TUN 处理 IPv6 流量与 IPv6 DNS 应答，需要操作系统提供 IPv6 路由。
- **规则路径**：对应 `tun --rules PATH`。
- **DNS 设置**：协议可选 UDP、DoH 或 DoT，对应端点及可选的引导 IPv4 地址、TLS 服务器名随模式显示；明文 TCP 与自定义 DoT 端口仅在 CLI 提供。当前启用的加密设置无效时，保存会显示本地化错误且不写入配置。

捕获方式或 TUN 选项只有在没有正在连接或已连接的会话时才能修改；点击保存后立即持久化，并在下一次 Start 或重启会话时生效。GUI 不提供 `--rule-manifest`、`--journal`、`--create-adapter`、`--wintun-dll`、`--linux-dns-backend`、`--relay-ip`、`--mtu`、`--interface`、`--run-seconds`、`--system-dns` 与辅助程序路径等高级 CLI 选项；其它部分校验错误会以 CLI 标准错误输出的末尾文本呈现。这些选项请使用 `tun` 命令。

## 使用 CLI 客户端

对已发布的 CLI 或源码构建：

```sh
export TSUBASA_PASSWORD='the-password-from-setup'
tsubasa-sharp socks5 --profile /path/to/profile.json --listen 127.0.0.1:1080 --carrier auto
```

把支持 SOCKS5 或 HTTP 代理的应用指向 `127.0.0.1:1080`。这个监听器在同一个 TCP 端口上提供无认证的 SOCKS5 与 HTTP 代理，支持 `CONNECT` 与 HTTP 绝对形式请求，不支持 `BIND` 或 UDP ASSOCIATE；目标域名只由中继解析。请让它只监听回环地址。

创建系统 TUN（Windows/Linux 需要提权）：

```sh
sudo tsubasa-sharp tun --profile /path/to/profile.json
```

默认使用 gVisor 辅助程序；`--netstack managed` 显式启用进程内回退，`--ipv6` 启用 IPv6 数据面与 IPv6 DNS 应答。提权 TUN 的完整路径没有在真实提权环境做过端到端验证，建议先用 `--run-seconds 30` 或 `--control` 观察状态。

配置档案也可以在命令行管理：

```sh
tsubasa-sharp profile import --uri <share-uri> --id my-server
tsubasa-sharp profile list
tsubasa-sharp profile use my-server
```

`profile import` 不会保存、打印或写入分享 URI 中的密码，只提示你设置配置档案指定的环境变量。完整命令见 [CLI 参考](cli.md)。

## 移动应用

### Android

从发布页获取 `tsubasa-sharp-android-<version>-universal.apk`，通过 `adb install` 或侧载安装。首次启动时 Android 会请求 VPN 同意，然后可以导入分享 URI 或创建配置档案并启动连接。APK 包含真实的 `VpnService` 隧道引擎，但本次发布**没有在实体硬件上验证**；移动端引擎按 IPv4 故障关闭方式工作，不处理 IPv6 隧道。Android 签名在没有配置 `ANDROID_KEYSTORE_*` 机密时使用每次发布临时生成的演示密钥，签名证书随发布附带（`.cert.pem`/`.cert.der` 与 `android-signing.json`）。

### iOS 与签名要求

发布页提供 `tsubasa-sharp-ios-<version>-selfsigned.ipa`。应用内包含 Network Extension（`NEPacketTunnelProvider`）、应用侧 `NETunnelProviderManager` 桥接与共享 App Group 密钥链，但 IPA 由 `codesign --force --deep --sign -` 做 ad-hoc 签名，没有 Apple Developer 账号或描述文件。**ad-hoc 签名无法在零售设备上激活 Network Extension**，因此未重新签名时这个 IPA 只能用于配置档案管理与查看，不是可用的 VPN 客户端。

要真正使用 iOS 隧道，需要你自己的付费 Apple Developer 团队：为 `io.github.aloento.tsubasharp` 与 `io.github.aloento.tsubasharp.PacketTunnel` 两个 App ID 启用 Network Extensions（`packet-tunnel-provider`）与 App Groups（`group.io.github.aloento.tsubasharp`），生成匹配的描述文件与 entitlement，重新签名应用与 `PlugIns/*.appex`，然后通过 Xcode 或你的分发方式安装。免费团队不能使用 Network Extensions。随发布的扩展也未在设备或完整 Xcode 发布流程中验证，且不通过 App Store 分发。

## 验证连接

- **本地安装**：运行 `tsubasa-sharp version` 与 `tsubasa-sharp doctor`。`doctor` 是离线检查，不联系服务器；它会报告 carrier 与 fake-TCP 能力探测结果。`doctor --json` 适合脚本使用。
- **服务端状态**：运行 `tsubasa-sharp status`（或 `status --json`），或查看状态文件。Linux 服务端默认写入 `/run/tsubasa-sharp/status.json`；`serve` 每 5 秒刷新一次心跳，“运行中”只代表进程在写状态文件，不代表每条网络路径都正常。Linux 上还可查看 `systemctl status tsubasa-sharp.service`，Windows 上查看任务计划程序中的 `Tsubasa-Sharp Server`。
- **网络可达**：确认防火墙允许服务端 UDP 端口；如果使用 fake-TCP，确认同一端口允许 TCP 流量。`doctor` 无法检测远端防火墙。
- **端到端流量**：通过 `socks5` 或系统代理加载一个页面并查看仪表盘计数；TUN 模式下确认路由与 DNS 指向隧道接口，并确认停止后路由与 DNS 已恢复。
- **问题排查**：无法连接时先确认客户端配置的服务器地址/端口、密码环境变量、服务端进程状态与 UDP 可达性；更多症状见[运维与故障排查](operations.md)。

下一步：[服务端](server.md) · [客户端](client.md) · [CLI 参考](cli.md)
