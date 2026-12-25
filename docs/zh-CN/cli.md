# CLI 参考

**简体中文** | [English](../en/cli.md) · [项目 README](../../README.zh-CN.md)

CLI 以名为 `tsubasa-sharp`（Windows 上为 `tsubasa-sharp.exe`）的 NativeAOT 可执行文件发布。在源码检出目录中，可使用 `dotnet run --project src/TsubasaSharp.Cli -c Release -- <arguments>`。运行 `tsubasa-sharp <command> --help` 查看该命令的完整选项说明。

## 约定

- 选项接受 `--name value`；协商类选项（如 `--fec`、`--reorder` 与 `--obfs`）可以不带参数使用。
- `--password` 回退到 `TSUBASA_PASSWORD`。请避免把密码留在 Shell 历史或进程列表中；自动化场景请使用环境变量。
- 就绪/状态/错误日志写入标准错误。机器可读的 JSON 写入标准输出。`socks5 --control` 在标准输出上发出按换行分隔的 JSON 事件。
- 用法错误退出码为 **2**；运行时或校验失败退出码为 **1**；成功为 **0**，除非某命令定义了报告式成功。
- 切勿把分享 URI、二维码输出、服务端配置或密码粘贴到公开 issue 中。参见[安全与隐私](security.md)。

## 命令分组

| 分组 | 命令 |
| --- | --- |
| 检查 | `version`, `doctor`, `status` |
| 隧道 | `client`, `server`, `relay`, `socks5`, `tun` |
| 服务端设置 | `setup server`, `serve` |
| 分享材料 | `share inspect`, `share export`, `share qr` |
| 发布 | `upgrade`, `rollback`, `rollout status`, `rollout recover`, `rollout bootstrap` |
| 更新暂存 | `update check`, `update download` |

## 检查

### `version`

`tsubasa-sharp version` 打印产品与运行时元数据；`version --json` 是机器可读形式，`--version` 是 JSON 形式的别名。它不读取配置档案，也不连接服务器。

### `doctor`

`tsubasa-sharp doctor [--json] [--check] [--profile PATH] [--listen HOST:PORT] [--transport udp|tcp]` 执行离线预检：运行时与平台、可执行文件占用空间，以及密码学自检。它从不提示、建立网络连接、安装服务或修复配置。输出包含它无法离线执行的检查的 `notRun` 条目，包括服务状态、时钟偏差、look-site 可达性、实时握手、监听器健康、TUN、路由/DNS/代理残留以及安装器权限。只有所有已执行检查都通过时才退出 0；有一项失败则为 1；用法错误为 2。

### `status`

`tsubasa-sharp status [--json] [--state-file PATH]` 读取 `serve` 维护的服务状态文件（架构 `tsubasa-sharp.service-state`，版本 1），并打印包含证据来源的报告。只有心跳新鲜时状态才是 `running`，干净停止后为 `stopped`，文件缺失、过期或无效时为 `unknown`。只要生成了报告，它总是退出 0，包括 `unknown`；请使用 `systemctl` 验证实际服务。退出 2 是用法错误。

## 隧道命令

### `client` 与 `server`：直连单一上游 UDP

```text
tsubasa-sharp client --listen HOST:PORT --server HOST:PORT [--password PW] [tuning options]
tsubasa-sharp server --listen HOST:PORT --upstream HOST:PORT [--password PW] [tuning options]
```

`client` 绑定一个本地 UDP 套接字，并通过 v2 UDP 会话把每个本地对端的数据报转发给服务器。`server` 把解密后的数据报转发到一个固定的 `--upstream HOST:PORT` UDP 目标并返回应答。它们是小型数据通路工具，不是本地代理，也不是完整的中继。

调优选项：

- `--basic` 关闭自适应丢包探测，发送普通 DATA/FRAG 帧。
- 默认情况下，小型加密探测会检测丢包；当回复不足 80% 时，发送方启用外层 FEC（generation 16、repairs 8）及 HARQ。这只是本地启发式规则，并不保证性能。
- `--fec` 或 `--fec-repairs N` 启用固定的外层 FEC；`--fec-gen N` 设置每代的源符号数（1–256，默认 16）。
- `--harq` 需要 FEC，并加入 NACK 驱动的新鲜修复符号。
- `--reorder` 需显式开启；`--reorder-depth`、`--reorder-hold` 与 `--reorder-late` 用于调整 FEC 恢复之后的接收端重排。
- `--obfs` 用 PSK 认证的 AES-256-CTR 包装线协议数据报；`--obfs-prefix none|random|tls` 选择前缀样式（默认 random）。
- 这些命令公布能力 `0`。它们不协商后量子密钥交换、流或额外的载体。

### `relay` 与 `socks5`：本地混合代理

```text
tsubasa-sharp relay --listen HOST:PORT --password PW [--obfs ...]
tsubasa-sharp socks5 --listen HOST:PORT --server HOST:PORT --password PW [--profile PATH] [--control]
```

`relay` 是服务端端点：它终止经认证的 v2 UDP 会话，并向请求的目的地打开 TCP 连接。它协商流能力 `0x8`（内部 TSMS/1 复用器）与经认证的 UDP 数据报扩展 `0x100`。目标主机名在中继上解析，优先 IPv4，并以 250 ms 的间隔启动 IPv6 尝试。`relay` 不应用外层 FEC、HARQ 或重排，也不与上游 streams 线协议兼容。

`socks5` 是面向客户端的本地混合监听器。一个 TCP 端口同时提供 RFC 1928 SOCKS5 无认证 CONNECT 与有限的 HTTP 代理：CONNECT，以及单次 absolute-form 明文 HTTP/1.x 请求。没有监听器身份验证、HTTP keep-alive、WebSocket 升级支持、SOCKS5 BIND 或本地 SOCKS5 UDP ASSOCIATE。请把它绑定到回环。代理 UDP 仅通过经认证的扩展在 TUN 数据面与中继之间承载，不经过本地 SOCKS5。`--profile` 加载 v1 客户端配置档案，并隐含服务器、混淆与密码变量设置；在此流路径上，FEC/HARQ/重排字段会被有意忽略并给出警告。目标由中继解析，而不是本地客户端。保留的探测流检查中继存活状态。`--control` 在标准输出上发出 NDJSON 的 ready、stats、health 与 stopped 事件。

### `tun`：IPv4 TUN 数据通路

```text
tsubasa-sharp tun --profile PATH [--password PW] [--rules PATH] [--rule-manifest PATH] [--dns IP[,IP]]
  [--relay-ip IP] [--interface NAME] [--mtu N] [--journal PATH] [--run-seconds N] [--system-dns]
  [--linux-dns-backend resolvectl|resolvconf] [--wintun-dll PATH] [--create-adapter]
  [--dns-protocol udp|tcp|doh|dot] [--doh-url URL] [--dot-host HOST] [--dot-port PORT]
  [--dns-bootstrap IP[,IP]] [--dns-server-name HOST]
```

`tun` 是前台运行、需要特权的客户端。它创建 IPv4 接口（默认 `tsubasa0`，MTU 1400），安装覆盖 `0.0.0.0/1` 与 `128.0.0.0/1` 以及隧道子网的路由，重定向 DNS，并通过中继转发 TCP 与 UDP。它使用 fake-IP DNS、策略路由、提供 `--rule-manifest` 时的可信本地规则数据包，以及恢复日志。它在干净退出时恢复路由与 DNS。Linux 上需要 root/CAP_NET_ADMIN；Windows 上需要 Wintun 及其驱动（`wintun.dll`）与一个现有适配器，除非提供了 `--create-adapter`。Linux 的直连套接字需要 CAP_NET_RAW 才能绑定到物理接口。macOS TUN 未实现。

- **规则：** `--rules` 接受一个受限子集：中继已选中的手工 `GROUP`，路由到 `PROXY` 或 `REJECT` 的 `DOMAIN`/`DOMAIN-SUFFIX`/`DOMAIN-KEYWORD` 条目，仅限这三种域名类型的 `GEOSITE` 站点，仅域名的 `RULE-SET` 数据，以及末尾指向 `PROXY`、`REJECT` 或 `DIRECT` 的 `MATCH`。`--rule-manifest` 校验本地基于哈希的清单包并加入其数据集；不下载任何数据。IP、端口、进程、协议与 IPv6 条件会被拒绝，而不是被忽略。只有当平台套接字保护器可用时才接受 `MATCH,DIRECT`；其他 DIRECT 条目会被拒绝。
- **DNS：** `--dns` 提供明文 UDP/TCP 解析器。`--dns-protocol doh` 需要 HTTPS 的 `--doh-url`；`--dns-protocol dot` 需要 `--dot-host`（默认端口 853）。证书与主机名会被校验，不允许明文回退；`--dns-bootstrap` 固定 IPv4 解析器地址。`--dns` 不能与 DoH/DoT 同时使用。DNS 服务器主机名必须在路由更改前解析为 IPv4；固定地址以避免引导循环。
- **传输：** TCP 流与代理 UDP 使用中继会话。中继 UDP 是尽力而为的：没有重传或顺序保证，队列有界并统计丢弃，且不会自动重连中继。仅当存在平台保护器且为 `MATCH,DIRECT` 时才允许直连套接字。不支持 IPv6、ICMP、按进程路由与非域名规则。
- **限制：** 桌面 GUI 不调用 `tun`。完整的抓包泄漏测试、崩溃恢复浸泡、macOS/Android TUN 验证与性能验证尚未完成。请只在受控环境中运行 `tun`，并保留带外的网络恢复方式。

错误包括 `E_TUN_RULES_UNREADABLE`、`E_TUN_RULE_DATA_INVALID`、`E_TUN_RULES_INVALID`、`E_TUN_RULES_UNSUPPORTED`、`E_TUN_RELAY_ADDRESS`、`E_TUN_OPTIONS_INVALID`、`E_TUN_RUN_FAILED`、`E_TUN_STOP_FAILED` 与 `E_TUN_RESTORE_PENDING`。退出 0 表示干净停止，1 失败，2 用法错误。

## 服务端设置与分享工具

### `setup server`

`setup server --port PORT [--host HOST] [--listen HOST:PORT] [--name NAME] [--config PATH] [--uri-file PATH] [--qr-png PATH] [--force] [--json]` 写入严格的服务端配置，并打印客户端分享 URI 与终端二维码。它生成 32 字节随机密码（43 个字符的 base64url）。默认值：监听 `0.0.0.0:PORT`，对外地址为第一个可用的非回环 IPv4（找不到则回退到 `127.0.0.1`），配置模式 `relay`，`fecGeneration 16`、`fecRepairs 0`、`harq false`、`reorder false`、`obfsPrefix off`。Linux 配置默认位于 `/etc/tsubasa-sharp/server.json`；Windows 与 macOS 使用按用户的位置。`--force` 覆盖现有配置。JSON 输出不含机密。它不安装或启动服务，也不探测地址或编辑防火墙规则。

### `serve`

`serve --config PATH [--state-file PATH]` 运行完整的中继 UDP 服务。它会拒绝超出 `fecGeneration 16`/`fecRepairs 0`/`harq false`/`reorder false` 调优的配置（`E_SERVE_PROFILE_UNSUPPORTED`），写入心跳状态文件，并在 Ctrl+C 时干净停止。它从不记录密码。安装、bootstrap 与服务细节见[服务端](server.md)。

### `share inspect|export|qr`

`share inspect (--uri TEXT | --file PATH)` 校验分享 URI，并在不显示密码的情况下报告其字段。`share export` 生成同样的无机密描述，附带无密钥完整性校验和。两者都设置 `containsSecret:false`，并且从不加密任何内容。`share qr (--uri TEXT | --file PATH) [--png PATH] [--terminal] [--json] [--force]` 把包含明文密码的完整 URI 渲染为终端文本或 PNG。二维码负载限制为 2331 字节；`--json` 从不包含机密。请把任何二维码图片或终端输出都当作凭据。URI 上限为 8192 个 UTF-16 代码单元；密码为 32–1024 个 UTF-8 字节。产品中没有二维码扫描功能。

## 发布与更新命令

### `upgrade`、`rollback` 与 `rollout`

这些命令面向 Linux 打包服务布局。`upgrade --manifest PATH --artifact-dir DIR` 校验 ECDSA P-256 的 `tsubasa.release-manifest` v1 与归档哈希，要求语义版本更新，记录操作日志，切换活动发布，重启单元并做健康检查。`rollback` 激活保留的上一发布。`rollout bootstrap --version SEMVER --release-dir DIR` 从已安装的负载初始化 rollout 存储，启动单元并做健康检查。`rollout status` 读取账本；`rollout recover` 重试日志。常用部署选项可覆盖根目录、单元、current 链接、健康文件/超时、可执行文件、运行时 ID、systemctl、公钥文件与密钥 ID。退出码：0 表示成功或已处于活动状态；1 表示失败、已回滚、回滚失败或不健康；2 表示用法错误。路径与信任锚见[服务端](server.md#升级与回滚linux-服务布局)。

### `update check|download`

`update check [--feed URL] [--channel NAME] [--asset-kind cli|desktop|installer|apk] [--public-key FILE --key-id ID] [--json]` 与 `update download` 在信任任何版本或资源字段之前校验 ECDSA P-256 签名的 `tsubasa.update-feed` v1 文档。更新源 URL 来自 `--feed` 或 `TSUBASA_UPDATE_FEED`；没有内置 URL，启动时也不会联系任何地址。`--channel` 回退到 `TSUBASA_UPDATE_CHANNEL`（默认 `stable`）。默认情况下只用内置演示密钥（`tsubasa-demo-2026`）校验，不会自动信任任何生产密钥。要校验通过带外渠道获得的发布版本，请传入 `--public-key FILE --key-id ID`，或同时设置 `TSUBASA_UPDATE_PUBLIC_KEY`（文件路径）与 `TSUBASA_UPDATE_KEY_ID`。`FILE` 上限为 16 KiB，必须恰好包含一个 ECDSA P-256 SubjectPublicKeyInfo 公钥 PEM；私钥、格式错误或过大的文件会被拒绝，且不会打印文件内容。选项优先于环境变量；只提供其中一项是用法错误（退出 2）。下载要求 HTTPS，遵循按策略检查的重定向（HTTPS 响应可以跨源跳转；降级到 HTTP 会被拒绝），在流式写入时检查大小与 SHA-256，并且只写入私有暂存目录（默认在本地应用数据下的 `TsubasaSharp/updates`；可用 `--updates-dir` 覆盖）。它们从不执行或安装资源。退出 0 表示已是最新、有可用更新、该平台无发布或已暂存；1 表示错误或取消；2 表示用法错误。没有自动的安装程序衔接，也没有更新界面。要安装，请使用 GitHub Releases 中的新发布版本。

## 示例

```sh
# Inspect local runtime and state
tsubasa-sharp version --json
tsubasa-sharp doctor --json

# Foreground relay server from an existing config
tsubasa-sharp serve --config /etc/tsubasa-sharp/server.json

# Local mixed proxy with a profile and control events
TSUBASA_PASSWORD='...' tsubasa-sharp socks5 --profile my.profile.json --listen 127.0.0.1:1080 --control

# View share fields without printing the secret
tsubasa-sharp share inspect --uri 'tsubasa-sharp://v1/share?...' --json

# Verify a feed and stage a client build (never installs)
tsubasa-sharp update download --feed https://example.invalid/update-feed.json --asset-kind cli --json
# Verify with a public key you obtained out of band (no default feed URL)
tsubasa-sharp update check --feed https://example.invalid/update-feed.json \
  --public-key release-signing-public.pem --key-id stable-2026 --json
```
