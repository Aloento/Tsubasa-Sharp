# 配置

**简体中文** | [English](../en/configuration.md) · [项目 README](../../README.zh-CN.md)

本页列出 Tsubasa-Sharp 的持久配置与机密边界：服务端 `server.json`、分享 URI 与导出格式、客户端配置档案、桌面捕获首选项、TUN 规则与恢复日志、系统代理恢复账本，以及环境变量。命令的具体参数见 [CLI 参考](cli.md)。

## 文件位置

| 文件 | 默认位置 |
| --- | --- |
| 服务端配置 `server.json` | Linux：`/etc/tsubasa-sharp/server.json`；Windows 与 macOS：当前用户配置目录；Windows 服务安装后位于安装目录（默认 `%ProgramData%\Tsubasa-Sharp\server\server.json`） |
| 客户端配置档案 | 当前用户应用数据目录下的 `TsubasaSharp/profiles`；桌面应用与 `tsubasa-sharp profile` 共用 |
| macOS CLI | 默认安装在 `~/.local/bin/tsubasa-sharp`（macOS 安装器的默认 prefix 为 `~/.local`）；用非默认 `--prefix` 安装时，启动桌面应用前需设置 `TSUBASA_CLI_PATH` |
| 桌面捕获首选项 `capture.json` | 当前用户应用数据目录（`TsubasaSharp`） |
| 服务状态文件 | 平台默认位置；`serve --state-file PATH` 与 `status --state-file PATH` 可覆盖。Windows 服务安装使用 `InstallDir\state\status.json`；`serve.log` 写在状态文件所在目录 |
| 恢复日志（journal） | 应用数据目录；`tun --journal PATH` 可覆盖 |
| 系统代理恢复账本 | 共享应用数据目录；`system-proxy --data-dir DIR` 或 `socks5 --system-proxy-data-dir DIR` 可覆盖 |
| 更新暂存目录 | 当前用户本地应用数据目录下的 `TsubasaSharp/updates`；桌面应用使用同等用途的用户目录 |
| Linux 服务端 rollout | 程序 `/usr/local/lib/tsubasa-sharp/current` 链接、版本目录 `releases/<VERSION>`；rollout 账本与运行数据 `/var/lib/tsubasa-sharp/rollout` |

以 root 身份运行的 TUN 子进程通过 `TSUBASA_ELEVATION_DATA_DIR` 交接继续使用发起用户的上述目录，而不是 root 的家目录。

## 预设方案

预设是一组客户端档案与服务端初始配置的默认值，由 `ClientPresets` 与 `SharePresets` 共用定义。`setup server` 与 `profile create` 默认使用 `recommended`；`upstream-compatible` 的别名是 `basic`（解析时忽略大小写与首尾空白）。

| 项目 | `recommended`（默认） | `upstream-compatible` / `basic` |
| --- | --- | --- |
| 客户端 `carrier` | `auto` | `auto` |
| 客户端与服务端 `obfsPrefix` | `tls` | `off` |
| `fecGeneration` / `fecRepairs` | `16` / `0` | `16` / `0` |
| `harq` / `reorder` | `false` / `false` | `false` / `false` |
| 默认 `lookName` | 无 | 无 |
| 默认档案名 | `recommended-v1` | `basic-v1` |
| `setup server` 的 `postQuantum` | `require` | `auto` |

推荐服务端要求混合后量子（PQ）会话，并使用 TLS 记录混淆。旧版本对端，或未启用 TLS 混淆的对端，不会与推荐服务端建立连接；这时应在服务端使用 `--preset upstream-compatible`（别名 `basic`）或显式匹配 `--pq auto` 与 `obfsPrefix=off`。显式的 `--carrier`/`--transport` 和 `--pq` 会覆盖预设值；客户端档案不保存 PQ 策略。已有的显式配置不被预设改写。

推荐方案可以加入 QUIC Look 主机名。客户端用 `--look-name NAME` 或图形界面的 `lookName` 字段指定合法的 DNS 主机名（不能是 IP 地址）；设置后混淆自动关闭，`carrier=auto` 仍使用 UDP，显式 `udp` 也可，`fake-tcp` 会被拒绝。服务端的 `setup server --look-site HOST:PORT` 仅能与推荐预设一起使用：保存主机名与 DNS 解析得到的端点（优先 IPv4），强制关闭混淆，要求 UDP 兼容载体，并拒绝 `fake-tcp`、`upstream-compatible` 以及 `--pq off`。Look 站点只解析、不探测，也没有回退。客户端档案无需保存 Look 端点；对端地址由服务端配置决定。

中继流模式不应用档案里的外层 FEC、HARQ 与重排字段，因此这些值在两种预设中保持相同的基线；它们仍用于直连 UDP 会话（`client`/`server`）。

## 服务端配置

服务端配置是严格 JSON，最大 64 KiB，schema 为 `tsubasa-sharp.server.config`、`version=1`、`mode=relay`。未知或重复成员、缺失的必填字段、超出范围的值都会被拒绝，错误信息不回显配置内容。`setup server` 默认写入推荐预设：`obfsPrefix=tls`、基线 FEC/HARQ/重排、`postQuantum=require` 与名称 `recommended-v1`；通读原始配置时，可选 `postQuantum` 的默认值仍是 `auto`。完整示例与安装说明见[服务端](server.md)。

- `listen`：`{host, port}`，`host` 为 IP 字面量、`*` 或 `localhost`，`port` 1..65535。`advertise`：`{host, port}`，`host` 必须是能写入分享 URI 的 IPv4/IPv6 字面量或主机名。
- `name`、`password`：`password` 为 32..1024 字节的预共享密码。
- `transport`（可选，默认 `auto`）：`udp`、`fake-tcp`、`auto`。
- `fecGeneration`、`fecRepairs`、`harq`、`reorder`：中继必须为 `16`、`0`、`false`、`false`，否则 `serve` 报 `E_SERVE_PROFILE_UNSUPPORTED`。TSMS/1 流不使用外层 FEC、HARQ 或重排。
- `obfsPrefix`：`off`、`tls`、`random`。`tls` 使用 `17 03 03` 记录头样式的 5 字节前缀，`random` 使用随机 5 字节前缀；客户端必须匹配。
- `postQuantum`（可选，默认 `auto`）：`off` 不声明 CapPq，`auto` 在双方都支持时升级到 ML-KEM-768，`require` 要求升级成功。`setup server --preset recommended` 会显式写入 `require`；`upstream-compatible`/`basic` 写 `auto`，除非传入 `--pq`。
- `lookSite`（可选，`HOST:PORT`）：要求 `obfsPrefix=off` 且 `transport` 为 `udp` 或 `auto`；`lookShapePath`（可选）要求已设置 `lookSite`。形状文件为 `schemaVersion=1` 的校准 JSON，首个有效样本决定服务器首包数据报大小、类别与填充（默认两个 1250 字节数据报）；`afterMs` 会被校验但不会作为发送延迟生效。`setup server --look-site HOST:PORT` 只在推荐预设下写入该字段，并强制关闭混淆、拒绝 fake-TCP 与 `--pq off`；它解析 DNS 但不探测对端。Look/QUIC 尚未经过上游互操作实测。
- `vpn`（可选）：三层 VPN 网关配置，字段全部必填：`forwarder`（`"userspace"`）、`clientNetworks`、`allowedNetworks`、`localAddresses`（最多 256 项、唯一、非空）、`mtu`、`maxPacketBytes`、`maxSessions`、`enableIcmpEcho`。`clientNetworks` 是分配给客户端的网段，`allowedNetworks` 限定可转发的目标网段，`localAddresses` 是网关拥有的地址，`enableIcmpEcho` 决定是否回应发往网关地址的 ICMP echo。转发范围只按这些允许列表确定。

## 分享 URI 与导出格式

分享 URI 使用 `tsubasa-sharp://v1/share?...` 方案，查询参数包括 `host`、`port`、`name`、`fecGeneration`、`fecRepairs`、`harq`、`reorder`、`obfsPrefix`、`env`、`secret`，以及可选的 `carrier`、`upstreamStreams` 与 `lookName`。除 `env`（默认 `TSUBASA_PASSWORD`）、`carrier`（默认 `auto`）、`upstreamStreams`（默认 `false`）与 `lookName`（默认无）外，其余参数必填；未知或重复参数会被拒绝。`secret` 是密码本身，长度为 32..1024 字节（UTF-8）；`name` 最长 64 个字符，环境变量名最长 128 个字符。分享 URI 与二维码等同于密码：任何拿到它们的人都能连接中继。`setup server` 的文本输出、`share qr` 的终端/PNG 输出与 `profile export --share-uri` 的标准输出都属于机密；`share qr --json` 只输出不含机密内容的元数据。

**不含机密的导出**（`share export`、`share inspect`、`profile export` 的默认与 `--json` 输出）使用 `ShareExport`，JSON 的 schema 为 `tsubasa-sharp.share.export`、`schemaVersion=2`，固定包含 `containsSecret=false`、`encrypted=false`、警告文本、省略密码的 `profile`（包括 `carrier`、`upstreamStreams` 与 `lookName`）以及完整性摘要 `integritySha256`。它不读取系统密钥或环境变量中的密码。旧版 `schemaVersion=1` 导出仍可解析，缺失的载体按 `auto` 读取。文本输出把密码显示为 `<redacted>`，不打印 URI。

**含机密的分享输出**只有三类：`setup server` 的文本模式（分享 URI 与终端二维码）、`share qr`（二维码，PNG 以仅属主可读的原子文件写入）以及 `profile export ID --share-uri`（读取配置档案的密码环境变量并在标准输出打印完整 URI）。JSON 形式从不包含密码或 URI；`share qr --json` 只报告 `containsSecret=true`（操作处理了机密）、`jsonContainsSecret=false`、是否写入 PNG 与路径，不输出二维码内容。

## 客户端配置档案

配置档案是严格 JSON 文件，位于共享配置档案目录，由一个版本 1 的目录（catalog）与单独的原子活动指针管理。未知成员会被拒绝。配置档案只保存密码的**环境变量名**，不保存明文密码。

```json
{
  "name": "recommended-v1",
  "serverHost": "vpn.example.com",
  "serverPort": 443,
  "passwordEnvironmentVariable": "TSUBASA_PASSWORD",
  "fecGeneration": 16,
  "fecRepairs": 0,
  "harq": false,
  "reorder": false,
  "obfsPrefix": "tls",
  "carrier": "auto"
}
```


这是 `recommended` 预设生成的默认档案形态，未设置 Look 主机名。若加入 `lookName`，必须同时将 `obfsPrefix` 设为 `off`，且 `carrier` 不能为 `fake-tcp`；`upstream-compatible`/`basic` 则生成关闭混淆的旧版基线。

| 字段 | 规则 |
| --- | --- |
| `name` | 必填，最长 64 个字符；去除首尾空白后不能为空，不能含控制字符 |
| `serverHost` | 必填，非空，不能含空白或控制字符 |
| `serverPort` | 必填，1..65535 |
| `passwordEnvironmentVariable` | 必填，匹配 `[A-Z][A-Z0-9_]{0,127}`；运行时从该环境变量读取密码 |
| `fecGeneration`、`fecRepairs` | 必填；生成数 1..256，修复数 0..256 |
| `harq`、`reorder` | 必填布尔值；`harq=true` 要求 `fecRepairs>0` |
| `obfsPrefix` | 必填，`off`、`tls` 或 `random` |
| `carrier` | 可选，默认 `auto`；`auto`、`udp` 或 `fake-tcp` |
| `upstreamStreams` | 可选，默认 `false`；为 `true` 时 `socks5` 与普通 TUN 选择 `CapStream`（上游风格流层），否则使用 TSMS/1；Layer 3 会拒绝启用它的配置档案 |
| `lookName` | 可选；合法 DNS 主机名（ASCII 字母、数字、连字符、点；标签 1..63 字符，总长不超过 253，不能是 IP 地址）。要求 `obfsPrefix=off`，且载体不能为 `fake-tcp` |

`profile create` 与桌面应用的新档案默认使用 `recommended` 预设；`upstream-compatible`（别名 `basic`）恢复旧版基线：混淆关闭、载体自动、FEC 16/0、关闭 HARQ/重排、无 Look 主机名。已有档案保持原值，不会因预设变更自动迁移。中继服务端不应用这些外层 FEC/重排设置；它们只对直连 UDP 会话（`client`/`server`）生效。

配置档案目录由桌面应用、移动应用（各自设备上）与 `tsubasa-sharp profile` 共用。活动指针记录配置档案 ID；损坏或指向不存在的档案时报告 `missingProfile`、`invalidProfile` 或 `invalidActiveFile`。`profile create` 按预设新建档案但不读取、保存或打印密码，当前无活动档案时会激活新档案。`profile use` 以原子写入切换指针，不启动流量；`socks5 --profile PATH` 与 `tun --profile PATH` 只使用给的路径。`profile import` 保存分享中的协议选项但不保存密码；`profile export --share-uri` 才从环境变量读取密码并生成完整 URI。`profile delete` 删除活动档案后指针保持不变并显示缺失状态。

桌面应用的新档案编辑器首先显示名称、服务器地址、端口、口令环境变量与“初始方案”，其余字段位于“显示高级连接选项”下。该选择器只对新档案可见；编辑既有档案时隐藏且不会被静默覆盖。高级字段可编辑 `carrier`、`upstreamStreams`、`lookName`、FEC、HARQ 等连接选项；存在非默认高级设置或校验错误时编辑区会自动展开。捕获相关字段不在配置档案中，而在下一节的捕获首选项。

## 桌面捕获首选项

桌面应用的设置页把捕获首选项保存在应用数据目录的 `capture.json`（版本 1）。文件包含 `version: 1` 与以下驼峰命名字段，不含密码或环境变量值。文件**不存在**时使用当前平台的默认捕获设置；现有文件为空、过大、不可读、格式错误、是目录或含非法值时会被报告为无效：设置页显示警告，启动或重启被阻止，不会静默退回明文 UDP、系统代理或其他默认捕获。保存有效选项或选择捕获模式会重写有效文件并清除警告。写入使用临时文件加原子替换。设置页默认收起接口、MTU、DNS、规则与适配器选项，通过“显示高级 TUN 选项”展开；已保存的捕获首选项无效时会自动展开。捕获模式单选项按平台可用性显示，高级选项不改变原始配置文件的校验规则。捕获模式的切换是串行的：启动过程中切换模式、在启动因无效首选项而被阻止期间更新首选项，或就绪超时后重试，都不会留下孤立的后台进程或重叠的辅助程序；重试会等上一个辅助程序退出并清理。

| 字段 | 默认值与含义 |
| --- | --- |
| `mode` | `tun`（Windows、Linux、macOS 均默认 TUN）、`systemProxy` 或 `none` |
| `useManagedNetstack` | `false`：默认使用 gVisor 辅助程序；`true` 时使用内置托管栈 |
| `enableIpv6` | `false`：TUN 是否处理 IPv6 |
| `createWintunAdapter` | 仅 Windows，默认 `true`：创建自己的 Wintun 适配器并在退出时移除；关闭后附着已有适配器。其他平台保存时清除 |
| `dnsProtocol` | `udp`（默认）、`tcp`、`doh`、`dot` |
| `dnsServers` | 明文 DNS 列表，1..4 个 IPv4 地址 |
| `dohUrl` | DoH URL，绝对 HTTPS、最长 2048 字符、不能含用户信息或片段、不能使用 IPv6 字面量主机 |
| `dotHost`、`dotPort` | DoT 主机名或 IPv4（最长 253 字符）与端口（留空时 853） |
| `dnsBootstrap` | 1..8 个 IPv4 拨号地址 |
| `dnsServerName` | TLS/HTTP 服务器名称，合法主机名，最长 253 字符 |
| `rulesPath`、`ruleManifestPath` | 规则文件与本地规则包清单路径，留空使用内置规则 |
| `relayIp` | 可选的中继 IPv4 覆盖；留空则解析服务器地址 |
| `mtu` | 默认 1400 |
| `interfaceName` | Windows/Linux 默认 `tsubasa0`，macOS 默认 `utun`；1..15 个 ASCII 字母、数字、`_`、`.` 或 `-`，以字母或数字开头。macOS 读取旧版 `tsubasa0` 时迁移为 `utun`；其他允许值为 `auto` 或规范显式 `utunN`（`utun0`..`utun65534`，无前导零）；非法 macOS 名称在保存或启动前被拒绝 |
| `systemDnsServers` | 1..4 个 IPv4 覆盖系统 DNS，留空使用默认隧道内接收地址 |
| `linuxDnsBackend` | `resolvectl`（默认）或 `resolvconf`，仅 Linux 使用 |
| `journalPath` | 可选的自定义恢复日志路径 |
| `wintunDllPath` | 可选的 `wintun.dll` 路径，仅 Windows 使用 |

应用启动 TUN 子进程时把这些字段转换为 `tun` 的参数：`--netstack`、`--ipv6`、`--rules`、`--rule-manifest`、`--dns`/`--dns-protocol`/`--doh-url`/`--dot-host`/`--dot-port`、`--dns-bootstrap`、`--dns-server-name`、`--relay-ip`、`--mtu`、`--interface`、`--system-dns`、`--linux-dns-backend`、`--journal`、`--wintun-dll`（Windows）、`--create-adapter`（Windows 且开启该选项）以及 `--control` 与 `--stop-on-stdin-eof`。停止时关闭辅助程序 stdin 请求清理；仅退出码 0 显示已停止并恢复，非零、未知退出或超时会显示恢复未确认的错误。设置页不提供原始 IP 三层 VPN、`--pq` 开关、辅助程序路径、限时运行或明文密码字段，这些只通过 CLI 或环境提供。平台归一化会清除不适用于当前系统的字段：非 Windows 清除 Wintun 相关值，非 Linux 清除 Linux DNS 后端。

## TUN 规则、DNS 与恢复日志

- **规则文件**：`--rules PATH`（或设置页的规则路径）最多 1 MiB。支持 `GROUP`、`DOMAIN`、`DOMAIN-SUFFIX`、`DOMAIN-KEYWORD`、仅含这些域名条目的 `GEOSITE` 与 `RULE-SET`；域名规则动作可为 `PROXY` 或 `REJECT`；末尾必须是 `MATCH,PROXY(group)`、`MATCH,REJECT` 或 `MATCH,DIRECT`。非结尾 `DIRECT`、混合或仅 IP 的 `RULE-SET`、含 `DOMAIN-REGEX` 的 `GEOSITE`、`IP-CIDR`、`IP-CIDR6`、`DST-PORT`、`GEOIP`、`PROCESS-NAME` 不支持。没有规则文件时默认全部走中继代理组。
- **直连保护**：`MATCH,DIRECT` 只在操作系统能保护捕获上游套接字时允许（Linux `SO_BINDTODEVICE`，Windows `IP_UNICAST_IF`/`IPV6_UNICAST_IF` 加绑定）；否则在启动前拒绝。直连时 DNS 默认真实 IP 直连解析。
- **规则清单**：`--rule-manifest PATH` 指定本地规则包清单（哈希校验，不联网下载），与 `--rules` 配合使用。规则不可读或校验失败分别报 `E_TUN_RULES_UNREADABLE` 与 `E_TUN_RULE_DATA_INVALID`，并且校验发生在创建设备或修改系统状态之前。
- **DNS**：默认上游 `1.1.1.1`、`9.9.9.9`，UDP 53；可切换 TCP 53、DoH（HTTPS URL）或 DoT（默认端口 853）。DoH/DoT 强制校验证书与主机名，没有明文回退。`--dns-bootstrap` 固定 IPv4 拨号地址，`--dns-server-name` 设置 TLS/HTTP 服务器名称；拨号地址自动加入系统绕过路由。未设置 bootstrap 时主机名在改路由前解析一次。`--relay-ip` 必须是 IPv4，用作中继覆盖与绕过地址。代理 DNS 用 fake-IP 由中继解析；直连策略用真实 IP。系统 DNS 默认指向隧道内接收地址（隧道地址 + 1），`--system-dns` 可用隧道子网内的地址覆盖但不能是隧道地址、上游解析器或中继绕过地址。Linux 默认用 `resolvectl` 设置按链路 DNS，或用 `resolvconf` 后端原子改写 `/etc/resolv.conf` 并记录原符号链接或文件。
- **恢复日志**：进入 TUN 前记录接口与适配器创建状态、路由、DNS 设置以及平台相关状态；正常退出、失败或收到取消信号时恢复；新一次启动发现遗留日志时会先完成恢复。日志位置由 `--journal PATH` 覆盖。`--stop-on-stdin-eof` 使标准输入 EOF 成为正常停止请求；未带该标志时关闭或重定向的 stdin 被忽略。恢复失败会保留日志并报 `E_TUN_STOP_FAILED` 或 `E_TUN_RESTORE_PENDING`，供下次启动或手动处理后恢复。

## 系统代理恢复账本

桌面应用的“系统代理”模式、`socks5 --system-proxy` 与 `tsubasa-sharp system-proxy` 共用同一套平台后端与恢复账本。应用代理前先把原设置与目标记录到共享账本，再修改操作系统的**手动系统代理**；退出、失败或 Ctrl+C 时恢复。启动时如果发现遗留账本，会先恢复原设置。代理只影响遵守系统代理设置的应用。账本目录可由 `--system-proxy-data-dir`（`socks5`）或 `--data-dir`（`system-proxy`）覆盖，默认是共享应用数据目录。

## 环境变量

| 变量 | 用途 |
| --- | --- |
| `TSUBASA_PASSWORD` | 直接命令（`client`、`server`、`relay`、`socks5`、`tun`）未传 `--password` 时读取的密码；也是分享 URI 与配置档案默认引用的环境变量名 |
| 配置档案指定的变量 | 每个配置档案通过 `passwordEnvironmentVariable` 指定；必须匹配 `[A-Z][A-Z0-9_]{0,127}`。桌面应用、`socks5 --profile`、`tun --profile` 与移动端从该变量（或 iOS 的共享钥匙串）取得密码 |
| `TSUBASA_GVISOR_HELPER` | gVisor netstack 辅助程序的路径；在可执行文件同目录与祖先 `native` 目录查找之后、`PATH` 之前生效。显式 `--gvisor-helper` 优先于它 |
| `TSUBASA_ELEVATION_DATA_DIR` | 桌面应用启动提升权限的 TUN 子进程时的数据目录交接；日常无需手动设置。共享校验只接受规范化的本地路径，拒绝相对路径、UNC 与设备路径、网络路径、ADS 冒号、保留设备名、结尾点或空格、根目录、现有文件，以及已存在组件中的符号链接、联接或重解析点。`doctor --data-dir` 覆盖这个变量，同样受校验 |
| `TSUBASA_CLI_PATH` | macOS 桌面应用查找 CLI 可执行文件的覆盖路径。默认安装的桌面应用会自动找到 `~/.local/bin/tsubasa-sharp`；用非默认 `--prefix` 安装 CLI 时，启动应用前把该变量设为安装后的 CLI 路径 |
| `TSUBASA_UPDATE_FEED` | `update check`/`update download` 的更新源 URL（绝对 HTTPS）；CLI 没有内置更新源 |
| `TSUBASA_UPDATE_CHANNEL` | 更新频道，默认 `stable`；非稳定频道在桌面端必须同时显式提供更新源 |
| `TSUBASA_UPDATE_PUBLIC_KEY`、`TSUBASA_UPDATE_KEY_ID` | 自定义更新签名信任锚：公钥文件路径与密钥 ID，两者必须同时设置；命令行 `--public-key` 与 `--key-id` 优先 |

DNS 主机名解析发生在修改路由之前；解析得到的拨号地址与中继地址（`--relay-ip` 或配置档案服务器地址）被加入系统绕过路由，不会经隧道回环。Android 与 iOS 使用各自进程中的密码来源（Android 进程内的密码提供器与 iOS 共享 App Group 钥匙串），不依赖桌面环境变量。
