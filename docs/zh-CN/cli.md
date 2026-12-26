# CLI 参考

**简体中文** | [English](../en/cli.md) · [项目 README](../../README.zh-CN.md)

`tsubasa-sharp` 是发布包中的 NativeAOT 命令行程序，同一个可执行文件提供中继服务端、本地代理、TUN、配置档案、服务状态、发布与更新命令。每个命令都支持 `tsubasa-sharp COMMAND --help`。需要后台运行的 TUN 不在此列：`tun` 是前台进程，由桌面应用或终端负责启动和停止。

## 约定

- 退出码 0 表示成功，1 表示运行或校验失败，2 表示用法错误（未知命令、缺少参数或非法参数值）。
- 需要密码时优先读取环境变量 `TSUBASA_PASSWORD`；`--password PW` 可覆盖它，但明文密码会出现在进程命令行中，只应在受控环境使用。密码从不会被打印或写入 JSON。
- `--json` 输出结构化结果；**成功与错误均不会包含密码或完整分享 URI**，除非命令明确标注为机密输出。
- `--control` 的 NDJSON 事件写到标准输出，日志与错误写到标准错误；不使用 `--control` 时标准输出只用于命令结果。

## `version`

```text
tsubasa-sharp version [--json]
tsubasa-sharp --version [--json]
```

打印构建与运行环境元数据。`--version --json` 等价于 `version --json`。

## `doctor`

```text
tsubasa-sharp doctor [--json] [--check] [--profile PATH] [--listen HOST:PORT] [--transport udp|tcp] [--recovery [--data-dir PATH]]
```

执行离线预检，检查平台能力、辅助程序、Wintun、fake-TCP（含细节）等。`--check` 是仅报告的自动化模式，不提示也不修复；`--profile PATH` 校验配置文件；`--listen HOST:PORT` 与 `--transport udp|tcp` 检查该地址在检查时刻能否绑定。无法在离线进程检查的项目列在 `notRun`（`runtime-only` 或 `unavailable`），不计为通过。

`--recovery` 增加只读恢复检查（`checks[].id = "recovery"`），只检查 TUN 恢复日志与系统代理恢复账本文件，不检查操作系统的实时路由、DNS 或代理状态，也不确认当前捕获归属；它不创建目录、锁，不恢复或删除任何文件。`--data-dir PATH` 隐含启用该检查，并为记录文件选择数据目录；它覆盖 `TSUBASA_ELEVATION_DATA_DIR`。两个文件都不存在时通过；存在有效待恢复记录时失败 `E_DOCTOR_RECOVERY_PENDING`（活动捕获期间可能是正常状态，停止后重跑）；文件损坏、不可读或数据目录不可用时分别报 `E_DOCTOR_RECOVERY_CORRUPT`、`E_DOCTOR_RECOVERY_UNREADABLE`、`E_DOCTOR_RECOVERY_DATA_DIRECTORY`。JSON 的 `data` 只给出 `dataDirectory`、`tunnelJournal`、`systemProxyLedger` 各自的 `absent`、`present`、`corrupt` 或 `unreadable`，从不输出文件内容。不加 `--recovery` 时行为与输出不变。退出码：0 所有已执行检查通过，1 有已执行检查失败，2 用法错误。

## `status`

```text
tsubasa-sharp status [--json] [--state-file PATH]
```

从服务状态文件报告 `stopped`、`running` 或 `unknown`，并给出证据来源（进程 PID、启动时间、心跳时间与监听地址）。未传 `--state-file` 时使用平台默认路径。无论报告哪种状态（包括 `unknown`）都退出 0；只有用法错误退出 2。状态语义见[服务端](server.md)与[运维与故障排查](operations.md)。

## `profile`

管理桌面/移动界面共享的配置档案目录。`--dir PATH` 可以指向另一个目录（`list` 支持）。目录默认为当前用户的 `TsubasaSharp/profiles`。

```text
tsubasa-sharp profile list   [--json] [--dir PATH]
tsubasa-sharp profile show   [ID] [--dir PATH]
tsubasa-sharp profile use    ID [--dir PATH]
tsubasa-sharp profile delete ID [--dir PATH]
tsubasa-sharp profile import (--uri TEXT | --file PATH) [--id ID] [--overwrite] [--dir PATH]
tsubasa-sharp profile create --server HOST:PORT [--preset recommended|upstream-compatible|basic] [--name NAME]
    [--look-name NAME] [--carrier auto|udp|fake-tcp] [--env ENV] [--id ID] [--overwrite] [--json] [--dir PATH]
tsubasa-sharp profile export ID [--json | --share-uri] [--dir PATH]
```

- **`list`** 列出有效配置档案与无法解析的条目，并用星号标记活动档案。JSON 模式（schema `tsubasa-sharp.profile.list`）包含 `directory`、`active {status,id,message}`、`profiles` 与 `invalid`。`active.status` 为 `none`、`active`、`missingProfile`、`invalidProfile`、`invalidActiveFile`。活动指针损坏或指向不存在的档案时仍会列出其余档案并退出 0。
- **`show [ID]`** 显示不含机密的配置档案对象；省略 ID 时显示活动档案。活动指针缺失或损坏、指定档案不存在或无效时退出 1。JSON schema `tsubasa-sharp.profile.show` 包含 `active`、`profile`、`activeStatus`、`activeId`。
- **`use ID`**（别名 `activate`）校验配置档案，然后以原子写入保存活动指针。它**不会**启动、停止或重启任何客户端进程；`socks5 --profile PATH` 与 `tun --profile PATH` 也不读取这个指针。JSON schema `tsubasa-sharp.profile.use`。
- **`delete ID`** 删除配置档案文件。如果删除的是活动档案，指针会保持不变并报告 `missingProfile`（与应用目录行为一致），不会自动改选另一个档案。JSON schema `tsubasa-sharp.profile.delete`。
- **`import`** 解码恰好一个分享 URI 或 UTF-8 分享文件。配置档案 ID 默认由分享名称生成，`--id` 可覆盖它（没有 `--name` 选项）；目标 ID 已存在时必须加 `--overwrite`。如果目录中尚无活动档案，导入的档案会成为活动档案。**密码不会被保存、打印或放入 JSON**：导入后需要自行设置配置档案引用的环境变量，供 `socks5`、`tun` 与桌面应用读取。JSON 输出含 `activated` 与 `passwordStored: false`（schema `tsubasa-sharp.profile.import`）。
 - **`create`** 按命名预设新建配置档案：默认 `recommended`，等价于 `carrier=auto`、FEC 生成数/修复数 16/0、关闭 HARQ 与重排、`obfsPrefix=tls`；`--preset upstream-compatible`（别名 `basic`）则关闭混淆并保留旧版基线。`--name` 默认是 `recommended-v1` 或 `basic-v1`，ID 默认由名称生成，`--id` 可覆盖；目标 ID 已存在时必须加 `--overwrite`。`--env` 默认 `TSUBASA_PASSWORD`；`--carrier` 覆盖预设载体。`--look-name NAME` 接受合法的 DNS 主机名（不能是 IP 地址），保存该名称并关闭外层混淆；`carrier=auto` 对 Look 仍走 UDP，`fake-tcp` 会被拒绝。客户端档案不保存 PQ 策略。该命令**不读取、生成、保存或打印密码**；如果当时没有活动档案，新档案会成为活动档案。JSON 输出 schema `tsubasa-sharp.profile.create`（`v=1`、`ok=true`、`preset`、`profile`、`activated`、`passwordStored=false`）。
- **`export ID`** 默认与 `--json` 都输出**不含机密**的 `ShareExport`（schema `tsubasa-sharp.share.export`，`containsSecret=false`），不读取任何密码；默认文本把密码显示为 `<redacted>`。`--share-uri` 是**机密输出**：读取该配置档案引用的环境变量，向标准错误打印警告，并把包含密码的完整分享 URI 写到标准输出；不能与 `--json` 同时使用；环境变量缺失或密码无效时失败且不回显密码值。导入与导出都会保留 `carrier`、`upstreamStreams`（仅在为真时写出）与 `lookName`（设置时写出）；不含这些字段的旧分享仍可解析，载体按 `auto` 处理。

配置档案对象包含：`id`、`name`、`serverHost`、`serverPort`、`passwordEnvironmentVariable`、`fecGeneration`、`fecRepairs`、`harq`、`reorder`、`obfsPrefix`、`carrier`、`upstreamStreams`、`lookName`、`active`。`carrier` 为 `auto`、`udp` 或 `fake-tcp`；`upstreamStreams=true` 为 `socks5` 与普通 TUN 选择 `CapStream`（上游风格流层，包含 REPAIR 流级 FEC、pacing、拥塞控制、流控与 DATAGRAM；默认中继同时提供 TSMS/1 与 CapStream）。上游互操作测试已用真实二进制在干净回环上双向验证 CapStream：我们的 `UpstreamStreams` harness 到上游 relay，以及上游 relay 客户端到我们的 CLI relay，均通过 131072 字节 TCP 回显；这是无附加丢包的回环结果，不代表有损或高时延条件下的时序等价性。Look/QUIC 不在这项实测范围内；常规路径为 TSMS/1；`lookName` 是 QUIC 外观服务器的可选名称（关闭时为 `null`）。

运行失败退出 1：非 JSON 模式在标准错误打印 `tsubasa-sharp: CODE: message`；`--json` 在标准输出打印 schema `tsubasa-sharp.profile.error`（`v=1`、`ok=false`、`command`、`code`、`message`）。用法错误退出 2。错误码包括 `E_PROFILE_INVALID_ID`、`E_PROFILE_NOT_FOUND`、`E_PROFILE_EXISTS`、`E_PROFILE_PASSWORD_MISSING`、`E_PROFILE_PASSWORD_INVALID`、`E_PROFILE_ACTIVE_MISSING`、`E_PROFILE_ACTIVE_INVALID`、`E_PROFILE_ACTIVE_INVALID_FILE`、`E_PROFILE_INVALID_PROFILE_FILE`、`E_PROFILE_PRESET_INVALID`、`E_PROFILE_LIMIT_REACHED`、`E_PROFILE_IO_FAILURE`，以及 `E_SHARE_IMPORT_*`、`E_SHARE_URI_*`、`E_PROFILE_EXPORT_*`。

## `setup server`

```text
tsubasa-sharp setup server --port PORT [--host HOST] [--listen HOST:PORT] [--name NAME]
    [--preset recommended|upstream-compatible|basic] [--look-site HOST:PORT] [--pq off|auto|require]
    [--config PATH] [--uri-file PATH] [--qr-png PATH] [--transport udp|fake-tcp|auto]
    [--force] [--json]
```

生成严格 v1 服务端配置并打印分享信息（文本模式含机密；`--json` 不含机密），不安装服务、不启动中继、不修改防火墙、不探测 `lookSite`。默认使用 `--preset recommended`：监听 `*:PORT`（双栈），`--host` 默认选用可用的非回环 IPv4 地址并跳过链路本地地址，没有可用地址时退回 `127.0.0.1` 并警告分享仅限本机；名称 `recommended-v1`、载体 `auto`、`fecGeneration=16`、`fecRepairs=0`、`harq=false`、`reorder=false`、`obfsPrefix=tls`（TLS 记录外层混淆）、`postQuantum=require`。`--preset upstream-compatible`（别名 `basic`）恢复旧版基线：名称 `basic-v1`、载体 `auto`、混淆关闭、无 Look、FEC 16/0、关闭 HARQ/重排、`postQuantum=auto`。显式 `--transport` 或 `--pq` 会覆盖预设值。

`--look-site HOST:PORT` 只适用于推荐预设：要求合法 DNS 主机名（不能是 IP 地址）和 UDP 兼容载体，解析并保存 Look 主机名与端点（优先 IPv4），强制关闭混淆；`auto` 对 Look 走 UDP。它与 fake-TCP、`upstream-compatible` 或 `--pq off` 一起使用会被拒绝；没有探测，也没有回退。Look/QUIC 尚未经过上游互操作实测。Linux 默认配置文件为 `/etc/tsubasa-sharp/server.json`；Windows 与 macOS 默认位于用户配置目录。已存在的文件拒绝覆盖，除非 `--force`。分享 URI 超过 2331 个 UTF-8 字节时报 `E_SETUP_QR_TOO_LARGE`。JSON 成功输出 schema `tsubasa-sharp.setup.server`（版本 1），错误输出 `tsubasa-sharp.setup.server.error`。字段、默认值与机密文件说明见[服务端](server.md)。
## `serve`

```text
tsubasa-sharp serve --config PATH [--state-file PATH] [--windows-service]
```

从严格 v1 配置启动中继（默认 TSMS/1，向请求的客户端提供 CapStream；可带 `postQuantum` 策略、`lookSite`/`lookShapePath` 的 UDP 外观入口以及 `vpn` 的 Layer 3 网关）。通读配置时，省略 `transport` 或 `postQuantum` 均为 `auto`；`setup server --preset recommended` 会写入 `obfsPrefix=tls` 与 `postQuantum=require`，`upstream-compatible`/`basic` 写入 `postQuantum=auto`，显式 `--pq` 覆盖两者。中继模式要求 `fecGeneration=16`、`fecRepairs=0`、`harq=false`、`reorder=false`，否则报 `E_SERVE_PROFILE_UNSUPPORTED`；流模式不应用这些外层字段。可以前台运行；它不是服务安装器，也不探测 `lookSite` 或管理 TUN。普通控制台运行无需管理员，绑定特权端口或启用 fake-TCP 可能例外。默认状态文件位于平台默认路径，`--state-file` 可覆盖；状态以 schema `tsubasa-sharp.service-state` 版本 1 写入，监听绑定后才写 `running`，每 5 秒刷新，退出写 `stopped`。状态写入失败会停止中继。`serve.log` 位于状态文件所在目录，不记录密码或分享 URI。`--windows-service` 由 SCM 调用，报告启动待定、就绪、接受停止/关机并报告最终服务状态。退出码：0 正常，1 配置/监听/状态/运行/服务失败，2 用法错误。配置字段见[配置](configuration.md)。

## `share`

```text
tsubasa-sharp share inspect (--uri TEXT | --file PATH) [--json]
tsubasa-sharp share export  (--uri TEXT | --file PATH) [--json]
tsubasa-sharp share qr      (--uri TEXT | --file PATH) [--png PATH] [--terminal] [--json] [--force]
```

- **`inspect` 与 `export`** 校验恰好一个分享 URI 或文件并输出**不含机密**的描述，二者输出相同：文本来自 `ShareExport.ToText`（密码以 `<redacted>` 显示），JSON 的 schema 为 `tsubasa-sharp.share.export`、`schemaVersion=2`、`containsSecret=false`、`encrypted=false`，含警告、`profile`（包括 `carrier`）与 `integritySha256`。旧版 `schemaVersion=1` 导出仍有效，缺失的载体按 `auto` 读取。它们不打印 URI 或密码，不生成二维码、不保存配置档案、不修改环境或访问网络。错误退出 1，`--json` 输出 schema `tsubasa-sharp.share.error`，代码为 `E_SHARE_URI_*` 或 `E_SHARE_IMPORT_*`。
- **`qr`** 是**机密输出**：把完整分享 URI（含密码）渲染为二维码。文本模式默认在终端打印终端二维码并给出警告；`--png PATH` 改写仅属主可读的原子 PNG 而不再打印终端二维码，`--terminal` 可同时打印两者；已存在 PNG 需 `--force` 才覆盖；`--png` 不能与 `--file` 相同。渲染失败使用 `E_SHARE_QR_TOO_LARGE`（最多 2331 UTF-8 字节）、`E_SHARE_QR_PNG_EXISTS`、`E_SHARE_QR_PNG_WRITE_FAILED` 等代码且不回显机密。`--json` **从不打印**终端二维码、URI、密码或负载字节（与 `--terminal` 同用时 JSON 优先）；JSON 成功 schema `tsubasa-sharp.share.qr`，含 `containsSecret=true`（表示操作处理了机密）、`jsonContainsSecret=false`、`terminalQr=false`、`pngWritten`、`pngPath`、`pngContainsSecret` 与警告。

## `client` / `server`：直连 UDP 隧道

```text
tsubasa-sharp client --listen HOST:PORT --server HOST:PORT --password PW [options]
tsubasa-sharp server --listen HOST:PORT --upstream HOST:PORT --password PW [options]
```

`client` 绑定本地 UDP 套接字，把每个应用对端的数据报经 v2 隧道转发到服务端地址；`server` 解密后转发到 `--upstream` 指定的 UDP 目标并回传应答。它们只提供这个点对点 UDP 隧道，不使用 TSMS/1、流、DNS、TUN 或目标名称解析。密码省略时使用 `TSUBASA_PASSWORD`。

| 选项 | 说明 |
| --- | --- |
| `--fec[=N]` | 显式固定外层 FEC，每代 N 个修复（默认 1） |
| `--fec-repairs N` | 每代修复数 0..256；`0` 关闭 FEC 与自适应探测 |
| `--fec-gen N` | 每代源符号数 1..256，默认 16 |
| `--harq` | 与 FEC 一起启用：收到 NACK 时发送新的修复符号并请求缺失符号；默认关闭 |
| `--reorder[=DEPTH\|Nms]`、`--reorder-depth N`、`--reorder-hold MS`、`--reorder-late MS` | 接收端按内层 DATA/FRAG 序列重排，默认关闭。深度默认 256（1..1048576，向上取 2 的幂且至少 8），等待默认 40 ms（1..60000），迟到窗口默认 1000 ms（0..600000，0 丢弃迟到数据） |
| `--basic` | 关闭自适应探测，使用纯 DATA/FRAG，不启用 FEC |
| `--paths N`（仅 client） | 打开 N 条本地路径（1..16，默认 1），每条路径一个 UDP 套接字并发送报告/保活 |
| `--carry N`（仅 client） | 声明可同时承载流量的最大路径数（0..16，0 表示不限） |
| `--obfs`、`--obfs-prefix STYLE` | 启用外层混淆（所有命令支持）；STYLE 为 `none`、`random`（默认，随机 5 字节前缀）或 `tls`（`17 03 03` 加长度） |
| `--pq off\|auto\|require` | CapPq 协商策略，默认 `auto` |

**自适应 FEC（默认开启）**：当没有显式指定 `--fec`、`--fec-repairs`、`--harq`、`--basic` 等固定设置时，每个方向独立自适应。接收端检测到严重丢包后，通过经认证的私有信号通知该方向的发送端；该发送端在**连续两轮结论明确且应答送达比例至多 50%** 的严重丢包后开启外层 FEC 与 HARQ。零应答或对端不支持到达反馈时无法下结论，不触发切换。切换是单向闩锁，不会因时间重新关闭。`--basic` 与 `--fec-repairs 0` 会关闭探测。这只适用于这里的纯 UDP 数据报会话；`relay`/`socks5`/`tun` 使用的 TSMS/1 流不应用外层 FEC。

这里的 `--basic` 是直连 UDP 命令的固定选项，与 `setup server`/`profile create` 的 `--preset upstream-compatible`（别名 `basic`）不是同一个参数。直连 `client`/`server` 的 `--pq` 默认仍是 `auto`；推荐预设只改变 `setup server` 与 `profile create` 的初始配置。

## `relay`

```text
tsubasa-sharp relay --listen HOST:PORT --password PW [--carrier udp|fake-tcp|auto]
    [--obfs] [--pq off|auto|require]
    [--look quic --look-site HOST:PORT [--look-shape PATH]]
```

在本地监听并终结 Tsubasa 客户端会话的代理入口。它同时提供 `CapStream 0x8`（上游风格流层，包含 REPAIR 流级 FEC、pacing、拥塞控制、流控与 DATAGRAM）与 `CapTsm 0x1000`（TSMS/1），由客户端请求选择；支持 `CapPq` 混合后量子协商（默认策略 `auto`）与可选的私有 UDP 数据报能力 `0x100`；目标名称由它解析。它不应用直接 UDP 会话的外层 FEC、HARQ 或重排；中继 UDP 扩展 `0x100` 不等同于 CapStream DATAGRAM。

- `--look quic` 使用 QUIC 外观握手并以 QUIC 1-RTT 短头部数据报承载会话；它与 `--obfs` 互斥（外观替换混淆），不能与 fake-TCP 或 `--pq off` 组合，且只通过 UDP 工作。`--look-site HOST:PORT` 指定真实站点的 UDP 地址（通常是 HTTP/3 服务）：不携带本中继外观握手的 UDP 数据报会作为普通 UDP 数据报转发到该站点，使非 Look 流量有真实目的地；中继只转发数据报，不探测站点或终止其 TLS。`--look-shape PATH` 是 `schemaVersion` 为 1 的校准 JSON，第一个有效样本设置服务器首包数据报的大小、包类别与填充；默认是两个 1250 字节数据报（带 ACK+ServerHello 的 Initial，随后是 Handshake）。`afterMs` 会被校验但不会作为发送延迟生效。
- `--carrier auto`（默认）先使用 UDP；连接无响应且本机 fake-TCP 探测可用时尝试 fake-TCP，否则留在 UDP；`udp` 与 `fake-tcp` 固定载体，不可用时不回退。

## `socks5`

```text
tsubasa-sharp socks5 --listen HOST:PORT --server HOST:PORT --password PW [options]
tsubasa-sharp socks5 --profile PATH [--listen HOST:PORT] [--server HOST:PORT] [--password PW] [options]
```

在单个 TCP 端口上提供**无认证的混合 SOCKS5 + HTTP 代理**：SOCKS5 支持 CONNECT（IPv4、IPv6 与域名）；HTTP 支持 CONNECT 与单条 absolute-form 的明文 HTTP/1.x 请求。BIND 与 UDP ASSOCIATE 被拒绝；一个 HTTP 连接只处理一条请求，不提供 keep-alive 或 WebSocket 升级。目标域名始终由远端中继解析。默认监听 `127.0.0.1:1080`。`--profile PATH` 读取配置档案中的服务器、混淆、密码环境变量、载体、`upstreamStreams` 与 `lookName`；命令行 `--server`、`--carrier`、`--password` 等优先。`--carrier` 可取 `udp`、`fake-tcp`、`auto`（默认 `auto`）。`--look quic --look-name NAME` 启用 QUIC 外观并以 NAME 作为 ClientHello 的 SNI；`--look` 替换 `--obfs`，不能与混淆组合。配置档案中的 FEC/HARQ/reorder 在流模式下只校验、不应用并给出警告；`--pq off|auto|require` 设置后量子策略，Look 天然使用 `CapPq` 并拒绝 `--pq off`。

**`--control`** 在标准输出写 NDJSON 事件，日志仍在标准错误：

- `ready`：监听器已绑定（若启用系统代理，也已在应用系统代理之后）发出；
- `stats`：每 500 毫秒一次的计数器，含 `v=1`、`event`、`timestampMs`、`activeConnections`、`totalConnections`、`bytesUp`、`bytesDown`；
- `health`：对中继做保活探测后的 `peerReachable`，收到经认证中继对预留探测流的应答时为 `true`（被拒绝也计为可达）；
- `stopped`：尽力发出的终止事件。

只发送这些事件。没有 `--control` 时标准输出不被占用。

**`--system-proxy [--system-proxy-data-dir DIR]`** 在监听器就绪后应用本机手动系统代理，并在会话退出（包括 Ctrl+C 或失败）时恢复原设置。恢复账本在修改系统设置前写入，使用与桌面应用相同的平台后端与共享账本；启动时会先恢复遗留账本。不使用该选项时不会读取或修改操作系统代理设置。

## `tun`

```text
tsubasa-sharp tun --profile PATH [--password PW] [--rules PATH] [--rule-manifest PATH]
    [--dns IP[,IP]] [--relay-ip IP] [--interface NAME] [--mtu N] [--journal PATH]
    [--wintun-dll PATH] [--create-adapter] [--linux-dns-backend resolvectl|resolvconf]
    [--system-dns IP[,IP]] [--run-seconds N] [--dns-protocol udp|tcp|doh|dot]
    [--doh-url https://HOST/PATH] [--dot-host HOST] [--dot-port PORT]
    [--dns-bootstrap IP[,IP]] [--dns-server-name HOST]
    [--netstack gvisor|managed] [--gvisor-helper PATH] [--ipv6]
    [--l3-vpn] [--l3-address IP] [--l3-ipv6-address IP] [--control]
    [--stop-on-stdin-eof] [--pq off|auto|require]
```

以前台进程创建系统隧道。`--profile PATH` 是配置档案文件路径，提供服务器、载体、混淆、密码环境变量、`upstreamStreams` 与 `lookName`；配置档案缺失或无效、规则错误或选项不合法时会在创建设备或修改系统状态前失败。

`--stop-on-stdin-eof` 选择在标准输入到达 EOF 时请求正常取消。桌面辅助程序会传入该开关，关闭它传给子进程的 stdin 即触发清理。未带该开关时，关闭或重定向的 stdin 会被忽略，自动化会继续运行直到收到取消信号或 `--run-seconds` 到期。

### 本地 TCP 栈与 IPv6

- `--netstack gvisor`（默认）使用 Go 编写的 gVisor netstack 辅助程序终止 TCP；`--netstack managed` 使用进程内的托管 TCP 栈。两者都处理 IPv4 TCP，并在 `--ipv6` 下处理 IPv6 TCP。`--gvisor-helper PATH` 仅在 gVisor 模式下有效。
- gVisor 辅助程序的查找顺序：显式 `--gvisor-helper` → `TSUBASA_GVISOR_HELPER` → 可执行文件旁 → 可执行文件所在目录向下与向上最多 8 层的 `native/<RID>/` 与 `native/gvisor-helper/bin/<RID>/` → `PATH`。缺失是硬错误，不会回退到托管栈。当前平台 RID 为六者之一：`win-x64`、`win-arm64`、`linux-x64`、`linux-arm64`、`osx-x64`、`osx-arm64`。辅助程序只终止 TCP，UDP、DNS、TUN 设备、路由、策略与恢复由宿主完成。
- `--ipv6` 开启 IPv6 数据包处理（gVisor 或托管栈处理 TCP、UDP NAT 与 DNS）并返回 IPv6 DNS 应答；它依赖平台提供的系统 IPv6 路由。默认关闭。Android 与 iOS 的 VPN 宿主默认开启 IPv6。关闭 fake-IP 而使用真实地址解析时，CLI 同时为直连与代理两个 DNS 层解析真实的 A/AAAA；该模式拒绝非 `MATCH` 的 `PROXY` 域名规则，非 `MATCH` 的 `REJECT` 只在 DNS 应答阶段生效，不拦截之后直接发往原始 IP 的连接。
- UDP 与 DNS 不经过 gVisor；DNS 由宿主的解析器处理，代理策略的 UDP 经认证的中继数据报扩展转发。

### 规则

- 默认规则是 `GROUP g type=manual nodes=relay selected=relay` 与 `RULE MATCH,PROXY(g)`，全部流量走中继代理组。
- `--rules PATH` 读取不超过 1 MiB 的规则文件。接受 `GROUP`；`DOMAIN`、`DOMAIN-SUFFIX`、`DOMAIN-KEYWORD`；只含这三类域名条目的 `GEOSITE` 与 `RULE-SET`；域名规则的动作可为 `PROXY` 或 `REJECT`；最后一条必须为 `MATCH,PROXY(group)`、`MATCH,REJECT` 或 `MATCH,DIRECT`。
- 非结尾 `DIRECT` 被拒绝。`MATCH,DIRECT` 仅在当前操作系统能构造捕获上游套接字的保护时允许：Linux 使用 `SO_BINDTODEVICE`，Windows 使用 `IP_UNICAST_IF`/`IPV6_UNICAST_IF` 与上游绑定；否则在启动隧道前失败。存在 `MATCH,DIRECT` 时解析器默认真实 IP 直连 DNS，否则代理 DNS 使用 fake-IP 并由中继解析。
- 不支持的条目包括混合或仅 IP 的 `RULE-SET`、含 `DOMAIN-REGEX` 的 `GEOSITE`、`IP-CIDR`、`IP-CIDR6`、`DST-PORT`、`GEOIP`、`PROCESS-NAME`。`--rule-manifest PATH` 引用本地规则包清单（哈希校验，不下载）并配合 `--rules`；不可读或校验失败报 `E_TUN_RULES_UNREADABLE` / `E_TUN_RULE_DATA_INVALID`。

### DNS

- `--dns IP[,IP]` 指定明文上游解析器，默认 `1.1.1.1,9.9.9.9`。默认 `--dns-protocol udp` 走端口 53；`tcp` 走端口 53。`doh` 需要 `--doh-url https://HOST/PATH`，`dot` 需要 `--dot-host HOST`（端口由 `--dot-port` 指定，默认 853）。只给 `--doh-url` 或 `--dot-host` 且未显式指定协议时自动采用对应协议。DoH/DoT 始终校验证书与主机名，失败不回退明文。`--dns` 不能与 DoH/DoT 选项同时使用。
- `--dns-bootstrap IP[,IP]` 固定拨号地址（IPv4），不通过 DNS 再解析主机名；`--dns-server-name HOST` 设置 TLS 证书校验与 HTTP 使用的服务器名称。未提供 bootstrap 时主机名在修改路由前解析一次；拨号地址自动加入操作系统绕过路由，永不经过 TUN。`--relay-ip IP` 必须是 IPv4，用于中继连接与绕过路由；省略时在修改路由前从配置档案的服务器解析一次。
- 系统 DNS 默认指向隧道内的接收地址（隧道地址 + 1）；`--system-dns IP[,IP]` 可覆盖，但地址必须是隧道子网内可用的主机，不能是隧道地址、上游解析器或中继绕过地址。Linux 的 `--linux-dns-backend` 默认 `resolvectl`（按链路设置），也可用 `resolvconf`（原子改写 `/etc/resolv.conf` 并记录原符号链接或文件，退出时恢复；在隔离的命名空间中同样工作）。关闭 fake-IP 且使用真实地址解析时（例如 `--ipv6` 下的真实 A/AAAA 解析），直连与代理两个 DNS 层都会被配置；此模式下非 `MATCH` 的 `PROXY` 域名规则被拒绝，非 `MATCH` 的 `REJECT` 只在 DNS 阶段生效。

### 平台、截断与恢复

- **Windows**：使用 Wintun。默认加载可执行文件旁的 `wintun.dll`，`--wintun-dll PATH` 可覆盖；默认附着已有适配器，`--create-adapter` 创建自己的适配器并在退出时移除。需要管理员权限。
- **Linux**：需要 root 或 `CAP_NET_ADMIN`、`iproute2` 以及 `resolvectl`（或 `resolvconf`）；使用 `SO_BINDTODEVICE` 的直连规则额外需要 `CAP_NET_RAW`。
- **macOS**：需要 root 或系统网络权限；通过 utun 控制套接字创建接口，并以 `ifconfig`、`route`、`networksetup` 接管接口、路由与所有启用网络服务的 DNS。
- 默认接口名为 `tsubasa0`（Linux/Windows）或 `utun`（macOS，内核选择 `utunN`）；`--interface NAME` 覆盖。`--mtu N` 默认 1400。`--journal PATH` 覆盖恢复日志位置。`--password PW` 覆盖环境变量中的密码（会出现在进程命令行，优先使用环境变量；密码不会打印）。
- 进入 TUN 前记录恢复日志（原路由、DNS、适配器状态），退出、失败或收到取消信号时恢复；启动时若发现遗留日志会先恢复。`--run-seconds N`（1..86400）把超时链接到取消并执行同样的清理。

### 原始 IP 三层 VPN（`--l3-vpn`）

`--l3-vpn` 把 TUN 切换为承载完整 IPv4/IPv6 原始 IP 包的**三层 VPN**：TCP、UDP 与发往网关拥有地址的 ICMP echo 包经认证的中继流转发，转发范围由服务端 `vpn` 网关的允许列表决定。它只支持托管 netstack（`--netstack managed` 必须显式指定），关闭 fake-IP、规则引擎与进程内 DNS 拦截；系统 DNS 保持在配置的绕过路径，除非使用 `--system-dns`。`--l3-address IP` 默认 `10.111.222.1`；同时使用 `--ipv6` 时可加 `--l3-ipv6-address IP` 指定 IPv6 身份。代理的 UDP 依赖经认证并协商成功的中继数据报扩展，对端不支持或拒绝时失败（不回退直连）；`DIRECT` 的 TCP/UDP 需要有效的套接字保护；代理流永不回退直连。它要求 TSMS/1，因此会拒绝 `upstreamStreams=true` 的配置档案；外观（`lookName`）自带混合后量子保护，`--pq off` 会被拒绝，`auto`/`require` 满足要求。服务端没有对应的 `vpn` 网关配置时无法使用。

### 控制事件与错误

`--control` 在标准输出写 NDJSON：`ready`（`command=tun`、`interface`、`netstack`、`ipv6`、`server`）、周期性 `stats`（`timestampMs`、`activeConnections`、`totalConnections`、`bytesUp`、`bytesDown`）与 `stopped`；日志与错误在标准错误。错误码包括 `E_TUN_RULES_UNREADABLE`、`E_TUN_RULE_DATA_INVALID`、`E_TUN_RULES_INVALID`、`E_TUN_RULES_UNSUPPORTED`、`E_TUN_RELAY_ADDRESS`、`E_TUN_OPTIONS_INVALID`、`E_TUN_RUN_FAILED`、`E_TUN_STOP_FAILED`、`E_TUN_RESTORE_PENDING`。退出码 0 表示干净停止，1 表示运行错误，2 表示用法错误。

桌面端停止时若辅助程序以非零退出码或未知退出码结束，或者超时，界面会显示“错误”并明确说明恢复未获确认，不再宣称路由和 DNS 已恢复；保留的恢复日志必须按运维流程处理，不能直接假设系统已清理。

## `upgrade` / `rollback` / `rollout`

```text
tsubasa-sharp upgrade --manifest PATH --artifact-dir DIR [--version SEMVER] [--root DIR] [--public-key FILE] [--key-id ID] [--json]
tsubasa-sharp rollback [--root DIR] [--public-key FILE] [--key-id ID] [--json]
tsubasa-sharp rollout status [--json]
tsubasa-sharp rollout recover [--json]
tsubasa-sharp rollout bootstrap --version SEMVER --release-dir DIR [options] [--json]
```

管理 Linux 上带稳定启动链接与 systemd 单元的版本化 rollout 布局。升级与回滚校验带签名的发布清单，保留上一版本目录，在切换后做健康检查并在失败时自动回滚。`rollout bootstrap` 播种 rollout 账本与状态、原子更新 `current` 链接并启动与健康检查服务；`status` 读取账本；`recover` 完成或回退中断的事务。可以使用 `--public-key FILE` 与 `--key-id ID` 指定签名信任锚。运行这些命令需要 rollout 目录的写权限（通常为 root）。Windows 服务更新由安装脚本完成，不使用这组命令。

## `update check` / `update download`

```text
tsubasa-sharp update check    [--feed URL] [--channel CHANNEL] [--asset-kind cli|desktop|installer|apk] [--public-key FILE --key-id ID] [--json]
tsubasa-sharp update download [--feed URL] [--channel CHANNEL] [--asset-kind cli|desktop|installer|apk] [--public-key FILE --key-id ID] [--updates-dir DIR] [--json]
```

检查并暂存由 **ECDSA P-256 / SHA-256** 签名的更新源（schema `tsubasa.update-feed` 版本 1）。签名信封为 `{algorithm, keyId, value}`，签名针对规范化 JSON；验证失败的字段不会被信任。更新源地址来自 `--feed` 或 `TSUBASA_UPDATE_FEED`，必须是绝对 HTTPS URL，输出不会回显 URL 或响应体；**CLI 没有内置地址，也不会在启动时联网**。频道未指定时取 `TSUBASA_UPDATE_CHANNEL`，再默认为 `stable`。频道来自 `--channel` 或 `TSUBASA_UPDATE_CHANNEL`；桌面端选择非稳定频道时必须同时显式提供更新源。信任锚可用 `--public-key FILE` + `--key-id ID`，或成对使用环境变量 `TSUBASA_UPDATE_PUBLIC_KEY`（公钥文件路径）与 `TSUBASA_UPDATE_KEY_ID`。默认信任库只固定发布构建使用的演示密钥 ID `tsubasa-demo-2026`，仓库不包含生产签名密钥；要用自己的更新源，请提供自己的公钥与密钥 ID。更新源还可规定最低版本 `minVersion`，目标版本必须更新才可下载。更新源与资产请求的 HTTPS 重定向分别校验；资产相对路径始终相对配置的逻辑更新源目录解析，不能取重定向后的目标地址。`assets[].file` 必须是无查询串、片段或百分号转义的安全相对路径，解析后的地址必须仍位于该目录内；更新源 `version` 与 `minVersion` 拒绝 SemVer 构建元数据。

`download` 只在签名验证通过且资源哈希匹配后把资产**暂存**到更新目录（默认是当前用户本地应用数据目录下的 `TsubasaSharp/updates`，`--updates-dir` 可覆盖），从不安装、执行或解包资产，也从不自动回滚。每次尝试使用唯一的资产文件名，先发布新资产而不覆盖旧资产，再以原子替换 `state.json` 作为提交点；提交前失败或取消会保留原有暂存条目，提交后删除被替代旧资产是尽力而为，清理失败可能留下不再引用的文件；同一暂存条目的并发下载没有串行化。移除句柄只有在 `state.json` 仍指向同一资产文件、摘要、大小、来源 URI、时间与变体时才有效，过期句柄的移除是无操作并返回 `false`，不会删除较新的状态或遗留其资产。桌面应用的“设置”可以用官方更新源检查版本并暂存已验证的桌面归档，随后显示暂存路径与“打开文件夹”，仍需用户手动处理。桌面应用不会在启动时自动检查，也没有定时轮询或自动安装；移动端没有应用内更新器。

`update check` 的 JSON schema 为 `tsubasa-sharp.update.check`，`update download` 为 `tsubasa-sharp.update.stage`，版本均为 1。下载成功退出码为 0（`staged`、`upToDate` 或 `noReleaseForPlatform`），错误或取消为 1，用法错误为 2；输出不会回显 URL 或响应体。

## `system-proxy`

```text
tsubasa-sharp system-proxy status  [--data-dir DIR] [--json]
tsubasa-sharp system-proxy enable  --endpoint HOST:PORT [--data-dir DIR] [--json]
tsubasa-sharp system-proxy disable [--data-dir DIR] [--json]
tsubasa-sharp system-proxy recover [--data-dir DIR] [--json]
```

通过桌面应用使用的同一平台后端修改或恢复本机**手动系统代理**设置，并共用恢复账本目录（默认共享应用数据目录）。`enable` 必须提供 `--endpoint HOST:PORT`；它先记录原设置再应用代理，并保留账本供 `disable` 恢复。`recover` 用于在异常退出后恢复遗留账本。`status` 只报告当前记录的代理与账本状态。只有遵守系统代理设置的应用会受影响。`socks5 --system-proxy` 使用同一机制且会在会话退出时自动恢复。

## 退出码与 JSON 摘要

| 项目 | 规则 |
| --- | --- |
| 成功 | 退出码 0；结构化成功通常带 `"ok": true` 与具体 schema |
| 运行/校验失败 | 退出码 1；文本模式在标准错误打印 `tsubasa-sharp: CODE: message`，`--json` 在标准输出打印对应错误 schema（如 `tsubasa-sharp.profile.error`、`tsubasa-sharp.share.error`、`tsubasa-sharp.setup.server.error`）且不含机密 |
| 用法错误 | 退出码 2；命令、选项缺失或值非法 |
| 机密输出 | `profile export ID --share-uri`、`share qr` 的文本/PNG（`--json` 元数据除外）、`setup server` 的文本模式会输出密码或含密码的 URI；其余 JSON 输出不含密码与分享 URI |
| 状态命令 | `status` 对任何已报告状态（含 `unknown`）退出 0；`doctor` 有已执行检查失败时退出 1 |
