# 配置

**简体中文** | [English](../en/configuration.md) · [项目 README](../../README.zh-CN.md)

Tsubasa-Sharp 把服务端配置、客户端配置档案、分享材料和桌面捕获偏好保存在彼此独立、严格校验的格式中。本页列出字段、位置与规则。服务端配置、分享 URI、二维码与密码都是凭据。

## 文件位置

| 用途 | 位置 |
| --- | --- |
| 服务端配置 | Linux `/etc/tsubasa-sharp/server.json`；Windows `%LOCALAPPDATA%\TsubasaSharp\server.json`；macOS `~/Library/Application Support/TsubasaSharp/server.json` |
| 服务状态文件 | Linux `/run/tsubasa-sharp/status.json`；Windows `%ProgramData%\TsubasaSharp\status.json`；macOS `/Library/Application Support/TsubasaSharp/status.json` |
| 客户端配置档案目录（GUI 与 `profile` 命令共用） | 当前用户本地应用数据 `TsubasaSharp/profiles`；`--dir` 可另选目录 |
| 桌面捕获偏好 | 当前用户本地应用数据 `TsubasaSharp/capture.json` |
| TUN 恢复日志 | 当前用户本地应用数据 `TsubasaSharp/tunnel-host.journal.json`（`tun --journal` 可覆盖） |
| 更新暂存区 | 当前用户本地应用数据 `TsubasaSharp/updates`（`update download --updates-dir` 可覆盖） |
| gVisor 辅助程序 | 应用或 CLI 旁的 `native/<rid>/gvisor-helper[.exe]`；`--gvisor-helper` 或 `TSUBASA_GVISOR_HELPER` 可覆盖 |
| Linux 服务与 rollout | 当前版本链接 `/usr/local/lib/tsubasa-sharp/current`；rollout 根 `/var/lib/tsubasa-sharp/rollout`；发布公钥 `/etc/tsubasa-sharp/release-public.pem` |

Linux 服务由 `tsubasa-sharp.service` 启动，`ExecStart` 指向稳定链接下的 `serve --config /etc/tsubasa-sharp/server.json --state-file /run/tsubasa-sharp/status.json`。设置 `--dir` 后，`profile` 命令读写指定目录而不是默认目录。

## 服务端配置

`setup server` 生成带随机密码的 `server.json`。最小有效文件如下（省略了 `password` 字段，实际文件必须包含它）：

```json
{
  "schema": "tsubasa-sharp.server.config",
  "version": 1,
  "mode": "relay",
  "transport": "auto",
  "listen": { "host": "*", "port": 443 },
  "advertise": { "host": "vpn.example.com", "port": 443 },
  "name": "basic-v1",
  "fecGeneration": 16,
  "fecRepairs": 0,
  "harq": false,
  "reorder": false,
  "obfsPrefix": "off"
}
```

| 字段 | 含义与约束 |
| --- | --- |
| `schema`, `version`, `mode` | 固定架构标识 `tsubasa-sharp.server.config`、版本 `1` 与模式 `relay` |
| `transport` | 可选，缺省或 `auto`：运行时探测成功时在同一端口同时监听 UDP 与 fake-TCP，否则只保留 UDP 并说明原因；`udp`：只监听 UDP；`fake-tcp`：只监听 fake-TCP（仅 Linux x64/arm64，需要 raw socket 与 RST 抑制权限） |
| `listen.host`, `listen.port` | 服务端绑定地址；接受 IP 字面量、`*`（所有 IPv4 与 IPv6 接口）与 `localhost`，不支持任意主机名。`setup server` 默认 `*:443` |
| `advertise.host`, `advertise.port` | 客户端应访问的地址与端口，会写入分享 URI；必须是可达的主机名或 IP 地址 |
| `name` | 配置档案显示名称，默认 `basic-v1` |
| `password` | 共享密码。`setup server` 生成随机密码；客户端使用相同的值。文件是机密 |
| `fecGeneration`, `fecRepairs`, `harq`, `reorder` | 外层调优。`serve` 只接受基线 `16`、`0`、`false`、`false`，其他值以 `E_SERVE_PROFILE_UNSUPPORTED` 拒绝 |
| `obfsPrefix` | `off`、`random` 或 `tls`；启用混淆的会话必须匹配 |

`serve` 以严格模式解析：未知、重复、缺失或越界的字段都会被拒绝，且不会回显配置内容。文件上限 64 KiB。`setup server` 以原子且仅所有者可读的权限写入 Unix 文件；`serve` 从密码派生密钥，从不把密码写入日志。`setup server` 不探测 `advertise` 地址，也不开放防火墙端口。路径与运维见[服务端](server.md)。

## 分享 URI 与格式版本

分享 URI 是客户端配置档案加明文密码的可复制描述：

```text
tsubasa-sharp://v1/share?host=...&port=...&name=...&fecGeneration=...&fecRepairs=...&harq=...&reorder=...&obfsPrefix=...&carrier=...&env=...&secret=...
```

| 参数 | 含义 |
| --- | --- |
| `host`, `port` | 服务器主机（主机名、IPv4 或 IPv6 字面量）与端口；IPv6 字面量使用方括号 |
| `name` | 配置档案显示名称 |
| `fecGeneration`, `fecRepairs`, `harq`, `reorder`, `obfsPrefix` | 与客户端配置档案相同的调优与混淆字段 |
| `carrier` | 可选，`auto`、`udp` 或 `fake-tcp`；为 `auto` 时在 URI 中省略，缺省即 `auto` |
| `env` | 可选的密码环境变量名；默认为 `TSUBASA_PASSWORD` |
| `secret` | 必需的明文密码，经 URL 编码；32–1024 个 UTF-8 字节 |

完整 URI 上限 8192 个 UTF-16 代码单元。未知、重复、缺失、越界或含控制字符的字段、其它版本号与带 fragment 的 URI 都会被拒绝。`share inspect` 与 `share export` 输出不含机密的描述（`containsSecret:false`、`encrypted:false` 与不带密钥的 `integritySha256`）；`share export` 不是加密备份。`share qr` 把完整 URI 渲染为终端二维码或 PNG（上限 2331 个 UTF-8 字节，含机密）。`profile export ID --share-uri` 同样输出机密。

当前分享与导出格式 `schemaVersion` 为 **2**，比旧版增加 `carrier` 字段；旧版 `schemaVersion` 1 仍可校验和读取，缺少 `carrier` 时按 `auto` 处理（旧哈希不覆盖该字段）。没有订阅格式、云同步或加密分享。轮换密码需要重新生成服务端机密并更新客户端；旧 URI 随即失效。

## 客户端配置档案

配置档案是 JSON 文件，不保存密码，只保存提供密码的环境变量名。桌面 GUI 与 `profile` 命令共用同一目录（默认当前用户本地应用数据 `TsubasaSharp/profiles`，可用 `--dir` 指定）。活动配置档案由同目录的原子激活指针记录。每个目录最多 64 个配置档案，单个文件上限 16 KiB。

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
    "obfsPrefix": "off",
    "carrier": "auto"
  }
}
```

| 字段 | 含义与约束 |
| --- | --- |
| `name` | 显示名称，非空、去除首尾空白、最多 64 个字符、不含控制字符 |
| `serverHost` | 服务器主机名或 IP 地址（IPv6 字面量可带方括号）；不含空白或控制字符 |
| `serverPort` | 服务器端口 1–65535 |
| `passwordEnvironmentVariable` | 提供密码的环境变量名，需匹配 `[A-Z][A-Z0-9_]{0,127}`；默认 `TSUBASA_PASSWORD` |
| `fecGeneration` | FEC 代大小 1–256 |
| `fecRepairs` | 修复数 0–256；`harq` 为 true 时必须大于 0 |
| `harq`, `reorder` | 在直连 UDP 客户端上启用 NACK 修复与接收端重排 |
| `obfsPrefix` | `off`、`random` 或 `tls`；必须与服务端匹配 |
| `carrier` | `auto`（缺省、默认）、`udp` 或 `fake-tcp`；未知值被拒绝。`relay`/`socks5 --carrier` 标志覆盖它 |

未知字段会被拒绝。写入是原子的；没有跨进程锁，请避免同时从两个实例编辑同一配置档案。`socks5 --profile` 与 `tun --profile` 读取配置档案：`socks5` 忽略其中的 FEC/HARQ/重排并给出一次警告；这些外层调优对 TSMS/1 流不生效；`tun` 使用 `carrier` 选择中继载体。`--profile` 不会读取密码环境变量，直到命令真正需要密码；`profile` 命令本身从不读取机密（`export --share-uri` 除外）。

## 桌面捕获首选项

桌面 GUI 把捕获方式与 TUN 选项保存在当前用户本地应用数据 `TsubasaSharp/capture.json`（版本 1）：

```json
{
  "version": 1,
  "mode": "tun",
  "useManagedNetstack": false,
  "enableIpv6": false,
  "rulesPath": "",
  "dnsServers": "",
  "dnsProtocol": "udp",
  "dohUrl": "",
  "dotHost": "",
  "dnsBootstrap": "",
  "dnsServerName": ""
}
```

| 字段 | 含义 |
| --- | --- |
| `mode` | Windows/Linux 缺省 `tun`，macOS 缺省 `systemProxy`；可选 `tun`、`systemProxy` 或 `none`。macOS 会把存储的 `tun` 归一化为 `systemProxy`，设置页隐藏 TUN 选项，其它选项保留 |
| `useManagedNetstack` | 为 true 时用显式受管 netstack 代替默认的 gVisor 辅助程序 |
| `enableIpv6` | 在 TUN 子进程中启用 IPv6 包处理与 IPv6 DNS 应答（仅 Windows/Linux） |
| `rulesPath` | 规则文件路径；空值使用默认的 `MATCH,PROXY` 规则 |
| `dnsServers` | 仅在 UDP 模式下使用的逗号分隔上游 DNS 地址列表；空值使用 CLI 默认值；加密模式不传递该字段 |
| `dnsProtocol` | `udp`（缺省；旧文件没有该字段时也按 UDP 读取）、`doh` 或 `dot`；明文 `tcp` 只能在 CLI 选择 |
| `dohUrl` | DoH 端点，仅在 `dnsProtocol` 为 `doh` 时生效 |
| `dotHost` | 不带协议方案或端口的 DoT 主机名或 IPv4 地址，仅在 `dnsProtocol` 为 `dot` 时生效；GUI 使用 CLI 默认端口 853 |
| `dnsBootstrap` | 可选的 DoH/DoT 逗号分隔 IPv4 引导地址 |
| `dnsServerName` | 可选的 DoH/DoT TLS 服务器名 |

版本号仍为 1，旧文件缺少新字段时按 `dnsProtocol: udp` 与空的可选值读取。加密 DNS 字段在未启用时也会以修剪后的草稿保留在文件中，但只有当前启用协议的字段参与校验并传给 CLI。UDP 忽略加密草稿，只传递非空的 `dnsServers`；加密模式从不传递 `dnsServers` 或未启用协议模式的字段。

当前启用的 DoH/DoT 设置会在 `Normalize`、保存与首选项更新时校验。DoH URL 必须是无 userinfo、无 `#` 片段的绝对 `https://` URL，长度为 1–2048 个字符，且端点不能是 IPv6 字面量。DoT 主机必须是不带协议方案或端口的主机名或 IPv4 字面量（拒绝 IPv6），长度 1–253 个字符。可选的引导地址文本必须是 1–8 个逗号分隔的 IPv4 地址，最多 256 个字符。可选服务器名必须是不带端口的主机名（不能是 IP 字面量），最多 253 个字符。JSON 语法错误、加密 DNS 字段类型错误、未知协议值或当前启用的加密 DNS 值无效时，`CapturePreferencesJson.TryDeserialize` 返回 null；`FileCapturePreferencesStore.LoadWithStatus` 会对此类文档（以及空文件、超过 16 KiB、不可读文件，或该路径是目录）报告 `Invalid`，仅在没有文件时报告 `Missing`。`Load` 仍宽容地为显示或诊断返回平台缺省值，但捕获服务绝不会用 `Invalid` 的回退值启动后端：捕获设置页显示警告，启动或重启返回 `Error`/`Failed` 快照，不启动后端也不应用捕获。直到用户明确保存有效选项或重新选择捕获方式，才会写入有效文件并清除警告。无效加密 DNS 绝不会静默变成明文 UDP。配置无效时，保存或更新会被拒绝，且不会覆盖之前的文件。

文件不存在时使用上面的平台缺省值（Windows/Linux 为 TUN，macOS 为系统代理）。已有文件若为空、超过 16 KiB、不可读、格式错误或含无效值，则视为无效而非全新默认：捕获设置页显示本地化警告，启动或重启返回 `Error`/`Failed` 而不启动任何后端或应用捕获；明确保存有效选项或重新选择捕获方式会替换该文件并清除警告。macOS 仍会把有效存储的 `tun` 归一化为 `systemProxy` 并保留其它选项。保存时校验并原子写入。文件不含任何密码或凭据。GUI 启动 `tun` 时先传 `--profile <临时配置档案> --control --netstack gvisor|managed`，按需传 `--ipv6` 与 `--rules PATH`，再按所选 DNS 模式追加参数：UDP 仅在列表非空时加 `--dns LIST`；DoH 加 `--dns-protocol doh --doh-url URL`；DoT 加 `--dns-protocol dot --dot-host HOST`。加密模式仅在非空时追加 `--dns-bootstrap LIST` 和 `--dns-server-name HOST`，从不传 `--dns` 或未启用协议模式的参数。GUI 没有明文 TCP 选择器，DoT 使用默认端口 853，没有 `--dot-port`。以下 TUN 选项仍只在 CLI 提供：规则清单、恢复日志、适配器创建、Wintun DLL 路径、Linux DNS 后端、relay IP、MTU、接口名、运行时长、系统 DNS 与 gVisor 辅助程序路径。未暴露的选项使用缺省值；其它部分校验错误仍以 CLI 标准错误输出的末尾文本呈现。捕获方式与 TUN 选项只能在会话未连接或未连接中时修改，保存后于下次**启动**生效。

## 系统代理捕获账本

使用**系统代理**捕获时，系统代理管理器在修改操作系统代理设置之前，把原始设置记录到数据目录下的 `system-proxy-ledger.json`，停止时按记录恢复。损坏、不支持或前后不一致的账本会被报告为损坏且**不会被覆盖**；如果恢复失败，控制器会让下次启动时的代理捕获保持禁用，以免再次覆盖设置。账本记录的是操作系统代理设置，不含密码。捕获引擎自身仍只把客户端套接字绑定到回环地址，请勿对外暴露。

## TUN 规则、DNS 与恢复日志

`tun --rules PATH` 接受一个刻意精简的规则子集：

- `GROUP` 行（`manual` 模式，中继节点，选中的中继）；
- `DOMAIN`、`DOMAIN-SUFFIX`、`DOMAIN-KEYWORD` 规则，动作为 `PROXY` 或 `REJECT`；
- GEOSITE 数据集中仅由上述域名种类组成的条目，以及仅域名的 RULE-SET 数据集；
- 末尾的 `MATCH` 规则：`MATCH,PROXY(group)`、`MATCH,REJECT` 或 `MATCH,DIRECT`。

`IP-CIDR`、`IP-CIDR6`、`DST-PORT`、`GEOIP`、`PROCESS-NAME`、含 `DOMAIN-REGEX` 的 GEOSITE、混合或 IP 型数据集，以及任何非 `MATCH` 的 `DIRECT` 规则都会被拒绝，而不是静默忽略。`MATCH,DIRECT` 只在平台提供套接字保护器时可用（Linux `SO_BINDTODEVICE` 加 CAP_NET_RAW，Windows `IP_UNICAST_IF`/`IPV6_UNICAST_IF` 加上游绑定）；此时默认解析器改为直连的真实 IP DNS。`Rules` 库本身支持 IPv6/IP-CIDR6，本地代理路径也处理 IPv6 目标，但 `tun` 仍拒绝 IP 规则类型。

`--rule-manifest PATH` 指向本地哈希校验的规则数据包，提供 GEOSITE 与仅域名 RULE-SET 数据集，不下载数据；缺失/不可读为 `E_TUN_RULES_UNREADABLE`，非法/被篡改/不支持为 `E_TUN_RULE_DATA_INVALID`，都在修改系统状态前校验。规则文件上限 1 MiB。

DNS 由主进程拦截：默认 `--dns 1.1.1.1,9.9.9.9` 走明文 UDP；`--dns-protocol tcp` 或 DoH/DoT 可选，DoH/DoT 始终校验证书与主机名且无明文回退。`--dns` 不能与 DoH/DoT 合用；`--doh-url`/`--dot-host` 隐含协议；`--dns-bootstrap` 固定解析器 IPv4 地址并加入绕过；`--dns-server-name` 设置 SNI/Host；没有引导地址时主机名在修改路由前解析一次。代理 DNS 使用 fake-IP，由中继解析真实地址；`--system-dns` 可覆盖写入系统的隧道内 DNS 接收地址（默认隧道地址 +1）。IPv6 TUN 默认地址 `fd00:111:222::1`、前缀长度 126；`--ipv6` 与 TUN fake-IP 不能同时启用，`tun` 在 `--ipv6` 下自动关闭 TUN fake-IP，并同时配置直接与代理 DNS 层返回真实 A/AAAA 记录。该模式下非 MATCH 的 `PROXY` 规则会被拒绝；非 MATCH 的 `REJECT` 只停止 DNS 应答，不能重新关联后续真实 IP 流。

恢复日志（`--journal PATH`）记录修改前的路由、DNS、代理设置与 TUN 状态，供异常退出后的恢复使用。schema 2 保存 IPv6 相关设置；读取 schema 1 日志时 IPv6 视为关闭。`rollout` 的 `status`/`recover` 与 TUN 恢复见[运维与故障排查](operations.md)。

## 环境变量与 DNS 解析

| 变量 | 使用者 | 用途 |
| --- | --- | --- |
| `TSUBASA_PASSWORD` | 客户端命令、默认配置档案变量 | 省略 `--password` 时提供隧道密码；在连接时读取 |
| `TSUBASA_GVISOR_HELPER` | `tun` | gVisor 辅助程序路径，先于应用目录查找 |
| `TSUBASA_CLI_PATH` | 桌面 GUI | 显式指定 CLI 位置；macOS 默认前缀安装会自动发现，自定义 `--prefix` 安装需设置它 |
| `TSUBASA_UPDATE_FEED` | `update`；桌面设置 | 已签名更新源 URL，等同于 `--feed`。CLI 没有默认值；桌面设置默认使用最新官方 GitHub Release 更新源 |
| `TSUBASA_UPDATE_CHANNEL` | `update`；桌面设置 | 省略 `--channel` 时的通道（`stable`）；也覆盖桌面设置的通道。桌面端非 `stable` 通道必须显式设置 `TSUBASA_UPDATE_FEED`。 |
| `TSUBASA_UPDATE_PUBLIC_KEY`、`TSUBASA_UPDATE_KEY_ID` | 仅 `update` | 自定义发布公钥路径与本地密钥 ID；必须成对设置，CLI 标志优先 |
| `TSUBASA_AEAD_BACKEND`、`TSUBASA_AEAD_LIBRARY_PATH` | 加密 | 设为 `bcl` 或 `builtin` 强制使用托管 AES-GCM 后端；或指向显式的 AWS-LC 库文件 |

桌面**设置 → 更新**与上述 CLI 选项相互独立：用户点击**检查更新**时，它默认检查最新官方已签名更新源（stable 通道、desktop 产物），并且只使用仓库内置的 `UpdateTrustStore.Default` 演示密钥校验，没有自定义信任公钥输入。`TSUBASA_UPDATE_FEED` 与 `TSUBASA_UPDATE_CHANNEL` 可覆盖默认更新源和通道；非 `stable` 通道必须显式设置 `TSUBASA_UPDATE_FEED`，否则在发出请求前报告配置错误；公钥对只供 CLI 使用。桌面**下载并暂存**与 CLI `update download` 都会校验大小与 SHA-256，只暂存可取消的下载；两者都不解包、启动或安装。桌面卡片在验证并暂存成功后显示归档的本机路径与**打开所在文件夹**操作；资源地址基于配置的逻辑更新源 URL 解析，不使用重定向目标。启动时不会运行更新请求。

DNS 解析：服务端通告地址与 `--host` 在生成配置时确定并写入分享 URI。直连 `client`/`server` 只转发 UDP 数据报，不做本地 DNS；`socks5`/`relay` 把目标域名交给中继解析；`tun` 在本地拦截 DNS 并按规则分流（代理的域名通过中继解析，直连规则使用真实 IP DNS）。DoH/DoT 主机名在修改路由前解析。密码变量在连接时读取，不会被复制到配置档案、日志或报告 JSON；同一用户的其他进程仍可能看到环境变量。

## 校验规则

- 服务端配置：架构与版本固定，严格模式，上限 64 KiB；不支持的外层调优返回 `E_SERVE_PROFILE_UNSUPPORTED`；未知载体返回 `E_TRANSPORT_UNSUPPORTED`，绑定失败返回 `E_TRANSPORT_BIND_FAILED`。
- 分享 URI：上限 8192 个 UTF-16 代码单元，密码 32–1024 个 UTF-8 字节；无效载体返回 `ShareUriError.InvalidCarrier`；二维码载荷上限 2331 个 UTF-8 字节。
- 客户端配置档案：严格 JSON（未知字段被拒绝），名称最长 64，端口 1–65535，FEC 代大小 1–256，修复数 0–256，环境变量名最长 128 且匹配 `[A-Z][A-Z0-9_]{0,127}`；ID 匹配 `[a-z0-9][a-z0-9-]{0,39}` 且不能是 Windows 保留设备名；最多 64 个配置档案。
- TUN：`TunnelHostOptions.Validate` 在 IPv6 与 TUN fake-IP 同时启用时故障关闭；规则文件与规则清单在修改路由前校验；`--run-seconds` 为 1..86400；`--mtu` 等非法值返回 `E_TUN_OPTIONS_INVALID`。

出错时请修正报告的字段，并用 `tsubasa-sharp doctor --profile <PATH>` 做离线预检。未知字段是错误，而不是被忽略的扩展。
