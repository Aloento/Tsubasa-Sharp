# 运维与故障排查

**简体中文** | [English](../en/operations.md) · [项目 README](../../README.zh-CN.md)

本页按常见故障给出检查顺序、命令和恢复办法。命令参数以 [CLI 参考](cli.md) 为准，配置与文件位置见[配置](configuration.md)。排查时先保留错误代码与日志，不要把密码、分享 URI、令牌或完整数据目录内容贴到公开渠道。

## 服务端的检查顺序

1. **运行状态**：`tsubasa-sharp status --json`（必要时加 `--state-file PATH`）。状态 `running` 只表示服务曾成功绑定监听并持续写入心跳；`health` 固定为 `unknown`，不替代真实连通性测试。`unknown` 表示心跳来自已不存在或与进程启动时间不匹配的旧记录，`stopped` 表示正常写入的停止状态。`status` 对这些状态都退出 0，所以还要看 JSON 中的证据字段与退出码 0 之外的结果。
2. **配置与监听**：`serve` 的退出码 1 与错误代码要按 stdout/stderr 的原样保留；`E_SERVE_PROFILE_UNSUPPORTED` 表示中继模式要求 `fecGeneration=16`、`fecRepairs=0`、`harq=false`、`reorder=false`；服务端不支持在基础中继上启用这些选项。配置是严格 JSON：未知或重复成员、缺少必填字段与非法值都会被拒绝，而且不回显配置内容。
3. **日志**：前台运行时看标准错误；Windows 服务看状态文件旁的 `serve.log`；Linux systemd 用 `systemctl status tsubasa-sharp` 和 `journalctl -u tsubasa-sharp` 查看单元状态与日志。状态写入失败会让中继停止，不要只看监听端口是否打开。
4. **网络**：确认防火墙允许配置的监听 UDP 端口；分享 URI 中的 `host`、`port` 必须是客户端实际可达的 `advertise` 地址，不是仅在服务器本机可用的回环地址。`--host` 只影响 `setup server` 选择的地址。

### 服务安装与升级

- Windows：在已提升的 PowerShell 运行发布根目录的 `install-server-en.ps1` 一键入口，会解析并校验最新稳定版归档（或 `TSUBASA_VERSION` 指定版本），再调用归档内安装器，安装到 `InstallDir\current`、缺少时生成 `server.json` 并注册由 SCM 启动的自动服务；`-NoStart` 只注册，`-NoService` 只解包。也可手动解压归档后运行其中的安装器。本地化 `install-server-zh-CN.ps1` 含 BOM，应作为下载后的文件运行；直接 `irm | iex` 请用英文入口。不要直接用终端运行 `serve --windows-service`。卸载时运行 `uninstall-server.ps1`，只有加 `-PurgeConfig` 才删除配置。
- Linux：归档内的 `install.sh` 只放置版本目录并切换 `current`，不启动服务；发布根目录的 `install-server-en.sh`（上面以 `sudo bash` 运行）与 `install-server-zh-CN.sh` 是一键包装器，会校验归档、调用 `install.sh`、执行 `rollout bootstrap` 并启动、健康检查。服务单元运行 `/usr/local/lib/tsubasa-sharp/current/tsubasa-sharp`，日志进 systemd journal；`/run/tsubasa-sharp` 是服务可写路径，状态写不进去时中继停止。
- Linux 的版本升级与回滚使用 `upgrade`、`rollback` 与 `rollout` 命令（通常需 root）。它们校验带签名的发布清单、保留上一版本、切换后做健康检查，并在失败时回滚；`rollout status` 查看账本，`rollout recover` 收尾或回退中断事务。需要公钥与密钥 ID 时用 `--public-key FILE --key-id ID` 指定自己信任的发布签名锚。Windows 不使用这组 rollout 命令。
- macOS：`curl -fsSL https://github.com/Aloento/Tsubasa-Sharp/releases/latest/download/install-server.zsh | zsh` 为 Apple silicon 当前用户安装服务端 CLI 并生成初始配置（默认端口 `8443`），最后打印在前台运行的 `serve` 命令；它不需要 `sudo`，不安装 launchd 守护进程，由你自己的进程管理器托管。也可手动解压归档到用户目录；用 `setup server` 生成配置后运行 `serve --config PATH`。macOS 不支持 fake-TCP，请用 UDP 或 `auto`。
- 同一发布版本重跑工作流时，已有 Release 的发布说明与资产会更新，但不会清除草稿或预发布状态：只有 `draft` 输入为真时才加 `--draft=true`，非稳定版本才加 `--prerelease=true`，不会加对应的 `=false`。重跑不会仅因草稿输入为空就发布已有草稿，也不会把已有预发布改成正式发布。资产只放在 GitHub Release，不下载 Actions 的汇总包当作成品。

## 只读恢复检查与离线诊断

`tsubasa-sharp doctor` 在离线状态下检查平台能力、gVisor 辅助程序、Wintun、fake-TCP 等，并把运行时才能判断的项目放入 `notRun`；`--check` 只报告，不提示或修复。可用 `--profile PATH` 验证配置档案，用 `--listen HOST:PORT` 与 `--transport udp|tcp` 检查该地址在检查时能否绑定。

### `doctor --recovery`

```text
tsubasa-sharp doctor --recovery [--data-dir PATH] [--json]
```

`--recovery` 增加一项只读检查（`checks[].id = "recovery"`），只验证 TUN 恢复日志与系统代理恢复账本文件；`--data-dir PATH` 隐含启用该检查并覆盖提升数据目录的环境变量。记录文件都位于默认的桌面数据目录，或用 `--data-dir` 指定的目录。

- 两个文件都不存在：通过。
- 存在有效的待恢复记录：失败，`E_DOCTOR_RECOVERY_PENDING`。活动捕获或代理会话期间出现待恢复记录可能是正常状态；先停止捕获或会话，再运行检查。
- 文件损坏、不可读或数据目录本身不可用：分别报 `E_DOCTOR_RECOVERY_CORRUPT`、`E_DOCTOR_RECOVERY_UNREADABLE`、`E_DOCTOR_RECOVERY_DATA_DIRECTORY`。
- JSON 的 `data` 只用 `dataDirectory`、`tunnelJournal`、`systemProxyLedger` 字段报告 `absent`、`present`、`corrupt` 或 `unreadable` 状态，从不输出文件内容、路径列表或机密。

该检查不创建目录或锁，不恢复、不删除任何东西，也不检查操作系统的实时路由、DNS、代理状态或进程当前是否拥有捕获。它判断的是记录本身；真正恢复仍要退出或下一次启动捕获，或按下面的系统代理步骤执行。成功退出 0，任一检查失败退出 1，用法错误退出 2。不加 `--recovery` 时 `doctor` 的行为与输出保持不变。

## 无法连接、握手失败或没有流量

- **密码或分享信息不一致**：客户端与服务端的口令必须完全一致；分享 URI 在修改服务端密码后不会自动更新。错误不会回显口令。先确认服务端配置与客户端引用的环境变量都指向正确密码，再检查地址是否可达。
- **外层设置不匹配**：推荐服务端预设要求客户端使用 `obfsPrefix=tls`，并协商混合后量子（`postQuantum=require`）；旧对端请在服务端使用 `--preset upstream-compatible`（别名 `basic`，`postQuantum=auto`、无混淆）并选择匹配的客户端兼容预设。无论哪种方式，`obfsPrefix` 必须两边相同（`off`、`random` 或 `tls`）。服务端配有 `lookSite` 时使用 Look；客户端配置 `lookName` 时连接必须走 Look 握手，它要求混淆为 `off`、载体为 UDP（`udp` 或 `auto`）、且不能用 `--pq off`。Look 只接受本产品的 Look 客户端，不是通用 QUIC 服务。
- **载体不匹配或不可用**：`fake-tcp` 只在 Linux x64/arm64（需原始套接字与 RST 抑制）和 Windows x64（需管理员与 WinDivert）可用，macOS、移动端与其他架构不支持。`--carrier auto` 会先尝试 UDP，失败且探测成功时可切到 fake-TCP；显式 `fake-tcp` 不会回退。两边应允许同一 UDP 端口，并确认防火墙没有拦截。
- **流式功能与上游默认不互通**：`socks5`、普通 TUN 与中继默认使用本项目的 TSMS/1，也可通过 `upstreamStreams=true` 在 `socks5` 与普通 TUN 选择独立实现的 CapStream（含 REPAIR/FEC、pacing、拥塞/流控与 DATAGRAM）。干净 UDP 回环下，CapStream 与固定上游 tsubasa 已双向实测通过（131072 字节 TCP 回显；上游 relay 需 `Streams:true`）；基础 v2 UDP 数据报会话也已双向验证，包括 ML-KEM 交换。这些实测不覆盖丢包或高延迟网络的时序等价，也未覆盖 Look/QUIC、fake-TCP、TUN、中继 UDP 扩展 `0x100`、TSMS/1、多路径或 yamabiko。不要把未通过的路径当作上游协议；详见[协议](protocol.md)矩阵。
- **UDP 代理失败**：经中继的 UDP 代理与三层 VPN 的 PROXY UDP 依赖私有认证数据报扩展，中继必须支持它；协商不到或拒绝时失败关闭，不直接回退。直连 UDP 需要有效的套接字保护。
- **自动探测与失败关闭**：`socks5` 不解析目标主机名，中继必须能解析并访问目标。直连 `client`/`server` 的 `--paths` 是本产品多路径实现：本地打开 1..16 条 UDP 套接字、协商路径与漫游并发送 RTT/丢包报告；它不适用于 `socks5`、普通 TUN、中继或移动端，也不是上游多路径格式。

### 适配器、DNS 与 IPv6

- 规则文件中的 `MATCH,DIRECT` 只有在平台能保护直连上游套接字时才被接受，否则启动前拒绝；非结尾的 `DIRECT`、混合或仅 IP 的 `RULE-SET`、含 `DOMAIN-REGEX` 的 `GEOSITE`、`IP-CIDR`、`IP-CIDR6`、`DST-PORT`、`GEOIP`、`PROCESS-NAME` 都不支持。删除这些规则或改用代理策略。
- `--rule-manifest PATH` 的清单与数据包按哈希验证；缺失、不可读或校验失败会在创建设备前报 `E_TUN_RULES_UNREADABLE` 或 `E_TUN_RULE_DATA_INVALID`。
- 开启 `--ipv6` 且不使用 fake-IP 时，CLI 为真实地址解析同时配置直连与代理两个 DNS 层；此模式下非末尾的 `PROXY` 域名规则会被拒绝（真实地址连接无法再映射回域名），非末尾 `REJECT` 只在 DNS 应答阶段生效，不能拦截之后的原始 IP 连接。需要按域名拦截时不要使用这个模式。提供操作系统 IPv6 路由，否则 IPv6 流量不会进入隧道。
- DNS 的 DoH/DoT 校验主机名与证书，不回退明文。若 DNS 拨号地址或中继地址被错误地送入隧道，会出现解析或握手环回；检查 `--dns-bootstrap`/`--dns-server-name` 与 `--relay-ip`（IPv4）。`--dns` 与 DoH/DoT 参数不得同时使用。
- 桌面 `capture.json` 不是可选提示：现有文件为空、过大、不可读、格式错误、是目录或有非法值时，设置页显示警告，启动或重启直接失败，不会退回明文 UDP 或系统代理；保存有效选项或选择捕获模式会重写有效文件并清除警告。文件完全不存在时才用平台默认捕获设置。设置页把 TUN 的接口、MTU、DNS、规则与适配器选项收在**显示高级 TUN 选项**后；已保存的首选项无效时会自动展开该区域，并按平台能力显示。
- 系统代理只影响遵守系统代理设置的应用；不遵守它的程序可能绕过代理。需要全局接管时用 TUN，并确认其权限与规则。

## TUN 启动失败与恢复

1. **权限**：Windows 用管理员并随包提供 Wintun；Linux 需要 root 或 `CAP_NET_ADMIN`，直连保护另需 `CAP_NET_RAW`；macOS 需要 root 或系统网络授权。GUI 在缺少提升时不会静默降级。
2. **gVisor 辅助程序**：默认 TUN 使用 gVisor。检查版本目录、桌面可执行文件旁、`native/<RID>/`、`TSUBASA_GVISOR_HELPER` 或 `PATH` 中是否有匹配当前 RID 的 `gvisor-helper`（Windows 为 `.exe`）。找不到是硬错误，不会改用托管栈；用 `--gvisor-helper PATH` 指定，或安装/构建当前 RID 的辅助程序。`--netstack managed` 是显式的替代选择。
3. **捕获首选项损坏**：按上一节修复 `capture.json`；设置页的“保存”或重新选择捕获模式会写回有效文件。捕获模式切换是串行的：在启动期间切换模式、在受限启动期间更新首选项，或就绪超时后重试，都不会留下孤立的后台进程或重叠的辅助程序；重试会等上一个辅助程序退出并清理。
4. **被中断的会话**：进入 TUN 前写入恢复日志；正常退出、失败或取消都会恢复，下一次启动发现遗留日志会先恢复。恢复失败会保留日志并报 `E_TUN_STOP_FAILED` 或 `E_TUN_RESTORE_PENDING`。用 `doctor --recovery` 看记录状态；在确认没有活动捕获后重启应用让其恢复，或按日志里的接口、路由与 DNS 信息手动核对。不要把待恢复记录当作可以随意删除的缓存。
5. **DNS 与路由残留**：Linux 的 `resolvectl` 与 `resolvconf` 后端由 `--linux-dns-backend` 选择；macOS 通过 `networksetup` 恢复所有启用网络服务的 DNS。若进程被强制杀死，系统不会自动撤销已经写入的路由与 DNS；重启应用或重新启动捕获会先完成恢复。
6. **gVisor 与托管栈的选择**：GUI 的“托管 netstack”或 `--netstack managed` 使用进程内 TCP 栈；默认不是它。原始 IP 三层 VPN（`tun --l3-vpn`）只用托管栈、拒绝 `upstreamStreams=true` 的配置档案，且需要服务端启用 `vpn` 网关与允许网段。

## 系统代理恢复

桌面应用的“系统代理”模式、`socks5 --system-proxy` 与 `tsubasa-sharp system-proxy` 共用同一平台后端与恢复账本。启用前先记录原设置；退出、失败或 Ctrl+C 时自动恢复；启动时若发现遗留账本会先恢复原设置。

```text
tsubasa-sharp system-proxy status  [--data-dir DIR] [--json]
tsubasa-sharp system-proxy disable [--data-dir DIR] [--json]
tsubasa-sharp system-proxy recover [--data-dir DIR] [--json]
```

`status` 只报告当前记录的代理与账本状态；`disable` 按账本恢复并保留结果；`recover` 用于异常退出后的恢复。`--data-dir` 必须与当初启用的数据目录一致（默认是共享应用数据目录；`socks5 --system-proxy-data-dir` 可覆盖），否则找不到账本。账本读不了或恢复失败时不要先删除它，先修复权限或按日志中的原设置核对。`doctor --recovery` 可在不修改系统状态的前提下查看账本文件是否损坏或待恢复。

## 更新、暂存与发布

- `update check` 只检查与显示；`update download` 只把通过 ECDSA P-256 签名与资产哈希校验的文件暂存到更新目录（默认当前用户本地应用数据目录下的 `TsubasaSharp/updates`）。两者都不安装或执行资产，桌面应用需要用户自己打开暂存目录处理。
- 更新源地址必须由 `--feed` 或 `TSUBASA_UPDATE_FEED` 显式提供为绝对 HTTPS；CLI 没有内置源，也不在启动时联网。非稳定频道在桌面端须同时显式提供源。默认信任锚只有演示密钥 `tsubasa-demo-2026`；正式发布用自己的签名时，必须用 `--public-key FILE --key-id ID`（或成对的环境变量）配置自己的公钥与 ID。签名或哈希不匹配时不要绕过。
- 过期暂存清理若遇到已经失效的文件句柄，会忽略该句柄而继续后续暂存，不会因此让所有后续下载都失败；可以重新运行 `update download`。
- 移动端没有应用内更新器。iOS 自签名 IPA 不能启动数据包隧道扩展，需用自己的 Apple 开发者团队与正确能力重新签名；这是签名要求，不是网络故障。

## 移动端故障速查

- **Android**：数据面引擎只按配置档案 ID 从目录解析密码，不会回退到另一个同显示名称的档案。界面中切换选择或配置档案后，旧密码提示会失效，避免把口令输入给错误档案。
- **iOS**：应用到扩展的密码保存在共享 App Groups 钥匙串，删除配置档案会移除对应条目；应用回到前台时通过单一串行入口接管已在运行的隧道，避免重复建立。扩展启动需要 Apple 签发的 Network Extension 能力与 App Groups 及对应配置描述文件；ad-hoc 或自签名 IPA 无法启动扩展。
- 不支持 fake-TCP、系统代理捕获或自定义规则文件；iOS 也不使用 gVisor 辅助程序。Android、iOS 仍需要系统 VPN 授权；拒绝授权或系统撤销 VPN 后，应用不能建立隧道。

## 收集诊断信息

记录：出错的命令或界面动作、时间、操作系统与版本、错误代码和原始错误消息、`version --json`、`doctor --check --json`、相关 `status --json` 与 `doctor --recovery --json` 输出。若涉及更新失败，提供 `--json` 摘要与是否使用了自定义公钥/密钥 ID，但不要提供私钥、密码、完整分享 URI、二维码、环境变量值、未脱敏的配置文件或未经检查的日志。先按本页的机密清单删除敏感字段再提交报告。
