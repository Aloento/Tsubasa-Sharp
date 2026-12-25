# 配置

**简体中文** | [English](../en/configuration.md) · [项目 README](../../README.zh-CN.md)

Tsubasa-Sharp 将服务端配置、客户端配置档案与分享材料保存在彼此独立、严格校验的格式中。本页列出它们的字段与规则。密码、分享 URI、二维码图片以及服务端配置文件都是凭据。

## 配置格式

| 格式 | 使用者 | 是否包含机密？ |
| --- | --- | --- |
| 服务端配置，架构 `tsubasa-sharp.server.config` v1 | `serve`、服务端设置与 rollout | **是**，共享密码 |
| 客户端配置档案，架构 `tsubasa-sharp.client-profile` v1 | 桌面、Android、CLI `socks5`/`tun` | 否，仅保存密码环境变量的名称 |
| 分享 URI，`tsubasa-sharp://v1/share?...` | 设备间导入/导出 | **是**，明文密码 |
| 更新源，架构 `tsubasa.update-feed` v1 | `update check` / `update download` | 否；已签名的元数据 |
| 发布清单，`tsubasa.release-manifest` v1 | `upgrade` | 否；已签名的发布元数据 |

JSON 格式会拒绝未知、重复或缺失的字段。校验是严格的，而非尽力而为。

## 服务端配置

`setup server` 会生成带随机密码的配置。一个最小有效文件类似下面这样。`password` 的值只是占位符；切勿分享真实值。

```json
{
  "schema": "tsubasa-sharp.server.config",
  "version": 1,
  "mode": "relay",
  "listen": { "host": "0.0.0.0", "port": 443 },
  "advertise": { "host": "vpn.example.com", "port": 443 },
  "name": "basic-v1",
  "password": "<generated-password>",
  "fecGeneration": 16,
  "fecRepairs": 0,
  "harq": false,
  "reorder": false,
  "obfsPrefix": "off"
}
```

| 字段 | 含义与约束 |
| --- | --- |
| `schema`, `version`, `mode` | 固定的架构标识符、版本 `1` 与模式 `relay` |
| `listen.host`, `listen.port` | 服务端绑定的 UDP 地址。CLI 默认 `0.0.0.0:PORT` |
| `advertise.host`, `advertise.port` | 客户端应访问的地址；会写入分享 URI。请使用可达的主机名或公网 IPv4 地址 |
| `name` | 配置档案显示名称，默认 `basic-v1` |
| `password` | 共享密码。`setup server` 生成 32 个随机字节（43 个 base64url 字符）。客户端使用相同的值 |
| `fecGeneration`, `fecRepairs`, `harq`, `reorder` | 隧道调优。`serve` 只接受 `16`、`0`、`false`、`false`，其他值以 `E_SERVE_PROFILE_UNSUPPORTED` 拒绝 |
| `obfsPrefix` | `off`、`random` 或 `tls`。混淆会话时客户端必须与之匹配 |

在平台支持的情况下，`setup server` 以仅所有者可读的权限写入文件。请把整个文件当作机密。`serve` 在启动时从密码派生加密密钥；它从不把密码写入日志。`setup server` 与安装脚本不会探测对外公布的地址或开放防火墙端口。有关路径、服务运维与升级，请参见[服务端](server.md)。

## 客户端配置档案

配置档案是 JSON 文件，不包含密码。桌面与 Android 应用把它们保存在平台本地应用数据目录下的 `TsubasaSharp/profiles` 中，例如 Windows 上的 `%LOCALAPPDATA%\TsubasaSharp\profiles` 或 Linux 上的 `~/.local/share/TsubasaSharp/profiles`。相邻的 `profiles/active-profile` 文件记录当前选中的配置档案。`shell-theme.txt`（Light、Dark 或 System）、`shell-language.txt`（`zh-Hans` 或 `en-US`）与 `system-proxy-ledger.json` 也位于该根目录中。

```json
{
  "schema": "tsubasa-sharp.client-profile",
  "version": 1,
  "profile": {
    "name": "Home server",
    "serverHost": "vpn.example.com",
    "serverPort": 443,
    "passwordEnvironmentVariable": "TSUBASA_PASSWORD",
    "fecGeneration": 16,
    "fecRepairs": 8,
    "harq": false,
    "reorder": false,
    "obfsPrefix": "off"
  }
}
```

| 字段 | 含义与约束 |
| --- | --- |
| `name` | 显示名称，非空、去除首尾空白、最多 64 个字符、不含控制字符 |
| `serverHost` | 服务器主机名或 IP 地址；不含空白或控制字符 |
| `serverPort` | 服务器端点的 TCP/UDP 端口，1–65535（隧道本身使用服务端的 UDP 端口） |
| `passwordEnvironmentVariable` | 提供密码的环境变量，需匹配 `[A-Z][A-Z0-9_]{0,127}`；默认 `TSUBASA_PASSWORD` |
| `fecGeneration` | 每代 FEC 的源块数，1–256 |
| `fecRepairs` | 每代修复块数，0–256；当 `harq` 为 true 时必须大于 0 |
| `harq`, `reorder` | 在直接的 UDP 客户端命令上启用 NACK 驱动的修复与接收端重排 |
| `obfsPrefix` | `off`、`random` 或 `tls`；必须与服务端匹配 |

限制：配置档案文件最多 16 KiB，配置档案 ID 需匹配 `[a-z0-9][a-z0-9-]{0,39}`，每个存储最多保存 64 个配置档案。写入是原子的。没有跨进程锁，因此请避免同时从两个实例编辑同一个配置档案。带 `--profile` 的 `socks5` 与 `tun` 会加载配置档案，但不会把其中的 FEC、HARQ 或重排值应用到流模式流量；它们会打印警告。GUI 的入门丢包预设使用 generation 16 与 repairs 8；这只是起点，并非最优或自动选择。这些字段都不是机密，但它们引用的环境变量是。

## 分享 URI

分享 URI 是客户端配置档案加密码的可复制描述。其基本形式为：

```text
tsubasa-sharp://v1/share?host=...&port=...&name=...&fecGeneration=...&fecRepairs=...&harq=...&reorder=...&obfsPrefix=...&env=...&secret=...
```

| 参数 | 含义 |
| --- | --- |
| `host`, `port` | 服务器主机与端口 |
| `name` | 配置档案显示名称 |
| `fecGeneration`, `fecRepairs`, `harq`, `reorder`, `obfsPrefix` | 与配置档案相同的调优字段 |
| `env` | 可选的密码环境变量名称；默认为 `TSUBASA_PASSWORD` |
| `secret` | 必需的明文密码，经过 URL 编码；32–1024 个 UTF-8 字节 |

完整 URI 限制为 8192 个 UTF-16 代码单元。未知、重复、越界或缺失的字段会被拒绝。`share inspect` 与 `share export` 校验 URI 或文件，并打印不含机密的描述（`containsSecret:false`、`encrypted:false`，以及一个无密钥的 `integritySha256` 校验和）。`share export` 不是加密备份。`share qr` 会把完整 URI 渲染为终端文本或 PNG，上限为 2331 个 UTF-8 字节；其中包含机密。GUI 可以导入粘贴或保存的 URI，并且只在密码位于内存中时导出 URI。它不能扫描或保存二维码。没有订阅格式、云同步或加密分享。轮换密码意味着重新生成服务端机密并更新客户端；旧的 URI 会停止工作。

## TUN 规则与 DNS 设置

`tun --rules PATH` 接受一种刻意保持精简的规则语法。支持的元素包括：

- 带 `manual` 模式的 `GROUP`、中继节点，以及选中的中继；
- `DOMAIN`、`DOMAIN-SUFFIX` 与 `DOMAIN-KEYWORD` 规则，动作为 `PROXY` 或 `REJECT`；
- 限定为上述域名种类的 `GEOSITE` 数据集，以及仅域名的 `RULE-SET` 数据集；
- 末尾的 `MATCH`，可指向 `PROXY`、`REJECT` 或 `DIRECT`。只有当平台套接字保护器可用时，`MATCH,DIRECT` 才会运行；带有其他规则时，DIRECT 会被拒绝。

IP、端口、进程、协议与 IPv6 条件会被拒绝，而不是被静默忽略。规则文件上限为 1 MiB。`--rule-manifest PATH` 通过 `RuleDataLoader.LoadBundle` 加载仓库的本地规则数据包，并校验其清单哈希；它从不下载数据。该数据包包含 GeoSite、GeoIP-lite 以及域名/IP 规则集文件，许可与来源说明见 [data/rule-data/README.md](../../data/rule-data/README.md)。CLI TUN 使用其中的域名数据；完整的 Rules/DNS 库比随附的 TUN 命令具有更宽的模型。

DNS 选项见 [CLI 参考](cli.md)，用于选择明文 UDP 或 TCP 解析器，或加密的 DoH/DoT。`--dns` 不能与 DoH/DoT 同时使用；请用 `--dns-bootstrap` 固定解析器的 IPv4 地址。`--doh-url`、`--dot-host`、`--dot-port`、`--dns-server-name`、`--system-dns`、`--linux-dns-backend`、`--journal`、`--mtu`、`--interface` 与 `--relay-ip` 用于调整会话。权威选项列表请参见 CLI 页面。

## 环境变量

| 变量 | 使用者 | 用途 |
| --- | --- | --- |
| `TSUBASA_PASSWORD` | 客户端命令、默认配置档案变量 | 当省略 `--password` 时提供隧道密码 |
| `TSUBASA_UPDATE_FEED` | `update` | 已签名更新源的 URL；等同于 `--feed`。没有默认值 |
| `TSUBASA_UPDATE_CHANNEL` | `update` | 省略 `--channel` 时的默认通道（`stable`） |
| `TSUBASA_UPDATE_PUBLIC_KEY` | `update` | 与 `TSUBASA_UPDATE_KEY_ID` 配对使用的有界 PEM 公钥路径；等同于 `--public-key`。两项必须同时提供；只有两者都未提供时才使用演示密钥 |
| `TSUBASA_UPDATE_KEY_ID` | `update` | 与 `TSUBASA_UPDATE_PUBLIC_KEY` 配对的本地密钥 ID；等同于 `--key-id`。绝不从更新源读取 |
| `TSUBASA_CLI_PATH` | 桌面/Android GUI | 当应用找不到 CLI 时，显式指定 CLI 可执行文件或 DLL 路径 |
| `TSUBASA_AEAD_BACKEND` | 加密 | 设为 `bcl` 或 `builtin`，强制使用托管 AES-GCM 后端而非原生库 |
| `DOTNET_ROOT`, `DOTNET_HOST_PATH` | GUI 的 CLI 发现 | 当以 DLL 方式运行 CLI 时定位 .NET 宿主 |

密码变量在连接时读取，不会被复制到配置档案文件、日志或生成的报告 JSON 中。同一用户运行的其他进程仍可能看到环境变量；请保护好账户与终端。

## 更新源与发布清单

更新源是对规范化 JSON 文档的 ECDSA P-256 签名。客户端在信任版本、通道或资源字段之前先校验签名，要求 HTTPS，只遵循按策略检查的重定向（HTTPS 响应可以跨源跳转；降级到 HTTP 会被拒绝），并检查下载文件的大小与 SHA-256。没有内置的更新源 URL，也没有安装步骤；`update` 只暂存已校验的文件并记录其状态。未提供信任选项时，CLI 使用仓库内置的演示信任锚（`UpdateTrustStore.Default`）；这不是生产信任策略。对于由其他密钥签名的更新源，请使用通过独立可信渠道获得的公钥，同时传入 `--public-key FILE` 与 `--key-id ID`，或同时设置 `TSUBASA_UPDATE_PUBLIC_KEY` 与 `TSUBASA_UPDATE_KEY_ID`。文件上限为 16 KiB，必须包含一个 ECDSA P-256 SubjectPublicKeyInfo 公钥 PEM；密钥 ID 只来自本地配置。选项优先于环境变量；只提供其中一项是用法错误；密钥材料或文件内容不会被打印。已暂存的资源仍需要单独明确地安装。参见 [CLI 参考](cli.md)。

Linux rollout 清单使用 `tsubasa.release-manifest` v1 架构：`version`、`runtimeIdentifier`、制品名称与 SHA-256、`publishedAt`、`signature`，以及可选的 `minVersion` 与 `releaseNotes`。`upgrade` 会用你放在 `/etc/tsubasa-sharp/release-public.pem` 或通过 `--public-key` 传入的公钥校验它。清单不会被自动获取，CLI 也不携带发布签名密钥。生成与轮换签名密钥由运维人员负责。

## 最小手动配置档案示例

把上面的配置档案保存为 `home.profile.json`，然后只在运行时提供密码：

```sh
export TSUBASA_PASSWORD='...'
tsubasa-sharp socks5 --profile home.profile.json --listen 127.0.0.1:1080
```

出错时，请修正报告的字段，并用 `tsubasa-sharp doctor --profile home.profile.json` 重新检查。未知字段是错误，而不是被忽略的扩展。
