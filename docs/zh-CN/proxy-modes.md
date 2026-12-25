# 代理模式与限制

> 最后更新：2026-12-25 · 基线 `b9db154` · 状态：实验性本地混合代理；显式系统代理捕获只有有限的 Windows 显式测试；已有前台 `tun` CLI，但未实跑真实特权 TUN

**简体中文** · [English](../en/proxy-modes.md)

## 当前存在的模式

| 模式 | `b9db154` 状态 | 流量范围 | 关键限制 |
|---|---|---|---|
| 本地混合代理（`socks5`） | 一个回环 TCP 端口提供 SOCKS5 + 有限 HTTP；桌面 UI 通过它启动会话 | 仅显式配置了该端点的 TCP 应用 | 无认证 SOCKS5 CONNECT；HTTP CONNECT 或单次 absolute-form 明文 HTTP/1.x 请求；无 BIND/UDP ASSOCIATE、keep-alive 或升级；自研 TSMS/1，不是上游 streams |
| UDP 数据报转发（`client` + `server`） | M1/M2 切片命令仍在 | 本地 UDP 对端的数据报转发到服务端唯一固定 UDP `--upstream` | 不是 HTTP/TCP 代理或系统捕获；无 DNS 代理、规则或自动载体 |
| 系统代理（桌面 Settings） | 可逆管理器、恢复 ledger 和 OS 后端代码；协调器把捕获与引擎就绪绑定；显式启用的 Windows 回环 HTTP 测试通过 | 仅遵守 OS 代理设置的应用 | Windows 后端只设 HTTP/HTTPS；macOS/GNOME 无实机验证。无浏览器/HTTPS E2E、不宣称无泄漏；只显式捕获 |
| TUN（`tun --profile`） | 已提交前台提权桌面 CLI（`2f41ed0`），使用 TunnelHost/Tun.Runtime/TcpStack/Routing/Dns | 受窄规则集约束的 IPv4 TUN 流量；仅 TCP 经 relay 转发，无 DIRECT 规则或 UDP 转发 | **本环境无真实特权 TUN 实跑**，无 UI/DNS/规则编辑器，无代理 UDP、无 DoH/DoT 产品路径、无 IPv6。见 [TUN、DNS 与规则](tun-dns-rules.md) |
| Rule / Global / Direct 模式 | 完整 Rules 库加上 `tun --rules` 使用的窄桥 | 仅 `tun` 接受的规则子集接入 | 无通用模式切换、完整规则类型、远程数据集、命中诊断或规则 UI；未接入本地代理命令 |

目前没有已验收的系统范围无泄漏 VPN。未配置本地代理的应用仍可直接连接。TUN 需要管理员/root 并显式使用桌面 CLI；桌面 UI 没有 TUN 捕获。OS 代理行为与 TUN 主机行为仍依赖具体系统，且只部分测试。

## 本地混合代理预览（SOCKS5 与 HTTP）

`socks5` 在一个本地 TCP 端口接受两种代理协议：首字节 `0x05` 选择 SOCKS5，否则按 ASCII HTTP 方法 token 解析。配合 `--profile` 时默认监听 `127.0.0.1:1080`；`--listen` 可显式设置并允许端口 0。该监听器不认证：只在回环地址监听。

- **SOCKS5：** 仅对 IPv4、IPv6 或域名目标做 CONNECT；拒绝 BIND 与 UDP ASSOCIATE。
- **HTTP：** 支持 `CONNECT host:port` 隧道（返回 `200 Connection Established`）和 absolute-form 普通 HTTP/1.x 请求（`GET`、`HEAD`、`POST`、`PUT`、`DELETE`、`OPTIONS`、`PATCH`）。代理把请求行改写为 origin-form，用请求目标 authority 替换 `Host`，去掉逐跳代理头，加 `Connection: close`，然后转发请求体与响应。
- **HTTP 限制：** 每个明文 HTTP 客户端连接仅一次请求；无持久 keep-alive、响应重建或 WebSocket 等协议升级。请求头上限 32 KiB；非法/超限头返回 400，不支持的方法 405，读头超时 408，连接失败 502/504。TLS 请使用 `CONNECT`。
- **共享路径：** 两个协议共享一个已认证 relay UDP 会话、连接器和计数器。客户端在 v2 UDP 上用**自研临时 TSMS/1 流复用器**（`STREAM` 帧，capability `0x8`）；`relay` 打开目标 TCP 并解析名称。这不是上游 streams 线兼容。
- **Profile 调优：** `socks5 --profile` 读取服务器主机/端口、密码环境变量名与混淆前缀；会警告后忽略 profile 的 FEC/HARQ/reorder。不要把 UDP FEC 调优当作流加速。
- **验证边界：** 混合监听有库与 CLI 单元/本地集成测试；没有完整浏览器、HTTPS 系统代理或第三方应用验收。relay HTTP 桥会解析/改写头并转发 body；不会解密 CONNECT 内 TLS，也不留存流量。

名称是否本地解析取决于应用：把域名交给代理时由 `relay` 解析；应用自己先解析时，DNS 属于应用。该模式不捕获 DNS。全部选项与控制事件见 [CLI 参考](cli.md)。

## TUN CLI（前台、未验证的特权路径）

`tun --profile PATH` 使用已提交的 TunnelHost 数据面，不是辅助守护进程。它要求干净 IPv4 接口、管理员/root、平台网络工具，Windows 还需外部提供的 `wintun.dll`。它捕获原接口状态、写恢复日志、应用 OS 路由/DNS，在干净停止时恢复。当前规则只接受 `GROUP`、带 PROXY/REJECT 动作的 `DOMAIN`/`DOMAIN-SUFFIX` 与末尾 `MATCH,PROXY`/`MATCH,REJECT`；所有 DIRECT 规则被拒绝，只转发 TCP，代理 UDP 未实现；末尾兜底让未知 fake-IP 域保持 fail-closed。尚无真实 TUN 实跑、真实崩溃残留测试、完整泄漏测试或 UI 集成。

不要把它当作成熟 VPN 的 kill switch：只有 OS 路由进 TUN 的流量被覆盖；只转发 TCP，UDP/ICMP 不转发，IPv6 不受管理，其他 DNS/路由变更或应用也可绕过。OS 前置条件、日志作用与错误见 [TUN 页面](tun-dns-rules.md)。

## 系统代理：状态与风险

系统代理是桌面 Settings 中**显式**的捕获选择，不会自动开启，也不由本地引擎就绪隐含开启。协调器只在本地引擎就绪后应用（停止时则武装下一会话），并在停止、失败、释放时尝试恢复。恢复失败后不会在下次 Start 静默重新武装；检查真实 OS 状态。管理器应用前把原始 OS 设置捕获到恢复 ledger，若另一程序/用户已改动则跳过恢复，并保留损坏的 ledger 而不是覆盖。

- 后端只报告它真正会设置的角色：Windows WinINet 支持 HTTP/HTTPS（不宣称 SOCKS）；macOS 与 GNOME 路径报告全部角色；无效/不支持的后端报告无角色。保护要求 HTTP 与 HTTPS 覆盖。监听器提供对应角色。
- `Running` 要求捕获 `Active`、覆盖所需角色以及新鲜引擎健康证据（报告 relay 活性的 `health` 优先，否则用 ready 后的新鲜 `stats` 回退）。这是控制面状态，不证明互联网可达或无泄漏。
- 2026-12-25 显式启用的 Windows 测试通过：两个真实 WinINet 设置/恢复用例，以及一个通过 WinINet 系统代理经真实 CLI `relay` + 混合引擎监听的 HTTP GET（之后注册表与 ledger 已恢复）。这些测试**默认跳过**（`TSUBASA_SYSTEM_PROXY_LIVE=1` 才启用）且是回环 HTTP。没有浏览器/HTTPS 端到端、Linux/macOS 实机验证、对所有遵守/忽略代理应用的覆盖，也没有正式验收。
- 不要手工删除 `system-proxy-ledger.json`。安全恢复顺序见[卸载与恢复](uninstall-recovery.md)。

## 失败时不保证什么

- 本地代理模式只覆盖显式配置的应用。TUN CLI 只覆盖其规则接受且经 OS 路由的 IPv4 流量；代理 UDP 缺失，没有系统级 kill switch。使用另一网络路径的应用仍可直接连接。
- 没有真正的 TCP/TLS 低速载体或自动慢速兜底；阻断 relay UDP 路径的网络可能没有可用路径。
- FakeTcp 生产连接使用可靠端点库，Carrier 有带假测试的协调器，但都未接入 CLI/UI 数据面，也未验收为真实载体切换。G2/G8（及 G0–G14）没有任何一项通过；无 PQ、完整 QUIC/TLS look 或不可检测承诺。
- 性能、IPv6、完整 DNS 泄漏行为、真实特权 TUN 恢复、Linux/macOS 系统代理变更均未验收。见[验证状态](verification.md)与[已知限制](limitations-roadmap.md)。

---

[简体中文](proxy-modes.md) · [English](../en/proxy-modes.md) · [README](../../README.md) · [PLAN](../PLAN.md) · [2026-12-25 进度证据](../dev/evidence/plan-progress-2026-12-25-zh.md)
