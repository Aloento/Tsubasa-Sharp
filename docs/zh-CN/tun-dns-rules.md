# TUN、DNS 与分流规则：CLI 入口与边界

> 最后更新：2026-12-25 · 基线 `c2a23b1` · 状态：已有前台提权 `tun` CLI，组合真实主机/数据面库；**本检出尚未实跑真实 TUN**，桌面无 TUN UI，IPv4/规则/DNS 限制仍在

**简体中文** · [English](../en/tun-dns-rules.md)

## 结论

CLI 现已有已提交的 `tun --profile PATH` 命令（`2f41ed0`），由 `TunnelHost`、`Tun.Runtime`、TUN 设备适配器、TcpStack 终结适配器、Routing 与 DNS 策略桥支撑。它是**前台、提权的 IPv4 TUN 会话**，不是后台 VPN 服务，也未接入桌面 UI（UI 的捕获模式没有可用的 TUN 路径）。真实 OS 路由/DNS 变更与恢复只经假/注入的平台与进程接缝测试。本检出**尚未在 Windows Wintun 或 Linux `/dev/net/tun` 上启动真实特权 TUN**。不要期待成品，也不要在主要网络上尝试。

前端已提交测试只覆盖 help、参数校验、组合与错误守卫，不启动真实 TUN。`TunnelHost` 测试使用假设备/平台/进程运行器；真实 Windows/Linux 网络与权限行为仍未验证。G12（真实 TUN/DNS/规则/系统代理整合）与 G13（TUN 性能）均未通过。

## `tun` 命令

```text
tsubasa-sharp tun --profile PATH [--password PW] [--rules PATH] [--dns IP[,IP]] [--relay-ip IP]
    [--interface NAME] [--mtu N] [--journal PATH] [--wintun-dll PATH] [--create-adapter]
```

仅在授权、可丢弃的主机上，用管理员/root 权限在**前台终端**运行。需要 version-1 客户端 profile；`--password` 覆盖 profile 的密码环境变量，且永不打印，但值会出现在进程参数/进程列表中；优先用环境变量。它忽略 profile 的 FEC/HARQ/reorder，因为走 TCP relay 流而非 UDP FEC 数据面；profile 提供服务器主机/端口、密码环境变量名和混淆前缀。选项语法与退出码见 [CLI 参考](cli.md)。

默认值：接口 `tsubasa0`、MTU `1400`（576–65535）、DNS 服务器 `1.1.1.1,9.9.9.9`（help 称之为直连规则 DNS 服务器；当前 CLI 拒绝 DIRECT 规则），默认规则为 `GROUP g type=manual nodes=relay selected=relay` 加 `RULE MATCH,PROXY(g)`。`--relay-ip` 是用于 relay 连接及其绕过路由的 IPv4 地址；省略时在改路由前从 profile 服务器解析一次。`--dns` 接受 1–4 个以逗号/空格分隔的 IPv4 地址。日志默认位于 `LocalApplicationData/TsubasaSharp/tunnel-host.journal.json`；`--journal PATH` 可覆盖。

退出码：**0** 干净停止，**1** 操作失败（或恢复仍 pending），**2** 用法错误。help 列出的稳定错误码包括 `E_TUN_RULES_UNREADABLE`、`E_TUN_RULES_INVALID`、`E_TUN_RULES_UNSUPPORTED`、`E_TUN_RELAY_ADDRESS`、`E_TUN_RUN_FAILED`、`E_TUN_STOP_FAILED`、`E_TUN_RESTORE_PENDING`（无效的组合主机选项可能表现为 `E_TUN_OPTIONS_INVALID`）。非零错误不表示 OS 状态干净：检查 pending-restore/日志状态。

## 可接受规则与 fail-closed 边界

`--rules PATH` 最多读入 1 MiB 规则文本。DNS 策略桥刻意很窄，当前命令仅接受：

- `GROUP` 行（例如选择 relay 的默认 manual 组）；
- 带 PROXY 或 REJECT 动作的 `DOMAIN` / `DOMAIN-SUFFIX` 规则；
- 末尾 `MATCH,PROXY(group)` 或 `MATCH,REJECT` 兜底。

每条 DIRECT 规则（包括动作为 DIRECT 的 DOMAIN/DOMAIN-SUFFIX）、其他规则类型、缺失/失败的末尾兜底、非法语法或不可读/超限文件，都会在隧道启动**之前**被拒绝（`E_TUN_RULES_*`；DIRECT 与不支持形式使用 `E_TUN_RULES_UNSUPPORTED`）。当前没有套接字保护或绑定接口的直连旁路，直连可能回环进 TUN，因此不接受任何直连规则。这个守卫让每个 DNS 答案都经 fake-IP 与代理策略 fail-closed：代理名称得到 fake-IP 地址，末尾兜底不能让未匹配流量静默直连。它不是 Rules 库的全部面：没有 IP/进程/端口/GeoIP/GeoSite/RuleSet 路由、远程数据集下载、规则集 UI 或规则命中诊断。[PLAN](../PLAN.md) 的目标设计尚未实现。

## DNS 行为与边界

- `--dns` 指定配置给 TUN 主机的上游 DNS 服务器（help 称其为直连规则 DNS 服务器）。当前 CLI 拒绝所有 DIRECT 规则，因此已接受的 CLI 规则不会走直连判定：DOMAIN/DOMAIN-SUFFIX 的 PROXY 条目得到 fake-IP 地址（分配器 `198.18.0.0/16`），relay 为其流连接解析真实名称，其余由 REJECT 或末尾兜底处理。
- TUN 主机会设置 OS 接口 DNS，并在 TUN 数据面内用 `DnsResolver`/策略适配器捕获 DNS 包。不存在独立的系统范围 DNS 代理或系统 53 端口守护进程。DoH/DoT 传输只作为离线库接口存在，**没有**接入该 TUN 路径；没有真实 TLS DNS 测试，也不宣称系统 DNS 已加密。
- 该架构不是完整的 DNS 泄漏防护产品。IPv6 不管理；应用可使用自己的 DNS、绕过规则或直接用 DoH/DoT；代理 UDP 缺失。没有泄漏测试或真实 OS 残留测试被执行。不要把它作为唯一的泄漏防护。

## OS 所有权与前置条件

桌面主机层（`TunnelHost`）把 `TunDataPlane` 与捕获、应用、恢复 OS 状态的平台适配器组合。两个适配器都要求目标接口**干净**（没有既有 IPv4 地址/路由/DNS）以及带网关的显式上游 IPv4 默认路由；不满足就 fail-closed，而不是沿用已有接口配置。

| 平台 | 要求与行为 | 尚未在此验证 |
|---|---|---|
| Linux | root 或 `CAP_NET_ADMIN`；`/dev/net/tun`；iproute2（`ip -j`）；由 systemd-resolved 支撑的 `resolvectl`；接口可见于 `/sys/class/net`。捕获接口/路由/DNS 状态，应用 MTU/地址、绕过 `/32` 与两条半默认路由、经 resolvectl 设 DNS/路由域；只恢复自己的变更 | 真实 Linux 网络命名空间/OS 实跑、崩溃恢复、驱动/权限、泄漏/fail-closed 行为 |
| Windows | 提权进程；Wintun 适配器（已有适配器或 `--create-adapter`）；`wintun.dll` 位于应用目录或 `--wintun-dll PATH`（不随仓库分发）；PowerShell 5.1 NetTCPIP/NetAdapter/DnsClient。捕获 DHCP/MTU/路由/DNS，禁用 DHCP，应用地址/MTU/DNS/绕过/`/1` 路由；恢复捕获状态 | 真实提权 PowerShell、真实 Wintun 驱动/网络、实机路由/DNS、性能/失败恢复 |

只管理 IPv4 接口地址/路由/DNS。防火墙/NAT 规则、IPv6、可覆盖 `/1` 的既有更具体路由，以及没有显式默认路由/网关的环境不在此主机层范围内。主机要求干净接口，拒绝多路径/缺默认路由。外部改路由或应用直接绑定其他出口仍可使流量绕过接口。

## 数据面与限制

- **TCP：** TUN 包走 `Tun.Runtime`/`TcpStack`（VpnHood TcpStack 适配器），经认证 TSMS/1 流送到 `relay`。`relay` 解析域名并打开目标 TCP。它是自研临时流复用器，不与上游 streams 线兼容。
- **UDP/ICMP：** TUN 命令只转发 TCP。为避免直连旁路回环进 TUN，所有 DIRECT 规则都被拒绝；relay 代理 UDP 尚未实现。此 CLI 预览中 UDP 与 ICMP 不可用，失败时 fail-closed，不会静默改直连。
- **ICMP/其他协议、IPv6、完整非域名规则、DoH/DoT 产品路径、多载体、自动载体选择、拥塞/性能验证：** 缺失或未接线。
- 没有真正的 TCP/TLS 低速兜底；relay 路径被阻断或不可用，此预览不是通用绕过工具。

## 生命周期、日志与恢复

`tun` 启动 `TunnelHost`，等待数据面运行，在 Ctrl+C 时停止。打开/变更设备之前，`TunnelHost` 先获取独占日志锁并自动恢复过期日志。它捕获只读 OS 状态，在第一次 OS 变更**之前**写原子且 fsync 的日志，应用状态，之后才启动数据面。正常停止时先停数据面，恢复路由/DNS，只有确认恢复后才删除日志并释放设备。

- 捕获失败时不触及 OS 状态。捕获后任何失败/取消都会尝试回滚；若无法确认恢复，主机保持 `Blocked`/pending-restore，为之后 `StartAsync`/`RecoverAsync` 重试保留日志。CLI 报 `E_TUN_RESTORE_PENDING` 或 `E_TUN_STOP_FAILED`。
- 若进程崩溃或被杀，OS 状态可能保持已应用，直到之后的同一日志主机启动，或库调用 `TunnelHost.RecoverAsync`。没有后台看门狗/守护进程，若无人重新运行 `tun` 也没有自动崩溃清理。
- 日志（`tsubasa.tunnel-host.journal` v1）上限 1 MiB，保存请求和平台拥有的接口/路由元数据。它有意不保存规则文本、密码、包 payload 或 relay 密钥。损坏或活跃锁会 fail-closed，不会被静默丢弃。**不要删除 pending 日志**；除非你知道如何恢复原状态，否则不要手改路由/DNS。见[卸载与恢复](uninstall-recovery.md)。
- 日志是单会话；不要让并行主机共用同一路径。`--password` 可能出现在进程参数中，优先用 profile 的环境变量。`TunnelHost` 日志只写固定元数据，不写原始规则文本/包/子进程输出。

## 现在能做什么、不能做什么

你可以查看 `tun --help`，研究库/CLI 源码并运行非特权单元测试。在授权的测试主机上，有经验的运维可以启动该前台命令——但**本检出没有成功的真实 TUN 证据**，不适合保护主力机器或敏感流量。桌面 Settings 仍没有 TUN/DNS/规则控制，Android 没有注册的生产引擎，也没有无泄漏 DNS/规则或 G12/G13 验收。

若应用能显式配代理，请用[本地混合代理](proxy-modes.md)。不要靠脚本手改路由/DNS 来模仿产品：本仓库没有针对任意 OS 改动的已验收恢复流程。完整设备/DNS/规则接线与验证仍在[已知限制](limitations-roadmap.md)的路线中。

---

[简体中文](tun-dns-rules.md) · [English](../en/tun-dns-rules.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [2026-12-25 进度证据](../dev/evidence/plan-progress-2026-12-25-zh.md)
