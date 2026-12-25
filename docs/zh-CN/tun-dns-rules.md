# TUN、DNS 与分流规则：CLI 入口与边界

> 最后更新：2026-12-25 · 基线 `ae7c4c0` · 状态：Linux 隔离 netns 已有一次真实提权 TUN 正常生命周期实跑；仍未通过完整 G12/G13，CLI 规则仍窄，DoH/DoT 与更广规则桥未接 TUN，桌面无 TUN UI

**简体中文** · [English](../en/tun-dns-rules.md)

## 它是什么，实跑证明了什么

`tun --profile PATH` 是已提交的前台提权 IPv4 TUN 命令，由 `TunnelHost`/`Tun.Runtime`、TUN 设备适配器、TcpStack 终结适配器、Routing、DNS 策略桥和 VpnHood/IP 包管线支撑。它接管 OS 路由、接口 DNS 与恢复日志；不是桌面 UI 功能，也不是一键 VPN。

**已执行的唯一实跑**（[完整证据](../dev/evidence/live-tun-relay-2026-12-25-zh.md)）：`34ae414` 二进制在 Ubuntu 24.04.5、kernel 7.0.0-1013-oracle、root + veth 网络命名空间 + 隔离 `/etc` 中运行 75 秒。

- TUN 启动前到目标 TCP 超时（curl exit 28）；启动后 `0.0.0.0/1`、`128.0.0.0/1` 半默认路由和 `10.111.222.0/30` 生效，`/etc/resolv.conf` 指向 TUN 下行 `10.111.222.2`。
- 字面 IPv4 HTTP marker 成功；`example.org`、`example.net` 经 fake-IP 与 relay 返回 HTTP 200；`DOMAIN-SUFFIX,example.com,REJECT` 使 DNS 解析失败（curl exit 6）；经真实 TUN 的认证代理 UDP echo 返回正确载荷。
- 75 秒后退出 0；网卡、journal 清除，`/etc/resolv.conf` 恢复到 `127.0.0.53`。

这是一次 Linux 正常生命周期与部分数据路径的证据，**不是**完整 G12/G13：没有抓包泄漏验收、崩溃/断网反复恢复、并发/长稳、Windows Wintun/macOS/Android 实跑、IPv6/ICMP、TUN 性能/CPU/RSS 或 Android UDP 基线。不要据此声称系统 DNS 已全面防泄漏或 TUN 已可供日常使用。

## 命令与平台前提

```text
tun --profile PATH [--password PW] [--rules PATH] [--dns IP[,IP]] [--relay-ip IP]
    [--interface NAME] [--mtu N] [--journal PATH] [--wintun-dll PATH] [--create-adapter]
    [--linux-dns-backend resolvectl|resolvconf] [--system-dns IP[,IP]] [--run-seconds N]
```

- `--profile PATH` 使用严格客户端档案 v1 的服务器主机/端口、密码环境变量名与混淆前缀；`--password`/`--obfs`/`--obfs-prefix` 可覆盖。FEC/HARQ/reorder 在此流式 TUN 路径被忽略并警告。
- `--relay-ip` 同时用于 relay 连接和绕过路由；省略时在改路由前解析 profile 主机的 IPv4。`--interface` 默认 `tsubasa0`，`--mtu` 默认 `1400`（`576..65535`）。
- `--journal PATH` 覆盖 `LocalApplicationData/TsubasaSharp/tunnel-host.journal.json`。Windows 需已有 Wintun 适配器或 `--create-adapter`，`wintun.dll` 位于应用目录或由 `--wintun-dll` 指定，仓库不分发该 DLL。
- `--run-seconds N` 取 `1..86400`，把超时取消接到干净停止，用于自动化验证；省略时运行到 Ctrl+C。
- Linux 需要 root（或相应 capability）、`/dev/net/tun`、`CAP_NET_ADMIN`、iproute2 以及所选 DNS 后端所需工具；使用 `SO_BINDTODEVICE` 的直连保护还需要 `CAP_NET_RAW`。
- 退出码：0 干净停止，1 失败/恢复仍 pending，2 用法错误。help 错误码含 `E_TUN_RULES_UNREADABLE`、`E_TUN_RULES_INVALID`、`E_TUN_RULES_UNSUPPORTED`、`E_TUN_RELAY_ADDRESS`、`E_TUN_RUN_FAILED`、`E_TUN_STOP_FAILED`、`E_TUN_RESTORE_PENDING` 等；启动前拒绝优先于改路由。

## 接受的规则子集

`--rules PATH` 最多读取 1 MiB。默认规则是 `GROUP g type=manual nodes=relay selected=relay` 加 `RULE MATCH,PROXY(g)`。当前 CLI 只接受 `GROUP`、带 PROXY/REJECT 的 `DOMAIN`/`DOMAIN-SUFFIX`（末尾 `MATCH,PROXY(group)`/`MATCH,REJECT`/`MATCH,DIRECT`）；其他规则类型或无法表示的策略在启动前拒绝。

```text
GROUP g type=manual nodes=relay selected=relay
RULE DOMAIN-SUFFIX,example.com,REJECT
RULE MATCH,PROXY(g)
```

- **PROXY/REJECT：** 域名 PROXY 通过 relay 转发；域名 REJECT 在 DNS 策略处拒绝。默认 fake-IP 范围 `198.18.0.0/16` 的设计用于让代理域名经 relay 解析，不能当作真实目标 IP。
- **末尾 `MATCH,DIRECT`：** 仅在平台能构造被捕获上游的直连 socket 保护时接受：Linux `SO_BINDTODEVICE`，Windows `IP_UNICAST_IF`/`IPV6_UNICAST_IF` 加绑定上游本地地址；平台无法提供时启动前拒绝。使用 `MATCH,DIRECT` 时，未匹配名字的解析器默认走直连真实 IP DNS（不经 fake-IP），TCP/UDP 直连必须使用受保护 socket。
- **域相关 DIRECT 仍拒绝：** 非 MATCH 的 `DIRECT` 规则一律拒绝，以免域名相关直连未被 DNS 桥/流路由器完整表达时出现绕过或回环。看到 help 里的 DIRECT 不表示任意 DIRECT 可用。
- **库与 CLI 的差距：** `Rules`/`Routing` 的 DNS 策略桥已扩展到 DOMAIN 关键字/正则、GeoSite、RuleSet 的域名条目，IP/CIDR/端口/GeoIP/process 等非域名条件在首个缺口停止并显式报告；CLI TUN 没有接这些完整规则，不会把未翻译规则当支持。

## DNS 接管与恢复

- `--dns IP[,IP]` 接受 1–4 个 IPv4 上游，默认 `1.1.1.1,9.9.9.9`；这些直连上游会得到绕过路由，避免解析回环进入 TUN。
- OS DNS 汇点默认是隧道对端 `TunnelAddress + 1`，普通应用 DNS 查询被路由进入 TUN，由 `DnsResolver`/策略桥处理 fake-IP 与域名规则。`--system-dns IP[,IP]` 可覆盖 OS 汇点，但必须是可用的隧道子网内主机，且不能等于隧道地址、上游解析器或 relay 绕过地址；否则启动前拒绝。
- `--linux-dns-backend resolvectl` 是默认，使用每链路 systemd-resolved；`resolvconf` 仅 Linux，会原子写入 `/etc/resolv.conf` 的隧道汇点并在 journal 记录之前的目标/文件内容，退出时精确恢复。隔离 netns 实跑用的是该 `resolvconf` 后端（其 systemd-resolved 不感知 netns）；这不等于已在普通 Linux 桌面或 Windows/macOS 验证。
- DNS 数据面仍以 IPv4/UDP 和代理解析器接口为主，无 IPv6 或完整 DNS 泄漏防护。应用可忽略系统 DNS、使用自有 DoH/DoT 或走其他路径。没有系统级 53 端口代理/守护进程。

## 代理 UDP 与 DoH/DoT 的当前边界

- **代理 UDP 已上线：** relay/socks5 认证握手能力为 `0x108`（流 `0x8` + UDP 扩展 `0x100`）。TUN 的 `UdpNat` 把关联 UDP flow 交给 `RelayProxyUdpTransport`，经 relay 数据报协议转发。每个 flow 的目标由 relay 固定校验；best effort、不重传/不保序、有界队列记录丢弃；单个 relay 无自动重连；relay 不协商或拒绝时该 flow 失败关闭，绝不回退直连。NAT 空闲淘汰不会关闭自建 TCP relay flow。
- 实跑中认证代理 UDP echo 返回正确载荷；库级与 Linux TUN 单次实测通过，未在公网、Windows/macOS/Android 验证。ICMP 和其他非 TCP/UDP 协议不转发。
- **DoH/DoT 仅是库级：** `DnsTls`、`DnsTransportFactory` 等实现了 DoT/DoH 传输与工厂，并有回环/单元测试，但**未接入 TUN 上游选择、`--dns`、桌面 UI 或在线 TUN 验证**。不能从库存在推断系统 DNS 已加密或 CLI TUN 会使用 DoH/DoT。
- **内置规则数据：** `data/rule-data`（约 4.1 MB）含 v2fly GeoSite 115745 条（MIT）、MetaCubeX GeoIP-lite 15642 条、广告/私有域/CN IP/私有 IP RuleSet，附来源/许可证与 SHA-256 manifest；衍生物按 GPL-3.0-only。`RuleDataLoader.LoadBundle("data/rule-data/manifest.json")` 校验路径/哈希/条数，可在库层合并内置数据；运行时不下载。它是给库/未来的规则产品件用的随仓库数据，不是 CLI TUN 已加载全部规则。

## 尚未完成

- UI 的 TUN 捕获、规则/DNS 编辑器、DNS 后端选择与上游配置；Android 生产引擎工厂与真机验收。
- 完整非域名规则、进程路由、GeoIP 产品化、DoH/DoT 接线到 TUN、IPv6、ICMP、系统 53 接管。
- 泄漏抓包、崩溃/断网恢复矩阵、跨平台 TUN 实跑、长稳与性能（G12/G13/G14 均未通过）。
- 安全地试验前请先读[安全与隐私](security-privacy.md)、[卸载与恢复](uninstall-recovery.md)与 [CLI 参考](cli.md)；只在授权、可丢弃、接口干净的环境运行。

---

[简体中文](tun-dns-rules.md) · [English](../en/tun-dns-rules.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [进度证据](../dev/evidence/plan-progress-2026-12-25-zh.md) · [真实 TUN 实跑证据](../dev/evidence/live-tun-relay-2026-12-25-zh.md)
