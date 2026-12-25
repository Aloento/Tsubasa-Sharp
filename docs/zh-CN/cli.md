# CLI 命令参考

> 最后更新：2026-12-25 · 基线 `ae7c4c0` · 状态：开发预览；包含提权 `tun` 与签名 `upgrade`/`rollback`/`rollout` 命令；Linux TUN 已有一次隔离实跑，但仍无已发布安装器或真实 Linux/systemd rollout 验收

**简体中文** · [English](../en/cli.md)

## 调用方式

源码构建产物是 `TsubasaSharp.Cli.dll`（Windows 旁边有 `.exe`）。Linux 安装包布局会安装名为 `tsubasa-sharp` 的启动器，但源码检出不会把任何东西加入 `PATH`。在仓库根目录：

```bash
dotnet run --project src/TsubasaSharp.Cli -c Release -- --help
dotnet src/TsubasaSharp.Cli/bin/Release/net11.0/TsubasaSharp.Cli.dll --help
```

下文 `tsubasa-sharp` 指同一个 CLI。已提交的顶层命令与别名：`client`、`server`、`relay`、`socks5`、`tun`、`version`（也支持 `--version`）、`doctor`、`status`、`setup server`、`serve`、`share inspect`、`share export`、`share qr`、`upgrade`、`rollback`、`rollout status|recover|bootstrap`。其中部分需要 OS 权限、签名 manifest、受信任公钥或已安装的 rollout 布局；help 列出不代表验收通过。

## 通用行为

- **退出码：** help 为 0；缺失/无效参数、未知命令与用法错误为 2；运行/配置/校验失败为 1。`setup server`/`serve`/`share`：0 成功，1 操作或校验失败，2 用法。`doctor`：仅当每个已执行检查通过为 0，任一已执行检查失败为 1，用法错误为 2。`status`：产生任何报告（含 `unknown`）为 0，用法错误为 2。`tun`：0 干净停止，1 操作失败或恢复仍 pending，2 用法。`upgrade`/`rollback`/`rollout bootstrap`/`rollout recover`：0 成功或已 active，1 失败/已回滚/回滚失败/bootstrap 不健康/取消，2 用法；`rollout status`：0 成功，1 状态/IO 失败，2 用法。
- **密码：** `--password PW` 覆盖环境变量默认值；省略时 `client`/`server`/`relay` 与无 profile 的 `socks5` 使用 `TSUBASA_PASSWORD`。`socks5 --profile` 或 `tun --profile` 默认使用 profile 指定的环境变量，`--password` 优先。优先用环境变量；命令行秘密可能出现在历史/进程列表。
- **混淆：** `--obfs` 启用带 17 字节头的 PSK 外层 AES-256-CTR（不是完整 TLS）。`--obfs-prefix none|random|tls` 需要 `--obfs`，除非 `socks5 --profile`/`tun --profile` 已由 profile 启用。
- **能力：** `client`/`server` 通告 `0`；`relay`/`socks5` 握手协商 `0x108`（临时流能力 `0x8` + 认证 UDP 数据报扩展 `0x100`）。UDP 扩展只用于 TUN/relay 数据面；本地 `socks5` 监听器仍只接受 TCP。没有 PQ 或已验收的产品载体切换。
- **输出流/日志：** 就绪与日志写 **stderr**；`socks5 --control` NDJSON 是 stdout 例外。`version --json`、诊断、setup/share、serve 日志与 rollout 可能在 stdout 输出文档中规定的结构化数据。没有 `--control` 时 `socks5` 不使用 stdout。
- **示例：** `198.51.100.x`、`example.com` 与 `doc-test-password` 是保留/测试值，不是可部署端点或凭据。

## 网络与服务命令

### client

```text
client --listen HOST:PORT --server HOST:PORT [--password PW] [--fec[=N] | --fec-repairs N]
    [--fec-gen N] [--harq] [--reorder[=DEPTH|Nms]] [--basic] [--obfs ...]
```

绑定本地 UDP 应用套接字，经 v2 UDP 会话把每个应用对端数据报转发到 `--server`；回复返回原应用对端。它是 UDP 数据报转发器，不是 SOCKS/HTTP 或 TUN 捕获。没有 `--basic` 或显式 FEC 时，发送端自适应探测丢包：若一轮探测回复少于 80%，启用外层 FEC（`gen=16`、`repairs=8`）加 HARQ；无丢包路径保持 basic。`--fec` 保持能力为 0，并在 20 ms 后刷新不完整代。`--harq` 要求 repairs > 0。reorder 需显式开启：深度 1–1048576（默认 256，最小 8 且为 2 的幂），hold 1–60000 ms（默认 40），late 窗口 0–600000 ms（默认 1000）。

### server

```text
server --listen HOST:PORT --upstream HOST:PORT [--password PW] [--fec[=N] | --fec-repairs N]
    [--fec-gen N] [--harq] [--reorder[=DEPTH|Nms]] [--basic] [--obfs ...]
```

在 UDP `--listen` 接收 v2 握手/数据会话；每个会话获得一个指向单一 `--upstream` 目标的 UDP 套接字。它不是通用 TCP 代理、服务安装器或 TUN。

### relay

```text
relay --listen HOST:PORT --password PW [--obfs [--obfs-prefix STYLE]]
```

绑定 UDP `--listen`，终结 v2 会话（协商能力 `0x108`：流 `0x8` + 认证 UDP 扩展 `0x100`），解码内部临时 TSMS/1 流多路复用，解析请求域名并建立目标 TCP 连接；容量允许时也服务认证 UDP 数据报 flow，每个 flow 固定校验目标、best effort、不重传/不保序、有界队列丢弃计数、单 relay 不自动重连。relay 的域名拨号采用 IPv4 优先、250 ms 交错的 Happy Eyeballs。它没有外层 FEC/reorder/PQ，也不兼容 upstream-streams 线协议。

### socks5（SOCKS5 + HTTP 混合监听）

```text
socks5 --listen HOST:PORT --server HOST:PORT --password PW [--obfs [--obfs-prefix STYLE]] [--control]
socks5 --profile PATH [--listen HOST:PORT] [--server HOST:PORT] [--password PW] [--obfs [--obfs-prefix STYLE]] [--control]
```

绑定一个**无认证的本地 TCP 端口**，同时服务 SOCKS5 CONNECT 与 HTTP 代理客户端。`--profile` 将监听默认设为 `127.0.0.1:1080`；`--listen` 可用端口 0。首字节 `0x05` 选择 SOCKS5；否则按 ASCII HTTP 方法 token 解析。

- **SOCKS5：** 仅 CONNECT，支持 IPv4、IPv6 或域目标；拒绝 BIND 与 UDP ASSOCIATE。
- **HTTP：** `CONNECT host:port` 隧道，以及单条 absolute-form 纯 HTTP/1.x 请求（`GET`、`HEAD`、`POST`、`PUT`、`DELETE`、`OPTIONS`、`PATCH`）。它改写为 origin-form，按目标 authority 设置 `Host`，移除逐跳代理头，加 `Connection: close`，转发 body 并转发响应。
- **HTTP 限制：** 每条纯 HTTP 连接只处理一条请求；不支持持久 keep-alive、响应重分帧或协议升级。请求头最多 32 KiB；畸形/超限头返回 400，不支持的方法 405，头超时 408，连接器失败 502/504。TLS 请用 `CONNECT`。
- **共享/认证：** 两种协议共用一个 relay UDP 会话、连接器、解析器与计数器；与 relay 握手协商 `0x108`，但本地监听器自身仍不接受 UDP ASSOCIATE，UDP 仅用于 TUN 到 relay 的认证 flow。目标域名由 relay 解析。任何能访问该端口的本地进程都可使用；只绑定回环地址。没有完整浏览器验收。
- **Profile：** 严格 v1 profile 提供服务器、端口、密码环境变量名与混淆前缀；显式选项覆盖。流模式中 profile 的 FEC/HARQ/reorder 被忽略，并在 stderr 警告。

### tun（提权 IPv4 TUN 前端）

```text
tun --profile PATH [--password PW] [--rules PATH] [--dns IP[,IP]] [--relay-ip IP]
    [--interface NAME] [--mtu N] [--journal PATH] [--wintun-dll PATH] [--create-adapter]
    [--linux-dns-backend resolvectl|resolvconf] [--system-dns IP[,IP]] [--run-seconds N]
```

通过 `TunnelHost` + `Tun.Runtime` 启动提权、前台 IPv4 TUN 会话。默认规则为 `GROUP g type=manual nodes=relay selected=relay` 加 `RULE MATCH,PROXY(g)`。`--rules PATH` 最多读 1 MiB，只接受 `GROUP`、带 PROXY/REJECT 的 `DOMAIN`/`DOMAIN-SUFFIX` 和末尾 `MATCH,PROXY(group)`、`MATCH,REJECT` 或 `MATCH,DIRECT`；其他规则类型在启动前拒绝。**每条非 MATCH 的 DIRECT 规则都被拒绝**（`E_TUN_RULES_UNSUPPORTED`），域相关 DIRECT 尚未接通。末尾 `MATCH,DIRECT` 只在平台能构造被捕获上游的直连 socket 保护时接受（Linux `SO_BINDTODEVICE`；Windows `IP_UNICAST_IF`/`IPV6_UNICAST_IF` + 绑定上游），否则启动前拒绝；使用它时未匹配名字默认走直连真实 IP DNS（无 fake-IP）。被代理域名用 fake-IP（`198.18.0.0/16`）与 relay 侧解析。

TCP 与经认证 relay 的代理 UDP 可用：relay/socks5 握手能力 `0x108`（流 `0x8` + UDP 扩展 `0x100`），每个 flow 目标由 relay 固定校验，best effort、不重传/不保序、有界队列丢弃计数、单 relay 不自动重连；不协商或拒绝时 flow 失败关闭，绝不回退直连。ICMP、IPv6、完整非域名规则与 DoH/DoT TUN 接线未完成；`DnsTls`/`DnsTransportFactory` 和 `data/rule-data` 仍仅为库级。

`--dns` 接受 1–4 个 IPv4 上游（默认 `1.1.1.1,9.9.9.9`）；OS DNS 汇点默认隧道对端 `TunnelAddress + 1`，让应用 DNS 进入 TUN 处理 fake-IP/域名规则。`--system-dns IP[,IP]` 可覆盖 OS 汇点，但必须为可用隧道子网主机且不同于隧道地址、上游和 relay 绕过地址。`--linux-dns-backend` 默认 `resolvectl`（每链路）；`resolvconf` 仅 Linux，原子写入 `/etc/resolv.conf` 并 journal 旧目标/内容，退出精确恢复。`--run-seconds N`（`1..86400`）把超时取消接到干净停止，便于自动化验证；省略则运行到 Ctrl+C。

`--relay-ip` 用于 relay 连接和绕过路由；省略时在改路由前从 profile 服务器解析一次 IPv4。`--interface` 默认 `tsubasa0`；`--mtu` 默认 `1400`（`576..65535`）；`--journal` 覆盖 `LocalApplicationData/TsubasaSharp/tunnel-host.journal.json`。`--password` 不打印，但值会出现在 argv/进程列表；优先用 profile 的环境变量。`--create-adapter` 创建 Wintun 适配器，否则 Windows 需已有适配器；`wintun.dll` 位于应用目录或由 `--wintun-dll` 指定，仓库不分发。Linux 需要 root/`CAP_NET_ADMIN`、`/dev/net/tun`、iproute2 与对应 DNS 后端工具；`SO_BINDTODEVICE` 直连保护还需 `CAP_NET_RAW`。

退出码：0 干净停止，1 失败/恢复 pending，2 用法。help 错误码：`E_TUN_RULES_UNREADABLE`、`E_TUN_RULES_INVALID`、`E_TUN_RULES_UNSUPPORTED`、`E_TUN_RELAY_ADDRESS`、`E_TUN_RUN_FAILED`、`E_TUN_STOP_FAILED`、`E_TUN_RESTORE_PENDING`（组合选项无效可能为 `E_TUN_OPTIONS_INVALID`）。Linux 在隔离 netns 已有一次 75 秒正常生命周期实跑，证明路由/DNS 接管、fake-IP+relay TCP、域名 REJECT、代理 UDP echo 和退出恢复，详见 [TUN、DNS 与规则](tun-dns-rules.md)；它不是完整 G12/G13，且 Windows Wintun/macOS/Android 未实跑。TUN 未接入桌面 UI。

### version

```text
version [--json]
--version [--json]
```

读取 CLI 程序集元数据：`version`、`buildCommit`、运行时形态（`CoreCLR` 或 `NativeAOT`）、`runtimeVersion`、`runtimeIdentifier`。JSON schema 为 `tsubasa-sharp.version`、`v=1`；元数据可能为 `unknown`。不做网络/更新检查。成功 0，用法错误 2。

### doctor（离线预检）

```text
doctor [--json] [--check] [--profile PATH] [--listen HOST:PORT] [--transport udp|tcp]
```

仅离线预检。默认：运行时/平台、可执行文件可读性、内嵌加密自检（Argon2id、X25519、AES-256-GCM）。可选 `--profile PATH` 校验 v1 客户端 profile，但不读取/打印命名的密码环境变量。可选 `--listen` 校验数字 IP、`*` 或 `localhost`（不做 DNS），并按 `--transport`（默认 `udp`；端口 1..65535）尝试绑定；成功只说明检查时可用。`--check` 设置 `check=true` 供只报告自动化使用，从不提示或修复。

JSON schema `tsubasa-sharp.doctor`、`v=1`：`mode=preflight`、`ok`、`complete=false`、`check`、`checkedAt`、`summary`、`checks[]`、`notRun[]`。`notRun` 列出仅运行时检查的 `service`、`clock-skew`、`look-site`、`local-handshake`、`listener-health` 与尚不可用的 `tun`、`route-dns-proxy-residue`、`install-permissions`。未请求的可选检查标为 `skipped`（`E_DOCTOR_NOT_REQUESTED`）。`ok: true` 只表示已执行检查未失败，不表示 systemd/网络/TUN/安装均正常。已执行全部通过 0，任一已执行失败 1，用法 2。

### status（只读服务状态）

```text
status [--json] [--state-file PATH]
```

从 `serve` 写的状态文件报告 `stopped`、`running` 或 `unknown`。不查询 systemd，也不探测端口。默认：Linux `/run/tsubasa-sharp/status.json`；Windows 通常为 `CommonApplicationData/TsubasaSharp/status.json`；macOS 为 `/Library/Application Support/TsubasaSharp/status.json`；可用 `--state-file PATH` 覆盖。默认文件缺失时得到 `stopped`、`reason=state_file_missing`、`health=unknown`——表示没有已知正在运行的服务，不是对其他进程的证明。

状态文件：严格 JSON schema `tsubasa-sharp.service-state`，version 1，必需 `state`（`running|stopped|unknown`）与 UTC ISO-8601 `updatedAt`；可选 `pid`、`processStartTimeUtc`、`listen`、`health`。未知/重复/缺失字段失败。超过 30 秒视为过期 -> `unknown`、`stale=true`；无效/不可读文件或未来时间也变为 `unknown`。`running` 要求存活的 `pid` 且启动时间匹配在 2 秒内；只在确认 running 后复制 `health`（`serve` 写 `unknown`）。`listen` 仅供参考，从不探测。`serve` 绑定后每 5 秒刷新；干净 Ctrl+C 写 stopped。

JSON schema `tsubasa-sharp.status`、`v=1`：`state`、`health`、`healthSource`（`state-file` 或 `none`）、`stale`、`reason`、`detail`、`checkedAt`、`stateFile`、`evidence[]`。监听证据始终为 `not-checked`；服务管理器证据始终为 `unsupported`。报告均退出 0，用法错误 2。不是端到端健康检查。

## 设置、serve 与分享命令

### setup server

```text
setup server --port PORT [--host HOST] [--listen HOST:PORT] [--name NAME]
    [--config PATH] [--uri-file PATH] [--qr-png PATH] [--force] [--json]
```

生成 32 字节随机分享密码与严格 v1 服务器配置（`tsubasa-sharp.server.config`，mode `relay`）。默认：`--listen 0.0.0.0:PORT`；`--host` 为第一个可用对外通告 IPv4，来自 up、非回环、非隧道接口（排除回环与链路本地），否则回退到 `127.0.0.1` 并警告仅本机。显式 host/listen 会保留。`--name` 默认 `basic-v1`；FEC generation 16/repairs 0，HARQ/reorder 关闭，obfsPrefix `off`。`--config` 默认 Linux `/etc/tsubasa-sharp/server.json`，Windows/macOS 为每用户目录。`--listen` 接受 IP 字面量、`*` 或 `localhost` 加端口。字段：schema、version、mode、listen、advertise、name、password、fecGeneration、fecRepairs、harq、reorder、obfsPrefix。

已存在的 config/URI/QR 文件除非 `--force` 否则拒绝覆盖；config、URI、PNG 必须是不同路径。文件原子写入且仅所有者可访问（Unix 0600；Windows 尽力设置当前用户 ACL）。分享 URI 超过 QR 最大 2331 UTF-8 字节时，在写入前以 `E_SETUP_QR_TOO_LARGE` 失败。不改防火墙。

文本模式默认打印警告、含明文的分享 URI 与终端 QR。`--uri-file PATH` 写仅所有者可读的 URI 文件，并从文本输出中隐藏 URI 与终端 QR。`--qr-png PATH` 写仅所有者可读的秘密 PNG 并隐藏终端 QR；若不同时给 `--uri-file`，文本仍打印 URI。JSON 成功/错误**绝不**包含 URI/密码/QR payload；成功 schema `tsubasa-sharp.setup.server`、`v=1`：`ok`、`shareUri=null`、`containsSecret=false`、`terminalQr=false`、`configContainsSecret=true`、`qrPngContainsSecret`（仅请求时）、`started=false`、`serviceManaged=false`、`lookSiteChecked=false`、路径、`name`、`advertise`、`listen`、调优字段、`warning`、`nextSteps`。错误使用 `tsubasa-sharp.setup.server.error`、`v=1`。需要秘密的自动化必须用 `--uri-file`。只创建文件；不安装/启动服务、不改防火墙、不探测可达性。创建成功 0，操作失败 1，用法 2。

### serve

```text
serve --config PATH [--state-file PATH]
```

加载严格服务器配置 v1，以 Argon2id 派生 PSK，配置可选 OBFS，并运行 UDP relay 直到 Ctrl+C。不需要 GUI 或管理员。只支持 relay 基线 `fecGeneration=16`、`fecRepairs=0`、`harq=false`、`reorder=false`；其他调优以 `E_SERVE_PROFILE_UNSUPPORTED` 拒绝而非忽略。只有绑定后才写 running 状态，并每 5 秒刷新；包含 `pid`、`processStartTimeUtc`、`listen`、`health=unknown`。状态写入失败会停止 relay，绝不会继续报告 running。Ctrl+C 写 stopped。正常关闭 0，配置/监听/状态/运行时失败 1，用法 2。不安装/启动服务、不探测 look-site、不管理 TUN，也不记录密码/URI。默认状态路径随平台与 `status` 一致；打包单元中为 `/run/tsubasa-sharp/status.json`。

### share inspect / export

```text
share inspect (--uri TEXT | --file PATH) [--json]
share export  (--uri TEXT | --file PATH) [--json]   (same secret-free output)
```

校验一条分享 URI（内联文本或 UTF-8 文件）并打印无秘密描述。文本模式会隐去密码。`--json`：schema `tsubasa-sharp.share.export`、schemaVersion 1、`containsSecret=false`、`encrypted=false`、`warning`、`profile`、`integritySha256`。stdout 与 stderr 都不含密码/URI。校验失败退出 1：非 JSON 在 stderr 打印 `tsubasa-sharp: CODE: message`；`--json` 在 stdout 输出 schema `tsubasa-sharp.share.error`、`v=1`、`ok=false`、`code`、`importError`、`uriError`、`message`。错误码前缀 `E_SHARE_URI_` / `E_SHARE_IMPORT_`。用法错误退出 2。不生成 QR、不保存 profile、不改环境变量、不访问网络。

### share qr（显式秘密输出）

```text
share qr (--uri TEXT | --file PATH) [--png PATH] [--terminal] [--json] [--force]
```

校验相同输入并把**完整分享 URI** 渲染为 QR。文本模式默认警告并打印终端 QR；`--png PATH` 写仅所有者可读的原子 PNG，并**替代**终端输出；`--terminal` 则两者都输出。已有 PNG 除非 `--force` 否则拒绝；`--png` 必须与 `--file` 不同。`E_SHARE_QR_TOO_LARGE`（最大 2331 UTF-8 字节）、`E_SHARE_QR_PNG_EXISTS`、`E_SHARE_QR_PNG_WRITE_FAILED` 等错误不回显秘密。`--json` 从不打印终端 QR、URI、密码或 payload 字节，并且优先于 `--terminal`。成功 schema `tsubasa-sharp.share.qr`、`v=1`：`ok=true`、`containsSecret=true`（操作处理秘密）、`jsonContainsSecret=false`、`terminalQr=false`、`pngWritten`、`pngPath`、`pngContainsSecret`、`warning`。错误使用 `share.error`。这是有意的秘密输出：不要粘贴、记录日志或截图。

## 签名 rollout 命令

这些命令管理 **Linux 打包服务端 rollout 布局**或测试/注入的布局。它们不更新源码构建、任何桌面安装或任意 OS 服务。`upgrade`、`rollback` 与 `rollout` 接受以下部署选项；都支持 help 与 `--json`。

```text
upgrade --manifest PATH --artifact-dir DIR [--version SEMVER] [deployment options] [--json]
rollback [deployment options] [--json]
rollout recover [deployment options] [--json]
rollout bootstrap --version SEMVER --release-dir DIR [deployment options] [--json]
rollout status [--root DIR] [--json]
```

**部署选项：**

| 选项 | 含义 / Linux 打包默认值 |
|---|---|
| `--root DIR` | rollout ledger/版本根；Linux 安装包默认 `/var/lib/tsubasa-sharp/rollout` |
| `--public-key FILE` | 受信任 ECDSA P-256 发布公钥，SubjectPublicKeyInfo PEM；默认 `/etc/tsubasa-sharp/release-public.pem`。`rollout bootstrap` 与 `rollout status` 不需要 |
| `--key-id ID` | 必须匹配 manifest 签名的 key id；默认 `release` |
| `--runtime-id RID` | manifest 必须匹配的发布 RID；默认当前二进制 RID |
| `--unit NAME` | 要停止/启动/检查的 systemd 单元；默认 `tsubasa-sharp.service` |
| `--executable REL` | release 根下必需的 payload 文件相对路径；默认 `tsubasa-sharp` |
| `--systemctl PATH` | 要调用的 systemctl 可执行文件；默认 `systemctl` |
| `--current-link PATH` | 启动前重指到 active release 的稳定符号链接；Linux 包默认 `/usr/local/lib/tsubasa-sharp/current`；`none` 禁用切换（仅测试） |
| `--health-state-file PATH` | 必须显示新鲜 running 且 PID 匹配的状态文件；Linux 包为 `/run/tsubasa-sharp/status.json`；`none` 仅用 systemd is-active |
| `--health-timeout SECONDS` | 启动后等待状态文件健康的时间，1..120；默认 15 |

`upgrade` 在**解压前**验证 manifest 签名与 artifact 摘要。对 CLI `upgrade`，受信任公钥与签名 manifest 由运维作为本地文件提供，命令自身不下载 artifact。Release 工作流在 `ae7c4c0` 已成功运行并随 Actions 工件产出签名 manifest/update feed，但未把 feed 下载接入 `upgrade`；`TsubasaSharp.Update` 的签名校验/HTTPS 暂存同样未接入 CLI/UI/Android。签名升级前必须预置受信任公钥；`rollout bootstrap` 有意不需要公钥，因为管理员已放置本地 payload。`rollout status` 不加载公钥。默认值因平台而异；请运行 `upgrade --help` 查看当前主机，并以 `packaging/linux/INSTALL.txt` 为打包布局依据。

`upgrade` 接受更新的严格 SemVer 版本；相同版本与 artifact 摘要会报告已 active，非更新 manifest 被拒绝。它备份 active payload 与 ledger，写事务日志，停止单元，切换 ledger/current 链接，启动并检查健康；失败时尝试自动恢复。`--version SEMVER` 要求已验证 manifest 在变更前匹配预期版本。`rollback` 使用唯一保留的 previous release，仍加载受信任公钥，成功后消耗 previous 目标；刚 bootstrap 的安装没有 previous。`rollout recover` 从事务日志重试，可安全重复。`rollout bootstrap` 把已安装的本地 payload 复制进 rollout 根并写完整 ledger；若 ledger 已存在，它启动/验证已记录的 active release，而不是接纳新种子。它运行 systemctl start 与健康检查，但不 enable 单元。

**JSON 与错误：** `--json` 打印一个无秘密对象。结果 schema `tsubasa-sharp.rollout`、`v=1`，包含 `ok`、`exitCode`、`operation`、`status`、`failedStage`、`failureCode`、`manifestError`、`detail`、目标字段、`healthProbe`、`state`（active/previous ID、版本、SHA-256、pending transaction、generation、updatedAt）、`recovery` 与 `warnings`。状态 schema `tsubasa-sharp.rollout.status`、`v=1`，包含 root/initialized/state/exitCode。操作错误使用 `tsubasa-sharp.rollout.error`、`v=1`：`ok=false`、`code`、`message`、`exitCode=1`。用法错误退出 2。

稳定的 CLI 层错误码包括 `E_ROLLOUT_CANCELLED`、`E_ROLLOUT_STATE_CORRUPT`、`E_ROLLOUT_BOOTSTRAP_UNHEALTHY`、`E_ROLLOUT_BOOTSTRAP_CANCELLED`、`E_ROLLOUT_BOOTSTRAP_START_FAILED`、`E_ROLLOUT_OPTIONS_INVALID`、`E_ROLLOUT_KEY_UNREADABLE`、`E_ROLLOUT_KEY_INVALID`、`E_ROLLOUT_VERSION_INVALID`、`E_ROLLOUT_MANIFEST_UNREADABLE`、`E_ROLLOUT_MANIFEST_REJECTED`、`E_ROLLOUT_VERSION_MISMATCH`。退出 **1** 且 `status=rolledBack` 表示旧版本已恢复且健康；`rollbackFailed` 表示未确认恢复。检查 JSON 与 `rollout status`；不要手删 `state.json`、`transaction.json` 或备份。

`rollout bootstrap` 启动或健康检查失败退出 1，并让 release 仍记录为 active，以便运维修复服务后重跑 `rollout bootstrap`。`--json` 中启动/检查异常（除显式不健康外）结构化为 `E_ROLLOUT_BOOTSTRAP_START_FAILED`。**不要**为此建议 `rollout recover`：bootstrap 之后没有事务日志，recover 是 no-op。配置了健康状态文件时检查新鲜 running/PID；`none` 仅用 systemd is-active。本检出**未执行**真实 Linux/systemd 变更、实际升级/回滚与失败恢复；Release 工作流在 `ae7c4c0` 已成功产出 NativeAOT/桌面包和签名 feed 的 GitHub Actions 工件，但这不等于真实 systemd 验收。见[安装](installation.md)与[验证状态](verification.md)。

## 选项速览

| 选项 | 命令 | 说明 |
|---|---|---|
| `--listen HOST:PORT` | client/server/relay/socks5/doctor | 运行时监听；socks5 允许端口 0；`*` 表示 `0.0.0.0`；IPv6 写 `[::1]:port`；doctor 仅是绑定预检（1..65535） |
| `--server HOST:PORT` / `--upstream HOST:PORT` | client/socks5 / server | relay UDP 端点 / 单一 UDP 上游 |
| `--password PW` | client/server/relay/socks5/tun | 显式密码；否则环境变量或 profile 指定变量；优先环境变量 |
| `--profile PATH` | socks5/tun/doctor | socks5 与 tun 加载 v1 profile；doctor 只校验，不读密码环境变量 |
| `--control` | socks5 | stdout 输出 ready/stats/health/stopped NDJSON；日志在 stderr |
| `--json` | version/doctor/status/setup/share/upgrade/rollback/rollout | 一个 UTF-8 JSON 对象；setup/share 的 JSON 不含秘密；rollout JSON 无秘密 |
| `--check` / `--transport udp|tcp` | doctor | 只报告自动化 / 可选绑定传输 |
| `--state-file PATH` | status/serve | serve 写入并心跳；status 读取 |
| `--port PORT` / `--host HOST` / `--name NAME` | setup server | 监听端口、对外通告主机、配置名（`basic-v1`） |
| `--config PATH` | setup server/serve | setup 写出配置；serve 读取严格 v1 配置 |
| `--uri-file PATH` / `--qr-png PATH` / `--force` | setup server | 仅所有者可读的秘密 URI/PNG；`--force` 覆盖已有文件 |
| `--png PATH` / `--terminal` / `--force` | share qr | 仅所有者可读 PNG；同时打印终端 QR；覆盖 PNG |
| `--basic` | client/server | 禁用自适应丢包探测；固定 DATA/FRAG |
| `--fec[=N]` | client/server | 固定外层 FEC，N 为每代修复数，默认 1，范围 1..256 |
| `--fec-repairs N` / `--fec-gen N` | client/server | repairs 0..256（0 禁用 FEC/自适应）；sources 1..256 默认 16 |
| `--harq` | client/server | FEC 下的 NACK 修复；要求 repairs > 0 |
| `--reorder[=DEPTH|Nms]` / `--reorder-depth N` / `--reorder-hold MS` / `--reorder-late MS` | client/server | 接收端重排；默认值与范围如上 |
| `--obfs` / `--obfs-prefix STYLE` | 使用 UDP 线协议的命令 | PSK 外层混淆；前缀 `none`/`random` 默认或 `tls`；除非 profile 启用否则前缀需要 obfs |
| `-h`、`--help` | 全部与子命令 | 显示 help，退出 0 |

## Control 事件

`socks5 --control` 在绑定后通过 stdout 每行输出一个 JSON 对象（刷新）：

```json
{"v":1,"event":"ready","command":"socks5","listen":"127.0.0.1:1080","server":"198.51.100.20:8443"}
{"v":1,"event":"stats","timestampMs":1740000000000,"activeConnections":0,"totalConnections":0,"bytesUp":0,"bytesDown":0}
{"v":1,"event":"health","peerReachable":true}
{"v":1,"event":"stopped"}
```

- `ready`：实际绑定的 `listen`（端口 0 时重要）与解析后的 relay `server`；就绪日志也标记 `proxy=socks5+http`。
- `stats`：ready 后立即发一次，随后约每 500 ms 一次；`timestampMs` 为 Unix 毫秒。字段覆盖共享监听器上的全部客户端：仍打开的已接受本地连接数、累计接受连接数，以及共享字节总量（SOCKS5/HTTP CONNECT 为隧道帧 payload；纯 HTTP 为改写后的请求头加转发的客户端字节，对应写回的响应字节）。只有总量，没有逐连接细节。
- `health`：周期性 relay 存活证据。`peerReachable` 表示已认证 relay 是否响应一个保留探测流（拒绝也算响应）。客户端在报告时采用这份新鲜健康证据；本地 `stats` 持续输出不证明 relay 可达。没有 health 事件时，ready 之后的新鲜 stats 事件作为存活回退。
- `stopped`：最终 stats 后的尽力关闭信号，不保证成功。这些是全部事件；没有 `--control` 时 stdout 不使用。

## 示例（仅保留文档值）

本地 relay + 混合代理：两个终端均设置 `TSUBASA_PASSWORD=doc-test-password`，然后：

```bash
dotnet run --project src/TsubasaSharp.Cli -c Release -- relay --listen 127.0.0.1:8443
dotnet run --project src/TsubasaSharp.Cli -c Release -- socks5 --listen 127.0.0.1:1080 --server 127.0.0.1:8443 --control
```

把一个应用的 SOCKS5 或 HTTP 代理显式指向 `127.0.0.1:1080`；这是拓扑示例，不是端到端验收测试。只绑定回环地址；没有认证。setup/serve/share 示例见[快速开始](quick-start.md)与[配置](configuration.md)。

只读诊断：

```bash
dotnet run --project src/TsubasaSharp.Cli -c Release -- version --json
dotnet run --project src/TsubasaSharp.Cli -c Release -- doctor --profile ./profile.json --json
dotnet run --project src/TsubasaSharp.Cli -c Release -- status --state-file ./service-state.json --json
dotnet run --project src/TsubasaSharp.Cli -c Release -- rollout status --root ./rollout-demo --json
```

提权 TUN 与签名升级**不**包含在此快速示例中。请阅读上面详细段落、`--help` 与 [TUN 页面](tun-dns-rules.md)；只在授权且可丢弃、接口干净的主机上测试。这些文档不提供生产可用的 TUN 或签名 rollout 归档；Linux TUN 的一次隔离实跑证据见 [TUN 实跑证据](../dev/evidence/live-tun-relay-2026-12-25-zh.md)。

## 尚未提供或未验收

CLI 没有顶层安装器/setup 安装流程、`bench`、look-site 探测、自动防火墙修改、自动更新或 feed 下载入口。`doctor` 是离线预检；`status` 只读一个文件；`version` 不检查更新。没有 CLI 密钥生成/轮换/吊销器；`upgrade`/`rollback` 只读本地文件。Release 工作流定义签名 manifest/update feed，`TsubasaSharp.Update` 可校验签名 feed 并 HTTPS 下载到暂存区，但均未接上述 CLI 流程；Release 工作流已在 `ae7c4c0` 成功产出 GitHub Actions 工件，但没有 GitHub Release 或公开下载。Linux 安装器/systemd/rollout 脚本只有静态、辅助函数或注入测试，没有真实 Linux/systemd 验收；提权 `tun` 在隔离 Linux netns 有一次正常生命周期实跑证据，其他平台和完整 G12/G13 未验收。Android 没有生产引擎工厂；桌面 UI 没有 TUN 捕获。Share/QR 没有加密、扫码或云同步。见[已知限制](limitations-roadmap.md)。

---

[简体中文](cli.md) · [English](../en/cli.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [2026-12-25 进度证据](../dev/evidence/plan-progress-2026-12-25-zh.md)
