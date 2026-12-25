# CLI 命令参考

> 最后更新：2026-12-25 · 状态：开发预览；本页的已提交基线（`c2801e4` 及之前）提供 `client`/`server`/`relay`/`socks5` 与 `version`/`doctor`/`status`，未安装到 PATH；正式安装流程 `setup`、`upgrade`、`rollback` 尚未交付。更晚的提交（`fe7104a`）新增了 `setup server`、`serve`、`share inspect/export`，不在本页已验证的基线内，见下方快照边界

**简体中文** · [English](../en/cli.md)

> **快照边界：** 本文记录截至 `c2801e4` 已提交的七个命令，也是本次文档更新实际验证过的范围。该快照时，`setup server`、`serve`、`share inspect/export` 的源码仍属未提交预览，没有纳入本文验证。随后提交 `fe7104a` 已把这些命令及其测试提交到仓库，但本页不描述它们、也不宣称已验证，请以这些命令的 `--help` 与对应提交的测试为准。同理，已提交的 TUN 设备适配器库（`c2801e4`）只有测试、未接入本文 CLI，不等于产品 TUN。

## 如何调用

当前构建产物是 `TsubasaSharp.Cli.(dll|exe)`；帮助文本里的 `tsubasa-sharp` 是正式命令名，但还没有打包安装到 `PATH`。从仓库根目录运行：

```bash
dotnet run --project src/TsubasaSharp.Cli -c Release -- --help
# 已构建时可改用：
dotnet src/TsubasaSharp.Cli/bin/Release/net11.0/TsubasaSharp.Cli.dll --help
```

下文语法中的 `tsubasa-sharp` 指代同一个 CLI。已提交基线有七个命令：`client`、`server`、`relay`、`socks5`，以及 `version`、`doctor`、`status`。`--version [--json]` 是 `version [--json]` 的别名。各子命令可用 `--help` 查看帮助；已交付面**没有** `bench`、`setup`、`upgrade` 或 `rollback` 命令（前述未提交工作树预览可能显示在研入口，不属承诺）。

## 通用行为

- 帮助返回退出码 **0**；无参数、未知命令、参数解析错误或用法错误返回 **2**；运行时致命错误返回 **1**。`doctor` 例外：所有已执行检查通过返回 0，任一已执行检查失败返回 1，用法错误返回 2。`status` 只要生成了报告就返回 0（即使状态是 `unknown`）。
- `--password PW` 或环境变量 `TSUBASA_PASSWORD` 提供口令；使用 `--profile` 时默认读取该档案命名的环境变量，显式 `--password` 优先。推荐环境变量，避免把真实口令留在 shell 历史或进程参数中。
- 运行时命令 `client`/`server`/`relay`/`socks5` 支持 `--obfs`，在线上用 PSK 外层混淆；当前是 AES-256-CTR 加 17 字节外层头，不是完整 TLS。`--obfs-prefix` 选 `none`/`random`（默认随机 5 字节前缀）或 `tls`。没有 `--obfs` 时使用 `--obfs-prefix` 会报错，除非 `socks5 --profile` 的档案自行启用。
- 当前协议切片保持 v2 UDP；`client`/`server` 的协商能力位为 `0`，`relay`/`socks5` 使用 `0x8`。没有 PQ 或经过验收的产品级载体切换。
- `version`、`doctor`、`status` 只把文本或 JSON 写到 **stdout**，不启动网络服务；运行时命令的就绪与日志写到 **stderr**，`socks5 --control` 的 NDJSON 是例外。
- 不要把示例地址 `198.51.100.x`、`example.com` 或测试口令 `doc-test-password` 当作可连接的部署。

## 命令

### client

```text
client --listen HOST:PORT --server HOST:PORT [--password PW] [--fec[=N] | --fec-repairs N] [--fec-gen N] [--harq] [--reorder[=DEPTH|Nms]] [--basic] [--obfs ...]
```

绑定本地 UDP 应用套接字。每个应用对端建立到 `--server` 的 v2 UDP 会话，握手重试从 250 ms 翻倍到 5 s，回应发回原应用地址。`--server` 填服务端 UDP 地址。它是 UDP 数据报转发实验，不是 SOCKS/HTTP 代理。

### server

```text
server --listen HOST:PORT --upstream HOST:PORT [--password PW] [--fec[=N] | --fec-repairs N] [--fec-gen N] [--harq] [--reorder[=DEPTH|Nms]] [--basic] [--obfs ...]
```

在 UDP `--listen` 上接收 v2 握手与数据会话；每个会话建立连接 `--upstream` 的 UDP 套接字，把解密后的 DATA/FRAG 数据报发往该单一目标。没有 TCP/HTTP 监听、任意目标代理或系统路由控制。

### relay

```text
relay --listen HOST:PORT --password PW [--obfs [--obfs-prefix STYLE]]
```

绑定 UDP `--listen`，终止 `capabilities=0x8` 的 v2 会话，解码**自有临时 TSMS/1** STREAM 帧，并为每个流打开到目标的 TCP 连接；域名在 relay 上解析。没有外层 FEC、重排或 PQ。`--obfs` 时只与启用混淆的客户端通信。

### socks5（SOCKS5 + HTTP 混合监听）

```text
socks5 --listen HOST:PORT --server HOST:PORT --password PW [--obfs [--obfs-prefix STYLE]] [--control]
socks5 --profile PATH [--listen HOST:PORT] [--server HOST:PORT] [--password PW] [--obfs [--obfs-prefix STYLE]] [--control]
```

绑定一个**无认证的混合 TCP 端口**，在同一 `--listen` 上同时接受 SOCKS5 CONNECT 与 HTTP 代理客户端；默认监听 `127.0.0.1:1080`（使用 `--profile` 时），`--listen` 可指定端口 `0` 由系统分配。首个字节为 `0x05` 时按 SOCKS5 处理，否则按 ASCII HTTP 方法词处理。

- **SOCKS5：** 仅 CONNECT，目标可为 IPv4、IPv6 或域名；BIND 与 UDP ASSOCIATE 会被拒绝。
- **HTTP：** 支持 `CONNECT host:port` 隧道（返回 `200 Connection Established`），以及 absolute-form 的明文 HTTP/1.x 请求（`GET`、`HEAD`、`POST`、`PUT`、`DELETE`、`OPTIONS`、`PATCH`）。代理把请求行改写为 origin-form，用请求目标的 authority 重写 `Host`，移除逐跳代理头并添加 `Connection: close`，转发请求体和上游响应。
- **HTTP 限制：** 普通 HTTP 每个客户端连接只处理一个请求；不支持持久 keep-alive、响应重新分帧或协议升级（例如普通 HTTP 请求里的 WebSocket Upgrade）。需要端到端 TCP 的应用（包括 TLS）必须使用 HTTP `CONNECT`；它不属于本命令的明文 HTTP 改写路径。请求头上限 32 KiB；畸形/超限返回 400，方法不支持返回 405，读取请求头过时返回 408，连接目标失败返回 502/504。
- **共享资源：** 两种协议共用同一个 `relay` UDP 会话、连接器和计数器；目标域名由 relay 解析，而不是本地 `socks5` 进程。所有流仍经过自有 TSMS/1，不是上游 streams 线兼容实现。
- **无认证/无 ACL：** 任何能连到该端口的进程都可以使用它；只应绑定回环地址。日志不记录请求行、目标、请求头值、载荷或凭据。
- **验证边界：** HTTP 桥与混合监听最初在 `caf2e57` 以库和单元测试加入，CLI 接线与混合监听测试在 `2956168` 提交；没有真实浏览器、真实网络或操作系统系统代理的端到端验收。较早的构建可能仍是仅 SOCKS5，应以 `socks5 --help` 为准。

`--profile` 使用严格 v1 客户端档案，显式选项覆盖档案；档案的 FEC/HARQ/重排字段在本地流模式中被忽略并在 stderr 警告。

### version

```text
version [--json]
--version [--json]
```

读取当前 CLI 构建程序集并打印版本、构建提交、运行时形态、运行时版本与 RID；不访问网络。文本输出每行一个字段；`--json` 输出一个 UTF-8 JSON 对象，schema 为 `tsubasa-sharp.version`、`v` 为 `1`，字段为 `version`、`buildCommit`、`runtime`（`CoreCLR` 或 `NativeAOT`）、`runtimeVersion`、`runtimeIdentifier`。构建元数据可能为 `unknown`；这不是已发布安装包或升级可用性的声明。退出码：0 成功，2 用法错误。

### doctor（离线预检）

```text
doctor [--json] [--check] [--profile PATH] [--listen HOST:PORT] [--transport udp|tcp]
```

只做**离线预检**。默认执行：运行时与平台（.NET 11 或更高，Windows/Linux/macOS，x64/arm64）、可执行文件可读性，以及内嵌密码学自检（Argon2id RFC 9106 向量、X25519 协商、AES-256-GCM 封装/解封）。可选用 `--profile PATH` 严格加载并校验现有 v1 客户端档案（**不读取也不打印**档案指定的口令环境变量），以及用 `--listen HOST:PORT` 校验监听地址（只接受数字 IP、`*` 或 `localhost`，不做 DNS 查询；端口 1..65535）并尝试按 `--transport`（默认 `udp`）绑定。绑定成功只证明检查当时该地址可用，检查不启动长期服务。

`--check` 只是面向自动化的只报告模式：令 JSON 的 `check` 为 `true`，不会提问、修复或改变检查项。

文本与 JSON 字段一致。JSON schema 为 `tsubasa-sharp.doctor`、`v` 为 `1`，字段包括 `mode`（总是 `preflight`）、`ok`、`complete`（总是 `false`）、`check`、`checkedAt`、`summary`（`pass`/`fail`/`skipped`/`runtimeOnly`/`unavailable`）、`checks[]`（`id`/`status`/`code`/`detail`/`data`）与 `notRun[]`。未运行的检查明确列在 `notRun`，绝不计入通过：

- **runtime-only（未执行）：** `service`、`clock-skew`、`look-site`、`local-handshake`、`listener-health`。
- **unavailable（本构建未提供）：** `tun`、`route-dns-proxy-residue`、`install-permissions`。

因此 `ok: true` **只表示已执行的检查没有失败**，不表示系统服务、时钟偏差、真实网络握手、监听器健康、TUN、路由/DNS/代理残留或安装权限已被检查，也不表示产品可用。`doctor` 不检查系统服务、不访问网络、不要求提权、不执行 TUN 检查。退出码：0 所有已执行检查通过；1 任一已执行检查失败；2 用法错误。未传 `--profile` 或 `--listen` 时相应检查为 `skipped`（`E_DOCTOR_NOT_REQUESTED`）。

### status（只读状态文件）

```text
status [--json] [--state-file PATH]
```

从**服务写入的状态文件**报告 `stopped`、`running` 或 `unknown`；不会查询 systemd 等服务管理器，也不会探测端口或监听器。已提交源码中没有产品服务写入这个文件（测试会生成样例），所以通常默认路径不存在，得到 `stopped`、`reason: state_file_missing` 与 `health: unknown`；这只表示没有已知运行中的服务，不是对某个外部进程的探活。工作树中未提交的 `serve` 预览自称在绑定后写入并心跳刷新该文件，但未验收，本文不把它当作已交付服务生产者。

默认状态文件：Windows 为 `CommonApplicationData/TsubasaSharp/status.json`（通常 `C:\ProgramData\TsubasaSharp\status.json`）；macOS 为 `/Library/Application Support/TsubasaSharp/status.json`；Linux 为 `/run/tsubasa-sharp/status.json`。用 `--state-file PATH` 可指定其他路径。

状态文件是严格 JSON：`schema` 为 `tsubasa-sharp.service-state`、`version` 为 `1`，必需 `state`（`running`/`stopped`/`unknown`）与 UTC ISO-8601 的 `updatedAt`；`pid`、`processStartTimeUtc`、`listen`、`health` 可选。未知/重复/缺少必需字段都会被拒绝。文件超过 30 秒视为过期并降为 `unknown`、`stale: true`；时间戳超前超过 5 秒、无法读取或内容无效也为 `unknown`。`running` 必须有 `pid` 与 `processStartTimeUtc`，且进程存活、启动时间误差在 2 秒内，否则为 `unknown`。`health` 只在对 `running` 确认后按文件报告；否则为 `unknown`。`listen` 仅是信息字段，永不探测。

`--json` 输出 schema `tsubasa-sharp.status`、`v` 为 `1` 的对象，包含 `state`、`health`、`healthSource`（`state-file` 或 `none`）、`stale`、`reason`、`detail`、`checkedAt`、`stateFile` 与 `evidence[]`。证据中的 `listener` 始终是 `not-checked`，`service-manager` 始终是 `unsupported`。生成报告（包括 `stopped`/`unknown`）退出码为 0，用法错误为 2。状态文件报告不能证明监听、隧道连通性或真实健康。

## 选项一览

| 选项 | 命令 | 范围与说明 |
|---|---|---|
| `--listen HOST:PORT` | client/server/relay/socks5/doctor | 运行时本地监听；仅 socks5 允许端口 `0`；`*` 视作 `0.0.0.0`；IPv6 主机要写 `[::1]:port`。doctor 仅用于绑定预检，端口 1..65535 |
| `--server HOST:PORT` | client/socks5 | 服务端 UDP 地址（client）或 relay UDP 地址（socks5） |
| `--upstream HOST:PORT` | server | 解密后数据报转发的单一 UDP 目标 |
| `--password PW` | 运行时命令 | 显式口令；省略时用环境变量；`--profile` 下用档案命名的变量 |
| `--profile PATH` | socks5/doctor | socks5：严格读取 v1 档案并连接；doctor：只严格校验档案，不读取口令环境变量 |
| `--control` | socks5 | 向 stdout 输出 NDJSON ready/stats/stopped，日志仍在 stderr |
| `--json` | version/doctor/status | 输出单个 UTF-8 JSON 对象而不是文本 |
| `--check` | doctor | 只报告自动化模式，设置 `check=true`，不修复 |
| `--transport udp|tcp` | doctor | 与 `--listen` 搭配的绑定预检传输，默认 `udp` |
| `--state-file PATH` | status | 覆盖默认服务状态文件路径，只读 |
| `--basic` | client/server | 禁用默认自适应丢包探测，发送固定明文帧内的 DATA/FRAG（无 FEC） |
| `--fec[=N]` | client/server | 固定外层 FEC，每代 N 个修复，N 默认 1，范围 1..256 |
| `--fec-repairs N` | client/server | 每代修复数 0..256；`0` 关闭 FEC 和自适应探测 |
| `--fec-gen N` | client/server | 每代源数据块数 1..256，默认 16 |
| `--harq` | client/server | 有 FEC 时启用 NACK 驱动的修复；要求修复数大于 0 |
| `--reorder[=DEPTH|Nms]` | client/server | 启用接收侧重排；填数字为环深度，后缀 `ms` 为保留时间；不填使用默认值 |
| `--reorder-depth N` | client/server | 启用重排并设置环深度，1..1048576（向上取 2 的幂，最小 8；默认 256） |
| `--reorder-hold MS` | client/server | 启用重排并设置保留时间 1..60000 ms（默认 40；可带 `ms`） |
| `--reorder-late MS` | client/server | 启用重排并设置迟到接收窗 0..600000 ms（默认 1000；0 丢弃迟到数据） |
| `--obfs` | 运行时命令 | 对所有线上 UDP 数据报启用 PSK 外层混淆 |
| `--obfs-prefix STYLE` | 运行时命令（需 `--obfs` 或档案启用） | `none`/`random`（默认 random 5 字节）或 `tls`（以 TLS record 样式开头的 17 字节头） |
| `-h`、`--help` | 全部及子命令 | 显示帮助并返回 0 |
| `--version [--json]` | 顶层别名 | 等价于 `version [--json]` |

`client`/`server` 在没有 `--basic` 且没有显式 FEC 参数时，默认运行自适应丢包探测：周期性发送小型加密 PROBEREQ/PROBE，若一轮回应少于 80%，该发送方开启 `gen=16, repairs=8` 的外层 FEC 与 HARQ。无丢包路径保持普通 DATA/FRAG。`--fec` 会在每 `--fec-gen` 个源数据块或 20 ms 时发送 FECREPAIR；`--harq` 保存最近封存的代数并响应认证 NACK。重排作用于解密并重组后的内部 DATA/FRAG 序号，不是线帧计数器。能力位仍为 `0`。

## Control 事件

`socks5 --control` 在监听器绑定后向 stdout 输出每行一个 UTF-8 JSON 对象（并立即 flush），标准日志仍在 stderr：

```json
{"v":1,"event":"ready","command":"socks5","listen":"127.0.0.1:1080","server":"198.51.100.20:8443"}
{"v":1,"event":"stats","timestampMs":1740000000000,"activeConnections":0,"totalConnections":0,"bytesUp":0,"bytesDown":0}
{"v":1,"event":"stopped"}
```

- `ready` 的 `listen` 是实际绑定的端点（端口 0 时很重要），`server` 是解析后的 relay 端点；当前帮助还会在 ready 日志中标明 `proxy=socks5+http`。
- `stats` 在 ready 后立即发送，之后约每 500 ms 一次。`timestampMs` 是 Unix 毫秒。字段覆盖同一混合监听上的 SOCKS5 与 HTTP 客户端：`activeConnections` 是仍打开的已接受客户端连接数，`totalConnections` 是启动以来已接受数。`bytesUp`/`bytesDown` 是共享计数器：SOCKS5 CONNECT 与 HTTP CONNECT 统计成功建立隧道后的负载字节；普通 HTTP 的 `bytesUp` 统计重写后的请求头字节和转发的客户端字节，`bytesDown` 统计转发给客户端的响应字节。它们是总量，不是逐连接明细。
- `stopped` 在关闭时尽力输出（最后一条 stats 之后），不是成功保证。没有其他事件类型。没有 `--control` 时 stdout 不使用。

## 本地回环示例（仅演示拓扑）

先在两个终端分别设置同一个**测试**环境口令：

```bash
# bash：export TSUBASA_PASSWORD='doc-test-password'
# PowerShell：$env:TSUBASA_PASSWORD = 'doc-test-password'
```

终端 1 启动 relay，终端 2 启动本地混合代理预览：

```bash
dotnet run --project src/TsubasaSharp.Cli -c Release -- relay --listen 127.0.0.1:8443
dotnet run --project src/TsubasaSharp.Cli -c Release -- socks5 --listen 127.0.0.1:1080 --server 127.0.0.1:8443 --control
```

然后把某个本地应用的 SOCKS5 或 HTTP 代理显式设为 `127.0.0.1:1080`（具体是否支持由应用决定）。这只是本机拓扑示例，未在本页中做端到端连通性验证；端口可能已被占用，应用必须支持所选代理协议，而且不会接管所有流量或 DNS。无认证混合监听只应绑定回环地址。完整模式和边界见[代理模式与限制](proxy-modes.md)。

## 尚未交付的命令与能力

[PLAN](../PLAN.md) 第 8 章及 M8 中的正式 `setup` 安装流程、`upgrade`、`rollback` 仍未交付：没有正式安装器、系统服务、自动升级、产品级回滚、签名发布、权限 Helper 或系统服务管理集成。`version`、`doctor` 与 `status` 是有限的只读/离线基线，不能替代上述流程：`doctor` 只做离线预检，`status` 只读状态文件。`version` 也不是升级可用性检查。[Share 库](../../src/TsubasaSharp.Share/README.md) 已有版本化 URI 与导入/导出实现，`TsubasaSharp.Qr`（`068704c`）已提交终端/PNG 渲染库，但已提交 CLI/UI 没有分享、二维码、扫码或导入入口；工作树中未提交的 `share` CLI 只是在研预览。未提交的 `setup server` 源码只生成配置/分享 URI（不安装或启动服务），`serve` 是预览背景进程——它们未经本文验证，不是可用安装器或服务管理。

---

[简体中文](index.md) · [English](../en/index.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 切片证据](../dev/evidence/m6-m7-slices-zh.md)
