# CLI 命令参考

> 最后更新：2026-12-25 · 状态：产品基线 `fac46c2` 的开发预览（当前 HEAD `2e0d50a` 只新增 CI 静态检查步骤）；`setup server`/`serve`/`share` 已提交，但不是已发布安装器或服务管理器

**简体中文** · [English](../en/cli.md)

## 调用方式

构建产物是 `TsubasaSharp.Cli.(dll|exe)`。Linux 打包切片可以把它安装为 `tsubasa-sharp`，但源码检出没有已安装的 PATH 入口。在仓库根目录：

```bash
dotnet run --project src/TsubasaSharp.Cli -c Release -- --help
dotnet src/TsubasaSharp.Cli/bin/Release/net11.0/TsubasaSharp.Cli.dll --help
```

下文的 `tsubasa-sharp` 都指同一个 CLI。帮助列出：`client`、`server`、`relay`、`socks5`、`version`（及 `--version`）、`doctor`、`status`、`setup server`、`serve`、`share inspect`、`share export`、`share qr`。没有 `upgrade`、`rollback`、`bench` 或 `tun` 命令，也没有顶层 `setup` 安装流程。

## 通用行为

- 帮助退出码 **0**；缺少参数、未知命令、用法错误为 **2**；运行期/配置失败为 **1**。`setup server`/`serve`/`share` 也是 0 成功、1 运行或校验失败、2 用法。`doctor` 仅在已执行检查全部通过时为 0，任一失败为 1。`status` 只要产出报告就为 0（包括 `unknown`），用法错误为 2。
- `--password PW` 或 `TSUBASA_PASSWORD` 提供运行期密码。`socks5 --profile` 默认读取配置里命名的环境变量，显式 `--password` 优先。优先使用环境变量，避免真实密码留在 shell 历史或进程列表。
- 运行命令接受 `--obfs`（AES-256-CTR 外层 + 17 字节头，不是完整 TLS）和 `--obfs-prefix none|random|tls`。`--obfs-prefix` 需要 `--obfs`，除非 `socks5 --profile` 启用了 OBFS。
- 能力位仍是 v2 UDP：`client`/`server` 通告 `0`，`relay`/`socks5` 使用 `0x8`。没有 PQ，也没有已通过验收的产品级 carrier 切换。
- 运行期就绪信息/日志写 **stderr**；`socks5 --control` 的 NDJSON 是 stdout 例外。`setup`/`share` 的机密只按下文显式输出到 stdout；`--json` 有意省略机密。
- `198.51.100.x`、`example.com`、`doc-test-password` 是保留文档地址/测试密码，不是可部署端点或密码。

## 命令

### client

```text
client --listen HOST:PORT --server HOST:PORT [--password PW] [--fec[=N] | --fec-repairs N] [--fec-gen N] [--harq] [--reorder[=DEPTH|Nms]] [--basic] [--obfs ...]
```

绑定本地 UDP 应用套接字，把每个应用对端的报文经 v2 UDP 会话转发到 `--server`，回包返回原应用地址。它是 UDP 数据报转发器，不是 SOCKS/HTTP 代理。

### server

```text
server --listen HOST:PORT --upstream HOST:PORT [--password PW] [--fec[=N] | --fec-repairs N] [--fec-gen N] [--harq] [--reorder[=DEPTH|Nms]] [--basic] [--obfs ...]
```

在 UDP `--listen` 接收 v2 握手与数据会话；每个会话获得一个发往唯一 `--upstream` 的 UDP 套接字。它不是通用 TCP 代理、服务安装器或 TUN。

### relay

```text
relay --listen HOST:PORT --password PW [--obfs [--obfs-prefix STYLE]]
```

绑定 UDP `--listen`，终止 `capabilities=0x8` 的 v2 会话，解码自研临时 TSMS/1 STREAM 帧，并为每个请求目标建立 TCP 连接。域名在 relay 端解析。这里没有外层 FEC、reorder 或 PQ。

### socks5（SOCKS5 + HTTP 混合监听）

```text
socks5 --listen HOST:PORT --server HOST:PORT --password PW [--obfs [--obfs-prefix STYLE]] [--control]
socks5 --profile PATH [--listen HOST:PORT] [--server HOST:PORT] [--password PW] [--obfs [--obfs-prefix STYLE]] [--control]
```

绑定一个**无鉴权的混合 TCP 端口**，同时接受 SOCKS5 CONNECT 和 HTTP 代理客户端。`--profile` 默认监听 `127.0.0.1:1080`；`--listen` 可使用端口 `0`。首字节 `0x05` 走 SOCKS5，否则按 ASCII HTTP 方法 token 解析。

- **SOCKS5：** 仅 IPv4、IPv6 或域名目标的 CONNECT；拒绝 BIND 和 UDP ASSOCIATE。
- **HTTP：** `CONNECT host:port` 建立隧道（返回 `200 Connection Established`）；还支持 absolute-form 明文 HTTP/1.x（`GET`、`HEAD`、`POST`、`PUT`、`DELETE`、`OPTIONS`、`PATCH`）。改写为 origin-form，按目标 authority 设置 `Host`，移除逐跳代理头，加 `Connection: close`，转发 body 并中继响应。
- **HTTP 限制：** 每个明文 HTTP 连接只处理一个请求；无持久 keep-alive、响应重分帧或协议升级。TLS 必须用 `CONNECT`。请求头上限 32 KiB；格式错误/超限返回 400，不支持的方法 405，头部超时 408，连接失败 502/504。
- **共享状态与鉴权：** 两种协议共用同一 relay UDP 会话、连接器与计数器。目标域名由 relay 解析。任何能访问该端口的本地进程都可使用，因此只绑回环。它不是系统级安全代理；尚无真实浏览器/操作系统端到端验收。
- `--profile` 载入严格 v1 客户端配置，显式选项覆盖默认值。流模式下配置里的 FEC/HARQ/reorder 字段会被忽略，并在 stderr 警告。

### version

```text
version [--json]
--version [--json]
```

读取 CLI 程序集并输出版本、构建提交、运行时形态、运行时版本和 RID；不访问网络。`--json` 使用 schema `tsubasa-sharp.version`、`v=1`，字段 `version`、`buildCommit`、`runtime`（`CoreCLR` 或 `NativeAOT`）、`runtimeVersion`、`runtimeIdentifier`。元数据可能为 `unknown`；这不是更新检查。成功退出 0，用法错误 2。

### doctor（离线预检）

```text
doctor [--json] [--check] [--profile PATH] [--listen HOST:PORT] [--transport udp|tcp]
```

仅离线预检。默认检查：运行时/平台（.NET 11+、Windows/Linux/macOS、x64/arm64）、可执行文件可读性和内嵌密码学自测（Argon2id RFC 9106 向量、X25519 协商、AES-256-GCM seal/open）。可选 `--profile PATH` 校验 v1 客户端配置，不读取/打印命名的密码环境变量。可选 `--listen HOST:PORT` 校验数字 IP、`*` 或 `localhost`（不解析 DNS），并按 `--transport`（默认 `udp`）尝试绑定；成功只证明检查当刻可绑定。`--check` 是只报告自动化模式：它设置 `check=true`，绝不提示或修复。

JSON schema `tsubasa-sharp.doctor`、`v=1`：`mode=preflight`、`ok`、`complete=false`、`check`、`checkedAt`、`summary`、`checks[]`、`notRun[]`。`notRun` 含运行期专属 `service`、`clock-skew`、`look-site`、`local-handshake`、`listener-health`，以及不可用 `tun`、`route-dns-proxy-residue`、`install-permissions`。`ok: true` 只表示已执行的检查未失败，不验证 systemd、网络、look-site、TUN 或安装。已执行检查全通过退出 0，任一失败 1，用法 2；未请求的 `--profile`/`--listen` 检查为 `skipped`（`E_DOCTOR_NOT_REQUESTED`）。

### status（只读状态文件）

```text
status [--json] [--state-file PATH]
```

根据服务写入的状态文件报告 `stopped`、`running` 或 `unknown`。它不询问 systemd/其他服务管理器，也不探测端口。已提交的写入者是前台 `serve`：仅绑定后写 running，每 5 秒刷新，正常退出写 stopped。没有写入者时默认文件缺失会得到 `stopped`、`reason=state_file_missing`、`health=unknown`；这只是没有已知运行服务，不证明其他进程的状态。

默认状态文件：Windows `CommonApplicationData/TsubasaSharp/status.json`（通常 `C:\ProgramData\TsubasaSharp\status.json`）；macOS `/Library/Application Support/TsubasaSharp/status.json`；Linux `/run/tsubasa-sharp/status.json`。`--state-file PATH` 覆盖它。

状态文件是严格 JSON：schema `tsubasa-sharp.service-state`、version `1`，必需 `state`（`running`/`stopped`/`unknown`）和 UTC ISO-8601 `updatedAt`；可选 `pid`、`processStartTimeUtc`、`listen`、`health`。未知、重复或缺失字段会被拒绝。超过 30 秒为陈旧 -> `unknown` 且 `stale: true`；时间戳超前当前超过 5 秒、不可读或内容无效也得到 `unknown`。`running` 要求 `pid` 存活且启动时间匹配（容差 2 秒）；仅在确认 running 后复制报告的 `health`（当前 `serve` 写 `health=unknown`），`listen` 仅供信息展示，绝不探测。

`--json` 使用 schema `tsubasa-sharp.status`、`v=1`，字段 `state`、`health`、`healthSource`（`state-file` 或 `none`）、`stale`、`reason`、`detail`、`checkedAt`、`stateFile`、`evidence[]`。监听器证据始终 `not-checked`；服务管理器证据始终 `unsupported`。任何报告退出 0，用法错误 2。这不是端到端健康检查。

### setup server

```text
setup server --port PORT [--host HOST] [--listen HOST:PORT] [--name NAME]
             [--config PATH] [--uri-file PATH] [--qr-png PATH] [--force] [--json]
```

生成 32 字节随机共享密码和严格 v1 服务端配置（`tsubasa-sharp.server.config`、mode `relay`）。默认 `--listen 0.0.0.0:PORT`；`--host` 取 up、非回环、非隧道接口上第一个可用的公网/私网 IPv4 通告地址（排除回环和 `169.254.0.0/16`），找不到则回退 `127.0.0.1` 并警告仅本机。显式 `--host`/`--listen` 保留。其他默认：`--name basic-v1`、FEC generation 16/repairs 0、HARQ/reorder 关闭、`obfsPrefix=off`；`--config` 默认 Linux `/etc/tsubasa-sharp/server.json`，Windows/macOS 为用户目录路径。`--listen` 接受 IP 字面量、`*` 或 `localhost` 加端口。配置字段为 schema、version、mode、listen、advertise、name、password、fecGeneration、fecRepairs、harq、reorder、obfsPrefix。

已存在的配置/URI/QR 文件除非 `--force` 否则拒绝覆盖；config、URI、PNG 三个路径必须不同。原子写入且仅所有者可读写（Unix 0600；Windows 尽力应用仅当前用户的 ACL）。share URI 超过 QR 的 2331 UTF-8 字节上限时，在写任何文件之前以 `E_SETUP_QR_TOO_LARGE` 失败。不修改防火墙。

**输出约定：** 文本模式打印警告、含密码的 share URI 和编码同一密码的终端 QR。`--uri-file PATH` 把 URI 写入仅所有者可读文件，并从文本输出同时去掉 URI 和终端 QR。`--qr-png PATH` 写仅所有者可读的机密 PNG 并去掉终端 QR；文本仍打印 URI，除非同时给了 `--uri-file`。URI/QR 文件都按机密处理。

**JSON 约定：** 成功/错误 JSON 永远不含 share URI、密码、QR 载荷或终端 QR。成功：schema `tsubasa-sharp.setup.server`、`v=1`、`shareUri=null`、`containsSecret=false`、`terminalQr=false`、`configContainsSecret=true`、仅请求时 `qrPngContainsSecret` 为 true，另有 `ok`、`started=false`、`serviceManaged=false`、`lookSiteChecked=false`、`configPath`、`uriFile`、`name`、`advertise`、`listen`、调优字段、`qrPng`、`warning`、`nextSteps`。错误用 schema `tsubasa-sharp.setup.server.error`、`v=1`、`ok=false`、`started=false`、`code`、`message`（无机密）。自动化必须用 `--uri-file` 取得机密。

`setup server` 只创建文件：不安装或启动服务、不改防火墙、不探测 look-site 连通性。退出 0 已创建，1 运行/配置失败，2 用法。

### serve

```text
serve --config PATH [--state-file PATH]
```

载入严格 v1 服务端配置，用 Argon2id 派生 PSK，按需配置 OBFS，并运行真实 UDP relay 直到 Ctrl+C。不需要 GUI 或管理员权限。仅监听绑定后写运行态，之后每 5 秒刷新；状态 schema 为 `tsubasa-sharp.service-state` v1，含 `pid`、`processStartTimeUtc`、`listen`、`health=unknown`，其写入失败会停止 relay 并报错，而不是声称 running。Ctrl+C 把 running 改为 stopped；正常退出 0，配置/监听/状态/运行故障 1，用法 2。它不安装/启动系统服务、不探测 look-site、不管理 TUN，日志不含密码或 share URI。

### share inspect / export

```text
share inspect (--uri TEXT | --file PATH) [--json]
share export  (--uri TEXT | --file PATH) [--json]   (同样不含机密的输出)
```

校验一个 share URI（内联文本或 UTF-8 文件）并输出脱敏的配置描述。文本输出隐藏密码。`--json` 用 schema `tsubasa-sharp.share.export`、schemaVersion 1、`containsSecret=false`、`encrypted=false`、`warning`、`profile`、`integritySha256`。stdout 与 stderr 都不含密码/URI。校验错误退出 1：非 JSON 模式在 stderr 打印 `tsubasa-sharp: CODE: message`；`--json` 在 stdout 输出 schema `tsubasa-sharp.share.error`、`v=1`、`ok=false`、`code`、`importError`、`uriError`、`message`。错误码以 `E_SHARE_URI_` 或 `E_SHARE_IMPORT_` 开头。用法错误退出 2。这些命令不生成 QR、不保存配置、不修改环境、不访问网络。

### share qr（显式输出机密）

```text
share qr (--uri TEXT | --file PATH) [--png PATH] [--terminal] [--json] [--force]
```

校验相同输入并把完整 share URI 渲染为二维码。文本模式打印警告，默认在终端打印含密码的 QR；`--png PATH` 改写仅所有者可读的原子 PNG 并去掉终端 QR，`--terminal` 则同时打印两者。已存在的 PNG 除非 `--force` 否则拒绝；`--png` 必须与 `--file` 不同。`E_SHARE_QR_TOO_LARGE`（最多 2331 UTF-8 字节）、`E_SHARE_QR_PNG_EXISTS`、`E_SHARE_QR_PNG_WRITE_FAILED` 等失败不会回显机密。

`--json` 绝不打印终端 QR、share URI、密码或载荷字节；与 `--terminal` 同时出现时以 JSON 为准。成功 schema `tsubasa-sharp.share.qr`、`v=1`、`ok=true`、`containsSecret=true`（操作会处理机密）、`jsonContainsSecret=false`、`terminalQr=false`、`pngWritten`、`pngPath`、`pngContainsSecret`、`warning`。错误使用 `share.error` schema。这是有意的机密输出：不要截图、粘贴或记录日志。

## 选项

| 选项 | 命令 | 说明 |
|---|---|---|
| `--listen HOST:PORT` | client/server/relay/socks5/doctor | 运行监听；仅 socks5 允许端口 0；`*` 等于 `0.0.0.0`；IPv6 写 `[::1]:port`；doctor 仅绑定预检（端口 1..65535） |
| `--server HOST:PORT` / `--upstream HOST:PORT` | client/socks5 / server | 服务端或 relay 的 UDP 端点；server 的单一 UDP 上游目标 |
| `--password PW` | 运行命令 | 显式密码；否则环境变量；有 `--profile` 时用其命名变量 |
| `--profile PATH` | socks5/doctor | socks5 载入 v1 配置；doctor 仅校验且不读密码环境变量 |
| `--control` | socks5 | stdout 输出 NDJSON ready/stats/stopped；日志走 stderr |
| `--json` | version/doctor/status/setup server/share inspect/export/qr | 一个 UTF-8 JSON 对象；除布尔标记外不携带 setup/share 机密 |
| `--check` / `--transport udp|tcp` | doctor | 只报告自动化模式；可选绑定预检的传输 |
| `--state-file PATH` | status/serve | status 读取；serve 写入/心跳更新 |
| `--port PORT` / `--host HOST` / `--name NAME` | setup server | 监听端口；通告主机；服务端配置名（默认 `basic-v1`） |
| `--config PATH` | setup server/serve | setup 输出配置路径；serve 输入严格 v1 配置 |
| `--uri-file PATH` / `--qr-png PATH` / `--force` | setup server | 仅所有者可读的机密 URI/PNG；按下文抑制文本机密；覆盖已有文件 |
| `--png PATH` / `--terminal` / `--force` | share qr | 仅所有者可读 PNG；同时打印终端 QR；覆盖已有 PNG |
| `--basic` | client/server | 关闭自适应丢包探测；固定 DATA/FRAG |
| `--fec[=N]` | client/server | 固定外层 FEC；N 为每代修复数，默认 1，范围 1..256 |
| `--fec-repairs N` / `--fec-gen N` | client/server | 修复数 0..256（0 关闭 FEC/自适应探测）；源符号 1..256，默认 16 |
| `--harq` | client/server | 依赖 FEC 的 NACK 修复；要求 repairs > 0 |
| `--reorder[=DEPTH|Nms]` / `--reorder-depth N` / `--reorder-hold MS` / `--reorder-late MS` | client/server | 接收重排：depth 1..1048576（2 的幂，至少 8，默认 256），hold 1..60000 ms（默认 40），late 窗口 0..600000 ms（默认 1000） |
| `--obfs` / `--obfs-prefix STYLE` | 运行命令 | PSK 外层混淆；前缀 `none`/`random`（默认）或 `tls`；`--obfs-prefix` 需 `--obfs`，除非配置启用 |
| `-h`、`--help` | 所有命令/子命令 | 显示帮助，退出 0 |

没有 `--basic` 或显式 FEC 时，`client`/`server` 自适应探测丢包：若一轮回复返回不足 80%，该发送方启用外层 FEC（gen=16、repairs=8）+ HARQ。无丢包路径保持 basic。`--fec` 每 20 ms 冲刷未满代；`--harq` 保留近期已封存代并回应经过鉴权的 NACK。重排作用于重组后的内层 DATA/FRAG 序号。能力位仍是 `0`。

## Control 事件

`socks5 --control` 在绑定后向 stdout 每行输出并刷新一个 JSON 对象：

```json
{"v":1,"event":"ready","command":"socks5","listen":"127.0.0.1:1080","server":"198.51.100.20:8443"}
{"v":1,"event":"stats","timestampMs":1740000000000,"activeConnections":0,"totalConnections":0,"bytesUp":0,"bytesDown":0}
{"v":1,"event":"health","peerReachable":true}
{"v":1,"event":"stopped"}
```

- `ready`：实际绑定 `listen`（端口 0 时很重要）、解析后的 relay `server`；就绪日志也标出 `proxy=socks5+http`。
- `stats`：ready 后立即一次，此后约每 500 ms。`timestampMs` 为 Unix 毫秒。字段覆盖共享监听器上的全部客户端；`activeConnections` 是仍打开的已接受连接，`totalConnections` 为启动以来的接受总数。`bytesUp`/`bytesDown` 是共享总量：SOCKS5/HTTP CONNECT 为隧道载荷字节；明文 HTTP 为改写后的请求头加转发客户端字节，对比写回响应字节。只有总量，无单连接明细。
- `health`：运行期间周期性出现。`peerReachable` 表示已认证 relay 是否答复了保留的探针流（拒绝也算答复）；relay 不可达时本地 `stats` 可能仍继续出现，因此不能把 `stats` 当作对端存活证据。
- `stopped`：最终 stats 后尽力报告的关闭，不是成功保证。只有以上事件；不加 `--control` 时 stdout 不使用。

## 示例（仅保留文档值）

本地 relay + 混合代理：两个终端都设 `TSUBASA_PASSWORD=doc-test-password`，然后：

```bash
dotnet run --project src/TsubasaSharp.Cli -c Release -- relay --listen 127.0.0.1:8443
dotnet run --project src/TsubasaSharp.Cli -c Release -- socks5 --listen 127.0.0.1:1080 --server 127.0.0.1:8443 --control
```

在单个应用里显式配置 SOCKS5 或 HTTP 代理为 `127.0.0.1:1080`；这是拓扑示例，不是端到端测试。只绑回环；没有鉴权。setup、serve 与 share 示例见[快速开始](quick-start.md)；文件格式与 UI 行为见[配置与本地数据](configuration.md)。

## 尚未提供

没有 `upgrade`、`rollback`、`bench`、顶层安装命令、`tun` 或 `setup` 服务安装。`doctor` 是离线预检；`status` 只读状态文件；`version` 不检查更新。[packaging/linux/install.sh](../../packaging/linux/install.sh) 安装二进制/unit，但其静态检查器是 `scripts/ci/check-package.py`，本轮未在 Linux 上实际执行；没有签名或已发布归档。Share/QR 已实现，但没有加密备份、QR 扫描器，也没有桌面 UI 以外的自动导入。见[已知限制与路线](limitations-roadmap.md)。

---

[简体中文](cli.md) · [English](../en/cli.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 切片证据](../dev/evidence/m6-m7-slices-zh.md)
