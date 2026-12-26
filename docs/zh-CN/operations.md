# 运维与故障排查

**简体中文** | [English](../en/operations.md) · [项目 README](../../README.zh-CN.md)

Tsubasa-Sharp 把防火墙、DNS 与操作系统服务管理留给您和您的平台。本页涵盖日常检查、升级与回滚、TUN 恢复、卸载与常见问题。完整选项与退出码见 [CLI 参考](cli.md)；路径与格式见[配置](configuration.md)。

## 服务端运维

1. **确认进程在运行。** `tsubasa-sharp version` 报告二进制版本与构建信息。`tsubasa-sharp status --json` 读取 `serve` 写入的状态文件：Linux 为 `/run/tsubasa-sharp/status.json`，Windows 为 `%ProgramData%\TsubasaSharp\status.json`，macOS 为 `/Library/Application Support/TsubasaSharp/status.json`。`running` 要求心跳新鲜（约每 5 秒刷新，超过 30 秒为 `stale`/`unknown`）、PID 与进程启动时间一致且架构有效。只要生成报告，`status` 总以 0 退出（包括 `unknown`）；退出 2 表示用法错误。
2. **Linux：** `systemctl status tsubasa-sharp.service` 与 `journalctl -u tsubasa-sharp.service`。一键安装脚本 `install-server-*.sh` 会复制版本负载、建立 `/usr/local/lib/tsubasa-sharp/current`、按需生成 `/etc/tsubasa-sharp/server.json`、运行 `rollout bootstrap` 并启用单元 `tsubasa-sharp.service`；单元只绑定 `CAP_NET_BIND_SERVICE`，`ProtectSystem=strict`、`ProtectHome`、`NoNewPrivileges`，运行目录 `/run/tsubasa-sharp`。手动 `install.sh` 不启用或启动单元。
3. **Windows：** 使用 `Get-ScheduledTask -TaskName 'Tsubasa-Sharp Server'` 或任务计划程序，而不是 `Get-Service`。服务端是登录时启动的**按用户计划任务**（`AtLogOn`），不是 Windows SCM 服务，在该用户登录前不会运行；可用 `Start-ScheduledTask` 手动启动。
4. **macOS：** 只有 CLI 归档包，没有 launchd 单元或服务安装脚本，请自行前台运行 `serve` 或使用自己的进程管理方式。
5. **防火墙：** `setup server` 与安装脚本不修改防火墙。请放行服务端端口的 UDP；若启用 fake-TCP（`transport` 为 `auto` 且探测成功或显式 `fake-tcp`），还须放行同一端口的 TCP。

`serve` 只接受基线调优（`fecGeneration=16`、`fecRepairs=0`、`harq=false`、`reorder=false`），其它值返回 `E_SERVE_PROFILE_UNSUPPORTED`。传输载体：`udp` 只监听 UDP；`fake-tcp` 只监听 fake-TCP（仅 Linux x64/arm64，需要 raw socket 与 iptables/nftables RST 抑制）；`auto`（默认或缺省）在运行时探测成功时于同一端口同时绑定 UDP 与 fake-TCP，否则说明原因并只保留 UDP。显式绑定失败为 `E_TRANSPORT_BIND_FAILED`，平台不支持为 `E_TRANSPORT_UNSUPPORTED`。状态文件写入失败会使 `serve` 停止。参见[服务端](server.md)。

## doctor 与 status

`tsubasa-sharp doctor [--json] [--check] [--profile PATH] [--listen HOST:PORT] [--transport udp|tcp] [--recovery [--data-dir PATH]]` 是**离线、只读**的预检：检查运行时、可执行文件、密码学自检，按需校验配置档案架构或做本地监听绑定预检，并报告载体与 fake-TCP 的能力细节（raw socket/RST 抑制是否可用及原因）。`--check` 以只报告模式适配自动化。`--profile` 不读取密码环境变量。退出码：0 表示所有已执行的检查通过；1 表示已执行的检查失败；2 表示用法错误。

报告中的 `notRun` 列出需要实时环境的检查（`service`、`clock-skew`、`look-site`、`local-handshake`、`listener-health`），`unavailable` 列出当前平台或环境无法执行的检查（`tun`、`route-dns-proxy-residue`、`install-permissions`）；它们**不算通过**。`doctor` 不检查远程服务器、防火墙、时钟偏差、实时系统路由或 DNS。JSON 架构为 `tsubasa-sharp.doctor` v1。`--recovery` 仅在桌面数据目录（或 `--data-dir PATH`）只读检查 TUN 恢复日志与系统代理账本文件是否存在/有效；它不恢复也不验证实时操作系统状态。`E_DOCTOR_RECOVERY_PENDING` 表示有效文件存在，也可能属于正在进行的捕获，应先停止捕获再重试；`E_DOCTOR_RECOVERY_CORRUPT` 与 `E_DOCTOR_RECOVERY_UNREADABLE` 应保留文件并按恢复说明处理。

`status` 的状态 JSON 架构为 `tsubasa-sharp.status` v1，读取的状态文件架构为 `tsubasa-sharp.service-state` v1；`serve` 在监听器绑定后才写 `running`，状态只包含 PID、进程启动时间、监听地址、健康标记与心跳，不包含隧道负载或机密。心跳超过 30 秒（或来自过远的未来超过 5 秒）会报告为陈旧。`status` 只能证明某个进程最近写过状态文件，不能证明客户端可达或转发正常。

## TUN 恢复与日志

`tun` 在修改系统路由与 DNS 前，把原始设置写入恢复日志（默认当前用户本地应用数据 `TsubasaSharp/tunnel-host.journal.json`，`--journal PATH` 可覆盖）。日志 schema 2 保存 IPv6 相关设置，读取 schema 1 时 IPv6 视为关闭。正常停止（包括 `--run-seconds` 到期）会恢复路由、DNS 与代理设置并清理日志；失败时返回 `E_TUN_RESTORE_PENDING` 并保留待恢复记录。

- **TUN 崩溃或未正常恢复后**，不要先删除待恢复日志或手动改写路由。重新运行**同一个** `tun` 命令（同一个配置档案、接口与恢复日志）使宿主进程完成已记录的恢复；恢复后检查 `ip route`/`ip -6 route` 与解析器设置。保留带外访问方式。
- **提权与辅助程序：** 未以管理员/root 运行时 `tun` 会失败，GUI 会提供“以管理员身份重启”（Windows UAC、Linux pkexec；macOS 没有 TUN 主机实现，不提供捕获提权）；操作系统提权提示未在本地验证。缺少 gVisor 辅助程序时返回 `E_TUN_GVISOR_HELPER`，不会静默回退：把辅助程序放到可执行文件旁的 `native/<rid>/`、用 `--gvisor-helper` 或 `TSUBASA_GVISOR_HELPER` 指定，或显式使用 `--netstack managed`。
- **Windows** 需要已有的 Wintun 适配器与兼容的 `wintun.dll`（在应用目录、加载路径或用 `--wintun-dll PATH` 指定），或 `--create-adapter`；**Linux** 需要 `CAP_NET_ADMIN`（或 root）、iproute2、`resolvectl`（默认；`--linux-dns-backend resolvconf` 可改），直连规则还需要 `CAP_NET_RAW`。系统 DNS 指向隧道内接收地址（默认隧道地址 +1）；`--system-dns` 可覆盖，但必须是隧道子网内的可用主机地址。
- **规则被拒绝：** `tun` 只接受域名规则、GEOSITE/仅域名 RULE-SET 与末尾 MATCH；`IP-CIDR`、`IP-CIDR6`、`DST-PORT`、`GEOIP`、`PROCESS-NAME` 与含 `DOMAIN-REGEX` 的 GEOSITE 会被拒绝（`E_TUN_RULES_UNSUPPORTED` / `E_TUN_RULE_DATA_INVALID`）。`DIRECT`（含 `MATCH,DIRECT`）只在平台套接字保护器可用时运行。
- **DNS 与 IPv6：** `--dns` 与 DoH/DoT 不能同时使用；DoH/DoT 校验证书与主机名且没有明文回退。`--ipv6` 需要操作系统 IPv6 路由，默认隧道 IPv6 地址 `fd00:111:222::1`/126；TUN fake-IP 与 `--ipv6` 互斥（`tun` 在 `--ipv6` 下自动关闭 TUN fake-IP）；`--ipv6` 同时配置直接与代理 DNS 层返回真实 A/AAAA 记录，拒绝非 MATCH 的 `PROXY` 规则，非 MATCH 的 `REJECT` 只在 DNS 层生效。
- **移动端崩溃：** Android 通过系统 VPN 机制管理接口，卸载或撤销 VPN 授权会移除它；iOS 通过系统 Network Extension 管理，但发布的 ad-hoc IPA 无法激活扩展。
- **桌面系统代理账本：** 如果系统代理指向失效的本地端口，重新启动 GUI 并打开设置以触发恢复；如果恢复仍未运行，在操作系统网络设置中还原原始代理设置。损坏或来源不明的 `system-proxy-ledger.json` 会被保留，而不是被覆盖。
- **只读查看恢复文件：** `tsubasa-sharp doctor --json --recovery [--data-dir PATH]` 只检查本地恢复日志/代理账本，不修改或恢复它们，也不验证实时路由、DNS 或系统代理。有效文件返回 `E_DOCTOR_RECOVERY_PENDING`（活动会话结束后应消失）；损坏或不可读则分别报告并提示保留文件。
- **证据：** 真实操作系统的路由/DNS 变更与完整 TUN 路径仅在 Windows/Linux 上经过单元与模拟验证；没有完成提权后的端到端运行验证。TUN 使用 fake-TCP 需要把中继地址加入绕过列表，且未做运行时验证。

## 故障排查表

| 症状 | 检查内容 |
| --- | --- |
| `serve` 立即退出或状态 `unknown` | 前台查看标准错误。检查严格 JSON、基线调优（`E_SERVE_PROFILE_UNSUPPORTED`）、载体选择（`E_TRANSPORT_UNSUPPORTED` / `E_TRANSPORT_BIND_FAILED`）、端口权限或冲突、状态文件写入权限 |
| Windows 任务存在但服务端不可达 | 任务在所属用户登录时才启动，必要时 `Start-ScheduledTask`；确认任务动作、配置路径与可执行文件存在；放行 UDP（以及启用 fake-TCP 时的 TCP） |
| Linux 单元已停止或被禁用 | `systemctl status tsubasa-sharp.service`，`systemctl cat` 与 journal；手动 `install.sh` 不会启用单元，请按[服务端](server.md)启用 |
| 客户端启动但没有流量 | 两端密码与混淆设置一致；从外部验证公布的地址与端口；放行 UDP，若使用 fake-TCP 还要放行 TCP。`doctor` 无法测试这些 |
| 浏览器或应用不走隧道 | 确认 GUI 捕获方式：TUN 捕获整个系统（需要权限与 Wintun，macOS 无 TUN）；系统代理只影响遵守系统代理的应用，QUIC/HTTP3 或有独立代理设置的应用可能绕过。捕获方式与 TUN 选项只能在未连接时修改，保存后下次启动生效 |
| TUN 启动失败 | 是否以管理员/root 运行；Windows 是否有 Wintun；Linux 是否有 iproute2 与 resolvectl；gVisor 辅助程序是否存在；规则是否被拒绝或缺少套接字保护器；`--dns` 是否与 DoH/DoT 混用；`--ipv6` 是否需要系统 IPv6 路由 |
| 本地连接被拒绝或端口被占用 | `socks5` 默认监听 `127.0.0.1:1080`；用 `--listen` 指定其它端口（端口 0 由系统分配，实际地址见 `--control` 的 `ready` 事件）。监听器没有身份验证，请保持在回环 |
| 代理能连但目标超时或失败 | `socks5` 只转发 TCP（SOCKS5 `CONNECT` 与 HTTP 代理模式，不支持 `BIND`、`UDP ASSOCIATE` 或 keep-alive）；域名由中继解析。TUN 的 UDP 通过经认证的中继数据报扩展，未协商时该流故障关闭；检查中继 DNS 与目标本身 |
| 代理忽略 FEC/HARQ/重排设置 | `socks5` 流路径不使用外层 FEC/HARQ/重排，会警告并忽略配置档案中的这些字段；它们只作用于直连 `client`/`server` UDP 隧道，`serve` 只接受基线中继调优 |
| 客户端报密码缺失 | 客户端只读取配置档案指定的环境变量（默认 `TSUBASA_PASSWORD`）或显式 `--password`，不会回退到默认变量。请在进程所在环境导出；`profile import` 不保存密码 |
| `fake-tcp` 不可用 | 只支持 Linux x64/arm64，需要 raw socket 与 RST 抑制权限；其它平台或 IPv6 端点保持 UDP（`auto`）或返回 `PlatformNotSupportedException`/`E_TRANSPORT_UNSUPPORTED`（显式要求）。`doctor --json` 说明探测结果；连接建立后不会在载体间迁移 |
| CLI `update check` 失败 | CLI 没有内置更新源 URL：传入 `--feed` 或设置 `TSUBASA_UPDATE_FEED`，必须是 HTTPS。未提供信任选项时使用内置演示公钥；自定义密钥须同时提供 `--public-key FILE --key-id ID`（或成对的环境变量）。`update download` 只暂存校验过的文件，不安装。桌面设置默认使用最新官方已签名更新源与内置演示信任库；可用 `TSUBASA_UPDATE_FEED`/`TSUBASA_UPDATE_CHANNEL` 覆盖默认更新源与通道，非 `stable` 通道必须显式提供更新源 URL，其错误只显示本地化固定文本，不包含更新源内容；验证并暂存后显示归档本机路径与打开所在文件夹操作 |
| Linux `upgrade` 被拒绝 | 在 `/etc/tsubasa-sharp/release-public.pem` 或 `--public-key` 提供受信任的 ECDSA P-256 公钥与匹配的 `--key-id`；清单须为更新的 SemVer 且产物哈希匹配。被中断时先 `rollout status`，再用 `rollout recover`，不要删除状态 |
| 卸载后仍有残留数据 | 见下文；配置、分享导出文件、恢复日志与暂存更新不会自动清除 |

## 已知限制与常见问题

**如何升级与回滚？** Linux 服务端使用签名流程：`upgrade --manifest <manifest> --artifact-dir <dir>` 用公钥校验 ECDSA P-256 清单、解包前检查产物摘要、要求更新的 SemVer、切换版本、重启 systemd 并做健康检查，失败自动回滚；`rollback` 使用保留的上一版本；`rollout recover` 重试被中断的日志；`rollout bootstrap` 从已安装负载初始化空的 rollout 根（不下载、不校验签名，拒绝覆盖已有状态）。Windows/macOS 服务端、桌面、移动端与 CLI 都没有自动安装衔接。桌面**设置 → 更新**可检查官方已签名更新源（或环境变量覆盖的更新源），并把经校验的桌面归档暂存；它不会安装或启动归档，也没有自定义信任公钥输入。仍请下载、校验并手动替换或重装较新的归档，并自行备份 `/etc/tsubasa-sharp` 与配置档案。

**如何卸载与清理？** Linux 服务端运行 `sudo /usr/local/lib/tsubasa-sharp/uninstall.sh`（停止并禁用单元，默认保留 `/etc/tsubasa-sharp`；`--purge` 移除默认配置目录；永远不会删除 `/var/lib/tsubasa-sharp/rollout`）。Windows 服务端运行归档中的 `uninstall-server.ps1` 移除按用户计划任务与文件。桌面应用使用其安装包的卸载脚本（`uninstall.ps1`、`uninstall.sh` 或 `uninstall.zsh`）。桌面卸载通常保留本地数据：配置档案与 `capture.json` 在本地应用数据 `TsubasaSharp` 下；仅在确认代理不再指向本应用后移除 `system-proxy-ledger.json`；待恢复的 `tunnel-host.journal.json` 必须在路由/DNS 恢复之后才可删除。Android 卸载会移除应用数据与 VPN 授权。卸载不会吊销分享 URI 中的凭据：请重新生成服务端密码并更新合法客户端。

**有 Windows 服务吗？** 没有。Windows 服务端是登录时启动的按用户计划任务，不是 Windows SCM 服务。Linux 是 systemd 服务。macOS 只有 CLI 归档。

**桌面 GUI 支持 TUN 吗？** 在 Windows 与 Linux 上支持，且需要管理员/root 权限。那里全新安装默认捕获方式为 TUN（需要 Wintun 于 Windows），可在设置改为系统代理或无。GUI 提供受管 netstack、IPv6、规则文件，以及 DNS 协议（UDP、DoH 或 DoT）及对应的端点、可选引导 IPv4 地址和可选 TLS 服务器名；这些选项在保存时持久化并在下次启动/重启时生效，当前启用的加密 DNS 设置无效时保存会被拒绝。明文 TCP DNS、自定义 DoT 端口、规则清单加载与其它高级 CLI 标志仅在 CLI 提供。macOS 没有 TUN 宿主实现：全新安装默认系统代理，设置页隐藏 TUN 选项并给出说明，旧的 TUN 存储值会归一化为系统代理。

**本地代理支持 UDP 吗？** 本地混合监听器只支持 TCP 的 SOCKS5 `CONNECT` 与有限的 HTTP 代理模式；UDP 只能通过中继的经认证数据报扩展供 TUN 使用。

**可以导入 Clash/Mihomo/sing-box 订阅吗？** 不能。Tsubasa-Sharp 使用自己的严格配置档案与分享 URI。`tun --rules` 只接受域名规则子集；`--rule-manifest` 只读取本地哈希校验的数据包。

**Android 与 iOS 可以直接当 VPN 用吗？** Android APK 包含真实的 `VpnService` 隧道引擎并会在启动时请求 VPN 授权，但未在实体硬件上验证，需自行在设备上确认。iOS 含 Network Extension packet-tunnel 扩展，但随发布的 ad-hoc IPA 无法在零售设备上激活它；需用付费 Apple Developer 团队重新签名应用与扩展后才能使用，否则仅能管理配置档案。两者都不通过应用商店分发。

**忘了服务端密码怎么办？** 它是 `server.json` 中的 `password` 字段，作为服务器所有者可以读取；客户端配置档案不含密码。若密码泄漏，用 `setup server --force` 重新生成配置并重启服务端，再更新所有客户端配置档案。

**会记录日志或回传数据吗？** 没有内置遥测或云同步。服务端可观察目标地址、它解析的 DNS 名、时序与流量体积，详见[安全与隐私](security.md)。

**完整兼容性列表在哪里？** 参见[协议](protocol.md#upstream-compatibility)与[客户端](client.md)。只有基础 v2 UDP 数据报会话可与固定版本上游互通；fake-TCP、TSMS/1、多路径等不在上游互通范围内。

**为什么 Android/iOS 没有 IPv6 隧道？** 移动端引擎按 IPv4 故障关闭实现；iOS 扩展虽请求 `NEIPv6` 路由但禁用 IPv6。TUN IPv6（`--ipv6`）只在 Windows 与 Linux 的 `tun` 上提供。
