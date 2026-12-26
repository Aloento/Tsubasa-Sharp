# 服务端

**简体中文** | [English](../en/server.md) · [项目 README](../../README.zh-CN.md)

Tsubasa-Sharp 的服务端是中继模式（`relay`）：它校验 v2 握手，为客户端通过 TSMS/1 打开的每条流建立到目标地址的 TCP 连接，并转发经认证的 UDP 数据报。服务端不提供 TUN、系统代理或图形界面；这些都在客户端一侧。本页说明如何生成配置、运行 `serve`、启用载体、安装为后台服务以及处理分享机密。

## 运行服务端的方式

| 方式 | 适用环境 | 说明 |
| --- | --- | --- |
| GitHub Release 一键脚本 | Windows、Linux | `install-server-en.ps1`/`install-server-zh-CN.ps1` 与 `install-server-en.sh`/`install-server-zh-CN.sh`。从发布页运行，脚本会验证发布、下载或使用旁侧的匹配服务端归档、按需生成配置、安装后台服务或计划任务，并打印下一步。 |
| 服务端归档内的安装脚本 | Windows、Linux | 归档解压后运行 `install-server.ps1`（Windows）或 `sudo ./install.sh`（Linux）。Linux 的 `install.sh` 只复制二进制、systemd 单元与卸载脚本，不自行启动或启用单元。 |
| 前台 `serve` | 全部平台 | 解压归档后直接运行 `tsubasa-sharp serve --config PATH`。终端关闭即停止，适合手工验证或由你自己的进程管理器托管。 |
| macOS arm64 | macOS | 只提供仅 CLI 的归档（`tsubasa-sharp`、`VERSION`、`BUILD-INFO.txt`、`SHA256SUMS`），没有 launchd 单元或服务安装脚本。 |

服务端归档为 NativeAOT、自包含可执行文件 `tsubasa-sharp`（Windows 为 `tsubasa-sharp.exe`）。发布脚本还会把 gVisor 辅助程序放进归档，它只在 `tun` 命令中使用，`serve` 不依赖它。

## 生成配置

`setup server` 根据参数生成 `server.json`，并打印保密的分享材料：

```sh
tsubasa-sharp setup server --port 443 --host vpn.example.com --name my-server
```

常用选项：

- `--port PORT`：监听与对外公布的端口（默认 443）。
- `--host HOST`：写进分享 URI 的对外主机名或 IP。省略时自动选择第一个可用、非回环、非隧道网卡上的 IPv4 地址（排除链路本地 169.254.0.0/16），否则用 `127.0.0.1` 并给出警告；`--host 127.0.0.1` 也会产生回环警告，此时只有本机客户端能连接。
- `--listen HOST:PORT`：实际绑定地址，默认 `*:PORT`，表示 IPv4 与 IPv6 全部接口（`*` 映射到 IPv6Any 并启用双栈）。只接受 IP 字面量、`*` 或 `localhost` 加端口，不接受其它 DNS 名。
- `--config PATH`：配置文件路径。Linux 默认 `/etc/tsubasa-sharp/server.json`，Windows 与 macOS 默认在用户数据目录下的 `TsubasaSharp/server.json`。
- `--transport udp|fake-tcp|auto`：写入配置的传输载体，默认 `auto`。详见下一节。
- `--uri-file PATH`：把分享 URI 写入仅所有者可读的文件（Unix 上权限 0600），并隐藏终端上的 URI 与二维码。
- `--qr-png PATH`：把包含完整机密的分享 URI 二维码写入 PNG 文件；文本模式仍会打印 URI，除非同时使用 `--uri-file`。
- `--force`：允许覆盖已存在的目标文件；默认拒绝覆盖。
- `--json`：输出一个 JSON 对象（`tsubasa-sharp.setup.server` v1），其中不包含 URI、密码或二维码，仅给出路径与布尔标记。

约束与行为：

- `--config`、`--uri-file`、`--qr-png` 必须是三个不同的路径；二维码载荷超过 2331 个 UTF-8 字节时在写入前返回 `E_SETUP_QR_TOO_LARGE`。
- 生成的文件以原子方式写入，Unix 上权限为 0600；`setup server` 不安装或启动服务、不修改防火墙，也不探测对外可达性。JSON 中的 `serviceManaged`、`lookSiteChecked`、`started` 恒为 false。
- 配置中的随机密码与分享 URI 中的 `secret=` 是同一凭据。终端输出、二维码、`--uri-file` 文件都是机密，请不要贴到 issue、日志或截图中。
- 返回码：0 表示创建成功，1 表示运行/配置失败，2 表示用法错误。

## server.json

`serve` 读取严格的 `tsubasa-sharp.server.config` 版本 1 JSON（最大 64 KiB，见 `src/TsubasaSharp.Cli/ServerConfigFile.cs`）。未知字段、重复字段、缺失字段或越界值都会被拒绝，且错误信息不会回显配置内容。

| 字段 | 说明 |
| --- | --- |
| `schema`、`version` | 固定为 `tsubasa-sharp.server.config` 与 `1`。 |
| `mode` | 固定为 `relay`。 |
| `transport` | 可选：`udp`、`fake-tcp` 或 `auto`；省略时按 `auto` 处理。 |
| `listen` | `{ "host", "port" }` 实际绑定端点；`host` 为 IP 字面量、`*` 或 `localhost`。 |
| `advertise` | `{ "host", "port" }` 对外公布的端点，用于分享 URI。 |
| `name` | 分享中显示的名称，默认 `basic-v1`。 |
| `password` | 预共享密码（32 到 1024 个 UTF-8 字节），由 `setup server` 随机生成并保存在文件中。 |
| `fecGeneration`、`fecRepairs`、`harq`、`reorder` | 基线调优：`16`、`0`、`false`、`false`；其它值被 `serve` 拒绝。 |
| `obfsPrefix` | `off`（默认）、`tls` 或 `random`。启用后中继只接受经过 PSK 混淆的客户端。 |

配置文件包含明文预共享密码，请按机密保管并限制权限。不要手工在示例或 issue 中填入真实密码。`server.json` 的示例由 `setup server` 生成；路径错误、过大或不可读分别返回 `E_SERVER_CONFIG_NOT_FOUND`、`E_SERVER_CONFIG_TOO_LARGE`、`E_SERVER_CONFIG_UNREADABLE`，内容非法返回 `E_SERVER_CONFIG_INVALID`。

## 传输载体

`transport` 决定中继在什么外层上接受会话。同一个 `serve` 进程上的所有载体共享 v2 认证会话、TSMS/1 流、经认证的 UDP 数据报扩展（能力位 `0x100`）、混淆与状态文件。

| 值 | 行为 |
| --- | --- |
| `udp` | 只在 UDP 上监听。 |
| `fake-tcp` | 只在 raw-TCP fake-TCP 上监听。仅 Linux x64/arm64 可用，进程需要 raw socket 与 RST 抑制权限（root，或 `CAP_NET_RAW` 加 `CAP_NET_ADMIN`）。平台或权限不支持时返回 `E_TRANSPORT_UNSUPPORTED`。 |
| `auto`（默认，也是字段缺省值） | 先绑定 UDP；当监听的是 IPv4 地址、且运行时的 raw socket/RST 抑制探测成功时，再在同一端口绑定 fake-TCP，否则保留 UDP 并在日志中说明原因。显式绑定失败返回 `E_TRANSPORT_BIND_FAILED`。 |

`setup server` 默认写入 `auto`。在 Windows、macOS 或没有 raw socket 权限的 Linux 上，`auto` 实际上就是仅 UDP。能力探测结果会缓存，并可在 `doctor` 的 carrier/fakeTcp 信息中查看。

客户端侧（`relay`、`socks5` 与 `tun` 使用的配置档案）用 `--carrier auto|udp|fake-tcp` 选择载体，默认 `auto`，命令行标志覆盖配置档案里的 `carrier`：

- 在支持 fake-TCP 且进程有权限的 Linux 上，`auto` 先尝试 UDP；若中继在 `UdpFallbackDelay`（2 秒）内没有响应，则用最长 5 秒（或剩余握手期限）尝试 fake-TCP，仍失败时回到 UDP 并使用完整的剩余握手期限。
- 在不支持 fake-TCP 的系统上（Windows、macOS、其它 OS），或目标是 IPv6 端点时，`auto` 直接只走 UDP，使用完整的 `HandshakeTimeout`（30 秒）。
- 显式 `fake-tcp` 在平台/权限不支持或 IPv6 端点上会明确失败（库层抛出 `PlatformNotSupportedException`，CLI 返回 `E_TRANSPORT_UNSUPPORTED`），不会静默改用 UDP。
- 会话一旦建立就不会在 UDP 与 fake-TCP 之间热迁移；载体切换发生在重建连接时。
- TUN 通过配置档案的 `carrier` 字段选择中继载体（`tun` 命令没有 `--carrier` 标志）。fake-TCP 要求中继端点位于 `RelayBypassAddresses` 中，使发往中继的原始包绕过 TUN 路由；这条路径只在单元测试与模拟环境中验证，没有完成端到端运行验证。

直接 `client`/`server` 隧道始终是 UDP，并拒绝 `--carrier`。关于 fake-TCP 握手、重传与校验的细节见[协议](protocol.md)。

## 安装为服务

### Linux systemd

服务端归档包含 `tsubasa-sharp.service`、`install.sh`、`uninstall.sh` 与 `INSTALL.txt`。安装后执行：

```sh
sudo tsubasa-sharp setup server --port 443 --host vpn.example.com
sudo tsubasa-sharp rollout bootstrap --version <VERSION> --release-dir /usr/local/lib/tsubasa-sharp/releases/<VERSION>
sudo systemctl enable tsubasa-sharp.service
```

`install.sh` 会复制可执行文件、单元文件与卸载脚本，并建立稳定入口 `/usr/local/lib/tsubasa-sharp/current`，但不会启动或启用单元。`rollout bootstrap` 从本机已安装的负载初始化 rollout 根目录（默认 `/var/lib/tsubasa-sharp/rollout`），把当前安装登记为可信基线并启动服务、等待状态文件出现；它不下载也不校验签名清单，是显式的本地信任根操作，已有 rollout 状态时拒绝覆盖。一键安装脚本 `install-server-*.sh` 会自动完成这些步骤。
Linux 一键安装脚本仅用于首次安装：检测到已有 `/var/lib/tsubasa-sharp/rollout/state.json` 时，它会在改动文件或服务之前失败退出，因为旧 release 仍保持激活。已安装的服务器请使用带签名的 `sudo tsubasa-sharp upgrade --manifest <manifest> --artifact-dir <dir>` 流程升级。

systemd 单元以 `serve --config /etc/tsubasa-sharp/server.json --state-file /run/tsubasa-sharp/status.json` 运行，只保留 `CAP_NET_BIND_SERVICE` 能力、只允许写入 `/run/tsubasa-sharp`，日志写入 journal：

```sh
systemctl status tsubasa-sharp.service
journalctl -u tsubasa-sharp.service -f
```

由于单元使用默认 root 用户读取仅 root 可读的 `server.json`，把配置属主改成别的用户后需要自行调整单元。升级与回滚请使用签名的工作流，细节见[运维与故障排查](operations.md)与 [CLI 参考](cli.md)。

### Windows 后台计划任务

服务端归档中的 `install-server.ps1`（以及发布页一键脚本）为当前用户注册登录时启动的计划任务 `Tsubasa-Sharp Server`，运行 `tsubasa-sharp.exe serve --config <配置路径>`。它不是 Windows SCM 服务，也不能在未登录时运行。`uninstall-server.ps1` 移除任务；Windows 卸载只删除已知的本产品文件，保留安装目录中的无关文件。

```powershell
.\install-server.ps1
Get-ScheduledTask -TaskName 'Tsubasa-Sharp Server'
```

### macOS

macOS arm64 只有仅 CLI 归档，没有服务安装脚本或 launchd 单元。你可以使用自己的 launchd 或进程管理器运行 `tsubasa-sharp serve --config <路径>`。

## 状态与状态文件

`serve` 的 `--state-file` 缺省值按平台决定：

| 平台 | 默认状态文件 |
| --- | --- |
| Linux | `/run/tsubasa-sharp/status.json` |
| Windows | `C:\ProgramData\TsubasaSharp\status.json` |
| macOS | `/Library/Application Support/TsubasaSharp/status.json` |

状态文件使用 schema `tsubasa-sharp.service-state` v1。监听器成功绑定后，`serve` 才会写入 `running` 状态（包含 `pid`、`processStartTimeUtc`、`listen`、`health=unknown`），此后每 5 秒刷新一次；按 Ctrl+C 正常停止时写入 `stopped`。每次写入失败都会让 `serve` 停止中继并报错，不会在写入失败后继续报告运行中。

`tsubasa-sharp status [--json] [--state-file PATH]` 读取状态文件并交叉检查进程是否仍存在：心跳超过 30 秒会被标为 `stale`、状态为 `unknown`，并给出文件缺失、进程不在或文件非法等判断。无论状态是什么，只要生成了报告，`status` 都以 0 退出；用法错误退出 2。状态“running”只证明近期有进程在写心跳，不代表到客户端的 UDP 路径、防火墙或上游目标可达。

## 调优

- **服务端**：`serve` 只接受基线配置：`fecGeneration=16`、`fecRepairs=0`、`harq=false`、`reorder=false`。中继本身不做外层 FEC、HARQ 或重排；其它组合返回 `E_SERVE_PROFILE_UNSUPPORTED`。可以调整的是监听/公布地址、端口、名称、载体与混淆前缀。
- **直接隧道**（`client`/`server` 命令）支持外层的 `--fec`、`--fec-repairs`、`--fec-gen`、`--harq`、`--reorder` 与混淆选项。未显式指定 FEC 且未加 `--basic` 时启用自适应探测：若某一方向连续两轮结论明确的探测中，应答送达率均不超过 50%，该方向的发送端会改用 `fecGeneration=16`、`fecRepairs=8` 并启用 HARQ；零应答或旧版对端不提供到达反馈的轮次不参与判定。
- **SOCKS/relay/TUN**：TSMS/1 流不应用外层 FEC、HARQ 或重排。`socks5 --profile` 会忽略配置档案中的这些字段并在标准错误输出警告一次；中继流量默认不启用混淆，`--obfs` 与配置档案中的 `obfsPrefix` 可以开启 PSK 混淆。

## 分享 URI 与机密处理

`setup server` 生成的分享 URI 形如 `tsubasa-sharp://v1/share?host=...&port=...&name=...&...&env=...&secret=...`。字段与格式版本见[配置](configuration.md)。请记住：

- URI 中的 `secret=` 是预共享密码。URI、终端二维码、`--qr-png` 图片与 `--uri-file` 文件都包含机密。
- `share inspect` / `share export` 只输出脱敏后的结构（密码用非机密占位符代替，`containsSecret=false`），不访问网络、不修改环境或配置档案。`integritySha256` 是不带密钥的完整性校验，不是签名，也不证明来源。
- `share qr` 是机密输出：默认在终端打印完整二维码，`--png PATH` 写入仅所有者可读的图片，`--terminal` 同时打印两者，`--json` 永不输出 URI、密码或二维码内容。二维码载荷上限为 2331 个 UTF-8 字节。
- `profile export ID` 同样默认只输出脱敏结构；只有 `profile export ID --share-uri` 会读取配置档案指向的环境变量，把完整机密 URI 打印到标准输出（标准错误上有警告）。
- 发布签名密钥、Android 密钥库与分享密码不属于同一层信任：前者由维护者持有，后者由你与服务端共同持有。不要把它们存进仓库、配置档案或日志。

更完整的威胁模型与加固建议见[安全与隐私](security.md)。
