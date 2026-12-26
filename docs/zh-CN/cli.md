# CLI 参考

**简体中文** | [English](../en/cli.md) · [项目 README](../../README.zh-CN.md)

`tsubasa-sharp` 是一个单独的 NativeAOT 可执行文件（Windows 为 `tsubasa-sharp.exe`），服务端命令与客户端命令都在其中。本页按命令组列出语法、选项、行为、JSON 结构与退出码；协议与配置细节见[协议](protocol.md)与[配置](configuration.md)。

## 约定

- 语法：`tsubasa-sharp <command> [subcommand] [options]`。每个命令都接受 `--help` / `-h`；`tsubasa-sharp --help` 列出命令组。
- 退出码：`0` 成功；`1` 运行失败或校验失败；`2` 用法错误。个别命令另有说明（例如 `serve` 正常 Ctrl+C 退出为 0，`doctor` 在任一已执行检查失败时为 1）。
- 错误格式：文本模式在标准错误输出 `tsubasa-sharp: <CODE>: <message>`；使用 `--json` 的命令把错误 JSON 写到标准输出，用法错误仍写标准错误。错误消息从不回显配置内容、密码、分享 URI 或密钥材料。
- `--json` 输出单个紧凑的 UTF-8 JSON 对象，每个命令有自己的 `schema` 与版本号（通常 `v:1`）。
- 密码来源：`--password PW` 会出现在进程列表中，建议改用环境变量。直接 `client`/`server` 在省略 `--password` 时读取 `TSUBASA_PASSWORD`；`socks5`/`tun` 使用配置档案指定的环境变量名（缺省 `TSUBASA_PASSWORD`）。
- `--carrier` 只属于 `relay` 与 `socks5`（以及配置档案的 `carrier` 字段）；直接 `client`/`server` 是 UDP，传入 `--carrier` 会得到用法错误。
- `relay` 与 `socks5` 的载体取值为 `auto`（默认）、`udp`、`fake-tcp`。`fake-tcp` 只在 Linux x64/arm64 且有 raw socket 与 RST 抑制权限时可用；不支持时显式选择会失败，`auto` 则只用 UDP。
- 修改配置档案的命令只操作文件，不启动或停止任何会话。

## 全局命令（version、doctor、status）

### `version`

```text
tsubasa-sharp version [--json]
tsubasa-sharp --version [--json]
```

输出构建版本、源码提交、运行时形态（`CoreCLR` 或 `NativeAOT`）、运行时版本与 RID。JSON 结构为 `tsubasa-sharp.version` v1：`version`、`buildCommit`、`runtime`、`runtimeVersion`、`runtimeIdentifier`。退出码 0 成功，2 用法错误。

### `doctor`

```text
tsubasa-sharp doctor [--json] [--check] [--profile PATH] [--listen HOST:PORT] [--transport udp|tcp] [--recovery [--data-dir PATH]]
```

`doctor` 是离线预检，从不联系服务器、不修改系统。默认检查运行时与平台、可执行文件可读性与内嵌密码学自测（Argon2id、X25519、AES-256-GCM），并报告本机载体与 fake-TCP 能力（carrier/fakeTcp）。可选检查：

- `--profile PATH`：严格加载并校验一个版本 1 配置档案；不会读取或打印它指向的密码环境变量。
- `--listen HOST:PORT`：校验监听地址（数字 IP、`*` 或 `localhost`，不做 DNS 解析）并尝试绑定一次；`--transport udp|tcp`（默认 `udp`）选择探测 UDP 还是 TCP，端口需在 1..65535。
- `--check`：仅报告模式，不提示也不修复。
- `--recovery`：追加本地文件系统的只读检查（`checks[].id="recovery"`）。默认在桌面数据目录中检查 TUN 恢复日志与系统代理恢复账本；`--data-dir PATH` 指定其它目录并隐含 `--recovery`，且优先于 `TSUBASA_ELEVATION_DATA_DIR`。两份文件都不存在时通过；有效的待恢复文件返回 `E_DOCTOR_RECOVERY_PENDING`（实时捕获期间也可能存在，需先停止捕获再重试）；另有 `E_DOCTOR_RECOVERY_CORRUPT`、`E_DOCTOR_RECOVERY_UNREADABLE`、`E_DOCTOR_RECOVERY_DATA_DIRECTORY`。`data` 给出 `dataDirectory`、`tunnelJournal`、`systemProxyLedger`（`absent`/`present`/`corrupt`/`unreadable`），不包含文件内容。该检查不创建目录或锁，不恢复、不删除任何文件，也不验证实时操作系统路由、DNS、代理设置或捕获所有权。未传 `--recovery` 时检查集合与输出不变。
- `--json`：输出 `tsubasa-sharp.doctor` v1：`mode:'preflight'`、`ok`、`complete:false`、`check`、`checkedAt`、`summary:{pass,fail,skipped,runtimeOnly,unavailable}`、`checks:[{id,status,code,detail,data}]`、`notRun:[{id,status:'runtime-only|unavailable',code,detail}]`。

`ok` 只根据已执行的检查计算；`notRun` 中的项目（服务、时钟偏差、对外可达性、本地握手、监听器健康、TUN、实时路由/DNS/代理残留、安装权限）不计为通过。成功绑定只证明检查时可用。`--recovery` 只查看本地恢复文件，不能验证实时路由、DNS 或系统代理状态。退出码：0 所有已执行检查通过，1 至少一项失败，2 用法错误。

### `status`

```text
tsubasa-sharp status [--json] [--state-file PATH]
```

读取 `serve` 写入的服务状态文件并交叉检查进程。默认位置：Linux `/run/tsubasa-sharp/status.json`；Windows `C:\ProgramData\TsubasaSharp\status.json`；macOS `/Library/Application Support/TsubasaSharp/status.json`。状态文件 schema 为 `tsubasa-sharp.service-state` v1。心跳超过 30 秒、文件缺失、进程不存在或内容非法都会反映在报告中（`stale`、`unknown` 及原因）；只要产出报告就以 0 退出，用法错误为 2。`--json` 的报告 schema 为 `tsubasa-sharp.status`。

## `setup server`

```text
tsubasa-sharp setup server --port PORT [--host HOST] [--listen HOST:PORT] [--name NAME]
    [--config PATH] [--uri-file PATH] [--qr-png PATH] [--transport udp|fake-tcp|auto]
    [--force] [--json]
```

生成 `server.json` 并打印保密的分享材料。默认值：`--listen *:PORT`（IPv4 与 IPv6 全部接口）、`--name basic-v1`、`--transport auto`、FEC 代大小 16、修复数 0、HARQ 与重排关闭、混淆关闭；`--host` 省略时自动选择第一个可用对外 IPv4（否则 `127.0.0.1` 并警告）。`--config` 默认 Linux `/etc/tsubasa-sharp/server.json`、Windows 与 macOS 用户数据目录下的 `TsubasaSharp/server.json`。

行为：

- 写入的配置、`--uri-file` 与 `--qr-png` 路径必须互不相同；已存在时默认拒绝，`--force` 才覆盖；Unix 上文件为仅所有者可读（0600），写入是原子的。
- 文本模式打印警告、完整分享 URI 与终端二维码；`--uri-file` 把 URI 写入文件并隐藏终端 URI 与二维码；`--qr-png` 写入包含完整机密的二维码 PNG，文本模式仍会打印 URI，除非同时使用 `--uri-file`。二维码载荷超过 2331 个 UTF-8 字节返回 `E_SETUP_QR_TOO_LARGE`。
- 不安装或启动服务，不修改防火墙，不探测对外可达性。
- `--json` 成功输出 `tsubasa-sharp.setup.server` v1：`ok`、`started:false`、`serviceManaged:false`、`lookSiteChecked:false`、`containsSecret`、`configContainsSecret`、`configPath`、`shareUri:null`、`uriFile`、`name`、`advertise`、`listen`、`transport`、`fecGeneration`、`fecRepairs`、`harq`、`reorder`、`obfsPrefix`、`terminalQr:false`、`qrPng`、`qrPngContainsSecret`、`warning`、`nextSteps`。JSON 从不包含 URI、密码或二维码。
- JSON 错误使用 `tsubasa-sharp.setup.server.error` v1：`{ ok:false, started:false, code, message }`。退出码 0 创建成功，1 运行/配置失败，2 用法错误。

## `serve`

```text
tsubasa-sharp serve --config PATH [--state-file PATH]
```

在 `server.json` 指定的监听端点上运行中继，直到 Ctrl+C。配置是严格的 `tsubasa-sharp.server.config` v1；可选的根字段 `transport` 为 `udp`、`fake-tcp` 或 `auto`（缺省 `auto`）。`serve` 只接受基线调优（`fecGeneration=16`、`fecRepairs=0`、`harq=false`、`reorder=false`），其它值返回 `E_SERVE_PROFILE_UNSUPPORTED`。`transport=udp` 只监听 UDP；`fake-tcp` 只监听 fake-TCP（不支持的平台/权限返回 `E_TRANSPORT_UNSUPPORTED`）；`auto` 在 IPv4 监听且运行时探测成功时同时绑定 UDP 与同一端口的 fake-TCP，否则留在 UDP 并记录原因；显式绑定失败返回 `E_TRANSPORT_BIND_FAILED`。

状态文件缺省为 `status` 的默认路径；监听器绑定成功后才写入 `running`，每 5 秒刷新，Ctrl+C 时写入 `stopped`，写入失败会让中继停止。退出码 0 正常停止，1 配置/监听/状态/运行失败，2 用法错误。`serve` 不安装服务、不运行 TUN、不探测对外可达性。
## `share`

```text
tsubasa-sharp share inspect (--uri TEXT | --file PATH) [--json]
tsubasa-sharp share export  (--uri TEXT | --file PATH) [--json]
tsubasa-sharp share qr      (--uri TEXT | --file PATH) [--png PATH] [--terminal] [--json] [--force]
```

- `inspect` / `export`：校验一个分享 URI（或包含分享 URI 的 UTF-8 文件），输出脱敏的配置档案描述；两者输出相同。密码显示为非机密占位符，`containsSecret=false`、`encrypted=false`、`integritySha256` 为不带密钥的完整性摘要（不是签名）。不访问网络、不保存配置档案、不修改环境。JSON 使用 `tsubasa-sharp.share.export`，`schemaVersion` 为 2（识别旧版 1，缺少 `carrier` 时按 `auto` 读取）；`profile.carrier` 为 `auto|udp|fake-tcp`。
- `qr`：**机密输出**。校验同一输入并把完整分享 URI 渲染为二维码。文本模式默认在终端打印二维码并给出警告；`--png PATH` 写入仅所有者可读的原子 PNG 并代替终端二维码（`--terminal` 可同时打印两者）；`--png` 不能与 `--file` 相同；已有 PNG 除非 `--force` 否则拒绝。`--json` 永不输出终端二维码、URI、密码或载荷字节（同时给出 `--terminal` 时 JSON 优先）。JSON 成功为 `tsubasa-sharp.share.qr` v1，含 `ok:true`、`containsSecret:true`（表示操作涉及机密）、`jsonContainsSecret:false`、`terminalQr:false`、`pngWritten`、`pngPath`、`pngContainsSecret`、`warning`。
- 输入错误退出 1：文本模式在标准错误打印 `tsubasa-sharp: CODE: message`；`--json` 在标准输出给出 `tsubasa-sharp.share.error` v1（`schema`、`v`、`ok:false`、`code`、`importError`、`uriError`、`message`）。错误码为 `E_SHARE_URI_<原因>` 或 `E_SHARE_IMPORT_<原因>`。用法错误退出 2。
- 二维码相关错误：`E_SHARE_QR_TOO_LARGE`（超过 2331 个 UTF-8 字节）、`E_SHARE_QR_PNG_EXISTS`、`E_SHARE_QR_PNG_WRITE_FAILED`。

## `profile`

管理客户端的配置档案目录。默认目录是当前用户的本地应用数据 `TsubasaSharp/profiles`（与桌面 GUI 的 `ClientProfileCatalog` 相同，版本 1 格式，最多 64 个配置档案；不可用时回退到用户目录或临时目录）；`--dir PATH` 指向另一个目录。配置档案文件只保存密码环境变量名，从不保存密码。

```text
tsubasa-sharp profile list   [--json] [--dir PATH]
tsubasa-sharp profile show   [ID] [--json] [--dir PATH]
tsubasa-sharp profile use    ID [--json] [--dir PATH]
tsubasa-sharp profile activate ID [--json] [--dir PATH]
tsubasa-sharp profile delete ID [--json] [--dir PATH]
tsubasa-sharp profile import (--uri TEXT | --file PATH) [--id ID] [--overwrite] [--json] [--dir PATH]
tsubasa-sharp profile export ID [--json | --share-uri] [--dir PATH]
```

| 子命令 | 行为 |
| --- | --- |
| `list` | 列出有效的配置档案（`*` 标记当前激活项）与无法解析的无效文件，并报告激活指针状态。JSON `tsubasa-sharp.profile.list` v1：`ok`、`directory`、`active{status,id,message}`、`profiles[]`、`invalid[]`；`active.status` 为 `none`、`active`、`missingProfile`、`invalidProfile` 或 `invalidActiveFile`。激活指针不可用仍以 0 退出。 |
| `show [ID]` | 省略 ID 显示当前激活项（没有激活项也以 0 退出）；给出 ID 显示该配置档案与是否为激活项；激活指针损坏时退出 1。JSON `tsubasa-sharp.profile.show` v1：`ok`、`active`、`profile`、`activeStatus`、`activeId`。 |
| `use ID` / `activate ID` | 校验配置档案并原子写入激活指针；不启动、停止或重启任何客户端会话，文本输出提醒已有会话不受影响。JSON `tsubasa-sharp.profile.use`：`ok`、`profile`、`active`。 |
| `delete ID` | 删除配置档案文件。如果删除的是激活项，激活指针保持原样并因此变成 `missingProfile`，输出带警告。不存在时返回 `E_PROFILE_NOT_FOUND`。JSON `tsubasa-sharp.profile.delete`：`ok`、`id`、`deleted`、`wasActive`、`active`、`warning`。 |
| `import (--uri TEXT \| --file PATH) [--id ID] [--overwrite]` | 解码一个分享 URI 或 UTF-8 分享文件并保存为配置档案。`--id` 省略时使用 GUI 为分享名称生成的 slug；ID 必须匹配 `[a-z0-9][a-z0-9-]{0,39}` 且不能是 Windows 保留设备名。已存在同名配置档案时需要 `--overwrite`，否则返回 `E_PROFILE_EXISTS`。如果当前没有激活项，导入的配置档案会成为激活项。分享中的密码不会被保存、打印或写入 JSON，输出只提示你设置对应的环境变量。JSON `tsubasa-sharp.profile.import`：`ok`、`profile`、`activated`、`passwordStored:false`。 |
| `export ID` | 默认与 `--json` 输出不含机密的 `ShareExport`（`tsubasa-sharp.share.export`，`containsSecret=false`，不读取密码，不回显 URI），可重新导入或分享。`--share-uri` 为**机密输出**：读取该配置档案指定的环境变量中的密码，在标准错误给出警告后把完整分享 URI 打印到标准输出，不能与 `--json` 合用；环境变量缺失或密码非法时返回 `E_PROFILE_PASSWORD_MISSING` / `E_PROFILE_PASSWORD_INVALID`，且不回显密码。 |

配置档案对象（JSON 中的 `profile`）包含 `id`、`name`、`serverHost`、`serverPort`、`passwordEnvironmentVariable`、`fecGeneration`、`fecRepairs`、`harq`、`reorder`、`obfsPrefix`、`carrier`，在列表中还有 `active`。校验规则：端口 1..65535，FEC 代大小 1..256，修复数 0..256，名称最长 64，环境变量名最长 128，`carrier` 必须是 `auto|udp|fake-tcp`（字段缺省为 `auto`），未知字段被拒绝。

失败时退出 1（文本模式打印 `tsubasa-sharp: CODE: message`；`--json` 在标准输出给出 `tsubasa-sharp.profile.error` v1：`ok:false`、`command`、`code`、`message`）；用法错误退出 2。常见错误码：`E_PROFILE_INVALID_ID`、`E_PROFILE_NOT_FOUND`、`E_PROFILE_EXISTS`、`E_PROFILE_PASSWORD_MISSING`、`E_PROFILE_PASSWORD_INVALID`、`E_PROFILE_ACTIVE_MISSING`、`E_PROFILE_ACTIVE_INVALID`、`E_PROFILE_ACTIVE_INVALID_FILE`、`E_PROFILE_INVALID_PROFILE_FILE`、`E_PROFILE_LIMIT_REACHED`、`E_PROFILE_IO_FAILURE`、`E_SHARE_IMPORT_*`、`E_SHARE_URI_*`、`E_PROFILE_EXPORT_*`。

## `client` / `server`（直连 UDP 隧道）

```text
tsubasa-sharp client --listen HOST:PORT --server HOST:PORT [--password PW]
    [--basic] [--fec[=N] | --fec-repairs N] [--fec-gen N] [--harq] [--reorder[=DEPTH|Nms]]
    [--reorder-depth N] [--reorder-hold MS] [--reorder-late MS] [--obfs] [--obfs-prefix none|random|tls]
tsubasa-sharp server --listen HOST:PORT --upstream HOST:PORT [--password PW] [同样的调优与混淆选项]
```

`client` 在 `--listen` 上接收本地 UDP 应用数据报，为每个应用对端向 `--server` 建立一条独立的 v2 UDP 会话（重试时重新握手：初始 250 毫秒，逐次翻倍到 5 秒），应答发回原应用地址。`server` 在 `--listen` 上接受 v2 纯 UDP 握手与加密会话，为每个会话打开到 `--upstream` 的 UDP 套接字并转发。两者都只支持 UDP，**拒绝 `--carrier`**。

调优选项：

| 选项 | 含义 |
| --- | --- |
| `--basic` | 关闭自适应探测，使用基础会话设置。 |
| `--fec[=N]` | 启用外层 FEC，`N` 是修复数（默认 1）；与 `--fec-repairs` 二选一。 |
| `--fec-repairs N` | 修复数 0..256；0 关闭 FEC 与自适应。 |
| `--fec-gen N` | FEC 代大小 1..256（默认 16）。 |
| `--harq` | 启用 HARQ，需要 FEC 修复数大于 0，否则用法错误。 |
| `--reorder[=DEPTH\|Nms]` | 启用重排：可给深度（最大 1048576，最小环 8）或带 `ms` 后缀的时间；默认深度 256。 |
| `--reorder-depth N`、`--reorder-hold MS`、`--reorder-late MS` | 重排深度（1..1048576）、缺口保持时间（1..60000，默认 40）与迟到数据接受时间（0..600000，默认 1000）。 |
| `--obfs`、`--obfs-prefix none\|random\|tls` | PSK 混淆；`none` 与 `random` 都使用 5 字节随机前缀，`tls` 使用 TLS 记录风格前缀。 |

未显式指定 FEC 且未加 `--basic` 时启用自适应探测：若某一方向连续两轮结论明确的探测中，应答送达率均不超过 50%，该方向的接收端会通知该方向的发送端，由后者改用 `fecGeneration=16`、`fecRepairs=8` 并启用 HARQ。零应答或对端不提供到达反馈的轮次不参与判定。外层的加密与 FEC 只作用于这些直接 UDP 隧道；中继与 TSMS/1 不使用这些设置。

## `relay`

```text
tsubasa-sharp relay --listen HOST:PORT [--password PW] [--carrier udp|fake-tcp|auto] [--obfs] [--obfs-prefix STYLE]
```

在 `--listen` 上接受 v2 中继会话（密码 PSK，能力位 `0x8` 的流，加上可选的经认证 UDP 数据报扩展 `0x100`），解码 TSMS/1 STREAM 帧，为每条流的目标建立 TCP 连接并转发数据报；域名在运行 `relay` 的主机上解析。不做外层 FEC、重排或 PQ。`--carrier` 默认 `auto`：先监听 UDP，运行时探测成功时在同一端口尝试 fake-TCP，不支持时只保留 UDP 并说明原因。`--obfs` 让本地中继只接受带 PSK 混淆的对端。没有 `--profile` 参数；没有 `--control` 标志。

## `socks5`

```text
tsubasa-sharp socks5 --profile PATH [--listen HOST:PORT] [--server HOST:PORT] [--password PW]
    [--carrier udp|fake-tcp|auto] [--obfs] [--obfs-prefix STYLE] [--control]
tsubasa-sharp socks5 --listen HOST:PORT --server HOST:PORT [--password PW] [--carrier ...] [--control]
```

在同一个 TCP 端口上提供无认证的混合 SOCKS5 + HTTP 代理，经 TSMS/1 over v2 UDP 或 fake-TCP 会话（能力位 `0x8`）连接中继，目标域名只由中继解析。

- `--profile PATH`：严格加载版本 1 配置档案，提供服务器地址、混淆前缀、密码环境变量名与载体；`--listen` 默认变为 `127.0.0.1:1080`。`--listen` 允许端口 0 由操作系统分配，实际地址见 `--control` 的 `ready` 事件。命令行标志优先于配置档案：`--server`、`--listen`、`--password`、`--carrier`、`--obfs-prefix` 覆盖对应值，`--obfs` 启用混淆。配置档案的 FEC/HARQ/重排字段被忽略，并输出一次标准错误警告。
- 协议支持：SOCKS5 `CONNECT` 的 IPv4、IPv6 与域名目标；HTTP 绝对形式请求与 `CONNECT` 隧道；每条客户端连接处理一个请求，转发 HTTP 时去掉逐跳代理头并从请求目标重写 Host，中转请求体与响应。`BIND` 与 `UDP ASSOCIATE` 被拒绝。
- `--control`：在标准输出写逐行 UTF-8 JSON（每个事件立即刷新），人类可读日志留在标准错误。事件包括 `ready`（`v:1`、`event:'ready'`、`command:'socks5'`、`listen`、`server`）、每 500 毫秒的 `stats`（`timestampMs`、`activeConnections`、`totalConnections`、`bytesUp`、`bytesDown`）、对保留探测流做存活性检查后的 `health`（`peerReachable`），以及尽力输出的 `stopped`。
- 退出码：0 正常停止，1 运行失败，2 用法错误。
## `tun`

```text
tsubasa-sharp tun --profile PATH [--password PW] [--rules PATH] [--rule-manifest PATH]
    [--dns IP[,IP]] [--relay-ip IP] [--interface NAME] [--mtu N] [--journal PATH]
    [--wintun-dll PATH] [--create-adapter] [--linux-dns-backend resolvectl|resolvconf]
    [--system-dns IP[,IP]] [--run-seconds N] [--dns-protocol udp|tcp|doh|dot]
    [--doh-url https://HOST/PATH] [--dot-host HOST] [--dot-port PORT] [--dns-bootstrap IP[,IP]]
    [--dns-server-name HOST] [--netstack gvisor|managed] [--gvisor-helper PATH]
    [--ipv6] [--control]
```

创建系统 TUN 设备并运行本地数据面：TCP 由选定的 netstack 终结后经 TSMS/1 中继，UDP 经经认证的中继数据报扩展转发（未协商或拒绝时该流故障关闭，不回退直连），DNS 由主进程拦截处理。需要管理员/root；macOS 没有宿主 TUN 适配器，`tun` 只在 Windows 与 Linux 可用。

| 选项 | 说明 |
| --- | --- |
| `--profile PATH` | 客户端配置档案，提供服务器、端口、密码环境变量、混淆前缀、载体与调优字段（外层 FEC/HARQ/重排对 TSMS/1 不生效，中继载体由 `carrier` 决定）。 |
| `--password PW` | 覆盖配置档案指定的环境变量中的密码；会出现在进程列表中，建议改用环境变量。 |
| `--rules PATH` | 规则文件；省略时使用 `GROUP g type=manual nodes=relay selected=relay` 加 `RULE MATCH,PROXY(g)`（全部走代理）。 |
| `--rule-manifest PATH` | 本地规则数据包（哈希校验，GEOSITE 与仅域名 RULE-SET 数据集），不会下载数据；缺失/不可读 `E_TUN_RULES_UNREADABLE`，非法/被篡改/不支持 `E_TUN_RULE_DATA_INVALID`，均在修改系统状态前校验。 |
| `--dns IP[,IP]` | 上游 DNS 列表；默认 `1.1.1.1,9.9.9.9`，明文 UDP。不能与 DoH/DoT 同用。 |
| `--dns-protocol udp\|tcp\|doh\|dot`、`--doh-url URL`、`--dot-host HOST`、`--dot-port PORT` | 选择 DNS 协议；`--doh-url` 或 `--dot-host` 会隐含选择 `doh`/`dot`。DoH/DoT 始终校验证书与主机名，没有明文回退。 |
| `--dns-bootstrap IP[,IP]`、`--dns-server-name HOST` | 固定 DoH/DoT 服务器的 IPv4 拨号地址（并加入系统绕过列表），或设置 TLS/HTTP 的 SNI/Host；未给出 `--dns-bootstrap` 时主机名在修改路由前解析一次。 |
| `--relay-ip IP` | 中继连接的 IPv4 地址并加入绕过路由；省略时在修改路由前从配置档案的服务器解析一次。 |
| `--interface NAME`、`--mtu N` | 接口名（默认 `tsubasa0`）与 MTU（默认 1400）。 |
| `--journal PATH` | 覆盖恢复日志路径（默认用户本地应用数据 `TsubasaSharp/tunnel-host.journal.json`）。日志记录路由、DNS、代理状态与 IPv6 设置；schema 2 保存 IPv6，读取 schema 1 时 IPv6 视为关闭。 |
| `--wintun-dll PATH`、`--create-adapter` | Windows：`wintun.dll` 位置，以及在没有现成 Wintun 适配器时创建它。 |
| `--linux-dns-backend resolvectl\|resolvconf`、`--system-dns IP[,IP]` | Linux：选择系统 DNS 后端（默认 `resolvectl`；`resolvconf` 原子改写 `/etc/resolv.conf` 并记录恢复信息）；`--system-dns` 覆盖写入系统的隧道内 DNS 接收地址（必须是隧道子网内的可用主机地址，不能是隧道地址、上游或绕过地址）。默认接收地址是隧道地址 +1。 |
| `--run-seconds N` | 1..86400 秒后自动正常停止并恢复；用于自动化验证。 |
| `--netstack gvisor\|managed`、`--gvisor-helper PATH` | 默认 `gvisor`：使用可执行文件旁的辅助程序、`--gvisor-helper` 或 `TSUBASA_GVISOR_HELPER`；缺失直接返回 `E_TUN_GVISOR_HELPER`，不静默回退。`managed` 是显式的进程内 TCP 终结器。 |
| `--ipv6` | 启用 IPv6 包处理（TCP 经 gVisor、UDP NAT 与 DNS 支持 IPv6 应答），默认 IPv6 隧道地址 `fd00:111:222::1`、前缀长度 126；Windows 与 Linux 的捕获/应用/恢复包含 IPv6 地址、路由与 DNS。需要操作系统 IPv6 路由。`TunnelHostOptions.Validate` 在 `EnableIpv6` 与 fake-IP 同时启用时故障关闭；`tun` 在 `--ipv6` 下关闭 TUN 自身的 fake-IP，并同时配置直接与代理 DNS 层返回真实 A/AAAA 记录；非 MATCH 的 `PROXY` 规则会被拒绝（真实 IP 流无法重新关联域名），非 MATCH 的 `REJECT` 只在 DNS 层生效；直接规则依然需要显式套接字保护器。 |
| `--control` | 标准输出 NDJSON 事件：`ready`（`command:'tun'`、`interface`、`netstack`、`ipv6`、`server`）、周期性 `stats`（`timestampMs`、`activeConnections`、`totalConnections`、`bytesUp`、`bytesDown`）与 `stopped`；日志写标准错误。 |

规则子集：只接受 `GROUP`、`DOMAIN`/`DOMAIN-SUFFIX`/`DOMAIN-KEYWORD` 到 `PROXY`/`REJECT` 的规则、仅由这些类型组成的 GEOSITE 与 RULE-SET 数据集，以及最后的 `MATCH,PROXY(group)`、`MATCH,REJECT` 或 `MATCH,DIRECT`。非 `MATCH` 的 `DIRECT`、`IP-CIDR`、`IP-CIDR6`、`DST-PORT`、`GEOIP`、`PROCESS-NAME`、包含 `DOMAIN-REGEX` 的 GEOSITE 以及混合/IP 型数据集都会被拒绝。`MATCH,DIRECT`（以及任何 DIRECT 规则）只在平台提供套接字保护器时可用：Linux 为 `SO_BINDTODEVICE` 加 CAP_NET_RAW，Windows 为 `IP_UNICAST_IF`/`IPV6_UNICAST_IF` 加上游绑定；此时默认 DNS 解析器改为直连的真实 IP DNS。

常见错误码：`E_TUN_RULES_UNREADABLE`、`E_TUN_RULE_DATA_INVALID`、`E_TUN_RULES_INVALID`、`E_TUN_RULES_UNSUPPORTED`、`E_TUN_RELAY_ADDRESS`、`E_TUN_OPTIONS_INVALID`、`E_TUN_RUN_FAILED`、`E_TUN_STOP_FAILED`、`E_TUN_RESTORE_PENDING`。退出码 0 正常停止并恢复，1 失败，2 用法错误。

## `upgrade` / `rollback` / `rollout`

Linux 服务端布局下的签名升级、回滚与状态管理（`src/TsubasaSharp.Cli/RolloutCommand.cs`）：

```text
tsubasa-sharp upgrade --manifest PATH --artifact-dir DIR [--version SEMVER] [deployment options] [--json]
tsubasa-sharp rollback [deployment options] [--json]
tsubasa-sharp rollout recover [deployment options] [--json]
tsubasa-sharp rollout bootstrap --version SEMVER --release-dir DIR [deployment options] [--json]
tsubasa-sharp rollout status [--root DIR] [--json]
```

部署选项：`--root DIR`（rollout 账本与发布根，默认 Linux `/var/lib/tsubasa-sharp/rollout`）、`--public-key FILE`（信任的 ECDSA P-256 发布公钥，默认 `/etc/tsubasa-sharp/release-public.pem`）、`--key-id ID`（默认 `release`）、`--runtime-id RID`、`--unit NAME`（默认 `tsubasa-sharp.service`）、`--executable REL`（默认 `tsubasa-sharp`）、`--systemctl PATH`、`--current-link PATH`（默认 Linux `/usr/local/lib/tsubasa-sharp/current`，`none` 禁用）、`--health-state-file PATH`（默认与 `status` 相同，`none` 只检查 systemd）、`--health-timeout SECONDS`（1..120，默认 15，等待启动后的状态文件）、`--json`。

`upgrade` 在解包前校验签名清单与产物摘要；`rollback` 使用保留的上一版本；两者都会排空、备份、切换、启动并做健康检查，失败时自动恢复旧版本或如实报告 `RollbackFailed`。`bootstrap` 从已安装的本地负载初始化空的 rollout 根，是显式的本地信任根操作，不会覆盖已有状态。systemd 单元必须通过稳定链接解析当前版本。`--json` 输出不含机密的单个 JSON 对象，错误使用 `tsubasa-sharp.rollout.error`。退出码：0 成功或已是活动版本；1 失败、已回滚、回滚失败或取消；2 用法错误（退出 1 且状态为 `rolledBack` 表示旧版本已恢复并健康，其余字段见 JSON）。

## `update check` / `update download`

```text
tsubasa-sharp update check [--feed URL] [--channel CHANNEL] [--asset-kind cli|desktop|installer|apk]
    [--public-key FILE --key-id ID] [--json]
tsubasa-sharp update download [--feed URL] [--channel CHANNEL] [--asset-kind cli|desktop|installer|apk]
    [--public-key FILE --key-id ID] [--updates-dir DIR] [--json]
```

- CLI 的 `check` 获取并校验签名更新源，选择本设备的产物并比较版本；`download` 在校验后下载并暂存所选产物。两者都**不会安装、解包或执行**任何下载内容，也没有启动时检查。
- 桌面应用在**设置 → 更新**提供独立的用户触发流程（移动端不显示）：默认检查最新官方已签名更新源（`stable` 通道、`desktop` 产物），只使用内置演示信任库 `UpdateTrustStore.Default`；没有自定义信任公钥输入，其它密钥签名的更新源会被拒绝。环境变量 `TSUBASA_UPDATE_FEED`、`TSUBASA_UPDATE_CHANNEL` 同样覆盖桌面设置的默认更新源与通道；`stable` 以外的桌面通道必须显式设置更新源 URL；下面的公钥对只用于 CLI。点击**下载并暂存**会重新检查，显示进度并可取消，只把大小与 SHA-256 校验通过的归档暂存到私有目录，不解包、不启动、不安装，也没有自动安装衔接。验证并暂存成功后，卡片显示归档的本机路径与**打开所在文件夹**操作；资源文件链接以配置的逻辑更新源 URL 为基准解析，不使用重定向后的 CDN 目标。
- CLI 的更新源 URL 来自 `--feed` 或环境变量 `TSUBASA_UPDATE_FEED`；CLI 没有内置 URL，启动时也不会自动获取。feed 与产物 URL 必须是 HTTPS，重定向次数受限且不允许 HTTPS 跳到 HTTP。资源文件链接从配置的逻辑更新源地址解析，不取自 feed 的重定向目标。在信任版本、发布说明或产物字段之前先校验 ECDSA P-256 签名与 v1 schema。
- `--channel` 缺省取 `TSUBASA_UPDATE_CHANNEL`，否则 `stable`；签名 feed 的通道必须匹配。`--asset-kind` 默认 `cli`，可选 `desktop`、`installer`、`apk`；桌面产物的平台与运行时由当前进程检测。
- 信任设置：不带选项时使用内置演示公钥（`tsubasa-demo-2026`）。对于由其它密钥签名的 feed，必须同时提供 `--public-key FILE` 与 `--key-id ID`，或同时设置 `TSUBASA_UPDATE_PUBLIC_KEY`（文件路径）与 `TSUBASA_UPDATE_KEY_ID`。公钥文件必须恰好包含一个 ECDSA P-256 SubjectPublicKeyInfo PUBLIC KEY PEM 块；私钥、多个块、尾部多余数据与超大文件会被拒绝。密钥 ID 只来自本地配置，不取自 feed。只给其中一个值是用法错误。信任信息不会打印。
- `download` 只有在大小与 SHA-256 都与签名 feed 匹配后才提交暂存：每次尝试用唯一资源文件名写入，不覆盖旧产物；写完整的新状态临时文件后，以替换 `state.json` 作为提交点。提交前失败或取消只清理本次尝试，保留原有已验证条目及其状态；提交后对旧文件的删除是尽力而为，锁定或进程崩溃等可能留下未被引用的文件。对同一暂存条目的并发下载未做串行化。它只写入暂存根内，`state.json` 不含机密；默认暂存根为用户本地应用数据 `TsubasaSharp/updates`，可用 `--updates-dir DIR` 指定。
- 退出码：`check` 0 表示 `upToDate`、`available` 或 `noReleaseForPlatform`，1 表示错误或取消，2 用法错误；`download` 0 表示 `staged`、`upToDate` 或 `noReleaseForPlatform`，1 错误或取消，2 用法错误。状态为 `upToDate`/`noReleaseForPlatform` 的下载退出 0，`ok:true`、`staged:false`、无 `stagedPath`。
- JSON：`tsubasa-sharp.update.check` v1 含 `schema`、`v`、`ok`、`status`（`upToDate|available|noReleaseForPlatform|error`）、`currentVersion`、`latestVersion`、`channel`、`platform`、`assetKind`、`asset`、`releaseNotes`、`error`；`tsubasa-sharp.update.stage` v1 含 `schema`、`v`、`ok`、`status`（`staged|upToDate|noReleaseForPlatform|error`）、`staged`、`currentVersion`、`version`、`channel`、`platform`、`assetKind`、`sha256`、`sizeBytes`、`stagedAt`、`stagedPath`、`statePath`、`executed:false`、`installed:false`、`error`。错误码包括 `invalidCurrentVersion`、`invalidFeed`、`feedTooLarge`、`invalidSignature`、`unknownSigningKey`、`unsupportedSignatureAlgorithm`、`insecureUri`、`redirectRejected`、`httpError`、`timeout`、`networkError`、`minimumVersionNotMet`、`feedNotConfigured`、`invalidChannel`、`invalidFeedUrl`、`channelMismatch`、`invalidDescriptor`、`sizeExceedsLimit`、`sizeMismatch`、`sizeExceeded`、`hashMismatch`、`downloadHttpError`、`downloadTimeout`、`downloadNetworkError`、`downloadIoError`、`cancelled` 等。

## 退出码与 JSON

| 场景 | 退出码 | 输出 |
| --- | --- | --- |
| 成功 | 0 | 文本或命令的 JSON 结构 |
| 运行/校验失败 | 1 | 文本模式：标准错误 `tsubasa-sharp: CODE: message`；`--json`：标准输出命令特定的错误 JSON（如 `tsubasa-sharp.profile.error`、`tsubasa-sharp.setup.server.error`、`tsubasa-sharp.share.error`、`tsubasa-sharp.rollout.error`） |
| 用法错误 | 2 | 标准错误中的用法提示（即使带 `--json`） |

`profile`、`share`、`setup server`、`rollout` 与 `update` 的 JSON 错误对象都包含稳定的 `code` 与 `message`，`--json` 成功/失败时都只写一个 stdout 对象；`update check`/`download` 把错误也放进带 `status:'error'` 的自身 schema（退出 1 或 2）。脚本应根据退出码判断结果，按 `schema` 区分对象，不要解析人类可读文本。

`doctor` 与 `status` 在生成报告时以 0 退出（失败项体现在 `ok:false` 或 `stale` 等字段），用法错误为 2；`serve` 在 Ctrl+C 正常停止时退出 0。
