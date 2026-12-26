# 服务端

**简体中文** | [English](../en/server.md) · [项目 README](../../README.zh-CN.md)

Tsubasa-Sharp 的服务端是一个中继：它在 UDP 或 fake-TCP 上终结经过认证加密的 v2 会话，解析客户端请求的目标名称，把 TCP 流与受支持的 UDP 流量转发到目标。服务端还携带可选的 `vpn` 网关配置，用于 `tsubasa-sharp tun --l3-vpn` 的原始 IP 三层隧道。服务端不创建 TUN 设备，不修改本机路由或 DNS，也不提供网络质量报告。本页说明运行方式、配置与服务安装；字段的逐项规则见[配置](configuration.md)。

## 运行方式

| 方式 | 适用平台 | 说明 |
| --- | --- | --- |
| `tsubasa-sharp serve --config FILE` | Windows、Linux、macOS | 前台控制台模式，不需要管理员权限；不安装或启动任何服务 |
| Windows 服务 | Windows x64/arm64 | 由 `install-server-en.ps1`（或本地化的 `install-server-zh-CN.ps1`）一键包装脚本，或解包后的 `install-server.ps1` 注册；服务名 `TsubasaSharpServer`，服务管理器启动 `serve --windows-service` |
| systemd 单元 | Linux x64/arm64 | 由 `install-server-en.sh`（或本地化的 `install-server-zh-CN.sh`）一键包装脚本，或解包后的 `install.sh` 安装，并通过 `rollout bootstrap` 启动与健康检查 |
| 当前用户 CLI | macOS arm64 | `install-server.zsh` 把 `tsubasa-sharp`、配置与指向 CLI 的入口安装到当前用户目录，并打印前台 `serve` 命令；不注册 launchd 守护进程。也可直接 `setup server` 后自行托管 `serve` |

Windows 服务与 systemd 单元在后台运行真正的 v2 + TSMS/1 中继；它们不是仅做转发的占位进程。控制台模式下按 Ctrl+C 会优雅停止中继。

## 生成配置

`setup server` 生成严格校验的 v1 服务端配置，并输出分享信息。默认使用推荐预设：

```sh
tsubasa-sharp setup server --port 443 --host vpn.example.com
```

- `--port PORT`（必填）是新建配置的 UDP 监听端口，也是分享 URI 中的端口。`--listen` 默认是 `*:PORT`（IPv4 与 IPv6 双栈）；`--host` 默认选择首个可用的非回环 IPv4 地址，否则选择 IPv6 地址，仍不可用时回退 `127.0.0.1`。`--host` 必须是合法的分享主机名或 IP 字面量。
- `--preset recommended|upstream-compatible|basic` 默认是 `recommended`：名称 `recommended-v1`、载体 `auto`、`obfsPrefix=tls`（TLS 记录外层混淆）、FEC 生成数/修复数 `16/0`、`harq=false`、`reorder=false`、`postQuantum=require`。`upstream-compatible`（别名 `basic`）是明确回到旧版基线的选项：名称 `basic-v1`、`obfsPrefix=off`、无 Look、载体 `auto`、FEC 16/0、关闭 HARQ/重排、`postQuantum=auto`。显式 `--transport` 或 `--pq` 覆盖预设值。
- `--look-site HOST:PORT` 只在推荐预设下可用：`HOST` 必须是合法 DNS 主机名（不能是 IP 地址），端点经 DNS 解析并优先取 IPv4；会保存 Look 主机名与端点，同时强制 `obfsPrefix=off` 并要求 UDP 兼容载体（`transport=auto` 对 Look 走 UDP）。它与 `--transport fake-tcp`、`upstream-compatible` 或 `--pq off` 组合会被拒绝。该端点只解析、不探测，也没有回退。
- `--config PATH` 指定写入位置。Linux 默认是 `/etc/tsubasa-sharp/server.json`；Windows 与 macOS 默认位于当前用户的配置目录。
- `--name NAME` 覆盖默认档案名；`--transport` 默认 `auto`，可取 `udp`、`fake-tcp`、`auto`。FEC、HARQ 与重排字段在两种预设中保持 16/0 与关闭的基线，因为中继流模式忽略它们；它们仅对直连 UDP 会话生效。
- 命令生成 32 字节的随机密码并写入配置。**文本模式**在终端打印警告、分享 URI 与终端二维码；`--uri-file PATH` 把 URI 写入仅属主可读的文件并抑制终端上的 URI 与二维码；`--qr-png PATH` 把二维码写入仅属主可读的 PNG 文件，终端上仍会给出 URI，除非同时使用 `--uri-file`。`--config`、`--uri-file`、`--qr-png` 必须是不同路径。分享 URI 超过 2331 个 UTF-8 字节时会在写文件前报错 `E_SETUP_QR_TOO_LARGE`。
- `--json` 输出**不含机密**的结果：`shareUri` 为 `null`，`containsSecret` 为 `false`，不打印二维码；结构化结果会告知配置与二维码文件路径、文件是否包含机密，以及警告和后续步骤。
- 目标文件已存在时拒绝覆盖，除非传入 `--force`。Linux 上配置文件与机密文件以 `0600` 写入。

`setup server` 不修改防火墙，不安装或启动服务，不探测 `lookSite`。已有显式配置不受预设变更影响。推荐服务端要求混合后量子会话；旧版本对端或未启用 TLS 混淆的对端应使用 `--preset upstream-compatible`（别名 `basic`；关闭混淆、`postQuantum=auto`）。显式 `--pq` 仍可覆盖预设值；`setup server` 没有单独的混淆选项。分享 URI 与二维码包含明文密码，只能通过安全渠道交给客户端用户。Look/QUIC 未经过上游互操作实测，见下文边界。

## server.json

`serve`、`setup server` 与安装脚本使用同一个严格模式的服务端配置文件（JSON，最大 64 KiB）。未知成员、重复成员、缺失的必填字段、越界数值都会被拒绝，错误信息不会回显配置内容。以下是对应推荐预设的中继配置；`password` 留空，请在部署时填入至少 32 字节的密码（`setup server` 会生成随机密码）：

```json
{
  "schema": "tsubasa-sharp.server.config",
  "version": 1,
  "mode": "relay",
  "transport": "auto",
  "listen": { "host": "*", "port": 443 },
  "advertise": { "host": "vpn.example.com", "port": 443 },
  "name": "recommended-v1",
  "password": "",
  "fecGeneration": 16,
  "fecRepairs": 0,
  "harq": false,
  "reorder": false,
  "obfsPrefix": "tls",
  "postQuantum": "require"
}
```

| 字段 | 规则 |
| --- | --- |
| `schema`、`version`、`mode` | 必须分别为 `tsubasa-sharp.server.config`、`1`、`relay` |
| `listen` | `{host, port}`；`host` 为 IP 字面量、`*` 或 `localhost`；端口 1..65535 |
| `advertise` | `{host, port}`；`host` 为可写入分享 URI 的 IPv4/IPv6 地址或主机名 |
| `name` | 分享档案名称 |
| `password` | 32..1024 字节的预共享密码 |
| `transport` | 可选，`udp`、`fake-tcp`、`auto`；省略时为 `auto` |
| `fecGeneration`、`fecRepairs`、`harq`、`reorder` | 中继模式下必须分别为 `16`、`0`、`false`、`false`，否则 `serve` 报 `E_SERVE_PROFILE_UNSUPPORTED`。中继承载的是 TSMS/1 多路复用流，不对外层会话应用 FEC、HARQ 或重排 |
| `obfsPrefix` | `off`、`tls`、`random`；外层混淆参数，客户端必须匹配。`setup server` 的推荐预设写入 `tls`，`upstream-compatible`/`basic` 写入 `off` |
| `postQuantum` | 可选，`off`、`auto`、`require`；通读原始配置或 `serve` 时省略值为 `auto`。`require` 要求对端完成 ML-KEM-768 升级；`setup server` 的推荐预设显式写入 `require`，`upstream-compatible`/`basic` 写入 `auto`，除非显式传入 `--pq` |
| `lookSite` | 可选，`HOST:PORT`。要求 `obfsPrefix` 为 `off` 且 `transport` 为 `udp` 或 `auto`；解析得到的地址用于 QUIC 外观握手的目的地。`setup server --look-site` 只在推荐预设下写入，不探测对端 |
| `lookShapePath` | 可选，外观形状 JSON 文件；要求已配置 `lookSite` |
| `vpn` | 可选，三层 VPN 网关对象；所有字段必填且一起校验 |

`vpn` 对象包含：`forwarder`（必须为 `"userspace"`）、`clientNetworks`、`allowedNetworks`、`localAddresses`、`mtu`、`maxPacketBytes`、`maxSessions`、`enableIcmpEcho`。地址与网段数组成员最多 256 项、必须唯一且非空。`clientNetworks` 指定分配给隧道客户端的网段，`allowedNetworks` 是允许转发到的目标网段，`localAddresses` 是网关自身拥有的地址（含可回显 ICMP 的地址，由 `enableIcmpEcho` 控制）。这个网关只配合 `tun --l3-vpn` 使用，普通 TSMS/1 中继与代理流不受它影响；未配置 `vpn` 时 `--l3-vpn` 客户端无法建立三层会话。

完整字段规则、预设表、分享 URI 与配置文件的自动生成细节见[配置](configuration.md)。

## 传输载体

- **UDP**（`transport: udp`）：始终可用。中继监听一个 UDP 端口并处理 v2 握手与 TSMS/1 流。
- **fake-TCP**（`transport: fake-tcp`）：在支持平台上必须成功启用，否则 `serve` 失败。中继需要原始 IPv4/TCP 套接字，因此只能使用 IPv4 监听地址。
- **自动**（`transport: auto`）：当监听地址是 IPv4，且当前主机具备 fake-TCP 能力（Linux x64/arm64 原始套接字，或 Windows x64 且 WinDivert 可用）时，在同一端口同时监听 UDP 与 fake-TCP；条件不满足或探测失败时记录原因并只保留 UDP。自动模式不会因为 fake-TCP 不可用而整体启动失败。

fake-TCP 在 Linux 上需要 `CAP_NET_RAW` 与 `CAP_NET_ADMIN`（或 root）以及 `iptables` 或 `nftables`：中继为所用端口插入仅针对该端口的 TCP RST 抑制规则，退出时只删除自己的规则。在 Windows x64 上需要管理员权限以及 `WinDivert.dll` 与已签名的 `WinDivert64.sys` 驱动，发布包把它们放在可执行文件旁；Windows arm64、macOS 及其他平台不支持 fake-TCP。仅支持 fake-TCP 的对端以 `transport: fake-tcp` 运行时，在不支持的平台上会得到 `E_TRANSPORT_UNSUPPORTED`；端口绑定失败为 `E_TRANSPORT_BIND_FAILED`。

载体只承载加密后的 v2 会话，不会把协议变成普通的 TCP 或 TLS 服务；库不提供通用 TCP、TLS 或 HTTP Upgrade 回退。载体细节与客户端选择逻辑见[协议](protocol.md)与[客户端](client.md)。

## 安装为服务

### Windows 服务

可直接用上方 README 中的 `install-server-en.ps1` 命令（已提升权限的 PowerShell），或使用本地化包装器 `install-server-zh-CN.ps1`。包装脚本从最新稳定版发布解析归档、先校验 `SHA256SUMS`，再调用归档内经过校验的 `install-server.ps1`。Windows 的 `-zh-CN` 包装器含 BOM，应作为下载后的文件运行；直接 `irm | iex` 时请使用英文包装器。

压缩包内的 `install-server.ps1` 在提升权限的 PowerShell 中运行：

- 校验 `SHA256SUMS`，把文件复制到 `InstallDir\current`（`InstallDir` 默认 `%ProgramData%\Tsubasa-Sharp\server`），在缺少 `server.json` 时调用 `setup server` 创建，然后注册自动启动的 Windows 服务。服务运行在 **LocalSystem** 下，由服务控制管理器（SCM）直接启动 `tsubasa-sharp.exe serve --windows-service --config ... --state-file ...`；这是真正的 Windows 服务，不依赖用户登录。
- 安装器默认启动服务并打印后续步骤；`-NoStart` 只注册不启动，`-NoService` 只解包文件。可用 `-Port`、`-Listen`、`-HostName` 等参数影响新生成的配置。更新安装会保留已有 `server.json`。
- 卸载使用同目录的 `uninstall-server.ps1`，加 `-PurgeConfig` 才一并删除配置。服务运行时以 `serve.log` 记录日志，状态文件位于安装目录的 `state\status.json`。

### Linux systemd

用上方一键命令 `curl -fsSL https://github.com/Aloento/Tsubasa-Sharp/releases/latest/download/install-server-en.sh | sudo bash`，或使用中文包装器 `install-server-zh-CN.sh`。包装器解析最新稳定版归档、先校验 `SHA256SUMS`，再通过 `sudo bash` 运行归档内经过校验的 `install.sh`，随后完成初始的 `rollout bootstrap`。解包后的归档内还提供 `install.sh`、`uninstall.sh` 与 systemd 单元：

- 直接运行 `install.sh` 只准备文件与配置，不启用、不启动服务，也不执行 rollout。它校验归档的 `SHA256SUMS`，在 `/usr/local/lib/tsubasa-sharp/releases/<VERSION>` 放置版本目录（`tsubasa-sharp` 与可执行的 `gvisor-helper` 并列，供默认 gVisor TUN 定位），把 `current` 链接指向它，并在 `/usr/local/bin/tsubasa-sharp` 建立入口。`--skip-verify` 会同时跳过对辅助程序的校验。
- 一键包装脚本还会调用 `rollout bootstrap --version <VERSION> --release-dir <path>`：写入 rollout 状态、以原子方式更新 `current`，启动 `tsubasa-sharp.service` 并做健康检查。之后可以用 `systemctl status tsubasa-sharp` 与日志查看运行情况。
- 服务单元的 `ExecStart` 固定指向 `/usr/local/lib/tsubasa-sharp/current/tsubasa-sharp`，不写死版本目录。升级与回滚由带签名的 rollout 命令原子地切换指针，不直接覆盖正在运行的版本。
- 单元保留 `CAP_NET_BIND_SERVICE`（绑定低于 1024 的端口）、`CAP_NET_RAW` 与 `CAP_NET_ADMIN`（fake-TCP），地址族允许 IPv4、IPv6 与 `AF_NETLINK`（供 iptables/nft 设置作用域受限的 RST 抑制规则），并设置 `NoNewPrivileges`、`ProtectSystem=strict`。由于 `/etc/tsubasa-sharp/server.json` 通常为 root 所有且模式为 `0600`，服务以默认的 root 身份运行；它是受限的中继服务，不是通用的 root 权限服务。只有 `/run/tsubasa-sharp` 是产品可写路径，日志进入 systemd journal。

### macOS

macOS arm64 的 `install-server.zsh` 为当前用户安装 NativeAOT 的 `tsubasa-sharp`：默认 prefix 为 `~/.local`，配置位于 `~/Library/Application Support/TsubasaSharp/server.json`（缺少时以推荐预设创建，不覆盖已有文件），状态也保存在当前用户目录；脚本建立 `~/.local/bin/tsubasa-sharp-server` 入口并打印前台 `serve --config ... --state-file ...` 命令。它不安装 launchd 守护进程，也不需要 `sudo`；默认端口为 8443。也可以用 `setup server` 生成配置，再以 `serve --config PATH` 在前台或自选的进程管理器下运行。macOS 不提供 fake-TCP 载体，请使用 UDP 或自动载体（自动模式在此退化为 UDP）。

服务安装器的完整选项与卸载步骤见各归档内的 `README.txt`、`INSTALL.txt` 与[运维与故障排查](operations.md)。

## 状态与日志

`serve` 维护状态文件，供 `tsubasa-sharp status` 与桌面/运维工具读取：

- 状态模式为 `tsubasa-sharp.service-state`，版本 1。只有中继监听器成功绑定后才把状态写为 `running`；此后约每 5 秒刷新一次心跳。`running` 记录包含 `pid`、`processStartTimeUtc`、`listen` 以及 `health: "unknown"`；`serve` 不主动探测远端健康。
- 状态写入失败会让中继停止：无法持久记录运行状态时不继续提供服务。
- `serve.log` 写在状态文件所在目录。日志与状态不包含密码或分享 URI。
- 中继退出时把状态写为停止；如果进程崩溃留下旧状态，`status` 会用进程与启动时间证据报告 `unknown` 或 `stopped`，不会把过期心跳当作运行中。详见 [CLI 参考](cli.md)。

`--windows-service` 由 SCM 调用：中继把服务报告为“启动待定”直到监听就绪，接受停止与关机请求，退出时报告 `STOPPED` 与服务退出码。不要直接在终端用这个开关启动服务。

## 机密与分享信息

- `server.json` 包含明文 PSK 密码；限制文件权限，不要把真实配置提交到版本库或粘贴到日志。
- `setup server --json`、`share inspect` 与 `share export` 只输出不含机密的描述：`containsSecret=false`，不读取或输出密码。
- `share qr` 的终端二维码与 `--png` 图片包含密码，生成的 PNG 是机密文件；`share qr --json` 只输出不含二维码内容、URI 或密码的元数据（`containsSecret=true` 仅表示操作处理了机密，`jsonContainsSecret=false`、`terminalQr=false`）。
- 客户端分享 URI 中的密码就是服务端配置的密码；修改服务端密码后，客户端需要更新分享信息或环境变量中的密码。

## 调优与边界

- **后量子**：原始配置省略 `postQuantum` 时为 `auto`，客户端与服务端都支持 `CapPq` 时在基础握手后执行 ML-KEM-768 交换并切换到后量子阶段密钥；`require` 在没有完成升级时失败，`off` 不声明升级；`auto` 也接受没有 `CapPq` 的对端并留在基础会话。`setup server --preset recommended` 显式写入 `require`，`upstream-compatible`/`basic` 写入 `auto`。与上游基础 v2 UDP 的 ML-KEM 交换已在双向回环场景实测。
- **Look 外观**：`lookSite` 与 `--look quic` 只在 UDP 上做 QUIC 风格握手外观；与 `obfsPrefix` 非 `off` 或 fake-TCP 不兼容，`postQuantum=off` 时不能使用。形状文件的 `afterMs` 会被校验但不会作为发送延迟生效；默认外观是两个 1250 字节的数据报（带 ACK 与 ServerHello 的 Initial，随后是 Handshake）。它不提供真实 QUIC/TLS 服务器行为，也没有回退。Look/QUIC 仍是合成 Chrome 风格 ClientHello 对上游捕获形状的测试，尚未通过固定上游 harness 实测。
- **性能与完整性**：中继不对外层流应用 FEC、HARQ 或重排；这些机制属于直接 `client`/`server` 的 UDP 隧道。`serve` 不配置多路径：中继、普通 TUN、`socks5` 与移动端使用单一路径，直接 UDP 客户端的多路径能力见[协议](protocol.md)。已建立的会话不会在载体之间迁移。
- **与上游的关系**：本服务端的配置格式与命令行与上游 tsubasa 不兼容，但固定上游互操作 harness 已在干净回环上实测四条路径并全部通过：基础 v2 UDP + ML-KEM 双向（上游客户端到我们 CLI 服务端，以及我们客户端到上游服务端；均经 FRAG 回显 2048 字节），以及 CapStream 双向（我们的 `UpstreamStreams` harness 到上游 relay，上游 relay 客户端到我们的 CLI relay；UDP 足够，TCP 回显 131072 字节，反向协商能力 `0x9` 包含 PQ）。这些结果不覆盖有损或高延迟网络的时序一致性，也不代表所有能力可互操作；Look/QUIC、fake-TCP、TUN、中继 UDP 扩展 `0x100`、TSMS/1、多路径与 yamabiko 仍未实测。逐项矩阵与 harness 设置见[协议](protocol.md)与[开发](development.md)。
