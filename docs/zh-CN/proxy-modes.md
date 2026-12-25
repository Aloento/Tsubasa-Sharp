# 代理模式与限制

> 最后更新：2026-12-25 · 基线 `ae7c4c0` · 状态：实验性本地混合代理与提权 TUN CLI；显式系统代理捕获只有选择性 Windows 验证；Linux TUN 已有一次隔离实跑，仍不是通用 VPN

**简体中文** · [English](../en/proxy-modes.md)

## 模式一览

| 模式 | 当前状态 | 流量范围 | 关键限制 |
|---|---|---|---|
| 本地混合代理 `socks5` | 可用预览：同一回环 TCP 端口提供无认证 SOCKS5 CONNECT 与有限 HTTP 代理 | 支持 SOCKS5/HTTP 代理的 TCP 应用（TLS 经 CONNECT） | 本地监听器不收 UDP，不支持 SOCKS5 UDP ASSOCIATE、BIND 或完整 HTTP 代理；只绑定回环，没有客户端认证 |
| `relay`/`socks5` 到出口 | 认证 v2 会话协商能力 `0x108`：流 `0x8` + UDP 数据报扩展 `0x100` | 代理流到目标 TCP；与 TUN 配合时经认证 relay 转发 UDP 数据报 | TSMS/1 是自有临时协议，不与上游 streams 线兼容；单 relay；UDP 不重传/不保序 |
| 提权 TUN（`tun --profile`） | 前台 CLI；Linux 隔离 netns 一次正常生命周期实跑；未接 UI | 受窄规则约束的 IPv4 TUN；TCP 与代理 UDP；末尾 `MATCH,DIRECT` 仅在平台 socket 保护存在时可用 | 无 IPv6、ICMP、完整非域名规则或 TUN DoH/DoT；Windows Wintun/macOS/Android 未实跑；无泄漏/崩溃恢复验收 |
| `client`/`server` v2 UDP | 已有库/CLI 数据报转发与 FEC/HARQ/reorder/obfs 选项 | 一个应用 UDP 对端到单一 `--upstream` 的 v2 UDP 会话 | 不是 TCP 代理或本地 SOCKS/HTTP；不捕获系统流量；能力位 `0`，无 PQ |
| 桌面系统代理捕获 | 显式开关；Windows WinINet 支持 HTTP 与 HTTPS 角色；选择性 Windows 回环 HTTP 测试通过 | 遵循 OS 系统代理的应用 | 无 Linux/macOS 实机验证、浏览器/HTTPS E2E 或 kill switch；不覆盖不遵循代理的应用或 DNS |

## 本地 SOCKS5 + HTTP 混合代理

`socks5` 绑定一个无认证的本地 TCP 端口，以首字节区分 SOCKS5（`0x05`）和 ASCII HTTP 方法。它通过 UDP 上的认证 relay 会话建立流，不直接访问目标。

- SOCKS5 只支持 CONNECT（IPv4、IPv6 或域名），拒绝 BIND 与 UDP ASSOCIATE。HTTP 支持 `CONNECT host:port` 以及单条 absolute-form 明文 HTTP/1.x 请求，自动改写为 origin-form、补 `Host`、移除逐跳代理头并加 `Connection: close`。
- 纯 HTTP 每条连接只处理一条请求，无 keep-alive、响应重分帧或协议升级。请求头上限 32 KiB；畸形/超限 400，方法不支持 405，头超时 408，连接器失败 502/504。TLS 请用 `CONNECT`。
- 目标域名由 relay 侧解析；流路径的域名拨号已采用 Happy Eyeballs（IPv4 优先、250 ms 交错、首连成功），避免不可达 IPv6 长阻塞。
- 本地端口没有任何客户端认证，只应绑定回环地址。使用 `--profile` 时读取严格 v1 档案的主机、端口、密码环境变量和混淆前缀，忽略 FEC/HARQ/reorder 并警告。

代理 UDP 的边界：relay/socks5 线握手能力为 `0x108`，其中 UDP 是认证的附加数据报扩展，不是让本地混合监听器支持 UDP ASSOCIATE。UDP 只用于 TUN 数据面到 relay 的关联 flow：每个 flow 的目标由 relay 固定校验，best effort、不重传/不保序，有界队列并记录丢弃计数；单一 relay 不自动重连；relay 不协商该扩展或拒绝目标时该 flow 失败关闭，绝不回退直连。NAT 空闲淘汰不会关闭自建 TCP relay flow。

## 提权 TUN CLI

`tun --profile PATH` 是前台提权 IPv4 TUN 入口，使用 `TunnelHost`/`Tun.Runtime` 创建接口、半默认路由、DNS 接管与恢复日志；默认规则是 `GROUP g type=manual nodes=relay selected=relay` 加 `RULE MATCH,PROXY(g)`。规则与 DNS 细节见 [TUN、DNS 与分流规则](tun-dns-rules.md)。

- 接受 `GROUP`、`DOMAIN`/`DOMAIN-SUFFIX` 的 PROXY/REJECT 和末尾 MATCH。末尾 `MATCH,DIRECT` 只在平台能构造直连 socket 保护时接受（Linux `SO_BINDTODEVICE`；Windows `IP_UNICAST_IF`/`IPV6_UNICAST_IF` + 绑定上游）；否则启动前拒绝。非 MATCH 的域相关 DIRECT 仍拒绝。
- TCP 与经认证 relay 的代理 UDP 已接通；不转发 ICMP，不管理 IPv6。DoH/DoT 与更广规则桥是库级实现，未接 CLI/UI 的 TUN 上游或规则选择。
- Linux 隔离 netns 实跑观察到：TUN 前直连目标超时；启动后半默认路由与 `/etc/resolv.conf -> 10.111.222.2`；字面 IPv4 HTTP marker、`example.org`/`example.net` 经 fake-IP+relay 得 HTTP 200，`example.com` 的 `DOMAIN-SUFFIX REJECT` 令 DNS 失败（curl exit 6），代理 UDP echo 通过；75 秒后退出 0，网卡/journal 清除，DNS 恢复。它只证明一次 Linux 正常生命周期，不是完整 G12/G13；没有抓包泄漏、崩溃恢复、长稳、Windows Wintun/macOS/Android 或性能结果。
- 不要把它当通用 VPN；在可丢弃、授权且接口干净的主机上测试。TUN 未接入桌面 UI。

## 系统代理、`client`/`server` 与边界

- 桌面系统代理是显式捕获模式，不会在 `EngineReady` 时自动开启。Windows WinINet 只设置 HTTP/HTTPS 同端点，不报告也不支持 SOCKS5 角色；macOS/GNOME 后端只报告其可编程角色。恢复账本与手工恢复见[卸载和恢复](uninstall-recovery.md)。
- `client`/`server` 是 v2 UDP 数据报转发器：每个应用对端对应一个到单一 `--upstream` 的会话。它们不提供本地代理协议或 OS 路由捕获。
- 没有系统级 kill switch、防火墙自动修改、IPv6 接管或完整 DNS 泄漏防护。代理模式只覆盖显式配置的应用；TUN 只覆盖 OS 路由到其接口的 IPv4 流量；其他网络路径的应用仍可直连。
- 没有已交付的自动载体切换；FakeTcp/Carrier 未接入真实产品数据面。选择 TUN、系统代理或本地代理前先读[已知限制](limitations-roadmap.md)。

---

[简体中文](proxy-modes.md) · [English](../en/proxy-modes.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [进度证据](../dev/evidence/plan-progress-2026-12-25-zh.md) · [真实 TUN 实跑证据](../dev/evidence/live-tun-relay-2026-12-25-zh.md)
