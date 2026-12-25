# 代理模式与限制

> 最后更新：2026-12-25 · 状态：本地 SOCKS5/HTTP 混合代理为实验预览；系统代理未实机验收；TUN 未实现为产品能力

**简体中文** · [English](../en/proxy-modes.md)

## 当前有哪些模式

| 模式 | 今天的状态 | 流量范围 | 关键限制 |
|---|---|---|---|
| 本地混合代理（`socks5` 命令） | 命令存在并服务 SOCKS5 + HTTP；`2956168` 接入 CLI，开发预览，桌面 UI 经它启动会话 | 只有显式配置使用该本地端点的 TCP 应用 | SOCKS5 仅无认证 CONNECT；HTTP 仅 CONNECT 或单请求 absolute-form 明文 HTTP；不支持 BIND/UDP ASSOCIATE、keep-alive/升级；经临时 TSMS/1 到 `relay`，不是上游 streams 兼容，也不是全局代理 |
| UDP 数据报转发（`client` + `server`） | M1/M2 切片命令存在 | 本地 UDP 应用套接字中的一个对端数据报，经服务端转发到固定 UDP `--upstream` | 不是 HTTP/TCP 代理，不做系统接管；没有 DNS 代理、规则分流或自动载体 |
| 系统代理（桌面设置页） | 有管理器、恢复账本、Windows/Linux/macOS 后端代码与设置页接线；已提交的 `6c93eb5` 让捕获与引擎就绪协调，`48d7033` 报告混合监听实际提供的角色 | 只有遵守系统代理设置的应用；不覆盖 DNS 或全部流量 | **真实 OS 启用、停用、恢复未实测**，仅有假后端/ViewModel 测试。`Running` 需捕获激活、覆盖 HTTP/HTTPS 且收到近期 stats 健康证据；这是本地状态，不是真实网络验收 |
| TUN | **未实现为产品能力**；无 UI 开关或 CLI 参数 | 无 | 没有产品 TUN 接线、系统路由、DNS 劫持、回环保护或特权 Helper。`c2801e4` 已提交 Linux/Windows TUN 设备适配器库，`9b6dff8`/`294c6c0` 增加 TcpStack 与 Routing 适配器，`5fa8d0a` 已提交带引擎接缝的 Android VpnService 宿主，但都未接入运行时会话，宿主也未注册引擎且永不进入 `Running`。见[专页](tun-dns-rules.md) |
| Rule / Global / Direct 模式 | 只在规则库中实现/测试 | 无（未接产品） | 当前 CLI/UI 不能切换这些模式；没有规则命中解释或代理组 UI |

没有一个模式会在今天自动接管所有应用。`socks5` 提供的是需要应用显式配置的本地混合代理监听，不是透明代理；没有全局 TUN、按应用分流或已交付的自动载体切换、系统级“断线阻断”。OS 的代理设置或应用自己的直连行为可能绕过当前预览。

## 本地混合代理预览链路（SOCKS5 与 HTTP）

CLI 命令名仍是 `socks5`，但它在同一个本地 TCP 端口上接受两种代理协议（CLI 接线已提交于 `2956168`）：首字节为 `0x05` 时按 SOCKS5 处理，否则按 ASCII HTTP 方法词解析。使用 `--profile` 时默认监听 `127.0.0.1:1080`，也可用 `--listen` 显式指定或使用端口 0。

- **SOCKS5：** 只支持无认证 CONNECT，目标可以是 IPv4、IPv6 或域名；BIND 与 UDP ASSOCIATE 会被拒绝。
- **HTTP：** 支持 `CONNECT host:port` 隧道（返回 `200 Connection Established`），以及 absolute-form 的普通 HTTP/1.x 请求（`GET`、`HEAD`、`POST`、`PUT`、`DELETE`、`OPTIONS`、`PATCH`）。代理把请求行改为 origin-form、用请求目标的 authority 重写 `Host`、移除逐跳代理头并添加 `Connection: close`，然后转发请求体与响应。需要 TLS 或端到端的应用使用 `CONNECT`。
- **HTTP 限制：** 普通 HTTP 每个客户端连接只处理一个请求；不支持持久 keep-alive、响应重新分帧或协议升级（例如 WebSocket Upgrade）。请求头上限 32 KiB；畸形/超限返回 400，方法不支持返回 405，读取请求头超时返回 408，连接目标失败返回 502/504。
- **共享链路：** 两种协议共用同一个 `relay` UDP 会话、连接器与计数器。客户端连接到另一个 `relay` 进程，使用**自有、临时的 TSMS/1 流复用**（能力位 `0x8`），把 STREAM 帧封装在 v2 UDP 中；`relay` 向目标发起 TCP 连接。这不是上游 streams 线兼容实现。
- **验证边界：** 混合监听有 `caf2e57`/`2956168` 的库与 CLI 单元/本地集成测试；没有真实浏览器、真实网络或 OS 系统代理的端到端验收，较早构建可能仍仅支持 SOCKS5。完整选项见 [CLI 命令参考](cli.md)。

域名是否在本地解析取决于应用：若应用把域名交给代理，解析发生在 `relay`；若先自行解析再连接，DNS 行为由该应用决定。当前没有 DNS 接管或泄漏保护。把它当成本地实验工具，不要称为防泄漏的全局 VPN。

本地混合监听没有客户端认证；任何能在本机访问该端口的进程都可以使用它。不要将监听地址暴露到局域网或公网。

## UDP 转发命令的边界

`client` 绑定一个本地 UDP 端口，为本地每个应用对端建立到 `server` 的 v2 UDP 会话；`server` 把解密后的数据报发给 `--upstream` 指定的一个 UDP 地址，再把回应隧道回来。它是协议切片和测试入口，不是浏览器或系统的代理：

- 不监听 TCP，不解释 SOCKS5/HTTP，不支持任意目标地址。
- 不支持上游 streams、真实 TLS 或已交付的 fake-TCP 载体。`fa9739a` 与 `0b76dc1` 已提交带测试的 FakeTcp 可靠通道与 Carrier 协调器库，但未接入 CLI/UI，也未完成真实网络验收。`--fec`、`--harq`、`--reorder`、`--basic` 与 `--obfs` 只影响这条 UDP 实验链路。
- `client`/`server` 的默认自适应探测与静态 `socks5` 不同；`socks5` 的档案 FEC/HARQ/重排会被忽略。不要把 UDP 命令的优化配置当作本地 SOCKS5/HTTP 流量的加速证明。

## 系统代理的现状与风险

桌面设置页在本地会话给出端点后，可以要求系统代理管理器启用系统手动代理。管理器会先尝试恢复旧账本、读取当前设置、写入恢复账本，再应用变更；停用或下次读取状态时尝试恢复。后端代码覆盖 Windows 注册表/WinINet、Linux `gsettings` 与 macOS `networksetup`。

这些后端目前只有**假后端与 ViewModel 测试**，没有真实操作系统启用/停用/恢复结果，也不能保证覆盖所有桌面环境或遵守代理的应用。旧审计指出：系统代理接线申请 OS HTTP 代理角色，但当时的引擎只有 SOCKS5 服务；提交 `48d7033`（角色报告）与 `6c93eb5`（捕获协调）在源码层修正了该不匹配。停止时开启会武装下一次会话，引擎就绪后开启会立即应用，停止/失败/释放时尝试恢复。`Running` 要求捕获激活、覆盖 HTTP 与 HTTPS 角色且收到近期 stats 健康证据；`Degraded`/`Blocked` 是协调器状态，不是网络探测。存在混合监听或 OS 后端代码仍不能证明设置页在真实系统可用。把它视为未实测入口，而非已验收功能。若曾启用，清理前请先读[卸载、清理与恢复](uninstall-recovery.md)，保留恢复账本并检查系统代理实际状态。

## 故障时不保证什么

- 当前没有 TUN，所以不存在产品级的 fail-closed/断线阻断承诺；未配置代理的应用仍可直连。
- SOCKS5 流只支持 CONNECT，不支持 BIND 或 UDP ASSOCIATE；普通 HTTP 只转发单请求，不保证 keep-alive/升级。被拒绝或未实现的功能不会悄悄转为直连或 UDP。
- 没有“先慢后快”的 TCP/TLS 兜底，也没有任何“不可检测”或“任何网络可用”的保证。UDP 被阻断时这条载体可能不可用。
- 没有实测的自动载体选择；已提交的 `Carrier` 协调器与 FakeTcp 可靠通道库未接入当前 CLI/UI，也没有真实网络 G8 验收。没有 PQ、QUIC/TLS look 的完整产品实现。
- 这仍是开发预览：真实端到端网络、系统代理生效、DNS 泄漏与性能验收均未完成。见[验证状态](verification.md)与[已知限制](limitations-roadmap.md)。

---

[简体中文](proxy-modes.md) · [English](../en/proxy-modes.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [M6/M7 切片证据](../dev/evidence/m6-m7-slices-zh.md)